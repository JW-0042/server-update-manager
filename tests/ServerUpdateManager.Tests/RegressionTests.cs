using System.IO;
using ServerUpdateManager.App;
using ServerUpdateManager.App.ViewModels;
using ServerUpdateManager.Core.Directory;
using ServerUpdateManager.Core.Models;
using ServerUpdateManager.Core.Remoting;
using ServerUpdateManager.Core.Storage;
using static ServerUpdateManager.Core.Models.UpdateEvaluationState;

namespace ServerUpdateManager.Tests;

public sealed class RegressionTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("SUM-tests-");
    private readonly FakeServer _server = new();
    private readonly AppServices _services;
    private readonly MainViewModel _main;
    private readonly TestDialogs _dialogs = new();

    public RegressionTests()
    {
        _services = new AppServices(new AppPaths(_temp.FullName, _temp.FullName), _server, time: new InstantTimeProvider());
        _main = new MainViewModel(_services) { Dialogs = _dialogs };
        _main.SelectRowsRequested += rows => _main.SetSelectedServers(rows);
        _main.SetSelectedGroups([new(new ServerGroup { Servers = [_server.Host] })]);
    }

    public void Dispose()
    {
        _services.Dispose();
        _temp.Delete(recursive: true);
    }

    [Fact]
    public async Task Empty_pending_selection_never_restarts_entire_group()
    {
        _main.SetSelectedServers(_main.Servers);
        _main.SelectPendingRebootCommand.Execute(null);
        Assert.NotNull(_dialogs.Warning);
        Assert.False(_main.RestartCommand.CanExecute(null));
        await _main.RestartCommand.ExecuteAsync(null);
        Assert.False(_server.Restarted);
        Assert.True(_main.CheckRebootCommand.CanExecute(null));
        _server.Reboot = RebootStatus.NotPending with { WindowsUpdate = true };
        await _main.CheckRebootCommand.ExecuteAsync(null);
        _main.SelectPendingRebootCommand.Execute(null);
        Assert.True(_main.RestartCommand.CanExecute(null));
    }

    [Fact]
    public async Task Open_detail_receives_each_KB_and_percentage_before_final_scan()
    {
        var row = _main.Servers.Single();
        var seen = new List<(UpdateEvaluationState, uint, uint)>();
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(row.Updates) && row.Updates.Count == 2)
                seen.Add((row.Updates[0].EvaluationState, row.Updates[0].PercentComplete, row.Updates[1].PercentComplete));
        };
        _server.UpdateSnapshots.Enqueue([FakeServer.Update("A", None), FakeServer.Update("B", Available)]);
        _server.UpdateSnapshots.Enqueue([FakeServer.Update("A", Downloading, 25), FakeServer.Update("B", Installing, 60)]);
        _server.UpdateSnapshots.Enqueue([FakeServer.Update("A", Installing, 70), FakeServer.Update("B", Verifying, 95)]);
        _server.UpdateSnapshots.Enqueue([FakeServer.Update("A", PendingHardReboot, 100), FakeServer.Update("B", InstallComplete, 100)]);
        await _main.InstallCommand.ExecuteAsync(null);
        Assert.Contains((Downloading, 25u, 60u), seen);
        Assert.Contains((Installing, 70u, 95u), seen);
        Assert.NotNull(row.UpdatesCheckedAt);
        Assert.Equal("Done", row.JobState);
    }

    [Theory]
    [InlineData(PendingHardReboot)]
    [InlineData(PendingSoftReboot)]
    [InlineData(WaitReboot)]
    public async Task Update_alone_requires_restart_and_is_selectable(UpdateEvaluationState state)
    {
        _main.SetSelectedGroups([new(new ServerGroup { Servers = [_server.Host, "other.test"] })]);
        var row = _main.Row(_server.Host);
        _main.SetSelectedServers([row]);
        _services.Settings.CheckCve2026105519 = true;
        _server.InstalledUpdates = [new("KB5143584", "", new DateTime(2026, 12, 10))];
        _server.BootTimes.Enqueue(new DateTime(2026, 12, 11));
        _server.UpdateSnapshots.Enqueue([FakeServer.Update("A", Available)]);
        _server.UpdateSnapshots.Enqueue([FakeServer.Update("A", state, 100)]);
        await _main.InstallCommand.ExecuteAsync(null);
        Assert.True(row.RebootPending);
        Assert.Contains("SCCM update", row.RebootText);
        Assert.Equal("No", row.Cve2026105519Text);
        Assert.Equal(ServerHealth.Attention, row.Health);
        Assert.Equal(0, row.UpdateCount);
        _main.SelectPendingRebootCommand.Execute(null);
        Assert.Equal("Target: 1 selected servers", _main.TargetDescription);
        Assert.True(_main.RestartCommand.CanExecute(null));
        await _main.CheckRebootCommand.ExecuteAsync(null);
        Assert.True(row.RebootPending);
        _server.UpdateSnapshots.Enqueue([]);
        await _main.CheckRebootCommand.ExecuteAsync(null);
        Assert.False(row.RebootPending);
        Assert.Empty(row.Updates);
        Assert.Equal("Yes", row.Cve2026105519Text);
    }

    [Fact]
    public async Task Temporary_disappearance_keeps_lock_and_resumes_monitoring()
    {
        var row = _main.Servers.Single();
        var polls = new List<(bool Locked, bool CanInstall, int Progress)>();
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(row.Updates) && row.Updates.Any(u => u.IsUnverified))
                polls.Add((row.IsLocked, _main.InstallCommand.CanExecute(null), row.Progress));
        };
        _server.UpdateSnapshots.Enqueue([FakeServer.Update("A", Available)]);
        _server.UpdateSnapshots.Enqueue([]);
        _server.UpdateSnapshots.Enqueue([]);
        _server.UpdateSnapshots.Enqueue([FakeServer.Update("A", Installing, 60)]);
        _server.UpdateSnapshots.Enqueue([]);
        _server.UpdateSnapshots.Enqueue([FakeServer.Update("A", InstallComplete, 100)]);
        await _main.InstallCommand.ExecuteAsync(null);
        Assert.Equal(3, polls.Count);
        Assert.All(polls, p => Assert.True(p.Locked && !p.CanInstall && p.Progress < 100));
        Assert.Single(_server.InstallCalls);
        Assert.False(row.IsLocked);
        Assert.Equal("Done", row.JobState);
        Assert.Contains("Installed 1/1", row.Message);
        Assert.Equal(0, row.UpdateCount);
        Assert.Equal(ServerHealth.Ok, row.Health);
        await _main.ScanCommand.ExecuteAsync(null);
        Assert.Equal(0, row.UpdateCount);
    }

    [Fact]
    public async Task Reappearing_active_update_is_monitored_until_configured_timeout()
    {
        _services.Settings.InstallTimeoutMinutes = 1;
        _services.Settings.InstallPollSeconds = 10;
        _server.UpdateSnapshots.Enqueue([FakeServer.Update("A", Available)]);
        _server.UpdateSnapshots.Enqueue([]);
        _server.UpdateSnapshots.Enqueue([FakeServer.Update("A", Installing, 60)]);
        var time = new InstantTimeProvider();
        var started = time.GetUtcNow();
        var ops = new ServerOperations(_server, () => _services.Settings, time);
        var result = await ops.InstallAllAsync(_server.Host, null, default);
        Assert.True(result.TimedOut);
        Assert.Equal(TimeSpan.FromMinutes(1), time.GetUtcNow() - started);
        Assert.Equal(Installing, Assert.Single(result.FinalState).EvaluationState);
        Assert.Single(_server.InstallCalls);
    }

    [Fact]
    public async Task Reboot_check_recomputes_patch_when_system_flag_changes()
    {
        _services.Settings.CheckCve2026105519 = true;
        _server.InstalledUpdates = [new("KB5143584", "", new DateTime(2026, 12, 10))];
        _server.BootTimes.Enqueue(new DateTime(2026, 12, 11));
        var row = _main.Servers.Single();
        await _main.ScanCommand.ExecuteAsync(null);
        Assert.Equal("Yes", row.Cve2026105519Text);
        _server.Reboot = RebootStatus.NotPending with { WindowsUpdate = true };
        await _main.CheckRebootCommand.ExecuteAsync(null);
        Assert.Equal("No", row.Cve2026105519Text);
        _server.Reboot = RebootStatus.NotPending;
        _server.InstalledUpdates = [];
        await _main.CheckRebootCommand.ExecuteAsync(null);
        Assert.Equal("Unknown", row.Cve2026105519Text);
    }

    [Fact]
    public async Task Missing_KB_without_confirmation_does_not_count_as_success()
    {
        _server.UpdateSnapshots.Enqueue([FakeServer.Update("A", Available)]);
        _server.UpdateSnapshots.Enqueue([]);
        await _main.InstallCommand.ExecuteAsync(null);
        var row = _main.Servers.Single();
        Assert.Equal("Failed", row.JobState);
        Assert.Contains("Installed 0/1", row.Message);
        Assert.Contains("unverified 1", row.Message);
    }

    [Fact]
    public async Task Mixed_batch_preserves_preexisting_blockers_and_reboot_requests()
    {
        var blocked = FakeServer.Update("B", WaitServiceWindow);
        var reboot = FakeServer.Update("C", PendingSoftReboot);
        _server.UpdateSnapshots.Enqueue([FakeServer.Update("A", Available), blocked, reboot]);
        _server.UpdateSnapshots.Enqueue([FakeServer.Update("A", InstallComplete), blocked, reboot]);
        var result = await _services.Operations.InstallAllAsync(_server.Host, null, default);
        Assert.Equal(["A"], Assert.Single(_server.InstallCalls));
        Assert.Equal((3, 1, 1, 1), (result.Requested, result.Installed, result.Blocked, result.NeedReboot));
    }

    [Fact]
    public async Task Failed_scan_clears_old_CVE_and_partial_check_does_not_restore_green()
    {
        _services.Settings.CheckCve2026105519 = true;
        _server.InstalledUpdates = [new("KB5143584", "", new DateTime(2026, 12, 10))];
        _server.BootTimes.Enqueue(new DateTime(2026, 12, 11));
        var row = _main.Servers.Single();
        await _main.ScanCommand.ExecuteAsync(null);
        Assert.Equal("Yes", row.Cve2026105519Text);
        _server.FailConnectTimes = 1;
        await _main.ScanCommand.ExecuteAsync(null);
        Assert.Empty(row.Cve2026105519Text);
        await _main.CheckRebootCommand.ExecuteAsync(null);
        Assert.Equal("Yes", row.Cve2026105519Text); // Fresh evidence, still no full scan.
        Assert.Null(row.LastScan);
        Assert.Equal(ServerHealth.Error, row.Health);
        await _main.ScanCommand.ExecuteAsync(null);
        Assert.Equal(ServerHealth.Ok, row.Health);
    }

    [Theory]
    [InlineData(-1, PatchResult.Unknown)]
    [InlineData(0, PatchResult.Unknown)]
    [InlineData(5, PatchResult.Yes)]
    [InlineData(19, PatchResult.No)]
    public void Restart_evidence_requires_a_known_order(int hour, PatchResult expected)
    {
        DateTime? installed = hour < 0 ? null : new DateTime(2026, 12, 10, hour, 0, 0);
        var result = CvePatchEvaluator.Evaluate([new("KB5143584", "", installed)],
            new("Windows", "", new DateTime(2026, 12, 10, 6, 0, 0)), RebootStatus.NotPending, false, false, true);
        Assert.Null(result.NemesIisPatched);
        Assert.Equal(expected, result.Cve2026105519Patched);
    }

    [Fact]
    public void Fallback_requires_an_explicit_success()
    {
        CimServerConnection.ValidateFallbackResult("OK");
        Assert.Throws<RemoteOperationException>(() => CimServerConnection.ValidateFallbackResult(null));
        Assert.Throws<RemoteOperationException>(() => CimServerConnection.ValidateFallbackResult("SCCM error 0x80004005"));
        foreach (var script in new[] { CimServerConnection.BuildInstallUpdatesScript(["A"]),
                     CimServerConnection.BuildTriggerScheduleScript(ClientSchedules.SoftwareUpdatesScan) })
        {
            Assert.DoesNotContain("Out-Null", script);
            Assert.Contains("$result.ReturnValue -ne 0", CimServerConnection.WrapScript(script, "test"));
        }
        var voidWrapped = CimServerConnection.WrapScript(
            CimServerConnection.BuildTriggerScheduleScript(ClientSchedules.SoftwareUpdatesScan), "test", allowVoidReturn: true);
        Assert.DoesNotContain("No SCCM return code", voidWrapped);
        Assert.Contains("$result.ReturnValue -ne 0", voidWrapped);
    }

    [Fact]
    public async Task UpdatesStore_bare_UniqueId_confirms_Site_SUM_UpdateID()
    {
        const string guid = "12345678-1234-1234-1234-1234567890ab";
        const string fullId = $"Site_AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE/SUM_{guid}";
        _server.UpdateSnapshots.Enqueue([FakeServer.Update(fullId, Available)]);
        _server.UpdateSnapshots.Enqueue([]);
        _server.ConfirmedIds.Add(guid);

        var result = await _services.Operations.InstallAllAsync(_server.Host, null, default);

        Assert.Equal(1, result.Installed);
        Assert.Equal(0, result.Unverified);
        Assert.True(ServerOperations.IsUpdateIdConfirmed(fullId, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "{" + guid + "}" }));
    }

    [Fact]
    public async Task CheckReboot_succeeds_even_when_CcmExec_is_stopped()
    {
        _server.CcmExecState = "Stopped";
        _server.FailGetUpdatesTimes = 1;
        _server.Reboot = RebootStatus.NotPending with { ComponentBasedServicing = true };

        var res = await _services.Operations.GetRebootStatusAsync(_server.Host, default);

        Assert.True(res.Reboot.IsPending);
        Assert.Null(res.Updates);
    }

    [Fact]
    public async Task Restart_tolerates_transient_service_failures_and_triggers_sccm_rescan()
    {
        var oldBoot = new DateTime(2026, 12, 10, 8, 0, 0);
        var newBoot = new DateTime(2026, 12, 12, 12, 0, 0);
        _server.BootTimes.Enqueue(oldBoot);
        _server.BootTimes.Enqueue(newBoot);
        _server.FailTriggerScheduleTimes = 2;
        _server.FailGetUpdatesTimes = 2;
        _server.UpdateSnapshots.Enqueue([FakeServer.Update("A", Installing, 80)]);
        _server.UpdateSnapshots.Enqueue([]);

        await _main.RestartCommand.ExecuteAsync(null);

        var row = _main.Servers.Single();
        Assert.True(_server.Restarted);
        Assert.Equal("Done", row.JobState);
        Assert.Equal(ServerHealth.Ok, row.Health);
        Assert.Equal(0, row.UpdateCount);
        Assert.Contains(ClientSchedules.SoftwareUpdatesScan, _server.TriggeredSchedules);
        Assert.Contains(ClientSchedules.SoftwareUpdatesDeploymentEvaluation, _server.TriggeredSchedules);
    }

    [Fact]
    public async Task Install_polling_tolerates_transient_service_restarts()
    {
        var server = new FakeServer();
        server.UpdateSnapshots.Enqueue([FakeServer.Update("B", Available)]);
        server.UpdateSnapshots.Enqueue([FakeServer.Update("B", InstallComplete, 100)]);
        var ops = new ServerOperations(server, () => _services.Settings, new InstantTimeProvider());
        var progress = new List<OperationProgress>();
        var injected = false;
        var result = await ops.InstallAllAsync(server.Host, new InlineProgress(p =>
        {
            if (!injected && p.Message.StartsWith("Starting installation"))
            {
                injected = true;
                // Fails poll 1 + immediate reconnect + poll 2 + immediate reconnect, then recovers on poll 3.
                server.FailGetUpdatesTimes = 4;
            }
            progress.Add(p);
        }), default);

        Assert.Equal(1, result.Installed);
        Assert.False(result.TimedOut);
        Assert.Contains(progress, p => p.Message.Contains("retrying", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Cve_checks_use_ubr_and_system_web_version_for_reliable_yes_and_no()
    {
        // Unpatched Server 2022 (UBR below Dec 8 & Dec 10, System.Web.dll below 4.8.4813.0) -> all No (not Unknown).
        var unpatchedOs = new OperatingSystemInfo("Windows Server 2022 Standard", "10.0.20348", new DateTime(2026, 12, 12, 8, 0, 0), 5900);
        var unpatched = CvePatchEvaluator.Evaluate([], unpatchedOs, RebootStatus.NotPending, true, true, true, null, "4.8.4767.0");
        Assert.Equal(PatchResult.No, unpatched.Iis2BleedPatched);
        Assert.Equal(PatchResult.No, unpatched.NemesIisPatched);
        Assert.Equal(PatchResult.No, unpatched.Cve2026105519Patched);

        // Patched & rebooted same day (even with date-only QFE or superseding future build without Dec KBs) -> all Yes.
        var patchedSameDayOs = new OperatingSystemInfo("Windows Server 2022 Standard", "10.0.20348", new DateTime(2026, 12, 12, 10, 0, 0), 6019);
        var patched = CvePatchEvaluator.Evaluate(
            [new("KB5143584", "", new DateTime(2026, 12, 12))], // date-only InstalledOn on same day
            patchedSameDayOs, RebootStatus.NotPending, true, true, true, null, "4.8.4813.0");
        Assert.Equal(PatchResult.Yes, patched.Iis2BleedPatched);
        Assert.Equal(PatchResult.Yes, patched.NemesIisPatched);
        Assert.Equal(PatchResult.Yes, patched.Cve2026105519Patched);

        // Future superseding cumulative update (higher UBR & higher System.Web.dll, no Dec KBs in QFE) -> all Yes.
        var futureOs = new OperatingSystemInfo("Windows Server 2022 Standard", "10.0.20348", new DateTime(2027, 1, 15), 6200);
        var future = CvePatchEvaluator.Evaluate([], futureOs, RebootStatus.NotPending, true, true, true, null, "4.8.4900.0");
        Assert.Equal(PatchResult.Yes, future.Iis2BleedPatched);
        Assert.Equal(PatchResult.Yes, future.NemesIisPatched);
        Assert.Equal(PatchResult.Yes, future.Cve2026105519Patched);

        // Build 26100 disambiguates Server 2025 (34029/34034) vs Windows 11 24H2 (10248/10251).
        var srv2025Dec8Only = new OperatingSystemInfo("Windows Server 2025 Datacenter", "10.0.26100", new DateTime(2026, 12, 12), 34029);
        var srvRes = CvePatchEvaluator.Evaluate([], srv2025Dec8Only, RebootStatus.NotPending, true, true, true, null, "4.8.9366.0");
        Assert.Equal(PatchResult.Yes, srvRes.Iis2BleedPatched);
        Assert.Equal(PatchResult.Yes, srvRes.NemesIisPatched);
        Assert.Equal(PatchResult.No, srvRes.Cve2026105519Patched);

        var win11Patched = new OperatingSystemInfo("Windows 11 Enterprise", "10.0.26100", new DateTime(2026, 12, 12), 10251);
        var win11Res = CvePatchEvaluator.Evaluate([], win11Patched, RebootStatus.NotPending, true, true, true, null, "4.8.9300.0");
        Assert.Equal(PatchResult.Yes, win11Res.Iis2BleedPatched);
        Assert.Equal(PatchResult.No, win11Res.NemesIisPatched);
        Assert.Equal(PatchResult.Yes, win11Res.Cve2026105519Patched);

        // Pending SCCM KB forces No even when UBR/file version are missing.
        var unknownOs = new OperatingSystemInfo("Windows Server", "", new DateTime(2026, 12, 12));
        var pending = CvePatchEvaluator.Evaluate([], unknownOs, RebootStatus.NotPending, true, true, true,
            [FakeServer.Update("KB5143584", Available), FakeServer.Update("KB5137287", Available)], null);
        Assert.Equal(PatchResult.No, pending.Iis2BleedPatched);
        Assert.Equal(PatchResult.No, pending.NemesIisPatched);
        Assert.Equal(PatchResult.No, pending.Cve2026105519Patched);
    }

    [Fact]
    public async Task Parallel_20_server_scan_completes_cleanly()
    {
        var hosts = Enumerable.Range(1, 25).Select(i => $"srv{i:00}.corp.test").ToList();
        _main.SetSelectedGroups([new(new ServerGroup { Servers = hosts })]);
        _main.Parallel = true;
        _main.MaxParallel = 20;
        _services.Settings.CheckIis2Bleed = true;
        _services.Settings.CheckNemesIis = true;
        _services.Settings.CheckCve2026105519 = true;
        _server.OsUbr = 6019;
        _server.DotNetSystemWebVersion = "4.8.4813.0";

        await _main.ScanCommand.ExecuteAsync(null);

        Assert.Equal(25, _main.Servers.Count);
        Assert.All(_main.Servers, row =>
        {
            Assert.Equal("Done", row.JobState);
            Assert.False(row.IsBusy);
            Assert.False(row.IsLocked);
            Assert.Equal(ServerHealth.Ok, row.Health);
            Assert.Equal("Yes", row.Iis2BleedText);
            Assert.Equal("Yes", row.NemesIisText);
            Assert.Equal("Yes", row.Cve2026105519Text);
        });
    }

    [Fact]
    public async Task Scan_populates_server_time_and_timezone_and_persists_hidden_columns()
    {
        // Verify cross-timezone wall-clock conversion and timezone formatting.
        var utcInstant = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new DateTime(2026, 12, 21, 7, 0, 0), Cim.ToServerLocalTime(utcInstant, -300));
        Assert.Equal("UTC-05:00 (Eastern Standard Time)", Cim.FormatTimeZone(-300, "Eastern Standard Time"));
        Assert.Equal("UTC+05:30", Cim.FormatTimeZone(330, null));

        _server.ServerLocalTime = new DateTime(2026, 12, 21, 10, 15, 0);
        _server.ServerTimeZone = "UTC+01:00 (Central Europe Standard Time)";
        await _main.ScanCommand.ExecuteAsync(null);
        var row = _main.Servers.Single();
        Assert.Equal(new DateTime(2026, 12, 21, 10, 15, 0), row.ServerTime);
        Assert.Equal("UTC+01:00 (Central Europe Standard Time)", row.TimeZone);

        // Hide columns and verify persistence across restart (new AppServices + MainViewModel).
        _main.SetColumnHidden("Time zone", true);
        _main.SetColumnHidden("WinRM", true);
        Assert.Equal(2, _main.HiddenColumnCount);
        Assert.Equal("Columns (2 hidden) ▾", _main.ColumnsButtonLabel);

        using var reloadedServices = new AppServices(new AppPaths(_temp.FullName, _temp.FullName), _server, time: new InstantTimeProvider());
        var reloadedMain = new MainViewModel(reloadedServices);
        Assert.True(reloadedMain.IsColumnHidden("Time zone"));
        Assert.True(reloadedMain.IsColumnHidden("winrm"));
        Assert.False(reloadedMain.IsColumnHidden("Server time"));
        Assert.Equal(2, reloadedMain.HiddenColumnCount);

        reloadedMain.ShowAllColumns();
        Assert.Equal(0, reloadedMain.HiddenColumnCount);
        Assert.Equal("Columns ▾", reloadedMain.ColumnsButtonLabel);
    }

    [Fact]
    public async Task AdBrowser_import_txt_matches_dns_names_case_insensitively()
    {
        var dir = new FakeDirectory(
        [
            new("SRV01", "srv01.corp.test", "Windows Server 2022", "10.0", "CN=SRV01,OU=Servers,DC=corp,DC=test", DateTime.Now, ""),
            new("srv02", "SRV02.CORP.TEST", "Windows Server 2019", "10.0", "CN=srv02,OU=Servers,DC=corp,DC=test", DateTime.Now, ""),
            new("SRV03", "Srv03.Corp.Test", "Windows Server 2025", "10.0", "CN=SRV03,OU=Servers,DC=corp,DC=test", DateTime.Now, ""),
            new("SRV99", "srv99.corp.test", "Windows Server 2022", "10.0", "CN=SRV99,OU=Servers,DC=corp,DC=test", DateTime.Now, ""),
        ]);
        using var services = new AppServices(new AppPaths(_temp.FullName, _temp.FullName), _server, dir, new InstantTimeProvider());
        using var pw = new System.Security.SecureString();
        services.SetCredential(new AdminCredential("corp.test", "admin", pw));
        var main = new MainViewModel(services) { Dialogs = _dialogs };
        var adVm = new AdBrowserViewModel(services, main);
        var selectAllFired = false;
        TxtImportSummary? summaryRaised = null;
        adVm.SelectAllRequested += () => selectAllFired = true;
        adVm.ImportSummaryRequested += s => summaryRaised = s;

        await adVm.SearchCommand.ExecuteAsync(null);
        Assert.Equal(4, adVm.Results.Count);

        var missing = adVm.ImportHostList(
            ["  \t\uFEFFSRV01.CORP.TEST\u00A0\u200B  ", " \"srv02.corp.test.\"; ", "\t sRv03 \r", "   \t  ", "missing.corp.test"],
            "servers.txt");

        Assert.True(adVm.HasImportedFilter);
        Assert.True(adVm.HasUnmatchedImportedHosts);
        Assert.True(selectAllFired);
        Assert.NotNull(summaryRaised);
        Assert.Equal(4, summaryRaised!.TotalCount);
        Assert.Equal(3, summaryRaised.MatchedCount);
        Assert.Equal(["missing.corp.test"], summaryRaised.Unmatched);
        Assert.Equal(["missing.corp.test"], missing);
        Assert.Equal(["SRV01", "srv02", "SRV03"], adVm.Results.Select(r => r.Name).ToList());
        Assert.Contains("matched 3/4", adVm.Status);
        Assert.Contains("missing.corp.test", adVm.Status);

        adVm.ClearTxtFilterCommand.Execute(null);
        Assert.False(adVm.HasImportedFilter);
        Assert.False(adVm.HasUnmatchedImportedHosts);
        Assert.Empty(adVm.UnmatchedImportedHosts);
        Assert.Equal(4, adVm.Results.Count);
    }

    private sealed class FakeDirectory(IReadOnlyList<AdComputer> computers) : IServerDirectory
    {
        public Task ValidateCredentialAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<AdComputer>> FindServersAsync(string? searchBase, string? nameFilter, AdDeviceType deviceType, CancellationToken ct) =>
            Task.FromResult(computers);
        public Task<IReadOnlyList<string>> FindContainersAsync(AdDeviceType deviceType, IProgress<int>? progress, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    [Fact]
    public void Envelope_size_and_timeout_error_codes_are_recognized()
    {
        Assert.True(CimErrors.IsEnvelopeSizeCode(0x80338048u));
        Assert.False(CimErrors.IsEnvelopeSizeCode(0x80070005u));
        Assert.True(CimErrors.IsOperationTimeoutCode(0x80338029u));
        Assert.False(CimErrors.IsOperationTimeoutCode(0x80070005u));
    }

    [Fact]
    public void Custom_winrm_ports_normalize_and_persist()
    {
        Assert.Equal(5986u, AppSettings.NormalizePort(0, 5986u));
        Assert.Equal(5985u, AppSettings.NormalizePort(70000, 5985u));
        Assert.Equal(443u, AppSettings.NormalizePort(443, 5986u));
        Assert.Equal(8085u, AppSettings.NormalizePort(8085, 5985u));

        _services.Settings.WinRmHttpsPort = 6986;
        _services.Settings.WinRmHttpPort = 6985;
        _services.SaveSettings();

        using var reloaded = new AppServices(new AppPaths(_temp.FullName, _temp.FullName), _server, time: new InstantTimeProvider());
        Assert.Equal(6986, reloaded.Settings.WinRmHttpsPort);
        Assert.Equal(6985, reloaded.Settings.WinRmHttpPort);
    }

    [Fact]
    public void Update_titles_match_qfe_hotfixes_from_windows_update_history()
    {
        // Real Windows Server 2019 data: QFE reports the SSU+LCU package KB (a few numbers off the published LCU)
        // and the .NET sub-KB, while Windows Update history names the LCU and the .NET rollup.
        static DateTime D(int m, int d, int h = 12) => new(2026, m, d, h, 0, 0);
        InstalledUpdateInfo[] qfe =
        [
            new("KB5137289", "Update", D(12, 16, 0)),
            new("KB5143582", "Security Update", D(12, 16, 0)),
            new("KB5134639", "Security Update", D(12, 11, 0)),
            new("KB5131084", "Security Update", D(11, 21, 0)),
            new("KB5126650", "Security Update", D(10, 24, 0)),
            new("KB5104020", "Security Update", D(7, 25, 0)),
            new("KB5094143", "Security Update", D(6, 19, 0)),
            new("KB5082118", "Security Update", D(4, 24, 0)),
        ];
        const string Lcu12Oob = "2026-12 Cumulative Update for Windows Server 2019 for x64-based Systems (KB5143582)";
        const string Lcu12 = "2026-12 Cumulative Update for Windows Server 2019 for x64-based Systems (KB5134640)";
        const string Net12 = "2026-12 Cumulative Update for .NET Framework 3.5, 4.7.2 and 4.8 for Windows Server 2019 for x64 (KB5139772)";
        const string Lcu11 = "2026-11 Cumulative Update for Windows Server 2019 for x64-based Systems (KB5131085)";
        const string Lcu10 = "2026-10 Cumulative Update for Windows Server 2019 for x64-based Systems (KB5126651)";
        const string Lcu06 = "2026-06 Cumulative Update for Windows Server 2019 for x64-based Systems (KB5094123)";
        const string Lcu04 = "2026-04 Cumulative Update for Windows Server 2019 for x64-based Systems (KB5082123)";
        var history = new[]
        {
            (Lcu12Oob, D(12, 16, 17)), (Lcu12, D(12, 11, 15)), (Net12, D(12, 11, 15)),
            ("Security Intelligence Update for Microsoft Defender Antivirus - KB2267602 (Version 1.441.1.0)", D(12, 15)),
            (Lcu11, D(11, 21, 1)),
            ("2026-10 Cumulative Update for .NET Framework 3.5, 4.7.2 and 4.8 for Windows Server 2019 for x64 (KB5128923)", D(10, 24, 1)),
            (Lcu10, D(10, 24, 1)),
            ("2026-07 Cumulative Update for Windows Server 2019 for x64-based Systems (KB5099538)", D(7, 25, 3)),
            ("2026-07 Cumulative Update for .NET Framework 3.5, 4.7.2 and 4.8 for Windows Server 2019 for x64 (KB5102201)", D(7, 25, 3)),
            ("2026-05 Cumulative Update for .NET Framework 3.5, 4.7.2 and 4.8 for Windows Server 2019 for x64 (KB5088864)", D(6, 19, 19)),
            (Lcu06, D(6, 19, 19)),
            (Lcu04, D(4, 24, 19)),
            ("2026-04 Cumulative Update for .NET Framework 3.5, 4.7.2 and 4.8 for Windows Server 2019 for x64 (KB5084066)", D(4, 24, 19)),
            (Lcu12, D(12, 11, 16)), // logged twice
        }.Select(h => UpdateTitleCandidate.Create(null, h.Item1, UpdateTitleSource.WindowsUpdateHistory, installedAt: h.Item2));

        var map = UpdateTitleMatcher.Match(qfe, history);

        Assert.Equal(Net12, map["KB5137289"]);
        Assert.Equal(Lcu12Oob, map["KB5143582"]);
        Assert.Equal(Lcu12, map["KB5134639"]);
        Assert.Equal(Lcu11, map["KB5131084"]);
        Assert.Equal(Lcu10, map["KB5126650"]);
        Assert.False(map.ContainsKey("KB5104020")); // two same-day candidates, KB not close to either: ambiguous
        Assert.Equal(Lcu06, map["KB5094143"]);
        Assert.Equal(Lcu04, map["KB5082118"]);
    }

    [Fact]
    public void Update_titles_prefer_installed_sccm_rows_for_exact_kb()
    {
        InstalledUpdateInfo[] qfe = [new("KB5143584", "Security Update", new DateTime(2026, 12, 10)), new("KB5140001", "Update", null)];
        var map = UpdateTitleMatcher.Match(qfe,
        [
            UpdateTitleCandidate.Create("5143584", "2026-12 Cumulative Update for Windows 11 (KB5143584)", UpdateTitleSource.SccmUpdatesStore, installed: false),
            UpdateTitleCandidate.Create("5143584", "2026-12 Cumulative Update for Windows Server 2022 (KB5143584)", UpdateTitleSource.SccmUpdatesStore),
            UpdateTitleCandidate.Create("KB5140001", "2026-12 Servicing Stack Update", UpdateTitleSource.SccmClientSdk),
            UpdateTitleCandidate.Create("51400010", "Prefix collision (KB51400010)", UpdateTitleSource.SccmUpdatesStore),
        ]);
        Assert.Equal("2026-12 Cumulative Update for Windows Server 2022 (KB5143584)", map["KB5143584"]);
        Assert.Equal("2026-12 Servicing Stack Update", map["KB5140001"]);
    }

    [Fact]
    public void Installed_history_covers_os_dotnet_and_servicing_stack_without_duplicates()
    {
        var payload = string.Join('\n',
        [
            "2026-12-16 17:10:00\t2026-12 Cumulative Update for Windows Server 2019 for x64-based Systems (KB5143582)",
            "2026-12-16 17:05:00\t2026-12 Cumulative Update for .NET Framework 3.5, 4.7.2 and 4.8 for Windows Server 2019 for x64 (KB5139772)",
            "2026-12-15 09:00:00\tSecurity Intelligence Update for Microsoft Defender Antivirus - KB2267602 (Version 1.441.1.0)",
            "2026-12-11 15:20:00\t2026-12 Cumulative Update for Windows Server 2019 for x64-based Systems (KB5134640)",
            "2026-12-11 15:00:00\tServicing Stack Update (10.0.17763.9623.1.1)",
        ]);
        var candidates = UpdateTitleMatcher.ParseHistoryPayload(payload);
        Assert.Equal(4, candidates.Count); // Defender KB2267602 filtered out

        InstalledUpdateInfo[] qfe =
        [
            new("KB5137289", "Update", new DateTime(2026, 12, 16)),           // .NET sub-KB covered by KB5139772 rollup
            new("KB5143582", "Security Update", new DateTime(2026, 12, 16)),  // exact OS OOB
            new("KB5134639", "Security Update", new DateTime(2026, 12, 11)),  // SSU+LCU neighbour of KB5134640
            new("KB5000123", "Security Update", new DateTime(2026, 10, 1)),   // older manual QFE hotfix
        ];

        var merged = UpdateTitleMatcher.BuildInstalledHistory(qfe, candidates, maxCount: 15);

        Assert.Equal(5, merged.Count);
        Assert.Contains(merged, u => u.HotFixId == "KB5143582" && u.Description == "OS Update");
        Assert.Contains(merged, u => u.HotFixId == "KB5139772" && u.Description == ".NET Framework" && u.DisplayTitle.Contains(".NET Framework"));
        Assert.Contains(merged, u => u.HotFixId == "SSU" && u.Description == "Servicing Stack" && u.DisplayTitle.Contains("Servicing Stack"));
        Assert.Contains(merged, u => u.HotFixId == "KB5134640" && u.Description == "OS Update");
        Assert.Contains(merged, u => u.HotFixId == "KB5000123" && u.Description == "Security Update");
        // No duplicate rows for the .NET sub-KB or the SSU+LCU neighbour KB:
        Assert.DoesNotContain(merged, u => u.HotFixId == "KB5137289");
        Assert.DoesNotContain(merged, u => u.HotFixId == "KB5134639");

        // Store UWP .NET.Native packages are filtered out, and narrow pure-CIM windows merge overlapping QFE dates.
        Assert.True(UpdateTitleMatcher.IsNoiseTitle("9NBLGGH1HX9G-Microsoft.NET.Native.Runtime.1.1"));
        var windows = CimServerConnection.BuildHistoryWindows(qfe, new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc), maxWindows: 6);
        Assert.Equal(2, windows.Count); // Dec 11 + Dec 16 merge into the 28-day window; Oct 1 forms a second narrow window.
        Assert.All(windows, w => Assert.True(w.ToUtc > w.FromUtc));
    }

    [Fact]
    public void Offline_kb_catalog_resolves_old_server_patches_and_yields_to_live_titles()
    {
        Assert.True(KnownWindowsUpdateCatalog.Count >= 900, $"Expected embedded KB catalog with >= 900 entries, got {KnownWindowsUpdateCatalog.Count}");
        Assert.True(KnownWindowsUpdateCatalog.TryGetTitle("KB3206632", out var s2016));
        Assert.Contains("Windows Server 2016", s2016);
        Assert.True(KnownWindowsUpdateCatalog.TryGetTitle("KB5005112", out var ssu2019));
        Assert.Contains("Servicing Stack", ssu2019);

        // Old KBs with no live EventLog/WUA/SCCM candidates still get full titles + categories from the embedded catalog.
        InstalledUpdateInfo[] oldQfe =
        [
            new("KB3206632", "Security Update", new DateTime(2016, 12, 15)),
            new("KB5005112", "Update", new DateTime(2021, 8, 12)),
            new("KB9999999", "Security Update", new DateTime(2027, 1, 15)), // unknown future KB
        ];
        var liveOverride = new[]
        {
            UpdateTitleCandidate.Create("3206632", "Live Server Title for KB3206632", UpdateTitleSource.WindowsUpdateHistory,
                installedAt: new DateTime(2016, 12, 15, 10, 0, 0)),
        };

        // Live match takes precedence over embedded catalog; catalog fills in KB5005112; future KB stays unmatched.
        var matched = UpdateTitleMatcher.Match(oldQfe, liveOverride);
        Assert.Equal("Live Server Title for KB3206632", matched["KB3206632"]);
        Assert.Contains("Servicing Stack", matched["KB5005112"]);
        Assert.False(matched.ContainsKey("KB9999999"));

        var history = UpdateTitleMatcher.BuildInstalledHistory(oldQfe, [], maxCount: 15);
        Assert.Contains(history, u => u.HotFixId == "KB3206632" && u.Description == "OS Update" && u.DisplayTitle.Contains("Windows Server 2016"));
        Assert.Contains(history, u => u.HotFixId == "KB5005112" && u.Description == "Servicing Stack" && u.DisplayTitle.Contains("Servicing Stack"));
        Assert.Contains(history, u => u.HotFixId == "KB9999999" && u.Description == "Security Update" && string.IsNullOrEmpty(u.Title));
    }

    [Fact]
    public async Task Scan_enriches_recent_installed_updates_with_extended_sccm_titles()
    {
        Assert.Equal("5143584", CimServerConnection.ExtractArticleId("KB5143584"));
        Assert.Equal("5137287", CimServerConnection.ExtractArticleId("kb5137287"));
        Assert.Equal("", CimServerConnection.ExtractArticleId("KB5143584' OR '1'='1"));

        _server.InstalledUpdates =
        [
            new("KB5143584", "Security Update", new DateTime(2026, 12, 10)),
            new("KB5137287", "Security Update", new DateTime(2026, 12, 8)),
            new("KB9999999", "Update", new DateTime(2026, 11, 1)),
        ];
        _server.UpdateTitlesByKb["KB5143584"] = "2026-12 Cumulative Update for Windows Server 2022 (KB5143584)";
        _server.UpdateTitlesByKb["KB5137287"] = "2026-12 Cumulative Update for .NET Framework 3.5 and 4.8 (KB5137287)";

        var status = await _services.Operations.ScanAsync(_server.Host, default);

        Assert.Equal(3, status.RecentInstalledUpdates!.Count);
        Assert.Equal("2026-12 Cumulative Update for Windows Server 2022 (KB5143584)", status.RecentInstalledUpdates[0].DisplayTitle);
        Assert.Equal("2026-12 Cumulative Update for .NET Framework 3.5 and 4.8 (KB5137287)", status.RecentInstalledUpdates[1].DisplayTitle);
        Assert.Equal("Update", status.RecentInstalledUpdates[2].DisplayTitle); // fallback to QFE Description
    }

    [Fact]
    public void Cache_is_scoped_to_domain_and_user()
    {
        var p = _services.Paths;
        var path = p.AdCacheFile("corp.test", "admin");
        Assert.Equal(path, p.AdCacheFile("CORP.test", "Admin"));
        Assert.NotEqual(path, p.AdCacheFile("corp.test", "other"));
        Assert.NotEqual(path, p.AdCacheFile("other.test", "admin"));
    }

    [Fact]
    public async Task Cancel_returns_even_during_blocked_connection_setup()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var directory = new AdServerDirectory(() =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException("No network access in this test");
        });
        using var cts = new CancellationTokenSource();
        var search = directory.FindContainersAsync(AdDeviceType.Servers, null, cts.Token);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search.WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally { release.Set(); }
    }

    private sealed class InlineProgress(Action<OperationProgress> report) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => report(value);
    }

    private sealed class TestDialogs : IUiDialogs
    {
        public string? Warning { get; private set; }
        public bool Confirm(string title, string text) => true;
        public void ShowError(string text) => Warning = text;
        public string? AskText(string title, string prompt, string initial = "") => throw new NotSupportedException();
        public string? PickSaveFile(string defaultName, string filter) => throw new NotSupportedException();
        public string? PickOpenFile(string filter) => throw new NotSupportedException();
        public void ShowServerDetail(ServerRowViewModel row) => throw new NotSupportedException();
        public void ShowAdBrowser(MainViewModel main) => throw new NotSupportedException();
    }

    [Fact]
    public void CompletedRowProgress_DoesNotOverwriteTheFinalResult()
    {
        var row = new ServerRowViewModel("srv01.corp.test");
        var progress = new MainViewModel.RowProgress(row);

        progress.Report(new OperationProgress("Installing: 0/1 done", 40, [FakeServer.Update("KB5143584", Installing, 40)]));
        Assert.Equal("Installing: 0/1 done", row.Message);
        Assert.Equal(40, row.Progress);

        // The job applies its final scan, then a report that was still queued for the UI arrives.
        progress.Complete();
        row.Cve2026105519Text = "Yes";
        row.Message = "Online, boot 12/21/2026 10:50 AM";
        progress.Report(new OperationProgress("Online after restart", 100, [FakeServer.Update("KB5143584", InstallComplete, 100)]));

        Assert.Equal("Yes", row.Cve2026105519Text);
        Assert.Equal("Online, boot 12/21/2026 10:50 AM", row.Message);
        Assert.Equal(40, row.Progress);
    }
}
