// SPDX-License-Identifier: GPL-3.0-only
using System.ComponentModel;
using System.Globalization;
using MegaGlass.Engine;
using MegaGlass.Features.Settings;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SessionModel = MegaGlass.Features.Session.Session;

namespace MegaGlass.Features.Account;

/// The account: profile and plan, storage, two-factor authentication and password, file
/// versions and the Rubbish Bin, and the logout.
public sealed partial class AccountPage : UserControl
{
    private readonly AppModel app;
    /// Versions are on unless the account says "disable versions"; null until it is read.
    private bool? versionsEnabled;
    /// The newest read of the versions option wins.
    private int versionsLoad;
    private bool updatingToggle;
    private bool refreshingAccount;
    private CancellationTokenSource? accountRefresh;

    private SessionModel Session => app.Session;

    public AccountPage(AppModel app)
    {
        this.app = app;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Session.PropertyChanged -= OnSessionChanged;
        Session.PropertyChanged += OnSessionChanged;
        app.Engine.PropertyChanged -= OnEngineChanged;
        app.Engine.PropertyChanged += OnEngineChanged;
        Update();
        UpdateVersions();
        Appear().Forget();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Session.PropertyChanged -= OnSessionChanged;
        app.Engine.PropertyChanged -= OnEngineChanged;
        accountRefresh?.Cancel();
        accountRefresh = null;
    }

    private async Task Appear()
    {
        // The versions switch does not wait for the account details.
        var versions = LoadVersionsOption();
        await RefreshAccount();
        await versions;
        // The check after login can fail (no network): try again here.
        if (Session.TwoFactorEnabled is null) await Session.RefreshTwoFactor();
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SessionModel.Account) or nameof(SessionModel.DisplayName)
            or nameof(SessionModel.Email) or nameof(SessionModel.TwoFactorEnabled) or nameof(SessionModel.TwoFactorCheckFailed))
        {
            Update();
        }
    }

    /// The engine says the account changed (plan, quota): the details load again, once for a
    /// burst of changes.
    private void OnEngineChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MegaEngine.AccountRevision)) return;
        accountRefresh?.Cancel();
        var delay = accountRefresh = new CancellationTokenSource();
        RefreshLater(delay.Token).Forget();
    }

    private async Task RefreshLater(CancellationToken cancellation)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(1), cancellation); }
        catch (OperationCanceledException) { return; }
        await RefreshAccount();
    }

    private async Task RefreshAccount()
    {
        refreshingAccount = true;
        Update();
        try { await Session.RefreshAccount(); }
        finally
        {
            refreshingAccount = false;
            Update();
        }
    }

    // MARK: State

    private void Update()
    {
        string first = Session.DisplayName ?? Session.Email ?? "?";
        Initial.Text = first.Length == 0 ? "?" : StringInfo.GetNextTextElement(first).ToUpper(CultureInfo.CurrentCulture);
        NameText.Text = Session.DisplayName ?? "MEGA account";
        EmailText.Text = Session.Email ?? "";

        var account = Session.Account;
        if (account is not null)
        {
            PlanText.Text = account.Plan + (account.Renews is { } renews
                ? " · until " + renews.ToString("d", CultureInfo.CurrentCulture) : "");
            StorageText.Text = $"{Format.Bytes(account.StorageUsed)} of {Format.Bytes(account.StorageMax)} used";
            SetUsage(StorageBar, account.StorageFraction);
            CloudValue.Text = Format.Bytes(account.CloudUsed);
            BackupsValue.Text = Format.Bytes(account.BackupsUsed);
            RubbishValue.Text = Format.Bytes(account.RubbishUsed);
            IncomingValue.Text = Format.Bytes(account.IncomingUsed);
            VersionsValue.Text = Format.Bytes(account.VersionsUsed);
            TransferPanel.Visibility = account.TransferMax > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (account.TransferMax > 0)
            {
                SetUsage(TransferBar, account.TransferFraction);
                TransferText.Text = $"{Format.Bytes(account.TransferUsed)} of {Format.Bytes(account.TransferMax)} used";
            }
        }
        PlanBadge.Visibility = account is not null ? Visibility.Visible : Visibility.Collapsed;
        StoragePanel.Visibility = account is not null ? Visibility.Visible : Visibility.Collapsed;
        StorageLoading.IsActive = account is null && refreshingAccount;
        StorageLoading.Visibility = StorageLoading.IsActive ? Visibility.Visible : Visibility.Collapsed;
        StorageUnavailable.Visibility = account is null && !refreshingAccount ? Visibility.Visible : Visibility.Collapsed;

        VersionsCard.Description = $"Previous versions use {Format.Bytes(account?.VersionsUsed ?? 0)}.";
        RubbishCard.Description = $"The Rubbish Bin uses {Format.Bytes(account?.RubbishUsed ?? 0)}.";
        EmptyRubbishButton.IsEnabled = account?.RubbishUsed != 0;

        UpdateTwoFactor();
    }

    private void UpdateTwoFactor()
    {
        bool? enabled = Session.TwoFactorEnabled;
        // No answer from MEGA: not a ring that turns without end, but a way to ask again.
        bool failed = enabled is null && Session.TwoFactorCheckFailed;
        bool loading = enabled is null && !failed;
        TwoFactorLoading.IsActive = loading;
        TwoFactorLoading.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        TwoFactorState.Visibility = TwoFactorButton.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
        if (failed)
        {
            TwoFactorState.Text = "Not checked";
            TwoFactorState.Foreground = Resource<Brush>("TextFillColorSecondaryBrush");
            TwoFactorButton.Content = "Try again";
            TwoFactorButton.ClearValue(StyleProperty);
            return;
        }
        if (enabled is not { } on) return;
        TwoFactorState.Text = on ? "On" : "Off";
        TwoFactorState.Foreground = Resource<Brush>(on ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");
        TwoFactorButton.Content = on ? "Turn off…" : "Turn on…";
        if (on) TwoFactorButton.ClearValue(StyleProperty);
        else TwoFactorButton.Style = Resource<Style>("AccentButtonStyle");
    }

    /// The bar turns orange above 75% and red above 90%, as the macOS usage bar does.
    private static void SetUsage(ProgressBar bar, double fraction)
    {
        bar.Value = fraction;
        if (fraction > 0.9) bar.Foreground = Resource<Brush>("SystemFillColorCriticalBrush");
        else if (fraction > 0.75) bar.Foreground = Resource<Brush>("SystemFillColorCautionBrush");
        else bar.ClearValue(ForegroundProperty);
    }

    private static T Resource<T>(string key) => (T)Application.Current.Resources[key];

    private XamlRoot Root => XamlRoot;

    // MARK: Profile and storage

    private async void OnLogoutClick(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is not { } window) return;
        if (!await window.Confirm("Log out of MEGA?",
                "Syncs stop, and the account cache and thumbnails on this PC are deleted. Open links stay until you close them.",
                "Log out", "Cancel", destructive: true))
        {
            return;
        }
        await Session.SignOut();
    }

    private void OnRetryStorageClick(object sender, RoutedEventArgs e) => RefreshAccount().Forget();

    // MARK: Security

    private async void OnTwoFactorClick(object sender, RoutedEventArgs e)
    {
        switch (Session.TwoFactorEnabled)
        {
            case true:
                await Dialogs.Show(new CodeDialog("Turn off two-factor authentication", "Turn off",
                                                  code => Session.DisableTwoFactor(code)), Root);
                break;
            case false:
                await Dialogs.Show(new TwoFactorSetupDialog(app), Root);
                break;
            default:
                await Session.RefreshTwoFactor();
                break;
        }
    }

    private async void OnChangePasswordClick(object sender, RoutedEventArgs e)
        => await Dialogs.Show(new PasswordDialog(app), Root);

    // MARK: Files

    private async Task LoadVersionsOption()
    {
        int load = ++versionsLoad;
        bool enabled;
        try
        {
            // The account stores "disable versions"; a missing value means versions are on.
            enabled = !(await app.Engine.FileVersionsOption()).Flag;
        }
        catch (Exception)
        {
            // A failed read hides the toggle: it must not show a value that it did not read.
            if (load != versionsLoad) return;
            versionsEnabled = null;
            UpdateVersions();
            VersionsLoading.IsActive = false;
            VersionsLoading.Visibility = Visibility.Collapsed;
            return;
        }
        if (load != versionsLoad) return;
        versionsEnabled = enabled;
        UpdateVersions();
    }

    private void UpdateVersions()
    {
        updatingToggle = true;
        VersionsToggle.IsOn = versionsEnabled ?? false;
        updatingToggle = false;
        VersionsToggle.Visibility = versionsEnabled is null ? Visibility.Collapsed : Visibility.Visible;
        VersionsLoading.IsActive = versionsEnabled is null;
        VersionsLoading.Visibility = versionsEnabled is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnVersionsToggled(object sender, RoutedEventArgs e)
    {
        if (updatingToggle || versionsEnabled is null) return;
        bool enabled = VersionsToggle.IsOn;
        if (enabled == versionsEnabled) return;
        versionsEnabled = enabled;
        versionsLoad++; // A read that started before this change must not undo it.
        try
        {
            await app.Engine.SetFileVersionsOption(!enabled);
        }
        catch (Exception error)
        {
            app.Show(error, "The file versions setting was not changed");
            await LoadVersionsOption();
        }
    }

    private async void OnDeleteVersionsClick(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is not { } window) return;
        if (!await window.Confirm("Delete all previous versions?", "Current files stay. Only their older versions are deleted.",
                                  "Delete versions", "Cancel", destructive: true))
        {
            return;
        }
        var generation = Session.Generation;
        try
        {
            await app.Engine.RemoveVersions();
            if (generation != Session.Generation) return;
            app.Notify("Previous versions deleted", SettingGlyphs.History);
            await RefreshAccount();
        }
        catch (Exception error)
        {
            if (generation == Session.Generation) app.Show(error, "The versions were not deleted");
        }
    }

    private async void OnEmptyRubbishClick(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is not { } window) return;
        if (!await window.Confirm("Empty the Rubbish Bin?", "All items in the Rubbish Bin will be deleted permanently.",
                                  "Empty Rubbish Bin", "Cancel", destructive: true))
        {
            return;
        }
        await app.EmptyRubbishBin();
    }
}
