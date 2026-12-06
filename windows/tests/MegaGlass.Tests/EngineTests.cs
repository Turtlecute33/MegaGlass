// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Xunit;

namespace MegaGlass.Tests;

/// Creates and removes a folder for one test.
internal sealed class TempFolder : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "megaglass-tests-" + Guid.NewGuid().ToString("N"));

    public TempFolder() => Directory.CreateDirectory(Path);

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

internal static class Eventually
{
    public static async Task<bool> True(Func<bool> condition, int milliseconds = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }
}

internal static class Images
{
    /// An encoded image of one colour, as the attribute files of MEGA apps (or of anybody else).
    public static async Task<byte[]> Encode(Guid encoder, int width = 1, int height = 1)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4) { pixels[i + 2] = 255; pixels[i + 3] = 255; }
        using var stream = new InMemoryRandomAccessStream();
        var writer = await BitmapEncoder.CreateAsync(encoder, stream);
        writer.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)width, (uint)height, 96, 96, pixels);
        await writer.FlushAsync();
        var bytes = new byte[stream.Size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        reader.ReadBytes(bytes);
        return bytes;
    }

    public static Task<byte[]> Png(int width = 1, int height = 1) => Encode(BitmapEncoder.PngEncoderId, width, height);
}

/// Writes attribute files as the engine would: partial content first, then the image.
internal sealed class AttributeWriter(byte[] image, TaskCompletionSource? gate = null, int failures = 0)
{
    private readonly Lock gateLock = new();
    private int failuresRemaining = failures;
    public List<string> Paths { get; } = [];

    public int Count { get { lock (gateLock) return Paths.Count; } }

    public async Task Write(string path, CancellationToken cancellation)
    {
        lock (gateLock) Paths.Add(path);
        await File.WriteAllTextAsync(path, "partial fixture", cancellation);
        if (gate is not null) await gate.Task;
        if (Interlocked.Decrement(ref failuresRemaining) >= 0) throw new MegaFailure(MegaError.Again, "Interrupted fixture");
        await File.WriteAllBytesAsync(path, image, CancellationToken.None);
    }
}

public class ThumbnailTests
{
    [Fact]
    public async Task ClearingCacheDuringAttributeWriteRejectsLateImage()
    {
        using var root = new TempFolder();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new AttributeWriter(await Images.Png(), gate);
        var store = new ThumbnailStore(null, root.File("isolated-cache"), (_, _, path, cancel) => writer.Write(path, cancel));
        var read = store.Thumbnail(42);
        Assert.True(await Eventually.True(() => writer.Count == 1));
        string path = writer.Paths[0];
        Assert.True(File.Exists(path));
        store.Clear();
        // Clearing cannot remove a folder while the SDK still owns a writer.
        Assert.True(File.Exists(path));
        gate.SetResult();
        Assert.Null(await read);
        Assert.Null(store.CachedThumbnail(42));
        Assert.True(await Eventually.True(() => !Directory.Exists(Path.GetDirectoryName(path))));
    }

    [Fact]
    public async Task InterruptedAttributeDoesNotPoisonRetry()
    {
        using var root = new TempFolder();
        var writer = new AttributeWriter(await Images.Png(), failures: 1);
        var store = new ThumbnailStore(null, root.File("isolated-cache"), (_, _, path, cancel) => writer.Write(path, cancel));
        Assert.Null(await store.Thumbnail(42));
        Assert.NotNull(await store.Thumbnail(42));
        Assert.Equal(2, writer.Count);
        Assert.NotNull(store.CachedThumbnail(42));
        // Staging files never stay: only the published cache file does.
        foreach (var staging in writer.Paths) Assert.False(File.Exists(staging));
    }

    /// A cell that is shown again at once (a list reload, a new icon size) cancels its request
    /// and asks again: the new request gets the image, not the end of the cancelled download.
    [Fact]
    public async Task RequestAfterCancelledRequestStartsNewDownload()
    {
        using var root = new TempFolder();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new AttributeWriter(await Images.Png(), gate);
        var store = new ThumbnailStore(null, root.File("isolated-cache"), (_, _, path, cancel) => writer.Write(path, cancel));
        using var cancel = new CancellationTokenSource();
        var first = store.Thumbnail(42, cancellation: cancel.Token);
        Assert.True(await Eventually.True(() => writer.Count == 1));
        cancel.Cancel();
        var second = store.Thumbnail(42);
        Assert.Null(await first);
        Assert.True(await Eventually.True(() => writer.Count == 2));
        gate.SetResult();
        Assert.NotNull(await second);
        Assert.NotNull(store.CachedThumbnail(42));
    }

    [Fact]
    public async Task CommittedDiskCacheSurvivesStoreRecreation()
    {
        using var root = new TempFolder();
        var writer = new AttributeWriter(await Images.Png());
        string cache = root.File("isolated-cache");
        var store = new ThumbnailStore(null, cache, (_, _, path, cancel) => writer.Write(path, cancel));
        Assert.NotNull(await store.Thumbnail(42));
        var restored = new ThumbnailStore(null, cache, (_, _, path, cancel) => writer.Write(path, cancel));
        Assert.NotNull(await restored.Thumbnail(42));
        Assert.Equal(1, writer.Count);
    }

    [Fact]
    public async Task AttributesDecodeOnlyMegaTypesWithinSize()
    {
        using var root = new TempFolder();
        async Task<string> FileWith(byte[] data)
        {
            // The cache names every attribute the same way: the content decides the type.
            string path = root.File(Guid.NewGuid().ToString("N") + ".img");
            await File.WriteAllBytesAsync(path, data);
            return path;
        }
        foreach (var encoder in new[] { BitmapEncoder.JpegEncoderId, BitmapEncoder.PngEncoderId })
        {
            string path = await FileWith(await Images.Encode(encoder));
            Assert.True(await ThumbnailStore.IsValidAttribute(path, preview: false));
            Assert.True(await ThumbnailStore.IsValidAttribute(path, preview: true));
        }
        foreach (var encoder in new[] { BitmapEncoder.TiffEncoderId, BitmapEncoder.GifEncoderId, BitmapEncoder.BmpEncoderId })
        {
            string path = await FileWith(await Images.Encode(encoder));
            Assert.False(await ThumbnailStore.IsValidAttribute(path, preview: false));
            Assert.False(await ThumbnailStore.IsValidAttribute(path, preview: true));
        }
        string wide = await FileWith(await Images.Png(width: 2000));
        Assert.False(await ThumbnailStore.IsValidAttribute(wide, preview: false));
        Assert.True(await ThumbnailStore.IsValidAttribute(wide, preview: true));
        string huge = await FileWith(await Images.Png(width: 1, height: 5000));
        Assert.False(await ThumbnailStore.IsValidAttribute(huge, preview: true));
        Assert.False(await ThumbnailStore.IsValidAttribute(await FileWith("not an image"u8.ToArray()), preview: false));
    }

    [Fact]
    public async Task OtherImageTypeIsNotShownOrCached()
    {
        using var root = new TempFolder();
        var writer = new AttributeWriter(await Images.Encode(BitmapEncoder.TiffEncoderId));
        var store = new ThumbnailStore(null, root.File("isolated-cache"), (_, _, path, cancel) => writer.Write(path, cancel));
        Assert.Null(await store.Thumbnail(42));
        Assert.Null(store.CachedThumbnail(42));
        Assert.Null(await store.Thumbnail(42));
        Assert.Equal(2, writer.Count);
    }

    [Fact]
    [Trait("Category", "Engine")]
    public void EveryTypeWithUploadedPicturesShowsThem()
    {
        var extensions = Diagnostics.ThumbnailExtensions;
        Assert.Contains("jpg", extensions);
        Assert.Contains("mov", extensions);
        foreach (var ext in extensions) Assert.True(FileKinds.Of(ext).HasPictures(), ext);
    }
}

[Trait("Category", "Engine")]
public class EngineBoundaryTests
{
    private static MegaEngine MakeEngine(TempFolder root, MegaEngine.EngineKind kind = MegaEngine.EngineKind.FolderLink)
        => new(kind, "test-" + Guid.NewGuid().ToString("N"), AppPaths.Ensure(root.File("engine")), 1, root.File("thumbnails"));

    [Fact]
    public async Task EngineShutdownAndDestroyAreRepeatable()
    {
        for (int i = 0; i < 3; i++)
        {
            using var root = new TempFolder();
            var engine = MakeEngine(root, MegaEngine.EngineKind.Account);
            engine.ResetEvents();
            engine.Shutdown();
            engine.Shutdown();
            await engine.Destroy();
            await engine.Destroy();
            Assert.Equal(0, engine.Handle);
            // Calls after Destroy fail plainly, without touching freed memory.
            await Assert.ThrowsAsync<MegaFailure>(() => engine.FetchNodes());
            Assert.Null(await engine.Item(1));
        }
    }

    [Fact]
    public async Task DestroyWaitsForCallsOnOtherThreads()
    {
        using var root = new TempFolder();
        var engine = MakeEngine(root);
        using var stop = new CancellationTokenSource();
        // Calls on plain threads, as the UI thread makes them: none may use the deleted engine.
        var callers = Enumerable.Range(0, 4).Select(i => Task.Factory.StartNew(() =>
        {
            int calls = 0;
            while (!stop.IsCancellationRequested)
            {
                _ = engine.RootHandleNow;
                _ = engine.IsLoggedInNow;
                _ = engine.TransfersNow();
                engine.CancelTransfer(1);
                calls++;
            }
            return calls;
        }, TaskCreationOptions.LongRunning)).ToArray();
        await Task.Delay(100);
        await engine.Destroy();
        await Task.Delay(100);
        stop.Cancel();
        int[] counts = await Task.WhenAll(callers);
        Assert.All(counts, count => Assert.True(count > 0));
        Assert.Equal(0, engine.Handle);
        Assert.False(engine.IsLoggedInNow);
    }

    [Fact]
    public async Task StallReadGivesAListOrNullWhenItFails()
    {
        using var root = new TempFolder();
        var engine = MakeEngine(root, MegaEngine.EngineKind.Account);
        try
        {
            // An engine with no syncs reads an empty list.
            var list = await engine.FetchStalls().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.NotNull(list);
            Assert.Empty(list);
        }
        finally { await engine.Destroy(); }
        // After Destroy the read fails: it is not an empty list.
        Assert.Null(await engine.FetchStalls());
    }

    [Fact]
    public async Task FailedRequestPropagatesSdkError()
    {
        using var root = new TempFolder();
        var engine = MakeEngine(root);
        try
        {
            var failure = await Assert.ThrowsAsync<MegaFailure>(() => engine.PublicNode("not a MEGA link"));
            Assert.NotEqual(MegaError.Ok, failure.Code);
            Assert.False(string.IsNullOrEmpty(failure.Message));
        }
        finally { await engine.Destroy(); }
    }

    [Fact]
    public async Task StartErrorsNeverWaitForACallback()
    {
        using var root = new TempFolder();
        var engine = MakeEngine(root);
        try
        {
            // A node that does not exist: the native call refuses it at once.
            var missing = await Assert.ThrowsAsync<MegaFailure>(() => engine.Rename(12345, "name"));
            Assert.Equal(MegaError.NoEnt, missing.Code);
            // A start that throws leaves no waiting request.
            await Assert.ThrowsAsync<InvalidOperationException>(() => engine.Request((_, _, _) => throw new InvalidOperationException()));
            // Cancelled before the start: the SDK gets nothing.
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            bool started = false;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                engine.Request((_, _, _) => { started = true; return 0; }, cancellation: cancel.Token));
            Assert.False(started);
        }
        finally { await engine.Destroy(); }
    }

    [Fact]
    public async Task AcceptedErrorCodesCountAsSuccess()
    {
        using var root = new TempFolder();
        var engine = MakeEngine(root);
        try
        {
            // A local logout of an engine with no session finishes with ESID, which logout accepts.
            await engine.LocalLogout();
        }
        finally { await engine.Destroy(); }
    }

    [Fact]
    public async Task ReadsOfAnEmptyEngineAreEmpty()
    {
        using var root = new TempFolder();
        var engine = MakeEngine(root);
        try
        {
            Assert.Null(await engine.Item(42));
            Assert.Null(await engine.RootHandle());
            Assert.Null(await EngineQueue.Run(() => engine.ChildrenNow(42, 1)));
            Assert.Empty(await EngineQueue.Run(() => engine.SearchNow("x", null, 1, null)));
            Assert.Empty(await EngineQueue.Run(() => engine.TransfersNow()));
            Assert.Empty(await EngineQueue.Run(() => engine.SyncsNow()));
            Assert.False(engine.IsLoggedInNow);
        }
        finally { await engine.Destroy(); }
    }
}
