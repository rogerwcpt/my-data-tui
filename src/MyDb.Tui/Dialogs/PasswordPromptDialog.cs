using MyDb.Core.Models;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace MyDb.Tui.Dialogs;

public static class PasswordPromptDialog
{
    public static string? Show(IApplication app, ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(profile);

        string? enteredPassword = null;

        Dialog dialog = new()
        {
            Title = $"Password for {profile.Name}",
            Width = 58,
            Height = 9,
        };

        Label prompt = new()
        {
            Text = $"Enter password for {profile.Username}@{profile.Host}/{profile.Database} (blank uses .pgpass):",
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
        };

        TextField passwordField = new()
        {
            X = 1,
            Y = 3,
            Width = Dim.Fill(1),
            Secret = true,
        };

        Button okBtn = new() { Text = "_OK", IsDefault = true };
        okBtn.Accepting += (_, args) =>
        {
            enteredPassword = passwordField.Text;
            args.Handled = true;
            app.RequestStop(dialog);
        };

        Button cancelBtn = new() { Text = "_Skip" };
        cancelBtn.Accepting += (_, args) =>
        {
            enteredPassword = null;
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(prompt, passwordField);
        dialog.AddButton(okBtn);
        dialog.AddButton(cancelBtn);

        app.Run(dialog);
        dialog.Dispose();

        return string.IsNullOrEmpty(enteredPassword) ? null : enteredPassword;
    }
}
