// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using MegaGlass.Features.Bypass;
using MegaGlass.Features.Links;
using MegaGlass.Features.Settings;
using Xunit;

namespace MegaGlass.Tests;

/// One thread for the work of a test, as the UI thread of the app: Bypass runs there.
internal sealed class TestUiThread : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> queue = new();

    private TestUiThread()
    {
        var thread = new Thread(() =>
        {
            SetSynchronizationContext(this);
            foreach (var (callback, state) in queue.GetConsumingEnumerable()) callback(state);
        })
        { IsBackground = true, Name = "test-ui" };
        thread.Start();
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        // Work that ends after the test (a stopped request) has nowhere to go.
        try { queue.Add((d, state)); }
        catch (InvalidOperationException) { }
    }

    public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

    public override SynchronizationContext CreateCopy() => this;

    public static Task Run(Func<Task> work)
    {
        var context = new TestUiThread();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(async _ =>
        {
            try
            {
                await work();
                done.SetResult();
            }
            catch (Exception error)
            {
                done.SetException(error);
            }
            finally
            {
                context.queue.CompleteAdding();
            }
        }, null);
        return done.Task;
    }
}

/// Offline answers for the HTTP requests of Bypass: the API services and the pages.
/// Nothing goes to the network.
internal sealed class BypassStub(Func<string, string?, BypassStub.Reply> route) : HttpMessageHandler
{
    public sealed record Reply(int Status = 200, string Body = "", IReadOnlyDictionary<string, string>? Headers = null)
    {
        public IReadOnlyDictionary<string, string> AllHeaders => Headers ?? new Dictionary<string, string> { ["Content-Type"] = "text/html" };

        public static Reply Page(string html) => new(Body: html);

        public static Reply Json(string text, int status = 200)
            => new(status, text, new Dictionary<string, string> { ["Content-Type"] = "application/json" });

        public static Reply Redirect(string location)
            => new(302, "", new Dictionary<string, string> { ["Location"] = location });
    }

    private readonly Lock gate = new();
    private readonly List<string> requests = [];

    /// "host submitted-link" for the APIs, "host url" for the pages.
    public IReadOnlyList<string> Log
    {
        get { lock (gate) return [.. requests]; }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var url = request.RequestUri!;
        string? submitted = await SubmittedLink(request);
        lock (gate) requests.Add(url.Host + " " + (submitted ?? url.AbsoluteUri));
        var reply = route(url.Host, submitted);
        var response = new HttpResponseMessage((HttpStatusCode)reply.Status)
        {
            RequestMessage = request,
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(reply.Body)),
        };
        foreach (var (name, value) in reply.AllHeaders)
        {
            if (name == "Location") response.Headers.Location = new Uri(value, UriKind.RelativeOrAbsolute);
            else response.Content.Headers.TryAddWithoutValidation(name, value);
        }
        return response;
    }

    /// The link that a request gives to an API: url= in the query, or "url" in the JSON body.
    private static async Task<string?> SubmittedLink(HttpRequestMessage request)
    {
        if (Percent.QueryValue(request.RequestUri!, "url") is { } value) return value;
        if (request.Content is null) return null;
        try
        {
            using var document = JsonDocument.Parse(await request.Content.ReadAsByteArrayAsync());
            return document.RootElement.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String ? url.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal static class BypassFixtures
{
    public const string MegaFolder = "https://mega.nz/folder/AbCdEfGh#Key-1234567890abcdefghij";
    public const string MegaFile = "https://mega.nz/file/XyZ12345#FileKey-0123456789abcdef";

    public static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
}

/// The chain logic of Bypass, with the API services and the pages answered offline: no web
/// views and no step 2.
public class BypassChainTests
{
    private const string MegaFolder = BypassFixtures.MegaFolder;
    private const string MegaFile = BypassFixtures.MegaFile;

    /// A locker → output link chain on the bypass.tools API. Other API hosts fail at once.
    private static Func<string, string?, BypassStub.Reply> ApiChain(Dictionary<string, string> chain) => (host, submitted) => host switch
    {
        "bypasskit.co" => BypassStub.Reply.Json("""{"success":false,"message":"Unsupported"}"""),
        "api.bypass.tools" => submitted is not null && chain.TryGetValue(submitted, out var result)
            ? BypassStub.Reply.Json($$"""{"status":"success","result":"{{result}}"}""")
            : BypassStub.Reply.Json("""{"status":"error","message":"Unsupported link"}""", 400),
        // Locker and shortener pages: no MEGA link in their HTML.
        _ => BypassStub.Reply.Page("<html><body>Please wait… <a href='https://ads.example/x'>Continue</a></body></html>"),
    };

    /// API services: BypassKit (keyless) and the bypass.tools API with a fixture key.
    private static BypassCenter MakeCenter(BypassStub stub, string[]? disabled = null)
    {
        var settings = new AppSettings(persist: false) { BypassAutoOpen = false, BypassDisabled = disabled ?? ["rip.linkvertise.lol"] };
        return new BypassCenter(settings, stub, keyLookup: id => id == "bypass.tools-api" ? "fixture-key" : null, usesWebViews: false);
    }

    private static async Task<BypassJob> Run(string link, BypassCenter center)
    {
        center.Enqueue([link]);
        var job = center.Jobs.Last();
        var deadline = Stopwatch.StartNew();
        while (!job.IsFinished && deadline.Elapsed < TimeSpan.FromSeconds(60)) await Task.Delay(20);
        Assert.True(job.IsFinished);
        center.Shutdown();
        return job;
    }

    private static int ApiRequests(BypassStub stub, string link) => stub.Log.Count(l => l == "api.bypass.tools " + link);

    [Fact]
    public Task OutputLinkOnAnUnknownShortenerIsBypassedToo() => TestUiThread.Run(async () =>
    {
        var stub = new BypassStub(ApiChain(new()
        {
            ["https://linkvertise.com/1/first"] = "https://short.example/abc",
            ["https://short.example/abc"] = MegaFolder,
        }));
        var job = await Run("https://linkvertise.com/1/first", MakeCenter(stub));
        Assert.Equal(new BypassStatus.Done(1), job.Status);
        Assert.Equal([MegaFolder], job.MegaLinks);
        Assert.Contains(job.Attempts, a => a.Contains("short.example goes through the services too"));
    });

    [Fact]
    public Task OutputLinkOnAKnownLockerIsBypassedToo() => TestUiThread.Run(async () =>
    {
        var stub = new BypassStub(ApiChain(new()
        {
            ["https://linkvertise.com/1/first"] = "https://work.ink/2/second",
            ["https://work.ink/2/second"] = MegaFile,
        }));
        var job = await Run("https://linkvertise.com/1/first", MakeCenter(stub));
        Assert.Equal([MegaFile], job.MegaLinks);
        Assert.Contains(job.Attempts, a => a.StartsWith("Next protector: work.ink", StringComparison.Ordinal));
    });

    [Fact]
    public Task ChainOfThreeLockers() => TestUiThread.Run(async () =>
    {
        var stub = new BypassStub(ApiChain(new()
        {
            ["https://linkvertise.com/1/first"] = "https://short.example/two",
            ["https://short.example/two"] = "https://other.example/three",
            ["https://other.example/three"] = MegaFolder,
        }));
        var job = await Run("https://linkvertise.com/1/first", MakeCenter(stub));
        Assert.Equal([MegaFolder], job.MegaLinks);
    });

    [Fact]
    public Task ShortLinkThatRedirectsToMegaNeedsNoService() => TestUiThread.Run(async () =>
    {
        var stub = new BypassStub((host, _) => host == "bit.example"
            ? BypassStub.Reply.Redirect(MegaFile)
            : BypassStub.Reply.Page("<html>MEGA page, not needed</html>"));
        var job = await Run("https://bit.example/s1", MakeCenter(stub));
        Assert.Equal([MegaFile], job.MegaLinks);
        Assert.DoesNotContain(stub.Log, l => l.StartsWith("api.bypass.tools", StringComparison.Ordinal) || l.StartsWith("bypasskit.co", StringComparison.Ordinal));
        Assert.DoesNotContain(stub.Log, l => l.StartsWith("mega.nz", StringComparison.Ordinal));
    });

    public static TheoryData<string> HiddenOutputs => new()
    {
        // Base64 in the address of a safelink page
        "https://safe.example/go?u=" + BypassFixtures.Base64(MegaFile),
        // Percent-encoded in the address
        "https://safe.example/go?url=" + Percent.Encode(MegaFile),
    };

    [Theory]
    [MemberData(nameof(HiddenOutputs))]
    public Task MegaLinkHiddenInTheOutputAddress(string output) => TestUiThread.Run(async () =>
    {
        var stub = new BypassStub(ApiChain(new() { ["https://linkvertise.com/1/first"] = output }));
        var job = await Run("https://linkvertise.com/1/first", MakeCenter(stub));
        Assert.Equal([MegaFile], job.MegaLinks);
        // Found in the address: the safelink page is not even loaded.
        Assert.DoesNotContain(stub.Log, l => l.StartsWith("safe.example", StringComparison.Ordinal));
    });

    [Fact]
    public Task MegaLinkInBase64InTheResultPage() => TestUiThread.Run(async () =>
    {
        string encoded = BypassFixtures.Base64(MegaFolder);
        var chain = ApiChain(new() { ["https://linkvertise.com/1/first"] = "https://paste.example/p/1" });
        var stub = new BypassStub((host, submitted) => host == "paste.example"
            ? BypassStub.Reply.Page($"<button data-target='{encoded}'>Get link</button>")
            : chain(host, submitted));
        var job = await Run("https://linkvertise.com/1/first", MakeCenter(stub));
        Assert.Equal([MegaFolder], job.MegaLinks);
    });

    [Fact]
    public Task LoopOfLockersEnds() => TestUiThread.Run(async () =>
    {
        var stub = new BypassStub(ApiChain(new()
        {
            ["https://linkvertise.com/1/first"] = "https://short.example/loop",
            ["https://short.example/loop"] = "https://linkvertise.com/1/first",
        }));
        var start = Stopwatch.StartNew();
        var job = await Run("https://linkvertise.com/1/first", MakeCenter(stub));
        Assert.Equal(new BypassStatus.Failed("No MEGA links found"), job.Status);
        Assert.True(start.Elapsed < TimeSpan.FromSeconds(30));
        Assert.Equal(1, ApiRequests(stub, "https://linkvertise.com/1/first"));
    });

    [Fact]
    public Task LongChainStopsAtTheDepthLimit() => TestUiThread.Run(async () =>
    {
        var chain = new Dictionary<string, string> { ["https://linkvertise.com/1/first"] = "https://hop.example/1" };
        for (int index = 1; index < 12; index++) chain[$"https://hop.example/{index}"] = $"https://hop.example/{index + 1}";
        var stub = new BypassStub(ApiChain(chain));
        var job = await Run("https://linkvertise.com/1/first", MakeCenter(stub));
        Assert.Equal(new BypassStatus.Failed("No MEGA links found"), job.Status);
        Assert.Equal(0, ApiRequests(stub, "https://hop.example/8"));
    });

    [Fact]
    public Task SocialOrAdResultIsNotBypassed() => TestUiThread.Run(async () =>
    {
        var stub = new BypassStub(ApiChain(new() { ["https://linkvertise.com/1/first"] = "https://t.me/somechannel" }));
        var job = await Run("https://linkvertise.com/1/first", MakeCenter(stub));
        Assert.True(job.IsFinished);
        Assert.Equal(0, ApiRequests(stub, "https://t.me/somechannel"));
    });

    [Fact]
    public Task MissingOutputPageIsNotBypassed() => TestUiThread.Run(async () =>
    {
        var chain = ApiChain(new() { ["https://linkvertise.com/1/first"] = "https://gone.example/x" });
        var stub = new BypassStub((host, submitted) => host == "gone.example" ? new BypassStub.Reply(404) : chain(host, submitted));
        var job = await Run("https://linkvertise.com/1/first", MakeCenter(stub));
        Assert.True(job.IsFinished);
        Assert.Equal(0, ApiRequests(stub, "https://gone.example/x"));
    });

    [Fact]
    public Task SameLockerResultIsIgnored() => TestUiThread.Run(async () =>
    {
        var stub = new BypassStub(ApiChain(new() { ["https://linkvertise.com/1/first"] = "https://linkvertise.com/1/first" }));
        var job = await Run("https://linkvertise.com/1/first", MakeCenter(stub));
        Assert.Equal(new BypassStatus.Failed("No MEGA links found"), job.Status);
        Assert.Contains(job.Attempts, a => a.Contains("only the next redirect of the same locker"));
    });

    [Fact]
    public Task LocalNetworkResultIsNeverOpened() => TestUiThread.Run(async () =>
    {
        var stub = new BypassStub(ApiChain(new() { ["https://linkvertise.com/1/first"] = "http://192.168.1.1/admin" }));
        var job = await Run("https://linkvertise.com/1/first", MakeCenter(stub));
        Assert.True(job.IsFinished);
        Assert.DoesNotContain(stub.Log, l => l.StartsWith("192.168.1.1", StringComparison.Ordinal));
    });

    [Fact]
    public void KeysAreReadOnce()
    {
        int reads = 0;
        var center = new BypassCenter(new AppSettings(persist: false),
            keyLookup: id => { reads += 1; return id == "bypass.tools-api" ? "fixture-key" : null; }, usesWebViews: false);
        for (int i = 0; i < 3; i++) _ = center.Providers.Where(center.IsEnabled).ToList();
        Assert.Equal(BypassProvider.All.Count(p => p.NeedsKey), reads);
        center.Shutdown();
    }

    [Fact]
    public Task MegaLinkInTheLinkItselfNeedsNoRequest() => TestUiThread.Run(async () =>
    {
        var stub = new BypassStub(ApiChain(new()));
        var job = await Run("https://linkvertise.com/1/first?url=" + Percent.Encode(MegaFile), MakeCenter(stub));
        Assert.Equal([MegaFile], job.MegaLinks);
        Assert.Empty(stub.Log);
    });

    [Fact]
    public Task EventStreamReplyIsRead() => TestUiThread.Run(async () =>
    {
        var chain = ApiChain(new());
        var stub = new BypassStub((host, submitted) => host != "trw.lat"
            ? chain(host, submitted)
            // The last line has no line end.
            : new BypassStub.Reply(200, "data: {\"status\":\"progress\"}\n\ndata: {\"success\":true,\"result\":\"" + MegaFile + "\"}",
                                   new Dictionary<string, string> { ["Content-Type"] = "text/event-stream" }));
        var job = await Run("https://linkvertise.com/1/first", MakeCenter(stub, disabled: []));
        Assert.Equal([MegaFile], job.MegaLinks);
        Assert.Contains("rip.linkvertise.lol: 1 MEGA link(s)", job.Attempts);
    });

    [Fact]
    public Task AJobKeepsOnlyTheLinksThatCanOpen() => TestUiThread.Run(async () =>
    {
        string page = string.Concat(Enumerable.Range(0, 60).Select(i => $"<a href='https://mega.nz/file/Handle{i}#Key{i}'>file {i}</a>"));
        var stub = new BypassStub((host, _) => host == "paste.example" ? BypassStub.Reply.Page(page) : new BypassStub.Reply(404));
        var job = await Run("https://paste.example/p/1", MakeCenter(stub));
        Assert.Equal(new BypassStatus.Done(LinkCenter.OpenLimit), job.Status);
        Assert.Equal(LinkCenter.OpenLimit, job.MegaLinks.Count);
        Assert.Contains($"60 MEGA links: only the first {LinkCenter.OpenLimit} are kept", job.Attempts);
    });

    [Fact]
    public Task PlainHTTPPageIsReadOverHTTPS() => TestUiThread.Run(async () =>
    {
        var stub = new BypassStub((host, _) => host == "paste.example" ? BypassStub.Reply.Page($"<p>{MegaFolder}</p>") : new BypassStub.Reply(404));
        var job = await Run("http://paste.example/p/2", MakeCenter(stub));
        Assert.Equal([MegaFolder], job.MegaLinks);
        Assert.Equal(["paste.example https://paste.example/p/2"], stub.Log);
    });
}

/// The parts of Bypass that read pages and addresses, with no network.
public class BypassParserTests
{
    private const string MegaFolder = BypassFixtures.MegaFolder;
    private const string MegaFile = BypassFixtures.MegaFile;
    private static readonly Uri page = new("https://paste.example/p/1");

    [Fact]
    public void NextLinksFindsMegaButtonsAndLockers()
    {
        const string html = """
            <a class="btn" href="https://paste.example/p/2">Get <b>MEGA</b> link</a>
            <A HREF="/p/3?a=1&amp;b=2">mega</A>
            <a href="https://t.me/channel">MEGA group</a>
            <a href="https://mega.nz/folder/AbCd#Key">Mega</a>
            <a href="https://other.example/x">Download</a>
            Next: https://linkvertise.com/123/abc
            """;
        var protectors = new HashSet<string> { "linkvertise.com" };
        Assert.Equal(
            ["https://paste.example/p/2", "https://paste.example/p/3?a=1&b=2", "https://linkvertise.com/123/abc"],
            BypassCenter.NextLinks(html, page, protectors, 10).Select(u => u.AbsoluteUri));
        Assert.Single(BypassCenter.NextLinks(html, page, protectors, 1));
        string many = string.Concat(Enumerable.Range(0, 5000).Select(i => $"<a href='/x{i}'>mega</a>"));
        Assert.Equal(2, BypassCenter.NextLinks(many, page, new HashSet<string>(), 2).Count);
    }

    /// Built in the test: the theory data stays small.
    private static string LargePage(int kind) => kind switch
    {
        0 => string.Concat(Enumerable.Repeat("<a ", 300_000)),
        1 => string.Concat(Enumerable.Repeat("<a href='x", 100_000)),
        2 => string.Concat(Enumerable.Repeat("<a>", 300_000)),
        3 => "<a href" + new string(' ', 1_000_000),
        _ => string.Concat(Enumerable.Repeat("<a href='/x'>mega</a>", 50_000)),
    };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void BrokenOrLargePageIsReadInTime(int kind)
    {
        string html = LargePage(kind);
        var start = Stopwatch.StartNew();
        _ = BypassCenter.NextLinks(html, page, new HashSet<string> { "linkvertise.com" }, int.MaxValue);
        _ = MegaLinkFinder.Links(html);
        Assert.True(start.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void MegaLinkFinderDecodesEachAddressAlone()
    {
        string encoded = Percent.Encode(MegaFile);
        // "100%;" is not a valid escape: the whole page does not decode.
        string html = $"<style>div {{ width: 100%; }}</style><a href=\"/go?u={encoded}&amp;x=1\">Download</a>";
        Assert.Equal([MegaFile], MegaLinkFinder.Links(html));
        Assert.Contains(MegaFile, MegaLinkFinder.Links("50% off: https://mega.nz/file/XyZ12345%23FileKey-0123456789abcdef"));
    }

    [Fact]
    public void MegaLinkFinderReadsEncodedLinksWithNoScheme()
    {
        const string address = "https://locker.example/go?id=5&dest=mega.nz%2Ffolder%2FAbCdEfGh%23Key-1234567890abcdefghij";
        Assert.Equal([MegaFolder], MegaLinkFinder.Links(address));
    }

    [Fact]
    public void WarningNamesTheSiteOfEveryPage()
    {
        Assert.Equal("evil.example", BypassBrowser.Site("https://evil.example/login"));
        Assert.Equal("evil.example", BypassBrowser.Site("blob:https://evil.example/0b9d4a1e-5d1c-4f0e-9a43-1f7c0a2b3c4d"));
        Assert.Equal("an unknown site", BypassBrowser.Site("data:text/html,<p>login</p>"));
        Assert.Null(BypassBrowser.Site("about:blank"));
        Assert.Null(BypassBrowser.Site(null));
    }

    [Fact]
    public void MegaLinkFinderCountsEachLinkOnce()
    {
        var plain = Enumerable.Range(0, 5000).Select(i => $"https://mega.nz/file/H{i}#K{i}").ToList();
        var base64 = plain.Take(500).Select(BypassFixtures.Base64);
        var start = Stopwatch.StartNew();
        var found = MegaLinkFinder.Links(string.Join(" ", plain.Concat(base64)));
        Assert.Equal(5000, found.Count);
        Assert.True(start.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task JobLinksAreRealMegaLinks()
    {
        Assert.Equal([MegaFile, MegaFolder], await BypassCenter.ValidLinks(
            [MegaFile, "javascript:alert(1)", MegaFile, "https://evil.example/mega.nz/file/x#y", MegaFolder + "\" onclick=\"x"]));
    }

    [Fact]
    public void PlainHTTPGoesOverHTTPS()
    {
        Assert.Equal("https://ouo.io/abc?x=1#f", PublicAddress.Secure(new Uri("http://ouo.io:80/abc?x=1#f")).AbsoluteUri);
        Assert.Equal("https://ouo.io/abc", PublicAddress.Secure(new Uri("https://ouo.io/abc")).AbsoluteUri);
        var redirect = new RedirectGuard().Redirect(new HttpRequestMessage(HttpMethod.Get, "http://paste.example/x"), null);
        Assert.Equal("https://paste.example/x", redirect?.RequestUri?.AbsoluteUri);
    }

    /// The web views check each request of a page (WebKit compiles its rules instead): every
    /// form of an address of this PC or the local network is blocked, with any scheme and with
    /// a user name before the host.
    [Theory]
    [InlineData("http://localhost/")]
    [InlineData("http://router/")]
    [InlineData("http://router./")]
    [InlineData("http://printer.local/")]
    [InlineData("http://app.localhost/")]
    [InlineData("http://db.internal/")]
    [InlineData("http://nas.lan/")]
    [InlineData("http://nas.home.arpa/")]
    [InlineData("http://pc.localdomain/")]
    [InlineData("http://0.0.0.0/")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://10.1.2.3/")]
    [InlineData("http://192.168.1.1/")]
    [InlineData("http://169.254.169.254/latest")]
    [InlineData("http://172.16.0.1/")]
    [InlineData("http://172.31.255.255/")]
    [InlineData("http://100.64.0.1/")]
    [InlineData("http://100.127.0.1/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://[fd00::1]/")]
    [InlineData("http://[fe80::1]/")]
    [InlineData("http://[::ffff:10.0.0.1]/")]
    [InlineData("http://u@127.0.0.1:8080/image")]
    [InlineData("http://u:p@192.168.0.1/xhr")]
    [InlineData("ws://u@127.0.0.1:99/socket")]
    [InlineData("wss://192.168.0.2/x")]
    public void LocalAddressRulesBlockEveryForm(string address)
        => Assert.True(AdBlocker.IsLocal(new Uri(address)));

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("https://172.32.0.1/")]
    [InlineData("https://100.128.0.1/")]
    [InlineData("https://8.8.8.8/")]
    [InlineData("https://[2606:4700::1111]/")]
    [InlineData("wss://socket.example/x")]
    [InlineData("data:text/html,<p>x</p>")]
    [InlineData("blob:https://page.example/1234")]
    public void LocalAddressRulesLeavePublicAddresses(string address)
        => Assert.False(AdBlocker.IsLocal(new Uri(address)));
}

public class AdBlockerTests
{
    private const string MegaFolder = BypassFixtures.MegaFolder;
    private const string MegaFile = BypassFixtures.MegaFile;

    [Fact]
    public void MegaLinkFinderReadsHiddenLinks()
    {
        Assert.Equal([MegaFile], MegaLinkFinder.Links($"plain {MegaFile} text"));
        Assert.Equal([MegaFile], MegaLinkFinder.Links("go?url=" + Percent.Encode(MegaFile)));
        string urlSafe = BypassFixtures.Base64(MegaFolder).Replace('+', '-').Replace('/', '_').Trim('=');
        Assert.Equal([MegaFolder], MegaLinkFinder.Links($"data-u=\"{urlSafe}\""));
        Assert.Empty(MegaLinkFinder.Links(BypassFixtures.Base64("https://example.com/not-mega")));
    }

    /// The ad networks are blocked when a page of another site loads them (third-party), never
    /// the captchas and checks; the ad boxes are hidden by the script of each document.
    [Fact]
    public void RulesBlockThirdPartyAdsAndHideAdBoxes()
    {
        Assert.True(AdBlocker.IsAd(new Uri("https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js"), "page.example"));
        Assert.True(AdBlocker.IsAd(new Uri("https://a.exdynsrv.com/ad-provider.js"), "locker.example"));
        Assert.True(AdBlocker.IsAd(new Uri("https://adskeeper.co.uk/x"), "news.co.uk"));
        // The page of an ad network itself is first-party.
        Assert.False(AdBlocker.IsAd(new Uri("https://www.doubleclick.net/x"), "doubleclick.net"));
        Assert.False(AdBlocker.IsAd(new Uri("https://challenges.cloudflare.com/turnstile/v0/api.js"), "page.example"));
        Assert.False(AdBlocker.IsAd(new Uri("https://js.hcaptcha.com/1/api.js"), "page.example"));
        Assert.False(AdBlocker.IsAd(new Uri("https://notdoubleclick.net/x"), "page.example"));
        Assert.Contains("ins.adsbygoogle", AdBlocker.HideScript);
        Assert.Contains("display: none !important", AdBlocker.HideScript);
    }
}
