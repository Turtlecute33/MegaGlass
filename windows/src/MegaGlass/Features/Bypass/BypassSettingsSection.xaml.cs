// SPDX-License-Identifier: GPL-3.0-only
using System.ComponentModel;
using MegaGlass.Features.Links;
using MegaGlass.Features.Settings;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace MegaGlass.Features.Bypass;

/// The services of the all-in-one bypass, in order, their keys, and how Bypass opens links.
public sealed partial class BypassSettingsSection : UserControl
{
    private readonly BypassCenter center;
    private readonly AppSettings settings;
    /// True while the controls take the values of the settings (their events must not write them back).
    private bool updating;

    public BypassSettingsSection(AppModel app)
    {
        center = app.Bypass;
        settings = app.Settings;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += (_, _) => settings.PropertyChanged -= OnSettingsChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        settings.PropertyChanged += OnSettingsChanged;
        updating = true;
        BlockAdsSwitch.IsOn = settings.BypassBlockAds;
        AutoOpenSwitch.IsOn = settings.BypassAutoOpen;
        KeepLargestBox.SelectedIndex = Math.Clamp(settings.BypassKeepLargest, 0, 5);
        HostsBox.Text = string.Join("\r", settings.ProtectorHosts);
        updating = false;
        BuildServices();
        BuildKeys();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        updating = true;
        switch (e.PropertyName)
        {
            case nameof(AppSettings.BypassOrder) or nameof(AppSettings.BypassDisabled):
                BuildServices();
                break;
            case nameof(AppSettings.BypassBlockAds):
                BlockAdsSwitch.IsOn = settings.BypassBlockAds;
                break;
            case nameof(AppSettings.BypassAutoOpen):
                AutoOpenSwitch.IsOn = settings.BypassAutoOpen;
                break;
            case nameof(AppSettings.BypassKeepLargest):
                KeepLargestBox.SelectedIndex = Math.Clamp(settings.BypassKeepLargest, 0, 5);
                break;
        }
        updating = false;
    }

    // MARK: Services

    private void BuildServices()
    {
        ServiceList.Children.Clear();
        var providers = center.Providers;
        for (int index = 0; index < providers.Count; index++)
        {
            var provider = providers[index];
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = provider.Name });
            text.Children.Add(new TextBlock { Text = provider.Note, Style = Named("SecondaryTextStyle") });
            grid.Children.Add(text);

            var toggle = new ToggleSwitch
            {
                IsOn = !settings.BypassDisabled.Contains(provider.Id),
                OnContent = "",
                OffContent = "",
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(toggle, $"Use {provider.Name}");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, provider.Name);
            toggle.Toggled += (_, _) =>
            {
                if (!updating) center.SetEnabled(provider, toggle.IsOn);
            };
            Grid.SetColumn(toggle, 1);
            grid.Children.Add(toggle);

            var up = MoveButton("", "Move up", index > 0, () => center.Move(provider, -1));
            Grid.SetColumn(up, 2);
            grid.Children.Add(up);
            var down = MoveButton("", "Move down", index < providers.Count - 1, () => center.Move(provider, 1));
            Grid.SetColumn(down, 3);
            grid.Children.Add(down);

            ServiceList.Children.Add(new Border { Style = Named("CardStyle"), Child = grid });
        }
    }

    private static Button MoveButton(string glyph, string name, bool enabled, Action action)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 12 },
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            IsEnabled = enabled,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        ToolTipService.SetToolTip(button, name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
        button.Click += (_, _) => action();
        return button;
    }

    // MARK: Keys

    private void BuildKeys()
    {
        KeyList.Children.Clear();
        foreach (var provider in center.Providers.Where(p => p.NeedsKey)) KeyList.Children.Add(KeyField(provider));
    }

    /// The key of one service: saved in the Credential Manager, or removed. A refused read is
    /// shown, and the service stays off.
    private Border KeyField(BypassProvider provider)
    {
        var box = new PasswordBox { PlaceholderText = provider.Name, VerticalAlignment = VerticalAlignment.Center };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, $"{provider.Name} key");
        var save = new Button { Content = "Save", IsEnabled = false, VerticalAlignment = VerticalAlignment.Center };
        var remove = new Button { Content = "Remove", VerticalAlignment = VerticalAlignment.Center };
        var error = new TextBlock
        {
            Style = Named("SecondaryTextStyle"),
            Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"],
            Visibility = Visibility.Collapsed,
        };
        void ShowReadError(string? message)
        {
            error.Text = message is null ? "" : $"The Windows Credential Manager did not give the saved key, so this service is off. {message}";
            error.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        }
        try
        {
            box.Password = center.LoadKey(provider) ?? "";
            ShowReadError(null);
        }
        catch (Exception failure)
        {
            ShowReadError(failure.Message);
        }
        bool saved = false;
        void Save()
        {
            if (box.Password.Length == 0) return;
            saved = center.SetKey(box.Password, provider);
            save.Content = saved ? "Saved" : "Save";
            if (saved) ShowReadError(null);
        }
        box.PasswordChanged += (_, _) =>
        {
            save.IsEnabled = box.Password.Length > 0;
            if (saved)
            {
                saved = false;
                save.Content = "Save";
            }
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            Save();
        };
        save.Click += (_, _) => Save();
        remove.Click += (_, _) =>
        {
            // The field clears only when the key is really gone.
            if (!center.SetKey(null, provider)) return;
            box.Password = "";
            saved = false;
            save.Content = "Save";
            ShowReadError(null);
        };

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new TextBlock { Text = provider.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(box, 1);
        grid.Children.Add(box);
        Grid.SetColumn(save, 2);
        grid.Children.Add(save);
        Grid.SetColumn(remove, 3);
        grid.Children.Add(remove);
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(grid);
        stack.Children.Add(error);
        return new Border { Style = Named("CardStyle"), Child = stack };
    }

    // MARK: Web pages and links

    private void OnBlockAdsToggled(object sender, RoutedEventArgs e)
    {
        // The center applies the change to the open web views.
        if (!updating) settings.BypassBlockAds = BlockAdsSwitch.IsOn;
    }

    private void OnAutoOpenToggled(object sender, RoutedEventArgs e)
    {
        if (!updating) settings.BypassAutoOpen = AutoOpenSwitch.IsOn;
    }

    private void OnKeepLargestChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && KeepLargestBox.SelectedIndex >= 0) settings.BypassKeepLargest = KeepLargestBox.SelectedIndex;
    }

    private void OnHostsChanged(object sender, TextChangedEventArgs e)
    {
        if (updating) return;
        settings.ProtectorHosts = HostsBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(h => h.Trim().ToLowerInvariant())
            .Where(h => h.Length > 0)
            .ToList();
    }

    private void OnResetHosts(object sender, RoutedEventArgs e)
        => HostsBox.Text = string.Join("\r", LinkSorter.DefaultProtectorHosts);

    private static Style Named(string key) => (Style)Application.Current.Resources[key];
}
