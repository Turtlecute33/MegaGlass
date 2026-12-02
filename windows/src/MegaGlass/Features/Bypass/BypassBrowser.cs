// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;

namespace MegaGlass.Features.Bypass;

/// What the scan script reads in a page.
public sealed record PageScan(IReadOnlyList<string> Mega, IReadOnlyList<string> Urls, IReadOnlyList<string> Inputs, string? Result, bool Captcha)
{
    public IEnumerable<string> AllLinks => Urls.Concat(Inputs);

    /// Null when the text is not a scan (as a failed decode).
    public static PageScan? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (Strings(root, "mega") is not { } mega || Strings(root, "urls") is not { } urls
                || Strings(root, "inputs") is not { } inputs) return null;
            if (!root.TryGetProperty("captcha", out var captcha) || captcha.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
            string? result = root.TryGetProperty("result", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null or JsonValueKind.Undefined)) return null;
            return new PageScan(mega, urls, inputs, result, captcha.GetBoolean());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<string>? Strings(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array) return null;
        var values = new List<string>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return null;
            values.Add(item.GetString()!);
        }
        return values;
    }
}

/// The private web view of Bypass: no stored cookies or history (an InPrivate profile of its
/// own), no pop-ups, no downloads, only web addresses, and never this PC or the local network.
public sealed partial class BypassBrowser : ObservableObject
{
    /// For the HTTP requests of Bypass: a browser of Windows. The web views keep the user agent
    /// of their engine (Edge), which matches what the pages and their checks see.
    public const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36 Edg/141.0.0.0";

    /// MEGA links are short; a page can make addresses of megabytes.
    public const int MaxAddressLength = 16_384;

    /// The size of a page in the background: as a window, not as the 1×1 host.
    private const double HiddenWidth = 1280, HiddenHeight = 800;

    private static readonly TimeSpan scriptTimeout = TimeSpan.FromSeconds(6);
    private static Task<CoreWebView2Environment>? environment;
    private static int profiles;

    /// The site of the page on show, for the panel.
    [ObservableProperty] public partial string? Host { get; private set; }

    /// The control of the page (the panel shows it); null for a web view with no control.
    public WebView2? View { get; }

    private readonly CoreWebView2? core;
    private readonly CoreWebView2Environment? coreEnvironment;
    private readonly Func<string, Task<string?>> execute;
    private readonly Action? close;
    private readonly List<Uri> popupUrls = [];
    private readonly List<Uri> handedBack = [];
    private bool loading;
    private bool blockAds;
    private bool closed;
    private Task<string>? adScript;
    /// The site of the page that loads in the main frame: requests to other sites are third-party.
    private string? pageHost;

    /// The last 20 of each list, with no address longer than `MaxAddressLength`.
    public IReadOnlyList<Uri> PopupUrls => popupUrls;
    /// Destinations that a page handed back in an address (?redirect=<destination>), and
    /// MEGA links that the page went to.
    public IReadOnlyList<Uri> HandedBack => handedBack;

    /// A browser that only runs scripts through `execute` (tests: the page scanner of a fake page).
    internal BypassBrowser(Func<string, Task<string?>> execute) => this.execute = execute;

    internal BypassBrowser(CoreWebView2 core, CoreWebView2Environment environment, WebView2? view, Action? close = null)
    {
        this.core = core;
        coreEnvironment = environment;
        View = view;
        this.close = close;
        execute = async script => await core.ExecuteScriptAsync(script);
        Configure(core);
        Ready = core.AddScriptToExecuteOnDocumentCreatedAsync(AdBlocker.LocalSocketScript).AsTask();
    }

    /// Done when the scripts of every page are in place: the first page loads after it.
    internal Task Ready { get; } = Task.CompletedTask;

    // MARK: Creation

    /// The data folder of the Bypass web views, apart from the other web views of the app (an
    /// environment has one set of options for each folder).
    internal static string DataFolder => Path.Combine(AppPaths.WebViewData, "Bypass");

    /// Hidden pages must not be slowed down (timers, checks like Turnstile), or the services
    /// look stuck: the Chromium switches of the background pages.
    internal const string BrowserArguments =
        "--disable-background-timer-throttling --disable-backgrounding-occluded-windows --disable-renderer-backgrounding";

    /// One environment for the app. Nothing of the private web views is kept: the folder of
    /// the last run goes first.
    internal static Task<CoreWebView2Environment> SharedEnvironment()
    {
        return environment ??= Create();

        static async Task<CoreWebView2Environment> Create()
        {
            try
            {
                string folder = DataFolder;
                await Task.Run(() => AppPaths.RemoveAll(folder));
                AppPaths.Ensure(folder);
                var options = new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = BrowserArguments };
                return await CoreWebView2Environment.CreateWithOptionsAsync("", folder, options);
            }
            catch
            {
                // The next web view tries again (for example after the WebView2 Runtime is installed).
                environment = null;
                throw;
            }
        }
    }

    /// The controller options of a new web view: an InPrivate profile of its own.
    internal static CoreWebView2ControllerOptions PrivateOptions(CoreWebView2Environment environment)
    {
        var options = environment.CreateCoreWebView2ControllerOptions();
        options.ProfileName = "bypass-" + Interlocked.Increment(ref profiles);
        options.IsInPrivateModeEnabled = true;
        return options;
    }

    /// A new web view in `host` (a hidden panel of the main window). Null when WebView2 does not start.
    internal static async Task<BypassBrowser?> Create(Panel host, bool blockAds)
    {
        WebView2? view = null;
        try
        {
            var shared = await SharedEnvironment();
            view = new WebView2 { Width = HiddenWidth, Height = HiddenHeight, IsTabStop = false };
            host.Children.Add(view);
            await view.EnsureCoreWebView2Async(shared, PrivateOptions(shared));
            var created = new BypassBrowser(view.CoreWebView2, shared, view);
            created.BlockAds(blockAds);
            await created.Ready;
            return created;
        }
        catch (Exception error)
        {
            Debug.WriteLine($"Bypass web view: {error}");
            if (view is not null)
            {
                Detach(view);
                view.Close();
            }
            return null;
        }
    }

    private void Configure(CoreWebView2 web)
    {
        var settings = web.Settings;
        settings.AreDevToolsEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = false;
        // alert() and confirm() do not stop the page: they close at once.
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsStatusBarEnabled = false;
        // Every request of a page, also of its frames and workers, goes through the check.
        try
        {
            web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        }
        catch (Exception)
        {
            web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        }
        web.WebResourceRequested += OnResourceRequested;
        web.NavigationStarting += OnNavigationStarting;
        web.FrameNavigationStarting += OnFrameNavigationStarting;
        web.NavigationCompleted += (_, _) => loading = false;
        web.ProcessFailed += (_, _) => loading = false;
        web.NewWindowRequested += OnNewWindowRequested;
        web.DownloadStarting += (_, e) =>
        {
            e.Cancel = true;
            e.Handled = true;
        };
        // No other apps (mailto:, custom schemes), no permissions, no passwords for a site.
        web.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        web.BasicAuthenticationRequested += (_, e) => e.Cancel = true;
        web.SourceChanged += (_, _) => Host = Site(web.Source);
    }

    // MARK: Pages

    public Uri? CurrentUrl
    {
        get
        {
            if (core is null) return null;
            string source = core.Source;
            return source.Length <= MaxAddressLength && Uri.TryCreate(source, UriKind.Absolute, out var url) ? url : null;
        }
    }

    public void Load(Uri url)
    {
        popupUrls.Clear();
        handedBack.Clear();
        if (core is null || closed) return;
        try
        {
            core.Navigate(PublicAddress.Secure(url).AbsoluteUri);
        }
        catch (Exception error)
        {
            Debug.WriteLine($"Bypass navigation: {error.Message}");
        }
    }

    public void Stop()
    {
        if (core is null || closed) return;
        try
        {
            core.Stop();
            core.Navigate("about:blank");
        }
        catch (Exception)
        {
            // The web view is gone already.
        }
    }

    public void Reload()
    {
        if (core is null || closed) return;
        try { core.Reload(); } catch (Exception) { }
    }

    /// Stops the page and ends the web view; it leaves its host.
    public void Close()
    {
        if (closed) return;
        Stop();
        closed = true;
        if (View is { } view)
        {
            Detach(view);
            view.Close();
        }
        close?.Invoke();
    }

    public async Task WaitUntilLoaded(double timeout, CancellationToken token)
    {
        long end = Environment.TickCount64 + (long)(timeout * 1000);
        await Delay(300, token);
        while (loading && Environment.TickCount64 < end && !token.IsCancellationRequested)
        {
            await Delay(200, token);
        }
    }

    /// Off acts from the next page that loads; the block of this PC and the local network stays on.
    public void BlockAds(bool on)
    {
        blockAds = on;
        if (core is null || closed) return;
        if (on && adScript is null)
        {
            adScript = core.AddScriptToExecuteOnDocumentCreatedAsync(AdBlocker.HideScript).AsTask();
        }
        else if (!on && adScript is { } added)
        {
            adScript = null;
            RemoveScript(added).Forget();
        }

        async Task RemoveScript(Task<string> script)
        {
            string id = await script;
            if (!closed) core.RemoveScriptToExecuteOnDocumentCreated(id);
        }
    }

    // MARK: Panel

    /// Shows the web view in the panel of the Bypass page.
    public void ShowIn(Border panel)
    {
        if (View is not { } view || closed || ReferenceEquals(view.Parent, panel)) return;
        Detach(view);
        view.Width = double.NaN;
        view.Height = double.NaN;
        view.IsTabStop = true;
        panel.Child = view;
    }

    /// Puts the web view back in the hidden host: it goes on while the Bypass page is not shown.
    /// `from`: only when the web view is still in this panel (a new Bypass page can have it already).
    public void Hide(Panel? host, Border? from = null)
    {
        if (View is not { } view || closed || host is null || ReferenceEquals(view.Parent, host)) return;
        if (from is not null && !ReferenceEquals(view.Parent, from)) return;
        Detach(view);
        view.Width = HiddenWidth;
        view.Height = HiddenHeight;
        view.IsTabStop = false;
        host.Children.Add(view);
    }

    private static void Detach(FrameworkElement view)
    {
        switch (view.Parent)
        {
            case Panel panel:
                panel.Children.Remove(view);
                break;
            case Border border:
                border.Child = null;
                break;
        }
    }

    // MARK: Scripts

    public async Task<PageScan?> Scan(string? resultSelector, CancellationToken token)
    {
        string? json = await Evaluate(ScanScript, [("resultSelector", resultSelector ?? "")], token);
        return json is null ? null : PageScan.Parse(json);
    }

    public async Task<string> Fill(string link, string input, string? submit, CancellationToken token)
        => await Evaluate(FillScript, [("link", link), ("inputSelector", input), ("submitSelector", submit ?? "")], token) ?? "error";

    /// A page can block its scripts (anti-bot loops). A script with no answer in time counts as
    /// no answer, and Stop ends the wait at once. The script is the body of a function with
    /// `arguments` as its constants; its result is a string.
    private async Task<string?> Evaluate(string script, (string Name, string Value)[] arguments, CancellationToken token)
    {
        if (closed || token.IsCancellationRequested) return null;
        var source = new System.Text.StringBuilder("(() => {\n");
        foreach (var (name, value) in arguments)
        {
            source.Append("const ").Append(name).Append(" = \"").Append(JsonEncodedText.Encode(value).ToString()).Append("\";\n");
        }
        source.Append(script).Append("\n})()");
        Task<string?> run;
        try
        {
            run = execute(source.ToString());
        }
        catch (Exception)
        {
            return null;
        }
        var finished = await Task.WhenAny(run, Task.Delay(scriptTimeout, token));
        if (finished != run)
        {
            _ = run.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
            return null;
        }
        try
        {
            // The result comes as JSON: a string for these scripts.
            if (await run is not { } result) return null;
            using var document = JsonDocument.Parse(result);
            return document.RootElement.ValueKind == JsonValueKind.String ? document.RootElement.GetString() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // MARK: Policies

    private static bool IsWeb(Uri url) => url.Scheme.ToLowerInvariant() is "http" or "https";

    /// The scheme of an address, without reading the whole of it (a data: address can be megabytes).
    private static string Scheme(string address)
    {
        int colon = address.IndexOf(':');
        return colon <= 0 ? "" : address[..colon].ToLowerInvariant();
    }

    private void OnResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        string address = e.Request.Uri;
        if (Scheme(address) is "data" or "blob" or "about" || !Uri.TryCreate(address, UriKind.Absolute, out var url)) return;
        // Never this PC or the local network; the ads only when they are blocked.
        if (AdBlocker.IsLocal(url) || (blockAds && AdBlocker.IsAd(url, pageHost)))
        {
            e.Response = coreEnvironment!.CreateWebResourceResponse(null, 403, "Blocked", "");
        }
    }

    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs e)
    {
        string address = e.Uri;
        string scheme = Scheme(address);
        if (scheme is "about" or "blob" or "data")
        {
            loading = true;
            return;
        }
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url))
        {
            e.Cancel = true;
            return;
        }
        // Never this PC or the local network.
        if (IsWeb(url) && !PublicAddress.Allows(url))
        {
            e.Cancel = true;
            return;
        }
        // Keep a destination handed back in the address; the locker page itself is not needed.
        if (HandedBackDestination(url) is { } destination)
        {
            Keep(destination, handedBack);
            e.Cancel = true;
            return;
        }
        // A MEGA link is the result: keep it; the MEGA web app is not needed.
        if (IsMegaLink(url))
        {
            Keep(url, handedBack);
            e.Cancel = true;
            return;
        }
        if (!IsWeb(url))
        {
            e.Cancel = true;
            return;
        }
        loading = true;
        pageHost = url.Host;
    }

    private void OnFrameNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs e)
    {
        string address = e.Uri;
        if (Scheme(address) is "about" or "blob" or "data") return;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || !IsWeb(url) || !PublicAddress.Allows(url)) e.Cancel = true;
    }

    /// Pop-ups do not open; their address can be the result.
    private void OnNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        string address = e.Uri;
        if (address.Length > MaxAddressLength || !Uri.TryCreate(address, UriKind.Absolute, out var url)
            || !IsWeb(url) || !PublicAddress.Allows(url)) return;
        if (HandedBackDestination(url) is { } destination) Keep(destination, handedBack);
        else if (IsMegaLink(url)) Keep(url, handedBack);
        else Keep(url, popupUrls);
    }

    /// ?redirect=<destination> on another site.
    private static Uri? HandedBackDestination(Uri url)
    {
        if (Percent.QueryValue(url, "redirect") is not { } value
            || !Uri.TryCreate(value, UriKind.Absolute, out var destination) || !IsWeb(destination)) return null;
        return destination.Host != url.Host ? destination : null;
    }

    private static bool IsMegaLink(Uri url)
        => url.Host.Length > 0 && BypassHosts.IsMega(url.Host.ToLowerInvariant()) && MegaLinkFinder.Links(url.AbsoluteUri).Count > 0;

    /// The site of a page, for the warning: a blob: page is of the site that made it, and a page
    /// with no host (data:) is of an unknown site. None for about:blank.
    public static string? Site(string? address)
    {
        if (string.IsNullOrEmpty(address)) return null;
        string scheme = Scheme(address);
        if (scheme.Length == 0 || scheme == "about") return null;
        string inner = scheme == "blob" ? address["blob:".Length..] : address;
        return Uri.TryCreate(inner, UriKind.Absolute, out var url) && url.Host.Length > 0 ? url.Host : "an unknown site";
    }

    private static void Keep(Uri url, List<Uri> list)
    {
        if (url.AbsoluteUri.Length > MaxAddressLength) return;
        list.Add(url);
        if (list.Count > 20) list.RemoveRange(0, list.Count - 20);
    }

    private static async Task Delay(int milliseconds, CancellationToken token)
    {
        try { await Task.Delay(milliseconds, token); }
        catch (OperationCanceledException) { }
    }

    // MARK: Script sources

    private const string ScanScript = """
        const megaRe = /https?:\/\/(?:www\.)?mega\.(?:nz|co\.nz|app|io)\/(?:(?:file|folder)\/[A-Za-z0-9_-]+(?:#[A-Za-z0-9_-]+)?(?:\/(?:file|folder)\/[A-Za-z0-9_-]+)?|#[!FP]*![A-Za-z0-9_!-]+)/gi;
        // A page decides how much it shows: the answer to the app has limits (the number of
        // addresses, their length, the text that is searched).
        const urls = new Set(), inputs = new Set();
        const add = (set, v, max) => { if (set.size < max && v.length <= 8192) set.add(v); };
        for (const a of document.querySelectorAll('a[href]')) { if (/^https?:/i.test(a.href)) add(urls, a.href, 5000); }
        for (const i of document.querySelectorAll('input, textarea')) {
          const v = (i.value || '').slice(0, 16384).trim();
          if (/^https?:\/\//i.test(v)) add(inputs, v, 500);
        }
        const text = (document.body ? document.body.innerText : '').slice(0, 4000000);
        for (const m of (text.match(/https?:\/\/[^\s"'<>]+/g) || [])) add(urls, m, 5000);
        const all = [...urls, ...inputs].join('\n') + '\n' + text;
        // Also links in attributes and scripts, percent-encoded, or in Base64 (safelink pages).
        const source = document.documentElement ? document.documentElement.innerHTML.slice(0, 8000000).replace(/\\\//g, '/').replace(/&amp;/g, '&') : '';
        const found = new Set((all + '\n' + source).match(megaRe) || []);
        // Each encoded address alone: a '%' in other text (CSS '100%') does not stop the decoding.
        for (const u of ((all + '\n' + source).match(/https?(?::|%3A)[^\s"'<>&]+/gi) || []).filter(u => u.includes('%')).slice(0, 2000)) {
          try { for (const m of (decodeURIComponent(u.replace(/\+/g, ' ')).match(megaRe) || [])) found.add(m); } catch (e) {}
        }
        for (const b of ((all + '\n' + source).match(/aHR0c[A-Za-z0-9+\/_-]{16,}={0,2}/g) || []).slice(0, 500)) {
          try { for (const m of (atob(b.replace(/-/g, '+').replace(/_/g, '/')).match(megaRe) || [])) found.add(m); } catch (e) {}
        }
        const mega = [...found].slice(0, 2000);
        let result = null;
        if (resultSelector) {
          const el = document.querySelector(resultSelector);
          if (el) { const v = (el.value || el.href || el.textContent || '').trim(); if (/^https?:\/\//i.test(v) && v.length <= 8192) result = v; }
        }
        // Turnstile can be in a closed shadow root: its empty response field shows it.
        const unsolved = ['cf-turnstile-response', 'h-captcha-response', 'g-recaptcha-response']
          .some(n => [...document.getElementsByName(n)].some(e => !e.value));
        const captcha = unsolved || !!document.querySelector('iframe[src*="hcaptcha"], iframe[src*="challenges.cloudflare"], iframe[src*="recaptcha"], .cf-turnstile, .h-captcha, .g-recaptcha, #challenge-form, #challenge-running');
        return JSON.stringify({ mega, urls: [...urls], inputs: [...inputs], result, captcha });
        """;

    private const string FillScript = """
        const input = document.querySelector(inputSelector);
        if (!input) return 'no-input';
        if (input.value !== link) {
          const proto = input instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
          Object.getOwnPropertyDescriptor(proto, 'value').set.call(input, link);
          input.dispatchEvent(new Event('input', { bubbles: true }));
          input.dispatchEvent(new Event('change', { bubbles: true }));
        }
        let button = null;
        if (submitSelector) {
          for (const b of document.querySelectorAll(submitSelector)) { if (b.offsetParent !== null) { button = b; break; } }
        }
        if (!button && input.form) button = input.form.querySelector('button[type=submit], button:not([type]), input[type=submit]');
        if (button) { if (button.disabled) return 'disabled'; button.click(); return 'clicked'; }
        if (input.form) { input.form.requestSubmit(); return 'submitted'; }
        input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', keyCode: 13, bubbles: true }));
        return 'enter';
        """;
}

/// Web views need a window. The hidden ones (the pages of the background, and the panel while
/// the Bypass page is not shown) live in a 1×1, transparent canvas of the main window that takes
/// no input: they run as in a window that is open.
internal static class BypassWebHost
{
    private static Canvas? hidden;

    /// The hidden host in the main window, made the first time. Null when there is no main window.
    public static Panel? MainWindowHost()
    {
        if (hidden is { Parent: not null }) return hidden;
        if (App.MainWindow?.Content is not Panel root) return null;
        hidden = new Canvas
        {
            Width = 1,
            Height = 1,
            Opacity = 0,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, 1, 1) },
        };
        AutomationProperties.SetAccessibilityView(hidden, AccessibilityView.Raw);
        root.Children.Insert(0, hidden);
        return hidden;
    }
}
