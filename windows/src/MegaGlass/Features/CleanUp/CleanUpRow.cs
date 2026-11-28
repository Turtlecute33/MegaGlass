// SPDX-License-Identifier: GPL-3.0-only
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace MegaGlass.Features.CleanUp;

/// One match in the result list. UI thread (the icon).
public sealed partial class CleanUpRow : ObservableObject
{
    public CleanUpRow(CleanUpCandidate item, CleanUpCandidate? original = null)
    {
        Item = item;
        Original = original;
        CopyText = original is null ? "" : "Copy of " + original.RelativePath;
        Icon = FileIcons.Icon(item.Name, isFolder: false);
        SizeText = Format.Bytes(item.Size);
        LengthText = item.Length is { } length ? Format.Playtime(length) : "";
    }

    public CleanUpCandidate Item { get; }
    /// The file that stays, when this row is a copy; otherwise null.
    public CleanUpCandidate? Original { get; }
    public string CopyText { get; }
    public Visibility CopyVisibility => Original is null ? Visibility.Collapsed : Visibility.Visible;
    public string Name => Item.Name;
    public string Folder => Item.Folder;
    public Visibility FolderVisibility => Item.Folder.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public ImageSource? Icon { get; }
    public string SizeText { get; }
    public string LengthText { get; }

    /// Nullable, as the check box needs. It is never null.
    [ObservableProperty] public partial bool? Checked { get; set; } = true;

    public bool IsOn => Checked == true;
}
