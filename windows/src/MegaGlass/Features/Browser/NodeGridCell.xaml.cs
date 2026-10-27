// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace MegaGlass.Features.Browser;

public sealed partial class NodeGridCell : UserControl
{
    public NodeGridCell()
    {
        InitializeComponent();
    }

    /// The size of a cell for an icon size (settings.GridSize): the picture, the padding and
    /// two lines of text.
    public static Size CellSize(double gridSize) => new(gridSize, IconSize(gridSize) + 16 + 6 + 40);

    private static double IconSize(double gridSize) => Math.Max(48, gridSize - 28);

    public void Show(NodeItem item, ThumbnailStore? store, double gridSize)
    {
        Icon.IconSize = IconSize(gridSize);
        Icon.Show(item, store);
        Badges.Show(item);
        BadgeBack.Visibility = Badges.Visibility;
        Duration.Show(item.Duration);
        NameText.Text = item.Name;
        ToolTipService.SetToolTip(this, item.Name);
    }

    public void Recycle() => Icon.Clear();
}
