using System.Diagnostics;

namespace MyDb.Tui.State;

/// <summary>
/// Supports opening the active SQL tab buffer in $VISUAL / $EDITOR and reading edits back.
/// </summary>
public static class ExternalEditorHelper
{
    public static string ResolveEditorCommand(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        string? visual = getEnv("VISUAL");
        if (!string.IsNullOrWhiteSpace(visual))
        {
            return visual.Trim();
        }

        string? editor = getEnv("EDITOR");
        if (!string.IsNullOrWhiteSpace(editor))
        {
            return editor.Trim();
        }

        return OperatingSystem.IsWindows() ? "notepad.exe" : "vi";
    }

    public static (string Executable, string ExtraArgs) ParseEditorCommand(string commandLine)
    {
        string trimmed = commandLine.Trim();
        int spaceIdx = trimmed.IndexOf(' ', StringComparison.Ordinal);
        if (spaceIdx < 0)
        {
            return (trimmed, string.Empty);
        }

        return (trimmed[..spaceIdx], trimmed[(spaceIdx + 1)..].Trim());
    }

    public static (bool Success, string UpdatedSql, string? Error) EditInExternalEditor(string currentSql)
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"mydb-{Guid.NewGuid():N}.sql");
        try
        {
            File.WriteAllText(tempFile, currentSql ?? string.Empty);
            string editorCmd = ResolveEditorCommand();
            (string exe, string extraArgs) = ParseEditorCommand(editorCmd);

            ProcessStartInfo psi = new()
            {
                FileName = exe,
                Arguments = string.IsNullOrEmpty(extraArgs) ? $"\"{tempFile}\"" : $"{extraArgs} \"{tempFile}\"",
                UseShellExecute = false,
            };

            using Process? proc = Process.Start(psi);
            if (proc is null)
            {
                return (false, currentSql ?? string.Empty, $"Failed to launch external editor '{editorCmd}'.");
            }

            proc.WaitForExit();
            if (proc.ExitCode != 0)
            {
                return (false, currentSql ?? string.Empty, $"External editor exited with code {proc.ExitCode}.");
            }

            string updated = File.ReadAllText(tempFile);
            return (true, updated, null);
        }
        catch (Exception ex)
        {
            return (false, currentSql ?? string.Empty, $"External editor failed: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
            catch (IOException)
            {
            }
        }
    }
}
