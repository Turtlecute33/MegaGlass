// SPDX-License-Identifier: GPL-3.0-only
using System.ComponentModel;
using System.Runtime.InteropServices;
using MegaGlass.Engine;
using MegaGlass.Features.Links;
using MegaGlass.Features.Session;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MegaGlass;

/// The main window: the login, the account load, or the sidebar and its pages.
public sealed partial class MainWindow : Window
{
    private readonly AppModel app;
    private MainShell? shell;
    private bool quitting;
    private bool showingPendingLinks;
    private bool showingOpenLinks;

    public nint Handle { get; }

    public MainWindow(AppModel app)
    {
        this.app = app;
        InitializeComponent();
        Handle = WinRT.Interop.WindowNative.GetWindowHandle(this);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        SystemBackdrop = new MicaBackdrop();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "MegaGlass.ico"));
        // High enough for all the places of the sidebar, where the display has the room.
        WindowPlacement.Fit(AppWindow, Handle, 1180, 880);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Scale(860);
            presenter.PreferredMinimumHeight = Scale(540);
        }
        AppWindow.Closing += OnClosing;

        app.Session.PropertyChanged += OnSessionChanged;
        app.PropertyChanged += OnAppChanged;
        UpdateRoot();
    }

    private int Scale(int value) => (int)Math.Round(value * GetDpiForWindow(Handle) / 96.0);

    // MARK: Root

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Session.Phase) or nameof(Session.IsGuest)) UpdateRoot();
    }

    /// Starting: a progress ring. Signed out: the login (or the sidebar for a guest with links).
    /// Loading: the account load. Ready: the sidebar and its pages.
    private void UpdateRoot()
    {
        var session = app.Session;
        UIElement content;
        switch (session.Phase)
        {
            case SessionPhase.Starting:
                content = new ProgressRing { IsActive = true, Width = 48, Height = 48 };
                break;
            case SessionPhase.SignedOut or SessionPhase.SigningIn when !session.IsGuest:
                content = Host.Content as LoginPage ?? new LoginPage(app);
                break;
            case SessionPhase.LoadingAccount:
                content = Host.Content as LoadingAccountView ?? new LoadingAccountView(app);
                break;
            default:
                content = shell ??= new MainShell(app);
                break;
        }
        AppTitleBar.IsPaneToggleButtonVisible = content is MainShell;
        if (!ReferenceEquals(Host.Content, content)) Host.Content = content;
    }

    private void OnPaneToggleRequested(TitleBar sender, object args) => shell?.TogglePane();

    // MARK: Toasts, alerts and questions

    private void OnAppChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppModel.Toast):
                ShowToast(app.Toast);
                break;
            case nameof(AppModel.Alert):
                if (app.Alert is { } alert) ShowAlert(alert).Forget();
                break;
            case nameof(AppModel.PendingLinks):
                if (app.PendingLinks is not null) AskPendingLinks().Forget();
                break;
            case nameof(AppModel.ShowOpenLinks):
                if (app.ShowOpenLinks) ShowOpenLinks().Forget();
                break;
        }
    }

    private void ShowToast(Toast? toast)
    {
        if (toast is null)
        {
            ToastHost.Opacity = 0;
            return;
        }
        ToastGlyph.Glyph = toast.Glyph;
        ToastText.Text = toast.Text;
        ToastHost.Visibility = Visibility.Visible;
        ToastHost.Opacity = 1;
        // Narrator does not read a changed TextBlock, so send the text as a notification.
        var peer = FrameworkElementAutomationPeer.FromElement(ToastText) ?? FrameworkElementAutomationPeer.CreatePeerForElement(ToastText);
        peer?.RaiseNotificationEvent(AutomationNotificationKind.ActionCompleted,
            AutomationNotificationProcessing.ImportantMostRecent, toast.Text, "MegaGlass.Toast");
    }

    private async Task ShowAlert(AlertItem alert)
    {
        var dialog = new ContentDialog
        {
            Title = alert.Title,
            Content = new TextBlock { Text = alert.Message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "OK",
            DefaultButton = ContentDialogButton.Close,
        };
        await Dialogs.Show(dialog, Root.XamlRoot);
        if (app.Alert?.Id == alert.Id) app.Alert = null;
    }

    private async Task AskPendingLinks()
    {
        if (showingPendingLinks) return;
        showingPendingLinks = true;
        try
        {
            while (app.PendingLinks is { } pending) await Ask(pending);
        }
        finally
        {
            showingPendingLinks = false;
        }

        async Task Ask(PendingLinks pending)
        {
            // Taken now: links that arrive while the question shows are the next question.
            app.PendingLinks = null;
            int count = pending.Sorted.Mega.Count;
            string message = (pending.Source == LinkSource.Clipboard ? $"You copied {count} MEGA links." : $"Another app sent {count} MEGA links.")
                + (count > LinkCenter.OpenLimit ? $" Only the first {LinkCenter.OpenLimit} open." : "");
            var dialog = new ContentDialog
            {
                Title = $"Open {count} MEGA links?",
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = "Open links",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            };
            var result = await Dialogs.Show(dialog, Root.XamlRoot);
            if (result == ContentDialogResult.Primary) app.HandleIncoming(pending.Sorted, pending.Source, confirmed: true);
        }
    }

    private async Task ShowOpenLinks()
    {
        if (showingOpenLinks) return;
        showingOpenLinks = true;
        try
        {
            await Dialogs.Show(new OpenLinksDialog(app), Root.XamlRoot);
        }
        finally
        {
            app.ShowOpenLinks = false;
            showingOpenLinks = false;
        }
    }

    /// A question with two answers; true for the primary one.
    public async Task<bool> Confirm(string title, string message, string primary, string close, bool destructive = false)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = primary,
            CloseButtonText = close,
            DefaultButton = destructive ? ContentDialogButton.Close : ContentDialogButton.Primary,
        };
        return await Dialogs.Show(dialog, Root.XamlRoot) == ContentDialogResult.Primary;
    }

    // MARK: Window

    public void BringToFront()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        Activate();
        SetForegroundWindow(Handle);
    }

    /// Closing the window keeps transfers and syncs running in the notification area (like the
    /// menu bar of the macOS app). Without the tray icon, closing quits.
    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (quitting) return;
        args.Cancel = true;
        if (app.Settings.ShowTrayIcon) sender.Hide();
        else App.Current.Quit().Forget();
    }

    public void CloseForQuit()
    {
        quitting = true;
        Close();
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);
}

/// One content dialog at a time for each window (WinUI shows only one).
public static class Dialogs
{
    private static readonly SemaphoreSlim gate = new(1, 1);

    public static async Task<ContentDialogResult> Show(ContentDialog dialog, XamlRoot root)
    {
        await gate.WaitAsync();
        try
        {
            dialog.XamlRoot = root;
            dialog.Style ??= (Style)Application.Current.Resources["DefaultContentDialogStyle"];
            return await dialog.ShowAsync();
        }
        finally
        {
            gate.Release();
        }
    }
}
