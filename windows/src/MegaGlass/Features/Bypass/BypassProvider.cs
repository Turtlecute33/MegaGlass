// SPDX-License-Identifier: GPL-3.0-only
namespace MegaGlass.Features.Bypass;

/// A bypass service with an HTTP API: no web page, no captcha, no user action.
/// `Endpoint`: {url} is the encoded link (GET). `KeyHeader`: header for the key, or null for
/// keyless APIs. `Headers`: extra headers that the service's own page sends.
public sealed record BypassAPI(
    BypassAPI.HttpMethodKind Method,
    string Endpoint,
    string? KeyHeader,
    bool Bearer,
    IReadOnlyDictionary<string, string> Headers)
{
    public enum HttpMethodKind { Get, PostJson }
}

public enum BypassProviderKind
{
    Api,
    /// Web page in the private panel: the app fills the link in and presses the button.
    Page,
    /// Last resort: the page of the link itself, with you.
    Direct,
}

/// One bypass service.
public sealed record BypassProvider(string Id, string Name, string Note)
{
    public BypassProviderKind Kind { get; init; }
    public BypassAPI? Api { get; init; }
    /// Start address of page services. {url} is the encoded link.
    public string Start { get; init; } = "";
    public string? Input { get; init; }
    public string? Submit { get; init; }
    public string? Result { get; init; }
    /// Link hosts that this service does not resolve (it is skipped for them).
    public IReadOnlySet<string> Unsupported { get; init; } = new HashSet<string>();
    /// Time limit of one API call, in seconds.
    public double Timeout { get; init; } = 60;
    /// Runs only in the last step, in the panel with you (never in the background).
    public bool WithYouOnly { get; init; }

    public string? Host
        => Uri.TryCreate(Start.Replace("{url}", "x"), UriKind.Absolute, out var url) && url.Host.Length > 0 ? url.Host : null;

    public bool NeedsKey => Api?.KeyHeader is not null;
    public bool IsAPI => Kind == BypassProviderKind.Api;

    /// Equality by ID: a service is the same service whatever its settings.
    public bool Equals(BypassProvider? other) => other is not null && other.Id == Id;
    public override int GetHashCode() => Id.GetHashCode(StringComparison.Ordinal);

    private static BypassProvider MakeApi(string id, string name, BypassAPI api, string note,
                                          IReadOnlySet<string>? unsupported = null, double timeout = 60)
        => new(id, name, note)
        {
            Kind = BypassProviderKind.Api,
            Api = api,
            Start = api.Endpoint,
            Unsupported = unsupported ?? new HashSet<string>(),
            Timeout = timeout,
        };

    /// Admaven lockers; few services resolve them.
    public static readonly IReadOnlySet<string> Admaven = new HashSet<string>
    {
        "rapid-links.net", "speedy-links.com", "best-links.org", "fast-links.org",
        "ultra-links.net", "free-content.pro", "free-leaks.com", "mdlinkshub.com",
    };

    public bool Supports(string link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var url) || url.Host.Length == 0) return true;
        return !BypassHosts.Matches(url.Host.ToLowerInvariant(), Unsupported);
    }

    private static Dictionary<string, string> Headers(params (string Name, string Value)[] pairs)
        => pairs.ToDictionary(p => p.Name, p => p.Value);

    public static readonly IReadOnlyList<BypassProvider> All =
    [
        new("izen.lol-userscript", "izen.lol (userscript page)",
            "First service of the last step, in the panel with you: the page of the official izen.lol userscript. Resolves Admaven. It uses your izen.lol key if you add one.")
        {
            Kind = BypassProviderKind.Page,
            Start = "https://izen.lol/userscript?url={url}&apikey={izenKey}&time=0",
            WithYouOnly = true,
        },
        MakeApi("rip.linkvertise.lol", "rip.linkvertise.lol",
            new BypassAPI(BypassAPI.HttpMethodKind.Get, "https://trw.lat/api/bypass?url={url}&mode=stream", null, false,
                          Headers(("Origin", "https://rip.linkvertise.lol"), ("Referer", "https://rip.linkvertise.lol/"))),
            "Free API, no key. The link goes to its API host, trw.lat.", timeout: 40),
        MakeApi("bypasskit", "BypassKit",
            new BypassAPI(BypassAPI.HttpMethodKind.PostJson, "https://bypasskit.co/api/bypass", null, false,
                          Headers(("Origin", "https://bypasskit.co"), ("Referer", "https://bypasskit.co/"))),
            "Free API, no key. Does not resolve Admaven.", unsupported: Admaven),
        MakeApi("izen-api", "izen.lol API",
            new BypassAPI(BypassAPI.HttpMethodKind.Get, "https://api.izen.lol/v1/bypass?url={url}", "x-api-key", false, Headers()),
            "API key from izen.lol. Lists Admaven (rapid-links, speedy-links) as supported."),
        MakeApi("bypass.vip-api", "bypass.vip API",
            new BypassAPI(BypassAPI.HttpMethodKind.Get, "https://api.bypass.vip/premium/bypass?url={url}", "x-api-key", false, Headers()),
            "Premium API key from bypass.vip."),
        MakeApi("link-bypass", "link-bypass.com API",
            new BypassAPI(BypassAPI.HttpMethodKind.PostJson, "https://link-bypass.com/api/v1/bypass", "X-API-Key", false, Headers()),
            "API key from link-bypass.com."),
        MakeApi("bypasslink.dev", "bypasslink.dev API",
            new BypassAPI(BypassAPI.HttpMethodKind.PostJson, "https://api.bypasslink.dev/v1/bypass", "Authorization", true, Headers()),
            "API token from bypasslink.dev."),
        MakeApi("bypass.tools-api", "bypass.tools API",
            new BypassAPI(BypassAPI.HttpMethodKind.PostJson, "https://api.bypass.tools/api/v1/bypass/direct", "x-api-key", false, Headers()),
            "API key from bypass.tools (pay as you go)."),
        new("bypass.city", "bypass.city", "Web page (captcha). Resolves Admaven lockers.")
        {
            Kind = BypassProviderKind.Page,
            Start = "https://bypass.city/bypass?bypass={url}",
        },
        new("bypass.tools", "bypass.tools", "Web page, in the background (Turnstile check).")
        {
            Kind = BypassProviderKind.Page,
            Start = "https://bypass.tools/",
            Input = "input[type=url]",
        },
        new("bypass.vip", "bypass.vip", "Web page (hCaptcha): only with you, at the end.")
        {
            Kind = BypassProviderKind.Page,
            Start = "https://bypass.vip/",
            Input = "#bypassInput",
            Submit = "#submitButton",
            WithYouOnly = true,
        },
        new("bypass.link", "bypass.link", "Web page (hCaptcha): only with you, at the end.")
        {
            Kind = BypassProviderKind.Page,
            Start = "https://bypass.link/",
            Input = "input[name=url], input[name=link], input[type=url], #generator input[type=text]:not([readonly])",
            Submit = "#gocaptcha, #generate-button",
            Result = "#bypass_link",
            WithYouOnly = true,
        },
        new("direct", "The page itself", "Last resort: you do the steps of the page in the panel; MEGA links are collected.")
        {
            Kind = BypassProviderKind.Direct,
        },
    ];
}

/// Host rules of Bypass: the same as the incoming-link rules (a host matches a domain or its subdomains).
internal static class BypassHosts
{
    private static readonly string[] megaHosts = ["mega.nz", "mega.co.nz", "mega.app", "mega.io"];

    public static bool IsMega(string host) => megaHosts.Any(m => host == m || host.EndsWith("." + m, StringComparison.Ordinal));

    public static bool Matches(string host, IEnumerable<string> hosts)
        => hosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal));
}
