using ServerUpdateManager.Core.Models;

namespace ServerUpdateManager.Core.Remoting;

/// <summary>Progress reported by a long server operation, shown in the server's row.</summary>
public sealed record OperationProgress(string Message, int? Percent = null);

public sealed record InstallResult(int Requested, int Installed, int NeedReboot, int Failed, int Blocked, bool TimedOut,
    IReadOnlyList<SoftwareUpdateInfo> FinalState);

/// <summary>
/// The multi-step workflows on one server: scan, install all available updates, restart and wait.
/// Built on <see cref="IRemoteServerService"/> so it can be tested without real servers.
/// </summary>
public sealed class ServerOperations
{
    private readonly IRemoteServerService _remote;
    private readonly Func<AppSettings> _settings;
    private readonly TimeProvider _time;

    public ServerOperations(IRemoteServerService remote, Func<AppSettings> settings, TimeProvider? time = null)
    {
        _remote = remote;
        _settings = settings;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>OS info, ConfigMgr updates and reboot reasons in one pass.</summary>
    public async Task<ServerStatus> ScanAsync(string host, CancellationToken ct)
    {
        using var c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false);
        var os = await c.GetOperatingSystemAsync(ct).ConfigureAwait(false);
        var ccm = await c.GetCcmExecStateAsync(ct).ConfigureAwait(false);
        var updates = ccm is null ? [] : await c.GetUpdatesAsync(ct).ConfigureAwait(false);
        var reboot = await c.GetRebootStatusAsync(ct).ConfigureAwait(false);
        return new ServerStatus(c.Transport, os, ccm is not null, updates, reboot);
    }

    public async Task<RebootStatus> GetRebootStatusAsync(string host, CancellationToken ct)
    {
        using var c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false);
        return await c.GetRebootStatusAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Asks the ConfigMgr client to rescan and re-evaluate update deployments.</summary>
    public async Task TriggerUpdateScanAsync(string host, CancellationToken ct)
    {
        using var c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false);
        await c.TriggerScheduleAsync(ClientSchedules.SoftwareUpdatesScan, ct).ConfigureAwait(false);
        await c.TriggerScheduleAsync(ClientSchedules.SoftwareUpdatesDeploymentEvaluation, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Installs every update Software Center offers (required and available), without restarting,
    /// and waits until each one is installed, waiting for a reboot, failed or blocked.
    /// </summary>
    public async Task<InstallResult> InstallAllAsync(string host, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var settings = _settings();
        using var c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false);

        progress?.Report(new("Checking updates"));
        var updates = await c.GetUpdatesAsync(ct).ConfigureAwait(false);
        var toInstall = updates.Where(u => u.EvaluationState.IsInstallable()).ToList();
        var alreadyRunning = updates.Where(u => u.EvaluationState.IsInProgress()).ToList();

        if (toInstall.Count == 0 && alreadyRunning.Count == 0)
        {
            progress?.Report(new("No updates to install", 100));
            return Summarize(0, updates, timedOut: false);
        }

        if (toInstall.Count > 0)
        {
            progress?.Report(new($"Starting installation of {toInstall.Count} updates", 0));
            var rv = await c.InstallUpdatesAsync(toInstall.Select(u => u.UpdateId).ToList(), ct).ConfigureAwait(false);
            if (rv != 0)
                throw new RemoteOperationException($"InstallUpdates returned error 0x{rv:X8}.");
        }

        var tracked = new HashSet<string>(toInstall.Concat(alreadyRunning).Select(u => u.UpdateId), StringComparer.OrdinalIgnoreCase);
        var deadline = _time.GetUtcNow() + TimeSpan.FromMinutes(settings.InstallTimeoutMinutes);
        var poll = TimeSpan.FromSeconds(Math.Max(1, settings.InstallPollSeconds));

        while (true)
        {
            await Task.Delay(poll, _time, ct).ConfigureAwait(false);
            var current = (await c.GetUpdatesAsync(ct).ConfigureAwait(false))
                .Where(u => tracked.Contains(u.UpdateId))
                .ToList();

            // None/Available = the client has not picked the update up yet; Error after the request is final.
            var running = current.Where(u => u.EvaluationState.IsInProgress()
                || u.EvaluationState is UpdateEvaluationState.None or UpdateEvaluationState.Available).ToList();
            var percent = tracked.Count == 0 ? 100 : (int)((tracked.Count - running.Count) * 100.0 / tracked.Count
                + running.Sum(u => u.PercentComplete) / (double)tracked.Count);
            progress?.Report(new(
                running.Count == 0 ? "Installation finished" : $"Installing: {tracked.Count - running.Count}/{tracked.Count} done",
                Math.Clamp(percent, 0, 100)));

            if (running.Count == 0)
                return Summarize(tracked.Count, current, timedOut: false, missingAsInstalled: tracked.Count - current.Count);

            if (_time.GetUtcNow() > deadline)
                return Summarize(tracked.Count, current, timedOut: true, missingAsInstalled: tracked.Count - current.Count);
        }
    }

    private static InstallResult Summarize(int requested, IReadOnlyList<SoftwareUpdateInfo> state, bool timedOut, int missingAsInstalled = 0)
    {
        // An update that disappeared from the ComplianceState = 0 list is compliant, i.e. installed.
        var installed = missingAsInstalled + state.Count(u => u.EvaluationState == UpdateEvaluationState.InstallComplete);
        return new InstallResult(
            requested,
            installed,
            state.Count(u => u.EvaluationState.NeedsReboot()),
            state.Count(u => u.EvaluationState == UpdateEvaluationState.Error),
            state.Count(u => u.EvaluationState.IsBlocked()),
            timedOut,
            state);
    }

    /// <summary>
    /// Restarts the server and waits until it is back: WinRM answers, LastBootUpTime is newer and CcmExec runs.
    /// Returns the new boot time.
    /// </summary>
    public async Task<DateTime> RestartAndWaitAsync(string host, string comment, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var settings = _settings();
        DateTime previousBoot;
        bool hasCcm;
        using (var c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false))
        {
            previousBoot = (await c.GetOperatingSystemAsync(ct).ConfigureAwait(false)).LastBootUpTime;
            hasCcm = await c.GetCcmExecStateAsync(ct).ConfigureAwait(false) is not null;
            progress?.Report(new("Restarting"));
            await c.RestartAsync(comment, ct).ConfigureAwait(false);
        }

        var deadline = _time.GetUtcNow() + TimeSpan.FromMinutes(settings.RebootTimeoutMinutes);
        var started = _time.GetUtcNow();
        while (_time.GetUtcNow() < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(15), _time, ct).ConfigureAwait(false);
            var waited = (int)(_time.GetUtcNow() - started).TotalSeconds;
            try
            {
                using var c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false);
                var boot = (await c.GetOperatingSystemAsync(ct).ConfigureAwait(false)).LastBootUpTime;
                if (boot <= previousBoot)
                {
                    progress?.Report(new($"Waiting for shutdown ({waited} s)"));
                    continue;
                }

                if (hasCcm && !string.Equals(await c.GetCcmExecStateAsync(ct).ConfigureAwait(false), "Running", StringComparison.OrdinalIgnoreCase))
                {
                    progress?.Report(new($"Server is up, waiting for CcmExec ({waited} s)"));
                    continue;
                }

                progress?.Report(new("Online after restart", 100));
                return boot;
            }
            catch (RemoteOperationException)
            {
                progress?.Report(new($"Waiting for the server to come back ({waited} s)"));
            }
        }

        throw new RemoteOperationException($"Server did not come back within {settings.RebootTimeoutMinutes} min after the restart.");
    }
}
