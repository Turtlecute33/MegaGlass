// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.Features.Links;
using MegaGlass.Model;
using Xunit;

namespace MegaGlass.Tests;

public class LinkTests
{
    private static readonly IReadOnlySet<string> Hosts = LinkSorter.DefaultProtectorHosts.ToHashSet();

    private static List<string> Links(string text) => [.. LinkParser.Links(text).Select(l => l.Link)];

    [Fact]
    public void ClosingTheShownLinkShowsTheNextLink()
    {
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToList();
        Assert.Equal(ids[2], LinkCenter.Successor(ids[1], ids, [ids[0], ids[2]]));
        Assert.Equal(ids[1], LinkCenter.Successor(ids[2], ids, [ids[0], ids[1]]));
        Assert.Equal(ids[1], LinkCenter.Successor(ids[0], ids, [ids[1], ids[2]]));
        Assert.Null(LinkCenter.Successor(ids[0], [ids[0]], []));
    }

    [Fact]
    public void ParserRejectsHostSubstringsAndDeduplicates()
    {
        Assert.Empty(LinkParser.Links("https://evilmega.nz/file/abc#key"));
        Assert.Empty(LinkParser.Links("https://evil.invalid/mega.nz/file/abc#key"));
        Assert.Single(LinkParser.Links("https://mega.nz/file/abc#key https://mega.nz/file/abc#key"));
        Assert.Single(LinkParser.Links("mega://folder/abc#key"));
        Assert.True(LinkParser.IsPasswordProtected("https://mega.nz/#P!encrypted"));
        Assert.False(LinkSorter.IsMega("mega.nz.evil.invalid"));
    }

    [Fact]
    public void BypassResultKeepsTheLargestLinks()
    {
        string[] links = ["a", "b", "c", "d", "e"];
        var sizes = new Dictionary<string, long> { ["a"] = 5, ["b"] = 100, ["c"] = 5, ["e"] = 40 };
        Assert.Equal(["b", "e"], LinkCenter.Pick(links, sizes, 2));
        // Same size: the first link wins. No size (d): last.
        Assert.Equal(["b", "e", "a", "c"], LinkCenter.Pick(links, sizes, 4));
        Assert.Equal(["a", "b"], LinkCenter.Pick(links, new Dictionary<string, long>(), 2));
        // A password-protected link has no size before the password: it is always kept.
        const string locked = "https://mega.nz/#P!fixture";
        Assert.Equal(["b", "c", locked],
                     LinkCenter.Pick(["a", locked, "b", "c"], new Dictionary<string, long> { ["a"] = 1, ["b"] = 3, ["c"] = 2 }, 2));
    }

    [Fact]
    public void BypassToastCountsLinksWithAPasswordApart()
    {
        string[] locked = ["https://mega.nz/#P!one", "https://mega.nz/#P!two"];
        var links = Enumerable.Range(0, 8).Select(i => $"https://mega.nz/file/{i}#key").Concat(locked).ToList();
        var shown = links.Take(3).Concat(locked).ToList();
        Assert.Equal("The 3 largest of 8 MEGA links, and 2 with a password, open in Open Links",
                     AppModel.BypassOpenedText(links, shown, 5, bySize: true));
        Assert.Equal("The 3 largest of 8 MEGA links open in Open Links",
                     AppModel.BypassOpenedText([.. links.Take(8)], [.. links.Take(3)], 3, bySize: true));
        Assert.Equal("5 of 10 MEGA links open in Open Links", AppModel.BypassOpenedText(links, shown, 5, bySize: false));
        Assert.Equal("5 MEGA links open in Open Links", AppModel.BypassOpenedText(shown, shown, 5, bySize: true));
    }

    [Fact]
    public void LinkEnginesThatPreviewsUseKeepRunning()
    {
        // Selected in this order: the first one least recently.
        var ids = Enumerable.Range(0, LinkCenter.EngineLimit).Select(_ => Guid.NewGuid()).ToList();
        Assert.Empty(LinkCenter.EnginesToStop(ids.Take(ids.Count - 1).ToList(), new HashSet<Guid>(), ids));
        Assert.Equal([ids[0]], LinkCenter.EnginesToStop(ids, new HashSet<Guid>(), ids));
        Assert.Equal([ids[1]], LinkCenter.EnginesToStop(ids, new HashSet<Guid> { ids[0] }, ids));
        // When a preview uses every engine, none stops.
        Assert.Empty(LinkCenter.EnginesToStop(ids, ids.ToHashSet(), ids));
    }

    [Fact]
    public void QueryBeforeTheKeyKeepsTheKey()
    {
        Assert.Equal(["https://mega.nz/file/AbCdEfGh#key123"], Links("https://mega.nz/file/AbCdEfGh?fbclid=IwAR0_x-Y#key123"));
        Assert.Equal(["https://mega.nz/folder/AbCd#Key/file/Sub"], Links("mega.nz/folder/AbCd?utm_source=x&utm_medium=y#Key/file/Sub"));
        Assert.Equal(["https://mega.nz/file/AbCd#Key"], Links("mega://file/AbCd?x=1#Key"));
        Assert.Equal(["https://mega.nz/file/AbCd#Key"], Links("Is it https://mega.nz/file/AbCd#Key?"));
        // A query never takes the key of the next link or of the page.
        Assert.Equal(["https://mega.nz/file/AAAA", "https://mega.nz/file/BBBB#k2"],
                     Links("https://mega.nz/file/AAAA?x=1,https://mega.nz/file/BBBB#k2"));
        Assert.Equal(["https://mega.nz/file/AAAA"], Links("""<a href="https://mega.nz/file/AAAA?x=1">a</a><a href="#top">"""));
    }

    [Fact]
    public void OneItemInTwoLinkFormsCountsOnce()
    {
        Assert.Equal(LinkParser.Identity("https://mega.co.nz/folder/AbCd#Key"), LinkParser.Identity("https://mega.nz/#F!AbCd!Key"));
        Assert.Equal(LinkParser.Identity("https://mega.app/file/AbCd#Key"), LinkParser.Identity("https://mega.nz/#!AbCd!Key"));
        Assert.NotEqual(LinkParser.Identity("https://mega.nz/folder/AbCd#Key"), LinkParser.Identity("https://mega.nz/file/AbCd#Key"));
        Assert.NotEqual(LinkParser.Identity("https://mega.nz/file/AbCd#Other"), LinkParser.Identity("https://mega.nz/file/AbCd#Key"));
        Assert.Single(LinkParser.Links("https://mega.nz/#F!AbCd!Key\nhttps://www.mega.nz/folder/AbCd#Key"));
        var incoming = new LinkSorter.Result { Mega = ["https://mega.nz/file/a#k"] };
        incoming.Add(new LinkSorter.Result { Mega = ["https://mega.nz/file/a#k", "https://mega.nz/file/b#k"], Protected = ["https://ouo.io/x"] });
        Assert.Equal(["https://mega.nz/file/a#k", "https://mega.nz/file/b#k"], incoming.Mega);
        Assert.Equal(["https://ouo.io/x"], incoming.Protected);
    }

    [Fact]
    public void OldLinkFormsKeepTheirKindAndKey()
    {
        Assert.Equal([("https://mega.nz/#F!AbCd!Key", LinkKind.Folder)], LinkParser.Links("see mega.nz/#F!AbCd!Key"));
        Assert.Equal([("https://mega.nz/#!AbCd!Key", LinkKind.File)], LinkParser.Links("mega://#!AbCd!Key"));
        Assert.Equal(LinkKind.Folder, LinkParser.Kind("https://mega.nz/folder/AbCd#Key/file/Sub"));
        Assert.False(LinkParser.IsPasswordProtected("https://mega.nz/file/AbCd#Key"));
    }

    [Fact]
    public void SeparateKeyCopiesHaveNoKeyInTheLink()
    {
        string[] links = ["https://mega.nz/file/abc#key1", "https://mega.nz/folder/def#key2"];
        Assert.Equal(["https://mega.nz/file/abc", "https://mega.nz/folder/def"], LinkPresentation.WithoutKeys(links));
        Assert.Equal(["key1", "key2"], LinkPresentation.Keys(links));
        Assert.Equal(["https://mega.nz/file/abc", "Key: key1", "https://mega.nz/folder/def", "Key: key2"],
                     LinkPresentation.Lines(links, [], usePassword: false, separateKey: true));
        Assert.Equal(["https://mega.nz/#P!x"], LinkPresentation.Lines(links, ["https://mega.nz/#P!x"], usePassword: true, separateKey: true));
    }

    [Fact]
    public void CopiesWithALinkInTheirTextAreRead()
    {
        // The rule of the clipboard watch, without the clipboard of this PC.
        foreach (string text in new[]
                 {
                     "https://mega.nz/file/XyZ12345#FileKey", "Download: https://mega.nz/file/XyZ12345#FileKey thanks",
                     "https://mega.nz/file/XyZ12345#FileKey\nhttps://mega.nz/folder/AbCdEfGh#Key", "mega.nz/folder/AbCdEfGh#Key",
                 })
        {
            Assert.Equal(text, ClipboardWatcher.CopiedText(text));
        }
        Assert.Null(ClipboardWatcher.CopiedText("A note with no address in it"));
        Assert.Null(ClipboardWatcher.CopiedText("https://mega.nz/file/abc#key " + new string('x', ClipboardWatcher.MaxLength)));
    }

    [Fact]
    public void IncomingAddressesCountOnlyThemselves()
    {
        LinkSorter.Result Incoming(string address) => LinkSorter.Incoming(new Uri(address), Hosts);

        Assert.Equal(["https://mega.nz/folder/abc#key"], Incoming("mega://folder/abc#key").Mega);
        Assert.Equal(["https://mega.nz/file/abc#key"], Incoming("https://mega.nz/file/abc#key").Mega);
        // A mega:// address never goes to Bypass.
        Assert.True(Incoming("mega://x?u=https://ouo.io/AbCdE").IsEmpty);
        // Links in the query of another site do not count: the browser opens the page.
        Assert.True(Incoming("https://duckduckgo.com/?q=https://mega.nz/file/abc#key").IsEmpty);
        Assert.True(Incoming("https://example.com/?r=https://ouo.io/AbCdE").IsEmpty);
        // Home, account and password pages of a protector site go to the browser.
        Assert.True(Incoming("https://linkvertise.com/").IsEmpty);
        Assert.True(Incoming("https://linkvertise.com/reset-password?token=fixture").IsEmpty);
        Assert.True(Incoming("https://publisher.linkvertise.com/dashboard").IsEmpty);
        Assert.Equal(["https://linkvertise.com/123/abc"], Incoming("https://linkvertise.com/123/abc").Protected);
        Assert.Equal(["https://lootdest.org/s?abc"], Incoming("https://lootdest.org/s?abc").Protected);
        var copied = LinkSorter.Sort("https://work.ink/login https://ouo.io/AbCdE", Hosts);
        Assert.Equal(["https://ouo.io/AbCdE"], copied.Protected);
    }

    [Fact]
    public void IncomingOldMegaSchemeForms()
    {
        Assert.Equal(["https://mega.nz/#!AbCd!Key"], LinkSorter.Incoming("mega://#!AbCd!Key", Hosts).Mega);
        Assert.Equal(["https://mega.nz/#F!AbCd!Key"], LinkSorter.Incoming("mega://#F!AbCd!Key", Hosts).Mega);
        // The form of Uri.AbsoluteUri.
        Assert.Equal(["https://mega.nz/#!AbCd!Key"], LinkSorter.Incoming(new Uri("mega://#!AbCd!Key").AbsoluteUri, Hosts).Mega);
        Assert.Equal(["https://mega.nz/#!AbCd!Key"], LinkSorter.Incoming(new Uri("mega://#!AbCd!Key"), Hosts).Mega);
        Assert.True(LinkSorter.Incoming("file:///C:/Windows/win.ini", Hosts).IsEmpty);
    }

    [Fact]
    public void MegaSchemeLinksNeedABoundary()
    {
        Assert.Empty(LinkParser.Links("omega://folder/abc#key"));
        Assert.Equal("https://mega.nz/folder/abc#key", LinkParser.Links("""<a href="mega://folder/abc#key">x</a>""").First().Link);
    }

    [Fact]
    public void BrowserRouterRejectsSelfAndInvalidProgIds()
    {
        string own = Environment.ProcessPath ?? @"C:\MegaGlass\MegaGlass.exe";
        Assert.False(BrowserRouter.IsForwardTarget(BrowserRouter.ProgId));
        Assert.False(BrowserRouter.IsForwardTarget("MegaGlass.Tests.NotAProgId." + Guid.NewGuid().ToString("N")));
        Assert.False(BrowserRouter.IsForwardTarget(""));
        // Another name for MegaGlass itself would send the links back here.
        Assert.False(BrowserRouter.IsForwardTarget("OtherName", $"\"{own}\" \"%1\"", own));
        Assert.False(BrowserRouter.IsForwardTarget("NoCommand", null, own));
        Assert.True(BrowserRouter.IsForwardTarget("ChromeHTML", @"""C:\Browsers\chrome.exe"" --single-argument %1", own));
    }

    [Fact]
    public void ForwardedAddressesStayOneArgument()
    {
        string address = BrowserRouter.Address(new Uri("https://example.com/a?q=\"x y\""));
        Assert.DoesNotContain('"', address);
        Assert.DoesNotContain(' ', address);
        Check(@"""C:\Program Files\Mozilla Firefox\firefox.exe"" -osint -url ""%1""",
              @"C:\Program Files\Mozilla Firefox\firefox.exe", ["-osint", "-url", address]);
        Check(@"C:\Program Files\Browser\browser.exe --single-argument %1", @"C:\Program Files\Browser\browser.exe", ["--single-argument", address]);
        // No %1: the address comes last.
        Check(@"""C:\Browser\browser.exe""", @"C:\Browser\browser.exe", [address]);

        void Check(string command, string program, List<string> arguments)
        {
            var split = BrowserRouter.Split(command, address);
            Assert.NotNull(split);
            Assert.Equal(program, split.Value.Program);
            Assert.Equal(arguments, split.Value.Arguments);
        }
    }

    /// An engine in a folder of its own, deleted after `test`.
    private static async Task WithEngine(Func<MegaEngine, string, Task> test)
    {
        string root = Path.Combine(Path.GetTempPath(), "megaglass-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var engine = new MegaEngine(MegaEngine.EngineKind.FolderLink, Guid.NewGuid().ToString(), root, 1,
                                    thumbnailDirectory: Path.Combine(root, "thumbnails"));
        try
        {
            await test(engine, root);
        }
        finally
        {
            await engine.Destroy();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    [Trait("Category", "Engine")]
    public Task ClosingUnopenedLinkPreventsSDKWork() => WithEngine(async (engine, _) =>
    {
        var link = new LinkSession("https://mega.nz/folder/fixture#key", LinkKind.Folder);
        link.Close();
        await link.Open(engine, 1);
        Assert.Null(link.Engine);
        Assert.Null(link.Browser);
        Assert.Equal(LinkState.Idle, link.State);
    });

    [Fact]
    [Trait("Category", "Engine")]
    public Task OpenLinksComeBackAfterARestart() => WithEngine((engine, root) =>
    {
        // Links with a password open with no request: they ask for the password.
        const string locked = "https://mega.nz/#P!fixture";
        string file = Path.Combine(root, "open-links.json");
        var first = new LinkCenter(file);
        first.Restore(engine, 1);
        var opened = Assert.Single(first.Open(locked + "\n" + locked, engine, 1));
        Assert.Equal(LinkState.NeedsPassword, opened.State);
        // The same link again is the open one.
        Assert.Same(opened, Assert.Single(first.Open(locked, engine, 1)));

        var second = new LinkCenter(file);
        second.Restore(engine, 1);
        var restored = Assert.Single(second.Sessions);
        Assert.Equal(opened.Id, restored.Id);
        Assert.Equal(locked, restored.Link);
        Assert.Equal(LinkState.NeedsPassword, restored.State);

        // A closed link does not come back.
        second.Close(restored);
        var third = new LinkCenter(file);
        third.Restore(engine, 1);
        Assert.Empty(third.Sessions);
        return Task.CompletedTask;
    });
}

/// The tests keep all app data (AppPaths) in a folder of their own, before any test reads
/// AppPaths: a link test must not touch the links and caches of MegaGlass on this PC.
internal static class TestData
{
#pragma warning disable CA2255 // The test assembly sets up its environment once.
    [System.Runtime.CompilerServices.ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEGAGLASS_TEST_DATA")))
        {
            string folder = Path.Combine(Path.GetTempPath(), "megaglass-test-data-" + Environment.ProcessId);
            Environment.SetEnvironmentVariable("MEGAGLASS_TEST_DATA", folder);
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            };
        }
        // The native library refuses every database until the app lock sets the access, as the
        // app does before its first engine. The vault of the test data is off: clear databases.
        // The tests outside the Engine category run without the native library.
        try { Vault.Shared.ApplyDatabaseAccess(); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }
}
