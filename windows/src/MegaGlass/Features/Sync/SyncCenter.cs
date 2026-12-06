// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Features.Transfers;
using Microsoft.Win32.SafeHandles;

namespace MegaGlass.Features.Sync;

/// Two-way syncs and backups, run by the engine's sync subsystem. The engine reports changes on
/// its threads; the center reads the syncs on an engine thread and applies them on the UI thread.
public sealed partial class SyncCenter : ObservableObject
{
    private readonly MegaEngine? engine;
    private readonly Action<SyncEventKind, SyncStats?>? listener;
    private readonly Dictionary<ulong, SyncStats> stats = [];
    private readonly Lock pendingLock = new();
    private Dictionary<ulong, SyncStats> pendingStats = [];
    private bool statsPosted, reloadPosted, globalPosted;
    /// The global state (syncing, stalled) and the stall list of the newest read win.
    private int revision;
    private int reloadRevision;
    private bool stopped;

    public ObservableCollection<SyncEntry> Syncs { get; } = [];
    [ObservableProperty] public partial bool IsSyncing { get; private set; }
    [ObservableProperty] public partial bool IsStalled { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<SyncStallItem> Stalls { get; private set; } = [];
    /// Syncs and backups that the engine stopped with an error. The engine's stalled and syncing
    /// flags do not include them.
    [ObservableProperty] public partial int StoppedCount { get; private set; }

    public MegaEngine Engine => engine ?? throw new InvalidOperationException("This sync list has no engine.");

    public SyncCenter(MegaEngine engine)
    {
        this.engine = engine;
        listener = OnSyncEvent;
        engine.SyncEvent += listener;
    }

    public void Shutdown()
    {
        stopped = true;
        revision++;
        reloadRevision++;
        if (engine is not null && listener is not null) engine.SyncEvent -= listener;
    }

    /// On an engine thread: many events in a burst become one read on the UI thread.
    private void OnSyncEvent(SyncEventKind kind, SyncStats? value)
    {
        switch (kind)
        {
            case SyncEventKind.SyncsChanged:
                lock (pendingLock)
                {
                    if (reloadPosted) return;
                    reloadPosted = true;
                }
                MainThread.Post(() =>
                {
                    lock (pendingLock) reloadPosted = false;
                    Reload();
                });
                break;
            case SyncEventKind.GlobalState:
                lock (pendingLock)
                {
                    if (globalPosted) return;
                    globalPosted = true;
                }
                MainThread.Post(() =>
                {
                    lock (pendingLock) globalPosted = false;
                    RefreshGlobalState().Forget();
                });
                break;
            case SyncEventKind.Stats when value is { } update:
                lock (pendingLock)
                {
                    pendingStats[update.BackupId] = update;
                    if (statsPosted) return;
                    statsPosted = true;
                }
                MainThread.Post(ApplyPendingStats);
                break;
        }
    }

    private void ApplyPendingStats()
    {
        Dictionary<ulong, SyncStats> updates;
        lock (pendingLock)
        {
            updates = pendingStats;
            pendingStats = [];
            statsPosted = false;
        }
        if (stopped) return;
        foreach (var (id, value) in updates)
        {
            stats[id] = value;
            Syncs.FirstOrDefault(s => s.BackupId == id)?.Update(value);
        }
    }

    public void Reload() => ReloadAsync().Forget();

    internal async Task ReloadAsync()
    {
        if (stopped || engine is not { } source) return;
        int reload = ++reloadRevision;
        int global = ++revision;
        // The engine lock: not on the UI thread.
        var (syncs, syncing, stalled) = await EngineQueue.Run(() => (source.SyncsNow(), source.IsSyncingNow, source.IsSyncStalledNow));
        if (stopped) return;
        if (reload == reloadRevision) ApplySyncs(syncs);
        if (global == revision) ApplyGlobalState(syncing, stalled, global);
    }

    private void ApplySyncs(List<SyncInfo> syncs)
    {
        var existing = Syncs.ToDictionary(s => s.BackupId);
        var entries = new List<SyncEntry>(syncs.Count);
        foreach (var info in syncs)
        {
            if (existing.TryGetValue(info.BackupId, out var entry)) entry.Update(info);
            else entry = new SyncEntry(info);
            if (stats.TryGetValue(info.BackupId, out var value)) entry.Update(value);
            entries.Add(entry);
        }
        ListSync.Apply(Syncs, entries);
        var ids = syncs.Select(s => s.BackupId).ToHashSet();
        foreach (ulong id in stats.Keys.Where(id => !ids.Contains(id)).ToList()) stats.Remove(id);
        StoppedCount = syncs.Count(s => s.Error != 0);
    }

    private async Task RefreshGlobalState()
    {
        if (stopped || engine is not { } source) return;
        int global = ++revision;
        var (syncing, stalled) = await EngineQueue.Run(() => (source.IsSyncingNow, source.IsSyncStalledNow));
        if (stopped || global != revision) return;
        ApplyGlobalState(syncing, stalled, global);
    }

    private void ApplyGlobalState(bool syncing, bool stalled, int global)
    {
        IsSyncing = syncing;
        IsStalled = stalled;
        if (stalled) FetchStalls(global).Forget();
        else Stalls = [];
    }

    private async Task FetchStalls(int global)
    {
        if (engine is not { } source) return;
        var list = await source.FetchStalls();
        // A failed read keeps the last list: an empty list would show no problem to solve.
        if (list is null || stopped || global != revision || !IsStalled) return;
        Stalls = list.Select(s => new SyncStallItem(s)).ToList();
    }

    // MARK: Actions

    /// `remoteFolder`: the cloud folder of a two-way sync; a backup goes to Backups/<this PC>.
    public async Task Add(int type, string localFolder, ulong? remoteFolder, string? name = null)
    {
        if (engine is not { } source) return;
        var roots = await EngineQueue.Run(() => source.SyncsNow().Select(s => s.LocalPath).ToList());
        // Resolving links reads the disk: not on the UI thread.
        if (await Task.Run(() => RootProblem(localFolder, roots)) is { } problem) throw new MegaFailure(MegaError.Args, problem);
        await source.AddSync(type, localFolder, name, remoteFolder ?? Native.InvalidHandle);
        await ReloadAsync();
    }

    public async Task Remove(SyncEntry sync)
    {
        if (engine is not { } source) return;
        await source.RemoveSync(sync.BackupId);
        stats.Remove(sync.BackupId);
        await ReloadAsync();
    }

    public async Task SetRunning(SyncEntry sync, bool running)
    {
        if (engine is not { } source) return;
        await source.SetSyncRunning(sync.BackupId, running);
        await ReloadAsync();
    }

    public void Rescan(SyncEntry sync)
    {
        if (engine is not { } source) return;
        ulong id = sync.BackupId;
        EngineQueue.Run(() => source.RescanSync(id)).Forget();
    }

    // MARK: Texts

    public static string Describe(SyncInfo sync, SyncStats? stats)
    {
        if (sync.Error != 0) return DescribeError(sync.Error, sync.ErrorDescription.Length > 0 ? sync.ErrorDescription : $"Sync error {sync.Error}");
        switch (sync.RunState)
        {
            case MegaEngine.RunStatePending or MegaEngine.RunStateLoading: return "Starting";
            case MegaEngine.RunStateSuspended: return "Paused";
            case MegaEngine.RunStateDisabled: return "Disabled";
        }
        if (stats is not { } value) return "Starting";
        if (value.Scanning) return "Scanning";
        if (value.Syncing)
        {
            var parts = new List<string>();
            if (value.UploadCount > 0) parts.Add($"{value.UploadCount} up");
            if (value.DownloadCount > 0) parts.Add($"{value.DownloadCount} down");
            return parts.Count == 0 ? "Syncing" : "Syncing · " + string.Join(", ", parts);
        }
        return "Up to date";
    }

    /// Text for a SyncError code that needs a step from you, else the engine's text.
    public static string DescribeError(int code, string fallback) => code switch
    {
        7 or 40 => "MegaGlass cannot open this folder. Connect its disk or network, check that the folder was not moved or renamed, "
            + "and, if Controlled folder access is on, allow MegaGlass in Windows Security > Virus & threat protection > Ransomware protection.",
        15 => "This folder is now on a different disk. Remove this sync and add it again to use the new disk.",
        44 => "This folder was replaced by a different folder. Remove this sync and add it again.",
        _ => fallback,
    };

    /// Text for a MegaSync warning (the sync runs, with a limit).
    public static string? DescribeWarning(int warning) => warning switch
    {
        1 => "This folder is on a FAT or exFAT disk. MegaGlass cannot follow moves and renames there, so it scans the folder again more often.",
        2 => "This folder is a VMware shared folder. Syncing it can miss changes.",
        _ => null,
    };

    public static string Counts(SyncStats? stats)
    {
        if (stats is not { } value || value.FileCount + value.FolderCount <= 0) return "";
        string files = value.FileCount == 1 ? "1 file" : $"{value.FileCount.ToString("N0", CultureInfo.CurrentCulture)} files";
        string folders = value.FolderCount == 1 ? "1 folder" : $"{value.FolderCount.ToString("N0", CultureInfo.CurrentCulture)} folders";
        return $"{files} in {folders}";
    }

    public static string Describe(SyncStall stall) => DescribeStall(stall.Reason, stall.PathProblems);

    /// Text for a MegaSyncStall reason and its SyncPathProblem codes.
    public static string DescribeStall(int reason, IEnumerable<int> problems)
    {
        // DeletedOrMovedByUser and FileFolderDeletedByUser only tell what you did.
        foreach (int problem in problems.Where(p => p is not 14 and not 15))
        {
            string? text = problem switch
            {
                1 => "The file changes too often to sync.",
                2 => "The .megaignore rules cannot be read.",
                3 => "Hard links are not synced.",
                4 => "Symbolic links and junctions are not synced.",
                5 => "Special files are not synced.",
                6 => "A different item with this name is already there.",
                7 => "The parent folder does not exist.",
                8 => "The disk reported an error.",
                9 => "The name is too long for this disk.",
                10 => "MegaGlass cannot read this file.",
                11 => "Waiting for another issue to be solved.",
                12 => "The downloaded file failed the integrity check.",
                13 => "The download failed.",
                16 => "The item cannot be moved to the .debris folder.",
                17 => "The .megaignore file has an error.",
                18 => "MegaGlass cannot read this folder. Check the disk or network connection, and, if Controlled folder access is on, "
                    + "allow MegaGlass in Windows Security > Virus & threat protection > Ransomware protection.",
                20 => "Waiting for the folder scan to finish.",
                21 => "Waiting for another move to finish.",
                22 => "The item was moved again before the move was done.",
                23 => "This disk cannot store this name.",
                24 => "The file in MEGA cannot be checked.",
                25 => "The file in MEGA is blocked.",
                >= 26 and <= 29 => "Waiting for the upload to finish.",
                30 => "Another disk is mounted in this folder. It is not synced.",
                _ => null,
            };
            if (text is not null) return text;
        }
        return reason switch
        {
            2 => "The move or rename cannot be done on the other side.",
            3 => "Waiting for the folder scan to finish.",
            4 => "Waiting for moves to finish.",
            5 => "The upload cannot be done.",
            6 => "The download cannot be done.",
            7 => "The folder cannot be made.",
            8 => "The item cannot be deleted.",
            9 => "The folder tree is too deep to sync.",
            10 => "A file and a folder have the same name.",
            11 => "The item changed on this PC and in MEGA. Rename or remove one of them.",
            12 => "The items on this PC and in MEGA are different. Rename or remove one of them.",
            13 => "Two items would get the same name. Rename one of them.",
            _ => "This item cannot be synced.",
        };
    }

    // MARK: Folder rules

    /// Why a folder cannot be the folder on this PC of a sync or backup, or null if it can.
    /// `home`, `appFolders` and `systemFolders` are for tests.
    public static string? RootProblem(string folder, IEnumerable<string> otherRoots, string? home = null,
                                      IEnumerable<string>? appFolders = null, IEnumerable<string>? systemFolders = null)
    {
        if (!Path.IsPathFullyQualified(folder)) return "Choose a folder on this PC.";
        string path = RootKey(folder);
        string profile = RootKey(home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (path == profile) return "Your whole user folder cannot be synced. Choose a folder in it, such as Documents.";
        // A whole disk or network share: its system folders ($Recycle.Bin, System Volume
        // Information) and everything else on it.
        if (Path.GetPathRoot(path) is { } root && path.TrimEnd('\\') == root.TrimEnd('\\'))
        {
            return "A whole drive cannot be synced. Choose a folder on it, such as Documents.";
        }
        var system = (systemFolders ?? DefaultSystemFolders()).Where(f => f.Length > 0).Select(RootKey).ToList();
        // Programs keep their data in AppData. The folders of cloud apps (OneDrive, Dropbox,
        // Google Drive, iCloud) are in the user folder or on their own drive, and can be synced.
        system.Add(profile + "\\appdata");
        if (Path.GetPathRoot(path) is { Length: > 0 } drive)
        {
            system.Add(RootKey(Path.Combine(drive, "$Recycle.Bin")));
            system.Add(RootKey(Path.Combine(drive, "System Volume Information")));
        }
        // A folder that holds the user folder ("C:\Users") counts as a system folder.
        if (IsInside(profile, path) || system.Any(s => IsInside(path, s)))
        {
            return "This is a system folder. Choose a folder in your user folder, such as Documents.";
        }
        if ((appFolders ?? [AppPaths.Support, AppPaths.Caches]).Select(RootKey).Any(a => IsInside(path, a) || IsInside(a, path)))
        {
            return "This folder contains MegaGlass data. Choose another folder.";
        }
        foreach (string other in otherRoots.Where(r => r.Length > 0).Select(RootKey))
        {
            if (IsInside(path, other)) return "This folder is already in a sync or backup.";
            if (IsInside(other, path)) return "This folder contains a folder that is already in a sync or backup.";
        }
        return null;
    }

    private static IEnumerable<string> DefaultSystemFolders() =>
    [
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
    ];

    private static bool IsInside(string path, string folder)
        => path == folder || path.StartsWith(folder.EndsWith('\\') ? folder : folder + "\\", StringComparison.Ordinal);

    /// The real path (junctions, symbolic links, short 8.3 names, "..") in one form for compares:
    /// no trailing separator, composed characters, lower case. A folder that does not exist keeps
    /// its full path.
    internal static string RootKey(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception) { full = path; }
        if (FinalPath(full) is { } real) full = real;
        if (full.Length > 1 && full.EndsWith('\\') && Path.GetPathRoot(full) != full) full = full.TrimEnd('\\');
        return full.Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }

    private static unsafe string? FinalPath(string path)
    {
        // FILE_FLAG_BACKUP_SEMANTICS opens folders; no access rights are needed to read the path.
        using SafeFileHandle handle = CreateFileW(path, 0, 7 /* FILE_SHARE_READ | WRITE | DELETE */, 0, 3 /* OPEN_EXISTING */,
                                                  0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */, 0);
        if (handle.IsInvalid) return null;
        var buffer = new char[1024];
        uint length;
        fixed (char* data = buffer) length = GetFinalPathNameByHandleW(handle, data, (uint)buffer.Length, 0);
        if (length >= buffer.Length)
        {
            buffer = new char[length + 1];
            fixed (char* data = buffer) length = GetFinalPathNameByHandleW(handle, data, (uint)buffer.Length, 0);
        }
        if (length == 0 || length >= buffer.Length) return null;
        string result = new(buffer, 0, (int)length);
        if (result.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + result[8..];
        if (result.StartsWith(@"\\?\", StringComparison.Ordinal)) return result[4..];
        return result;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition,
                                                      uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle file, char* path, uint length, uint flags);
}

/// One sync or backup, as the page shows it.
public sealed partial class SyncEntry : ObservableObject
{
    public ulong BackupId { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsBackup), nameof(TypeText), nameof(LocalPath), nameof(RemotePath),
                              nameof(StateText), nameof(HasError), nameof(IsRunning), nameof(RunLabel), nameof(RunGlyph),
                              nameof(WarningText), nameof(HasWarning), nameof(CanShowInMega))]
    public partial SyncInfo Info { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(CountsText), nameof(HasCounts), nameof(IsBusy))]
    public partial SyncStats? Stats { get; private set; }

    public SyncEntry(SyncInfo info)
    {
        BackupId = info.BackupId;
        Info = info;
    }

    internal void Update(SyncInfo info)
    {
        if (info != Info) Info = info;
    }

    internal void Update(SyncStats stats)
    {
        if (Stats != stats) Stats = stats;
    }

    public string Title
    {
        get
        {
            string name = LocalFileSafety.DisplayName(Info.Name);
            if (name.Length > 0) return name;
            string folder = Path.GetFileName(Info.LocalPath.TrimEnd('\\'));
            return folder.Length > 0 ? folder : Info.LocalPath;
        }
    }

    public bool IsBackup => Info.Type == MegaEngine.SyncTypeBackup;
    public string TypeText => IsBackup ? "Backup" : "Two-way sync";
    public string LocalPath => Info.LocalPath;
    public string RemotePath => Info.RemotePath.Length == 0 ? "MEGA" : LocalFileSafety.DisplayName(Info.RemotePath);
    public string StateText => SyncCenter.Describe(Info, Stats);
    public bool HasError => Info.Error != 0;
    public bool IsRunning => Info.RunState == MegaEngine.RunStateRunning;
    public string RunLabel => IsRunning ? "Pause" : "Resume";
    public string RunGlyph => IsRunning ? "\uE769" : "\uE768";
    public string WarningText => SyncCenter.DescribeWarning(Info.Warning) ?? "";
    public bool HasWarning => WarningText.Length > 0;
    public string CountsText => SyncCenter.Counts(Stats);
    public bool HasCounts => CountsText.Length > 0;
    public bool IsBusy => Stats is { } value && (value.Syncing || value.Scanning);
    public bool CanShowInMega => Info.RemoteHandle != Native.InvalidHandle;
}

/// A sync problem that needs you, with its paths on this PC and in MEGA.
public sealed partial class SyncStallItem
{
    public string Description { get; }
    /// One path for each line, the paths on this PC first.
    public string Paths { get; }
    public bool HasPaths => Paths.Length > 0;

    public SyncStallItem(SyncStall stall)
    {
        Description = SyncCenter.Describe(stall);
        Paths = string.Join("\n", stall.LocalPaths.Concat(stall.CloudPaths).Select(LocalFileSafety.DisplayName));
    }
}
