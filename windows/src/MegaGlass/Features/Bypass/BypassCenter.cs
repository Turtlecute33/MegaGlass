// SPDX-License-Identifier: GPL-3.0-only
using System.Buffers;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Features.Links;
using MegaGlass.Features.Settings;
using Microsoft.UI.Xaml.Controls;

namespace MegaGlass.Features.Bypass;

/// Where a job is.
public abstract record BypassStatus
{
    public sealed record Waiting : BypassStatus;
    public sealed record Running(string Step) : BypassStatus;
    public sealed record NeedsYou(string Message) : BypassStatus;
    public sealed record Done(int Count) : BypassStatus;
    public sealed record Failed(string Reason) : BypassStatus;

    public string Text => this switch
    {
        Running running => running.Step,
        NeedsYou needsYou => needsYou.Message,
        Done { Count: 1 } => "1 MEGA link found",
        Done done => $"{done.Count} MEGA links found",
        Failed failed => failed.Reason,
        _ => "Waiting",
    };
}

/// One link in the queue of Bypass.
public sealed partial class BypassJob : ObservableObject
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Link { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFinished), nameof(IsRunning))]
    public partial BypassStatus Status { get; internal set; }

    [ObservableProperty] public partial IReadOnlyList<string> MegaLinks { get; internal set; }
    [ObservableProperty] public partial bool Opened { get; internal set; }
    /// The number of lines in `Attempts`, for the list.
    [ObservableProperty] public partial int AttemptCount { get; private set; }

    /// What each service did, for the list.
    public ObservableCollection<string> Attempts { get; } = [];

    /// Links already tried, and the number of pages and lockers tried (a limit for loops).
    internal HashSet<string> Visited { get; } = [];
    internal int Steps { get; set; }
    /// The link after the HTTP redirects (a mirror domain goes to the locker itself).
    internal string? Target { get; set; }
    internal Task? Task { get; set; }
    internal CancellationTokenSource? Cancellation { get; set; }
    /// The private web view of step 1, hidden. Each link has its own, so links do not wait
    /// for each other or for the panel.
    internal BypassBrowser? Browser { get; set; }
    /// Step 2: the link waits for you, not for a service; it does not take a place of the
    /// links that run at the same time.
    internal bool WaitsForYou { get; set; }
    /// Result pages of step 1 with no MEGA link: the link can show only after a click or a
    /// timer. Step 2 shows them to you first.
    internal List<Uri> ResultPages { get; } = [];

    public BypassJob(string link)
    {
        Link = link;
        Status = new BypassStatus.Waiting();
        MegaLinks = [];
        Attempts.CollectionChanged += (_, _) => AttemptCount = Attempts.Count;
    }

    public bool IsFinished => Status is BypassStatus.Done or BypassStatus.Failed;
    public bool IsRunning => Status is BypassStatus.Running;

    internal void ReleaseBrowser()
    {
        Browser?.Close();
        Browser = null;
    }

    /// Marks a link as tried. False when it was tried before or the job has done enough steps.
    internal bool Visit(Uri url)
    {
        Steps += 1;
        return Steps <= 16 && Visited.Add(url.AbsoluteUri);
    }
}

/// Queue and engine of the all-in-one bypass. Up to `ParallelJobs` links run at the same time.
/// Step 1, automatic: the app reads the link (redirects, pastes), then the APIs, then
/// web services in the background, then the result pages.
/// Step 2, only when step 1 fails: the services that wanted a captcha, then the page
/// itself, in the panel with you.
/// Step 1 runs in a hidden web view for each link. The panel (one web view) is only for
/// step 2: there the links take turns.
/// All of it runs on the UI thread (as the main actor of the macOS app); only the parsing
/// of pages and replies goes to other threads.
public sealed partial class BypassCenter : ObservableObject
{
    public ObservableCollection<BypassJob> Jobs { get; } = [];
    [ObservableProperty] public partial BypassJob? Current { get; private set; }
    [ObservableProperty] public partial BypassProvider? Provider { get; private set; }
    /// The web view of the panel.
    [ObservableProperty] public partial BypassBrowser? Browser { get; private set; }
    /// True while the panel waits for you.
    [ObservableProperty] public partial bool WaitingForYou { get; private set; }
    /// Jobs that are not finished (the sidebar badge).
    [ObservableProperty] public partial int ActiveCount { get; private set; }

    public AppSettings Settings => settings;
    public Action<Exception, string>? OnError { get; set; }
    /// MEGA links that a job found; `all`: open all of them (not only the largest).
    public Func<IReadOnlyList<string>, bool, Task>? OnLinks { get; set; }
    /// Every automatic service failed for this host: the panel needs you.
    public Action<string>? OnNeedsYou { get; set; }
    /// The hidden panel of the main window that holds the web views of the background.
    public Func<Panel?> WebViewHost { get; set; } = BypassWebHost.MainWindowHost;

    private readonly AppSettings settings;
    private readonly HttpClient session;
    /// Tests: keys without the Windows Credential Manager.
    private readonly Func<string, string?>? keyLookup;
    /// The API keys read so far (null: the service has no key).
    private readonly Dictionary<string, string?> keys = [];
    /// Tests: no web views (no page services, no result pages, no step 2).
    private readonly bool usesWebViews;
    private bool panelBusy;
    private readonly List<(Guid Id, TaskCompletionSource<bool> Turn)> panelQueue = [];
    private bool skipRequested;
    private bool collectRequested;
    private Task<BypassBrowser?>? panelBrowser;
    private bool shutDown;

    /// Hosts that are never a bypass result (ads, captchas, social links of the services).
    private static readonly HashSet<string> ignoredHosts =
    [
        "google.com", "googlesyndication.com", "doubleclick.net", "googleadservices.com", "gstatic.com",
        "googleapis.com", "googletagmanager.com", "google-analytics.com", "cloudflare.com", "hcaptcha.com",
        "recaptcha.net", "discord.gg", "discord.com", "t.me", "telegram.me", "twitter.com", "x.com",
        "youtube.com", "youtu.be", "github.com", "facebook.com", "instagram.com", "tiktok.com", "reddit.com",
        "patreon.com", "ko-fi.com", "paypal.com", "buymeacoffee.com", "apple.com", "trustpilot.com",
        "addons.mozilla.org", "chromewebstore.google.com", "greasyfork.org", "linktr.ee", "jsdelivr.net",
        "cloudfront.net", "profitableratecpmnetwork.com",
    ];

    /// `transport`: the HTTP handler (tests: offline answers). `keyLookup`: keys without the
    /// Credential Manager. `usesWebViews`: false runs no web view (tests).
    public BypassCenter(AppSettings settings, HttpMessageHandler? transport = null,
                        Func<string, string?>? keyLookup = null, bool usesWebViews = true)
    {
        this.settings = settings;
        this.keyLookup = keyLookup;
        this.usesWebViews = usesWebViews;
        session = BypassHttp.CreateClient(transport);
        settings.PropertyChanged += OnSettingsChanged;
        Jobs.CollectionChanged += OnJobsChanged;
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppSettings.BypassBlockAds):
                ApplyAdBlocking();
                break;
            case nameof(AppSettings.BypassOrder) or nameof(AppSettings.BypassDisabled):
                OnPropertyChanged(nameof(Providers));
                break;
        }
    }

    private void OnJobsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (BypassJob job in e.NewItems ?? Array.Empty<BypassJob>()) job.PropertyChanged += OnJobChanged;
        foreach (BypassJob job in e.OldItems ?? Array.Empty<BypassJob>()) job.PropertyChanged -= OnJobChanged;
        UpdateActiveCount();
    }

    private void OnJobChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BypassJob.Status)) UpdateActiveCount();
    }

    private void UpdateActiveCount() => ActiveCount = Jobs.Count(j => !j.IsFinished);

    // MARK: Web views

    /// A new web view, with the local-address block, and the ad block when it is on.
    private async Task<BypassBrowser?> MakeBrowser()
    {
        if (WebViewHost() is not { } host) return null;
        return await BypassBrowser.Create(host, settings.BypassBlockAds);
    }

    private async Task<BypassBrowser?> BackgroundBrowser(BypassJob job, CancellationToken token)
    {
        if (job.Browser is { } browser) return browser;
        var made = await MakeBrowser();
        // The job can stop while the web view starts.
        if (token.IsCancellationRequested || job.Browser is not null)
        {
            made?.Close();
            return job.Browser;
        }
        job.Browser = made;
        return made;
    }

    /// Applies the ad setting to the open web views; it acts from their next page.
    /// `reloadPanel` loads the page of the panel again, so you see the change at once.
    public void ApplyAdBlocking(bool reloadPanel = false)
    {
        bool on = settings.BypassBlockAds;
        Browser?.BlockAds(on);
        foreach (var job in Jobs) job.Browser?.BlockAds(on);
        if (reloadPanel && Current is not null) Browser?.Reload();
    }

    // MARK: Services and keys

    public IReadOnlyList<BypassProvider> Providers
    {
        get
        {
            var order = settings.BypassOrder;
            int Position(string id)
            {
                for (int i = 0; i < order.Count; i++)
                {
                    if (order[i] == id) return i;
                }
                return int.MaxValue;
            }
            return [.. BypassProvider.All.OrderBy(p => Position(p.Id))];
        }
    }

    public bool IsEnabled(BypassProvider provider)
    {
        if (provider.NeedsKey && string.IsNullOrEmpty(Key(provider))) return false;
        return !settings.BypassDisabled.Contains(provider.Id);
    }

    public void SetEnabled(BypassProvider provider, bool enabled)
    {
        var disabled = settings.BypassDisabled.ToHashSet();
        if (enabled) disabled.Remove(provider.Id); else disabled.Add(provider.Id);
        settings.BypassDisabled = [.. disabled];
    }

    public void Move(BypassProvider provider, int offset)
    {
        var order = Providers.Select(p => p.Id).ToList();
        int index = order.IndexOf(provider.Id);
        if (index < 0) return;
        int target = index + offset;
        if (target < 0 || target >= order.Count) return;
        (order[index], order[target]) = (order[target], order[index]);
        settings.BypassOrder = order;
    }

    /// The key from memory: the Credential Manager is read once for each service, because the
    /// views ask on each change of a job. A refused read counts as no key.
    public string? Key(BypassProvider provider)
    {
        if (keys.TryGetValue(provider.Id, out var known)) return known;
        string? key;
        try { key = LoadKey(provider); }
        catch (Exception) { key = null; }
        keys[provider.Id] = key;
        return key;
    }

    /// Reads the Credential Manager, or the sealed file of the app lock. Throws when the read is
    /// refused; null when there is no key.
    public string? LoadKey(BypassProvider provider)
    {
        if (keyLookup is not null) return keyLookup(provider.Id);
        string? key = Secrets.Shared.Load(provider.Id, CredentialStore.BypassService);
        keys[provider.Id] = key;
        return key;
    }

    public bool SetKey(string? key, BypassProvider provider)
    {
        try
        {
            if (!string.IsNullOrEmpty(key))
            {
                Secrets.Shared.Save(key, provider.Id, CredentialStore.BypassService);
                keys[provider.Id] = key;
            }
            else
            {
                Secrets.Shared.Delete(provider.Id, CredentialStore.BypassService);
                keys[provider.Id] = null;
            }
            OnPropertyChanged(nameof(Providers));
            return true;
        }
        catch (Exception error)
        {
            keys.Remove(provider.Id);
            OnError?.Invoke(error, !string.IsNullOrEmpty(key) ? "The API key was not saved" : "The API key was not removed");
            OnPropertyChanged(nameof(Providers));
            return false;
        }
    }

    // MARK: Queue

    /// The most links that wait or run: a page or another app can send links without end, and
    /// each one is a request to third-party services.
    public const int QueueLimit = 200;

    public void Enqueue(IReadOnlyList<string> links)
    {
        if (shutDown) return;
        var known = Jobs.Where(j => !j.IsFinished).Select(j => j.Link).ToHashSet();
        int left = QueueLimit - known.Count;
        bool full = false;
        // A link to this PC or the local network never goes to a third-party service.
        foreach (var link in links)
        {
            if (!PublicAddress.Allows(link) || known.Contains(link)) continue;
            if (left <= 0)
            {
                full = true;
                break;
            }
            known.Add(link);
            left--;
            Jobs.Add(new BypassJob(link));
        }
        if (full)
        {
            OnError?.Invoke(new InvalidOperationException($"Bypass keeps at most {QueueLimit} links that are not done. The other links were not added."),
                            "Too many links for Bypass");
        }
        StartIfNeeded();
    }

    /// A new job takes the place of the old one, which stops.
    public void Retry(BypassJob job)
    {
        int index = Jobs.IndexOf(job);
        if (index < 0) return;
        Stop(job);
        Jobs[index] = new BypassJob(job.Link);
        StartIfNeeded();
    }

    public void Remove(BypassJob job)
    {
        Stop(job);
        Jobs.Remove(job);
    }

    public void ClearFinished()
    {
        foreach (var job in Jobs.Where(j => j.IsFinished).ToList()) Jobs.Remove(job);
    }

    public void Shutdown()
    {
        shutDown = true;
        foreach (var job in Jobs) Stop(job);
        Browser?.Close();
        session.CancelPendingRequests();
        session.Dispose();
        settings.PropertyChanged -= OnSettingsChanged;
    }

    public void SkipService() => skipRequested = true;

    /// Takes the MEGA links that the panel shows now.
    public void CollectNow() => collectRequested = true;

    /// Stops the job in the panel.
    public void CancelCurrent()
    {
        if (Current is { } current) Stop(current);
    }

    /// The job stops at its next check, then gives the panel to the next job.
    private void Stop(BypassJob job)
    {
        if (!job.IsFinished) job.Status = new BypassStatus.Failed("Stopped");
        job.Cancellation?.Cancel();
        job.ReleaseBrowser();
        if (job == Current) Browser?.Stop();
    }

    public void OpenLinks(BypassJob job, bool all = false)
    {
        if (job.MegaLinks.Count == 0) return;
        job.Opened = true;
        OnLinks?.Invoke(job.MegaLinks, all)?.Forget();
    }

    /// Links that run at the same time. A low number keeps the load on the free services low.
    internal const int ParallelJobs = 4;

    private void StartIfNeeded()
    {
        if (shutDown) return;
        foreach (var job in Jobs.ToList())
        {
            if (job.Status is not BypassStatus.Waiting || job.Task is not null) continue;
            if (Jobs.Count(j => j.Task is not null && !j.WaitsForYou) >= ParallelJobs) return;
            job.Status = new BypassStatus.Running("Reading the link");
            var cancellation = new CancellationTokenSource();
            job.Cancellation = cancellation;
            job.Task = Start(job, cancellation.Token);
        }
    }

    private async Task Start(BypassJob job, CancellationToken token)
    {
        // As a new task: the job starts after this turn of the UI thread.
        await Task.Yield();
        try
        {
            await Run(job, token);
        }
        catch (Exception error)
        {
            Debug.WriteLine($"Bypass job: {error}");
            job.ReleaseBrowser();
            if (!job.IsFinished) job.Status = new BypassStatus.Failed(token.IsCancellationRequested ? "Stopped" : error.Message);
        }
        job.Task = null;
        StartIfNeeded();
    }

    private async Task Run(BypassJob job, CancellationToken token)
    {
        var assist = new List<BypassProvider>();
        var links = await Automatic(job.Link, job, 0, assist, token);
        job.ReleaseBrowser();
        if (links.Count == 0 && !token.IsCancellationRequested)
        {
            job.Steps = 0;
            // The next link in the queue can start while this one waits for you.
            job.WaitsForYou = true;
            StartIfNeeded();
            links = await WithYou(job, assist, token);
            job.ReleaseBrowser();
        }
        var found = await ValidLinks(links);
        if (token.IsCancellationRequested)
        {
            // A step can set a status after the stop.
            job.Status = new BypassStatus.Failed("Stopped");
            return;
        }
        if (found.Count > LinkCenter.OpenLimit)
        {
            job.Attempts.Add($"{found.Count} MEGA links: only the first {LinkCenter.OpenLimit} are kept");
        }
        links = [.. found.Take(LinkCenter.OpenLimit)];
        job.MegaLinks = links;
        job.Status = links.Count == 0 ? new BypassStatus.Failed(FailureText(job.Link)) : new BypassStatus.Done(links.Count);
        if (links.Count > 0 && settings.BypassAutoOpen) OpenLinks(job);
    }

    /// Only real MEGA links, each once: a page scan gives what the page has. Off the UI
    /// thread: a page can have many.
    public static Task<List<string>> ValidLinks(IEnumerable<string> links)
    {
        string text = string.Join("\n", links);
        return Task.Run(() => LinkParser.Links(text).Select(l => l.Link).ToList());
    }

    // MARK: Panel

    /// Runs work in the panel. The jobs take turns; a job that has the panel keeps it.
    /// Null when the job stops before its turn.
    private async Task<List<string>?> WithPanel(BypassJob job, string waiting, Func<Task<List<string>>> work, CancellationToken token)
    {
        if (Current == job) return await work();
        if (panelBusy)
        {
            if (token.IsCancellationRequested) return null;
            job.Status = new BypassStatus.Running(waiting);
            var id = Guid.NewGuid();
            var turn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            panelQueue.Add((id, turn));
            var context = SynchronizationContext.Current;
            bool given;
            using (token.Register(() =>
            {
                if (context is not null) context.Post(_ => LeavePanelQueue(id), null);
                else LeavePanelQueue(id);
            }))
            {
                given = await turn.Task;
            }
            if (!given) return null;
        }
        else
        {
            panelBusy = true;
        }
        Current = job;
        skipRequested = false;
        collectRequested = false;
        try
        {
            if (token.IsCancellationRequested) return null;
            return await work();
        }
        finally
        {
            GivePanelOn();
        }
    }

    private void GivePanelOn()
    {
        Current = null;
        Provider = null;
        WaitingForYou = false;
        Browser?.Stop();
        if (panelQueue.Count == 0)
        {
            panelBusy = false;
            // No job needs the panel: close its web view. This frees its memory and the locker cookies.
            Browser?.Close();
            Browser = null;
            panelBrowser = null;
        }
        else
        {
            var next = panelQueue[0];
            panelQueue.RemoveAt(0);
            next.Turn.TrySetResult(true);
        }
    }

    private void LeavePanelQueue(Guid id)
    {
        int index = panelQueue.FindIndex(e => e.Id == id);
        if (index < 0) return;
        var entry = panelQueue[index];
        panelQueue.RemoveAt(index);
        entry.Turn.TrySetResult(false);
    }

    private static bool IsAdmaven(string link)
        => Uri.TryCreate(link, UriKind.Absolute, out var url) && url.Host.Length > 0
           && BypassHosts.Matches(url.Host.ToLowerInvariant(), BypassProvider.Admaven);

    private static string FailureText(string link)
    {
        if (!IsAdmaven(link)) return "No MEGA links found";
        return "Admaven locker: its address is given only after an offer, so free services cannot open it. Add an izen.lol or bypass.vip API key in Settings > Bypass.";
    }

    // MARK: Step 1: automatic

    private abstract record Outcome
    {
        public sealed record Mega(List<string> Links) : Outcome;
        public sealed record Result(Uri Url) : Outcome;
        public sealed record Failed(string Reason) : Outcome;
        /// A captcha needs you; the service is kept for step 2.
        public sealed record NeedsYou : Outcome;
    }

    private abstract record APIEvent
    {
        public sealed record Answer(int Index, Outcome Outcome) : APIEvent;
        public sealed record HeadStartOver(int Index) : APIEvent;
    }

    /// Links in a chain (a locker, a paste, a locker in that paste…).
    private const int MaxDepth = 5;
    /// The web services are slow: they get the link itself and the next link of the chain
    /// (the output of a locker that is another locker), not the links after it.
    private const int PageDepth = 1;
    /// Time that each API service has alone before the next one starts too.
    private static readonly TimeSpan headStart = TimeSpan.FromSeconds(5);
    /// The largest reply of an API, and the most of a page that is read.
    private const int MaxReply = 4_000_000;
    /// The time between two bytes of a page.
    private static readonly TimeSpan pageIdle = TimeSpan.FromSeconds(20);
    private const string NoWebView = "The web view did not start (Microsoft Edge WebView2 Runtime)";

    private async Task<List<string>> Automatic(string link, BypassJob job, int depth, List<BypassProvider> assist, CancellationToken token)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var original) || !job.Visit(original)) return [];
        // A MEGA link in the address itself (percent-encoded or in Base64) needs no request.
        var direct = MegaLinkFinder.Links(link);
        if (direct.Count > 0)
        {
            job.Attempts.Add("MEGA link in the address");
            return direct;
        }
        // The app first reads the link itself: short links, mirror domains and pastes need no service.
        var local = await ReadLocally(original, job, depth, assist, token);
        // A locker found after the link, that is not there any more, needs no service.
        if (local.Links.Count > 0 || (local.Gone && depth > 0)) return local.Links;
        if (local.Resolved is { } resolved && (IsProtector(resolved) || !IsProtector(original)))
        {
            job.Attempts.Add($"Redirect: {HostText(resolved)}");
            job.Visited.Add(resolved.AbsoluteUri);
            link = resolved.AbsoluteUri;
        }
        if (depth == 0) job.Target = link;
        return await ViaServices(link, job, depth, assist, token);
    }

    /// The API services, then the web services.
    private async Task<List<string>> ViaServices(string link, BypassJob job, int depth, List<BypassProvider> assist, CancellationToken token)
    {
        // Also a result of a service or of a page: an address of this PC or the local network
        // never goes to a third-party service.
        if (!PublicAddress.Allows(link))
        {
            job.Attempts.Add("The address is not on the internet: no service gets it");
            return [];
        }
        var apis = Providers.Where(p => IsEnabled(p) && p.IsAPI && !p.WithYouOnly && p.Supports(link)).ToList();
        var links = await ViaAPIs(apis, link, job, depth, assist, token);
        if (links.Count > 0 || depth > PageDepth || !usesWebViews) return links;
        var pages = Providers.Where(p => IsEnabled(p) && p.Kind == BypassProviderKind.Page && p.Supports(link) && !p.WithYouOnly).ToList();
        // An Admaven locker gives its address only after a captcha or an offer. In the
        // background the web services stop at the captcha or go to an ad page: they wait
        // for you at once.
        if (IsAdmaven(link))
        {
            foreach (var page in pages)
            {
                if (!assist.Contains(page)) assist.Add(page);
            }
            job.Attempts.Add("Admaven locker: the services with a captcha wait for you");
            return [];
        }
        foreach (var provider in pages)
        {
            if (token.IsCancellationRequested) return [];
            job.Status = new BypassStatus.Running(provider.Name);
            Outcome outcome = await BackgroundBrowser(job, token) is { } browser
                ? await ViaPage(provider, link, job, browser, interactive: false, token)
                : new Outcome.Failed(NoWebView);
            var found = await Use(outcome, provider, link, job, depth, assist, token);
            if (found.Count > 0) return found;
        }
        return [];
    }

    /// The API services run together, in order. The next one starts when those before it
    /// have failed, or when they give no answer in `headStart`. Thus a slow service does
    /// not stop the queue, and a fast answer sends the link to one service only.
    private async Task<List<string>> ViaAPIs(List<BypassProvider> apis, string link, BypassJob job, int depth,
                                             List<BypassProvider> assist, CancellationToken token)
    {
        using var group = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = new List<Task<APIEvent>>();
        int started = 0;
        var running = new List<int>();

        void StartNext()
        {
            if (started >= apis.Count || apis[started].Api is not { } api) return;
            int index = started;
            var provider = apis[index];
            started += 1;
            running.Add(index);
            pending.Add(Answer(index, api, provider));
            if (started < apis.Count) pending.Add(HeadStartOver(index));
            job.Status = new BypassStatus.Running(string.Join(" + ", running.Select(i => apis[i].Name)));
        }

        async Task<APIEvent> Answer(int index, BypassAPI api, BypassProvider provider)
            => new APIEvent.Answer(index, await ViaAPI(api, provider, link, group.Token));

        async Task<APIEvent> HeadStartOver(int index)
        {
            await Pause(headStart, group.Token);
            return new APIEvent.HeadStartOver(index);
        }

        try
        {
            StartNext();
            while (running.Count > 0 && !token.IsCancellationRequested && pending.Count > 0)
            {
                var next = await Task.WhenAny(pending);
                pending.Remove(next);
                switch (await next)
                {
                    case APIEvent.HeadStartOver over:
                        if (over.Index == started - 1) StartNext();
                        break;
                    case APIEvent.Answer answer:
                        running.Remove(answer.Index);
                        var links = await Use(answer.Outcome, apis[answer.Index], link, job, depth, assist, token);
                        if (links.Count > 0) return links;
                        // A failure gives the rest of its head start to the next service.
                        if (running.Count == 0 || answer.Index == started - 1) StartNext();
                        break;
                }
            }
            return [];
        }
        finally
        {
            group.Cancel();
        }
    }

    /// Writes what a service did and follows its result.
    private async Task<List<string>> Use(Outcome outcome, BypassProvider provider, string link, BypassJob job,
                                         int depth, List<BypassProvider> assist, CancellationToken token)
    {
        switch (outcome)
        {
            case Outcome.Mega mega:
                job.Attempts.Add($"{provider.Name}: {mega.Links.Count} MEGA link(s)");
                return mega.Links;
            case Outcome.Result result:
                var url = result.Url;
                if (IsSameLocker(url, link))
                {
                    job.Attempts.Add($"{provider.Name}: only the next redirect of the same locker");
                    return [];
                }
                job.Attempts.Add($"{provider.Name}: {HostText(url)}");
                // A web service can go to an ad page by itself: its result gets no slow script
                // check, and the service is kept for the end, where you can solve its captcha.
                var links = await Follow(url, job, depth + 1, provider.IsAPI, assist, token);
                if (links.Count == 0 && !provider.IsAPI && !assist.Contains(provider)) assist.Add(provider);
                return links;
            case Outcome.Failed failed:
                job.Attempts.Add($"{provider.Name}: {failed.Reason}");
                break;
            case Outcome.NeedsYou:
                job.Attempts.Add($"{provider.Name}: captcha, kept for the end");
                if (!assist.Contains(provider)) assist.Add(provider);
                break;
        }
        return [];
    }

    /// A "result" on a mirror domain with the same locker ID is only a redirect.
    private static bool IsSameLocker(Uri url, string link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var original)) return false;
        if (url.AbsoluteUri == link) return true;
        static string Key(Uri u) => Uri.UnescapeDataString(u.AbsolutePath) + "?" + Uri.UnescapeDataString(u.Query.TrimStart('?'));
        string host = url.Host.ToLowerInvariant();
        string originalHost = original.Host.ToLowerInvariant();
        bool sameFamily = BypassHosts.Matches(host, BypassProvider.Admaven) && BypassHosts.Matches(originalHost, BypassProvider.Admaven);
        return (sameFamily || host == originalHost) && Key(url) == Key(original);
    }

    /// Reads a result: MEGA links in the address, another protector, or a page with links.
    private async Task<List<string>> Follow(Uri url, BypassJob job, int depth, bool scripts, List<BypassProvider> assist, CancellationToken token)
    {
        var direct = MegaLinkFinder.Links(url.AbsoluteUri);
        if (direct.Count > 0)
        {
            job.Attempts.Add("MEGA link in the address");
            return direct;
        }
        if (depth > MaxDepth || token.IsCancellationRequested) return [];
        if (IsProtector(url))
        {
            job.Attempts.Add($"Next protector: {HostText(url)}");
            return await Automatic(url.AbsoluteUri, job, depth, assist, token);
        }
        if (!job.Visit(url)) return [];
        // Most result pages (pastes, link lists) have the links in their HTML.
        var local = await ReadLocally(url, job, depth, assist, token);
        if (local.Links.Count > 0) return local.Links;
        if (local.Resolved is { } resolved && IsProtector(resolved))
        {
            return await Follow(resolved, job, depth + 1, true, assist, token);
        }
        // Pages that build their links with scripts.
        List<string> links = [];
        if (scripts && !local.Gone && usesWebViews)
        {
            var page = local.Resolved ?? url;
            if (job.WaitsForYou && Current == job && Browser is { } panel)
            {
                // Step 2: the page shows in the panel, where you can do its steps.
                job.Status = new BypassStatus.NeedsYou("Do the steps of the result page in the panel, then press Collect Now");
                links = await Collect(page, panel, 180, interactive: true, token);
            }
            else
            {
                job.Status = new BypassStatus.Running("Reading the result");
                if (await BackgroundBrowser(job, token) is { } browser) links = await Collect(page, browser, 25, interactive: false, token);
                if (links.Count == 0 && !job.ResultPages.Contains(page)) job.ResultPages.Add(page);
            }
        }
        if (links.Count > 0) return links;
        job.Attempts.Add("No MEGA links in the result page");
        // A result with no MEGA links is often the next locker, on a domain that is not in
        // the list of protectors: it goes through the services like the first link.
        var next = local.Resolved ?? url;
        string host = next.Host.ToLowerInvariant();
        if (local.Gone || depth >= MaxDepth || token.IsCancellationRequested || host.Length == 0
            || IsIgnored(host) || BypassHosts.IsMega(host)) return [];
        job.Attempts.Add($"The result can be another locker: {host} goes through the services too");
        return await ViaServices(next.AbsoluteUri, job, depth, assist, token);
    }

    private bool IsProtector(Uri url)
        => url.Host.Length > 0 && BypassHosts.Matches(url.Host.ToLowerInvariant(), settings.ProtectorHosts);

    /// What the app finds in a link with no service.
    private sealed class LocalRead
    {
        public List<string> Links { get; set; } = [];
        /// The address after the HTTP redirects, when it is a different one.
        public Uri? Resolved { get; init; }
        /// The page is not there (HTTP 404 or 410).
        public bool Gone { get; init; }
    }

    /// Reads a link on this PC: the HTTP redirects (short links, mirror domains), the MEGA
    /// links in the HTML, and the links that go on (a chain of pastes, a locker in a paste).
    private async Task<LocalRead> ReadLocally(Uri url, BypassJob job, int depth, List<BypassProvider> assist, CancellationToken token)
    {
        if (EmbeddedDestination(url) is { } destination)
        {
            job.Attempts.Add($"Destination in the address: {HostText(destination)}");
            return new LocalRead { Links = await Follow(destination, job, depth + 1, true, assist, token) };
        }
        job.Status = new BypassStatus.Running("Reading the page");
        var page = await FetchPage(url, token);
        // Some paste sites send part of the visits to another site, where the page is not there.
        for (int i = 0; i < 4; i++)
        {
            if (page is not { } tried || tried.Status is not (404 or 410) || tried.Final.Host == url.Host
                || token.IsCancellationRequested) break;
            page = await FetchPage(url, token);
        }
        if (page is not { } loaded)
        {
            job.Attempts.Add($"{HostText(url, "The link")}: the app could not read the page");
            return new LocalRead();
        }
        var (final, status, html) = loaded;
        // A short link that redirects to MEGA: the redirect stops at the MEGA link.
        var redirected = MegaLinkFinder.Links(final.AbsoluteUri);
        if (redirected.Count > 0)
        {
            job.Attempts.Add($"{HostText(url, "The link")}: redirects to MEGA");
            return new LocalRead { Links = redirected };
        }
        // A locker page has links to its own sites only; look for other lockers in other pages.
        IReadOnlySet<string> protectors = IsProtector(final) ? new HashSet<string>() : settings.ProtectorHosts.ToHashSet();
        var found = await Task.Run(() => ReadHtml(html, final, protectors));
        var read = new LocalRead
        {
            Links = found.Mega,
            Resolved = final.AbsoluteUri == PublicAddress.Secure(url).AbsoluteUri ? null : final,
            Gone = status is 404 or 410,
        };
        if (read.Gone) job.Attempts.Add($"{HostText(final, "The page")}: HTTP {status}, the page is not there");
        if (read.Links.Count > 0)
        {
            job.Attempts.Add($"{HostText(final, "The page")}: {read.Links.Count} MEGA link(s) in the page");
            return read;
        }
        foreach (var next in found.Next)
        {
            if (token.IsCancellationRequested) break;
            job.Attempts.Add($"Next link: {HostText(next)}");
            read.Links = await Follow(next, job, depth + 1, true, assist, token);
            if (read.Links.Count > 0) break;
        }
        return read;
    }

    /// Off the UI thread: a page can be large, and anyone can write its HTML.
    private static (List<string> Mega, List<Uri> Next) ReadHtml(string html, Uri page, IReadOnlySet<string> protectors)
    {
        var mega = MegaLinkFinder.Links(html);
        if (mega.Count > 0) return (mega, []);
        return ([], NextLinks(html, page, protectors, 2));
    }

    /// An anchor: its attributes and its text. Each part has a limit, and the tag and the
    /// text stop at the next tag or anchor: the work grows with the page, not faster.
    [GeneratedRegex("""<a\b([^<>]{0,2048})>((?:[^<]|<(?!a\b)){0,400}?)</a>""", RegexOptions.IgnoreCase)]
    private static partial Regex AnchorPattern();

    [GeneratedRegex("""\bhref\s{0,16}=\s{0,16}["']([^"']{1,2048})["']""", RegexOptions.IgnoreCase)]
    private static partial Regex HrefPattern();

    [GeneratedRegex("""https?://[^\s"'<>\\]+""", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();

    [GeneratedRegex("""https?://[^\s"'<>]+""")]
    private static partial Regex ResultUrlPattern();

    /// The first `limit` links of a page that go on to the MEGA links: "Mega link" buttons
    /// (a chain of pastes), and links to the lockers in `protectors` (a locker in a paste).
    public static List<Uri> NextLinks(string html, Uri page, IReadOnlySet<string> protectors, int limit)
    {
        var found = new List<Uri>();
        var seen = new HashSet<string>();
        string pageAddress = page.AbsoluteUri;
        void Add(Uri url)
        {
            if (url.Scheme.ToLowerInvariant() is "http" or "https" && url.AbsoluteUri != pageAddress && seen.Add(url.AbsoluteUri)) found.Add(url);
        }
        foreach (Match match in AnchorPattern().Matches(html))
        {
            if (found.Count >= limit) break;
            var attributes = match.Groups[1];
            if (!match.Groups[2].ValueSpan.Contains("mega", StringComparison.OrdinalIgnoreCase)) continue;
            var href = HrefPattern().Match(html, attributes.Index, attributes.Length);
            if (!href.Success
                || !Uri.TryCreate(page, href.Groups[1].Value.Replace("&amp;", "&", StringComparison.Ordinal), out var url)
                || !url.IsAbsoluteUri) continue;
            string host = url.Host.ToLowerInvariant();
            if (host.Length == 0 || BypassHosts.IsMega(host) || IsIgnored(host)) continue;
            Add(url);
        }
        if (found.Count >= limit || protectors.Count == 0) return found;
        string pageHost = page.Host.ToLowerInvariant();
        foreach (Match match in UrlPattern().Matches(html))
        {
            if (found.Count >= limit) break;
            if (!Uri.TryCreate(match.Value.Replace("&amp;", "&", StringComparison.Ordinal), UriKind.Absolute, out var url)) continue;
            string host = url.Host.ToLowerInvariant();
            if (host.Length == 0 || host == pageHost || url.AbsolutePath.Length <= 1) continue;
            // Locker links are on the domain itself; subdomains are its scripts and pages.
            if (protectors.Contains(host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host)) Add(url);
        }
        return found;
    }

    /// Linkvertise "dynamic" links have the destination in the address, in Base64 (r=…).
    public static Uri? EmbeddedDestination(Uri url)
    {
        if (!url.AbsolutePath.Contains("/dynamic", StringComparison.Ordinal) || Percent.QueryValue(url, "r") is not { } value) return null;
        string base64 = value.Replace('-', '+').Replace('_', '/');
        base64 += new string('=', (4 - base64.Length % 4) % 4);
        var bytes = new byte[base64.Length * 3 / 4];
        if (!Convert.TryFromBase64String(base64, bytes, out int written) || Percent.Utf8(bytes.AsSpan(0, written)) is not { } text) return null;
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var destination) || !IsWeb(destination)) return null;
        return destination;
    }

    private async Task<Outcome> ViaAPI(BypassAPI api, BypassProvider provider, string link, CancellationToken token)
    {
        // The list of a job is made at its start: a service turned off since then gets nothing.
        if (!IsEnabled(provider)) return new Outcome.Failed("Turned off");
        string encoded = Percent.Encode(link);
        if (!Uri.TryCreate(api.Endpoint.Replace("{url}", encoded, StringComparison.Ordinal), UriKind.Absolute, out var url))
        {
            return new Outcome.Failed("Bad address");
        }
        using var request = new HttpRequestMessage(api.Method == BypassAPI.HttpMethodKind.Get ? HttpMethod.Get : HttpMethod.Post, url);
        foreach (var (name, value) in api.Headers) request.Headers.TryAddWithoutValidation(name, value);
        if (api.KeyHeader is { } header && Key(provider) is { } key)
        {
            request.Headers.TryAddWithoutValidation(header, api.Bearer ? $"Bearer {key}" : key);
        }
        if (api.Method == BypassAPI.HttpMethodKind.PostJson)
        {
            var body = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(body, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                writer.WriteString("url", link);
                writer.WriteEndObject();
            }
            request.Content = new ByteArrayContent(body.WrittenSpan.ToArray());
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(provider.Timeout));
        try
        {
            var redirects = new RedirectGuard(api.KeyHeader);
            var reply = await ReadReply(session, request, redirects, limit.Token);
            // A redirect to a MEGA link stops there (see RedirectGuard): the link is the answer.
            if (redirects.MegaLink is { } mega) return new Outcome.Result(mega);
            return await Task.Run(() => OutcomeOf(reply));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new Outcome.Failed("No answer in time");
        }
        catch (Exception error)
        {
            return new Outcome.Failed(token.IsCancellationRequested ? "Stopped" : Describe(error));
        }
    }

    private static string Describe(Exception error)
        => error is HttpRequestException { InnerException: HttpRequestException inner } ? inner.Message : error.Message;

    /// Reads a JSON reply or an event stream ("data: {...}" lines).
    private static async Task<APIReply> ReadReply(HttpClient session, HttpRequestMessage request, RedirectGuard guard, CancellationToken token)
    {
        var (response, _) = await BypassHttp.Send(session, request, guard, null, token).ConfigureAwait(false);
        using (response)
        {
            int status = (int)response.StatusCode;
            string type = BypassHttp.ContentType(response);
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var buffer = new byte[16_384];
            int read;
            if (type.Contains("event-stream", StringComparison.Ordinal))
            {
                var last = new APIReply(status);
                // Byte by byte: a line with no end counts toward the limit too.
                var line = new List<byte>();
                int received = 0;
                while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    for (int i = 0; i < read; i++)
                    {
                        if (++received > MaxReply) throw new IOException("The reply is too large.");
                        if (buffer[i] != (byte)'\n')
                        {
                            line.Add(buffer[i]);
                            continue;
                        }
                        if (Event(line, status) is { } reply)
                        {
                            last = reply;
                            if (last.IsFinal) return last;
                        }
                        line.Clear();
                    }
                }
                return Event(line, status) ?? last;
            }
            using var data = new MemoryStream();
            while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                data.Write(buffer, 0, read);
                if (data.Length > MaxReply) throw new IOException("The reply is too large.");
            }
            return APIReply.FromBody(status, data.ToArray());
        }
    }

    /// The JSON of a "data: {...}" line of an event stream.
    private static APIReply? Event(List<byte> line, int status)
    {
        if (Percent.Utf8(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(line)) is not { } text
            || !text.StartsWith("data:", StringComparison.Ordinal)) return null;
        try
        {
            using var document = JsonDocument.Parse(text[5..].Trim());
            return document.RootElement.ValueKind == JsonValueKind.Object ? new APIReply(status, document.RootElement) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// The parts of the many reply formats that matter.
    public sealed class APIReply
    {
        public int Status { get; }
        public bool? Success { get; }
        public string? Result { get; }
        public string? Message { get; }

        public APIReply(int status, JsonElement? json = null, string? text = null)
        {
            Status = status;
            JsonElement? root = json is { ValueKind: JsonValueKind.Object } value ? value : null;
            JsonElement? nested = root is { } r && r.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object ? data : null;
            string? First(params string[] keys)
            {
                foreach (var key in keys)
                {
                    if (Text(root, key) is { } top) return top;
                    if (Text(nested, key) is { } inner) return inner;
                }
                return null;
            }
            if (root is { } item && item.TryGetProperty("success", out var flag) && Flag(flag) is { } success)
            {
                Success = success;
            }
            else if (Text(root, "status", allowEmpty: true) is { } state)
            {
                Success = state == "success" ? true : state is "error" or "failed" ? false : null;
            }
            Result = First("finalUrl", "destination", "bypassed", "result", "url", "link", "bypassed_url");
            Message = First("error", "message", "detail", "reason") ?? (Success == false ? Result : null);
            bool empty = root is not { } members || !members.EnumerateObject().Any();
            if (Result is null && empty && text is { Length: < 4000 }) Result = text;
        }

        public bool IsFinal => Success is not null;

        /// A JSON reply; the text too, for a reply that is not JSON.
        internal static APIReply FromBody(int status, byte[] body)
        {
            string? text = Percent.Utf8(body);
            try
            {
                using var document = JsonDocument.Parse(body);
                return new APIReply(status, document.RootElement, text);
            }
            catch (JsonException)
            {
                return new APIReply(status, null, text);
            }
        }

        private static string? Text(JsonElement? element, string key, bool allowEmpty = false)
        {
            if (element is not { } item || !item.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) return null;
            string text = value.GetString()!;
            return allowEmpty || text.Length > 0 ? text : null;
        }

        /// true and false; also 1 and 0, as Foundation reads a JSON number as a Bool.
        private static bool? Flag(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when value.TryGetDouble(out double number) && number is 0 or 1 => number == 1,
            _ => null,
        };
    }

    /// Off the UI thread: a reply can be large.
    private static Outcome OutcomeOf(APIReply reply)
    {
        if (reply.Success == false || reply.Status is < 200 or >= 300)
        {
            return new Outcome.Failed(reply.Message ?? $"HTTP {reply.Status}");
        }
        if (reply.Result is not { } result) return new Outcome.Failed(reply.Message ?? "No result");
        var mega = MegaLinkFinder.Links(result);
        if (mega.Count > 0) return new Outcome.Mega(mega);
        string trimmed = result.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var url) && IsWeb(url)) return new Outcome.Result(url);
        if (ResultUrlPattern().Match(trimmed) is { Success: true } first && Uri.TryCreate(first.Value, UriKind.Absolute, out var found))
        {
            return new Outcome.Result(found);
        }
        return new Outcome.Failed("The result has no link");
    }

    /// Loads a page and its HTTP redirects; returns the last address, the HTTP status and
    /// the text (empty for an error page). Files are not loaded; only the first 4 MB of a page are read.
    private async Task<(Uri Final, int Status, string Html)?> FetchPage(Uri url, CancellationToken token)
    {
        // The time between two bytes has a limit, and a page that sends slowly has a total limit too.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            return await ReadPage(url, session, limit.Token);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// Off the UI thread: a page can be large.
    private static async Task<(Uri Final, int Status, string Html)?> ReadPage(Uri url, HttpClient session, CancellationToken token)
    {
        if (!PublicAddress.Allows(url)) return null;
        url = PublicAddress.Secure(url);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,*/*");
        var redirects = new RedirectGuard();
        HttpResponseMessage response;
        Uri final;
        try
        {
            (response, final) = await BypassHttp.Send(session, request, redirects, pageIdle, token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
        using (response)
        {
            // The MEGA page itself is not needed: its address is the result.
            if (redirects.MegaLink is { } mega) return (mega, 200, "");
            string type = BypassHttp.ContentType(response).ToLowerInvariant();
            if (type.Length == 0) type = "text/html";
            int status = (int)response.StatusCode;
            if (status >= 400) return (final, status, "");
            if (!(type.StartsWith("text/", StringComparison.Ordinal) || type.Contains("html", StringComparison.Ordinal)
                  || type.Contains("json", StringComparison.Ordinal))) return null;
            byte[] data;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                data = await ReadStart(stream, MaxReply, pageIdle, token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return null;
            }
            // Links in scripts and JSON have escaped slashes.
            string text = Encoding.UTF8.GetString(data).Replace("\\/", "/", StringComparison.Ordinal);
            return (final, status, text);
        }
    }

    /// The first `limit` bytes of a stream; `idle`: the time limit between two reads.
    private static async Task<byte[]> ReadStart(Stream stream, int limit, TimeSpan idle, CancellationToken token)
    {
        using var data = new MemoryStream();
        var buffer = new byte[65_536];
        while (data.Length < limit)
        {
            int read;
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                wait.CancelAfter(idle);
                read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - data.Length)), wait.Token).ConfigureAwait(false);
            }
            if (read == 0) break;
            data.Write(buffer, 0, read);
        }
        return data.ToArray();
    }

    private async Task<Outcome> ViaPage(BypassProvider provider, string link, BypassJob job, BypassBrowser browser,
                                        bool interactive, CancellationToken token)
    {
        // The list of a job is made at its start: a service turned off since then gets nothing.
        if (!IsEnabled(provider)) return new Outcome.Failed("Turned off");
        string encoded = Percent.Encode(link);
        // The izen.lol page takes the key in its address: only when the izen.lol API is on.
        var izen = BypassProvider.All.FirstOrDefault(p => p.Id == "izen-api");
        string izenKey = izen is not null && IsEnabled(izen) ? Key(izen) ?? "" : "";
        string address = provider.Start.Replace("{url}", encoded, StringComparison.Ordinal)
            .Replace("{izenKey}", Percent.Encode(izenKey), StringComparison.Ordinal);
        if (!Uri.TryCreate(address, UriKind.Absolute, out var start)) return new Outcome.Failed("Bad address");
        browser.Load(start);
        await browser.WaitUntilLoaded(25, token);
        var baseline = ((await browser.Scan(provider.Result, token))?.AllLinks ?? []).ToHashSet();
        string? origin = Uri.TryCreate(link, UriKind.Absolute, out var linkUrl) ? linkUrl.Host.ToLowerInvariant() : null;
        string? serviceHost = provider.Host?.ToLowerInvariant();
        bool IsService(string host) => serviceHost is not null && (host == serviceHost || host.EndsWith("." + serviceHost, StringComparison.Ordinal));

        long deadline = Now + (interactive ? 180_000 : 45_000);
        long? captchaSince = null;
        int clicks = 0;
        long lastClick = long.MinValue / 2;
        string? lastCandidate = null;
        while (Now < deadline)
        {
            if (token.IsCancellationRequested) return new Outcome.Failed("Stopped");
            if (interactive && skipRequested) return new Outcome.Failed("Skipped");
            await Pause(TimeSpan.FromMilliseconds(700), token);

            if (provider.Input is { } input && clicks < 3 && Now - lastClick > 12_000)
            {
                string state = await browser.Fill(link, input, provider.Submit, token);
                if (state is "clicked" or "submitted" or "enter")
                {
                    clicks += 1;
                    lastClick = Now;
                }
            }
            if (await browser.Scan(provider.Result, token) is not { } page) continue;
            if (page.Mega.Count > 0 || (interactive && collectRequested))
            {
                await Pause(TimeSpan.FromMilliseconds(900), token);
                var final = await browser.Scan(provider.Result, token);
                return new Outcome.Mega([.. final?.Mega ?? page.Mega]);
            }
            if (page.Captcha)
            {
                captchaSince ??= Now;
                // In step 1 nobody waits for a captcha: Turnstile often passes by itself in
                // a few seconds; if not, the service waits for step 2.
                if (!interactive && Now - captchaSince > 12_000) return new Outcome.NeedsYou();
                if (interactive) deadline = Math.Max(deadline, Now + 30_000);
            }
            else
            {
                captchaSince = null;
            }
            // The service sent the result back in the address (?redirect=<destination>).
            if (browser.HandedBack.Count > 0 && browser.HandedBack[^1] is var destination && !IsSameLocker(destination, link)
                && destination.Host.Length > 0 && !IsService(destination.Host.ToLowerInvariant()))
            {
                return new Outcome.Result(destination);
            }
            if (browser.CurrentUrl is { } current && Percent.QueryValue(current, "redirect") is { } value
                && Uri.TryCreate(value, UriKind.Absolute, out var handed) && IsWeb(handed) && !IsSameLocker(handed, link))
            {
                browser.Stop();
                return new Outcome.Result(handed);
            }
            // The service went to the destination by itself.
            if (browser.CurrentUrl is { } shown && shown.Host.ToLowerInvariant() is { Length: > 0 } host
                && !IsService(host) && host != origin && !IsIgnored(host))
            {
                return new Outcome.Result(shown);
            }
            var candidates = (page.Result is { } result ? [result] : Array.Empty<string>())
                .Concat(page.Inputs).Concat(page.Urls).Concat(browser.PopupUrls.Select(u => u.AbsoluteUri))
                .Where(candidate =>
                {
                    if (candidate == link || (baseline.Contains(candidate) && candidate != page.Result)
                        || !Uri.TryCreate(candidate, UriKind.Absolute, out var candidateUrl) || candidateUrl.Host.Length == 0) return false;
                    string candidateHost = candidateUrl.Host.ToLowerInvariant();
                    return !IsService(candidateHost) && candidateHost != origin && !IsIgnored(candidateHost);
                });
            if (candidates.FirstOrDefault() is { } candidate)
            {
                // Take it when it stays the same for two turns.
                if (candidate == lastCandidate && Uri.TryCreate(candidate, UriKind.Absolute, out var url)) return new Outcome.Result(url);
                lastCandidate = candidate;
            }
        }
        return new Outcome.Failed("No result in time");
    }

    /// Opens a page in a web view and collects its MEGA links.
    private async Task<List<string>> Collect(Uri url, BypassBrowser browser, double seconds, bool interactive, CancellationToken token)
    {
        browser.Load(url);
        await browser.WaitUntilLoaded(25, token);
        long deadline = Now + (long)(seconds * 1000);
        int lastCount = -1;
        while (Now < deadline)
        {
            if (token.IsCancellationRequested || (interactive && skipRequested)) return [];
            await Pause(TimeSpan.FromMilliseconds(800), token);
            // The link can be in an address and not in the page: a pop-up, a destination
            // handed back, or the page went to MEGA. Only the last ones and short ones: a page
            // can make many, and very long ones.
            var addresses = new[] { browser.CurrentUrl }.OfType<Uri>().Concat(browser.PopupUrls).Concat(browser.HandedBack)
                .Select(u => u.AbsoluteUri).Where(a => a.Length <= BypassBrowser.MaxAddressLength);
            var sent = MegaLinkFinder.Links(string.Join("\n", addresses));
            if (sent.Count > 0) return sent;
            if (await browser.Scan(null, token) is not { } page) continue;
            if (interactive && collectRequested) return [.. page.Mega];
            if (page.Mega.Count > 0)
            {
                if (page.Mega.Count == lastCount) return [.. page.Mega];
                lastCount = page.Mega.Count;
                continue;
            }
            if (page.Captcha && interactive) deadline = Math.Max(deadline, Now + 30_000);
        }
        return [];
    }

    // MARK: Step 2: with you

    private async Task<List<string>> WithYou(BypassJob job, List<BypassProvider> assist, CancellationToken token)
    {
        string link = job.Target ?? job.Link;
        var direct = Providers.FirstOrDefault(p => p.Kind == BypassProviderKind.Direct && IsEnabled(p));
        var first = Providers.Where(p => p.WithYouOnly && IsEnabled(p) && p.Supports(link)).ToList();
        var steps = first.Concat(assist.Where(p => !first.Contains(p))).Concat(direct is null ? [] : [direct]).ToList();
        var resultPages = job.ResultPages.Take(2).ToList();
        if (!usesWebViews || (steps.Count == 0 && resultPages.Count == 0)) return [];
        while (Browser is null)
        {
            var making = panelBrowser ??= MakeBrowser();
            var made = await making;
            if (made is null)
            {
                // The next job tries again.
                panelBrowser = null;
                job.Attempts.Add(NoWebView);
                return [];
            }
            // GivePanelOn can close this web view before this job gets it: then make a new one.
            if (panelBrowser == making) Browser = made;
        }
        return await WithPanel(job, "Waits for you: another link is in the panel", async () =>
        {
            if (Browser is not { } browser) return [];
            WaitingForYou = true;
            OnNeedsYou?.Invoke(Uri.TryCreate(job.Link, UriKind.Absolute, out var url) && url.Host.Length > 0 ? url.Host : job.Link);
            // A service already passed the locker: its result page comes first.
            foreach (var page in resultPages)
            {
                if (token.IsCancellationRequested) return [];
                Provider = null;
                skipRequested = false;
                collectRequested = false;
                job.Status = new BypassStatus.NeedsYou("Do the steps of the result page in the panel, then press Collect Now");
                var links = await Collect(page, browser, 180, interactive: true, token);
                job.Attempts.Add($"Result page with you ({HostText(page, "page")}): {links.Count} MEGA link(s)");
                if (links.Count > 0) return links;
            }
            foreach (var provider in steps)
            {
                if (token.IsCancellationRequested) return [];
                if (!IsEnabled(provider)) continue;
                Provider = provider;
                skipRequested = false;
                collectRequested = false;
                if (provider.Kind == BypassProviderKind.Direct)
                {
                    if (!Uri.TryCreate(link, UriKind.Absolute, out var page)) continue;
                    job.Status = new BypassStatus.NeedsYou("Do the steps of the page in the panel, then press Collect Now");
                    var links = await Collect(page, browser, 300, interactive: true, token);
                    job.Attempts.Add($"The page itself: {links.Count} MEGA link(s)");
                    if (links.Count > 0) return links;
                    continue;
                }
                job.Status = new BypassStatus.NeedsYou($"Solve the check of {provider.Name} in the panel");
                switch (await ViaPage(provider, link, job, browser, interactive: true, token))
                {
                    case Outcome.Mega { Links.Count: > 0 } mega:
                        return mega.Links;
                    case Outcome.Mega:
                        job.Attempts.Add($"{provider.Name} with you: no MEGA links");
                        break;
                    case Outcome.Result result:
                        var links = await Follow(result.Url, job, 1, true, [], token);
                        if (links.Count > 0) return links;
                        break;
                    case Outcome.Failed failed:
                        job.Attempts.Add($"{provider.Name} with you: {failed.Reason}");
                        break;
                }
            }
            return [];
        }, token) ?? [];
    }

    private static bool IsIgnored(string host) => BypassHosts.Matches(host, ignoredHosts);

    private static bool IsWeb(Uri url) => url.Scheme.ToLowerInvariant() is "http" or "https";

    /// The host of an address for the list, or the whole address.
    private static string HostText(Uri url) => url.Host.Length > 0 ? url.Host : url.AbsoluteUri;

    private static string HostText(Uri url, string fallback) => url.Host.Length > 0 ? url.Host : fallback;

    private static long Now => Environment.TickCount64;

    /// A wait that a stop ends early, with no error (the next check sees the stop).
    private static async Task Pause(TimeSpan duration, CancellationToken token)
    {
        try { await Task.Delay(duration, token); }
        catch (OperationCanceledException) { }
    }
}
