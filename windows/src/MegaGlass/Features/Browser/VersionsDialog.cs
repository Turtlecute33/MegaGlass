// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MegaGlass.Features.Browser;

/// The versions of a file: download, restore or delete an older one.
internal sealed partial class VersionsDialog : ContentDialog
{
    private readonly AppModel app;
    private readonly NodeItem item;
    private readonly StackPanel rows = new() { Spacing = 2 };
    private readonly InfoBar failure = new() { Severity = InfoBarSeverity.Error, IsClosable = true, IsOpen = false };
    private readonly ProgressRing loading = new() { IsActive = true, Width = 24, Height = 24, Margin = new Thickness(0, 24, 0, 24) };

    public VersionsDialog(AppModel app, NodeItem item)
    {
        this.app = app;
        this.item = item;
        Title = $"Versions of “{item.Name}”";
        CloseButtonText = "Done";
        DefaultButton = ContentDialogButton.Close;
        Content = new StackPanel
        {
            Width = 480,
            Spacing = 10,
            Children =
            {
                failure,
                new Border
                {
                    Style = (Style)Application.Current.Resources["CardStyle"],
                    Padding = new Thickness(4),
                    Height = 300,
                    Child = new Grid { Children = { new ScrollViewer { Content = rows }, loading } },
                },
            },
        };
        Opened += (_, _) => Load().Forget();
    }

    private async Task Load()
    {
        var engine = app.Engine;
        ulong handle = item.Id;
        List<NodeItem> versions;
        try { versions = await EngineQueue.Run(() => engine.VersionsNow(handle)); }
        catch (Exception) { versions = []; }
        loading.Visibility = Visibility.Collapsed;
        rows.Children.Clear();
        for (int index = 0; index < versions.Count; index++) rows.Children.Add(Row(versions[index], index));
    }

    private UIElement Row(NodeItem version, int index)
    {
        bool current = index == 0;
        var row = new Grid { ColumnSpacing = 6, Padding = new Thickness(10, 6, 4, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = current ? "Current version" : Format.Date(version.Modified),
            FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal,
        });
        text.Children.Add(new TextBlock
        {
            Text = $"{Format.Bytes(version.Size)} · {Format.Date(version.Created)}",
            Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var download = IconButton(Glyphs.Download, "Download this version");
        download.Click += (_, _) => app.Download([version.Id], app.Engine).Forget();
        actions.Children.Add(download);
        if (!current)
        {
            var restore = new Button { Content = "Restore" };
            restore.Click += (_, _) => Restore(version).Forget();
            actions.Children.Add(restore);
            var delete = IconButton(Glyphs.Delete, "Delete this version");
            // A dialog cannot open another one: the question shows in a flyout.
            var confirm = new Button { Content = "Delete", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
            var flyout = new Flyout
            {
                Content = new StackPanel
                {
                    Width = 260,
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock { Text = "Delete this version permanently?", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Text = "You cannot undo this.", Style = (Style)Application.Current.Resources["SecondaryTextStyle"] },
                        confirm,
                    },
                },
            };
            confirm.Click += (_, _) =>
            {
                flyout.Hide();
                Delete(version).Forget();
            };
            delete.Flyout = flyout;
            actions.Children.Add(delete);
        }
        Grid.SetColumn(actions, 1);
        row.Children.Add(text);
        row.Children.Add(actions);
        return row;
    }

    private static Button IconButton(string glyph, string name)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 14 },
            Padding = new Thickness(8),
            Background = (Brush)Application.Current.Resources["SubtleFillColorTransparentBrush"],
            BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
        return button;
    }

    private async Task Restore(NodeItem version)
    {
        try
        {
            await app.Engine.RestoreVersion(version.Id);
            app.Notify("Version restored", Glyphs.Restore);
            Hide();
        }
        catch (Exception error)
        {
            failure.Title = "The version was not restored";
            failure.Message = error.Message;
            failure.IsOpen = true;
        }
    }

    private async Task Delete(NodeItem version)
    {
        // The failure shows here: an alert of the window waits until this dialog closes.
        try
        {
            failure.IsOpen = false;
            await app.Engine.RemoveVersion(version.Id);
        }
        catch (Exception error)
        {
            failure.Title = "The version was not deleted";
            failure.Message = error.Message;
            failure.IsOpen = true;
        }
        await Load();
    }
}
