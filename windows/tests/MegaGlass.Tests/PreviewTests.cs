// SPDX-License-Identifier: GPL-3.0-only
using System.Text;
using MegaGlass.Engine;
using MegaGlass.Features.Preview;
using Xunit;

namespace MegaGlass.Tests;

public class PreviewTests
{
    static PreviewTests()
    {
        // Engine tests keep their data apart from the app's.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEGAGLASS_TEST_DATA")))
        {
            Environment.SetEnvironmentVariable("MEGAGLASS_TEST_DATA", TemporaryFolder());
        }
    }

    private static string TemporaryFolder() => Path.Combine(Path.GetTempPath(), "megaglass-tests-" + Guid.NewGuid().ToString("N"));

    private static (string Message, bool CanForce)? Rule(string name, long size = 0, bool allowLarge = false)
        => PreviewRules.NoAutomaticPreview(NodeItem.Make(1, name, size: size), allowLarge);

    private static void HasNoPreview(string name)
    {
        var rule = Rule(name);
        Assert.NotNull(rule);
        Assert.False(rule.Value.CanForce);
    }

    [Fact]
    public void PreviewSkipsTypesWithoutAPreview()
    {
        HasNoPreview("backup.r00");
        HasNoPreview("mail.eml");
        HasNoPreview("tool.exe");
        // Text and code with an extension that Windows does not know show as text.
        Assert.Null(Rule("release.nfo"));
        Assert.Null(Rule("config.toml"));
        Assert.Null(Rule("report.pdf"));
        var large = Rule("big.pdf", size: 300_000_000);
        Assert.NotNull(large);
        Assert.True(large.Value.CanForce);
        // Windows: installers, disk images, archives and the parts of split archives.
        HasNoPreview("setup.msi");
        HasNoPreview("disk.iso");
        HasNoPreview("photos.zip");
        HasNoPreview("movie.001");
        // "Preview anyway" allows a large file.
        Assert.Null(Rule("big.pdf", size: 300_000_000, allowLarge: true));
    }

    [Fact]
    public void ScriptsShowAsTextButNeverRun()
    {
        var script = NodeItem.Make(1, "install.ps1");
        Assert.Null(PreviewRules.NoAutomaticPreview(script, allowLarge: false));
        Assert.Equal(PreviewRules.Viewer.Text, PreviewRules.ViewerFor(script, isText: false));
        Assert.True(PreviewRules.IsRunnable("ps1"));
        Assert.True(PreviewRules.IsRunnable("bat"));
        Assert.True(PreviewRules.IsRunnable("reg"));
        Assert.True(PreviewRules.IsRunnable("lnk"));
        Assert.True(PreviewRules.IsRunnable("py"));
        Assert.True(PreviewRules.IsRunnable("ahk"));
        Assert.False(PreviewRules.IsRunnable("pdf"));
        Assert.False(PreviewRules.IsRunnable("txt"));
    }

    [Fact]
    public void EachKindHasItsViewer()
    {
        Assert.Equal(PreviewRules.Viewer.Media, PreviewRules.ViewerFor(NodeItem.Make(1, "clip.ts"), isText: false));
        // A TypeScript file with a video extension.
        Assert.Equal(PreviewRules.Viewer.Text, PreviewRules.ViewerFor(NodeItem.Make(1, "app.ts"), isText: true));
        Assert.Equal(PreviewRules.Viewer.Picture, PreviewRules.ViewerFor(NodeItem.Make(1, "photo.jpg"), isText: false));
        Assert.Equal(PreviewRules.Viewer.Pdf, PreviewRules.ViewerFor(NodeItem.Make(1, "report.pdf"), isText: false));
        Assert.Equal(PreviewRules.Viewer.Text, PreviewRules.ViewerFor(NodeItem.Make(1, "table.csv"), isText: false));
        Assert.Equal(PreviewRules.Viewer.External, PreviewRules.ViewerFor(NodeItem.Make(1, "letter.docx"), isText: false));
    }

    [Fact]
    public void InvalidMediaTimesNeverTrap()
    {
        Assert.Equal("–", Format.Playtime(double.PositiveInfinity));
        Assert.Equal("–", Format.Playtime(double.NaN));
        Assert.Equal("–", Format.Playtime(double.MaxValue));
        Assert.Equal("–", Format.Playtime(long.MaxValue));
        // The skip and its bar, with times that the player does not know.
        var now = DateTimeOffset.Now;
        var unknown = new SeekState(double.NaN, 0, double.NaN, now);
        Assert.Null(unknown.Fraction);
        Assert.Equal("", unknown.Moved);
        Assert.Null(new SeekState(10, 0, double.PositiveInfinity, now).Fraction);
        Assert.Equal("", new SeekState(double.MaxValue, 0, 100, now).Moved);
        Assert.Equal(10, MediaSkip.Target(double.NaN, 10, double.NaN));
        Assert.Equal(0, MediaSkip.Target(double.NegativeInfinity, -10, 0));
    }

    [Fact]
    public void SkipsStayInsideTheMedia()
    {
        Assert.Equal(0, MediaSkip.Target(5, -10, 100));
        Assert.Equal(40, MediaSkip.Target(30, 10, 100));
        Assert.Equal(99.5, MediaSkip.Target(95, 10, 100));
        // Media Foundation reports 0 for a duration that it does not know yet.
        Assert.Equal(40, MediaSkip.Target(30, 10, 0));
    }

    [Fact]
    public void SeekBarShowsTheMoveOfTheSeries()
    {
        var now = DateTimeOffset.Now;
        Assert.Equal("+10 s", new SeekState(40, 30, 100, now).Moved);
        Assert.Equal("−20 s", new SeekState(10, 30, 100, now).Moved);
        Assert.Equal("+1:10", new SeekState(100, 30, 200, now).Moved);
        Assert.Equal(0.5, new SeekState(50, 30, 100, now).Fraction);
        Assert.Equal(1, new SeekState(150, 30, 100, now).Fraction);
    }

    [Fact]
    public void TextKeepsItsEncoding()
    {
        Assert.Equal("è", TextPreview.Decode([0xEF, 0xBB, 0xBF, 0xC3, 0xA8], truncated: false));
        Assert.Equal("è", TextPreview.Decode([0xFF, 0xFE, 0xE8, 0x00], truncated: false));
        Assert.Equal("è", TextPreview.Decode([0xFE, 0xFF, 0x00, 0xE8], truncated: false));
        // UTF-16 with no byte order mark, as some Windows tools write it.
        Assert.Equal("hello", TextPreview.Decode(Encoding.Unicode.GetBytes("hello"), truncated: false));
        Assert.Equal("caffè", TextPreview.Decode(Encoding.UTF8.GetBytes("caffè"), truncated: false));
        // A character cut at the end of the shown part does not become U+FFFD.
        Assert.Equal("a", TextPreview.Decode([0x61, 0xC3], truncated: true));
        Assert.Equal("a�b", TextPreview.Decode([0x61, 0x00, 0x62], truncated: false));
        // The art of NFO files is in the OEM code page.
        Assert.Equal("██", TextPreview.Decode([0xDB, 0xDB], truncated: false, "nfo"));
    }

    [Fact]
    public void LongTextShowsItsStart()
    {
        string root = TemporaryFolder();
        Directory.CreateDirectory(root);
        try
        {
            string file = Path.Combine(root, "long.log");
            File.WriteAllBytes(file, Encoding.UTF8.GetBytes(new string('x', TextPreview.MaxBytes + 10)));
            var (text, shown, total) = TextPreview.Read(file, "log");
            Assert.Equal(TextPreview.MaxBytes, shown);
            Assert.Equal(TextPreview.MaxBytes + 10, total);
            Assert.Equal(TextPreview.MaxBytes, text.Length);
        }
        finally
        {
            AppPaths.RemoveAll(root);
        }
    }

    [Fact]
    public void PreviewDownloadsHaveTheirOwnFolders()
    {
        string root = TemporaryFolder();
        var first = new PreviewDownload(root);
        var second = new PreviewDownload(root);
        Assert.NotEqual(first.Directory, second.Directory);
        Assert.Equal(root, Path.GetDirectoryName(first.Directory));
        // A download that never started has nothing to remove.
        first.Release();
        Assert.False(Directory.Exists(first.Directory));
    }

    [Fact]
    [Trait("Category", "Engine")]
    public async Task IsolatedPreviewDestinationsAndPrestartCancellation()
    {
        string root = TemporaryFolder();
        Directory.CreateDirectory(root);
        var engine = new MegaEngine(MegaEngine.EngineKind.FolderLink, Guid.NewGuid().ToString(), root, 1, Path.Combine(root, "thumbnails"));
        try
        {
            var first = new PreviewDownload(root);
            var second = new PreviewDownload(root);
            Assert.NotEqual(first.Directory, second.Directory);
            first.Cancel();
            using var node = new NodeRef();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.Run(engine, node, "file.txt", asText: false, _ => { }));
            Assert.False(Directory.Exists(first.Directory));

            // A transfer that the engine refuses: its folder goes when the window lets it go.
            await Assert.ThrowsAsync<MegaFailure>(() => second.Run(engine, node, "file.txt", asText: false, _ => { }));
            Assert.True(Directory.Exists(second.Directory));
            second.Release();
            for (int i = 0; i < 50 && Directory.Exists(second.Directory); i++) await Task.Delay(100);
            Assert.False(Directory.Exists(second.Directory));
        }
        finally
        {
            await engine.Destroy();
            AppPaths.RemoveAll(root);
        }
    }
}
