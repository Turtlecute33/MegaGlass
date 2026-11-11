// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using MegaGlass.Features.Links;
using MegaGlass.Features.Settings;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MegaGlass.Features.Account;

/// Parts that the account dialogs share.
internal static class DialogParts
{
    public static TextBlock ErrorText() => new()
    {
        Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"],
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed,
    };

    public static void ShowError(TextBlock text, string? message)
    {
        text.Text = message ?? "";
        text.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    public static TextBox CodeBox(string placeholder) => new()
    {
        PlaceholderText = placeholder,
        TextAlignment = TextAlignment.Center,
        FontSize = 20,
        Width = 180,
        HorizontalAlignment = HorizontalAlignment.Center,
    };

    /// The secret as the authenticator apps read it from a QR code (as the macOS app builds it).
    public static string OtpAuthUri(string? email, string secret)
        => $"otpauth://totp/MEGA:{email ?? "MEGA"}?secret={secret}&issuer=MEGA";
}

/// Scan the QR code (or type the secret) in an authenticator app, then confirm with a code.
internal sealed partial class TwoFactorSetupDialog : ContentDialog
{
    private const double QrSize = 180;

    private readonly AppModel app;
    private readonly ProgressRing loading = new() { IsActive = true, Width = 32, Height = 32, Margin = new Thickness(0, 84, 0, 84) };
    private readonly Image qrImage = new() { Stretch = Stretch.Fill };
    private readonly Border qrHost;
    private readonly TextBlock secretText = new()
    {
        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        FontSize = 12,
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        // Not selectable: the Copy button keeps the secret on this PC and out of the clipboard history.
        IsTextSelectionEnabled = false,
    };
    private readonly Grid secretRow;
    private readonly TextBox codeBox = DialogParts.CodeBox("Code");
    private readonly TextBlock error = DialogParts.ErrorText();
    private string? secret;
    private bool working;

    public TwoFactorSetupDialog(AppModel app)
    {
        this.app = app;
        Title = "Turn on two-factor authentication";
        PrimaryButtonText = "Turn on";
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.Primary;
        IsPrimaryButtonEnabled = false;

        qrHost = new Border
        {
            Background = new SolidColorBrush(Colors.White),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = qrImage,
            Visibility = Visibility.Collapsed,
        };
        var copy = new Button { Content = "Copy", VerticalAlignment = VerticalAlignment.Center };
        copy.Click += (_, _) => { if (secret is not null) Pasteboard.Copy(secret); };
        // A grid: in a horizontal StackPanel the secret has no width limit, so it cannot wrap,
        // and a long secret pushes the Copy button out of the dialog.
        secretRow = new Grid
        {
            ColumnSpacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed,
            ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } },
            Children = { secretText, copy },
        };
        Grid.SetColumn(copy, 1);
        Content = new StackPanel
        {
            Width = 360,
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = "Scan the code with an authenticator app, then enter the 6-digit code it shows.",
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                },
                loading,
                qrHost,
                secretRow,
                codeBox,
                error,
            },
        };
        OneTimeCode.Attach(codeBox, _ => Update());
        PrimaryButtonClick += OnTurnOn;
        Opened += async (_, _) => await LoadSecret();
    }

    private async Task LoadSecret()
    {
        try
        {
            string value = await app.Session.TwoFactorSecret();
            if (value.Length == 0) throw new InvalidOperationException("MEGA did not send the secret. Close this window and try again.");
            secret = value;
            ShowCode(DialogParts.OtpAuthUri(app.Session.Email, value));
            secretText.Text = value;
            secretRow.Visibility = Visibility.Visible;
        }
        catch (Exception failure)
        {
            DialogParts.ShowError(error, failure.Message);
        }
        finally
        {
            loading.IsActive = false;
            loading.Visibility = Visibility.Collapsed;
            Update();
        }
    }

    /// Whole device pixels for each module, so that the code stays sharp at every display scale.
    private void ShowCode(string uri)
    {
        if (QrCode.Encode(uri) is not { } code) return; // Too long: the secret as text only.
        const int quietZone = 4;
        double scale = XamlRoot?.RasterizationScale ?? 1;
        int modules = code.Size + quietZone * 2;
        int moduleSize = Math.Max(1, (int)Math.Floor(QrSize * scale / modules));
        byte[] pixels = code.ToBgra(moduleSize, quietZone, out int size);
        var bitmap = new WriteableBitmap(size, size);
        pixels.CopyTo(bitmap.PixelBuffer);
        bitmap.Invalidate();
        qrImage.Source = bitmap;
        qrImage.Width = qrImage.Height = size / scale;
        qrHost.Visibility = Visibility.Visible;
    }

    private void Update()
    {
        IsPrimaryButtonEnabled = !working && secret is not null && OneTimeCode.IsComplete(codeBox.Text);
        codeBox.IsEnabled = !working;
    }

    private async void OnTurnOn(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // The dialog closes only after MEGA accepts the code.
        args.Cancel = true;
        if (working || !OneTimeCode.IsComplete(codeBox.Text)) return;
        working = true;
        DialogParts.ShowError(error, null);
        Update();
        try
        {
            await app.Session.EnableTwoFactor(codeBox.Text);
            app.Notify("Two-factor authentication is on", Glyphs.Shield);
            Hide();
        }
        catch (Exception failure)
        {
            DialogParts.ShowError(error, failure.Message);
        }
        finally
        {
            working = false;
            Update();
        }
    }
}

/// A 6-digit code for one action (turning off two-factor authentication).
internal sealed partial class CodeDialog : ContentDialog
{
    private readonly Func<string, Task> perform;
    private readonly TextBox codeBox = DialogParts.CodeBox("6-digit code");
    private readonly TextBlock error = DialogParts.ErrorText();
    private bool working;

    public CodeDialog(string title, string action, Func<string, Task> perform)
    {
        this.perform = perform;
        Title = title;
        PrimaryButtonText = action;
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.Primary;
        IsPrimaryButtonEnabled = false;
        Content = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = "Enter the code from your authenticator app.", TextWrapping = TextWrapping.Wrap },
                codeBox,
                error,
            },
        };
        OneTimeCode.Attach(codeBox, _ => Update());
        PrimaryButtonClick += OnPrimary;
        Opened += (_, _) => codeBox.Focus(FocusState.Programmatic);
    }

    private void Update()
    {
        IsPrimaryButtonEnabled = !working && OneTimeCode.IsComplete(codeBox.Text);
        codeBox.IsEnabled = !working;
    }

    private async void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (working || !OneTimeCode.IsComplete(codeBox.Text)) return;
        working = true;
        DialogParts.ShowError(error, null);
        Update();
        try
        {
            await perform(codeBox.Text);
            Hide();
        }
        catch (Exception failure)
        {
            DialogParts.ShowError(error, failure.Message);
        }
        finally
        {
            working = false;
            Update();
        }
    }
}

/// When the password can change (as the macOS password sheet).
public static class PasswordRules
{
    public const int MinimumLength = 8;

    /// Characters as people count them (a letter with an accent is one).
    public static bool IsLongEnough(string password) => new StringInfo(password).LengthInTextElements >= MinimumLength;

    /// A code is needed when two-factor authentication is on; when its state is unknown, a code
    /// is optional but must be complete.
    public static bool CanChange(string current, string next, string repeated, string code, bool needsCode)
        => IsLongEnough(next) && next == repeated && current.Length > 0
           && !((needsCode || code.Length > 0) && !OneTimeCode.IsComplete(code));
}

/// The current password, the new one twice, and the code when two-factor authentication is on.
internal sealed partial class PasswordDialog : ContentDialog
{
    private readonly AppModel app;
    private readonly PasswordBox current = new() { Header = "Current password" };
    private readonly PasswordBox next = new() { Header = "New password" };
    private readonly PasswordBox repeated = new() { Header = "Repeat new password" };
    private readonly TextBox code = new();
    private readonly TextBlock hint = new()
    {
        Text = $"Use {PasswordRules.MinimumLength} or more characters.",
        Foreground = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"],
        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
        Visibility = Visibility.Collapsed,
    };
    private readonly TextBlock error = DialogParts.ErrorText();
    /// The code field shows also when the two-factor state is unknown (its check failed).
    private readonly bool twoFactor;
    private readonly bool needsCode;
    private bool working;

    public PasswordDialog(AppModel app)
    {
        this.app = app;
        twoFactor = app.Session.TwoFactorEnabled != false;
        needsCode = app.Session.TwoFactorEnabled == true;
        Title = "Change password";
        PrimaryButtonText = "Change";
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.Primary;
        IsPrimaryButtonEnabled = false;
        code.Header = needsCode ? "Two-factor code" : "Two-factor code (if it is on)";
        code.Visibility = twoFactor ? Visibility.Visible : Visibility.Collapsed;
        Content = new StackPanel
        {
            Width = 340,
            Spacing = 12,
            Children = { current, next, repeated, hint, code, error },
        };
        current.PasswordChanged += (_, _) => Update();
        next.PasswordChanged += (_, _) => Update();
        repeated.PasswordChanged += (_, _) => Update();
        OneTimeCode.Attach(code, _ => Update());
        PrimaryButtonClick += OnChange;
        Opened += (_, _) => current.Focus(FocusState.Programmatic);
    }

    private void Update()
    {
        hint.Visibility = next.Password.Length > 0 && !PasswordRules.IsLongEnough(next.Password) ? Visibility.Visible : Visibility.Collapsed;
        IsPrimaryButtonEnabled = !working && PasswordRules.CanChange(current.Password, next.Password, repeated.Password, code.Text, needsCode);
        current.IsEnabled = next.IsEnabled = repeated.IsEnabled = code.IsEnabled = !working;
    }

    private async void OnChange(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (working || !PasswordRules.CanChange(current.Password, next.Password, repeated.Password, code.Text, needsCode)) return;
        working = true;
        DialogParts.ShowError(error, null);
        Update();
        try
        {
            await app.Session.ChangePassword(current.Password, next.Password, twoFactor ? code.Text : null);
            app.Notify("Password changed", SettingGlyphs.Key);
            Hide();
        }
        catch (Exception failure)
        {
            DialogParts.ShowError(error, failure.Message);
        }
        finally
        {
            working = false;
            Update();
        }
    }
}
