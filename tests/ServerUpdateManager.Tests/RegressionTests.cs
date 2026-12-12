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
}
