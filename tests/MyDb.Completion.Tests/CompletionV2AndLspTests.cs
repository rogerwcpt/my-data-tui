using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using MyDb.Completion;
using MyDb.Completion.Lsp;
using MyDb.Schema;
using Xunit;

namespace MyDb.Completion.Tests;

public sealed class CompletionV2AndLspTests
{
    private static SchemaSnapshot CreateRichSnapshot()
    {
        TableInfo users = new("public", "users", RelationKind.Table,
        [
            new ColumnInfo("id", "bigint", false, true, null, 1),
            new ColumnInfo("email", "text", false, false, null, 2),
            new ColumnInfo("preferences", "jsonb", true, false, null, 3,
                JsonPaths: ["theme", "notifications", "notifications.email", "notifications.sms", "billing", "billing.plan", "billing.seats"]),
        ], []);

        TableInfo orders = new("public", "orders", RelationKind.Table,
        [
            new ColumnInfo("id", "bigint", false, true, null, 1),
            new ColumnInfo("user_id", "bigint", false, false, null, 2),
            new ColumnInfo("total_cents", "integer", false, false, null, 3),
            new ColumnInfo("created_at", "timestamptz", false, false, null, 4),
        ], []);

        ForeignKeyInfo fk = new("fk_orders_user", "public", "orders", ["user_id"], "public", "users", ["id"]);
        FunctionInfo customFn = new("public", "calc_discount", "amount numeric, tier text", "numeric", "plpgsql");

        return new SchemaSnapshot(
            "app",
            DateTimeOffset.UtcNow,
            ["public"],
            [users, orders],
            [fk],
            functions: [customFn]);
    }

    [Fact]
    public void DerivedTable_InfersProjectedColumnsAndTypes()
    {
        SchemaSnapshot snap = CreateRichSnapshot();
        string sql = "SELECT sub. FROM (SELECT u.id, u.email, COUNT(*) AS order_cnt FROM users u GROUP BY u.id, u.email) sub";
        int cursor = sql.IndexOf("sub.", StringComparison.Ordinal) + 4;

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, cursor, snap);

        Assert.Contains(items, i => i.Label == "id" && i.Detail.Contains("bigint", StringComparison.Ordinal));
        Assert.Contains(items, i => i.Label == "email" && i.Detail.Contains("text", StringComparison.Ordinal));
        Assert.Contains(items, i => i.Label == "order_cnt" && i.Detail.Contains("subquery sub", StringComparison.Ordinal));
    }

    [Fact]
    public void DerivedTable_NestedSelectStar_ExpandsRecursively()
    {
        SchemaSnapshot snap = CreateRichSnapshot();
        string sql = "SELECT outer_s. FROM (SELECT * FROM (SELECT o.id, o.total_cents FROM orders o) inner_s) outer_s";
        int cursor = sql.IndexOf("outer_s.", StringComparison.Ordinal) + 8;

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, cursor, snap);

        Assert.Contains(items, i => i.Label == "id");
        Assert.Contains(items, i => i.Label == "total_cents" && i.Detail.Contains("integer", StringComparison.Ordinal));
    }

    [Fact]
    public void DerivedTable_JoinOnCondition_SuggestsFkBackedLink()
    {
        SchemaSnapshot snap = CreateRichSnapshot();
        string sql = "SELECT * FROM users u JOIN (SELECT user_id, SUM(total_cents) AS spend FROM orders GROUP BY user_id) s ON ";

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, snap);

        Assert.NotEmpty(items);
        Assert.Equal(CompletionItemKind.OnCondition, items[0].Kind);
        Assert.Equal("s.user_id = u.id", items[0].InsertText);
    }

    [Fact]
    public void CorrelatedSubquery_WhereExists_ResolvesOuterAndInnerAliases()
    {
        SchemaSnapshot snap = CreateRichSnapshot();
        string sql = "SELECT * FROM users u WHERE EXISTS (SELECT 1 FROM orders o WHERE o.user_id = u.)";
        int cursor = sql.IndexOf("u.", StringComparison.Ordinal) + 2;

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, cursor, snap);

        Assert.Contains(items, i => i.Label == "id" && i.Detail.Contains("outer", StringComparison.Ordinal));
        Assert.Contains(items, i => i.Label == "email");
    }

    [Fact]
    public void CorrelatedSubquery_ScalarInSelect_ResolvesOuterFromAfterSubquery()
    {
        SchemaSnapshot snap = CreateRichSnapshot();
        string sql = "SELECT u.id, (SELECT MAX(o.total_cents) FROM orders o WHERE o.user_id = u.) FROM users u";
        int cursor = sql.LastIndexOf("u.", StringComparison.Ordinal) + 2;

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, cursor, snap);

        Assert.Contains(items, i => i.Label == "id");
        Assert.Contains(items, i => i.Label == "email");
    }

    [Fact]
    public void JsonbCompletion_TopLevelAndChainedArrows()
    {
        SchemaSnapshot snap = CreateRichSnapshot();

        string topSql = "SELECT u.preferences ->> '";
        string fullTop = topSql + "' FROM users u";
        IReadOnlyList<CompletionItem> topItems = SqlCompletionEngine.Complete(fullTop, topSql.Length, snap);

        Assert.Contains(topItems, i => i.Kind == CompletionItemKind.JsonKey && i.Label == "theme" && i.InsertText == "theme");
        Assert.Contains(topItems, i => i.Kind == CompletionItemKind.JsonKey && i.Label == "notifications" && i.Detail.Contains("json object", StringComparison.Ordinal));
        Assert.DoesNotContain(topItems, i => i.Label == "email");

        string nestedSql = "SELECT u.preferences -> 'notifications' ->> 'e";
        string fullNested = nestedSql + "' FROM users u";
        IReadOnlyList<CompletionItem> nestedItems = SqlCompletionEngine.Complete(fullNested, nestedSql.Length, snap);

        Assert.Single(nestedItems);
        Assert.Equal("email", nestedItems[0].Label);
        Assert.Equal("email", nestedItems[0].InsertText);
    }

    [Fact]
    public void JsonbCompletion_HashArrowPathArraySyntax()
    {
        SchemaSnapshot snap = CreateRichSnapshot();
        string prefixSql = "SELECT u.preferences #>> '{notifications,s";
        string fullSql = prefixSql + "}' FROM users u";

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(fullSql, prefixSql.Length, snap);

        Assert.Single(items);
        Assert.Equal("sms", items[0].Label);
        Assert.Equal("sms", items[0].InsertText);
        Assert.Equal(prefixSql.Length - 1, items[0].ReplaceStart);
        Assert.Equal(1, items[0].ReplaceLength);
    }

    [Fact]
    public void JsonbCompletion_UnquotedOperatorInsertsQuotedKeyAndObservedPathsWork()
    {
        SchemaSnapshot snap = CreateRichSnapshot();
        string sql = "SELECT o.id, payload ->>  FROM orders o";
        int cursor = sql.IndexOf("->> ", StringComparison.Ordinal) + 4;

        Dictionary<string, IReadOnlyList<string>> observed = new(StringComparer.OrdinalIgnoreCase)
        {
            ["payload"] = JsonPathExtractor.ExtractPaths(["{\"sku\":\"A-1\",\"meta\":{\"warehouse\":\"eu-west\"}}"]),
        };

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(
            sql, cursor, snap, new CompletionOptions { ObservedJsonPaths = observed });

        Assert.Contains(items, i => i.Kind == CompletionItemKind.JsonKey && i.Label == "sku" && i.InsertText == "'sku'");
        Assert.Contains(items, i => i.Kind == CompletionItemKind.JsonKey && i.Label == "meta" && i.InsertText == "'meta'");
    }

    [Fact]
    public void FunctionSignatureHelp_TracksActiveParameterAndNestedCalls()
    {
        SchemaSnapshot snap = CreateRichSnapshot();

        string sql1 = "SELECT date_trunc('day', u.created_at) FROM orders o";
        int cursor1 = sql1.IndexOf("u.created_at", StringComparison.Ordinal);
        FunctionSignatureHelp? sig1 = SqlCompletionEngine.GetSignatureHelp(sql1, cursor1, snap);

        Assert.NotNull(sig1);
        Assert.Equal("date_trunc", sig1!.FunctionName);
        Assert.Equal(1, sig1.ActiveParameterIndex);
        Assert.Contains("[source timestamp|timestamptz]", sig1.FormatActiveSignature(), StringComparison.Ordinal);
        Assert.Contains("-> timestamptz", sig1.FormatActiveSignature(), StringComparison.Ordinal);

        // Nested call: inside inner lower(...)
        string sql2 = "SELECT coalesce(lower(u.email), 'n/a')";
        int innerCursor = sql2.IndexOf("u.email", StringComparison.Ordinal);
        FunctionSignatureHelp? innerSig = SqlCompletionEngine.GetSignatureHelp(sql2, innerCursor, snap);
        Assert.NotNull(innerSig);
        Assert.Equal("lower", innerSig!.FunctionName);
        Assert.Equal(0, innerSig.ActiveParameterIndex);

        // Outside inner lower(...), at 2nd parameter of coalesce(...)
        int outerCursor = sql2.IndexOf("'n/a'", StringComparison.Ordinal);
        FunctionSignatureHelp? outerSig = SqlCompletionEngine.GetSignatureHelp(sql2, outerCursor, snap);
        Assert.NotNull(outerSig);
        Assert.Equal("coalesce", outerSig!.FunctionName);
        Assert.Equal(1, outerSig.ActiveParameterIndex);

        // User-defined function from SchemaSnapshot
        string sql3 = "SELECT calc_discount(100, ";
        FunctionSignatureHelp? udfSig = SqlCompletionEngine.GetSignatureHelp(sql3, sql3.Length, snap);
        Assert.NotNull(udfSig);
        Assert.Equal("calc_discount", udfSig!.FunctionName);
        Assert.Equal(1, udfSig.ActiveParameterIndex);
        Assert.Contains("-> numeric", udfSig.FormatActiveSignature(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LspMessageFraming_RoundTripsUtf8Payloads()
    {
        using MemoryStream ms = new();
        byte[] payload = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"test","params":{"msg":"héllo 🚀"}}""");

        await LspMessageFraming.WriteMessageAsync(ms, payload);
        ms.Position = 0;

        byte[]? readBack = await LspMessageFraming.ReadMessageAsync(ms);
        Assert.NotNull(readBack);
        Assert.Equal(payload, readBack);
    }

    [Fact]
    public async Task PostgresLanguageServerClient_CompletesFullLspHandshakeAndReceivesDiagnostics()
    {
        using AnonymousPipeServerStream clientToServerOut = new(PipeDirection.Out);
        using AnonymousPipeClientStream clientToServerIn = new(PipeDirection.In, clientToServerOut.GetClientHandleAsString());
        using AnonymousPipeServerStream serverToClientOut = new(PipeDirection.Out);
        using AnonymousPipeClientStream serverToClientIn = new(PipeDirection.In, serverToClientOut.GetClientHandleAsString());

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

        // Spin up a lightweight in-process mock postgres-language-server speaking real LSP JSON-RPC 2.0
        Task mockServerTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                byte[]? msg = await LspMessageFraming.ReadMessageAsync(clientToServerIn, cts.Token);
                if (msg is null)
                {
                    break;
                }

                using JsonDocument doc = JsonDocument.Parse(msg);
                JsonElement root = doc.RootElement;
                string? method = root.TryGetProperty("method", out JsonElement m) ? m.GetString() : null;

                if (method == "initialize")
                {
                    int id = root.GetProperty("id").GetInt32();
                    byte[] resp = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"capabilities\":{{}}}}}}");
                    await LspMessageFraming.WriteMessageAsync(serverToClientOut, resp, cts.Token);
                }
                else if (method is "textDocument/didOpen" or "textDocument/didChange")
                {
                    string uri = root.GetProperty("params").GetProperty("textDocument").GetProperty("uri").GetString()!;
                    byte[] diagNotif = Encoding.UTF8.GetBytes($$"""
                        {
                          "jsonrpc": "2.0",
                          "method": "textDocument/publishDiagnostics",
                          "params": {
                            "uri": "{{uri}}",
                            "diagnostics": [
                              {
                                "range": {
                                  "start": { "line": 0, "character": 7 },
                                  "end": { "line": 0, "character": 11 }
                                },
                                "severity": 1,
                                "code": "syntax_error",
                                "source": "postgres-language-server",
                                "message": "syntax error at or near \"FROM\""
                              }
                            ]
                          }
                        }
                        """);
                    await LspMessageFraming.WriteMessageAsync(serverToClientOut, diagNotif, cts.Token);
                }
                else if (method == "shutdown")
                {
                    int id = root.GetProperty("id").GetInt32();
                    byte[] resp = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":null}}");
                    await LspMessageFraming.WriteMessageAsync(serverToClientOut, resp, cts.Token);
                }
                else if (method == "exit")
                {
                    break;
                }
            }
        }, cts.Token);

        await using PostgresLanguageServerClient client = await PostgresLanguageServerClient.ConnectStreamsAsync(
            clientToServerOut,
            serverToClientIn,
            cancellationToken: cts.Token);

        Assert.True(client.IsRunning);

        IReadOnlyList<SqlDiagnostic> diags = await client.RequestDiagnosticsAsync(
            "inmemory://mydb/test.sql",
            "SELECT FROM users",
            timeout: TimeSpan.FromSeconds(3),
            cancellationToken: cts.Token);

        Assert.Single(diags);
        Assert.Equal(SqlDiagnosticSeverity.Error, diags[0].Severity);
        Assert.Equal(0, diags[0].Line);
        Assert.Equal(7, diags[0].Character);
        Assert.Equal("syntax_error", diags[0].Code);
        Assert.Contains("[ERR] L1:8 [syntax_error]", diags[0].FormatSummary(), StringComparison.Ordinal);

        await client.DisposeAsync();
        await mockServerTask;
    }

    [Fact]
    public void FindLanguageServerExecutable_NonExistentExplicitPath_ReturnsNull()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"definitely-missing-lsp-{Guid.NewGuid():N}");
        Assert.Null(PostgresLanguageServerClient.FindLanguageServerExecutable(missing));
    }
}
