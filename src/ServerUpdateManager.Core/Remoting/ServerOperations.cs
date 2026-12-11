using ServerUpdateManager.Core.Models;

namespace ServerUpdateManager.Core.Remoting;

/// <summary>Progress reported by a long server operation, shown in the server's row.</summary>
public sealed record OperationProgress(string Message, int? Percent = null);

public sealed record RebootCheckResult(WinRmTransport Transport, RebootStatus Reboot);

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
        var settings = _settings();
        using var c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false);
        var os = await c.GetOperatingSystemAsync(ct).ConfigureAwait(false);
        var ccm = await c.GetCcmExecStateAsync(ct).ConfigureAwait(false);
        var updates = ccm is null ? [] : await c.GetUpdatesAsync(ct).ConfigureAwait(false);
        var reboot = await c.GetRebootStatusAsync(ct).ConfigureAwait(false);
        var checkAnyCve = settings.CheckIis2Bleed || settings.CheckNemesIis || settings.CheckCve2026105519;
        var allInstalled = await c.GetRecentInstalledUpdatesAsync(checkAnyCve ? 0 : 5, ct).ConfigureAwait(false);
        var recentInstalled = allInstalled.Take(5).ToList();
        var cvePatches = checkAnyCve
            ? CvePatchEvaluator.Evaluate(allInstalled, os, reboot, settings.CheckIis2Bleed, settings.CheckNemesIis, settings.CheckCve2026105519)
            : null;
        bool? iisInstalled = null;
        string? iisState = null;
        if (settings.DetectIis)
        {
            iisState = await c.GetIisStateAsync(ct).ConfigureAwait(false);
            iisInstalled = iisState is not null;
        }
        return new ServerStatus(c.Transport, os, ccm is not null, updates, reboot, iisInstalled, iisState, recentInstalled, cvePatches);
    }

    public async Task<RebootCheckResult> GetRebootStatusAsync(string host, CancellationToken ct)
    {
        using var c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false);
        return new RebootCheckResult(c.Transport, await c.GetRebootStatusAsync(ct).ConfigureAwait(false));
    }

    /// <summary>Asks the ConfigMgr client to rescan and re-evaluate update deployments.</summary>
    public async Task TriggerUpdateScanAsync(string host, CancellationToken ct)
    {
        using var c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false);
        await EnsureCcmRunningAsync(c, ct).ConfigureAwait(false);
        await c.TriggerScheduleAsync(ClientSchedules.SoftwareUpdatesScan, ct).ConfigureAwait(false);
        await c.TriggerScheduleAsync(ClientSchedules.SoftwareUpdatesDeploymentEvaluation, ct).ConfigureAwait(false);
    }

    private static async Task EnsureCcmRunningAsync(IServerConnection c, CancellationToken ct)
    {
        var state = await c.GetCcmExecStateAsync(ct).ConfigureAwait(false);
        if (state is null)
            throw new RemoteOperationException("ConfigMgr client (CcmExec) is not installed.");
        if (!string.Equals(state, "Running", StringComparison.OrdinalIgnoreCase))
            throw new RemoteOperationException($"ConfigMgr client service (CcmExec) is {state}.");
    }

    /// <summary>
    /// Installs every update Software Center offers (required and available), without restarting,
    /// and waits until each one is installed, waiting for a reboot, failed or blocked.
    /// </summary>
    public async Task<InstallResult> InstallAllAsync(string host, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var settings = _settings();
        IServerConnection? c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false);
        try
        {
            await EnsureCcmRunningAsync(c, ct).ConfigureAwait(false);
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
            // Updates that were already in Error before we retried them get one grace poll to transition out of Error.
            var retriedFromError = new HashSet<string>(
                toInstall.Where(u => u.EvaluationState == UpdateEvaluationState.Error).Select(u => u.UpdateId),
                StringComparer.OrdinalIgnoreCase);
            var deadline = _time.GetUtcNow() + TimeSpan.FromMinutes(Math.Max(1, settings.InstallTimeoutMinutes));
            var poll = TimeSpan.FromSeconds(Math.Max(1, settings.InstallPollSeconds));

            while (true)
            {
                await Task.Delay(poll, _time, ct).ConfigureAwait(false);

                IReadOnlyList<SoftwareUpdateInfo> polled;
                try
                {
                    polled = await c.GetUpdatesAsync(ct).ConfigureAwait(false);
                }
                catch (RemoteOperationException)
                {
                    // Reconnect once on a transient WinRM drop during a long install.
                    c.Dispose();
                    c = null;
                    c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false);
                    polled = await c.GetUpdatesAsync(ct).ConfigureAwait(false);
                }

                var current = polled.Where(u => tracked.Contains(u.UpdateId)).ToList();

                // None/Available = the client has not picked the update up yet; Error after the request is final
                // (except on the very first poll for an update that was already in Error before we retried it).
                var running = current.Where(u => u.EvaluationState.IsInProgress()
                    || u.EvaluationState is UpdateEvaluationState.None or UpdateEvaluationState.Available
                    || (u.EvaluationState == UpdateEvaluationState.Error && retriedFromError.Contains(u.UpdateId))).ToList();
                retriedFromError.Clear();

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
        finally
        {
            c?.Dispose();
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

        var deadline = _time.GetUtcNow() + TimeSpan.FromMinutes(Math.Max(1, settings.RebootTimeoutMinutes));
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
