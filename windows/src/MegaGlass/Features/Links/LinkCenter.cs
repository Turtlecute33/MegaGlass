// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.Engine;

namespace MegaGlass.Features.Links;

/// One open link in open-links.json. A password-protected link is saved as you opened it: the
/// password is not stored, and the app asks for it again.
internal sealed record SavedLink(Guid Id, string Link);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<SavedLink>))]
internal sealed partial class LinkJson : JsonSerializerContext;

/// The open links. A list change is one collection event, also when many links come at once:
/// the sidebar rebuilds once.
public sealed class LinkList : ObservableCollection<LinkSession>
{
    internal void Replace(IEnumerable<LinkSession> sessions)
    {
        CheckReentrancy();
        var next = sessions.ToList();
        Items.Clear();
        foreach (var session in next) Items.Add(session);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// The open MEGA links, next to the account. For the UI thread.
public sealed partial class LinkCenter : ObservableObject
{
    /// The most links that one action opens.
    public const int OpenLimit = 50;
    /// The most folder-link engines at the same time: each one keeps files and connections open.
    /// The link selected least recently stops first; it opens again when you select it.
    public const int EngineLimit = 8;
    /// More links than this from a copy or from another app: the app asks first.
    public const int AskAbove = 10;

    private readonly LinkList sessions = [];
    /// Open links stay until you close them, also after the app quits or updates.
    public ObservableCollection<LinkSession> Sessions => sessions;
    /// True when a window still uses the engine with this ID (a preview): it does not stop.
    public Func<string, bool> IsInUse { get; set; } = _ => false;

    /// Link IDs, the link selected last at the end.
    private readonly List<Guid> recent = [];
    /// Links that start the app come before the saved list is read: they must not replace it.
    private bool isRestored;
    /// The links as you opened them. They hold their keys: the file stays in the local app data
    /// of this user, out of the search index, and sealed with the app lock.
    public static SealedFile SavedFile => new(Path.Combine(AppPaths.Support, "open-links.json"), "open-links");
    private readonly SealedFile savedFile;
    /// The list could not be read or saved (title, message). At most once for each in a run.
    public Action<string, string>? Failed { get; set; }
    private bool saveFailed;

    /// `savedFile`: the list of open links (tests use their own).
    public LinkCenter(string? savedFile = null)
    {
        this.savedFile = savedFile is null ? SavedFile : new SealedFile(savedFile, "open-links");
        sessions.CollectionChanged += (_, _) => { if (isRestored) Save(); };
    }

    private void Save()
    {
        var saved = sessions.Select(s => new SavedLink(s.Id, s.Link)).ToList();
        try
        {
            savedFile.Write(JsonSerializer.SerializeToUtf8Bytes(saved, LinkJson.Default.ListSavedLink));
            saveFailed = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Once, not for each change of the list.
            if (saveFailed) return;
            saveFailed = true;
            Failed?.Invoke("The open links were not saved",
                           "MegaGlass could not write the list of open links. The links that are open now may not come back the next time the app starts.");
        }
        // The app locks: the list on disk stays as it is.
        catch (VaultException) { }
    }

    /// Null when the file is there but cannot be read now (in use, no access). A file with
    /// damaged or changed content is an empty list: the next save replaces it.
    private List<SavedLink>? Load()
    {
        try
        {
            if (savedFile.Read() is not { } data) return [];
            return JsonSerializer.Deserialize(data.AsSpan(), LinkJson.Default.ListSavedLink)?
                .Where(s => s is { Link: not null }).ToList() ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or VaultException)
        {
            return [];
        }
    }

    /// Shows the links of the last run again: file links open, folder links open when you select
    /// them. Links that started the app (they arrive before this) are kept after them.
    public void Restore(MegaEngine account, int workerThreads)
    {
        if (Load() is not { } saved)
        {
            // The list is not known: it is not saved over in this run, and no cache is removed
            // (the links of the list can own them).
            Failed?.Invoke("The open links did not come back",
                           "MegaGlass could not read the list of open links. The list stays as it is: links that you open now are not kept for the next start.");
            return;
        }
        var kept = saved.Select(s => s.Id).Concat(sessions.Select(s => s.Id)).ToHashSet();
        // Password-protected links ask for the password again: their decrypted thumbnails go.
        var locked = saved.Where(s => LinkParser.IsPasswordProtected(s.Link)).Select(s => s.Id).ToHashSet();
        // Both lists now, before a link can open: the folders of a link that opens later (it gets
        // a new ID) are not in them. The removal is off the UI thread: an engine cache can be
        // large. The folders of links that stay open are not touched.
        var engines = Folders(Path.Combine(AppPaths.Caches, "links"));
        var thumbnails = Folders(Path.Combine(AppPaths.Caches, "thumbnails"));
        Task.Run(() => RemoveLeftovers(kept, locked, engines, thumbnails)).Forget();

        var seen = sessions.Select(s => s.Id).ToHashSet();
        var open = sessions.Select(s => LinkParser.Identity(s.Link)).ToHashSet();
        var restored = saved
            .Where(s => seen.Add(s.Id) && !open.Contains(LinkParser.Identity(s.Link)) && LinkParser.Links(s.Link).Count > 0)
            .Select(s => new LinkSession(s.Link, LinkParser.Kind(s.Link), s.Id))
            .ToList();
        isRestored = true;
        sessions.Replace([.. restored, .. sessions]);
        foreach (var session in restored)
        {
            session.WillStartEngine = MakeRoom;
            session.Prepare(account, workerThreads);
        }
    }

    private static void RemoveLeftovers(HashSet<Guid> kept, HashSet<Guid> locked, List<string> engines, List<string> thumbnails)
    {
        // Engine folders of links that are closed (or of runs before links were kept).
        foreach (var folder in engines)
        {
            if (!Guid.TryParse(Path.GetFileName(folder), out var id) || !kept.Contains(id)) AppPaths.RemoveAll(folder);
        }
        // Thumbnail folders of the same closed links ("link-<id>"), and of password-protected links.
        foreach (var folder in thumbnails)
        {
            string name = Path.GetFileName(folder);
            if (!name.StartsWith("link-", StringComparison.Ordinal)) continue;
            if (!Guid.TryParse(name["link-".Length..], out var id) || !kept.Contains(id) || locked.Contains(id)) AppPaths.RemoveAll(folder);
        }
    }

    private static List<string> Folders(string path)
    {
        try { return Directory.Exists(path) ? [.. Directory.EnumerateDirectories(path)] : []; }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    /// The link shows in the main window.
    public void Select(LinkSession session)
    {
        recent.Remove(session.Id);
        recent.Add(session.Id);
    }

    /// Before a folder link starts its engine: stops the engines of the links selected least
    /// recently, so that at most `EngineLimit` run.
    private void MakeRoom(LinkSession session)
    {
        Select(session);
        var others = sessions.Where(s => s.Engine is not null && s != session).ToList();
        var busy = others.Where(s => s.Engine is { } engine && IsInUse(engine.Id)).Select(s => s.Id).ToHashSet();
        var stopping = EnginesToStop([.. others.Select(s => s.Id)], busy, recent);
        foreach (var other in others) if (stopping.Contains(other.Id)) other.Suspend();
    }

    /// The running engines that stop before one more starts: of the links selected least
    /// recently first. An engine that a window uses (`busy`) keeps running, also above the limit.
    public static HashSet<Guid> EnginesToStop(IReadOnlyList<Guid> running, IReadOnlySet<Guid> busy, IReadOnlyList<Guid> recent)
    {
        if (running.Count < EngineLimit) return [];
        var order = new Dictionary<Guid, int>();
        for (int i = 0; i < recent.Count; i++) order.TryAdd(recent[i], i);
        return running.Where(id => !busy.Contains(id))
            .OrderBy(id => order.GetValueOrDefault(id, -1))
            .Take(running.Count - EngineLimit + 1)
            .ToHashSet();
    }

    /// Opens every MEGA link found in the text (see `LinkSession.Prepare`). Returns the
    /// sessions, also those of links that were open already.
    public List<LinkSession> Open(string text, MegaEngine account, int workerThreads)
    {
        var opened = new List<LinkSession>();
        var added = new List<LinkSession>();
        var open = new Dictionary<string, LinkSession>();
        foreach (var session in sessions) open.TryAdd(LinkParser.Identity(session.Link), session);
        foreach (var (link, kind) in LinkParser.Links(text))
        {
            if (open.TryGetValue(LinkParser.Identity(link), out var existing))
            {
                opened.Add(existing);
                continue;
            }
            var session = new LinkSession(link, kind);
            added.Add(session);
            opened.Add(session);
        }
        if (added.Count > 0) sessions.Replace([.. sessions, .. added]);
        foreach (var session in added)
        {
            session.WillStartEngine = MakeRoom;
            session.Prepare(account, workerThreads);
        }
        return opened;
    }

    /// The `count` largest of the links (a file, or a folder with all its subfolders); 0 keeps
    /// all. One small request for each link: the folder trees do not load. A link with no size
    /// from MEGA (removed, bad key) comes last. `BySize` is false when MEGA gave no size at all:
    /// then the links keep their order.
    public static async Task<(List<string> Links, bool BySize)> Largest(IReadOnlyList<string> links, int count, MegaEngine account)
    {
        if (count <= 0 || links.Count(l => !LinkParser.IsPasswordProtected(l)) <= count) return ([.. links], true);
        var sizes = new Dictionary<string, long>();
        var gate = new Lock();
        var all = Task.WhenAll(links.Distinct().Select(async link =>
        {
            if (await Size(link, account) is not { } size) return;
            lock (gate) sizes[link] = size;
        }));
        // A link with no answer in time counts as one with no size.
        await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(20)));
        Dictionary<string, long> answered;
        lock (gate) answered = new Dictionary<string, long>(sizes);
        return (Pick(links, answered, count), answered.Count > 0);
    }

    /// Largest first; links of the same size keep their order. A password-protected link has no
    /// size before the password: all of them are kept, after the others.
    public static List<string> Pick(IReadOnlyList<string> links, IReadOnlyDictionary<string, long> sizes, int count)
    {
        var ranked = links.Where(l => !LinkParser.IsPasswordProtected(l))
            .Select((link, offset) => (link, offset))
            .OrderByDescending(x => sizes.TryGetValue(x.link, out long size) ? size : -1)
            .ThenBy(x => x.offset)
            .Take(count)
            .Select(x => x.link);
        return [.. ranked, .. links.Where(LinkParser.IsPasswordProtected)];
    }

    private static async Task<long?> Size(string link, MegaEngine account)
    {
        if (LinkParser.IsPasswordProtected(link)) return null;
        try
        {
            switch (LinkParser.Kind(link))
            {
                case LinkKind.File:
                    var request = await account.PublicNode(link);
                    using (var node = request.Payload as NodeRef) return node?.Snapshot().Size;
                default:
                    return ((await account.FolderLinkInfo(link)).Payload as FolderInfo)?.CurrentSize;
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Close(LinkSession session)
    {
        Discard(session);
        sessions.Remove(session);
    }

    public void CloseAll()
    {
        foreach (var session in sessions) Discard(session);
        sessions.Clear();
    }

    /// At quit: the engines stop and keep their caches, and the list stays for the next run.
    /// Ends when the engines are gone.
    public Task Shutdown() => Task.WhenAll(sessions.Select(s => s.Shutdown()).ToList());

    /// The link that shows after `closed` closes: the next one in the list, or the one before it
    /// when it was the last. Null when no link stays open.
    public static Guid? Successor(Guid closed, IReadOnlyList<Guid> before, IReadOnlyList<Guid> after)
    {
        if (after.Count == 0) return null;
        int index = -1;
        for (int i = 0; i < before.Count; i++)
        {
            if (before[i] == closed) { index = i; break; }
        }
        return after[Math.Min(index < 0 ? after.Count : index, after.Count - 1)];
    }

    /// A link that you close. Not at quit: the caches of open links stay for the next run.
    private void Discard(LinkSession session)
    {
        session.Close();
        if (session.Engine is null) session.RemoveCache();
        recent.Remove(session.Id);
    }

    public LinkSession? Session(Guid id) => sessions.FirstOrDefault(s => s.Id == id);

    /// The open file link that a preview window shows (`engineId`: LinkSession.EngineId). A file
    /// link has no engine: its node goes to the account engine.
    public LinkSession? FileLink(string engineId)
        => sessions.FirstOrDefault(s => s.EngineId == engineId && s.Kind == LinkKind.File && s.FileNode is not null);
}
