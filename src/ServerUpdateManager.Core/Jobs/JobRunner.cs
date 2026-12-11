namespace ServerUpdateManager.Core.Jobs;

public enum ExecutionMode
{
    /// <summary>Up to MaxParallel servers at once.</summary>
    Parallel,

    /// <summary>One server after another; the next starts only when the previous one has finished.</summary>
    Sequential,
}

public sealed record JobOptions(ExecutionMode Mode, int MaxParallel, bool StopOnError);

public enum JobItemOutcome
{
    Succeeded,
    Failed,

    /// <summary>Not started because the job was cancelled or stopped after an error.</summary>
    Skipped,

    /// <summary>Started, then cancelled by the user.</summary>
    Canceled,
}

/// <summary>Runs one action over a list of servers in parallel or in sequence.</summary>
public static class JobRunner
{
    public static Task<IReadOnlyDictionary<T, JobItemOutcome>> RunAsync<T>(
        IReadOnlyList<T> items,
        JobOptions options,
        Func<T, CancellationToken, Task> work,
        Action<T, JobItemOutcome, Exception?>? onDone,
        CancellationToken ct) where T : notnull =>
        RunAsync(items, options, work, onDone, _ => ct);

    public static async Task<IReadOnlyDictionary<T, JobItemOutcome>> RunAsync<T>(
        IReadOnlyList<T> items,
        JobOptions options,
        Func<T, CancellationToken, Task> work,
        Action<T, JobItemOutcome, Exception?>? onDone,
        Func<T, CancellationToken> tokenForItem) where T : notnull
    {
        var outcomes = new Dictionary<T, JobItemOutcome>();
        var gate = new object();
        var stop = false;
        var maxParallel = options.Mode == ExecutionMode.Sequential ? 1 : Math.Max(1, options.MaxParallel);
        using var slots = new SemaphoreSlim(maxParallel, maxParallel);

        void Done(T item, JobItemOutcome outcome, Exception? error)
        {
            lock (gate)
            {
                outcomes[item] = outcome;
                if (outcome == JobItemOutcome.Failed && options.StopOnError) stop = true;
            }
            onDone?.Invoke(item, outcome, error);
        }

        async Task RunOne(T item)
        {
            var itemCt = tokenForItem(item);
            try
            {
                await slots.WaitAsync(itemCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Done(item, JobItemOutcome.Skipped, null);
                return;
            }

            try
            {
                bool skip;
                lock (gate) skip = stop || itemCt.IsCancellationRequested;
                if (skip)
                {
                    Done(item, JobItemOutcome.Skipped, null);
                    return;
                }

                try
                {
                    await work(item, itemCt).ConfigureAwait(false);
                    Done(item, JobItemOutcome.Succeeded, null);
                }
                catch (OperationCanceledException) when (itemCt.IsCancellationRequested)
                {
                    Done(item, JobItemOutcome.Canceled, null);
                }
                catch (Exception ex)
                {
                    Done(item, JobItemOutcome.Failed, ex);
                }
            }
            finally
            {
                slots.Release();
            }
        }

        // Tasks are started in list order; the semaphore keeps that order for waiting items.
        await Task.WhenAll(items.Select(RunOne).ToList()).ConfigureAwait(false);
        return outcomes;
    }
}

/// <summary>
/// Tracks per-server locks and cancellation tokens so multiple independent jobs can run concurrently
/// on disjoint sets of servers.
/// </summary>
public sealed class ServerLockManager
{
    private readonly object _lock = new();
    private readonly Dictionary<string, CancellationTokenSource> _active = new(StringComparer.OrdinalIgnoreCase);

    public int LockedCount
    {
        get { lock (_lock) return _active.Count; }
    }

    public bool IsLocked(string host)
    {
        lock (_lock) return _active.ContainsKey(host);
    }

    /// <summary>Atomically locks all hosts that are not currently locked. Returns acquired hosts and their tokens.</summary>
    public Dictionary<string, CancellationToken> TryAcquire(IEnumerable<string> hosts)
    {
        var acquired = new Dictionary<string, CancellationToken>(StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            foreach (var h in hosts)
            {
                if (_active.ContainsKey(h)) continue;
                var cts = new CancellationTokenSource();
                _active[h] = cts;
                acquired[h] = cts.Token;
            }
        }
        return acquired;
    }

    /// <summary>
    /// Releases the lock for a single host only if it is still owned by <paramref name="ownerToken"/>,
    /// and disposes its CancellationTokenSource.
    /// </summary>
    public bool Release(string host, CancellationToken ownerToken)
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            if (!_active.TryGetValue(host, out cts) || cts.Token != ownerToken) return false;
            _active.Remove(host);
        }
        cts.Dispose();
        return true;
    }

    /// <summary>Cancels the specified hosts if they are currently locked. Returns how many were canceled.</summary>
    public int Cancel(IEnumerable<string> hosts)
    {
        List<CancellationTokenSource> toCancel = [];
        lock (_lock)
        {
            foreach (var h in hosts)
            {
                if (_active.TryGetValue(h, out var cts))
                    toCancel.Add(cts);
            }
        }
        foreach (var cts in toCancel)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        return toCancel.Count;
    }

    /// <summary>Cancels all currently locked hosts.</summary>
    public int CancelAll()
    {
        List<CancellationTokenSource> toCancel;
        lock (_lock) toCancel = _active.Values.ToList();
        foreach (var cts in toCancel)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        return toCancel.Count;
    }
}
