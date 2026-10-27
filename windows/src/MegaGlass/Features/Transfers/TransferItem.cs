// SPDX-License-Identifier: GPL-3.0-only
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.Engine;

namespace MegaGlass.Features.Transfers;

/// One transfer in the list. The center updates it on the UI thread from the merged engine
/// callbacks; the computed properties notify with the values they read.
public sealed partial class TransferItem : ObservableObject
{
    public int Id { get; }
    public bool IsDownload { get; }
    public bool IsFolder { get; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Kind))]
    public partial string Name { get; private set; }

    [ObservableProperty] public partial string? Path { get; private set; }
    [ObservableProperty] public partial string? ParentPath { get; private set; }
    [ObservableProperty] public partial ulong NodeHandle { get; private set; }
    [ObservableProperty] public partial ulong ParentHandle { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Progress), nameof(StatusText), nameof(SizeText))]
    public partial long TotalBytes { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Progress), nameof(StatusText), nameof(SizeText))]
    public partial long TransferredBytes { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    public partial long Speed { get; private set; }

    /// MegaTransfer::STATE_* (TransferState).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFinished), nameof(IsActive), nameof(IsPaused), nameof(IsFailed), nameof(ShowsProgress),
                              nameof(CanPause), nameof(CanCancel), nameof(CanRetry), nameof(CanReveal), nameof(CanShowInMega),
                              nameof(StatusText), nameof(SizeText))]
    public partial int State { get; private set; } = TransferState.Queued;

    /// MegaTransfer::STAGE_* of a folder transfer.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    public partial int Stage { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFinished), nameof(IsActive), nameof(ShowsProgress), nameof(CanPause), nameof(CanCancel),
                              nameof(CanRetry), nameof(CanReveal), nameof(CanShowInMega), nameof(SizeText))]
    public partial DateTimeOffset? FinishedAt { get; private set; }

    public TransferItem(TransferSnapshot snapshot)
    {
        Id = snapshot.Tag;
        IsDownload = snapshot.IsDownload;
        IsFolder = snapshot.IsFolder;
        Name = snapshot.Name ?? "Item";
        NodeHandle = snapshot.NodeHandle;
        ParentHandle = snapshot.ParentHandle;
        Update(snapshot);
    }

    public void Update(TransferSnapshot snapshot)
    {
        // A callback thread may deliver an older progress event after the finish.
        if (FinishedAt is not null) return;
        if (snapshot.Name is { } name) Name = name;
        Path = snapshot.Path;
        ParentPath = snapshot.ParentPath;
        if (snapshot.NodeHandle != Native.InvalidHandle) NodeHandle = snapshot.NodeHandle;
        TotalBytes = snapshot.TotalBytes;
        TransferredBytes = snapshot.TransferredBytes;
        Speed = snapshot.Speed;
        State = snapshot.State;
        Stage = snapshot.Stage;
        ErrorMessage = snapshot.ErrorMessage;
        if (snapshot.Finished) FinishedAt = DateTimeOffset.Now;
    }

    public double Progress => TotalBytes > 0 ? Math.Clamp((double)TransferredBytes / TotalBytes, 0, 1) : 0;

    public bool IsFinished => FinishedAt is not null || State is TransferState.Complete or TransferState.Cancelled or TransferState.Failed;

    public bool IsActive => !IsFinished && State != TransferState.Paused;

    public bool IsPaused => State == TransferState.Paused;
    public bool IsFailed => State == TransferState.Failed;
    public bool ShowsProgress => !IsFinished;
    /// The engine pauses and moves only file transfers: a folder has Cancel and Pause all.
    public bool CanPause => !IsFinished && !IsFolder;
    public bool CanCancel => !IsFinished;
    public bool CanRetry => IsFinished && State == TransferState.Failed;
    public bool CanReveal => IsFinished && IsDownload && State == TransferState.Complete;
    public bool CanShowInMega => IsFinished && !IsDownload && State == TransferState.Complete;

    public FileKind Kind => IsFolder ? FileKind.Folder : FileKinds.Of(System.IO.Path.GetExtension(Name).TrimStart('.').ToLowerInvariant());

    public string SizeText => IsFinished ? Format.Bytes(TotalBytes) : $"{Format.Bytes(TransferredBytes)} of {Format.Bytes(TotalBytes)}";

    public string StatusText
    {
        get
        {
            if (ErrorMessage is { } failure && State == TransferState.Failed) return failure;
            switch (State)
            {
                case TransferState.Complete: return IsDownload ? "Downloaded" : "Uploaded";
                case TransferState.Cancelled: return "Cancelled";
                case TransferState.Failed: return "Failed";
                case TransferState.Paused: return "Paused";
                case TransferState.Retrying: return ErrorMessage is { } reason ? $"Retrying: {reason}" : "Retrying";
                case TransferState.Queued: return "Waiting";
                case TransferState.Completing: return "Finishing";
            }
            switch (Stage)
            {
                case TransferState.StageScan: return "Scanning";
                case TransferState.StageCreateTree: return "Creating folders";
            }
            double remaining = Speed > 0 ? (double)(TotalBytes - TransferredBytes) / Speed : double.NaN;
            return $"{Format.Speed(Speed)} · {Format.Duration(remaining)} left";
        }
    }
}
