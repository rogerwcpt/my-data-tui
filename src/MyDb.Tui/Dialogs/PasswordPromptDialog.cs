using MyDb.Core.Models;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace MyDb.Tui.Dialogs;

public sealed record PasswordPromptOutcome(
    string? Password,
    bool RememberInPgPass);

public static class PasswordPromptDialog
{
    public static PasswordPromptOutcome? Show(IApplication app, ConnectionProfile profile, string? subtitle = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(profile);

        PasswordPromptOutcome? outcome = null;

        Dialog dialog = new()
        {
            Title = $"Password — {profile.Name}",
            Width = 64,
            Height = 12,
        };

        string promptText = string.IsNullOrWhiteSpace(subtitle)
            ? $"Enter password for {profile.Username}@{profile.Host}:{profile.Port}/{profile.Database}:"
            : subtitle;

        Label prompt = new()
        {
            Text = promptText,
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = 2,
        };

        Label passLbl = new()
        {
            Text = "Password:",
            X = 1,
            Y = 4,
        };

        TextField passwordField = DialogStyles.StyleInput(new TextField
        {
            X = 11,
            Y = 4,
            Width = Dim.Fill(11),
            Secret = true,
        });

        CheckBox showCheck = new()
        {
            Text = "Show",
            X = Pos.Right(passwordField) + 1,
            Y = 4,
            Value = CheckState.UnChecked,
        };
        showCheck.ValueChanged += (_, _) =>
        {
            passwordField.Secret = showCheck.Value != CheckState.Checked;
            passwordField.SetNeedsDraw();
        };

        CheckBox rememberCheck = new()
        {
            Text = "Remember in ~/.pgpass (0600, never saved in profiles.json)",
            X = 1,
            Y = 6,
            Value = CheckState.UnChecked,
        };

        void Submit()
        {
            string? pw = string.IsNullOrEmpty(passwordField.Text) ? null : passwordField.Text;
            outcome = new PasswordPromptOutcome(pw, rememberCheck.Value == CheckState.Checked);
            app.RequestStop(dialog);
        }

        passwordField.Accepting += (_, args) =>
        {
            args.Handled = true;
            Submit();
        };

        Button okBtn = new() { Text = "_Connect", IsDefault = true };
        okBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            Submit();
        };

        Button cancelBtn = new() { Text = "_Cancel" };
        cancelBtn.Accepting += (_, args) =>
        {
            outcome = null;
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(prompt, passLbl, passwordField, showCheck, rememberCheck);
        dialog.AddButton(okBtn);
        dialog.AddButton(cancelBtn);

        DialogStyles.FocusOnOpen(dialog, passwordField);

        app.Run(dialog);
        dialog.Dispose();

        return outcome;
    }
}
