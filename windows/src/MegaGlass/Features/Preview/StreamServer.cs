// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using MegaGlass.Engine;

namespace MegaGlass.Features.Preview;

/// The local streaming servers of the engines (127.0.0.1 only, and only for links that the
/// engine made). The calls take the engine lock, and a stop waits for open connections: they
/// run in order, on one background thread.
public static class StreamServer
{
    private static readonly BlockingCollection<Action> queue = new();

    static StreamServer()
    {
        var thread = new Thread(() =>
        {
            foreach (var work in queue.GetConsumingEnumerable()) work();
        })
        { IsBackground = true, Name = "megaglass.stream-server" };
        thread.Start();
    }

    /// The local address that streams `node` from `engine`. The server starts when no other
    /// window started it.
    public static Task<Uri?> Link(MegaEngine engine, NodeRef node)
    {
        var source = new TaskCompletionSource<Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Add(() =>
        {
            bool added = false;
            try
            {
                // The window can let the node go while this waits: hold it for the call.
                node.DangerousAddRef(ref added);
                if (engine.IsStopped || (!engine.HttpServerRunningNow && !engine.HttpServerStartNow()))
                {
                    source.SetResult(null);
                    return;
                }
                string? link = engine.HttpServerLinkNow(node);
                source.SetResult(link is not null && Uri.TryCreate(link, UriKind.Absolute, out var url) && url.IsLoopback ? url : null);
            }
            catch (Exception)
            {
                source.TrySetResult(null);
            }
            finally
            {
                if (added) node.DangerousRelease();
            }
        });
        return source.Task;
    }

    /// Stops the servers of these engines, after the calls already in the queue.
    public static void Stop(IEnumerable<MegaEngine> engines)
    {
        var list = engines.Distinct().ToList();
        queue.Add(() =>
        {
            foreach (var engine in list)
            {
                try
                {
                    if (engine.HttpServerRunningNow) engine.HttpServerStopNow();
                }
                catch (Exception error)
                {
                    System.Diagnostics.Debug.WriteLine($"Stream server stop: {error}");
                }
            }
        });
    }
}

/// Reads the first bytes of a local stream, to tell whether it gives data.
internal static class StreamProbe
{
    /// The local server must not go through a proxy of the system.
    private static readonly HttpClient client = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// Asks a stream for its first byte. Null when it comes; else why not.
    public static async Task<string?> Probe(Uri url, CancellationToken cancellation)
        => (await Read(url, 1, cancellation)).Failure;

    /// The first bytes of a stream, or why they do not come.
    public static async Task<(byte[]? Data, string? Failure)> Read(Uri url, int bytes, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, bytes - 1);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            int status = (int)response.StatusCode;
            if (status is < 200 or >= 300) return (null, $"HTTP {status}");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[bytes];
            int read = 0;
            while (read < bytes)
            {
                int count = await stream.ReadAsync(buffer.AsMemory(read), timeout.Token);
                if (count == 0) break;
                read += count;
            }
            return read > 0 ? (buffer[..read], null) : (null, $"HTTP {status}");
        }
        catch (OperationCanceledException)
        {
            return (null, cancellation.IsCancellationRequested ? "stopped" : "no data in 15 s");
        }
        catch (Exception error)
        {
            return (null, error.InnerException?.Message ?? error.Message);
        }
    }
}
