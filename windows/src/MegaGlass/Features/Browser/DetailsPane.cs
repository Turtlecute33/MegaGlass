// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MegaGlass.Features.Browser;

/// The details of the selection, as the details pane of File Explorer (Alt+Shift+P).
internal sealed partial class DetailsPane : UserControl
{
    private readonly AppModel app;
    private readonly BrowserModel model;
    private readonly StackPanel body = new() { Padding = new Thickness(16), Spacing = 14 };
    /// The picture stays in the tree: removing it would stop its thumbnail load.
    private readonly Grid picture = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel info = new() { Spacing = 14 };
    private readonly NodeIcon icon = new(120, 14) { HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Image preview = new() { Stretch = Stretch.Uniform, MaxHeight = 260 };
    private readonly Border previewFrame;
    private CancellationTokenSource? loading;
    private ulong[] shown = [];
    private NodeItem? iconItem;

    // Read for the shown item.
    private ImageSource? previewImage;
    private FolderInfo? folderInfo;
    private int versionCount;
    private string? path;

    public DetailsPane(AppModel app, BrowserModel model)
    {
        this.app = app;
        this.model = model;
        previewFrame = new Border { CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Center, Child = preview };
        picture.Children.Add(icon);
        picture.Children.Add(previewFrame);
        body.Children.Add(picture);
        body.Children.Add(info);
        Content = new ScrollViewer { Content = body, HorizontalScrollMode = ScrollMode.Disabled };
        AutomationProperties.SetName(this, "Details");
        Unloaded += (_, _) =>
        {
            // Not when the pane came back already (Unloaded can arrive after the next Loaded).
            if (IsLoaded) return;
            loading?.Cancel();
            loading = null;
            shown = [];
            iconItem = null;
        };
    }

    /// Shows the selection of the browser. Reads more about a single item when the selection
    /// changes; a change of the item itself (a rename) shows at once.
    public void Update()
    {
        var items = model.SelectedItems;
        var ids = items.Select(i => i.Id).ToArray();
        if (!ids.SequenceEqual(shown))
        {
            shown = ids;
            Load(items).Forget();
        }
        Render(items);
    }

    private void Render(IReadOnlyList<NodeItem> items)
    {
        info.Children.Clear();
        picture.Visibility = items.Count == 1 ? Visibility.Visible : Visibility.Collapsed;
        if (items.Count == 1)
        {
            Single(items[0]);
        }
        else if (items.Count > 1)
        {
            var stack = new StackPanel { Spacing = 10, Margin = new Thickness(0, 40, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(new FontIcon { Glyph = BrowserGlyphs.Stack, FontSize = 44, Opacity = 0.7 });
            stack.Children.Add(new TextBlock { Text = $"{items.Count} items", Style = Res("SubtitleTextBlockStyle"), HorizontalAlignment = HorizontalAlignment.Center });
            stack.Children.Add(new TextBlock
            {
                Text = Format.Bytes(items.Sum(i => i.Size)),
                Style = Res("SecondaryTextStyle"),
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            info.Children.Add(stack);
        }
        else
        {
            info.Children.Add(new TextBlock
            {
                Text = "Select an item to see its details.",
                Style = Res("SecondaryTextStyle"),
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 40, 0, 0),
            });
        }
    }

    private void Single(NodeItem item)
    {
        preview.Source = previewImage;
        previewFrame.Visibility = previewImage is null ? Visibility.Collapsed : Visibility.Visible;
        icon.Visibility = previewImage is null ? Visibility.Visible : Visibility.Collapsed;
        if (previewImage is null && !Equals(iconItem, item))
        {
            iconItem = item;
            icon.Show(item, model.Engine.Thumbnails);
        }

        var title = new StackPanel { Spacing = 4 };
        title.Children.Add(new TextBlock
        {
            Text = item.Name,
            Style = Res("BodyStrongTextBlockStyle"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });
        var summary = new List<string> { item.KindTitle };
        if (item.Duration > 0) summary.Add(Format.Playtime(item.Duration));
        if (!item.IsFolder) summary.Add(Format.Bytes(item.Size));
        title.Children.Add(new TextBlock { Text = string.Join(" · ", summary), Style = Res("SecondaryTextStyle") });
        info.Children.Add(title);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(Action(Glyphs.Download, "Download", () => app.Download([item.Id], model.Engine).Forget()));
        if (!model.IsFolderLink && !model.IsRubbish)
        {
            buttons.Children.Add(Action(Glyphs.Link, "Copy link", () => app.CopyLinks([item.Id]).Forget()));
        }
        info.Children.Add(buttons);

        var rows = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        rows.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void Row(string label, string value)
        {
            int index = rows.RowDefinitions.Count;
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = new TextBlock { Text = label, Style = Res("SecondaryTextStyle"), TextWrapping = TextWrapping.NoWrap, HorizontalAlignment = HorizontalAlignment.Right };
            var text = new TextBlock
            {
                Text = value,
                Style = Res("CaptionTextBlockStyle"),
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 3,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true,
            };
            Grid.SetRow(name, index);
            Grid.SetRow(text, index);
            Grid.SetColumn(text, 1);
            rows.Children.Add(name);
            rows.Children.Add(text);
        }
        if (folderInfo is { } folder)
        {
            Row("Contains", $"{Count(folder.Files, "file", "files")}, {Count(folder.Folders, "folder", "folders")}");
            Row("Size", Format.Bytes(folder.CurrentSize));
            if (folder.Versions > 0) Row("Versions", folder.Versions.ToString());
        }
        else if (!item.IsFolder)
        {
            Row("Size", Format.Bytes(item.Size));
        }
        if (item.Duration > 0) Row("Length", Format.Playtime(item.Duration));
        Row("Date modified", Format.Date(item.Modified));
        Row("Date created", Format.Date(item.Created));
        if (versionCount > 1) Row("Versions", versionCount.ToString());
        if (path is { } location) Row("Location", location);
        if (item.IsExported) Row("Link", "Public link on");
        if (item.IsOutShare) Row("Sharing", "Shared with contacts");
        if (item.IsInShare) Row("Sharing", "Shared with you");
        info.Children.Add(new TextBlock { Text = "Details", Style = Res("BodyStrongTextBlockStyle"), Margin = new Thickness(0, 4, 0, 0) });
        info.Children.Add(rows);
    }

    private static string Count(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";

    private static Button Action(string glyph, string title, Action action)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14 });
        content.Children.Add(new TextBlock { Text = title });
        var button = new Button { Content = content };
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) => action();
        return button;
    }

    private static Style Res(string key) => (Style)Application.Current.Resources[key];

    private async Task Load(IReadOnlyList<NodeItem> items)
    {
        loading?.Cancel();
        previewImage = null;
        folderInfo = null;
        versionCount = 0;
        path = null;
        if (items.Count != 1) return;
        var cancel = loading = new CancellationTokenSource();
        var token = cancel.Token;
        var item = items[0];
        var engine = model.Engine;
        ulong handle = item.Id;
        try
        {
            var details = await EngineQueue.Run(() =>
            {
                using var node = engine.NodeNow(handle);
                if (node is null) return ((string?)null, 0);
                var snapshot = node.Snapshot();
                string? parent = snapshot.ParentHandle == Native.InvalidHandle ? null : engine.NodePathNow(snapshot.ParentHandle);
                return (parent, snapshot.IsFolder ? 0 : engine.VersionCountNow(handle));
            });
            if (token.IsCancellationRequested) return;
            path = details.Item1 is { } text ? LocalFileSafety.DisplayName(text) : null;
            versionCount = details.Item2;
            Rerender();
            if (item.IsFolder)
            {
                var result = await engine.FolderInfo(handle).WaitAsync(token);
                if (token.IsCancellationRequested || result.Payload is not FolderInfo info) return;
                folderInfo = info;
                Rerender();
            }
            else if (item.HasPreview)
            {
                string? file = await engine.Thumbnails.Preview(handle, cancellation: token);
                if (file is null || token.IsCancellationRequested) return;
                var image = await ImageCache.DecodeOnce(engine.Thumbnails, file, 640);
                if (image is null || token.IsCancellationRequested) return;
                previewImage = image;
                Rerender();
            }
        }
        catch (Exception)
        {
            // The details stay as they are: the item went away, or the folder info failed.
        }
        finally
        {
            if (loading == cancel) loading = null;
        }
    }

    private void Rerender() => Render(model.SelectedItems);
}
