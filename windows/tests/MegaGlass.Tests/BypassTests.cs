// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using MegaGlass.Features.Bypass;
using Microsoft.Web.WebView2.Core;
using Xunit;

namespace MegaGlass.Tests;

/// The Bypass tests of the platform checks (StabilityTests of the macOS app).
public class BypassPlatformTests
{
    [Theory]
    [InlineData("http://localhost/")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://127.1/")]
    [InlineData("http://2130706433/")]
    [InlineData("http://0x7f.1/")]
    [InlineData("http://10.0.0.5/")]
    [InlineData("http://192.168.1.1/admin")]
    [InlineData("http://172.16.0.1/")]
    [InlineData("http://169.254.169.254/latest")]
    [InlineData("http://100.64.0.1/")]
    [InlineData("http://0.0.0.0/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://[fe80::1]/")]
    [InlineData("http://[fd00::1]/")]
    [InlineData("http://[::ffff:192.168.1.1]/")]
    [InlineData("http://[fec0::1]/")]
    [InlineData("http://[64:ff9b::c0a8:101]/")]
    [InlineData("http://[::7f00:1]/")]
    [InlineData("http://[2002:c0a8:101::1]/")]
    [InlineData("http://[fe80::1%25en0]/")]
    [InlineData("http://[::1%25lo0]/")]
    [InlineData("http://printer.local/")]
    [InlineData("http://router/")]
    [InlineData("http://nas.home.arpa/")]
    [InlineData("file:///etc/hosts")]
    [InlineData("ftp://example.com/")]
    public void BypassNeverOpensLocalAddresses(string address)
    {
        Assert.True(Uri.TryCreate(address, UriKind.Absolute, out var url));
        Assert.False(PublicAddress.Allows(url));
    }

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("https://linkvertise.com/123/abc")]
    [InlineData("http://8.8.8.8/")]
    [InlineData("https://[2606:4700::1111]/")]
    [InlineData("https://[2002:808:808::1]/")]
    public void BypassOpensPublicAddresses(string address)
    {
        Assert.True(Uri.TryCreate(address, UriKind.Absolute, out var url));
        Assert.True(PublicAddress.Allows(url));
    }

    [Fact]
    public void ApiKeyStaysOnItsHost()
    {
        var guardian = new RedirectGuard("x-api-key");
        var api = new Uri("https://api.bypass.tools/api/v1/bypass/direct");
        HttpRequestMessage? Redirect(string address)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.TryAddWithoutValidation("x-api-key", "fixture-key");
            return guardian.Redirect(request, api);
        }
        static string? Key(HttpRequestMessage? request)
            => request?.Headers.TryGetValues("x-api-key", out var values) == true ? values.Single() : null;
        Assert.Equal("fixture-key", Key(Redirect("https://api.bypass.tools/api/v2/bypass")));
        Assert.Null(Key(Redirect("https://other.example/collect")));
        Assert.NotNull(Redirect("https://other.example/collect"));
        Assert.Null(Key(Redirect("http://api.bypass.tools/insecure")));
        Assert.Null(Redirect("http://192.168.1.1/"));
        // Page reads have no key, but the same local-network rule.
        Assert.Null(new RedirectGuard().Redirect(new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1/"), api));
    }

    /// The page scanner of a web view: what the scan script gives is read, and a page that blocks
    /// its scripts gives no answer in time instead of a wait forever. The script runs in a fake
    /// page here; BypassWebViewTests runs it in WebView2.
    [Fact]
    public async Task PageScanReadsLinksAndSurvivesAHungPage()
    {
        string scan = JsonSerializer.Serialize(
            """{"mega":["https://mega.nz/file/abc#key"],"urls":["https://mega.nz/file/abc#key"],"inputs":[],"result":null,"captcha":false}""",
            TestJson.Default.String);
        string? script = null;
        var browser = new BypassBrowser(source =>
        {
            script = source;
            return Task.FromResult<string?>(scan);
        });
        var page = await browser.Scan(null, CancellationToken.None);
        Assert.NotNull(page);
        Assert.Equal(["https://mega.nz/file/abc#key"], page.Mega);
        Assert.Contains("const resultSelector = \"\";", script);

        // An endless script blocks the page: the scan gives up in time instead of waiting forever.
        var hung = new BypassBrowser(_ => new TaskCompletionSource<string?>().Task);
        var start = Stopwatch.StartNew();
        Assert.Null(await hung.Scan(null, CancellationToken.None));
        Assert.True(start.Elapsed < TimeSpan.FromSeconds(10));

        // Stop ends the wait at once.
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        start.Restart();
        Assert.Null(await hung.Scan(null, stop.Token));
        Assert.True(start.Elapsed < TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void CaptchaServicesWaitForYou()
    {
        var byId = BypassProvider.All.ToDictionary(p => p.Id);
        Assert.True(byId["bypass.vip"].WithYouOnly);
        Assert.True(byId["bypass.link"].WithYouOnly);
        Assert.False(byId["bypass.city"].WithYouOnly);
        Assert.False(byId["bypass.tools"].WithYouOnly);
    }

    [Fact]
    public void BypassToolsRepliesAreRead()
    {
        var provider = BypassProvider.All.Single(p => p.Id == "bypass.tools-api");
        Assert.True(provider.NeedsKey && provider.IsAPI);
        static BypassCenter.APIReply Reply(int status, string json)
        {
            using var document = JsonDocument.Parse(json);
            return new BypassCenter.APIReply(status, document.RootElement);
        }
        var success = Reply(200, """{"status":"success","result":"https://mega.nz/file/abc#key","cached":false,"processTime":2341,"requestId":"r"}""");
        Assert.True(success.Success);
        Assert.Equal("https://mega.nz/file/abc#key", success.Result);
        var quota = Reply(403, """{"status":"error","message":"Quota exceeded","code":"QUOTA_EXCEEDED"}""");
        Assert.False(quota.Success);
        Assert.Equal("Quota exceeded", quota.Message);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class TestJson : System.Text.Json.Serialization.JsonSerializerContext;

/// Bypass in a real WebView2 (the Microsoft Edge WebView2 Runtime of Windows): the page scripts,
/// the ad boxes, and the block of this PC and the local network.
[Trait("Category", "Engine")]
public class BypassWebViewTests
{
    private const string MegaFolder = BypassFixtures.MegaFolder;
    private const string MegaFile = BypassFixtures.MegaFile;

    [Fact]
    public Task ScanFindsLinksInBase64AndScripts() => TestWebView.Run(async web =>
    {
        string encoded = BypassFixtures.Base64(MegaFolder);
        await web.Show($"""
            <button onclick="location.href='{MegaFile}'">Download</button>
            <a href="https://safe.example/go?u={encoded}">Link</a>
            """);
        var page = await web.Browser.Scan(null, CancellationToken.None);
        Assert.NotNull(page);
        Assert.Equal(new HashSet<string> { MegaFile, MegaFolder }, page.Mega.ToHashSet());
    });

    [Fact]
    public Task ScanDecodesEachAddressAlone() => TestWebView.Run(async web =>
    {
        string encoded = Percent.Encode(MegaFile);
        await web.Show($"""
            <style>p {"{"} width: 100%; {"}"}</style>
            <p>50% off</p><a href="https://safe.example/go?u={encoded}&x=1">Download</a>
            """);
        var page = await web.Browser.Scan(null, CancellationToken.None);
        Assert.NotNull(page);
        Assert.Equal([MegaFile], page.Mega);
    });

    [Fact]
    public Task FillTypesTheLinkAndPressesTheButton() => TestWebView.Run(async web =>
    {
        await web.Show("""
            <form onsubmit="event.preventDefault(); document.title = 'sent ' + document.querySelector('#u').value;">
              <input id="u" type="url"><button id="go" type="submit">Go</button>
            </form>
            """);
        Assert.Equal("clicked", await web.Browser.Fill("https://linkvertise.com/1/x", "#u", "#go", CancellationToken.None));
        await Task.Delay(300);
        Assert.Equal("sent https://linkvertise.com/1/x", web.Core.DocumentTitle);
        Assert.Equal("no-input", await web.Browser.Fill("x", "#missing", null, CancellationToken.None));
    });

    [Fact]
    public Task PageScanReadsLinksAndSurvivesAHungPage() => TestWebView.Run(async web =>
    {
        await web.Show("""<a href="https://mega.nz/file/abc#key">file</a>""");
        var page = await web.Browser.Scan(null, CancellationToken.None);
        Assert.NotNull(page);
        Assert.Equal(["https://mega.nz/file/abc#key"], page.Mega);

        // An endless script blocks the page: the scan gives up in time instead of waiting forever.
        await web.Show("<script>setTimeout(() => { for (;;) {} }, 100)</script>");
        await Task.Delay(500);
        var start = Stopwatch.StartNew();
        Assert.Null(await web.Browser.Scan(null, CancellationToken.None));
        Assert.True(start.Elapsed < TimeSpan.FromSeconds(10));
    });

    [Fact]
    public Task AdBoxesAreHidden() => TestWebView.Run(async web =>
    {
        web.Browser.BlockAds(true);
        await Task.Delay(200);
        await web.Show("""<ins class="adsbygoogle" id="ad">ad</ins><p id="text">text</p>""");
        Assert.Equal("\"none\"", await web.Core.ExecuteScriptAsync("getComputedStyle(document.getElementById('ad')).display"));
        Assert.Equal("\"block\"", await web.Core.ExecuteScriptAsync("getComputedStyle(document.getElementById('text')).display"));
    });

    /// WebView2 shows no WebSocket to the request check: the script of each document refuses
    /// local addresses in every form, also in a frame, and leaves the others.
    [Fact]
    public Task WebSocketsToLocalAddressesAreRefused() => TestWebView.Run(async web =>
    {
        await web.Show("<iframe id='frame' src='about:blank'></iframe>");
        async Task<string> Open(string address, bool inFrame = false)
        {
            string target = inFrame ? "document.getElementById('frame').contentWindow" : "window";
            string script = $"(() => {{ try {{ const Socket = {target}.WebSocket; const s = new Socket('{address}'); s.close(); return 'opened'; }} catch (e) {{ return e.name; }} }})()";
            return JsonSerializer.Deserialize(await web.Core.ExecuteScriptAsync(script), TestJson.Default.String)!;
        }
        foreach (string address in new[] { "ws://localhost:9/", "ws://127.1:9/", "ws://0x7f.1:9/", "ws://u@127.0.0.1:9/", "ws://[::1]:9/",
                                            "ws://[::ffff:192.168.1.1]:9/", "ws://[fe80::1]:9/", "wss://10.0.0.1/", "ws://router:9/", "ws://nas.lan/" })
        {
            Assert.True(await Open(address) == "SecurityError", address);
        }
        Assert.Equal("SecurityError", await Open("ws://127.0.0.1:9/", inFrame: true));
        Assert.Equal("opened", await Open("wss://socket.example/"));
    });

    [Fact]
    public async Task LocalRequestsAreBlocked()
    {
        using var listener = new LoopbackListener();
        int port = listener.Port;
        string html = $"""
            <img src="http://u@127.0.0.1:{port}/image">
            <script>
            const request = new XMLHttpRequest();
            request.open('GET', 'http://127.0.0.1:{port}/xhr', true, 'u', 'p');
            request.send();
            try {"{"} new WebSocket('ws://u@127.0.0.1:{port}/socket'); {"}"} catch (e) {"{}"}
            fetch('http://127.0.0.1:{port}/fetch', {"{"} mode: 'no-cors' {"}"}).catch(() => {"{}"});
            </script>
            """;
        // Without the checks of Bypass, the page reaches the port: the check below means something.
        await TestWebView.Run(async web =>
        {
            await web.Show(html);
            await Task.Delay(2000);
        }, bypass: false);
        Assert.True(listener.Connections > 0);
        await Task.Delay(1000);

        int before = listener.Connections;
        string seen = string.Join(" | ", listener.Requests);
        await TestWebView.Run(async web =>
        {
            await web.Show(html);
            await Task.Delay(2000);
        });
        Assert.True(before == listener.Connections, $"Before: {seen}. After: {string.Join(" | ", listener.Requests)}");
    }
}

/// A WebView2 on a thread of its own, in a hidden window; the pages come from a folder as
/// http://page.example/.
internal sealed partial class TestWebView
{
    public required BypassBrowser Browser { get; init; }
    public required CoreWebView2 Core { get; init; }
    public required string Folder { get; init; }

    private int pages;

    /// Shows `html` as a page of http://page.example and waits until it is loaded.
    public async Task Show(string html)
    {
        string name = $"page{++pages}.html";
        await File.WriteAllTextAsync(Path.Combine(Folder, name), "<!doctype html><html><body>" + html + "</body></html>");
        var loaded = new TaskCompletionSource();
        void Done(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs e) => loaded.TrySetResult();
        Core.NavigationCompleted += Done;
        Core.Navigate("http://page.example/" + name);
        await Task.WhenAny(loaded.Task, Task.Delay(10_000));
        Core.NavigationCompleted -= Done;
        await Task.Delay(200);
    }

    /// Runs `work` with a new web view on a thread with a message loop. `bypass`: false gives
    /// a web view with none of the checks of Bypass.
    public static async Task Run(Func<TestWebView, Task> work, bool bypass = true)
    {
        var controller = Windows.System.DispatcherQueueController.CreateOnDedicatedThread();
        var queue = controller.DispatcherQueue;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new QueueContext(queue);
        queue.TryEnqueue(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);
            _ = Body();
        });

        async Task Body()
        {
            RemoveStaleProfiles();
            string root = Path.Combine(Path.GetTempPath(), "megaglass-webview-" + Guid.NewGuid().ToString("N"));
            string folder = Path.Combine(root, "pages");
            Directory.CreateDirectory(folder);
            nint window = CreateWindowExW(0, "Static", "MegaGlass test", 0x80000000 /* WS_POPUP */, 0, 0, 1280, 800, 0, 0, 0, 0);
            CoreWebView2Controller? view = null;
            Exception? failure = null;
            try
            {
                var options = new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = BypassBrowser.BrowserArguments };
                var environment = await CoreWebView2Environment.CreateWithOptionsAsync("", Path.Combine(root, "data"), options);
                view = await environment.CreateCoreWebView2ControllerAsync(
                    CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)window), BypassBrowser.PrivateOptions(environment));
                view.Bounds = new Windows.Foundation.Rect(0, 0, 1280, 800);
                view.IsVisible = true;
                var core = view.CoreWebView2;
                core.SetVirtualHostNameToFolderMapping("page.example", folder, CoreWebView2HostResourceAccessKind.Allow);
                var browser = bypass ? new BypassBrowser(core, environment, null) : new BypassBrowser(_ => Task.FromResult<string?>(null));
                await browser.Ready;
                await work(new TestWebView { Browser = browser, Core = core, Folder = folder });
            }
            catch (Exception error)
            {
                failure = error;
            }
            view?.Close();
            DestroyWindow(window);
            // The browser processes keep the profile open for a moment after the close.
            _ = Task.Run(async () =>
            {
                for (int attempt = 0; attempt < 20 && Directory.Exists(root); attempt++)
                {
                    try { Directory.Delete(root, recursive: true); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { await Task.Delay(500); }
                }
            });
            if (failure is null) done.TrySetResult();
            else done.TrySetException(failure);
        }

        try
        {
            await done.Task;
        }
        finally
        {
            await controller.ShutdownQueueAsync();
        }
    }

    private sealed class QueueContext(Windows.System.DispatcherQueue queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => queue.TryEnqueue(() =>
        {
            // An async method puts back the context it found: each callback sets it again.
            SetSynchronizationContext(this);
            d(state);
        });
        public override SynchronizationContext CreateCopy() => this;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(int exStyle, string className, string windowName, uint style,
                                              int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint window);

    /// Profiles that earlier runs could not remove while their browser processes still ran.
    private static void RemoveStaleProfiles()
    {
        foreach (var folder in Directory.EnumerateDirectories(Path.GetTempPath(), "megaglass-webview-*"))
        {
            if (Directory.GetLastWriteTimeUtc(folder) > DateTime.UtcNow.AddMinutes(-10)) continue;
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// Counts the connections to a port on 127.0.0.1 (no other network).
internal sealed class LoopbackListener : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private int count;

    public LoopbackListener()
    {
        listener.Start();
        _ = Accept();
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public int Connections => Volatile.Read(ref count);

    /// The first line of each request ("GET /xhr HTTP/1.1"), for the message of a failure.
    public System.Collections.Concurrent.ConcurrentQueue<string> Requests { get; } = new();

    private async Task Accept()
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync();
                Interlocked.Increment(ref count);
                _ = Read(client);
            }
        }
        catch (Exception)
        {
            // Stopped.
        }
    }

    private async Task Read(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var buffer = new byte[512];
                int read = await client.GetStream().ReadAsync(buffer, wait.Token);
                Requests.Enqueue(System.Text.Encoding.ASCII.GetString(buffer, 0, read).Split('\n')[0].Trim());
            }
            catch (Exception)
            {
                Requests.Enqueue("(no request line)");
            }
        }
    }

    public void Dispose() => listener.Stop();
}
