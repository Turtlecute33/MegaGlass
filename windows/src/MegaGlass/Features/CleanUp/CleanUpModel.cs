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
public sealed record CleanUpCandidate(ulong Handle, string Name, FileKind Kind, long Size, DateTimeOffset Modified,
                                      int Duration, string Folder, int Depth);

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

    public static CleanUpFilter Images => new() { Types = new HashSet<TypeGroup> { TypeGroup.Images } };
    public static CleanUpFilter ShortVideos => new() { Types = new HashSet<TypeGroup> { TypeGroup.Videos }, ShorterThanSeconds = 30 };
    public static CleanUpFilter LargeFiles => new() { LargerThanMb = 100 };
    public static CleanUpFilter OldFiles => new() { NotChangedDays = 365 };

    public bool HasLengthRule => ShorterThanSeconds is not null || LongerThanSeconds is not null;

    /// The subfolder switch is not a rule.
    public bool HasRule => Types.Count > 0 || LargerThanMb is not null || SmallerThanMb is not null || HasLengthRule
                           || NotChangedDays is not null || !string.IsNullOrWhiteSpace(Name);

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
            if (!file.Kind.IsStreamable() || file.Duration <= 0) return false;
            if (ShorterThanSeconds is { } shorter && file.Duration >= shorter) return false;
            if (LongerThanSeconds is { } longer && file.Duration <= longer) return false;
        }
        if (NotChangedDays is { } days)
        {
            if (file.Modified == DateTimeOffset.MinValue || file.Modified >= now.AddDays(-days)) return false;
        }
        if (!string.IsNullOrWhiteSpace(Name) && !file.Name.Contains(Name.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// The matches, largest first, then by name.
    public static List<CleanUpCandidate> Apply(IEnumerable<CleanUpCandidate> files, CleanUpFilter filter, DateTimeOffset now)
        => files.Where(f => filter.Matches(f, now))
                .OrderByDescending(f => f.Size)
                .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.Handle)
                .ToList();
}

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
                found.Add(new CleanUpCandidate(item.Id, item.Name, item.Kind, item.Size, item.Modified, item.Duration, path, depth));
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
