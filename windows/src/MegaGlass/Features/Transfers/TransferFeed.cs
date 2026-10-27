// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;

namespace MegaGlass.Features.Transfers;

/// Collects the transfer callbacks of the engine threads. Each tag keeps only its newest
/// snapshot until the UI drains the feed (at most ~6 times per second).
public sealed class TransferFeed
{
    /// Tombstones cover delayed callbacks without growing for the life of the app.
    private const int RetiredLimit = 2048;

    private readonly Lock gate = new();
    private readonly Dictionary<int, TransferSnapshot> pending = [];
    private readonly List<int> order = [];
    private readonly HashSet<int> retired = [];
    private readonly Queue<int> retirementOrder = new();

    /// Called on the engine thread when the first snapshot arrives after a drain.
    public Action? OnDirty { get; set; }

    /// Keeps the listed transfers (TransferSnapshot.IsListed); the others are not shown.
    public void Record(TransferSnapshot snapshot)
    {
        if (snapshot.IsListed) Enqueue(snapshot);
    }

    public void Enqueue(TransferSnapshot snapshot)
    {
        bool wasEmpty;
        lock (gate)
        {
            if (retired.Contains(snapshot.Tag)) return;
            // An older progress event must not replace the finish that is waiting.
            if (pending.TryGetValue(snapshot.Tag, out var waiting) && waiting.Finished) return;
            wasEmpty = pending.Count == 0;
            if (pending.TryAdd(snapshot.Tag, snapshot)) order.Add(snapshot.Tag);
            else pending[snapshot.Tag] = snapshot;
        }
        if (wasEmpty) OnDirty?.Invoke();
    }

    public List<TransferSnapshot> Drain()
    {
        lock (gate)
        {
            var result = new List<TransferSnapshot>(order.Count);
            foreach (int tag in order)
            {
                if (pending.TryGetValue(tag, out var snapshot)) result.Add(snapshot);
            }
            pending.Clear();
            order.Clear();
            return result;
        }
    }

    public bool IsRetired(int tag)
    {
        lock (gate) return retired.Contains(tag);
    }

    /// The tag leaves the list for good: later callbacks of it are dropped.
    public void Forget(int tag)
    {
        lock (gate)
        {
            if (pending.Remove(tag)) order.Remove(tag);
            if (retired.Add(tag)) retirementOrder.Enqueue(tag);
            if (retirementOrder.Count > RetiredLimit) retired.Remove(retirementOrder.Dequeue());
        }
    }
}
