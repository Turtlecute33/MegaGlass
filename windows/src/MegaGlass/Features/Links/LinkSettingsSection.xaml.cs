// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Model;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WindowActivatedEventArgs = Microsoft.UI.Xaml.WindowActivatedEventArgs;

namespace MegaGlass.Features.Links;

/// How links from the browser, other apps and the clipboard come into MegaGlass.
public sealed partial class LinkSettingsSection : UserControl
{
    /// "Automatic" in the browser list.
    private static readonly InstalledBrowser Automatic = new("Automatic", "", "");

    private readonly AppModel app;
    private bool updating;

    public LinkSettingsSection(AppModel app)
    {
        this.app = app;
        InitializeComponent();
        ClipboardToggle.IsOn = app.Settings.ClipboardWatch;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // The choice can change in Windows Settings while this page is open.
        if (App.MainWindow is { } window) window.Activated += OnWindowActivated;
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is { } window) window.Activated -= OnWindowActivated;
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated) Refresh();
    }

    /// The registry reads run off the UI thread.
    private async void Refresh()
    {
        var (isDefault, browsers) = await Task.Run(() => (BrowserRouter.IsDefaultBrowser, BrowserRouter.Browsers()));
        if (XamlRoot is null) return;
        BrowserRouter.RememberDefault(app.Settings);
        DefaultStatus.Text = isDefault ? "Yes" : "No";
        updating = true;
        try
        {
            string saved = app.Settings.ForwardBrowser;
            var items = new List<InstalledBrowser> { Automatic };
            items.AddRange(browsers);
            // A saved browser that is not installed now stays in the list, so the choice shows.
            if (saved.Length > 0 && !browsers.Any(b => b.ProgId.Equals(saved, StringComparison.OrdinalIgnoreCase)))
            {
                items.Add(new InstalledBrowser($"{saved} (not found)", saved, ""));
            }
            BrowserChoice.ItemsSource = items;
            BrowserChoice.SelectedItem = items.FirstOrDefault(b => b.ProgId.Equals(saved, StringComparison.OrdinalIgnoreCase)) ?? Automatic;
        }
        finally
        {
            updating = false;
        }
    }

    private void OnClipboardToggled(object sender, RoutedEventArgs e)
    {
        bool enabled = ClipboardToggle.IsOn;
        if (app.Settings.ClipboardWatch != enabled) app.Settings.ClipboardWatch = enabled;
        app.Clipboard.SetEnabled(enabled);
    }

    private void OnBrowserChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || BrowserChoice.SelectedItem is not InstalledBrowser browser) return;
        app.Settings.ForwardBrowser = browser.ProgId;
    }

    /// The Default apps page of MegaGlass (Windows 11); older versions show the list of apps.
    private async void OnOpenDefaultAppsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri($"ms-settings:defaultapps?registeredAppUser={BrowserRouter.AppName}"));
        }
        catch (Exception error)
        {
            app.Show(error, "Default apps did not open");
        }
    }
}
