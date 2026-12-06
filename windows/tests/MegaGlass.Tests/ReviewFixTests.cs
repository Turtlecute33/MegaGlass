// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.ObjectModel;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MegaGlass.Engine;
using MegaGlass.Features.Browser;
using MegaGlass.Features.Bypass;
using MegaGlass.Features.Links;
using MegaGlass.Features.Preview;
using MegaGlass.Model;
using Xunit;

namespace MegaGlass.Tests;

/// The cases of the code review of December 2026 that have a fix.
public sealed class ReviewFixTests
{
    // MARK: Links

    [Fact]
    public void LinkMarkersInAnyCaseAreTheSameLink()
    {
        var links = LinkParser.Links("https://mega.nz/#f!AbCd!Key https://mega.nz/#F!AbCd!Key https://MEGA.NZ/FOLDER/AbCd#Key");
        Assert.Single(links);
        Assert.Equal("https://mega.nz/#F!AbCd!Key", links[0].Link);
        Assert.Equal(LinkKind.Folder, links[0].Kind);
        Assert.Equal(LinkParser.Identity("https://mega.nz/#f!AbCd!Key"), LinkParser.Identity("https://mega.nz/folder/AbCd#Key"));
        Assert.Equal(LinkParser.Identity("https://mega.nz/FILE/AbCd#Key"), LinkParser.Identity("https://mega.nz/file/AbCd#Key"));
        // Handles and keys keep their case: another case is another file.
        Assert.NotEqual(LinkParser.Identity("https://mega.nz/file/abcd#Key"), LinkParser.Identity("https://mega.nz/file/AbCd#Key"));

        // A password link in lower case asks for its password, as one in upper case does.
        var locked = LinkParser.Links("https://mega.nz/#p!AbCdEf");
        Assert.Equal("https://mega.nz/#P!AbCdEf", Assert.Single(locked).Link);
        Assert.True(LinkParser.IsPasswordProtected(locked[0].Link));
        Assert.True(LinkParser.IsPasswordProtected("https://mega.nz/#p!AbCdEf"));
    }

    [Fact]
    public void LinksThatWaitTogetherCountAFileOnce()
    {
        var waiting = new LinkSorter.Result { Mega = ["https://mega.nz/file/AbCd#Key"] };
        waiting.Add(new LinkSorter.Result
        {
            Mega = ["https://mega.app/file/AbCd#Key", "https://mega.nz/#!AbCd!Key", "https://mega.nz/file/Other#Key"],
            Protected = ["https://ouo.io/x"],
        });
        Assert.Equal(["https://mega.nz/file/AbCd#Key", "https://mega.nz/file/Other#Key"], waiting.Mega);
        Assert.Equal(["https://ouo.io/x"], waiting.Protected);
    }

    // MARK: Bypass

    [Fact]
    public void TheLocalNat64PrefixIsNotPublic()
    {
        Assert.False(PublicAddress.IsPublicHost("[64:ff9b:1::a00:1]"));
        Assert.False(PublicAddress.IsPublic(IPAddress.Parse("64:ff9b:1:abcd::808:808")));
        // The well-known prefix still follows the IPv4 address in it.
        Assert.True(PublicAddress.IsPublic(IPAddress.Parse("64:ff9b::808:808")));
        Assert.False(PublicAddress.IsPublic(IPAddress.Parse("64:ff9b::a00:1")));
    }

    [Fact]
    public void ApiKeyDoesNotGoToAnotherPortOfItsHost()
    {
        var guardian = new RedirectGuard("x-api-key");
        var api = new Uri("https://api.bypass.tools/api/v1/bypass/direct");
        string? Key(string address)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.TryAddWithoutValidation("x-api-key", "fixture-key");
            var next = guardian.Redirect(request, api);
            Assert.NotNull(next);
            return next.Headers.TryGetValues("x-api-key", out var values) ? values.Single() : null;
        }
        Assert.Equal("fixture-key", Key("https://api.bypass.tools:443/api/v2"));
        Assert.Equal("fixture-key", Key("https://API.bypass.tools/api/v2"));
        Assert.Null(Key("https://api.bypass.tools:8443/api/v2"));
    }

    // MARK: Files

    [Fact]
    public void TheTypeOfAFileIsTheTypeOfItsLocalCopy()
    {
        // Windows removes the dots and spaces at the end of a name.
        Assert.Equal("exe", NodeItem.ExtensionOf("setup.exe."));
        Assert.Equal("exe", NodeItem.ExtensionOf("setup.EXE . ."));
        Assert.Equal("", NodeItem.ExtensionOf("README"));
        Assert.Equal("pdf", NodeItem.Make(1, "invoice.pdf ").FileExtension);
        Assert.True(PreviewRules.IsRunnable(NodeItem.Make(1, "setup.exe.").FileExtension));
        Assert.True(PreviewRules.IsRunnable(NodeItem.Make(1, "photo.jpg.scr ").FileExtension));
        Assert.True(PreviewRules.IsRunnable("xbap"));
        Assert.False(PreviewRules.IsRunnable(NodeItem.Make(1, "notes.txt.").FileExtension));
    }

    [Fact]
    public void MarkOfTheWebTellsWhenTheFileHasNoMark()
    {
        using var folder = new TempFolder();
        string file = folder.File("copy.bin");
        File.WriteAllBytes(file, [1, 2, 3]);
        Assert.True(LocalFileSafety.MarkOfTheWeb(file));
        Assert.Contains("ZoneId=3", File.ReadAllText(file + ":Zone.Identifier"));
        Assert.False(LocalFileSafety.MarkOfTheWeb(folder.File("missing.bin")));
    }

    // MARK: App lock

    [Fact]
    public void AVaultFileWithAKeyOfAnotherLengthIsDamaged()
    {
        using var folder = new TempFolder();
        TestVaults.Open(folder.Path);
        string file = folder.File("vault.json");
        var header = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        header["wrappedKey"] = Convert.ToBase64String(new byte[40]);
        File.WriteAllText(file, header.ToJsonString());
        var cut = TestVaults.New(folder.Path);
        // Still locked (never clear text), and the reason is the file, not the password.
        Assert.Equal(VaultState.Locked, cut.State);
        TestVaults.Fails(VaultError.Damaged, () => cut.Unlock(TestVaults.Password));
    }

    [Fact]
    public void AVeryLargeVaultFileIsNotRead()
    {
        using var folder = new TempFolder();
        TestVaults.Open(folder.Path);
        string file = folder.File("vault.json");
        // Valid JSON with the real header in it, and much more.
        var header = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        header["padding"] = new string('x', 200_000);
        File.WriteAllText(file, header.ToJsonString());
        var large = TestVaults.New(folder.Path);
        Assert.Equal(VaultState.Locked, large.State);
        TestVaults.Fails(VaultError.Damaged, () => large.Unlock(TestVaults.Password));
    }

    [Fact]
    public void AClearListOfOpenLinksIsSealedAtUnlock()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.Open(folder.Path);
        var links = new SealedFile(folder.File("open-links.json"), "open-links", vault);
        byte[] clear = Encoding.UTF8.GetBytes("""[{"id":"7f0c1a1e-0000-4000-8000-000000000001","link":"https://mega.nz/file/AbCd#Key"}]""");

        // The lock was turned on, and the app stopped before it sealed the list: the list is
        // kept (sealed), and no clear copy stays, also not of a write that did not end.
        File.WriteAllBytes(links.Plain, clear);
        File.WriteAllBytes(links.Plain + ".tmp", clear);
        AppModel.FinishLinkMigration(links);
        Assert.False(File.Exists(links.Plain));
        Assert.False(File.Exists(links.Plain + ".tmp"));
        Assert.Equal(clear, links.Read());
        Assert.False(TestVaults.Has(File.ReadAllBytes(links.Sealed), Encoding.UTF8.GetBytes("AbCd")));

        // With a sealed list, that one counts: a clear list goes.
        File.WriteAllText(links.Plain, "[]");
        AppModel.FinishLinkMigration(links);
        Assert.False(File.Exists(links.Plain));
        Assert.Equal(clear, links.Read());
    }

    // MARK: Browser

    [Fact]
    public void AReloadWithManyChangesReplacesTheList()
    {
        var all = Enumerable.Range(1, 10_000).Select(i => NodeItem.Make((ulong)i, "n" + i)).ToList();
        var shown = new ObservableCollection<NodeItem>(all);
        int events = 0;
        shown.CollectionChanged += (_, _) => events++;
        // 1000 of 10 000 items go: under a quarter, but each one is an event of the list.
        Assert.False(ItemsDiff.Apply(shown, all.Skip(1000).ToList()));
        Assert.Equal(0, events);
        Assert.Equal(10_000, shown.Count);
        // A few changes still go one by one.
        Assert.True(ItemsDiff.Apply(shown, all.Skip(100).ToList()));
        Assert.Equal(100, events);
        Assert.Equal(9_900, shown.Count);
    }

    [Fact]
    public void NavigationClearsTheErrorAndASearchShowsAsLoading() => UiThread.Run(async () =>
    {
        var source = new ControlledListings();
        var search = new TaskCompletionSource<IReadOnlyList<NodeItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new BrowserModel(MegaEngine.EngineKind.FolderLink, new Location.Folder(1), (location, _, _) => source.List(location),
                                     _ => search.Task);
        source.Finish(new Location.Folder(1), new Listing { ErrorMessage = "Offline" });
        Assert.True(await UiThread.Eventually(() => model.ErrorMessage == "Offline"));
        // The error of folder 1 is not shown for folder 2 while it loads.
        model.Go(new Location.Folder(2));
        Assert.Null(model.ErrorMessage);
        source.Finish(new Location.Folder(2), new Listing());
        Assert.True(await UiThread.Eventually(() => !model.IsLoading));
        // A search with no items yet is a search that runs, not one with no results.
        model.SearchText = "x";
        Assert.True(await UiThread.Eventually(() => model.IsSearching && model.IsLoading));
        search.SetResult([]);
        Assert.True(await UiThread.Eventually(() => !model.IsLoading));
        Assert.True(model.IsSearching);
        model.Stop();
    });
}
