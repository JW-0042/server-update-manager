using ServerUpdateManager.Core.Models;

namespace ServerUpdateManager.Core.Remoting;

/// <summary>Progress reported by a long server operation, shown in the server's row.</summary>
public sealed record OperationProgress(string Message, int? Percent = null,
    IReadOnlyList<SoftwareUpdateInfo>? Updates = null);

public sealed record RebootCheckResult(WinRmTransport Transport, RebootStatus Reboot,
    IReadOnlyList<SoftwareUpdateInfo>? Updates, PatchResult? Cve2026105519);

public sealed record InstallResult(int Requested, int Installed, int NeedReboot, int Failed, int Blocked, int Unverified, bool TimedOut,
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
        return await ScanOnConnectionAsync(c, settings, ct).ConfigureAwait(false);
    }

    /// <summary>Runs <see cref="ScanAsync"/> with retries for transient post-install/post-reboot service startup errors.</summary>
    public async Task<ServerStatus> ScanWithRetryAsync(string host, int maxAttempts, TimeSpan retryDelay, CancellationToken ct)
    {
        var attempts = Math.Max(1, maxAttempts);
        for (var i = 1; ; i++)
        {
            try
            {
                return await ScanAsync(host, ct).ConfigureAwait(false);
            }
            catch (RemoteOperationException) when (i < attempts && !ct.IsCancellationRequested)
            {
                await Task.Delay(retryDelay, _time, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task<ServerStatus> ScanOnConnectionAsync(IServerConnection c, AppSettings settings,
        CancellationToken ct, OperatingSystemInfo? os = null, string? ccm = null, bool hasCcmValue = false)
    {
        os ??= await c.GetOperatingSystemAsync(ct).ConfigureAwait(false);
        if (!hasCcmValue) ccm = await c.GetCcmExecStateAsync(ct).ConfigureAwait(false);
        var updates = ccm is null ? [] : await c.GetUpdatesAsync(ct).ConfigureAwait(false);
        var reboot = (await c.GetRebootStatusAsync(ct).ConfigureAwait(false)).WithUpdates(updates);
        var checkAnyCve = settings.CheckIis2Bleed || settings.CheckNemesIis || settings.CheckCve2026105519;
        var allInstalled = await c.GetRecentInstalledUpdatesAsync(checkAnyCve ? 0 : 5, ct).ConfigureAwait(false);
        var recentInstalled = allInstalled.Take(5).ToList();
        if (ccm is not null && recentInstalled.Count > 0)
        {
            try
            {
                var titles = await c.GetUpdateTitlesByKbAsync(recentInstalled, ct).ConfigureAwait(false);
                if (titles.Count > 0)
                    recentInstalled = recentInstalled
                        .Select(u => titles.TryGetValue(u.HotFixId, out var title)
                            ? u with { Title = title, Description = UpdateTitleMatcher.ClassifyUpdate(title, u.Description) }
                            : u)
                        .ToList();
            }
            catch (RemoteOperationException) when (!ct.IsCancellationRequested)
            {
                // Keep QFE descriptions if the optional title lookup fails.
            }
        }
        string? dotNetSystemWebVersion = null;
        if (settings.CheckNemesIis)
            dotNetSystemWebVersion = await c.GetDotNetSystemWebVersionAsync(ct).ConfigureAwait(false);
        var cvePatches = checkAnyCve
            ? CvePatchEvaluator.Evaluate(allInstalled, os, reboot, settings.CheckIis2Bleed, settings.CheckNemesIis,
                settings.CheckCve2026105519, updates, dotNetSystemWebVersion)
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

    /// <summary>Fetches full recent installed update history (OS, .NET Framework, Servicing Stack) on demand.</summary>
    public async Task<IReadOnlyList<InstalledUpdateInfo>> GetInstalledUpdateHistoryAsync(string host, int maxCount, CancellationToken ct)
    {
        using var c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false);
        return await c.GetInstalledUpdateHistoryAsync(maxCount, ct).ConfigureAwait(false);
    }

    public async Task<RebootCheckResult> GetRebootStatusAsync(string host, CancellationToken ct)
    {
        using var c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false);
        var reboot = await c.GetRebootStatusAsync(ct).ConfigureAwait(false);
        var ccm = await c.GetCcmExecStateAsync(ct).ConfigureAwait(false);
        IReadOnlyList<SoftwareUpdateInfo>? updates = null;
        if (string.Equals(ccm, "Running", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                updates = await c.GetUpdatesAsync(ct).ConfigureAwait(false);
                reboot = reboot.WithUpdates(updates);
            }
            catch (RemoteOperationException) when (!ct.IsCancellationRequested)
            {
                // A broken/restarting ConfigMgr client must not hide Windows pending-reboot checks.
            }
        }

        PatchResult? patch = null;
        if (_settings().CheckCve2026105519)
        {
            try
            {
                var os = await c.GetOperatingSystemAsync(ct).ConfigureAwait(false);
                var installed = await c.GetRecentInstalledUpdatesAsync(0, ct).ConfigureAwait(false);
                patch = CvePatchEvaluator.Evaluate(installed, os, reboot, false, false, true, updates).Cve2026105519Patched;
            }
            catch (RemoteOperationException) when (!ct.IsCancellationRequested)
            {
                // Missing optional patch evidence must not hide a successful reboot check.
                patch = PatchResult.Unknown;
            }
        }
        return new RebootCheckResult(c.Transport, reboot, updates, patch);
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
            progress?.Report(new("Checking updates", Updates: updates));
            var toInstall = updates.Where(u => u.EvaluationState.IsInstallable()).ToList();
            var alreadyRunning = updates.Where(u => u.EvaluationState.IsInProgress()).ToList();

            if (toInstall.Count == 0 && alreadyRunning.Count == 0)
            {
                progress?.Report(new("No updates to install", 100));
                return Summarize(updates.Count, updates, timedOut: false);
            }

            if (toInstall.Count > 0)
            {
                progress?.Report(new($"Starting installation of {toInstall.Count} updates", 0));
                var rv = await c.InstallUpdatesAsync(toInstall.Select(u => u.UpdateId).ToList(), ct).ConfigureAwait(false);
                if (rv != 0)
                    throw new RemoteOperationException($"InstallUpdates returned error 0x{rv:X8}.");
            }

            var tracked = updates.Select(u => u.UpdateId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var confirmed = updates.Where(u => u.EvaluationState == UpdateEvaluationState.InstallComplete)
                .Select(u => u.UpdateId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            const int verificationRetries = 3;
            var verificationPolls = 0;
            // Updates that were already in Error before we retried them get one grace poll to transition out of Error.
            var retriedFromError = new HashSet<string>(
                toInstall.Where(u => u.EvaluationState == UpdateEvaluationState.Error).Select(u => u.UpdateId),
                StringComparer.OrdinalIgnoreCase);
            var deadline = _time.GetUtcNow() + TimeSpan.FromMinutes(Math.Max(1, settings.InstallTimeoutMinutes));
            var poll = TimeSpan.FromSeconds(Math.Max(1, settings.InstallPollSeconds));
            const int maxConsecutiveErrors = 6;
            var consecutiveErrors = 0;

            while (true)
            {
                await Task.Delay(poll, _time, ct).ConfigureAwait(false);

                IReadOnlyList<SoftwareUpdateInfo> polled;
                IReadOnlySet<string>? installed = null;
                Dictionary<string, SoftwareUpdateInfo> byId;
                try
                {
                    c ??= await _remote.ConnectAsync(host, ct).ConfigureAwait(false);
                    try
                    {
                        polled = await c.GetUpdatesAsync(ct).ConfigureAwait(false);
                    }
                    catch (RemoteOperationException)
                    {
                        // Reconnect once immediately on a transient WinRM/service drop during a long install.
                        c.Dispose();
                        c = null;
                        c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false);
                        polled = await c.GetUpdatesAsync(ct).ConfigureAwait(false);
                    }

                    byId = new Dictionary<string, SoftwareUpdateInfo>(StringComparer.OrdinalIgnoreCase);
                    foreach (var u in polled) byId[u.UpdateId] = u;
                    // A missing entry can also mean withdrawn, not applicable or unknown.
                    // Keep the entire original batch, including pre-existing blockers and reboot requests.
                    if (tracked.Any(id => !byId.ContainsKey(id) && !confirmed.Contains(id)))
                    {
                        try
                        {
                            installed = await c.GetInstalledUpdateIdsAsync(ct).ConfigureAwait(false);
                        }
                        catch (RemoteOperationException)
                        {
                            c.Dispose();
                            c = null;
                            c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false);
                            installed = await c.GetInstalledUpdateIdsAsync(ct).ConfigureAwait(false);
                        }
                    }
                    consecutiveErrors = 0;
                }
                catch (RemoteOperationException) when (++consecutiveErrors < maxConsecutiveErrors && _time.GetUtcNow() < deadline)
                {
                    c?.Dispose();
                    c = null;
                    progress?.Report(new($"Service/connection interrupted, retrying ({consecutiveErrors}/{maxConsecutiveErrors})"));
                    continue;
                }

                if (installed is not null)
                    confirmed.UnionWith(tracked.Where(id => !byId.ContainsKey(id) && IsUpdateIdConfirmed(id, installed)));
                var current = updates.Select(original =>
                {
                    if (byId.TryGetValue(original.UpdateId, out var item))
                    {
                        if (item.EvaluationState == UpdateEvaluationState.InstallComplete)
                            confirmed.Add(original.UpdateId);
                        else
                            confirmed.Remove(original.UpdateId);
                        return item;
                    }
                    return confirmed.Contains(original.UpdateId)
                        ? original with { EvaluationState = UpdateEvaluationState.InstallComplete, PercentComplete = 100, ErrorCode = 0 }
                        : original with { EvaluationState = UpdateEvaluationState.Unverified, PercentComplete = 0, ErrorCode = 0 };
                }).ToList();

                // None/Available = the client has not picked the update up yet; Error after the request is final
                // (except on the very first poll for an update that was already in Error before we retried it).
                var running = current.Where(u => u.EvaluationState.IsInProgress()
                    || u.EvaluationState is UpdateEvaluationState.None or UpdateEvaluationState.Available
                    || (u.EvaluationState == UpdateEvaluationState.Error && retriedFromError.Contains(u.UpdateId))).ToList();
                retriedFromError.Clear();

                // ClientSDK may briefly omit an update before its next state becomes visible.
                // Keep the lock and poll without submitting another installation request.
                var missing = current.Count(u => u.EvaluationState == UpdateEvaluationState.Unverified);
                if (running.Count > 0 || missing == 0) verificationPolls = 0;
                var verifying = running.Count == 0 && missing > 0 && verificationPolls < verificationRetries;
                if (verifying) verificationPolls++;
                var done = tracked.Count - running.Count - missing;
                var percent = (int)((done * 100.0 + running.Sum(u => u.PercentComplete)) / tracked.Count);
                var message = running.Count > 0 ? $"Installing: {done}/{tracked.Count} done"
                    : verifying ? $"Verifying {missing} missing update(s) ({verificationPolls}/{verificationRetries})"
                    : missing > 0 ? $"Could not verify {missing} update(s)" : "Installation finished";
                progress?.Report(new(message, Math.Clamp(percent, 0, 100), current));

                if (running.Count == 0 && !verifying)
                    return Summarize(tracked.Count, current, timedOut: false);

                if (_time.GetUtcNow() >= deadline)
                    return Summarize(tracked.Count, current, timedOut: true);
            }
        }
        finally
        {
            c?.Dispose();
        }
    }

    /// <summary>
    /// Matches CCM_SoftwareUpdate.UpdateID (e.g. "Site_&lt;guid&gt;/SUM_&lt;updateGuid&gt;") against both
    /// full UpdateIDs (ClientSDK ComplianceState = 1) and bare UniqueIds (UpdatesStore CCM_UpdateStatus).
    /// </summary>
    internal static bool IsUpdateIdConfirmed(string updateId, IReadOnlySet<string> installedIds)
    {
        if (MatchesIdVariant(updateId, installedIds)) return true;
        var sumIdx = updateId.IndexOf("/SUM_", StringComparison.OrdinalIgnoreCase);
        if (sumIdx >= 0 && MatchesIdVariant(updateId[(sumIdx + 5)..], installedIds)) return true;
        var slash = updateId.LastIndexOf('/');
        return slash >= 0 && slash < updateId.Length - 1 && MatchesIdVariant(updateId[(slash + 1)..], installedIds);
    }

    private static bool MatchesIdVariant(string id, IReadOnlySet<string> installedIds)
    {
        if (installedIds.Contains(id)) return true;
        var bare = id.Trim('{', '}');
        return installedIds.Contains(bare) || installedIds.Contains("{" + bare + "}");
    }

    private static InstallResult Summarize(int requested, IReadOnlyList<SoftwareUpdateInfo> state, bool timedOut)
    {
        var installed = state.Count(u => u.EvaluationState == UpdateEvaluationState.InstallComplete);
        return new InstallResult(
            requested,
            installed,
            state.Count(u => u.EvaluationState.NeedsReboot()),
            state.Count(u => u.EvaluationState == UpdateEvaluationState.Error),
            state.Count(u => u.EvaluationState.IsBlocked()),
            state.Count(u => u.IsUnverified),
            timedOut,
            state);
    }

    /// <summary>
    /// Restarts the server and waits until it is back, services are ready, SCCM has re-scanned updates
    /// after reboot, and a full status scan succeeds. Returns the new boot time.
    /// </summary>
    public async Task<DateTime> RestartAndWaitAsync(string host, string comment, IProgress<OperationProgress>? progress, CancellationToken ct) =>
        (await RestartAndScanAsync(host, comment, progress, ct).ConfigureAwait(false)).OperatingSystem.LastBootUpTime;

    /// <summary>
    /// Restarts the server and waits until it is back: WinRM answers, LastBootUpTime is newer,
    /// CcmExec and WMI providers are ready, post-reboot SCCM update scan has been triggered and settled,
    /// and a full status scan succeeds. Transient service/WinRM failures during shutdown and startup are retried
    /// until <see cref="AppSettings.RebootTimeoutMinutes"/> expires.
    /// </summary>
    public async Task<ServerStatus> RestartAndScanAsync(string host, string comment, IProgress<OperationProgress>? progress, CancellationToken ct)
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
        DateTime? scanTriggeredForBoot = null;
        var triggerAttempts = 0;
        const int maxTriggerAttempts = 3;
        var skipNextDelay = false;
        ServerStatus? lastStatus = null;

        while (_time.GetUtcNow() < deadline)
        {
            if (skipNextDelay)
                skipNextDelay = false;
            else
                await Task.Delay(TimeSpan.FromSeconds(15), _time, ct).ConfigureAwait(false);

            var waited = (int)(_time.GetUtcNow() - started).TotalSeconds;
            try
            {
                using var c = await _remote.ConnectAsync(host, ct).ConfigureAwait(false);
                var os = await c.GetOperatingSystemAsync(ct).ConfigureAwait(false);
                if (os.LastBootUpTime <= previousBoot)
                {
                    progress?.Report(new($"Waiting for shutdown ({waited} s)"));
                    continue;
                }

                var ccm = await c.GetCcmExecStateAsync(ct).ConfigureAwait(false);
                if (hasCcm && !string.Equals(ccm, "Running", StringComparison.OrdinalIgnoreCase))
                {
                    progress?.Report(new($"Server is up, waiting for CcmExec ({waited} s)"));
                    continue;
                }

                // Trigger an SCCM update scan & deployment evaluation once per new boot so post-reboot
                // update installation status is refreshed rather than showing stale pre-reboot state.
                if (hasCcm && scanTriggeredForBoot != os.LastBootUpTime)
                {
                    try
                    {
                        progress?.Report(new($"Server is up, rescanning SCCM updates ({waited} s)"));
                        await c.TriggerScheduleAsync(ClientSchedules.SoftwareUpdatesScan, ct).ConfigureAwait(false);
                        await c.TriggerScheduleAsync(ClientSchedules.SoftwareUpdatesDeploymentEvaluation, ct).ConfigureAwait(false);
                        scanTriggeredForBoot = os.LastBootUpTime;
                        triggerAttempts = 0;

                        var remaining = deadline - _time.GetUtcNow();
                        var settle = TimeSpan.FromSeconds(30);
                        if (remaining > settle)
                        {
                            progress?.Report(new($"Server is up, waiting for update scan to settle ({waited} s)"));
                            await Task.Delay(settle, _time, ct).ConfigureAwait(false);
                            skipNextDelay = true;
                            continue;
                        }
                        if (remaining > TimeSpan.Zero)
                        {
                            progress?.Report(new($"Server is up, waiting for update scan to settle ({waited} s)"));
                            await Task.Delay(remaining, _time, ct).ConfigureAwait(false);
                        }
                    }
                    catch (RemoteOperationException) when (++triggerAttempts < maxTriggerAttempts)
                    {
                        progress?.Report(new($"Server is up, waiting for SCCM services ({waited} s)"));
                        continue;
                    }
                    catch (RemoteOperationException)
                    {
                        // Proceed to full status scan even if TriggerSchedule is unavailable.
                        scanTriggeredForBoot = os.LastBootUpTime;
                    }
                }

                var status = await ScanOnConnectionAsync(c, settings, ct, os, ccm, hasCcmValue: true).ConfigureAwait(false);
                lastStatus = status;

                if (hasCcm && status.Updates.Any(u => u.EvaluationState.IsInProgress()))
                {
                    progress?.Report(new($"Server is up, finishing updates ({waited} s)", Updates: status.Updates));
                    continue;
                }

                progress?.Report(new("Online after restart", 100, status.Updates));
                return status;
            }
            catch (RemoteOperationException)
            {
                var msg = scanTriggeredForBoot is not null
                    ? $"Waiting for services after restart ({waited} s)"
                    : $"Waiting for the server to come back ({waited} s)";
                progress?.Report(new(msg));
            }
        }

        if (lastStatus is not null)
        {
            progress?.Report(new("Online after restart", 100, lastStatus.Updates));
            return lastStatus;
        }

        throw new RemoteOperationException($"Server did not come back within {settings.RebootTimeoutMinutes} min after the restart.");
    }
}
