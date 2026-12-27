using Terminal.Gui.Configuration;
using Terminal.Gui.Drawing;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using TuiAttribute = Terminal.Gui.Drawing.Attribute;

namespace MyDb.Tui.Dialogs;

/// <summary>
/// Shared styling and focus helpers for modal dialogs so TextField inputs remain
/// visually distinct from dialog backgrounds across Dark and Light themes.
/// </summary>
internal static class DialogStyles
{
    public static Scheme CreateInputScheme()
    {
        bool isLight = ThemeManager.Theme.Equals("Light", StringComparison.OrdinalIgnoreCase);

        TuiAttribute normal = isLight
            ? new TuiAttribute(Color.Black, Color.White)
            : new TuiAttribute(Color.White, Color.Black);

        TuiAttribute focus = new(Color.White, Color.Blue);

        TuiAttribute highlight = isLight
            ? new TuiAttribute(Color.Black, Color.BrightYellow)
            : new TuiAttribute(Color.Black, Color.BrightCyan);

        return new Scheme(normal)
        {
            Editable = normal,
            ReadOnly = normal,
            Focus = focus,
            Active = focus,
            HotNormal = normal,
            HotFocus = focus,
            Highlight = highlight,
        };
    }

    public static TextField StyleInput(TextField field)
    {
        ArgumentNullException.ThrowIfNull(field);
        field.SetScheme(CreateInputScheme());
        return field;
    }

    public static void FocusOnOpen(Dialog dialog, View initialFocus)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        ArgumentNullException.ThrowIfNull(initialFocus);

        dialog.IsRunningChanged += (_, args) =>
        {
            if (args.Value)
            {
                initialFocus.SetFocus();
            }
        };
    }
}
