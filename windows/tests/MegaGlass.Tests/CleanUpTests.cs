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
}
