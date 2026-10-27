// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;

namespace MegaGlass.Features.Preview;

/// Downloads one file for a preview, with progress. These transfers do not show in the
/// transfer list (they carry the preview app data). Each attempt has its own folder under
/// the preview cache; the folder goes when the window no longer needs the file and the engine
/// no longer writes to it.
public sealed class PreviewDownload : ITransferListener
{
    private readonly TaskCompletionSource<string> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancelToken token = new();
    private readonly Lock gate = new();
    private Action<double>? progress;
    /// The engine has a transfer that can still write to the folder.
    private bool started;
    private bool finished;
    private bool released;
    private bool removed;

    /// Unique to this attempt: a partial file is never taken for a finished preview.
    public string Directory { get; }

    public PreviewDownload(string? root = null)
    {
        Directory = Path.Combine(root ?? AppPaths.Previews, Guid.NewGuid().ToString("N"));
    }

    /// Starts the download with the engine that `node` belongs to (the account engine for an
    /// authorized node of a folder link). `asText` adds ".txt" to the name, for a text file whose
    /// extension Windows takes as another type. `progress` runs on the UI thread. Returns the
    /// path of the decrypted file.
    public Task<string> Run(MegaEngine engine, NodeRef node, string name, bool asText, Action<double> progress)
    {
        lock (gate)
        {
            if (token.IsCancelled || released) return Task.FromCanceled<string>(new CancellationToken(true));
            this.progress = progress;
            started = true;
        }
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            engine.StartDownload(node, Directory, LocalFileSafety.Filename(name) + (asText ? ".txt" : ""),
                                 appData: TransferSnapshot.PreviewTag, startFirst: true, token: token,
                                 collisionCheck: MegaEngine.CollisionCheckAssumeSame,
                                 collisionResolution: MegaEngine.CollisionResolutionNewWithN, listener: this);
        }
        catch (Exception error)
        {
            // No transfer started: nothing writes to the folder.
            lock (gate) started = false;
            result.TrySetException(error);
            RemoveWhenIdle();
        }
        return result.Task;
    }

    /// Stops the download; the folder stays until Release.
    public void Cancel()
    {
        token.Cancel();
        result.TrySetCanceled();
        lock (gate) progress = null;
    }

    /// The window no longer needs the file: stops a running download, and removes the folder
    /// when the engine reports the end of the transfer (at once when none runs).
    public void Release()
    {
        Cancel();
        lock (gate) released = true;
        RemoveWhenIdle();
    }

    public void OnTransferUpdate(TransferSnapshot transfer)
    {
        Action<double>? report;
        lock (gate) report = progress;
        if (report is null || result.Task.IsCompleted || transfer.TotalBytes <= 0) return;
        double value = Math.Clamp((double)transfer.TransferredBytes / transfer.TotalBytes, 0, 1);
        MainThread.Post(() =>
        {
            Action<double>? current;
            lock (gate) current = progress;
            if (current is not null && !result.Task.IsCompleted) current(value);
        });
    }

    public void OnTransferFinish(TransferSnapshot transfer)
    {
        lock (gate)
        {
            progress = null;
            finished = true;
        }
        if (transfer.ErrorCode == MegaError.Ok && transfer.Path is { } path && IsInDirectory(path))
        {
            result.TrySetResult(path);
        }
        else
        {
            string message = transfer.ErrorCode == MegaError.Ok ? "The preview file is missing."
                : transfer.ErrorMessage ?? MegaFailure.Describe(transfer.ErrorCode, "");
            result.TrySetException(new MegaFailure(transfer.ErrorCode, message));
        }
        RemoveWhenIdle();
    }

    private bool IsInDirectory(string path)
    {
        string? parent = Path.GetDirectoryName(Path.GetFullPath(path));
        return parent is not null && string.Equals(parent.TrimEnd('\\'), Path.GetFullPath(Directory).TrimEnd('\\'),
                                                   StringComparison.OrdinalIgnoreCase);
    }

    private void RemoveWhenIdle()
    {
        lock (gate)
        {
            if (removed || !released || (started && !finished)) return;
            removed = true;
        }
        // The SDK reads the token until the transfer ends; it has ended.
        token.Dispose();
        string folder = Directory;
        Task.Run(async () =>
        {
            // An app that still has the file open (a PDF view, an app that it opened in) can
            // hold it for a moment. What stays goes at the next start of MegaGlass.
            for (int attempt = 0; attempt < 4 && System.IO.Directory.Exists(folder); attempt++)
            {
                if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(attempt));
                AppPaths.RemoveAll(folder);
            }
        }).Forget();
    }
}
