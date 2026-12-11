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
    public static async Task<IReadOnlyDictionary<T, JobItemOutcome>> RunAsync<T>(
        IReadOnlyList<T> items,
        JobOptions options,
        Func<T, CancellationToken, Task> work,
        Action<T, JobItemOutcome, Exception?>? onDone,
        CancellationToken ct) where T : notnull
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
            try
            {
                await slots.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Done(item, JobItemOutcome.Skipped, null);
                return;
            }

            try
            {
                bool skip;
                lock (gate) skip = stop || ct.IsCancellationRequested;
                if (skip)
                {
                    Done(item, JobItemOutcome.Skipped, null);
                    return;
                }

                try
                {
                    await work(item, ct).ConfigureAwait(false);
                    Done(item, JobItemOutcome.Succeeded, null);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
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
