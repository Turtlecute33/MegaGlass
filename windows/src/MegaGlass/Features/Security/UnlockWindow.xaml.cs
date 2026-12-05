// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace MegaGlass.Features.Security;

/// The first window when the app lock is on. The app makes the engine, the main window and the
/// notification icon only after the password is correct: the engine opens its databases as soon
/// as it is made.
public sealed partial class UnlockWindow : Window
{
    private readonly AppLock appLock;
    private bool unlocked;

    /// The password is correct: the app starts, then closes this window.
    public event Action? Unlocked;
    /// "Forgot the Password": you said yes to erase the data of MegaGlass on this PC.
    public event Action? EraseConfirmed;

    public nint Handle { get; }

    public UnlockWindow(AppLock appLock)
    {
        this.appLock = appLock;
        InitializeComponent();
        Handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        SystemBackdrop = new MicaBackdrop();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "MegaGlass.ico"));
        WindowPlacement.Fit(AppWindow, Handle, 560, 600);
        Root.Loaded += (_, _) => PasswordField.Focus(FocusState.Programmatic);
    }

    public void BringToFront()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        Activate();
        Tray.TrayNative.SetForegroundWindow(Handle);
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e) => UpdateState();

    private void OnPasswordKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        Submit();
    }

    private void OnUnlockClick(object sender, RoutedEventArgs e) => Submit();

    private void UpdateState()
    {
        bool busy = appLock.IsBusy;
        UnlockButton.IsEnabled = !busy && PasswordField.Password.Length > 0;
        PasswordField.IsEnabled = !busy;
        ForgotButton.IsEnabled = !busy;
        BusyRing.IsActive = busy;
        BusyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    /// "Forgot the Password" did not remove the app lock.
    public void ShowEraseFailure(string message) => ShowError(message);

    private void ShowError(string? message)
    {
        ErrorText.Text = message ?? "";
        ErrorText.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void Submit()
    {
        if (appLock.IsBusy || PasswordField.Password.Length == 0) return;
        string entered = PasswordField.Password;
        PasswordField.Password = "";
        ShowError(null);
        var running = appLock.Unlock(entered);
        UpdateState();
        try
        {
            await running;
            unlocked = true;
            Unlocked?.Invoke();
        }
        catch (VaultException error) when (error.Kind == VaultError.WrongPassword)
        {
            var wait = appLock.Delay;
            ShowError(wait > TimeSpan.Zero
                ? $"The password is not correct. The next check starts after {Seconds(wait)}."
                : "The password is not correct.");
        }
        catch (Exception error)
        {
            // Also a start that failed after the unlock: the window stays, and shows why.
            unlocked = false;
            ShowError(error.Message);
        }
        finally
        {
            // After the unlock, this window closes: its controls stay as they are.
            if (!unlocked)
            {
                UpdateState();
                PasswordField.Focus(FocusState.Programmatic);
            }
        }
    }

    private static string Seconds(TimeSpan wait)
    {
        int seconds = (int)Math.Round(wait.TotalSeconds);
        return seconds == 1 ? "1 second" : $"{seconds} seconds";
    }

    private async void OnForgotClick(object sender, RoutedEventArgs e)
    {
        if (appLock.IsBusy) return;
        var dialog = new ContentDialog
        {
            Title = "Erase the MegaGlass data on this PC?",
            Content = new TextBlock
            {
                Text = "There is no way to get the app password back. This removes the app lock, the saved login, the settings, "
                       + "the API keys and the caches from this PC. Your files in MEGA and your downloaded files stay. Then you "
                       + "log in to MEGA again. The old session stays active on the MEGA server until it expires: close it in "
                       + "MEGA on the web (Settings > Security > Session history).",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "Erase and Start Again",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await Dialogs.Show(dialog, Root.XamlRoot) == ContentDialogResult.Primary) EraseConfirmed?.Invoke();
    }
}
