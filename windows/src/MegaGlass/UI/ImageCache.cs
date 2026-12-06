// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace MegaGlass.UI;

/// Decoded thumbnails for the views, on the UI thread. The least recently used images go first
/// when the decoded pixels pass the budget; the thumbnail files stay in the disk cache of the
/// ThumbnailStore. Loads of the same image share one decode.
public static class ImageCache
{
    /// `Scope`: the ThumbnailStore (each engine has its own handles). `Width`: the decoded width
    /// in pixels.
    private readonly record struct Key(object Scope, ulong Handle, int Width);

    private sealed record Entry(Key Key, ImageSource Image, long Cost);

    /// About 400 grid thumbnails, or several thousand list icons.
    private const long Budget = 96L * 1024 * 1024;

    private static readonly Dictionary<Key, LinkedListNode<Entry>> entries = [];
    private static readonly LinkedList<Entry> order = new();
    private static readonly Dictionary<Key, Task<ImageSource?>> loading = [];
    private static long used;
    private static int generation;

    /// An image decoded before, or null. UI thread.
    public static ImageSource? Get(object scope, ulong handle, int width)
    {
        if (!entries.TryGetValue(new Key(scope, handle, width), out var node)) return null;
        order.Remove(node);
        order.AddFirst(node);
        return node.Value.Image;
    }

    /// Decodes the image file at `path` of `store` to `width` pixels (the height follows), and
    /// keeps it. Null when the file is not an image. A cancelled caller stops waiting; the decode
    /// goes on for the others. UI thread.
    public static async Task<ImageSource?> Load(ThumbnailStore store, ulong handle, int width, string path,
                                                CancellationToken cancellation = default)
    {
        var key = new Key(store, handle, width);
        if (Get(store, handle, width) is { } cached) return cached;
        if (!loading.TryGetValue(key, out var task))
        {
            task = Decode(key, store, path);
            // A decode that failed at once has already left the table.
            if (!task.IsCompleted) loading[key] = task;
        }
        try
        {
            return await task.WaitAsync(cancellation);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// Decodes an image file of `store` once, without keeping it (the large preview of the details
    /// pane). With the app lock on, the store opens the sealed file in memory.
    public static async Task<ImageSource?> DecodeOnce(ThumbnailStore store, string path, int width)
    {
        try
        {
            var bitmap = new BitmapImage { DecodePixelWidth = Math.Max(0, width) };
            using IRandomAccessStream stream = await store.OpenImage(path);
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// Forgets every image (after the thumbnail cache is cleared).
    public static void Clear()
    {
        generation++;
        entries.Clear();
        order.Clear();
        loading.Clear();
        used = 0;
    }

    private static async Task<ImageSource?> Decode(Key key, ThumbnailStore store, string path)
    {
        int started = generation;
        try
        {
            var image = await DecodeOnce(store, path, key.Width);
            if (image is not null && started == generation) Add(key, image);
            return image;
        }
        finally
        {
            if (started == generation) loading.Remove(key);
        }
    }

    private static void Add(Key key, ImageSource image)
    {
        if (entries.TryGetValue(key, out var existing))
        {
            order.Remove(existing);
            used -= existing.Value.Cost;
        }
        long cost = (long)key.Width * key.Width * 4;
        var node = order.AddFirst(new Entry(key, image, cost));
        entries[key] = node;
        used += cost;
        while (used > Budget && order.Last is { } last && last != node)
        {
            order.RemoveLast();
            entries.Remove(last.Value.Key);
            used -= last.Value.Cost;
        }
    }
}
