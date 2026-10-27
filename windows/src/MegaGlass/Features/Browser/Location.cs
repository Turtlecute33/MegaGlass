// SPDX-License-Identifier: GPL-3.0-only
namespace MegaGlass.Features.Browser;

/// A place that a browser shows.
public abstract record Location
{
    public sealed record Folder(ulong Handle) : Location;
    public sealed record IncomingShares : Location;
    public sealed record OutgoingShares : Location;
    public sealed record PublicLinks : Location;
    public sealed record Favourites : Location;
    public sealed record Recents : Location;

    public static readonly Location Incoming = new IncomingShares();
    public static readonly Location Outgoing = new OutgoingShares();
    public static readonly Location Links = new PublicLinks();
    public static readonly Location Favourite = new Favourites();
    public static readonly Location Recent = new Recents();

    /// The key under which the view of this place is saved.
    public string ViewKey => this switch
    {
        Folder folder => folder.Handle.ToString(System.Globalization.CultureInfo.InvariantCulture),
        IncomingShares => "incomingShares",
        OutgoingShares => "outgoingShares",
        PublicLinks => "publicLinks",
        Favourites => "favourites",
        Recents => "recents",
        _ => "",
    };
}

public enum SortKey { Name, Size, Modified, Kind }

public static class SortKeys
{
    // MegaApi::ORDER_*
    public const int OrderNone = 0, OrderDefaultAsc = 1, OrderDefaultDesc = 2, OrderSizeAsc = 3, OrderSizeDesc = 4,
        OrderModificationAsc = 7, OrderModificationDesc = 8;

    public static string Title(this SortKey key) => key switch
    {
        SortKey.Name => "Name",
        SortKey.Size => "Size",
        SortKey.Modified => "Date modified",
        SortKey.Kind => "Type",
        _ => "",
    };

    public static string Saved(this SortKey key) => key.ToString().ToLowerInvariant();

    public static SortKey? Parse(string value) => value switch
    {
        "name" => SortKey.Name,
        "size" => SortKey.Size,
        "modified" => SortKey.Modified,
        "kind" => SortKey.Kind,
        _ => null,
    };

    public static int EngineOrder(this SortKey key, bool ascending) => key switch
    {
        SortKey.Size => ascending ? OrderSizeAsc : OrderSizeDesc,
        SortKey.Modified => ascending ? OrderModificationAsc : OrderModificationDesc,
        _ => ascending ? OrderDefaultAsc : OrderDefaultDesc,
    };

    /// The engine has no Kind order. For Date modified it puts folders in name order, because
    /// MEGA keeps no modification time for folders; the app shows their creation date and sorts
    /// by it.
    public static bool SortsInApp(this SortKey key) => key is SortKey.Kind or SortKey.Modified;
}

public enum BrowserViewMode { List, Grid }

/// The view and sort that the user chose for one place.
public sealed record FolderView(BrowserViewMode? Mode, SortKey SortKey, bool Ascending)
{
    /// From the saved form, "grid size desc" ("default" for no view).
    public static FolderView? Parse(string saved)
    {
        var parts = saved.Split(' ');
        if (parts.Length != 3 || SortKeys.Parse(parts[1]) is not { } key || parts[2] is not ("asc" or "desc")) return null;
        BrowserViewMode? mode = parts[0] switch { "list" => BrowserViewMode.List, "grid" => BrowserViewMode.Grid, _ => null };
        return new FolderView(mode, key, parts[2] == "asc");
    }

    public string Saved => $"{Mode?.ToString().ToLowerInvariant() ?? "default"} {SortKey.Saved()} {(Ascending ? "asc" : "desc")}";
}

/// One part of the path above the list.
public sealed record Crumb(Location Location, string Title);
