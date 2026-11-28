// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.Features.Session;

namespace MegaGlass.Model;

/// `Stopped`: the account reloaded or you logged out, so the run ended with no message.
public sealed record CleanUpMoveResult(int Moved, int Skipped, Exception? Error = null, bool Stopped = false);

public sealed partial class AppModel
{
    /// Moves files to the Rubbish Bin, one at a time. It skips files that are gone or in the
    /// Rubbish Bin already. On an error it stops. It returns the error to the caller (the
    /// Clean Up dialog is open, and an alert of the window waits until it closes).
    /// `progress` gets the number of files done.
    public async Task<CleanUpMoveResult> MoveCleanUpToRubbish(IReadOnlyList<ulong> handles, IProgress<int>? progress = null)
    {
        var generation = Session.Generation;
        int moved = 0, skipped = 0, done = 0;
        try
        {
            if (await Engine.RubbishHandle() is not { } rubbish)
                throw new MegaFailure(MegaError.NoEnt, "The Rubbish Bin is not available.");
            foreach (var handle in handles)
            {
                if (generation != Session.Generation || Session.IsSigningOut || Session.Phase == SessionPhase.SignedOut)
                    throw new OperationCanceledException();
                if (!Session.IsSignedIn) throw new AccountReloading();
                bool movable = await EngineQueue.Run<bool>(() =>
                {
                    using var node = Engine.NodeNow(handle);
                    return node is not null && !Engine.IsInRubbishNow(handle);
                });
                if (movable)
                {
                    await Engine.Move(handle, rubbish);
                    moved++;
                }
                else
                {
                    skipped++;
                }
                progress?.Report(++done);
            }
            return new CleanUpMoveResult(moved, skipped);
        }
        catch (OperationCanceledException)
        {
            return new CleanUpMoveResult(moved, skipped, Stopped: true);
        }
        catch (Exception error)
        {
            return new CleanUpMoveResult(moved, skipped, error);
        }
    }
}
