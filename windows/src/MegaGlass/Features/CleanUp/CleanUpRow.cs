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
    public CleanUpRow(CleanUpCandidate item)
    {
        Item = item;
        Icon = FileIcons.Icon(item.Name, isFolder: false);
        SizeText = Format.Bytes(item.Size);
        LengthText = item.Kind.IsStreamable() && item.Duration > 0 ? Format.Playtime(item.Duration) : "";
    }

    public CleanUpCandidate Item { get; }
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
