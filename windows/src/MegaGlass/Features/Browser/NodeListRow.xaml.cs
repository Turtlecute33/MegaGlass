// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using Microsoft.UI.Xaml.Controls;

namespace MegaGlass.Features.Browser;

public sealed partial class NodeListRow : UserControl
{
    public NodeListRow()
    {
        InitializeComponent();
        Icon.IconSize = 20;
        // The full name of a name that does not fit.
        NameText.IsTextTrimmedChanged += (_, _) => ToolTipService.SetToolTip(NameText, NameText.IsTextTrimmed ? NameText.Text : null);
    }

    public void Show(NodeItem item, ThumbnailStore? store, ListColumns columns)
    {
        columns.Apply(Columns);
        Icon.Show(item, store);
        NameText.Text = item.Name;
        if (ToolTipService.GetToolTip(NameText) is not null) ToolTipService.SetToolTip(NameText, item.Name);
        Badges.Show(item);
        ModifiedText.Text = Format.Date(item.Modified);
        KindText.Text = item.KindTitle;
        SizeText.Text = item.SizeText;
        LengthText.Text = item.Duration > 0 ? Format.Playtime(item.Duration) : "";
    }

    public void ApplyColumns(ListColumns columns) => columns.Apply(Columns);

    public void Recycle() => Icon.Clear();
}
