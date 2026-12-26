using System.Reflection;
using System.Xml;
using Terminal.Gui.Editor.Highlighting;
using Terminal.Gui.Editor.Highlighting.Xshd;

namespace MyDb.Tui.State;

public static class PostgreSqlHighlighting
{
    private static readonly Lazy<IHighlightingDefinition?> CachedDefinition = new(LoadDefinition);

    public static IHighlightingDefinition? Definition => CachedDefinition.Value;

    private static IHighlightingDefinition? LoadDefinition()
    {
        Assembly asm = typeof(PostgreSqlHighlighting).Assembly;
        string? resourceName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("PostgreSql.xshd", StringComparison.OrdinalIgnoreCase));

        if (resourceName is null)
        {
            return HighlightingManager.Instance.GetDefinition("TSQL");
        }

        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return HighlightingManager.Instance.GetDefinition("TSQL");
        }

        using XmlReader reader = XmlReader.Create(stream);
        IHighlightingDefinition def = HighlightingLoader.Load(reader, HighlightingManager.Instance);
        HighlightingManager.Instance.RegisterHighlighting("PostgreSQL", [".sql", ".pgsql"], def);
        return def;
    }
}
