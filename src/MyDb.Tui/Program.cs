using System.Reflection;
using MyDb.Tui.Views;
using Terminal.Gui.App;

namespace MyDb.Tui;

public static class Program
{
    public static int Main(string[] args)
    {
        string? profileName = null;
        string? configDir = null;

        for (int i = 0; i < args.Length; i++)
        {
            if ((args[i] is "-p" or "--profile") && i + 1 < args.Length)
            {
                profileName = args[++i];
            }
            else if (args[i] == "--config-dir" && i + 1 < args.Length)
            {
                configDir = args[++i];
            }
            else if (args[i] is "--version" or "-V")
            {
                string version = Assembly.GetExecutingAssembly()
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                    ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString()
                    ?? "0.0.0";
                Console.Out.WriteLine(version);
                return 0;
            }
            else if (args[i] is "-h" or "--help")
            {
                Console.Out.WriteLine("my-data-tui — Fast multi-dialect SQL TUI (PostgreSQL & SQLite) with FK-aware JOIN completion");
                Console.Out.WriteLine();
                Console.Out.WriteLine("Usage: my-data-tui [-p|--profile <name>] [--config-dir <path>] [--version] [-h|--help]");
                return 0;
            }
        }

        // Canonical Terminal.Gui v2 instance-based lifecycle (never static Application.Init/Run).
        using IApplication app = Application.Create();
        app.Init();

        using MainWindow window = new(app, configDir, profileName);
        app.Run(window);

        return 0;
    }
}
