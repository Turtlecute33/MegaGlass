// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.Features.CleanUp;
using Xunit;

namespace MegaGlass.Tests;

/// The Clean Up filter, the order of its results and the folder walk. All offline.
public class CleanUpTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private const long Mb = CleanUpFilter.MegabyteBytes;

    private static CleanUpCandidate File(string name, FileKind kind = FileKind.Other, long size = 1, int duration = 0,
                                         DateTimeOffset? modified = null, int depth = 0, ulong handle = 1)
        => new(handle, name, kind, size, modified ?? Now, duration, depth == 0 ? "" : "Sub", depth);

    private static HashSet<TypeGroup> Types(params TypeGroup[] groups) => groups.ToHashSet();

    private static bool Matches(CleanUpFilter filter, CleanUpCandidate file) => filter.Matches(file, Now);

    [Fact]
    public void FilterWithNoRuleMatchesNothing()
    {
        var file = File("a.jpg", FileKind.Image);
        Assert.False(new CleanUpFilter().HasRule);
        Assert.False(Matches(new CleanUpFilter(), file));
        // The subfolder switch is not a rule.
        Assert.False(Matches(new CleanUpFilter { IncludeSubfolders = false }, file));
        Assert.False(Matches(new CleanUpFilter { Name = "   " }, file));
        Assert.Empty(CleanUpFilter.Apply([file], new CleanUpFilter(), Now));
    }

    [Fact]
    public void AllTypesSelectedMatchesEveryFile()
    {
        var filter = new CleanUpFilter { Types = Types(TypeGroups.All) };
        Assert.True(Matches(filter, File("a.jpg", FileKind.Image)));
        Assert.True(Matches(filter, File("a.cs", FileKind.Code)));
        Assert.True(Matches(filter, File("a.xyz")));
    }

    [Theory]
    [InlineData(FileKind.Image, TypeGroup.Images)]
    [InlineData(FileKind.Video, TypeGroup.Videos)]
    [InlineData(FileKind.Audio, TypeGroup.Audio)]
    [InlineData(FileKind.Pdf, TypeGroup.Documents)]
    [InlineData(FileKind.Document, TypeGroup.Documents)]
    [InlineData(FileKind.Spreadsheet, TypeGroup.Documents)]
    [InlineData(FileKind.Presentation, TypeGroup.Documents)]
    [InlineData(FileKind.Text, TypeGroup.Documents)]
    [InlineData(FileKind.Archive, TypeGroup.Archives)]
    [InlineData(FileKind.Code, TypeGroup.Other)]
    [InlineData(FileKind.Other, TypeGroup.Other)]
    public void KindsFallInTheirGroup(FileKind kind, TypeGroup group)
    {
        Assert.Equal(group, TypeGroups.Of(kind));
        Assert.True(Matches(new CleanUpFilter { Types = Types(group) }, File("f", kind)));
        var otherGroup = TypeGroups.All.First(g => g != group);
        Assert.False(Matches(new CleanUpFilter { Types = Types(otherGroup) }, File("f", kind)));
    }

    [Fact]
    public void TypesAreOrNotAnd()
    {
        var filter = new CleanUpFilter { Types = Types(TypeGroup.Images, TypeGroup.Videos) };
        Assert.True(Matches(filter, File("a", FileKind.Image)));
        Assert.True(Matches(filter, File("a", FileKind.Video)));
        Assert.False(Matches(filter, File("a", FileKind.Audio)));
    }

    [Fact]
    public void SubfolderSwitchLimitsToDepthZero()
    {
        var types = Types(TypeGroup.Images);
        var deep = File("a", FileKind.Image, depth: 2);
        Assert.True(Matches(new CleanUpFilter { Types = types }, deep));
        Assert.False(Matches(new CleanUpFilter { Types = types, IncludeSubfolders = false }, deep));
        Assert.True(Matches(new CleanUpFilter { Types = types, IncludeSubfolders = false }, File("a", FileKind.Image)));
    }

    [Fact]
    public void SizeRulesUseTheBinaryMegabyteOfTheApp()
    {
        Assert.Equal(1_048_576, Mb);
        var larger = new CleanUpFilter { LargerThanMb = 100 };
        Assert.False(Matches(larger, File("a", size: 100 * Mb)));
        Assert.True(Matches(larger, File("a", size: 100 * Mb + 1)));
        var smaller = new CleanUpFilter { SmallerThanMb = 1 };
        Assert.True(Matches(smaller, File("a", size: Mb - 1)));
        Assert.False(Matches(smaller, File("a", size: Mb)));
        var between = new CleanUpFilter { LargerThanMb = 1, SmallerThanMb = 3 };
        Assert.True(Matches(between, File("a", size: 2 * Mb)));
        Assert.False(Matches(between, File("a", size: 4 * Mb)));
        Assert.False(Matches(between, File("a", size: Mb / 2)));
    }

    [Fact]
    public void LengthRulesNeedAKnownLengthOfVideoOrAudio()
    {
        var shorter = new CleanUpFilter { ShorterThanSeconds = 30 };
        Assert.True(Matches(shorter, File("a", FileKind.Video, duration: 10)));
        Assert.True(Matches(shorter, File("a", FileKind.Audio, duration: 29)));
        Assert.False(Matches(shorter, File("a", FileKind.Video, duration: 30)));
        // Unknown length never matches a length rule.
        Assert.False(Matches(shorter, File("a", FileKind.Video, duration: 0)));
        Assert.False(Matches(shorter, File("a", FileKind.Video, duration: -1)));
        // Other kinds never match, even with a length value.
        Assert.False(Matches(shorter, File("a", FileKind.Image, duration: 5)));
        var longer = new CleanUpFilter { LongerThanSeconds = 60 };
        Assert.True(Matches(longer, File("a", FileKind.Video, duration: 61)));
        Assert.False(Matches(longer, File("a", FileKind.Video, duration: 60)));
        var range = new CleanUpFilter { LongerThanSeconds = 10, ShorterThanSeconds = 20 };
        Assert.True(Matches(range, File("a", FileKind.Audio, duration: 15)));
        Assert.False(Matches(range, File("a", FileKind.Audio, duration: 25)));
    }

    private const long Megabyte = 1_000_000;

    private static CleanUpCandidate Video(long size, int duration, int width = 0, int height = 0)
        => File("v.mkv", FileKind.Video, size, duration) with { Width = width, Height = height };

    /// A 10-minute video that an uploader stored as 12 seconds (it read only the start).
    [Fact]
    public void LengthThatNoRealFileCanHaveIsNotKnown()
    {
        var stored = Video(400 * Megabyte, 12, 1920, 1080);
        var clip = Video(25 * Megabyte, 12, 1920, 1080);
        var phone4K = Video(140 * Megabyte, 20, 3840, 2160);
        Assert.Null(stored.Length);
        Assert.Equal(12, clip.Length);
        Assert.Equal(20, phone4K.Length);
        Assert.False(Matches(new CleanUpFilter { ShorterThanSeconds = 30 }, stored));
        Assert.True(Matches(new CleanUpFilter { ShorterThanSeconds = 30 }, clip));
        Assert.False(Matches(new CleanUpFilter { LongerThanSeconds = 5 }, stored));
        Assert.True(Matches(new CleanUpFilter { LongerThanSeconds = 5 }, phone4K));
    }

    [Fact]
    public void BitrateLimitDependsOnKindAndResolution()
    {
        // No resolution: the limit of 4K video.
        Assert.Equal(12, Video(400 * Megabyte, 12).Length);
        Assert.Null(Video(2_000 * Megabyte, 12).Length);
        // A small video has a lower limit, but not below 4 Mbit/s.
        Assert.Equal(5, Video(2 * Megabyte, 5, 320, 240).Length);
        Assert.Null(Video(40 * Megabyte, 5, 640, 360).Length);
        // Audio: 20 Mbit/s at most.
        Assert.Equal(180, File("song.mp3", FileKind.Audio, 8 * Megabyte, 180).Length);
        Assert.Null(File("podcast.mp3", FileKind.Audio, 80 * Megabyte, 20).Length);
        // Other kinds have no length.
        Assert.Null(File("photo.jpg", FileKind.Image, 1, 10).Length);
    }

    [Fact]
    public void DateRuleNeedsAKnownOlderDate()
    {
        var filter = new CleanUpFilter { NotChangedDays = 30 };
        Assert.True(Matches(filter, File("a", modified: Now.AddDays(-31))));
        Assert.False(Matches(filter, File("a", modified: Now.AddDays(-30))));
        Assert.False(Matches(filter, File("a", modified: Now.AddDays(-1))));
        Assert.False(Matches(filter, File("a", modified: DateTimeOffset.MinValue)));
    }

    [Fact]
    public void NameRuleIsACaseInsensitiveSubstring()
    {
        var filter = new CleanUpFilter { Name = "holiday" };
        Assert.True(Matches(filter, File("My HOLIDAY photo.jpg")));
        Assert.True(Matches(filter, File("holiday")));
        Assert.False(Matches(filter, File("work.jpg")));
        Assert.True(Matches(new CleanUpFilter { Name = " Holiday " }, File("holiday.jpg")));
    }

    [Fact]
    public void RulesCombineWithAnd()
    {
        var filter = new CleanUpFilter
        {
            Types = Types(TypeGroup.Videos), LargerThanMb = 10, ShorterThanSeconds = 60, NotChangedDays = 10, Name = "clip",
        };
        var good = File("clip.mp4", FileKind.Video, 20 * Mb, 30, Now.AddDays(-20));
        Assert.True(Matches(filter, good));
        Assert.False(Matches(filter, good with { Kind = FileKind.Audio }));
        Assert.False(Matches(filter, good with { Size = 5 * Mb }));
        Assert.False(Matches(filter, good with { Duration = 90 }));
        Assert.False(Matches(filter, good with { Modified = Now }));
        Assert.False(Matches(filter, good with { Name = "movie.mp4" }));
    }

    [Fact]
    public void PresetsSetTheirRulesAndKeepSubfolders()
    {
        Assert.True(Types(TypeGroup.Images).SetEquals(CleanUpFilter.Images.Types));
        Assert.True(Types(TypeGroup.Videos).SetEquals(CleanUpFilter.ShortVideos.Types));
        Assert.Equal(30, CleanUpFilter.ShortVideos.ShorterThanSeconds);
        Assert.Equal(100, CleanUpFilter.LargeFiles.LargerThanMb);
        Assert.Equal(365, CleanUpFilter.OldFiles.NotChangedDays);
        foreach (var preset in new[] { CleanUpFilter.Images, CleanUpFilter.ShortVideos, CleanUpFilter.LargeFiles, CleanUpFilter.OldFiles })
        {
            Assert.True(preset.HasRule);
            Assert.True(preset.IncludeSubfolders);
        }
        Assert.True(Matches(CleanUpFilter.ShortVideos, File("a", FileKind.Video, duration: 5)));
        Assert.False(Matches(CleanUpFilter.ShortVideos, File("a", FileKind.Video, duration: 0)));
        Assert.True(Matches(CleanUpFilter.OldFiles, File("a", modified: Now.AddDays(-366))));
        Assert.False(Matches(CleanUpFilter.OldFiles, File("a", modified: Now.AddDays(-364))));
    }

    [Fact]
    public void ResultsAreLargestFirstThenByName()
    {
        var files = new[]
        {
            File("b.jpg", FileKind.Image, 5, handle: 1),
            File("C.jpg", FileKind.Image, 9, handle: 2),
            File("a.jpg", FileKind.Image, 5, handle: 3),
            File("skip.mp4", FileKind.Video, 99, handle: 4),
        };
        var result = CleanUpFilter.Apply(files, CleanUpFilter.Images, Now);
        Assert.Equal(["C.jpg", "a.jpg", "b.jpg"], result.Select(f => f.Name));
    }

    private static NodeItem Folder(ulong id, string name) => NodeItem.Make(id, name, isFolder: true);
    private static NodeItem Leaf(ulong id, string name) => NodeItem.Make(id, name, size: 10);

    [Fact]
    public void WalkListsFilesWithPathAndDepthAndNeverFolders()
    {
        var tree = new Dictionary<ulong, IReadOnlyList<NodeItem>>
        {
            [1] = [Leaf(10, "top.jpg"), Folder(2, "Photos")],
            [2] = [Leaf(11, "a.jpg"), Folder(3, "2023")],
            [3] = [Leaf(12, "b.jpg")],
        };
        var found = Task.Run(() => CleanUpScan.Walk(h => Task.FromResult(tree.GetValueOrDefault(h)), 1,
                                                    null, CancellationToken.None)).GetAwaiter().GetResult();
        Assert.Equal(3, found.Count);
        var top = found.Single(f => f.Handle == 10);
        Assert.Equal(("", 0), (top.Folder, top.Depth));
        var photo = found.Single(f => f.Handle == 11);
        Assert.Equal(("Photos", 1), (photo.Folder, photo.Depth));
        var deep = found.Single(f => f.Handle == 12);
        Assert.Equal(("Photos/2023", 2), (deep.Folder, deep.Depth));
        Assert.All(found, f => Assert.NotEqual(FileKind.Folder, f.Kind));
    }

    [Fact]
    public void WalkStopsWhenCancelledAndFailsForAMissingRoot()
    {
        var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Task.Run(() => CleanUpScan.Walk(
            _ => Task.FromResult<IReadOnlyList<NodeItem>?>([]), 1, null, cancelled.Token)).GetAwaiter().GetResult());
        Assert.Throws<MegaFailure>(() => Task.Run(() => CleanUpScan.Walk(
            _ => Task.FromResult<IReadOnlyList<NodeItem>?>(null), 1, null, CancellationToken.None)).GetAwaiter().GetResult());
    }

    [Fact]
    public void WalkSkipsAFolderThatVanishes()
    {
        var tree = new Dictionary<ulong, IReadOnlyList<NodeItem>> { [1] = [Folder(2, "Gone"), Leaf(10, "a.jpg")] };
        var found = Task.Run(() => CleanUpScan.Walk(h => Task.FromResult(tree.GetValueOrDefault(h)), 1, null, CancellationToken.None))
                        .GetAwaiter().GetResult();
        Assert.Single(found);
    }

    // MARK: Duplicates

    private static readonly DateTimeOffset Day1 = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Day2 = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static CleanUpCandidate Dup(ulong handle, string name = "a.bin", ulong fingerprint = 7, long size = 10,
                                        DateTimeOffset created = default, int depth = 0, string? folder = null,
                                        FileKind kind = FileKind.Other)
        => new(handle, name, kind, size, Now, 0, folder ?? (depth == 0 ? "" : "Sub"), depth, 0, 0, fingerprint, created);

    [Fact]
    public void FilesWithoutAFingerprintAreNeverDuplicates()
    {
        var files = new[] { Dup(1, fingerprint: 0, created: Day1), Dup(2, fingerprint: 0, created: Day2) };
        Assert.Empty(CleanUpFilter.Groups(files, true));
        Assert.Empty(CleanUpFilter.Find(files, CleanUpFilter.Duplicates, Now).Matches);
    }

    [Fact]
    public void SameFingerprintWithADifferentSizeIsNotADuplicate()
    {
        var files = new[] { Dup(1, size: 10, created: Day1), Dup(2, size: 11, created: Day2) };
        Assert.Empty(CleanUpFilter.Groups(files, true));
    }

    [Fact]
    public void TheOldestCopyStaysInAGroupOfThree()
    {
        var files = new[] { Dup(1, created: Day2), Dup(2, created: Day1), Dup(3, created: Day2) };
        var result = CleanUpFilter.Find(files, CleanUpFilter.Duplicates, Now);
        Assert.Equal(new ulong[] { 1, 3 }, result.Matches.Select(m => m.Handle).OrderBy(h => h));
        Assert.All(result.Matches, m => Assert.Equal(2UL, result.Originals[m.Handle].Handle));
        Assert.False(result.Originals.ContainsKey(2));
    }

    [Fact]
    public void AnUnknownCreatedDateSortsLast()
    {
        var files = new[] { Dup(1), Dup(2, created: DateTimeOffset.MinValue), Dup(3, created: Day2) };
        var originals = CleanUpFilter.Groups(files, true);
        Assert.Equal(2, originals.Count);
        Assert.All(originals.Values, o => Assert.Equal(3UL, o.Handle));
    }

    [Fact]
    public void TiesGoByDepthThenPathThenHandle()
    {
        // Same date: the file with the least depth stays.
        var byDepth = CleanUpFilter.Groups([Dup(1, depth: 2, created: Day1), Dup(2, depth: 1, created: Day1)], true);
        Assert.Equal(2UL, byDepth[1].Handle);
        // Same depth: the path, without regard to case.
        var byPath = CleanUpFilter.Groups([Dup(1, "b.bin", folder: "X", depth: 1, created: Day1),
                                           Dup(2, "A.bin", folder: "x", depth: 1, created: Day1)], true);
        Assert.Equal(2UL, byPath[1].Handle);
        // Same path: the least handle.
        var byHandle = CleanUpFilter.Groups([Dup(5, created: Day1), Dup(4, created: Day1)], true);
        Assert.Equal(4UL, byHandle[5].Handle);
    }

    [Fact]
    public void TheOriginalNeverMatchesEvenWhenOtherRulesSelectIt()
    {
        var files = new[] { Dup(1, kind: FileKind.Video, created: Day1), Dup(2, kind: FileKind.Video, created: Day2) };
        var filter = new CleanUpFilter { DuplicatesOnly = true, Types = Types(TypeGroup.Videos) };
        Assert.True(Matches(filter, files[0]));
        Assert.Equal(new ulong[] { 2 }, CleanUpFilter.Find(files, filter, Now).Matches.Select(m => m.Handle));
    }

    [Fact]
    public void DuplicatesCombineWithOtherRulesByAnd()
    {
        var files = new[]
        {
            Dup(1, "a.mp4", fingerprint: 7, kind: FileKind.Video, created: Day1),
            Dup(2, "b.mp4", fingerprint: 7, kind: FileKind.Video, created: Day2),
            Dup(3, "c.bin", fingerprint: 9, created: Day1),
            Dup(4, "d.bin", fingerprint: 9, created: Day2),
        };
        var filter = new CleanUpFilter { DuplicatesOnly = true, Types = Types(TypeGroup.Videos) };
        Assert.Equal(new ulong[] { 2 }, CleanUpFilter.Apply(files, filter, Now).Select(m => m.Handle));
    }

    [Fact]
    public void WithoutSubfoldersOnlyDepthZeroFilesFormGroups()
    {
        var files = new[] { Dup(1, created: Day1, depth: 1), Dup(2, created: Day2, depth: 0), Dup(3, created: Day2, depth: 0) };
        var off = CleanUpFilter.Find(files, new CleanUpFilter { DuplicatesOnly = true, IncludeSubfolders = false }, Now);
        Assert.Equal(new ulong[] { 3 }, off.Matches.Select(m => m.Handle));
        Assert.Equal(2UL, off.Originals[3].Handle);
        var on = CleanUpFilter.Find(files, CleanUpFilter.Duplicates, Now);
        Assert.Equal(2, on.Matches.Count);
    }

    [Fact]
    public void DuplicatesPresetHasARuleAndFindsTheCopies()
    {
        Assert.True(CleanUpFilter.Duplicates.HasRule);
        var files = new[] { Dup(1, "a.bin", created: Day1, folder: "Docs", depth: 1), Dup(2, "a.bin", created: Day2), Dup(3, "z.bin", fingerprint: 5) };
        var result = CleanUpFilter.Find(files, CleanUpFilter.Duplicates, Now);
        var copy = Assert.Single(result.Matches);
        Assert.Equal(2UL, copy.Handle);
        Assert.Equal("Docs/a.bin", result.Originals[2].RelativePath);
        Assert.Single(result.Originals);
        Assert.Empty(CleanUpFilter.Find(files, CleanUpFilter.Images, Now).Originals);
    }
}
