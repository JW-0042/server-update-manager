using ServerUpdateManager.Core.Models;
using ServerUpdateManager.Core.Remoting;

namespace ServerUpdateManager.Tests;

/// <summary>A clock where every delay completes at once and moves time forward by the delay.</summary>
internal sealed class InstantTimeProvider : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    private readonly object _lock = new();

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock) return _now;
    }

    public void Advance(TimeSpan by)
    {
        lock (_lock) _now += by;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime != Timeout.InfiniteTimeSpan)
        {
            Advance(dueTime);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
        }
        return new NoopTimer();
    }

    private sealed class NoopTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Scripted server: each GetUpdatesAsync call returns the next snapshot (the last one repeats).</summary>
internal sealed class FakeServer : IRemoteServerService, IServerConnection
{
    public Queue<IReadOnlyList<SoftwareUpdateInfo>> UpdateSnapshots { get; } = new();
    private IReadOnlyList<SoftwareUpdateInfo> _last = [];

    public HashSet<string> ConfirmedIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Task<IReadOnlySet<string>> GetInstalledUpdateIdsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<string>>(ConfirmedIds);

    public List<IReadOnlyCollection<string>> InstallCalls { get; } = new();
    public uint InstallReturnValue { get; set; }
    public string? CcmExecState { get; set; } = "Running";
    public string? IisState { get; set; }
    public bool IisQueried { get; private set; }
    public RebootStatus Reboot { get; set; } = RebootStatus.NotPending;
    public IReadOnlyList<InstalledUpdateInfo> InstalledUpdates { get; set; } = [];
    public Dictionary<string, string> UpdateTitlesByKb { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int? OsUbr { get; set; }
    public DateTime? ServerLocalTime { get; set; }
    public string? ServerTimeZone { get; set; }
    public string? DotNetSystemWebVersion { get; set; }
    public Queue<DateTime> BootTimes { get; } = new();
    private DateTime _lastBoot = new(2026, 12, 1);
    public int FailConnectTimes { get; set; }
    public int FailGetUpdatesTimes { get; set; }
    public int FailTriggerScheduleTimes { get; set; }
    public List<string> TriggeredSchedules { get; } = new();
    public int ConnectCount { get; private set; }
    public bool Restarted { get; private set; }

    public string Host => "srv01.corp.test";
    public WinRmTransport Transport => WinRmTransport.Https;

    public Task<IServerConnection> ConnectAsync(string host, CancellationToken ct)
    {
        ConnectCount++;
        if (FailConnectTimes > 0)
        {
            FailConnectTimes--;
            throw new RemoteOperationException("unreachable");
        }
        return Task.FromResult<IServerConnection>(this);
    }

    public Task<OperatingSystemInfo> GetOperatingSystemAsync(CancellationToken ct)
    {
        if (BootTimes.Count > 0) _lastBoot = BootTimes.Dequeue();
        return Task.FromResult(new OperatingSystemInfo("Windows Server 2022", "10.0.20348", _lastBoot, OsUbr, ServerLocalTime, ServerTimeZone));
    }

    public Task<string?> GetDotNetSystemWebVersionAsync(CancellationToken ct) =>
        Task.FromResult(DotNetSystemWebVersion);

    public Task<string?> GetCcmExecStateAsync(CancellationToken ct) => Task.FromResult(CcmExecState);

    public Task<string?> GetIisStateAsync(CancellationToken ct)
    {
        IisQueried = true;
        return Task.FromResult(IisState);
    }

    public Task<IReadOnlyList<SoftwareUpdateInfo>> GetUpdatesAsync(CancellationToken ct)
    {
        if (FailGetUpdatesTimes > 0)
        {
            FailGetUpdatesTimes--;
            throw new RemoteOperationException("transient drop");
        }
        if (UpdateSnapshots.Count > 0) _last = UpdateSnapshots.Dequeue();
        return Task.FromResult(_last);
    }

    public Task<IReadOnlyList<InstalledUpdateInfo>> GetRecentInstalledUpdatesAsync(int count, CancellationToken ct)
    {
        var ordered = InstalledUpdates.OrderByDescending(u => u.InstalledOn ?? DateTime.MinValue);
        return Task.FromResult<IReadOnlyList<InstalledUpdateInfo>>(
            (count > 0 ? ordered.Take(count) : ordered).ToList());
    }

    public Task<IReadOnlyDictionary<string, string>> GetUpdateTitlesByKbAsync(IReadOnlyList<InstalledUpdateInfo> hotFixes, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(UpdateTitlesByKb);

    public Task<uint> InstallUpdatesAsync(IReadOnlyCollection<string> updateIds, CancellationToken ct)
    {
        InstallCalls.Add(updateIds);
        return Task.FromResult(InstallReturnValue);
    }

    public Task<RebootStatus> GetRebootStatusAsync(CancellationToken ct) => Task.FromResult(Reboot);

    public Task RestartAsync(string comment, CancellationToken ct)
    {
        Restarted = true;
        return Task.CompletedTask;
    }

    public Task TriggerScheduleAsync(string scheduleId, CancellationToken ct)
    {
        if (FailTriggerScheduleTimes > 0)
        {
            FailTriggerScheduleTimes--;
            throw new RemoteOperationException("SCCM service starting");
        }
        TriggeredSchedules.Add(scheduleId);
        return Task.CompletedTask;
    }

    public void Dispose() { }

    public static SoftwareUpdateInfo Update(string id, UpdateEvaluationState state, uint percent = 0) =>
        new(id, id.TrimStart('K', 'B'), $"Update {id}", state, percent, state == UpdateEvaluationState.Error ? 0x80070005u : 0, null);
}
