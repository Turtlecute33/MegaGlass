// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace MegaGlass.Engine;

/// SDK error codes (MegaError::ErrorCodes) that the app names.
public static class MegaError
{
    public const int Ok = 0, Internal = -1, Args = -2, Again = -3, RateLimit = -4, Failed = -5, TooMany = -6,
        Range = -7, Expired = -8, NoEnt = -9, Circular = -10, Access = -11, Exist = -12, Incomplete = -13,
        Key = -14, Sid = -15, Blocked = -16, OverQuota = -17, TempUnavail = -18, TooManyConnections = -19,
        Write = -20, Read = -21, AppKey = -22, Ssl = -23, GoingOverQuota = -24, MfaRequired = -26,
        MasterOnly = -27, BusinessPastDue = -28, Paywall = -29;
}

/// An engine error with a message for people.
public sealed class MegaFailure : Exception
{
    public int Code { get; }

    public MegaFailure(int code, string message) : base(message) => Code = code;

    public static MegaFailure FromSdk(int code, string? fallback) => new(code, Describe(code, fallback ?? ""));

    public bool NeedsTwoFactorCode => Code == MegaError.MfaRequired;
    public bool IsBadSession => Code == MegaError.Sid;

    public static MegaFailure Missing(string message = "The item is no longer available. Refresh and try again.")
        => new(MegaError.NoEnt, message);

    public static string Describe(int code, string fallback) => code switch
    {
        MegaError.Args => "The request is not valid.",
        MegaError.Again or MegaError.RateLimit or MegaError.TempUnavail => "The server is busy. Try again in a moment.",
        MegaError.Expired => "This link or item has expired.",
        MegaError.NoEnt => "The item does not exist or the email or password is incorrect.",
        MegaError.Access => "You do not have access to this item.",
        MegaError.Exist => "An item with this name already exists.",
        MegaError.Incomplete => "The account setup is not complete.",
        MegaError.Key => "The decryption key is not correct.",
        MegaError.Sid => "Your session has expired. Log in again.",
        MegaError.Blocked => "This item or account is blocked.",
        MegaError.OverQuota or MegaError.GoingOverQuota => "Your storage or transfer quota is full.",
        MegaError.TooManyConnections or MegaError.TooMany => "Too many connections or requests. Try again later.",
        MegaError.Write => "The file could not be written.",
        MegaError.Read => "The file could not be read.",
        MegaError.MfaRequired => "Enter your two-factor authentication code.",
        MegaError.Failed => "The operation failed.",
        MegaError.BusinessPastDue => "The business account has expired.",
        MegaError.Paywall => "The account is over its storage quota. Free up space or upgrade.",
        _ => string.IsNullOrEmpty(fallback) ? $"Error {code}" : fallback,
    };

    /// The engine could not use its local database and turned the syncs off: they stay off
    /// after the next start. Null: a sync settings problem that stops no sync.
    public static string? FatalErrorMessage(long reason) => reason switch
    {
        // REASON_ERROR_NO_JSCD (5) and REASON_ERROR_REGENERATE_JSCD (6) stop no sync.
        5 or 6 => null,
        // REASON_ERROR_DB_FULL
        3 => "The disk is full. Free some disk space, then quit MegaGlass and open it again. Then resume your syncs and backups in Sync & Backup.",
        _ => "MegaGlass could not read or write its local data. Quit MegaGlass and open it again. Then resume your syncs and backups in Sync & Backup.",
    };
}

/// The engine did not answer in time (only for cancellation-responsive work).
public sealed class RequestTimeout : Exception
{
    public RequestTimeout() : base("The engine did not respond in time. Try again or quit MegaGlass.") { }

    public static async Task<T> Run<T>(TimeSpan duration, Func<CancellationToken, Task<T>> work)
    {
        using var source = new CancellationTokenSource();
        var task = work(source.Token);
        var finished = await Task.WhenAny(task, Task.Delay(duration, source.Token)).ConfigureAwait(false);
        if (finished != task)
        {
            source.Cancel();
            _ = task.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
            throw new RequestTimeout();
        }
        source.Cancel();
        return await task.ConfigureAwait(false);
    }
}

/// A value copy of a finished request. `Payload` is what the caller's extractor read from the
/// request while it was valid (on the SDK thread).
public sealed class RequestResult
{
    public int Type { get; init; }
    public string? Link { get; init; }
    public string? Text { get; init; }
    public string? Name { get; init; }
    public string? Email { get; init; }
    public string? SessionKey { get; init; }
    public long Number { get; init; }
    public bool Flag { get; init; }
    public int ParamType { get; init; }
    public ulong NodeHandle { get; init; }
    public ulong ParentHandle { get; init; }
    public long TotalBytes { get; init; }
    public long TransferredBytes { get; init; }
    public object? Payload { get; init; }

    internal static RequestResult Read(nint request, Func<nint, object?>? extract)
    {
        if (request == 0) return new RequestResult { NodeHandle = Native.InvalidHandle, ParentHandle = Native.InvalidHandle };
        return new RequestResult
        {
            Type = Native.mg_request_type(request),
            Link = Native.Utf8(Native.mg_request_link(request)),
            Text = Native.Utf8(Native.mg_request_text(request)),
            Name = Native.Utf8(Native.mg_request_name(request)),
            Email = Native.Utf8(Native.mg_request_email(request)),
            SessionKey = Native.Utf8(Native.mg_request_session_key(request)),
            Number = Native.mg_request_number(request),
            Flag = Native.mg_request_flag(request) != 0,
            ParamType = Native.mg_request_param_type(request),
            NodeHandle = Native.mg_request_node_handle(request),
            ParentHandle = Native.mg_request_parent_handle(request),
            TotalBytes = Native.mg_request_total_bytes(request),
            TransferredBytes = Native.mg_request_transferred_bytes(request),
            Payload = extract?.Invoke(request),
        };
    }
}

/// Bridges one SDK request to a Task. The SDK calls back exactly once at finish (and maybe
/// with progress before).
internal sealed unsafe class RequestAwaiter
{
    private readonly TaskCompletionSource<RequestResult> source = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int[] accepted;
    private readonly Action<long, long>? progress;
    private readonly Func<nint, object?>? extract;
    /// Show the engine's own text: the sync engine explains its refusals precisely.
    private readonly bool preferText;
    private int finished;

    public RequestAwaiter(int[] accepted, Action<long, long>? progress, Func<nint, object?>? extract, bool preferText = false)
    {
        this.accepted = accepted;
        this.progress = progress;
        this.extract = extract;
        this.preferText = preferText;
    }

    public Task<RequestResult> Task => source.Task;
    public bool IsFinished => Volatile.Read(ref finished) != 0;

    public static nint Callback => (nint)(delegate* unmanaged<nint, nint, int, int, nint, void>)&OnRequest;

    public void Finish(RequestResult result) { if (Interlocked.Exchange(ref finished, 1) == 0) source.TrySetResult(result); }
    public void Fail(Exception error) { if (Interlocked.Exchange(ref finished, 1) == 0) source.TrySetException(error); }

    [UnmanagedCallersOnly]
    private static void OnRequest(nint context, nint request, int done, int error, nint text)
    {
        var handle = GCHandle.FromIntPtr(context);
        if (handle.Target is not RequestAwaiter awaiter) return;
        try
        {
            if (done == 0)
            {
                if (!awaiter.IsFinished && awaiter.progress is { } progress)
                {
                    progress(Native.mg_request_transferred_bytes(request), Native.mg_request_total_bytes(request));
                }
                return;
            }
            handle.Free();
            if (error == MegaError.Ok || Array.IndexOf(awaiter.accepted, error) >= 0)
            {
                awaiter.Finish(RequestResult.Read(request, awaiter.extract));
            }
            else
            {
                string? message = Native.Utf8(text);
                awaiter.Fail(awaiter.preferText && !string.IsNullOrEmpty(message) ? new MegaFailure(error, message)
                                                                                  : MegaFailure.FromSdk(error, message));
            }
        }
        catch (Exception exception)
        {
            awaiter.Fail(exception);
        }
    }
}

/// Runs blocking engine calls (they take the engine lock) away from the UI thread and away
/// from the thread pool, on a few dedicated threads.
public static class EngineQueue
{
    private static readonly BlockingCollection<Action> work = new();

    static EngineQueue()
    {
        int count = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
        for (int i = 0; i < count; i++)
        {
            var thread = new Thread(() =>
            {
                foreach (var item in work.GetConsumingEnumerable()) item();
            })
            { IsBackground = true, Name = "megaglass.engine-reads", Priority = ThreadPriority.AboveNormal };
            thread.Start();
        }
    }

    public static Task<T> Run<T>(Func<T> function)
    {
        var source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        work.Add(() =>
        {
            try { source.SetResult(function()); }
            catch (Exception error) { source.SetException(error); }
        });
        return source.Task;
    }

    public static Task Run(Action action) => Run(() => { action(); return true; });
}

/// The UI thread of the app.
public static class MainThread
{
    private static DispatcherQueue? queue;

    public static void Initialize(DispatcherQueue dispatcher) => queue = dispatcher;

    public static DispatcherQueue Queue => queue ?? throw new InvalidOperationException("The UI dispatcher is not ready.");

    public static bool HasThreadAccess => queue?.HasThreadAccess ?? false;

    /// Runs `action` on the UI thread, later (also when called from it).
    public static void Post(Action action)
    {
        if (queue is null) { action(); return; }
        queue.TryEnqueue(DispatcherQueuePriority.Normal, () => action());
    }

    /// Runs `action` on the UI thread and waits for it.
    public static Task RunAsync(Action action)
    {
        if (HasThreadAccess || queue is null) { action(); return Task.CompletedTask; }
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.TryEnqueue(() =>
        {
            try { action(); source.SetResult(); }
            catch (Exception error) { source.SetException(error); }
        });
        return source.Task;
    }
}

/// Keeps a value with a key; the newest entry wins and old entries go first beyond `limit`.
internal sealed class BoundedSet<T>(int limit) where T : notnull
{
    private readonly HashSet<T> items = [];
    private readonly Queue<T> order = new();

    public bool Contains(T item) => items.Contains(item);

    public void Add(T item)
    {
        if (!items.Add(item)) return;
        order.Enqueue(item);
        while (order.Count > limit) items.Remove(order.Dequeue());
    }
}

internal static class TaskExtensions
{
    /// Observes a task that nobody awaits, so its exception is not lost as unobserved.
    public static void Forget(this Task task, [CallerMemberName] string caller = "")
    {
        task.ContinueWith(t => System.Diagnostics.Debug.WriteLine($"{caller}: {t.Exception}"),
                          TaskContinuationOptions.OnlyOnFaulted);
    }
}
