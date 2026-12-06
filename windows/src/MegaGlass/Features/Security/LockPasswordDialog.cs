// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using MegaGlass.Engine;
using MegaGlass.Features.Account;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MegaGlass.Features.Security;

internal enum LockPasswordMode { TurnOn, Change, TurnOff }

/// The app password: a new one to turn the app lock on, the current and a new one to change
/// it, the current one to turn the app lock off.
internal sealed partial class LockPasswordDialog : ContentDialog
{
    private readonly AppModel app;
    private readonly LockPasswordMode mode;
    private readonly PasswordBox current = new() { Header = "Current app password" };
    private readonly PasswordBox next = new() { Header = "New app password" };
    private readonly PasswordBox again = new() { Header = "New app password again" };
    private readonly TextBlock hint = new()
    {
        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
        TextWrapping = TextWrapping.Wrap,
    };
    private readonly TextBlock error = DialogParts.ErrorText();
    private bool working;

    public LockPasswordDialog(AppModel app, LockPasswordMode mode)
    {
        this.app = app;
        this.mode = mode;
        Title = mode switch
        {
            LockPasswordMode.TurnOn => "Turn On App Lock",
            LockPasswordMode.Change => "Change the App Password",
            _ => "Turn Off App Lock",
        };
        PrimaryButtonText = mode switch
        {
            LockPasswordMode.TurnOn => "Turn On and Restart",
            LockPasswordMode.Change => "Change Password",
            _ => "Turn Off and Restart",
        };
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.Primary;
        IsPrimaryButtonEnabled = false;
        var panel = new StackPanel { Width = 380, Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = mode switch
            {
                LockPasswordMode.TurnOn => "Choose a password only for MegaGlass on this PC. It is not your MEGA password, and it is never stored. "
                                           + "MegaGlass then starts again and asks for it. The account loads again from MEGA one time, "
                                           + "transfers in progress stop, and syncs check their folders again.",
                LockPasswordMode.Change => "The data stays as it is; only the password that opens it changes.",
                _ => "The data of MegaGlass on this PC goes back to clear text, and the session token goes back to the Credential "
                     + "Manager. MegaGlass then starts again. The account loads again from MEGA one time, transfers in progress "
                     + "stop, and syncs check their folders again.",
            },
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        });
        if (mode != LockPasswordMode.TurnOn) panel.Children.Add(current);
        if (mode != LockPasswordMode.TurnOff)
        {
            panel.Children.Add(next);
            panel.Children.Add(again);
            panel.Children.Add(hint);
        }
        panel.Children.Add(error);
        Content = panel;
        current.PasswordChanged += (_, _) => Update();
        next.PasswordChanged += (_, _) => Update();
        again.PasswordChanged += (_, _) => Update();
        PrimaryButtonClick += OnPrimary;
        Opened += (_, _) => (mode == LockPasswordMode.TurnOn ? next : current).Focus(FocusState.Programmatic);
        Update();
    }

    private static bool IsLongEnough(string password) => new StringInfo(password).LengthInTextElements >= Vault.MinimumPasswordLength;

    private bool IsValid => mode switch
    {
        LockPasswordMode.TurnOn => IsLongEnough(next.Password) && next.Password == again.Password,
        LockPasswordMode.Change => current.Password.Length > 0 && IsLongEnough(next.Password) && next.Password == again.Password,
        _ => current.Password.Length > 0,
    };

    private void Update()
    {
        bool longEnough = IsLongEnough(next.Password);
        hint.Text = !longEnough
            ? $"Use {Vault.MinimumPasswordLength} characters or more. A long phrase of some words is strong and easy to type."
            : next.Password == again.Password ? "The passwords are the same." : "The two passwords are not the same.";
        bool problem = next.Password.Length > 0 && (!longEnough || (again.Password.Length > 0 && next.Password != again.Password));
        hint.Foreground = (Brush)Application.Current.Resources[problem ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush"];
        IsPrimaryButtonEnabled = !working && IsValid;
        current.IsEnabled = next.IsEnabled = again.IsEnabled = !working;
    }

    private async void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // The dialog closes only after the change; the password check takes a moment.
        args.Cancel = true;
        if (working || !IsValid) return;
        working = true;
        DialogParts.ShowError(error, null);
        Update();
        try
        {
            switch (mode)
            {
                case LockPasswordMode.TurnOn:
                    string? warning = await app.TurnOnLock(next.Password);
                    Hide();
                    if (warning is not null) await ShowWarning(warning);
                    App.Current.Restart();
                    break;
                case LockPasswordMode.Change:
                    await app.ChangeLockPassword(current.Password, next.Password);
                    app.Notify("App password changed", Glyphs.Lock);
                    Hide();
                    break;
                default:
                    await app.TurnOffLock(current.Password);
                    Hide();
                    App.Current.Restart();
                    break;
            }
        }
        catch (Exception failure)
        {
            DialogParts.ShowError(error, failure.Message);
            current.Password = "";
        }
        finally
        {
            working = false;
            Update();
        }
    }

    private async Task ShowWarning(string message)
    {
        var dialog = new ContentDialog
        {
            Title = "A Credential Manager item was not removed",
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "OK",
            DefaultButton = ContentDialogButton.Close,
        };
        await Dialogs.Show(dialog, XamlRoot);
    }
}
