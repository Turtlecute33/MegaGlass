// SPDX-License-Identifier: GPL-3.0-only
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Features.Browser;
using MegaGlass.Features.Bypass;
using MegaGlass.Features.Links;

namespace MegaGlass.Features.Settings;

/// The saved form of the settings (settings.json in the app data folder).
public sealed class SettingsData
{
    public string? DownloadFolder { get; set; }
    public bool AskWhereToDownload { get; set; }
    public int? DownloadConnections { get; set; }
    public int? UploadConnections { get; set; }
    public int DownloadLimitKB { get; set; }
    public int UploadLimitKB { get; set; }
    public int? WorkerThreads { get; set; }
    public bool? ShowTrayIcon { get; set; }
    public bool StartAtLogin { get; set; }
    public string? ViewMode { get; set; }
    public bool ShowInspector { get; set; }
    public double? GridSize { get; set; }
    public bool ClipboardWatch { get; set; }
    public string? ForwardBrowser { get; set; }
    public string? PreviousBrowser { get; set; }
    public bool? BypassAutoOpen { get; set; }
    public List<string>? BypassOrder { get; set; }
    public List<string>? BypassDisabled { get; set; }
    public bool? BypassBlockAds { get; set; }
    public int? BypassKeepLargest { get; set; }
    public List<string>? ProtectorHosts { get; set; }
    public int ProtectorHostsVersion { get; set; }
    public Dictionary<string, string>? FolderViews { get; set; }
    /// A saved session must not come back after Credential Manager refused to update or remove it.
    public bool SessionRestoreDisabled { get; set; }
    public bool? LockOnSleep { get; set; }
    public int AutoLockMinutes { get; set; }
    /// The wrong app passwords since the last unlock.
    public int UnlockFailures { get; set; }

    /// The fields that the app reads before you unlock it. With the app lock on, only these stay
    /// in settings.json; they tell nothing about you. The browsers are here so that web links go
    /// on to your browser while the app is locked.
    internal void CopyStartFields(SettingsData target)
    {
        target.WorkerThreads = WorkerThreads;
        target.ShowTrayIcon = ShowTrayIcon;
        target.StartAtLogin = StartAtLogin;
        target.ForwardBrowser = ForwardBrowser;
        target.PreviousBrowser = PreviousBrowser;
        target.SessionRestoreDisabled = SessionRestoreDisabled;
        target.UnlockFailures = UnlockFailures;
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SettingsData))]
internal sealed partial class SettingsJson : JsonSerializerContext;

/// User preferences, saved as JSON in the local app data folder. With the app lock on, all but
/// the start fields are in a sealed file. While the app is locked, those read as defaults, and a
/// change of them is not kept.
public sealed partial class AppSettings : ObservableObject
{
    private readonly string? file;
    private readonly SettingsData data;
    /// With the app lock on: the sealed file of all the fields.
    private SealedFile? sealedFile;
    /// False while the app is locked, or when the sealed file cannot be read: it is not written then.
    private bool sealedReadable;
    /// The saved view of each place of the account, by place key (Location.ViewKey). On this PC
    /// only, and removed at logout.
    private Dictionary<string, string> folderViews;
    private bool loading = true;

    [ObservableProperty] public partial string DownloadFolder { get; set; }
    [ObservableProperty] public partial bool AskWhereToDownload { get; set; }
    /// Parallel connections per transfer. The engine's desktop default is 8.
    [ObservableProperty] public partial int DownloadConnections { get; set; }
    [ObservableProperty] public partial int UploadConnections { get; set; }
    /// KB/s, 0 means no limit.
    [ObservableProperty] public partial int DownloadLimitKB { get; set; }
    [ObservableProperty] public partial int UploadLimitKB { get; set; }
    /// Threads for chunk encryption and MAC. Applies at next launch.
    [ObservableProperty] public partial int WorkerThreads { get; set; }
    /// The icon in the notification area; with it, closing the window keeps transfers and syncs running.
    [ObservableProperty] public partial bool ShowTrayIcon { get; set; }
    [ObservableProperty] public partial bool StartAtLogin { get; set; }
    [ObservableProperty] public partial BrowserViewMode ViewMode { get; set; }
    [ObservableProperty] public partial bool ShowInspector { get; set; }
    [ObservableProperty] public partial double GridSize { get; set; }
    /// Opt-in: copied MEGA and protector links open in the app.
    [ObservableProperty] public partial bool ClipboardWatch { get; set; }
    /// Browser for non-MEGA links when MegaGlass is the default browser (a ProgId; empty: automatic).
    [ObservableProperty] public partial string ForwardBrowser { get; set; }
    /// The default browser before MegaGlass took its place (a ProgId).
    [ObservableProperty] public partial string PreviousBrowser { get; set; }
    [ObservableProperty] public partial bool BypassAutoOpen { get; set; }
    [ObservableProperty] public partial IReadOnlyList<string> BypassOrder { get; set; }
    [ObservableProperty] public partial IReadOnlyList<string> BypassDisabled { get; set; }
    /// Blocks ad and pop-up networks in the Bypass web views.
    [ObservableProperty] public partial bool BypassBlockAds { get; set; }
    /// A Bypass result with more MEGA links opens only this number of the largest; 0 opens all.
    [ObservableProperty] public partial int BypassKeepLargest { get; set; }
    [ObservableProperty] public partial IReadOnlyList<string> ProtectorHosts { get; set; }
    /// App lock: lock when the PC sleeps, the session locks, or another user takes the screen.
    [ObservableProperty] public partial bool LockOnSleep { get; set; }
    /// App lock: lock after this time with no use of the PC; 0 means never.
    [ObservableProperty] public partial int AutoLockMinutes { get; set; }

    /// The sealed settings could not be read: the sealed fields have their defaults, and they are
    /// not saved (the file stays as it is).
    public Exception? SealedError { get; }
    /// A sealed save failed.
    public Action<Exception>? OnSaveError { get; set; }

    /// The sealed file of the settings with the app lock on (settings.sealed).
    public static SealedFile SealedSettingsFile => new(Path.Combine(AppPaths.Support, "settings"), "settings");

    /// The settings of the app, for the state of the app lock.
    public static AppSettings ForApp() => Vault.Shared.State == VaultState.Off ? new AppSettings() : new AppSettings(sealedFile: SealedSettingsFile);

    /// `file`: null keeps the settings in memory (tests). `sealedFile`: the app lock is on.
    public AppSettings(string? file = null, bool persist = true, SealedFile? sealedFile = null)
    {
        this.file = persist ? (file ?? AppPaths.SettingsFile) : null;
        this.sealedFile = sealedFile;
        data = Load(this.file, out bool unreadable) ?? new SettingsData();
        bool bypassUnknown = unreadable;
        if (sealedFile is not null)
        {
            // settings.json has only the start fields; the others come from the sealed file.
            var start = data;
            data = new SettingsData();
            bypassUnknown = false;
            if (sealedFile.Vault.State == VaultState.Unlocked)
            {
                try
                {
                    data = ReadSealed(sealedFile) ?? new SettingsData();
                    sealedReadable = true;
                }
                catch (Exception error) when (error is VaultException or IOException or UnauthorizedAccessException)
                {
                    SealedError = error;
                    bypassUnknown = true;
                }
            }
            start.CopyStartFields(data);
        }
        // The file can hold a logout (SessionRestoreDisabled) and the Bypass services that you
        // turned off: when it cannot be read, a saved session must not log in by itself, and no
        // link goes to a third-party service until you turn it on again.
        if (unreadable) data.SessionRestoreDisabled = true;
        if (bypassUnknown)
        {
            data.BypassAutoOpen = false;
            data.BypassDisabled = [.. BypassProvider.All.Select(p => p.Id)];
        }

        DownloadFolder = data.DownloadFolder is { Length: > 0 } folder ? folder : KnownDownloadsFolder();
        AskWhereToDownload = data.AskWhereToDownload;
        DownloadConnections = Math.Clamp(data.DownloadConnections ?? 8, 1, 32);
        UploadConnections = Math.Clamp(data.UploadConnections ?? 8, 1, 32);
        DownloadLimitKB = Math.Max(0, data.DownloadLimitKB);
        UploadLimitKB = Math.Max(0, data.UploadLimitKB);
        int cores = Environment.ProcessorCount;
        WorkerThreads = Math.Clamp(data.WorkerThreads ?? Math.Min(4, Math.Max(2, cores / 2)), 1, 8);
        ShowTrayIcon = data.ShowTrayIcon ?? true;
        StartAtLogin = data.StartAtLogin;
        ViewMode = data.ViewMode == "grid" ? BrowserViewMode.Grid : BrowserViewMode.List;
        ShowInspector = data.ShowInspector;
        double grid = data.GridSize ?? 132;
        GridSize = double.IsFinite(grid) ? Math.Clamp(grid, 96, 220) : 132;
        ClipboardWatch = data.ClipboardWatch;
        ForwardBrowser = data.ForwardBrowser ?? "";
        PreviousBrowser = data.PreviousBrowser ?? "";
        BypassAutoOpen = data.BypassAutoOpen ?? true;
        BypassDisabled = data.BypassDisabled ?? [];
        BypassBlockAds = data.BypassBlockAds ?? true;
        BypassKeepLargest = Math.Clamp(data.BypassKeepLargest ?? 2, 0, 5);
        var hosts = data.ProtectorHosts ?? [.. LinkSorter.DefaultProtectorHosts];
        // Version 3 has the Admaven and mirror domains: add the new defaults once to an older list.
        if (data.ProtectorHostsVersion < 3)
        {
            hosts.AddRange(LinkSorter.DefaultProtectorHosts.Where(h => !hosts.Contains(h)));
            data.ProtectorHostsVersion = 3;
        }
        ProtectorHosts = hosts;
        // New services go to their place in the default order.
        var order = data.BypassOrder ?? [];
        BypassOrder = [.. order, .. BypassProvider.All.Select(p => p.Id).Where(id => !order.Contains(id))];
        LockOnSleep = data.LockOnSleep ?? true;
        AutoLockMinutes = data.AutoLockMinutes is 0 or 5 or 15 or 60 ? data.AutoLockMinutes : 0;
        folderViews = data.FolderViews ?? [];
        loading = false;
        Save();
    }

    public bool SessionRestoreDisabled
    {
        get => data.SessionRestoreDisabled;
        set { data.SessionRestoreDisabled = value; Save(); }
    }

    /// App lock: the wrong passwords since the last unlock. The count stays across starts.
    public int UnlockFailures
    {
        get => data.UnlockFailures;
        set { data.UnlockFailures = Math.Max(0, value); Save(); }
    }

    /// App lock on: writes all the settings to the sealed file. Throws when it cannot.
    /// settings.json stays as it is until UseSealed.
    internal void WriteSealed(SealedFile target)
    {
        Fill();
        target.Write(JsonSerializer.SerializeToUtf8Bytes(data, SettingsJson.Default.SettingsData));
    }

    /// App lock on, after all the sealed copies exist: only the start fields stay in settings.json.
    internal void UseSealed(SealedFile target)
    {
        sealedFile = target;
        sealedReadable = true;
        Save();
    }

    /// App lock off: all the settings go back to settings.json.
    internal void UseClear()
    {
        sealedFile = null;
        sealedReadable = false;
        Save();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!loading) Save();
    }

    public FolderView? GetFolderView(Location place)
        => folderViews.TryGetValue(place.ViewKey, out var saved) ? FolderView.Parse(saved) : null;

    public void SetFolderView(FolderView view, Location place)
    {
        folderViews[place.ViewKey] = view.Saved;
        Save();
    }

    public void ClearFolderViews()
    {
        folderViews = [];
        Save();
    }

    /// The view of `browser`: the view saved for its place, or the default view.
    public BrowserViewMode ViewModeOf(BrowserModel? browser) => browser?.ViewMode ?? ViewMode;

    /// Keeps `mode` for the place that `browser` shows. A browser that keeps no views (a folder
    /// link) changes the default view.
    public void SetViewMode(BrowserViewMode mode, BrowserModel? browser)
    {
        if (browser is { RemembersViews: true }) browser.SetViewMode(mode);
        else ViewMode = mode;
    }

    private void Save()
    {
        if (file is null || loading) return;
        Fill();
        try
        {
            if (sealedFile is null)
            {
                WriteJson(file, data);
                return;
            }
            // The sealed file first: when it fails, settings.json stays as it was.
            if (sealedReadable) sealedFile.Write(JsonSerializer.SerializeToUtf8Bytes(data, SettingsJson.Default.SettingsData));
            var start = new SettingsData();
            data.CopyStartFields(start);
            WriteJson(file, start);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (VaultException error) { OnSaveError?.Invoke(error); }
    }

    private void Fill()
    {
        data.DownloadFolder = DownloadFolder;
        data.AskWhereToDownload = AskWhereToDownload;
        data.DownloadConnections = DownloadConnections;
        data.UploadConnections = UploadConnections;
        data.DownloadLimitKB = DownloadLimitKB;
        data.UploadLimitKB = UploadLimitKB;
        data.WorkerThreads = WorkerThreads;
        data.ShowTrayIcon = ShowTrayIcon;
        data.StartAtLogin = StartAtLogin;
        data.ViewMode = ViewMode == BrowserViewMode.Grid ? "grid" : "list";
        data.ShowInspector = ShowInspector;
        data.GridSize = GridSize;
        data.ClipboardWatch = ClipboardWatch;
        data.ForwardBrowser = ForwardBrowser;
        data.PreviousBrowser = PreviousBrowser;
        data.BypassAutoOpen = BypassAutoOpen;
        data.BypassOrder = [.. BypassOrder];
        data.BypassDisabled = [.. BypassDisabled];
        data.BypassBlockAds = BypassBlockAds;
        data.BypassKeepLargest = BypassKeepLargest;
        data.ProtectorHosts = [.. ProtectorHosts];
        data.LockOnSleep = LockOnSleep;
        data.AutoLockMinutes = AutoLockMinutes;
        data.FolderViews = folderViews;
    }

    private static void WriteJson(string path, SettingsData value)
    {
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, SettingsJson.Default.SettingsData));
        File.Move(temporary, path, overwrite: true);
    }

    /// With the app unlocked: removes a sealed settings file that was changed (it does not open
    /// with the key). The settings then start from their defaults and can be saved again. A file
    /// that cannot be read for another reason stays. Returns true when it removed the file.
    internal static bool RemoveChangedSealedFile(SealedFile sealedFile)
    {
        try
        {
            ReadSealed(sealedFile);
            return false;
        }
        catch (VaultException error) when (error.Kind == VaultError.Damaged)
        {
            sealedFile.Remove();
            return true;
        }
        catch (Exception error) when (error is VaultException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// Null when there is no file. Throws when the file was changed.
    private static SettingsData? ReadSealed(SealedFile sealedFile)
    {
        if (sealedFile.Read() is not { } bytes) return null;
        try
        {
            return JsonSerializer.Deserialize(bytes.AsSpan(), SettingsJson.Default.SettingsData) ?? throw new VaultException(VaultError.Damaged);
        }
        catch (JsonException)
        {
            throw new VaultException(VaultError.Damaged);
        }
    }

    /// `unreadable`: the file is there but cannot be read. A copy stays in "settings.json.bad",
    /// because the next save writes the defaults over it.
    private static SettingsData? Load(string? file, out bool unreadable)
    {
        unreadable = false;
        if (file is null || !File.Exists(file)) return null;
        try
        {
            if (JsonSerializer.Deserialize(File.ReadAllText(file), SettingsJson.Default.SettingsData) is { } data) return data;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { }
        unreadable = true;
        try { File.Copy(file, file + ".bad", overwrite: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    /// The Downloads folder of the user (it can be moved, so not "%USERPROFILE%\Downloads").
    public static string KnownDownloadsFolder()
    {
        var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        if (SHGetKnownFolderPath(downloads, 0, 0, out nint path) == 0)
        {
            try { return Marshal.PtrToStringUni(path) ?? ""; }
            finally { Marshal.FreeCoTaskMem(path); }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);
}
