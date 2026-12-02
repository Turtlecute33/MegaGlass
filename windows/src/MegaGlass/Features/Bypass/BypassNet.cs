// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using MegaGlass.Features.Links;

namespace MegaGlass.Features.Bypass;

/// Bypass reads only public web addresses: never this PC or the local network, whatever
/// a service or a page sends back.
public static class PublicAddress
{
    private static readonly string[] localSuffixes = [".local", ".localhost", ".internal", ".lan", ".home.arpa", ".localdomain"];

    public static bool Allows(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme.ToLowerInvariant() is not ("http" or "https")) return false;
        return IsPublicHost(HostOf(url));
    }

    /// An address as text: one that does not read as an address is not allowed.
    public static bool Allows(string address)
        => Uri.TryCreate(address, UriKind.Absolute, out var url) && Allows(url);

    /// The host of an address, with the zone of an IPv6 address (fe80::1%en0 is on this PC).
    internal static string HostOf(Uri url) => url.HostNameType == UriHostNameType.IPv6 ? url.DnsSafeHost : url.Host;

    /// A host name or number that is on the internet: not "localhost", not a name of the local
    /// network (a name with no dot, .local, .lan…), and not an address of this PC or the local
    /// network, in any form that the resolver also reads (127.1, 0x7f.1, IPv6, IPv4 in IPv6).
    public static bool IsPublicHost(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        string host = value.ToLowerInvariant();
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        host = host.TrimEnd('.');
        // "localhost", names of the local network, and numbers like 2130706433.
        if (!host.Contains('.') && !host.Contains(':')) return false;
        // IPv6 zones (fe80::1%en0) are on this PC.
        if (host.Contains('%')) return false;
        if (host == "localhost" || localSuffixes.Any(s => host.EndsWith(s, StringComparison.Ordinal))) return false;
        // The short forms that the resolver also reads (127.1, 0x7f.1), as inet_aton.
        if (ParseIPv4(host) is { } v4) return IsPublicV4(v4);
        if (host.Contains(':') && IPAddress.TryParse(host, out var v6) && v6.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return IsPublicV6(v6.GetAddressBytes());
        }
        // A ":" that is not in a valid IPv6 address.
        return !host.Contains(':');
    }

    /// An address that a connection goes to: the check after the name is resolved.
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        byte[] bytes = address.GetAddressBytes();
        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPublicV4((uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3])),
            AddressFamily.InterNetworkV6 => IsPublicV6(bytes),
            _ => false,
        };
    }

    /// The app reads only HTTPS: an http:// address goes over HTTPS.
    public static Uri Secure(Uri url)
    {
        if (!url.IsAbsoluteUri || !url.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)) return url;
        var parts = new UriBuilder(url) { Scheme = "https" };
        parts.Port = url.Port == 80 ? -1 : url.Port;
        return parts.Uri;
    }

    private static bool IsPublicV4(uint address)
    {
        uint a = address >> 24, b = (address >> 16) & 0xff;
        return !(a == 0 || a == 10 || a == 127 || a >= 224
                 || (a == 169 && b == 254) || (a == 172 && b is >= 16 and <= 31)
                 || (a == 192 && b == 168) || (a == 100 && b is >= 64 and <= 127));
    }

    private static bool IsPublicV6(byte[] bytes)
    {
        if (bytes.AsSpan(0, 10).IndexOfAnyExcept((byte)0) < 0 && bytes[10] == 0xff && bytes[11] == 0xff)
        {
            return IsPublicV4((uint)(bytes[12] << 24 | bytes[13] << 16 | bytes[14] << 8 | bytes[15]));
        }
        // Other forms that carry an IPv4 address: NAT64 (64:ff9b::/96), IPv4-compatible (::/96)
        // and 6to4 (2002::/16). The IPv4 rule decides for them.
        bool nat64 = bytes[0] == 0 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b
                     && bytes.AsSpan(4, 8).IndexOfAnyExcept((byte)0) < 0;
        // The NAT64 prefix for local use (64:ff9b:1::/48, RFC 8215) reaches the IPv4 networks of
        // the operator of the network, private ones too, and the place of the IPv4 address in
        // it is not fixed: no address of it is allowed.
        if (bytes[0] == 0 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b && bytes[4] == 0 && bytes[5] == 1) return false;
        if (nat64 || bytes.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0)
        {
            return IsPublicV4((uint)(bytes[12] << 24 | bytes[13] << 16 | bytes[14] << 8 | bytes[15]));
        }
        if (bytes[0] == 0x20 && bytes[1] == 0x02)
        {
            return IsPublicV4((uint)(bytes[2] << 24 | bytes[3] << 16 | bytes[4] << 8 | bytes[5]));
        }
        bool unspecifiedOrLoopback = bytes.AsSpan(0, 15).IndexOfAnyExcept((byte)0) < 0 && bytes[15] <= 1;
        bool uniqueLocal = (bytes[0] & 0xfe) == 0xfc;
        bool linkLocal = bytes[0] == 0xfe && (bytes[1] & 0xc0) == 0x80;
        bool siteLocal = bytes[0] == 0xfe && (bytes[1] & 0xc0) == 0xc0;
        bool multicast = bytes[0] == 0xff;
        return !(unspecifiedOrLoopback || uniqueLocal || linkLocal || siteLocal || multicast);
    }

    /// An IPv4 address in the forms of inet_aton: a, a.b, a.b.c or a.b.c.d, each part in
    /// decimal, octal (0…) or hexadecimal (0x…).
    private static uint? ParseIPv4(string host)
    {
        var parts = host.Split('.');
        if (parts.Length is < 1 or > 4) return null;
        var values = new ulong[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Length == 0) return null;
            ulong value;
            if (part.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (part.Length == 2 || part.Length > 10
                    || !ulong.TryParse(part.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)) return null;
            }
            else if (part.Length > 1 && part[0] == '0')
            {
                value = 0;
                foreach (char c in part.AsSpan(1))
                {
                    if (c is < '0' or > '7') return null;
                    value = value * 8 + (ulong)(c - '0');
                    if (value > uint.MaxValue) return null;
                }
            }
            else
            {
                if (part.Length > 10 || !part.All(char.IsAsciiDigit) || !ulong.TryParse(part, CultureInfo.InvariantCulture, out value)) return null;
            }
            values[i] = value;
        }
        // The last part fills the bytes that are left.
        ulong last = values[^1];
        ulong limit = parts.Length switch { 1 => uint.MaxValue, 2 => 0xFFFFFF, 3 => 0xFFFF, _ => 0xFF };
        if (last > limit || values.SkipLast(1).Any(v => v > 0xFF)) return null;
        ulong address = 0;
        for (int i = 0; i < parts.Length - 1; i++) address |= values[i] << (24 - 8 * i);
        return (uint)(address | last);
    }
}

/// The redirects of Bypass requests: never to this PC or the local network, plain HTTP
/// goes over HTTPS, and an API key stays on the host of the API (a redirect to another
/// host, or to plain HTTP, goes on without the key).
public sealed class RedirectGuard(string? keyHeader = null)
{
    private readonly Lock gate = new();
    private Uri? stoppedAt;

    public string? KeyHeader => keyHeader;

    /// A redirect to a MEGA link stops there: this is the link.
    public Uri? MegaLink
    {
        get { lock (gate) return stoppedAt; }
    }

    /// The request of the next hop, or null when the redirect does not go on.
    /// `original`: the address of the first request.
    public HttpRequestMessage? Redirect(HttpRequestMessage request, Uri? original)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } next || !PublicAddress.Allows(next)) return null;
        if (MegaLinkFinder.Links(next.AbsoluteUri).Count > 0)
        {
            lock (gate) stoppedAt = next;
            return null;
        }
        request.RequestUri = PublicAddress.Secure(next);
        // The same host on another port is another server: it does not get the key.
        bool sameServer = original is not null && next.Host.Equals(original.Host, StringComparison.OrdinalIgnoreCase)
                          && next.Port == original.Port && next.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
        if (keyHeader is null || sameServer) return request;
        request.Headers.Remove(keyHeader);
        return request;
    }
}

/// MEGA links in text, also when a page or an address hides them: percent-encoded
/// (?url=https%3A%2F%2Fmega.nz…) or in Base64 (safelink pages).
public static partial class MegaLinkFinder
{
    /// Base64 that starts with "http".
    [GeneratedRegex("aHR0c[A-Za-z0-9+/_-]{16,}={0,2}")]
    private static partial Regex Base64Pattern();

    /// A web address with percent escapes (https%3A%2F%2F…, …%23key), up to the end of
    /// its query parameter.
    [GeneratedRegex("""https?(?::|%3A)[^\s"'<>&]+""", RegexOptions.IgnoreCase)]
    private static partial Regex EncodedPattern();

    public static List<string> Links(string text)
    {
        var found = LinkParser.Links(text).Select(l => l.Link).ToList();
        var seen = found.Select(LinkParser.Identity).ToHashSet();
        void Add(string decoded)
        {
            foreach (var (link, _) in LinkParser.Links(decoded))
            {
                if (seen.Add(LinkParser.Identity(link))) found.Add(link);
            }
        }
        if (text.Contains('%'))
        {
            // The whole text, when it decodes: also a link with no scheme (?dest=mega.nz%2Ffolder…).
            if (Percent.Decode(text) is { } decoded && decoded != text) Add(decoded);
            // Each address alone: a "%" in other text (CSS "100%") does not stop the decoding.
            foreach (Match match in EncodedPattern().Matches(text))
            {
                if (match.Value.Contains('%') && Percent.Decode(match.Value) is { } address) Add(address);
            }
        }
        int count = 0;
        foreach (Match match in Base64Pattern().Matches(text))
        {
            if (++count > 500) break;
            if (DecodeBase64(match.Value) is not { } decoded) continue;
            Add(decoded);
            if (decoded.Contains('%') && Percent.Decode(decoded) is { } plain) Add(plain);
        }
        return found;
    }

    public static string? DecodeBase64(string value)
    {
        string base64 = value.Replace('-', '+').Replace('_', '/').Trim('=');
        base64 += new string('=', (4 - base64.Length % 4) % 4);
        var bytes = new byte[base64.Length * 3 / 4];
        if (!Convert.TryFromBase64String(base64, bytes, out int written)) return null;
        return Percent.Utf8(bytes.AsSpan(0, written));
    }
}

/// Percent escapes as Foundation reads and writes them.
public static class Percent
{
    private static readonly UTF8Encoding strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// Escapes every character but the ASCII letters and digits (addingPercentEncoding with
    /// .alphanumerics): a link goes whole into a query parameter.
    public static string Encode(string text)
    {
        var result = new StringBuilder(text.Length * 3);
        foreach (byte b in Encoding.UTF8.GetBytes(text))
        {
            if (char.IsAsciiLetterOrDigit((char)b)) result.Append((char)b);
            else result.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return result.ToString();
    }

    /// Null when an escape is not valid ("100%;") or the bytes are not UTF-8, as removingPercentEncoding.
    public static string? Decode(string text)
    {
        if (!text.Contains('%')) return text;
        var bytes = new List<byte>(text.Length);
        Span<byte> buffer = stackalloc byte[4];
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '%')
            {
                if (i + 2 >= text.Length || !char.IsAsciiHexDigit(text[i + 1]) || !char.IsAsciiHexDigit(text[i + 2])) return null;
                bytes.Add(byte.Parse(text.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                i += 2;
                continue;
            }
            if (char.IsSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsSurrogatePair(c, text[i + 1])) return null;
                int written = Encoding.UTF8.GetBytes(text.AsSpan(i, 2), buffer);
                for (int j = 0; j < written; j++) bytes.Add(buffer[j]);
                i++;
                continue;
            }
            int count = Encoding.UTF8.GetBytes(text.AsSpan(i, 1), buffer);
            for (int j = 0; j < count; j++) bytes.Add(buffer[j]);
        }
        return Utf8(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(bytes));
    }

    /// The bytes as UTF-8 text, or null when they are not UTF-8.
    public static string? Utf8(ReadOnlySpan<byte> bytes)
    {
        try { return strictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    /// The value of a query parameter, decoded (the first one with the name).
    public static string? QueryValue(Uri url, string name)
    {
        if (!url.IsAbsoluteUri) return null;
        string query = url.Query;
        if (query.Length <= 1) return null;
        foreach (var item in query[1..].Split('&'))
        {
            int equals = item.IndexOf('=');
            string key = equals < 0 ? item : item[..equals];
            if ((Decode(key) ?? key) != name) continue;
            if (equals < 0) return null;
            string value = item[(equals + 1)..];
            return Decode(value) ?? Uri.UnescapeDataString(value);
        }
        return null;
    }
}

/// The HTTP layer of Bypass: no cookies, no cache, no automatic redirects (RedirectGuard
/// checks each one), and connections only to public addresses, also after the name is resolved.
internal static class BypassHttp
{
    /// Hops of one request, as URLSession allows.
    private const int maxRedirects = 16;

    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(20),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = ConnectToPublicAddress,
    };

    public static HttpClient CreateClient(HttpMessageHandler? transport)
    {
        var client = new HttpClient(transport ?? CreateHandler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BypassBrowser.UserAgent);
        return client;
    }

    /// A name that resolves to this PC or the local network is refused here: the check of the
    /// address text cannot see it. The proxy of Windows is the choice of the user, so it is allowed.
    private static async ValueTask<Stream> ConnectToPublicAddress(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var endpoint = context.DnsEndPoint;
        IPAddress[] addresses = IPAddress.TryParse(endpoint.Host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(endpoint.Host, token).ConfigureAwait(false);
        var allowed = IsSystemProxy(endpoint, context.InitialRequestMessage.RequestUri)
            ? addresses
            : addresses.Where(PublicAddress.IsPublic).ToArray();
        if (allowed.Length == 0)
        {
            throw new HttpRequestException("The address is on this PC or the local network, so Bypass does not connect to it.");
        }
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, endpoint.Port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool IsSystemProxy(DnsEndPoint endpoint, Uri? destination)
    {
        if (destination is null) return false;
        try
        {
            var proxies = HttpClient.DefaultProxy;
            if (proxies.IsBypassed(destination) || proxies.GetProxy(destination) is not { } proxy) return false;
            return !string.Equals(proxy.Host, destination.Host, StringComparison.OrdinalIgnoreCase)
                && string.Equals(proxy.Host, endpoint.Host, StringComparison.OrdinalIgnoreCase) && proxy.Port == endpoint.Port;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// Sends a request and follows its redirects through `guard`. Returns the last response and
    /// its address. A redirect that the guard refuses ends there: that response is the result.
    /// `idle`: the time limit for the response headers of each hop.
    public static async Task<(HttpResponseMessage Response, Uri Url)> Send(HttpClient client, HttpRequestMessage request,
        RedirectGuard guard, TimeSpan? idle, CancellationToken token)
    {
        Uri original = request.RequestUri!;
        byte[]? body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        var contentHeaders = request.Content?.Headers.Select(h => (h.Key, h.Value.ToArray())).ToList() ?? [];
        for (int hop = 0; ; hop++)
        {
            HttpResponseMessage response;
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                if (idle is { } limit) wait.CancelAfter(limit);
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, wait.Token).ConfigureAwait(false);
            }
            Uri current = request.RequestUri!;
            int status = (int)response.StatusCode;
            if (status is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location) return (response, current);
            if (hop >= maxRedirects)
            {
                response.Dispose();
                throw new HttpRequestException("There were too many redirects.");
            }
            if (!Uri.TryCreate(current, location, out var target)) return (response, current);
            // As the browsers: 303, and 301 or 302 after a POST, go on as GET without the body.
            bool keepsBody = status is 307 or 308;
            var method = keepsBody || request.Method == HttpMethod.Get || request.Method == HttpMethod.Head ? request.Method : HttpMethod.Get;
            var next = new HttpRequestMessage(method, target);
            foreach (var header in request.Headers) next.Headers.TryAddWithoutValidation(header.Key, header.Value);
            if (keepsBody && body is not null)
            {
                next.Content = new ByteArrayContent(body);
                foreach (var (name, values) in contentHeaders) next.Content.Headers.TryAddWithoutValidation(name, values);
            }
            if (guard.Redirect(next, original) is not { } guarded)
            {
                next.Dispose();
                return (response, current);
            }
            response.Dispose();
            if (hop > 0) request.Dispose();
            request = guarded;
        }
    }

    /// The Content-Type of a response as it was sent (an invalid one too).
    public static string ContentType(HttpResponseMessage response)
        => response.Content.Headers.NonValidated.TryGetValues("Content-Type", out var values) ? string.Join(", ", values) : "";
}
