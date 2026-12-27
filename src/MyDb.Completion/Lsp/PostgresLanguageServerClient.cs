using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace MyDb.Completion.Lsp;

/// <summary>
/// Optional, Native AOT-compatible LSP JSON-RPC 2.0 client bridging external postgres-language-server
/// (or postgrestools) for live SQL diagnostics and linting without blocking editor keystrokes.
/// </summary>
public sealed class PostgresLanguageServerClient : IAsyncDisposable
{
    private readonly Stream _toServer;
    private readonly Stream _fromServer;
    private readonly Process? _process;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _readerCts = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonDocument?>> _pendingRequests = [];
    private readonly ConcurrentDictionary<string, int> _docVersions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<SqlDiagnostic>> _latestDiagnostics = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IReadOnlyList<SqlDiagnostic>>> _diagnosticWaiters = new(StringComparer.Ordinal);
    private readonly Task _readerTask;

    private int _nextRequestId;
    private bool _disposed;

    private PostgresLanguageServerClient(Stream toServer, Stream fromServer, Process? process)
    {
        _toServer = toServer;
        _fromServer = fromServer;
        _process = process;
        _readerTask = Task.Run(() => ReadLoopAsync(_readerCts.Token));
    }

    public event Action<string, IReadOnlyList<SqlDiagnostic>>? DiagnosticsReceived;

    public bool IsRunning => !_disposed && (_process is null || !_process.HasExited);

    /// <summary>
    /// Resolves the language server binary path from an explicit setting, MYDB_PGLS_PATH, or PATH.
    /// </summary>
    public static string? FindLanguageServerExecutable(string? configuredCommand = null)
    {
        List<string> candidates = [];
        if (!string.IsNullOrWhiteSpace(configuredCommand))
        {
            candidates.Add(configuredCommand.Trim());
        }

        string? envPath = Environment.GetEnvironmentVariable("MYDB_PGLS_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            candidates.Add(envPath.Trim());
        }

        candidates.Add("postgres-language-server");
        candidates.Add("postgrestools");

        string pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string[] pathDirs = pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        bool isWin = OperatingSystem.IsWindows();

        foreach (string candidate in candidates)
        {
            if (Path.IsPathRooted(candidate) || candidate.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                continue;
            }

            foreach (string dir in pathDirs)
            {
                string full = Path.Combine(dir, candidate);
                if (File.Exists(full))
                {
                    return full;
                }

                if (isWin && File.Exists(full + ".exe"))
                {
                    return full + ".exe";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Attempts to launch and initialize postgres-language-server. Returns null gracefully if unavailable.
    /// </summary>
    public static async Task<PostgresLanguageServerClient?> TryStartAsync(
        string? configuredCommand = null,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        string? executable = FindLanguageServerExecutable(configuredCommand);
        if (string.IsNullOrEmpty(executable))
        {
            return null;
        }

        ProcessStartInfo psi = new()
        {
            FileName = executable,
            Arguments = "lsp-proxy",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
        {
            psi.WorkingDirectory = workingDirectory;
        }

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null)
            {
                return null;
            }

            // Drain stderr in background so the child process never blocks on a full pipe buffer.
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await proc.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is not null)
                    {
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                }
            }, CancellationToken.None);

            PostgresLanguageServerClient client = new(proc.StandardInput.BaseStream, proc.StandardOutput.BaseStream, proc);
            await client.InitializeAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch (Exception)
        {
            if (proc is not null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }

                proc.Dispose();
            }

            return null;
        }
    }

    /// <summary>
    /// Connects an LSP client over arbitrary streams (ideal for headless in-process testing).
    /// </summary>
    public static async Task<PostgresLanguageServerClient> ConnectStreamsAsync(
        Stream toServer,
        Stream fromServer,
        string? rootPath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(toServer);
        ArgumentNullException.ThrowIfNull(fromServer);

        PostgresLanguageServerClient client = new(toServer, fromServer, process: null);
        await client.InitializeAsync(rootPath, cancellationToken).ConfigureAwait(false);
        return client;
    }

    public async Task DidOpenOrChangeAsync(string uri, string sql, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        sql ??= string.Empty;

        int nextVersion = _docVersions.AddOrUpdate(uri, 1, static (_, prev) => prev + 1);
        if (nextVersion == 1)
        {
            byte[] payload = BuildJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("jsonrpc", "2.0");
                w.WriteString("method", "textDocument/didOpen");
                w.WritePropertyName("params");
                w.WriteStartObject();
                w.WritePropertyName("textDocument");
                w.WriteStartObject();
                w.WriteString("uri", uri);
                w.WriteString("languageId", "sql");
                w.WriteNumber("version", nextVersion);
                w.WriteString("text", sql);
                w.WriteEndObject();
                w.WriteEndObject();
                w.WriteEndObject();
            });

            await SendPayloadAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            byte[] payload = BuildJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("jsonrpc", "2.0");
                w.WriteString("method", "textDocument/didChange");
                w.WritePropertyName("params");
                w.WriteStartObject();
                w.WritePropertyName("textDocument");
                w.WriteStartObject();
                w.WriteString("uri", uri);
                w.WriteNumber("version", nextVersion);
                w.WriteEndObject();
                w.WritePropertyName("contentChanges");
                w.WriteStartArray();
                w.WriteStartObject();
                w.WriteString("text", sql);
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteEndObject();
                w.WriteEndObject();
            });

            await SendPayloadAsync(payload, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<SqlDiagnostic>> RequestDiagnosticsAsync(
        string uri,
        string sql,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        TaskCompletionSource<IReadOnlyList<SqlDiagnostic>> waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _diagnosticWaiters[uri] = waiter;

        await DidOpenOrChangeAsync(uri, sql, cancellationToken).ConfigureAwait(false);

        TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(3);
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(effectiveTimeout);

        try
        {
            return await waiter.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return _latestDiagnostics.TryGetValue(uri, out IReadOnlyList<SqlDiagnostic>? cached) ? cached : [];
        }
        finally
        {
            _diagnosticWaiters.TryRemove(uri, out _);
        }
    }

    public async Task DidCloseAsync(string uri, CancellationToken cancellationToken = default)
    {
        _docVersions.TryRemove(uri, out _);
        _latestDiagnostics.TryRemove(uri, out _);

        byte[] payload = BuildJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteString("method", "textDocument/didClose");
            w.WritePropertyName("params");
            w.WriteStartObject();
            w.WritePropertyName("textDocument");
            w.WriteStartObject();
            w.WriteString("uri", uri);
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        });

        await SendPayloadAsync(payload, cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<SqlDiagnostic> GetLatestDiagnostics(string uri)
        => _latestDiagnostics.TryGetValue(uri, out IReadOnlyList<SqlDiagnostic>? diags) ? diags : [];

    private async Task InitializeAsync(string? rootPath, CancellationToken cancellationToken)
    {
        string? rootUri = !string.IsNullOrWhiteSpace(rootPath)
            ? new Uri(Path.GetFullPath(rootPath)).AbsoluteUri
            : null;

        int id = Interlocked.Increment(ref _nextRequestId);
        byte[] initPayload = BuildJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteNumber("id", id);
            w.WriteString("method", "initialize");
            w.WritePropertyName("params");
            w.WriteStartObject();
            w.WriteNumber("processId", Environment.ProcessId);
            if (rootUri is not null)
            {
                w.WriteString("rootUri", rootUri);
            }
            else
            {
                w.WriteNull("rootUri");
            }

            w.WritePropertyName("clientInfo");
            w.WriteStartObject();
            w.WriteString("name", "mydb");
            w.WriteString("version", "0.3.0");
            w.WriteEndObject();

            w.WritePropertyName("capabilities");
            w.WriteStartObject();
            w.WritePropertyName("textDocument");
            w.WriteStartObject();
            w.WritePropertyName("publishDiagnostics");
            w.WriteStartObject();
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();

            w.WriteEndObject();
            w.WriteEndObject();
        });

        using JsonDocument? _ = await SendRequestAsync(id, initPayload, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);

        byte[] initializedPayload = BuildJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteString("method", "initialized");
            w.WritePropertyName("params");
            w.WriteStartObject();
            w.WriteEndObject();
            w.WriteEndObject();
        });

        await SendPayloadAsync(initializedPayload, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonDocument?> SendRequestAsync(
        int id,
        byte[] payload,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        TaskCompletionSource<JsonDocument?> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[id] = tcs;

        try
        {
            await SendPayloadAsync(payload, cancellationToken).ConfigureAwait(false);
            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _pendingRequests.TryRemove(id, out _);
        }
    }

    private async Task SendPayloadAsync(byte[] payload, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LspMessageFraming.WriteMessageAsync(_toServer, payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                byte[]? messageBytes = await LspMessageFraming.ReadMessageAsync(_fromServer, cancellationToken).ConfigureAwait(false);
                if (messageBytes is null)
                {
                    break;
                }

                if (messageBytes.Length == 0)
                {
                    continue;
                }

                HandleIncomingMessage(messageBytes);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void HandleIncomingMessage(byte[] messageBytes)
    {
        JsonDocument? doc = null;
        bool transferredOwnership = false;

        try
        {
            doc = JsonDocument.Parse(messageBytes);
            JsonElement root = doc.RootElement;

            // Response to a client request
            if (root.TryGetProperty("id", out JsonElement idEl) &&
                idEl.ValueKind == JsonValueKind.Number &&
                idEl.TryGetInt32(out int id) &&
                !root.TryGetProperty("method", out _))
            {
                if (_pendingRequests.TryRemove(id, out TaskCompletionSource<JsonDocument?>? tcs))
                {
                    transferredOwnership = true;
                    tcs.TrySetResult(doc);
                }

                return;
            }

            // Notification: textDocument/publishDiagnostics
            if (root.TryGetProperty("method", out JsonElement methodEl) &&
                methodEl.ValueKind == JsonValueKind.String &&
                string.Equals(methodEl.GetString(), "textDocument/publishDiagnostics", StringComparison.Ordinal) &&
                root.TryGetProperty("params", out JsonElement paramsEl) &&
                paramsEl.ValueKind == JsonValueKind.Object)
            {
                HandlePublishDiagnostics(paramsEl);
            }
        }
        catch (JsonException)
        {
            // Ignore malformed LSP frames gracefully.
        }
        finally
        {
            if (!transferredOwnership)
            {
                doc?.Dispose();
            }
        }
    }

    private void HandlePublishDiagnostics(JsonElement paramsEl)
    {
        string? uri = paramsEl.TryGetProperty("uri", out JsonElement uriEl) && uriEl.ValueKind == JsonValueKind.String
            ? uriEl.GetString()
            : null;

        if (string.IsNullOrEmpty(uri))
        {
            return;
        }

        List<SqlDiagnostic> diagnostics = [];
        if (paramsEl.TryGetProperty("diagnostics", out JsonElement diagsEl) && diagsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in diagsEl.EnumerateArray())
            {
                int startLine = 0;
                int startChar = 0;
                int endLine = 0;
                int endChar = 0;

                if (item.TryGetProperty("range", out JsonElement rangeEl) && rangeEl.ValueKind == JsonValueKind.Object)
                {
                    if (rangeEl.TryGetProperty("start", out JsonElement startEl))
                    {
                        startLine = TryGetInt(startEl, "line");
                        startChar = TryGetInt(startEl, "character");
                    }

                    if (rangeEl.TryGetProperty("end", out JsonElement endEl))
                    {
                        endLine = TryGetInt(endEl, "line");
                        endChar = TryGetInt(endEl, "character");
                    }
                }

                int rawSeverity = TryGetInt(item, "severity", defaultValue: 1);
                SqlDiagnosticSeverity severity = rawSeverity switch
                {
                    2 => SqlDiagnosticSeverity.Warning,
                    3 => SqlDiagnosticSeverity.Information,
                    4 => SqlDiagnosticSeverity.Hint,
                    _ => SqlDiagnosticSeverity.Error,
                };

                string message = item.TryGetProperty("message", out JsonElement msgEl) && msgEl.ValueKind == JsonValueKind.String
                    ? msgEl.GetString() ?? string.Empty
                    : string.Empty;

                string? code = null;
                if (item.TryGetProperty("code", out JsonElement codeEl))
                {
                    code = codeEl.ValueKind == JsonValueKind.String
                        ? codeEl.GetString()
                        : codeEl.ToString();
                }

                string? source = item.TryGetProperty("source", out JsonElement srcEl) && srcEl.ValueKind == JsonValueKind.String
                    ? srcEl.GetString()
                    : "postgres-language-server";

                diagnostics.Add(new SqlDiagnostic(
                    Line: startLine,
                    Character: startChar,
                    EndLine: endLine,
                    EndCharacter: endChar,
                    Severity: severity,
                    Message: message,
                    Code: code,
                    Source: source));
            }
        }

        _latestDiagnostics[uri] = diagnostics;

        if (_diagnosticWaiters.TryRemove(uri, out TaskCompletionSource<IReadOnlyList<SqlDiagnostic>>? waiter))
        {
            waiter.TrySetResult(diagnostics);
        }

        DiagnosticsReceived?.Invoke(uri, diagnostics);
    }

    private static int TryGetInt(JsonElement obj, string propName, int defaultValue = 0)
        => obj.TryGetProperty(propName, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)
            ? v
            : defaultValue;

    private static byte[] BuildJson(Action<Utf8JsonWriter> writeAction)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter writer = new(ms))
        {
            writeAction(writer);
        }

        return ms.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            int id = Interlocked.Increment(ref _nextRequestId);
            byte[] shutdownPayload = BuildJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("jsonrpc", "2.0");
                w.WriteNumber("id", id);
                w.WriteString("method", "shutdown");
                w.WriteEndObject();
            });
            using JsonDocument? _ = await SendRequestAsync(id, shutdownPayload, TimeSpan.FromMilliseconds(500), CancellationToken.None).ConfigureAwait(false);

            byte[] exitPayload = BuildJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("jsonrpc", "2.0");
                w.WriteString("method", "exit");
                w.WriteEndObject();
            });
            await SendPayloadAsync(exitPayload, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }

        await _readerCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _readerTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
        }

        foreach (TaskCompletionSource<JsonDocument?> pending in _pendingRequests.Values)
        {
            pending.TrySetCanceled();
        }

        _pendingRequests.Clear();

        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            _process.Dispose();
        }

        _readerCts.Dispose();
        _writeGate.Dispose();
    }
}
