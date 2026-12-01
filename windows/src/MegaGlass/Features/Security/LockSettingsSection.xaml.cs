// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.Model;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MegaGlass.Features.Security;

/// Settings > Security: the app lock.
public sealed partial class LockSettingsSection : UserControl
{
    /// The choices of IdleBox, in its order.
    private static readonly int[] IdleMinutes = [0, 5, 15, 60];

    private readonly AppModel app;
    private bool updating;

    public LockSettingsSection(AppModel app)
    {
        this.app = app;
        InitializeComponent();
        bool on = Vault.Shared.State != VaultState.Off;
        OffPanel.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        OnPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        updating = true;
        SleepToggle.IsOn = app.Settings.LockOnSleep;
        IdleBox.SelectedIndex = Math.Max(0, Array.IndexOf(IdleMinutes, app.Settings.AutoLockMinutes));
        updating = false;
    }

    private void OnSleepToggled(object sender, RoutedEventArgs e)
    {
        if (!updating) app.Settings.LockOnSleep = SleepToggle.IsOn;
    }

    private void OnIdleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || IdleBox.SelectedIndex < 0) return;
        app.Settings.AutoLockMinutes = IdleMinutes[IdleBox.SelectedIndex];
    }

    private void OnLockNowClick(object sender, RoutedEventArgs e) => App.Current.Restart();

    private async void OnTurnOnClick(object sender, RoutedEventArgs e) => await ShowDialog(LockPasswordMode.TurnOn);

    private async void OnChangeClick(object sender, RoutedEventArgs e) => await ShowDialog(LockPasswordMode.Change);

    private async void OnTurnOffClick(object sender, RoutedEventArgs e) => await ShowDialog(LockPasswordMode.TurnOff);

    private async Task ShowDialog(LockPasswordMode mode) => await Dialogs.Show(new LockPasswordDialog(app, mode), XamlRoot);
}
