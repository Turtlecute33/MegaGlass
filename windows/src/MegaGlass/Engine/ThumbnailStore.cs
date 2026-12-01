// SPDX-License-Identifier: GPL-3.0-only
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MegaGlass.Engine;

/// Thumbnails (240 px) and previews (1000 px) that MEGA stores encrypted next to each file.
/// Decrypted JPEG and PNG files stay in a disk cache; requests for the same image share one
/// download. The views keep the decoded images (UI/ImageCache).
/// With the app lock on, the files on disk are sealed, and the views open them with OpenImage.
/// The engine writes each image to a file first: that file is sealed and removed as soon as the
/// engine completes it.
public sealed class ThumbnailStore
{
    private sealed class Generation
    {
        public Guid Id { get; }
        public string Directory { get; }
        private int retired;
        private int writers;

        public Generation(string root, Guid id)
        {
            Id = id;
            Directory = AppPaths.Ensure(Path.Combine(root, id.ToString()));
        }

        public void Enter() => Interlocked.Increment(ref writers);

        public void Leave()
        {
            if (Interlocked.Decrement(ref writers) == 0 && Volatile.Read(ref retired) != 0) Remove();
        }

        /// Old generations stay until their SDK writes finish, then remove themselves.
        public void Retire()
        {
            Volatile.Write(ref retired, 1);
            if (Volatile.Read(ref writers) == 0) Remove();
        }

        private void Remove() => Task.Run(() => AppPaths.RemoveAll(Directory));
    }

    /// One shared download. `Waiters` changes only under `gate`.
    private sealed class Entry(Task<string?> task, CancellationTokenSource cancel)
    {
        public Task<string?> Task { get; } = task;
        public CancellationTokenSource Cancel { get; } = cancel;
        public int Waiters = 1;
    }

    private readonly MegaEngine? engine;
    private readonly Func<ulong, bool, string, CancellationToken, Task>? fetchAttribute;
    private readonly string directory;
    private readonly Vault vault;
    /// The cache folder name: part of the name of each sealed image.
    private readonly string scope;
    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> inflight = [];
    private Generation generation;

    /// `fetchAttribute` replaces the engine download (tests): (handle, preview, path, cancellation).
    public ThumbnailStore(MegaEngine? engine, string directory, Func<ulong, bool, string, CancellationToken, Task>? fetchAttribute = null,
                          Vault? vault = null)
    {
        this.engine = engine;
        this.fetchAttribute = fetchAttribute;
        this.vault = vault ?? Vault.Shared;
        this.directory = AppPaths.Ensure(directory);
        scope = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        string marker = Path.Combine(directory, "generation");
        Guid id = Guid.TryParse(TryRead(marker), out var saved) ? saved : Guid.NewGuid();
        generation = new Generation(directory, id);
        TryWrite(marker, id.ToString());
        // Only one store owns each engine scope. Remove crash leftovers and older generations
        // before any new SDK attribute writer starts.
        foreach (var entry in SafeEntries(directory))
        {
            string name = Path.GetFileName(entry);
            if (name != id.ToString() && name != "generation") AppPaths.RemoveAll(entry);
        }
        // Also the images of the other kind: clear files with the app lock on, sealed files
        // (which cannot open) with it off.
        string stale = this.vault.State == VaultState.Off ? ".sealed" : ".img";
        foreach (var file in SafeEntries(generation.Directory))
        {
            if (file.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) || file.EndsWith(stale, StringComparison.OrdinalIgnoreCase))
                AppPaths.RemoveAll(file);
        }
    }

    /// The extension of the cache files: sealed with the app lock on.
    private string Extension => vault.State == VaultState.Off ? ".img" : ".sealed";

    /// The name binds a sealed image to its place: it does not open as another image.
    private string SealName(string key) => $"thumbnail/{scope}/{key}";

    /// Opens a file of this cache for a decoder. A sealed file opens in memory: no clear copy
    /// goes to the disk.
    public async Task<IRandomAccessStream> OpenImage(string file)
    {
        if (!file.EndsWith(".sealed", StringComparison.OrdinalIgnoreCase))
            return await FileRandomAccessStream.OpenAsync(file, Windows.Storage.FileAccessMode.Read);
        byte[] sealedData = await File.ReadAllBytesAsync(file);
        byte[] data = vault.Open(sealedData, SealName(Path.GetFileNameWithoutExtension(file)));
        return await InMemory(data);
    }

    /// The thumbnail file (open it with OpenImage), or null. `node`: a node that the engine cannot
    /// look up by handle (a file link).
    public Task<string?> Thumbnail(ulong handle, NodeRef? node = null, CancellationToken cancellation = default)
        => Load(handle, node, preview: false, cancellation);

    public Task<string?> Preview(ulong handle, NodeRef? node = null, CancellationToken cancellation = default)
        => Load(handle, node, preview: true, cancellation);

    /// A file of the disk cache that is ready now, with no download.
    public string? CachedThumbnail(ulong handle)
    {
        string file = Path.Combine(generation.Directory, $"t{handle:x}" + Extension);
        return File.Exists(file) ? file : null;
    }

    public void Clear()
    {
        var next = new Generation(directory, Guid.NewGuid());
        TryWrite(Path.Combine(directory, "generation"), next.Id.ToString());
        Generation old;
        List<Entry> stopped;
        lock (gate)
        {
            old = generation;
            generation = next;
            stopped = [.. inflight.Values];
            inflight.Clear();
        }
        foreach (var entry in stopped) entry.Cancel.Cancel();
        old.Retire();
    }

    private async Task<string?> Load(ulong handle, NodeRef? node, bool preview, CancellationToken cancellation)
    {
        string key = (preview ? "p" : "t") + handle.ToString("x");
        Entry entry;
        Generation current;
        string cacheKey;
        lock (gate)
        {
            current = generation;
            cacheKey = current.Id + key;
            if (inflight.TryGetValue(cacheKey, out var running))
            {
                running.Waiters++;
                entry = running;
            }
            else
            {
                var cancel = new CancellationTokenSource();
                current.Enter();
                Entry? created = null;
                var task = Task.Run(async () =>
                {
                    try { return await Fetch(handle, key, node, preview, current, cancel.Token).ConfigureAwait(false); }
                    finally
                    {
                        current.Leave();
                        // A finished download leaves the table before anybody sees its result, so a
                        // retry after a failure starts a new download. (The lock waits until
                        // `created` is set.)
                        lock (gate) { if (inflight.TryGetValue(cacheKey, out var e) && e == created) inflight.Remove(cacheKey); }
                    }
                });
                entry = created = new Entry(task, cancel);
                inflight[cacheKey] = entry;
            }
        }
        // A cell that scrolls away, or an inspector that changes item, stops waiting. When nobody
        // waits, the download stops too, and visible images do not queue behind it.
        int left = 0;
        void Leave(bool cancelled)
        {
            if (Interlocked.Exchange(ref left, 1) != 0) return;
            bool stop;
            lock (gate)
            {
                entry.Waiters--;
                stop = cancelled && entry.Waiters == 0;
                // The download leaves the table with its last waiter: a cell that shows the same
                // image again at once (a list reload, a new icon size) starts a new download.
                // It would join this one, get nothing, and stay without its thumbnail.
                if (stop && inflight.TryGetValue(cacheKey, out var listed) && listed == entry) inflight.Remove(cacheKey);
            }
            if (stop) entry.Cancel.Cancel();
        }
        // The wait first, then the registration: a token calls its newest registration first, so
        // the waiter leaves inside Cancel(), before the wait ends. In the other order the wait
        // ended first, its `using` removed the registration before it ran, and the download
        // was neither stopped nor taken from the table.
        var waiting = entry.Task.WaitAsync(cancellation);
        using var registration = cancellation.Register(() => Leave(cancelled: true));
        string? path;
        try
        {
            path = await waiting.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Leave(cancelled: true);
            return null;
        }
        Leave(cancelled: false);
        lock (gate) return current == generation ? path : null;
    }

    private async Task<string?> Fetch(ulong handle, string key, NodeRef? node, bool preview, Generation current, CancellationToken cancellation)
    {
        // Locked: no image opens, and none is written. (The app starts again to lock, so this is
        // only a short time before the end of the process.)
        var state = vault.State;
        if (state == VaultState.Locked) return null;
        string? sealName = state == VaultState.Off ? null : SealName(key);
        string file = Path.Combine(current.Directory, key + (sealName is null ? ".img" : ".sealed"));
        if (File.Exists(file))
        {
            if (await IsValidCacheFile(file, sealName, preview).ConfigureAwait(false)) return file;
            AppPaths.RemoveAll(file);
        }
        string staging = Path.Combine(current.Directory, Guid.NewGuid().ToString("N") + ".partial");
        try
        {
            if (fetchAttribute is not null)
            {
                await fetchAttribute(handle, preview, staging, cancellation).ConfigureAwait(false);
            }
            else
            {
                if (engine is null) return null;
                NodeRef? owned = null;
                var target = node ?? (owned = await engine.Node(handle).ConfigureAwait(false));
                if (target is null) return null;
                try
                {
                    // Cancelled while the node was read: no request started, so there is nothing
                    // to stop in the engine. Its cancel stops every fetch of the image, also the
                    // one of a newer download.
                    cancellation.ThrowIfCancellationRequested();
                    // The request first, then the registration (a token calls its newest
                    // registration first): the engine cancel goes out inside Cancel(), before a
                    // newer download of the same image can start, and before the end of the
                    // request can remove the registration.
                    var request = engine.GetAttribute(target, preview, staging, cancellation);
                    using var stop = cancellation.Register(() => engine.CancelAttribute(target, preview));
                    await request.ConfigureAwait(false);
                }
                finally
                {
                    owned?.Dispose();
                }
            }
            // Publish a disk-cache entry only after SDK success. A crash or a failed attribute
            // download leaves a staging file that is never used as a cache hit.
            // A stopped download that ended anyway does not publish: a newer download of the same
            // image can read or move that file at the same time.
            cancellation.ThrowIfCancellationRequested();
            if (sealName is not null) return await PublishSealed(staging, file, sealName, preview, current).ConfigureAwait(false);
            File.Move(staging, file, overwrite: true);
        }
        catch (Exception)
        {
            AppPaths.RemoveAll(staging);
            return null;
        }
        if (!await IsValidAttribute(file, preview).ConfigureAwait(false))
        {
            AppPaths.RemoveAll(file);
            return null;
        }
        return file;
    }

    /// App lock on: the file of the engine is read, checked, sealed and removed at once.
    private async Task<string?> PublishSealed(string staging, string file, string sealName, bool preview, Generation current)
    {
        byte[] data;
        try { data = await File.ReadAllBytesAsync(staging).ConfigureAwait(false); }
        finally { AppPaths.RemoveAll(staging); }
        if (!await IsValidAttribute(data, preview).ConfigureAwait(false)) return null;
        // A name of its own: a stopped download of the same image can end at the same time.
        string temporary = Path.Combine(current.Directory, Guid.NewGuid().ToString("N") + ".partial");
        try
        {
            byte[] sealedData = vault.Seal(data, sealName);
            await File.WriteAllBytesAsync(temporary, sealedData).ConfigureAwait(false);
            File.Move(temporary, file, overwrite: true);
            return file;
        }
        finally
        {
            AppPaths.RemoveAll(temporary);
        }
    }

    private async Task<bool> IsValidCacheFile(string file, string? sealName, bool preview)
    {
        if (sealName is null) return await IsValidAttribute(file, preview).ConfigureAwait(false);
        try
        {
            byte[] sealedData = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
            byte[] data = vault.Open(sealedData, sealName);
            return await IsValidAttribute(data, preview).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Changed, sealed with another key, or the image of another file.
            return false;
        }
    }

    /// The uploader of a file sets its thumbnail and preview, so these files can come from
    /// anybody. Only the types that MEGA apps write (JPEG and PNG) are used, and the size is
    /// checked before any view decodes the pixels.
    public static async Task<bool> IsValidAttribute(string file, bool preview)
    {
        try
        {
            using var stream = await FileRandomAccessStream.OpenAsync(file, Windows.Storage.FileAccessMode.Read);
            return await IsValidImage(stream, preview);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// The same check for an image in memory (a sealed cache file).
    public static async Task<bool> IsValidAttribute(byte[] data, bool preview)
    {
        try
        {
            using var stream = await InMemory(data);
            return await IsValidImage(stream, preview);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task<bool> IsValidImage(IRandomAccessStream stream, bool preview)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var codec = decoder.DecoderInformation.CodecId;
        if (codec != BitmapDecoder.JpegDecoderId && codec != BitmapDecoder.PngDecoderId) return false;
        uint width = decoder.PixelWidth, height = decoder.PixelHeight;
        return width > 0 && height > 0 && Math.Max(width, height) <= (preview ? 4096u : 1024u);
    }

    private static async Task<InMemoryRandomAccessStream> InMemory(byte[] data)
    {
        var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(data);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        return stream;
    }

    private static string? TryRead(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; } catch (IOException) { return null; }
    }

    private static void TryWrite(string path, string value)
    {
        try { File.WriteAllText(path, value); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static IEnumerable<string> SafeEntries(string path)
    {
        try { return Directory.EnumerateFileSystemEntries(path).ToList(); } catch (IOException) { return []; }
    }
}
