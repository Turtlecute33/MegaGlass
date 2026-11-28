// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.Features.Browser;

namespace MegaGlass.Features.CleanUp;

public enum TypeGroup { Images, Videos, Audio, Documents, Archives, Other }

public static class TypeGroups
{
    public static readonly TypeGroup[] All = Enum.GetValues<TypeGroup>();

    public static TypeGroup Of(FileKind kind) => kind switch
    {
        FileKind.Image => TypeGroup.Images,
        FileKind.Video => TypeGroup.Videos,
        FileKind.Audio => TypeGroup.Audio,
        FileKind.Pdf or FileKind.Document or FileKind.Spreadsheet or FileKind.Presentation or FileKind.Text => TypeGroup.Documents,
        FileKind.Archive => TypeGroup.Archives,
        _ => TypeGroup.Other,
    };
}

/// One file in the scanned folder. `Duration` <= 0: not known. `Modified` of MinValue: not known.
/// `Folder`: the path from the chosen folder ("" for a file directly in it). `Depth` 0: directly in it.
/// `Width` and `Height`: video pixels, 0 when not known.
/// `Fingerprint`: a hash of the MEGA fingerprint, 0 when not known. `Created`: the MEGA creation time,
/// MinValue (or default) when not known.
public sealed record CleanUpCandidate(ulong Handle, string Name, FileKind Kind, long Size, DateTimeOffset Modified,
                                      int Duration, string Folder, int Depth, int Width = 0, int Height = 0,
                                      ulong Fingerprint = 0, DateTimeOffset Created = default)
{
    /// The path from the chosen folder, as the details pane shows it.
    public string RelativePath => Folder.Length == 0 ? Name : Folder + CleanUpScan.Separator + Name;

    /// The length in seconds when it can be correct; null when it is not known.
    public int? Length => PlausibleLength(this);

    /// The app that uploads a file stores its length. Some uploaders read only the start of a large
    /// video (MEGA reads 10 MB at most), so for some formats the stored length is the length of that
    /// start: a 10-minute video can show 12 seconds. Such a length gives a bitrate that no real file
    /// has. Then the length is not known: no length rule can select the file.
    public static int? PlausibleLength(CleanUpCandidate file)
    {
        if (!file.Kind.IsStreamable() || file.Duration <= 0) return null;
        double bitrate = file.Size * 8.0 / file.Duration;
        return bitrate <= MaxBitrate(file) ? file.Duration : null;
    }

    /// Bits per second. Video: 60 bits for each pixel of a frame, each second (2 bits a pixel at
    /// 30 frames a second), more than the H.264, HEVC, VP9 and AV1 video of cameras and phones.
    public static double MaxBitrate(CleanUpCandidate file)
    {
        if (file.Kind == FileKind.Audio) return 20_000_000;
        long pixels = file.Width > 0 && file.Height > 0 ? (long)file.Width * file.Height : 3840L * 2160;
        return Math.Max(4_000_000, pixels * 60.0);
    }
}

/// The smart filter. All rules that are set must match. A filter with no rule matches nothing,
/// so one click cannot select every file.
public sealed record CleanUpFilter
{
    /// The size unit of the app: File Explorer sizes (Format.Bytes) use 1024.
    public const long MegabyteBytes = 1_048_576;

    /// Empty: any type.
    public IReadOnlySet<TypeGroup> Types { get; init; } = new HashSet<TypeGroup>();
    public bool IncludeSubfolders { get; init; } = true;
    public double? LargerThanMb { get; init; }
    public double? SmallerThanMb { get; init; }
    public double? ShorterThanSeconds { get; init; }
    public double? LongerThanSeconds { get; init; }
    public int? NotChangedDays { get; init; }
    public string Name { get; init; } = "";
    /// Only the copies of files that exist more than once. The oldest file of each group stays.
    public bool DuplicatesOnly { get; init; }

    public static CleanUpFilter Images => new() { Types = new HashSet<TypeGroup> { TypeGroup.Images } };
    public static CleanUpFilter ShortVideos => new() { Types = new HashSet<TypeGroup> { TypeGroup.Videos }, ShorterThanSeconds = 30 };
    public static CleanUpFilter LargeFiles => new() { LargerThanMb = 100 };
    public static CleanUpFilter OldFiles => new() { NotChangedDays = 365 };
    public static CleanUpFilter Duplicates => new() { DuplicatesOnly = true };

    public bool HasLengthRule => ShorterThanSeconds is not null || LongerThanSeconds is not null;

    /// The subfolder switch is not a rule.
    public bool HasRule => Types.Count > 0 || LargerThanMb is not null || SmallerThanMb is not null || HasLengthRule
                           || NotChangedDays is not null || !string.IsNullOrWhiteSpace(Name) || DuplicatesOnly;

    public bool Matches(CleanUpCandidate file, DateTimeOffset now)
    {
        if (!HasRule) return false;
        if (!IncludeSubfolders && file.Depth > 0) return false;
        if (Types.Count > 0 && !Types.Contains(TypeGroups.Of(file.Kind))) return false;
        if (LargerThanMb is { } larger && file.Size <= larger * MegabyteBytes) return false;
        if (SmallerThanMb is { } smaller && file.Size >= smaller * MegabyteBytes) return false;
        if (HasLengthRule)
        {
            // A file with no known length never matches a length rule.
            if (file.Length is not { } length) return false;
            if (ShorterThanSeconds is { } shorter && length >= shorter) return false;
            if (LongerThanSeconds is { } longer && length <= longer) return false;
        }
        if (NotChangedDays is { } days)
        {
            if (file.Modified == DateTimeOffset.MinValue || file.Modified >= now.AddDays(-days)) return false;
        }
        if (!string.IsNullOrWhiteSpace(Name) && !file.Name.Contains(Name.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// The files that have a copy: the key is the handle of the copy, the value is the file that stays
    /// (the original). Files with the same size and fingerprint are the same file. The original is the
    /// oldest by `Created` (an unknown date is last), then the least deep, then the path, then the handle.
    public static Dictionary<ulong, CleanUpCandidate> Groups(IEnumerable<CleanUpCandidate> files, bool includeSubfolders)
    {
        var copies = new Dictionary<ulong, CleanUpCandidate>();
        var groups = files.Where(f => f.Fingerprint != 0 && (includeSubfolders || f.Depth == 0))
                          .GroupBy(f => (f.Size, f.Fingerprint));
        foreach (var group in groups)
        {
            var members = group.ToList();
            if (members.Count < 2) continue;
            var original = members[0];
            foreach (var member in members)
                if (OriginalOrder.Instance.Compare(member, original) < 0) original = member;
            foreach (var member in members)
                if (member.Handle != original.Handle) copies[member.Handle] = original;
        }
        return copies;
    }

    private sealed class OriginalOrder : IComparer<CleanUpCandidate>
    {
        public static readonly OriginalOrder Instance = new();

        public int Compare(CleanUpCandidate? x, CleanUpCandidate? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            bool xKnown = x.Created != default && x.Created != DateTimeOffset.MinValue;
            bool yKnown = y.Created != default && y.Created != DateTimeOffset.MinValue;
            if (xKnown != yKnown) return xKnown ? -1 : 1;
            int result = xKnown ? x.Created.CompareTo(y.Created) : 0;
            if (result == 0) result = x.Depth.CompareTo(y.Depth);
            if (result == 0) result = StringComparer.OrdinalIgnoreCase.Compare(x.RelativePath, y.RelativePath);
            if (result == 0) result = x.Handle.CompareTo(y.Handle);
            return result;
        }
    }

    /// The matches, largest first, then by name, and the original of each copy (only with `DuplicatesOnly`).
    public static CleanUpResult Find(IEnumerable<CleanUpCandidate> files, CleanUpFilter filter, DateTimeOffset now)
    {
        var list = files as IReadOnlyCollection<CleanUpCandidate> ?? files.ToList();
        var originals = filter.DuplicatesOnly ? Groups(list, filter.IncludeSubfolders) : new Dictionary<ulong, CleanUpCandidate>();
        var matches = list.Where(f => (!filter.DuplicatesOnly || originals.ContainsKey(f.Handle)) && filter.Matches(f, now))
                          .OrderByDescending(f => f.Size)
                          .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                          .ThenBy(f => f.Handle)
                          .ToList();
        return new CleanUpResult(matches, originals);
    }

    /// The matches, largest first, then by name.
    public static List<CleanUpCandidate> Apply(IEnumerable<CleanUpCandidate> files, CleanUpFilter filter, DateTimeOffset now)
        => Find(files, filter, now).Matches;
}

/// The result of a search. `Originals`: for the handle of each copy, the file that stays.
public sealed record CleanUpResult(List<CleanUpCandidate> Matches, IReadOnlyDictionary<ulong, CleanUpCandidate> Originals);

/// Reads the files of a folder tree.
public static class CleanUpScan
{
    /// The separator of MEGA paths, as the details pane shows them.
    public const char Separator = '/';

    /// Walks the tree with a stack, one folder at a time. `children` returns null for a folder
    /// that does not exist. `progress` gets the number of files found so far.
    public static async Task<List<CleanUpCandidate>> Walk(Func<ulong, Task<IReadOnlyList<NodeItem>?>> children, ulong root,
                                                          IProgress<int>? progress, CancellationToken token)
    {
        var found = new List<CleanUpCandidate>();
        var pending = new Stack<(ulong Handle, string Path, int Depth)>();
        pending.Push((root, "", 0));
        bool first = true;
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (handle, path, depth) = pending.Pop();
            var items = await children(handle).ConfigureAwait(false);
            if (items is null)
            {
                if (first) throw MegaFailure.Missing("The folder is no longer available. Refresh and try again.");
                continue;
            }
            first = false;
            foreach (var item in items)
            {
                if (item.IsFolder)
                {
                    pending.Push((item.Id, path.Length == 0 ? item.Name : path + Separator + item.Name, depth + 1));
                    continue;
                }
                found.Add(new CleanUpCandidate(item.Id, item.Name, item.Kind, item.Size, item.Modified, item.Duration, path, depth,
                                               item.Width, item.Height, item.Fingerprint, item.Created));
            }
            progress?.Report(found.Count);
        }
        return found;
    }

    /// Reads a folder of the account. Only your own Cloud Drive: not the Rubbish Bin, Backups
    /// or an incoming share.
    public static async Task<List<CleanUpCandidate>> Run(MegaEngine engine, ulong folder, IProgress<int>? progress, CancellationToken token)
    {
        bool allowed = await EngineQueue.Run(() =>
        {
            var ancestors = engine.AncestorsNow(folder);
            return ancestors.LastOrDefault()?.NodeType == Native.TypeRoot
                   && engine.AccessLevelNow(folder) is ShareAccess.Full or ShareAccess.Owner
                   && !engine.IsInRubbishNow(folder);
        }).ConfigureAwait(false);
        if (!allowed) throw new MegaFailure(MegaError.Access, "Clean Up works only in your own Cloud Drive.");
        return await Walk(h => EngineQueue.Run<IReadOnlyList<NodeItem>?>(() => engine.ChildrenNow(h, SortKeys.OrderNone, folderSizes: false)),
                          folder, progress, token).ConfigureAwait(false);
    }
}
