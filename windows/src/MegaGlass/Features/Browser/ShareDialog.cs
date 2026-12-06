// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace MegaGlass.Features.Browser;

/// Shares a folder with people by email, and lists who has access.
internal sealed partial class ShareDialog : ContentDialog
{
    private readonly AppModel app;
    private readonly NodeItem item;
    private readonly TextBox email = new() { PlaceholderText = "Email", InputScope = Scope(InputScopeNameValue.EmailSmtpAddress) };
    private readonly ComboBox access = new() { Width = 160 };
    private readonly Button share = new() { Content = "Share", Style = Res<Style>("AccentButtonStyle") };
    private readonly StackPanel shares = new() { Spacing = 2 };
    private readonly Border sharesBox;
    /// A failure shows here: an alert of the window waits until this dialog closes.
    private readonly InfoBar failure = new() { Severity = InfoBarSeverity.Error, IsClosable = true, IsOpen = false };
    private bool busy;

    private static readonly int[] Levels = [ShareAccess.Read, ShareAccess.ReadWrite, ShareAccess.Full];

    public ShareDialog(AppModel app, NodeItem item)
    {
        this.app = app;
        this.item = item;
        Title = $"Share “{item.Name}”";
        CloseButtonText = "Done";
        DefaultButton = ContentDialogButton.Close;

        AutomationProperties.SetName(email, "Email");
        foreach (int level in Levels) access.Items.Add(ShareAccess.Title(level));
        access.SelectedIndex = 0;
        AutomationProperties.SetName(access, "Access");
        share.IsEnabled = false;
        email.TextChanged += (_, _) => share.IsEnabled = CanShare;
        email.KeyDown += OnEmailKeyDown;
        share.Click += (_, _) => Share().Forget();

        var form = new Grid { ColumnSpacing = 8 };
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(access, 1);
        Grid.SetColumn(share, 2);
        form.Children.Add(email);
        form.Children.Add(access);
        form.Children.Add(share);

        sharesBox = new Border
        {
            Style = Res<Style>("CardStyle"),
            Padding = new Thickness(4),
            Visibility = Visibility.Collapsed,
            Child = new ScrollViewer { MaxHeight = 200, Content = shares },
        };

        Content = new StackPanel
        {
            Width = 480,
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = "People you share with can see the folder with end-to-end encryption.",
                    Style = Res<Style>("SecondaryTextStyle"),
                },
                failure,
                form,
                sharesBox,
            },
        };
        Opened += (_, _) =>
        {
            email.Focus(FocusState.Programmatic);
            Load().Forget();
        };
    }

    private static T Res<T>(string key) => (T)Application.Current.Resources[key];

    private static InputScope Scope(InputScopeNameValue value) => new() { Names = { new InputScopeName(value) } };

    private string Address => email.Text.Trim();

    private bool CanShare => !busy && Address.Contains('@');

    private void OnEmailKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        // Enter shares; it must not close the dialog.
        e.Handled = true;
        if (CanShare) Share().Forget();
    }

    private async Task Share()
    {
        if (!CanShare) return;
        busy = true;
        share.IsEnabled = false;
        failure.IsOpen = false;
        string address = Address;
        try
        {
            int level = Levels[Math.Clamp(access.SelectedIndex, 0, Levels.Length - 1)];
            // A folder that was never shared has no share key, and the share then fails with EKEY.
            await app.Engine.OpenShareDialog(item.Id);
            await app.Engine.Share(item.Id, address, level);
            // The address stays in the field when the share failed.
            email.Text = "";
            app.Notify($"Shared with {address}", Glyphs.People);
            await Load();
        }
        catch (Exception error)
        {
            Fail("The folder was not shared", error.Message);
        }
        finally
        {
            busy = false;
            share.IsEnabled = CanShare;
        }
    }

    private async Task Remove(string address)
    {
        failure.IsOpen = false;
        try
        {
            await app.Engine.Share(item.Id, address, ShareAccess.Unknown);
            app.Notify("Access removed", Glyphs.People);
        }
        catch (Exception error)
        {
            Fail("The access was not removed", error.Message);
        }
        await Load();
    }

    private void Fail(string title, string message)
    {
        failure.Title = title;
        failure.Message = message;
        failure.IsOpen = true;
    }

    private async Task Load()
    {
        var engine = app.Engine;
        ulong handle = item.Id;
        // The share list takes the engine lock: not on the UI thread.
        List<(string Email, int Access, bool Pending)> list;
        try { list = await EngineQueue.Run(() => engine.SharesNow(handle)); }
        catch (Exception) { list = []; }
        shares.Children.Clear();
        foreach (var entry in list) shares.Children.Add(Row(entry.Email, entry.Access, entry.Pending));
        sharesBox.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private UIElement Row(string address, int level, bool pending)
    {
        var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(8, 4, 4, 4) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // A grid: in a horizontal StackPanel a long address is not trimmed, and "Pending" goes out of view.
        var name = new Grid
        {
            ColumnSpacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } },
        };
        var addressText = new TextBlock { Text = address, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTipService.SetToolTip(addressText, address);
        name.Children.Add(addressText);
        if (pending)
        {
            var mark = new TextBlock { Text = "Pending", Style = Res<Style>("SecondaryTextStyle"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(mark, 1);
            name.Children.Add(mark);
        }
        var levelText = new TextBlock { Text = ShareAccess.Title(level), Style = Res<Style>("SecondaryTextStyle"), VerticalAlignment = VerticalAlignment.Center };
        var remove = new Button
        {
            Content = new FontIcon { Glyph = Glyphs.Cancel, FontSize = 12 },
            Padding = new Thickness(8),
            Background = Res<Microsoft.UI.Xaml.Media.Brush>("SubtleFillColorTransparentBrush"),
            BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetName(remove, $"Remove access for {address}");
        ToolTipService.SetToolTip(remove, "Remove access");
        remove.Click += (_, _) => Remove(address).Forget();

        Grid.SetColumn(name, 1);
        Grid.SetColumn(levelText, 2);
        Grid.SetColumn(remove, 3);
        row.Children.Add(new FontIcon { Glyph = Glyphs.Contact, FontSize = 16, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(name);
        row.Children.Add(levelText);
        row.Children.Add(remove);
        return row;
    }
}
