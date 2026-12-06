// SPDX-License-Identifier: GPL-3.0-only
using System.Security;
using MegaGlass.Engine;
using MegaGlass.Features.Bypass;
using MegaGlass.Features.Links;
using MegaGlass.Features.Security;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MegaGlass.Features.Settings;

/// General, transfers, links, Bypass, security, privacy and about, on one page.
public sealed partial class SettingsPage : UserControl
{
    /// About 10 GB/s: more than any connection, and far from an overflow in bytes per second.
    public const int MaximumLimitKB = 10_000_000;

    private readonly AppModel app;
    private readonly StartupRegistration? startup = StartupRegistration.ForThisApp();
    private bool updating;

    private AppSettings Settings => app.Settings;

    public SettingsPage(AppModel app)
    {
        this.app = app;
        InitializeComponent();
        LinksHost.Content = new LinkSettingsSection(app);
        BypassHost.Content = new BypassSettingsSection(app);
        SecurityHost.Content = new LockSettingsSection(app);

        updating = true;
        DownloadFolderCard.Description = Settings.DownloadFolder;
        ToolTipService.SetToolTip(DownloadFolderCard, Settings.DownloadFolder);
        AskToggle.IsOn = Settings.AskWhereToDownload;
        TrayToggle.IsOn = Settings.ShowTrayIcon;
        DownloadLimitBox.Maximum = UploadLimitBox.Maximum = MaximumLimitKB;
        Number(DownloadConnectionsBox, () => Settings.DownloadConnections, value => Settings.DownloadConnections = value, applies: true);
        Number(UploadConnectionsBox, () => Settings.UploadConnections, value => Settings.UploadConnections = value, applies: true);
        Number(DownloadLimitBox, () => Settings.DownloadLimitKB, value => Settings.DownloadLimitKB = value, applies: true);
        Number(UploadLimitBox, () => Settings.UploadLimitKB, value => Settings.UploadLimitKB = value, applies: true);
        Number(WorkerThreadsBox, () => Settings.WorkerThreads, value => Settings.WorkerThreads = value, applies: false);
        updating = false;

        VersionCard.Description = $"Version {AppInfo.Version}";
        Loaded += (_, _) =>
        {
            UpdateStartup();
            LoadDiagnostics().Forget();
        };
    }

    // MARK: General

    private async void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        nint window = App.MainWindow?.Handle ?? 0;
        if (await Pickers.PickFolder(window, "Select folder") is not { } folder) return;
        Settings.DownloadFolder = folder;
        DownloadFolderCard.Description = folder;
        ToolTipService.SetToolTip(DownloadFolderCard, folder);
    }

    private void OnAskToggled(object sender, RoutedEventArgs e)
    {
        if (!updating) Settings.AskWhereToDownload = AskToggle.IsOn;
    }

    private void OnTrayToggled(object sender, RoutedEventArgs e)
    {
        if (!updating) Settings.ShowTrayIcon = TrayToggle.IsOn;
    }

    /// The toggle shows what Windows will do at the next sign-in, and the setting follows it.
    private void UpdateStartup()
    {
        StartupRegistration.State state;
        try
        {
            state = startup?.Synchronize(Settings) ?? StartupRegistration.State.Off;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or SecurityException or IOException)
        {
            state = StartupRegistration.State.Off;
        }
        updating = true;
        StartToggle.IsOn = state == StartupRegistration.State.On;
        updating = false;
        StartToggle.IsEnabled = startup is not null;
        StartCard.Description = state switch
        {
            StartupRegistration.State.TurnedOffInWindows => "Turned off in Task Manager or in Windows Settings (Apps > Startup). Turn it on here to start again.",
            StartupRegistration.State.OtherCommand => "Windows starts another copy of MegaGlass. Turn this on to start this copy instead.",
            _ => "MegaGlass starts in the notification area, with no window, when the icon is shown there.",
        };
    }

    private void OnStartToggled(object sender, RoutedEventArgs e)
    {
        if (updating || startup is null) return;
        try
        {
            if (StartToggle.IsOn) startup.Enable();
            else startup.Disable();
        }
        catch (Exception error) when (error is UnauthorizedAccessException or SecurityException or IOException)
        {
            app.Show(error, "The startup setting was not changed");
        }
        UpdateStartup();
    }

    // MARK: Transfers

    /// Whole numbers between the box's minimum and maximum; an empty box goes back to the setting.
    private void Number(NumberBox box, Func<int> get, Action<int> set, bool applies)
    {
        box.Value = get();
        box.ValueChanged += (sender, args) =>
        {
            if (updating) return;
            if (double.IsNaN(args.NewValue))
            {
                sender.Value = get();
                return;
            }
            int value = (int)Math.Clamp(Math.Round(args.NewValue), sender.Minimum, sender.Maximum);
            if (value != args.NewValue)
            {
                sender.Value = value; // Comes back here with the whole number.
                return;
            }
            if (value == get()) return;
            set(value);
            if (applies) app.Transfers.ApplyLimits(Settings);
        };
    }

    // MARK: Privacy

    private void OnClearCacheClick(object sender, RoutedEventArgs e)
    {
        app.Engine.Thumbnails.Clear();
        app.Engine.ClearStreamCache();
        foreach (var link in app.Links.Sessions)
        {
            link.Engine?.Thumbnails.Clear();
            link.Engine?.ClearStreamCache();
            link.FileThumbnails?.Clear();
        }
        MegaGlass.UI.ImageCache.Clear();
        app.Notify("Cache cleared", Glyphs.Delete);
    }

    // MARK: About

    /// The engine library answers these; without it (a broken install) the page still opens.
    private async Task LoadDiagnostics()
    {
        var (sdk, aes) = await Task.Run(() =>
        {
            string? version = null;
            bool? hardware = null;
            try { version = Diagnostics.SdkVersion; }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
            try { hardware = Diagnostics.HasHardwareAes; }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
            return (version, hardware);
        });
        SdkCard.Description = sdk is { Length: > 0 } ? $"Version {sdk}" : "Not available: MegaGlass.Native.dll is missing or damaged.";
        HardwareAesText.Text = aes switch
        {
            true => "Active",
            false => "Not available",
            null => "Unknown",
        };
    }

    private async void OnNoticesClick(object sender, RoutedEventArgs e)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt");
        string text;
        try
        {
            text = await File.ReadAllTextAsync(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            text = "The file THIRD-PARTY-NOTICES.txt is missing next to MegaGlass.exe. The notices are also in the source code of MegaGlass.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            text = $"The notices could not be read: {error.Message}";
        }
        var content = new ScrollViewer
        {
            MaxHeight = 480,
            HorizontalScrollMode = ScrollMode.Disabled,
            Content = new TextBlock
            {
                Text = text,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Margin = new Thickness(0, 0, 16, 0),
            },
        };
        var dialog = new ContentDialog
        {
            Title = "Third-party software",
            Content = content,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 760.0;
        await Dialogs.Show(dialog, XamlRoot);
    }
}
