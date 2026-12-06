// SPDX-License-Identifier: GPL-3.0-only
namespace MegaGlass.Features.Bypass;

/// Blocks the ad, pop-up and tracking networks in the Bypass web views (each request of a
/// page is checked before it goes out). Captchas, Cloudflare checks and the bypass services
/// are not on the list. Some lockers refuse to work with an ad blocker: Settings > Bypass
/// turns it off.
public static class AdBlocker
{
    /// Ad and pop-up networks of locker, paste and bypass pages, and the common ad servers.
    public static readonly IReadOnlyList<string> Hosts =
    [
        // Google ads and statistics
        "doubleclick.net", "googlesyndication.com", "googleadservices.com", "adservice.google.com",
        "googletagservices.com", "google-analytics.com",
        // Pop-under, push and redirect networks
        "popads.net", "popcash.net", "propellerads.com", "propellerclick.com", "onclickads.net", "onclkds.com",
        "onclickalgo.com", "adsterra.com", "adsterratech.com", "highperformanceformat.com", "highcpmrevenuegate.com",
        "profitableratecpmnetwork.com", "effectiveratecpm.com", "profitablegatecpm.com", "a-ads.com", "adcash.com",
        "acscdn.com", "exoclick.com", "exosrv.com", "exdynsrv.com", "magsrv.com", "juicyads.com", "trafficjunky.net",
        "trafficstars.com", "tsyndicate.com", "hilltopads.net", "clickadu.com", "monetag.com", "galaksion.com",
        "clickaine.com", "realsrv.com", "yllix.com", "cpmstar.com", "pubfuture.com", "bidvertiser.com",
        // Ad servers and content recommendation
        "adnxs.com", "criteo.com", "criteo.net", "pubmatic.com", "rubiconproject.com", "openx.net",
        "amazon-adsystem.com", "media.net", "adform.net", "smartadserver.com", "casalemedia.com", "33across.com",
        "sharethrough.com", "lijit.com", "indexww.com", "contextweb.com", "yieldmo.com", "teads.tv", "taboola.com",
        "outbrain.com", "mgid.com", "revcontent.com", "zemanta.com", "adskeeper.com", "adskeeper.co.uk",
        "infolinks.com", "vidoomy.com",
    ];

    private static readonly HashSet<string> hostSet = [.. Hosts];

    /// Empty ad boxes of the blocked networks.
    public const string HiddenSelectors =
        "ins.adsbygoogle, .adsbygoogle, div[id^='google_ads_'], iframe[id^='google_ads_iframe'], div[id^='div-gpt-ad']";

    /// Runs when each document of a page is made, in every frame: it hides the ad boxes.
    public static readonly string HideScript = $$"""
        (() => {
          const add = () => {
            const style = document.createElement('style');
            style.textContent = "{{HiddenSelectors}} { display: none !important; }";
            (document.head || document.documentElement).appendChild(style);
          };
          if (document.documentElement) add(); else document.addEventListener('readystatechange', add, { once: true });
        })();
        """;

    /// WebView2 does not show WebSocket connections to the request check: this script, in each
    /// document of every frame, refuses those to this PC or the local network (the rules of
    /// PublicAddress; the URL parser of the page has already read 127.1, 0x7f.1 and IPv6).
    public const string LocalSocketScript = """
        (() => {
          const v4 = (a, b) => a === 0 || a === 10 || a === 127 || a >= 224 || (a === 169 && b === 254)
            || (a === 172 && b >= 16 && b <= 31) || (a === 192 && b === 168) || (a === 100 && b >= 64 && b <= 127);
          const isLocal = (name) => {
            let host = name.toLowerCase().replace(/^\[/, '').replace(/\]$/, '').replace(/\.+$/, '');
            if (!host.includes('.') && !host.includes(':')) return true;
            if (host.includes('%')) return true;
            if (host === 'localhost' || ['.local', '.localhost', '.internal', '.lan', '.home.arpa', '.localdomain'].some(s => host.endsWith(s))) return true;
            const dotted = host.match(/^(\d+)\.(\d+)\.\d+\.\d+$/);
            if (dotted) return v4(+dotted[1], +dotted[2]);
            if (!host.includes(':')) return false;
            if (host === '::' || host === '::1') return true;
            const mapped = host.match(/^::ffff:([0-9a-f]{1,4}):[0-9a-f]{1,4}$/);
            if (mapped) { const high = parseInt(mapped[1], 16); return v4(high >> 8, high & 255); }
            const first = parseInt(host.split(':')[0] || '0', 16);
            return (first & 0xfe00) === 0xfc00 || (first & 0xffc0) === 0xfe80 || (first & 0xff00) === 0xff00;
          };
          const guard = (name) => {
            const Original = window[name];
            if (typeof Original !== 'function') return;
            const Guarded = function (url, ...rest) {
              let target;
              try { target = new URL(url, location.href); } catch (e) { return new Original(url, ...rest); }
              if (isLocal(target.hostname)) throw new DOMException('Bypass does not connect to this PC or the local network.', 'SecurityError');
              return new Original(url, ...rest);
            };
            Guarded.prototype = Original.prototype;
            for (const key of ['CONNECTING', 'OPEN', 'CLOSING', 'CLOSED']) {
              if (key in Original) Object.defineProperty(Guarded, key, { value: Original[key] });
            }
            Object.defineProperty(window, name, { value: Guarded, writable: false, configurable: false });
          };
          guard('WebSocket');
          guard('WebSocketStream');
        })();
        """;

    /// A request to this PC or the local network, by number or by local name, with any scheme
    /// (http, ws…) and also with a user name before the host. The web views always block them.
    public static bool IsLocal(Uri url)
    {
        if (!url.IsAbsoluteUri) return false;
        string scheme = url.Scheme.ToLowerInvariant();
        // Pages made by the page itself have no host.
        if (scheme is "about" or "data" or "blob" or "javascript") return false;
        return !PublicAddress.IsPublicHost(PublicAddress.HostOf(url));
    }

    /// A request of a page to an ad network on another site (a third-party load). The page of
    /// an ad network itself is not blocked, as with the content rules of WebKit.
    public static bool IsAd(Uri url, string? pageHost)
    {
        if (!url.IsAbsoluteUri || url.Host.Length == 0) return false;
        string host = url.Host.ToLowerInvariant();
        if (!Matches(host)) return false;
        if (pageHost is not { Length: > 0 } page) return true;
        page = page.ToLowerInvariant();
        bool sameSite = host == page || host.EndsWith("." + page, StringComparison.Ordinal) || page.EndsWith("." + host, StringComparison.Ordinal);
        return !sameSite;
    }

    private static bool Matches(string host)
    {
        // The host and each of its parent domains.
        for (string? part = host; part is not null; part = Parent(part))
        {
            if (hostSet.Contains(part)) return true;
        }
        return false;
    }

    private static string? Parent(string host)
    {
        int dot = host.IndexOf('.');
        return dot < 0 || dot == host.Length - 1 ? null : host[(dot + 1)..];
    }
}
