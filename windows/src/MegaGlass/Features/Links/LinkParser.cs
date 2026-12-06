// SPDX-License-Identifier: GPL-3.0-only
using System.Text.RegularExpressions;

namespace MegaGlass.Features.Links;

/// Finds MEGA file and folder links in any text, in every form that MEGA has used.
public static partial class LinkParser
{
    // mega:// links have the same paths as web links, and the same boundary before them.
    // Sites can add a query (tracking parameters) between the handle and the key.
    [GeneratedRegex(@"(?<![A-Za-z0-9_./:@-])(?:(?:https?://)?(?:www\.)?mega\.(?:nz|co\.nz|app|io)/|mega://)(?:(?:file|folder)/[A-Za-z0-9_-]+(?:\?[A-Za-z0-9_.~%=&+-]*)?(?:#[A-Za-z0-9_-]+)?(?:/(?:file|folder)/[A-Za-z0-9_-]+)?|#[!FP]*![A-Za-z0-9_!-]+)",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    [GeneratedRegex(@"\?[^#]*")]
    private static partial Regex Query();

    [GeneratedRegex(@"(?:file|folder)/|#[!FP]*!", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PathStart();

    /// The links in the text, in order, each item once (see `Identity`). Every link becomes an
    /// https://mega.nz address.
    public static List<(string Link, LinkKind Kind)> Links(string text)
    {
        var result = new List<(string, LinkKind)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Pattern().Matches(text))
        {
            // The query goes; the key after it stays.
            string link = Query().Replace(match.Value, "", 1);
            // The pattern takes any case, but the rest of the app (and MEGA) reads "file/",
            // "folder/", "#F!" and "#P!" in one case only. Handles and keys keep their case.
            link = PathStart().Replace(link, m => m.Value[0] == '#' ? m.Value.ToUpperInvariant() : m.Value.ToLowerInvariant(), 1);
            if (link.StartsWith("mega://", StringComparison.OrdinalIgnoreCase))
            {
                link = "https://mega.nz/" + link["mega://".Length..];
            }
            else if (!link.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                link = "https://" + link;
            }
            if (!seen.Add(Identity(link))) continue;
            result.Add((link, Kind(link)));
        }
        return result;
    }

    /// The same file or folder in any form of its link: the host, and the old forms
    /// "#F!handle!key" and "#!handle!key", do not count.
    public static string Identity(string link)
    {
        var start = PathStart().Match(link);
        if (!start.Success) return link;
        string path = link[start.Index..];
        if (start.Value[0] != '#') return start.Value.ToLowerInvariant() + path[start.Length..];
        foreach (var (old, form) in OldForms)
        {
            if (!path.StartsWith(old, StringComparison.OrdinalIgnoreCase)) continue;
            string rest = path[old.Length..];
            int bang = rest.IndexOf('!');
            return bang < 0 ? form + rest : form + rest[..bang] + "#" + rest[(bang + 1)..];
        }
        return path;
    }

    private static readonly (string Old, string New)[] OldForms = [("#F!", "folder/"), ("#!", "file/")];

    public static LinkKind Kind(string link)
        => link.Contains("/folder/", StringComparison.OrdinalIgnoreCase) || link.Contains("#f!", StringComparison.OrdinalIgnoreCase)
            ? LinkKind.Folder : LinkKind.File;

    public static bool IsPasswordProtected(string link) => link.Contains("#P!", StringComparison.OrdinalIgnoreCase);
}

/// Sorts text from any source (clipboard, mega:// links, drag and drop, the browser router) into
/// MEGA links, which open at once, and link-protector links, which go to Bypass.
public static partial class LinkSorter
{
    public sealed record Result
    {
        public List<string> Mega { get; init; } = [];
        public List<string> Protected { get; init; } = [];
        public bool IsEmpty => Mega.Count == 0 && Protected.Count == 0;

        public void Add(Result other)
        {
            // The same file in another form of its link (old and new form, another host) counts once.
            var known = Mega.Select(LinkParser.Identity).ToHashSet(StringComparer.Ordinal);
            foreach (var link in other.Mega.ToList()) if (known.Add(LinkParser.Identity(link))) Mega.Add(link);
            foreach (var link in other.Protected.ToList()) if (!Protected.Contains(link)) Protected.Add(link);
        }
    }

    [GeneratedRegex(@"https?://[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();

    /// `protectorHosts`: hosts that count as link protectors (the user can edit them).
    /// `allWebLinks`: send every non-MEGA web link to Bypass (for explicit bypass requests).
    public static Result Sort(string text, IReadOnlySet<string> protectorHosts, bool allWebLinks = false)
    {
        var result = new Result { Mega = [.. LinkParser.Links(text).Select(l => l.Link)] };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in UrlPattern().Matches(text))
        {
            string link = match.Value.Trim('.', ',', ';', ')', ']', '}', '>');
            if (!Uri.TryCreate(link, UriKind.Absolute, out var url) || HostOf(url) is not { } host || IsMega(host)
                || !seen.Add(link)) continue;
            if (allWebLinks || (Matches(host, protectorHosts) && IsLocker(url))) result.Protected.Add(link);
        }
        return result;
    }

    /// One address from another app: a mega:// link, or a web link when MegaGlass is the
    /// default browser. Only the address itself counts, not links in its query, and a
    /// mega:// address never goes to Bypass.
    public static Result Incoming(Uri url, IReadOnlySet<string> protectorHosts)
    {
        string address = url.OriginalString.Trim();
        return Incoming(address.Length > 0 ? address : url.AbsoluteUri, protectorHosts);
    }

    /// The same for an address as text.
    public static Result Incoming(string address, IReadOnlySet<string> protectorHosts)
    {
        var result = new Result();
        address = address.Trim();
        int colon = address.IndexOf(':');
        string scheme = colon > 0 ? address[..colon].ToLowerInvariant() : "";
        switch (scheme)
        {
            case "mega":
                // Uri writes "mega://#!handle!key" as "mega:///#!handle!key": the slashes do not count.
                string path = "mega://" + address[(colon + 1)..].TrimStart('/');
                result.Mega.AddRange(LinkParser.Links(path).Take(1).Select(l => l.Link));
                break;
            case "http" or "https":
                if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || HostOf(url) is not { } host) break;
                if (IsMega(host))
                {
                    result.Mega.AddRange(LinkParser.Links(address).Take(1).Select(l => l.Link));
                }
                else if (Matches(host, protectorHosts) && IsLocker(url))
                {
                    result.Protected.Add(address);
                }
                break;
        }
        return result;
    }

    private static string? HostOf(Uri url) => url.Host is { Length: > 0 } host ? host.ToLowerInvariant() : null;

    /// The home page and the account, login and password pages of a protector site are
    /// not links to bypass: their addresses can hold tokens.
    public static bool IsLocker(Uri url)
    {
        var parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => Uri.UnescapeDataString(p).ToLowerInvariant()).ToList();
        return parts.Count > 0 && !parts.Any(AccountPages.Contains);
    }

    private static readonly HashSet<string> AccountPages =
    [
        "login", "logout", "signin", "sign-in", "signup", "sign-up", "register", "auth", "oauth",
        "account", "accounts", "dashboard", "settings", "profile", "password", "reset-password",
        "forgot-password", "verify", "admin", "api",
    ];

    private static readonly string[] MegaHosts = ["mega.nz", "mega.co.nz", "mega.app", "mega.io"];

    public static bool IsMega(string host) => MegaHosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal));

    public static bool Matches(string host, IReadOnlySet<string> hosts)
        => hosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal));

    public static readonly IReadOnlyList<string> DefaultProtectorHosts =
    [
        "rapid-links.net", "speedy-links.com", "best-links.org", "fast-links.org", "ultra-links.net",
        "free-content.pro", "free-leaks.com", "mdlinkshub.com", "link-direct.pro", "linkvertise.com",
        "link-to.net", "link-center.net", "link-hub.net", "link-target.net", "direct-link.net",
        "file-link.net", "up-to-down.net", "loot-link.com", "lootdest.org", "lootdest.info",
        "lootlabs.gg", "links-loot.com", "loot-links.com", "work.ink", "workink.net", "ouo.io",
        "ouo.press", "shrinkme.io", "shrinkearn.com", "exe.io", "fc.lc", "adfoc.us", "sub2unlock.com",
        "sub2unlock.net", "rekonise.com", "mboost.me", "boost.ink", "bstlar.com", "lockr.so",
        "paster.so", "keeplinks.org", "linkshortify.com", "gplinks.co", "shrtco.de", "adshnk.com",
        "social-unlock.com",
    ];
}

/// The text of copied links: with the key in the link, the key on its own line, or the
/// password-protected links.
public static class LinkPresentation
{
    public static List<string> Lines(IReadOnlyList<string> links, IReadOnlyList<string> protectedLinks, bool usePassword, bool separateKey)
    {
        if (usePassword) return [.. protectedLinks];
        if (!separateKey) return [.. links];
        return [.. links.SelectMany(link =>
        {
            var parts = Split(link);
            return parts.Length == 2 ? new[] { parts[0], "Key: " + parts[1] } : [link];
        })];
    }

    public static List<string> WithoutKeys(IReadOnlyList<string> links)
        => [.. links.Select(link => Split(link) is [var first, ..] ? first : link)];

    public static List<string> Keys(IReadOnlyList<string> links)
        => [.. links.Select(Split).Where(parts => parts.Length == 2).Select(parts => parts[1])];

    private static string[] Split(string link) => link.Split('#', 2, StringSplitOptions.RemoveEmptyEntries);
}
