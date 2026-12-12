using System.Collections.Concurrent;
using System.IO;
using ServerUpdateManager.Core.Directory;
using ServerUpdateManager.Core.Jobs;
using ServerUpdateManager.Core.Models;
using ServerUpdateManager.Core.Remoting;
using ServerUpdateManager.Core.Storage;
using static ServerUpdateManager.Core.Models.UpdateEvaluationState;

namespace ServerUpdateManager.Tests;

public class JobRunnerTests
{
    [Fact]
    public async Task Sequential_runs_one_at_a_time_in_order()
    {
        var order = new ConcurrentQueue<string>();
        var running = 0;
        var maxSeen = 0;

        await JobRunner.RunAsync(["a", "b", "c"], new JobOptions(ExecutionMode.Sequential, 10, false), async (s, ct) =>
        {
            var now = Interlocked.Increment(ref running);
            maxSeen = Math.Max(maxSeen, now);
            order.Enqueue(s);
            await Task.Delay(20, ct);
            Interlocked.Decrement(ref running);
        }, null, CancellationToken.None);

        Assert.Equal(["a", "b", "c"], order.ToArray());
        Assert.Equal(1, maxSeen);
    }

    [Fact]
    public async Task Parallel_respects_limit()
    {
        var running = 0;
        var maxSeen = 0;
        var items = Enumerable.Range(1, 12).Select(i => $"s{i}").ToList();

        var result = await JobRunner.RunAsync(items, new JobOptions(ExecutionMode.Parallel, 3, false), async (s, ct) =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref maxSeen, now);
            await Task.Delay(30, ct);
            Interlocked.Decrement(ref running);
        }, null, CancellationToken.None);

        Assert.Equal(3, maxSeen);
        Assert.All(result.Values, o => Assert.Equal(JobItemOutcome.Succeeded, o));
    }

    [Fact]
    public async Task Stop_on_error_skips_the_rest_in_sequence()
    {
        var result = await JobRunner.RunAsync(["a", "b", "c"], new JobOptions(ExecutionMode.Sequential, 1, true), (s, ct) =>
            s == "b" ? throw new InvalidOperationException("boom") : Task.CompletedTask, null, CancellationToken.None);

        Assert.Equal(JobItemOutcome.Succeeded, result["a"]);
        Assert.Equal(JobItemOutcome.Failed, result["b"]);
        Assert.Equal(JobItemOutcome.Skipped, result["c"]);
    }

    [Fact]
    public async Task Without_stop_on_error_everything_runs()
    {
        var result = await JobRunner.RunAsync(["a", "b", "c"], new JobOptions(ExecutionMode.Sequential, 1, false), (s, ct) =>
            s == "a" ? throw new InvalidOperationException("boom") : Task.CompletedTask, null, CancellationToken.None);

        Assert.Equal(JobItemOutcome.Failed, result["a"]);
        Assert.Equal(JobItemOutcome.Succeeded, result["c"]);
    }

    [Fact]
    public async Task Cancel_marks_running_as_canceled_and_waiting_as_skipped()
    {
        using var cts = new CancellationTokenSource();
        var result = await JobRunner.RunAsync(["a", "b"], new JobOptions(ExecutionMode.Sequential, 1, false), async (s, ct) =>
        {
            cts.Cancel();
            await Task.Delay(1000, ct);
        }, null, cts.Token);

        Assert.Equal(JobItemOutcome.Canceled, result["a"]);
        Assert.Equal(JobItemOutcome.Skipped, result["b"]);
    }

    [Fact]
    public async Task Per_item_cancel_only_cancels_selected_server()
    {
        var locks = new ServerLockManager();
        var tokens = locks.TryAcquire(["srv1", "srv2"]);

        var result = await JobRunner.RunAsync(["srv1", "srv2"], new JobOptions(ExecutionMode.Parallel, 2, false), async (s, ct) =>
        {
            if (s == "srv1")
            {
                locks.Cancel(["srv1"]);
                await Task.Delay(1000, ct);
            }
            else
            {
                await Task.Delay(20, ct);
            }
        }, (s, _, _) => locks.Release(s, tokens[s]), s => tokens[s]);

        Assert.Equal(JobItemOutcome.Canceled, result["srv1"]);
        Assert.Equal(JobItemOutcome.Succeeded, result["srv2"]);
        Assert.Equal(0, locks.LockedCount);
    }

    [Fact]
    public void ServerLockManager_locks_only_acquired_hosts_and_protects_reacquired_locks()
    {
        var locks = new ServerLockManager();
        var job1 = locks.TryAcquire(["srv1", "srv2"]);
        Assert.Equal(2, job1.Count);
        Assert.True(locks.IsLocked("srv1"));
        Assert.True(locks.IsLocked("srv2"));

        // Second job targeting srv1 (busy) and srv3 (free) only acquires srv3.
        var job2 = locks.TryAcquire(["srv1", "srv3"]);
        Assert.Single(job2);
        Assert.True(job2.ContainsKey("srv3"));
        Assert.Equal(3, locks.LockedCount);

        // Release srv1 from job1, then reacquire it in job3.
        Assert.True(locks.Release("srv1", job1["srv1"]));
        var job3 = locks.TryAcquire(["srv1"]);
        Assert.Single(job3);

        // Stale release from job1 must NOT unlock job3's lock on srv1.
        Assert.False(locks.Release("srv1", job1["srv1"]));
        Assert.True(locks.IsLocked("srv1"));

        // Clean up remaining locks.
        Assert.True(locks.Release("srv1", job3["srv1"]));
        Assert.True(locks.Release("srv2", job1["srv2"]));
        Assert.True(locks.Release("srv3", job2["srv3"]));
        Assert.Equal(0, locks.LockedCount);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current) { }
    }
}

public class ServerOperationsTests
{
    private static ServerOperations Ops(FakeServer s, InstantTimeProvider? time = null) =>
        new(s, () => new AppSettings { InstallPollSeconds = 20, InstallTimeoutMinutes = 120, RebootTimeoutMinutes = 20 }, time ?? new InstantTimeProvider());

    [Fact]
    public async Task Installs_all_offered_updates_and_waits_until_done()
    {
        var s = new FakeServer();
        s.UpdateSnapshots.Enqueue([FakeServer.Update("KB1", Available), FakeServer.Update("KB2", None), FakeServer.Update("KB3", Error)]);
        s.UpdateSnapshots.Enqueue([FakeServer.Update("KB1", Downloading, 50), FakeServer.Update("KB2", Installing), FakeServer.Update("KB3", WaitInstall)]);
        s.UpdateSnapshots.Enqueue([FakeServer.Update("KB1", PendingSoftReboot), FakeServer.Update("KB3", Error)]);

        s.ConfirmedIds.Add("KB2");
        var progress = new List<OperationProgress>();
        var result = await Ops(s).InstallAllAsync(s.Host, new SyncProgress<OperationProgress>(progress.Add), CancellationToken.None);

        Assert.Single(s.InstallCalls);
        Assert.Equal(["KB1", "KB2", "KB3"], s.InstallCalls[0].Order());
        Assert.Equal(3, result.Requested);
        Assert.Equal(1, result.Installed);   // KB2 confirmed installed
        Assert.Equal(1, result.NeedReboot);  // KB1
        Assert.Equal(1, result.Failed);      // KB3
        Assert.False(result.TimedOut);
        Assert.Equal(100, progress.Last().Percent);
        Assert.False(s.Restarted);
    }

    [Fact]
    public async Task Nothing_to_install_does_not_call_install()
    {
        var s = new FakeServer();
        s.UpdateSnapshots.Enqueue([FakeServer.Update("KB1", PendingSoftReboot)]);

        var result = await Ops(s).InstallAllAsync(s.Host, null, CancellationToken.None);

        Assert.Empty(s.InstallCalls);
        Assert.Equal(1, result.NeedReboot);
    }

    [Fact]
    public async Task Install_error_from_client_is_reported()
    {
        var s = new FakeServer { InstallReturnValue = 0x87D00664 };
        s.UpdateSnapshots.Enqueue([FakeServer.Update("KB1", Available)]);

        var ex = await Assert.ThrowsAsync<RemoteOperationException>(() => Ops(s).InstallAllAsync(s.Host, null, CancellationToken.None));
        Assert.Contains("87D00664", ex.Message);
    }

    [Fact]
    public async Task Install_times_out_when_client_never_finishes()
    {
        var s = new FakeServer();
        s.UpdateSnapshots.Enqueue([FakeServer.Update("KB1", Available)]);
        s.UpdateSnapshots.Enqueue([FakeServer.Update("KB1", Downloading, 10)]);

        var result = await Ops(s).InstallAllAsync(s.Host, null, CancellationToken.None);

        Assert.True(result.TimedOut);
    }

    [Fact]
    public async Task Blocked_update_ends_the_wait()
    {
        var s = new FakeServer();
        s.UpdateSnapshots.Enqueue([FakeServer.Update("KB1", Available)]);
        s.UpdateSnapshots.Enqueue([FakeServer.Update("KB1", WaitServiceWindow)]);

        var result = await Ops(s).InstallAllAsync(s.Host, null, CancellationToken.None);

        Assert.Equal(1, result.Blocked);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public async Task Restart_waits_for_new_boot_time()
    {
        var s = new FakeServer();
        var oldBoot = new DateTime(2026, 12, 1);
        s.BootTimes.Enqueue(oldBoot);                    // before restart
        s.BootTimes.Enqueue(oldBoot);                    // still up, not yet rebooted
        s.BootTimes.Enqueue(new DateTime(2026, 12, 11)); // back
        s.FailConnectTimes = 0;

        var boot = await Ops(s).RestartAndWaitAsync(s.Host, "test", null, CancellationToken.None);

        Assert.True(s.Restarted);
        Assert.Equal(new DateTime(2026, 12, 11), boot);
    }

    [Fact]
    public async Task Restart_times_out_when_server_never_comes_back()
    {
        var s = new FakeServer();
        var ops = Ops(s);
        var task = ops.RestartAndWaitAsync(s.Host, "test", null, CancellationToken.None);
        // after the restart call every connection fails
        s.FailConnectTimes = int.MaxValue;

        await Assert.ThrowsAsync<RemoteOperationException>(() => task);
    }

    [Fact]
    public async Task Scan_without_ccm_client_skips_updates()
    {
        var s = new FakeServer { CcmExecState = null };
        s.UpdateSnapshots.Enqueue([FakeServer.Update("KB1", Available)]);

        var status = await Ops(s).ScanAsync(s.Host, CancellationToken.None);

        Assert.False(status.ConfigMgrClientPresent);
        Assert.Empty(status.Updates);
    }

    [Fact]
    public async Task Install_retries_error_update_with_grace_poll()
    {
        var s = new FakeServer();
        s.UpdateSnapshots.Enqueue([FakeServer.Update("KB1", Error)]);
        s.UpdateSnapshots.Enqueue([FakeServer.Update("KB1", Error)]);       // 1st poll: client has not picked it up yet
        s.UpdateSnapshots.Enqueue([FakeServer.Update("KB1", Installing)]);  // 2nd poll: now running
        s.ConfirmedIds.Add("KB1");
        s.UpdateSnapshots.Enqueue([]);                                       // 3rd poll: installed

        var result = await Ops(s).InstallAllAsync(s.Host, null, CancellationToken.None);

        Assert.Equal(1, result.Installed);
        Assert.Equal(0, result.Failed);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public async Task Install_reconnects_after_transient_poll_error()
    {
        var s = new FakeServer();
        s.UpdateSnapshots.Enqueue([FakeServer.Update("KB1", Available)]);
        s.ConfirmedIds.Add("KB1");
        s.UpdateSnapshots.Enqueue([]);

        var ops = Ops(s);
        // Trigger a transient failure on the first poll after initial check
        s.InstallReturnValue = 0;
        var initialGet = true;
        var wrapper = new TransientPollServer(s, () =>
        {
            if (initialGet) { initialGet = false; return false; }
            return true;
        });

        var result = await new ServerOperations(wrapper, () => new AppSettings { InstallPollSeconds = 1, InstallTimeoutMinutes = 5 }, new InstantTimeProvider())
            .InstallAllAsync(s.Host, null, CancellationToken.None);

        Assert.Equal(1, result.Installed);
        Assert.Equal(2, s.ConnectCount);
    }

    [Fact]
    public async Task GetRebootStatus_returns_transport_and_status()
    {
        var s = new FakeServer { Reboot = new RebootStatus(true, false, null, false, false, false) };

        var res = await Ops(s).GetRebootStatusAsync(s.Host, CancellationToken.None);

        Assert.Equal(WinRmTransport.Https, res.Transport);
        Assert.True(res.Reboot.IsPending);
    }

    [Fact]
    public async Task Scan_skips_iis_check_when_disabled()
    {
        var s = new FakeServer { IisState = "Running" };

        var status = await Ops(s).ScanAsync(s.Host, CancellationToken.None);

        Assert.False(s.IisQueried);
        Assert.Null(status.IisInstalled);
    }

    [Fact]
    public async Task Scan_evaluates_selected_cve_patches_and_requires_reboot_for_105519()
    {
        var s = new FakeServer
        {
            InstalledUpdates =
            [
                new("KB5133464", "Security Update", new DateTime(2026, 12, 8)), // Dec 8 Server 2022 OS (IIS2Bleed)
                new("KB5139776", "Security Update", new DateTime(2026, 12, 8)), // Dec 8 Server 2022 .NET (NemesIIS)
                new("KB5143584", "Security Update", new DateTime(2026, 12, 10)), // Dec 10 Server 2022 OOB (CVE-2026-105519)
            ],
            Reboot = new RebootStatus(true, false, null, false, false, false), // Reboot still pending!
        };
        s.BootTimes.Enqueue(new DateTime(2026, 12, 1)); // Booted before Dec 10 install

        var ops = new ServerOperations(s, () => new AppSettings
        {
            CheckIis2Bleed = true,
            CheckNemesIis = true,
            CheckCve2026105519 = true,
        }, new InstantTimeProvider());

        var beforeReboot = await ops.ScanAsync(s.Host, CancellationToken.None);
        Assert.Equal(PatchResult.Yes, beforeReboot.CvePatches!.Iis2BleedPatched);
        Assert.Equal(PatchResult.Yes, beforeReboot.CvePatches.NemesIisPatched);
        Assert.Equal(PatchResult.No, beforeReboot.CvePatches.Cve2026105519Patched); // Not rebooted yet!

        // After restart: no pending reboot and LastBootUpTime >= Dec 10
        s.Reboot = RebootStatus.NotPending;
        s.BootTimes.Enqueue(new DateTime(2026, 12, 11, 1, 0, 0));

        var afterReboot = await ops.ScanAsync(s.Host, CancellationToken.None);
        Assert.Equal(PatchResult.Yes, afterReboot.CvePatches!.Iis2BleedPatched);
        Assert.Equal(PatchResult.Yes, afterReboot.CvePatches.NemesIisPatched);
        Assert.Equal(PatchResult.Yes, afterReboot.CvePatches.Cve2026105519Patched);
    }

    [Fact]
    public void CvePatchEvaluator_dec10_oob_also_satisfies_iis2bleed_and_missing_evidence_returns_unknown()
    {
        var os = new OperatingSystemInfo("Windows Server 2022", "10.0.20348", new DateTime(2026, 12, 11));
        var res = CvePatchEvaluator.Evaluate(
            [new("KB5143584", "Security Update", new DateTime(2026, 12, 10))],
            os, RebootStatus.NotPending,
            checkIis2Bleed: true, checkNemesIis: true, checkCve2026105519: true);

        Assert.Equal(PatchResult.Yes, res.Iis2BleedPatched);    // Dec 10 OOB supersedes Dec 8 OS update
        Assert.Equal(PatchResult.Unknown, res.NemesIisPatched);
        Assert.Equal(PatchResult.Yes, res.Cve2026105519Patched);
    }

    [Fact]
    public async Task Scan_returns_last_5_installed_updates()
    {
        var s = new FakeServer
        {
            InstalledUpdates =
            [
                new("KB1", "Update", new DateTime(2026, 1, 10)),
                new("KB2", "Security Update", new DateTime(2026, 6, 15)),
                new("KB3", "Security Update", new DateTime(2026, 12, 1)),
                new("KB4", "Update", new DateTime(2026, 9, 20)),
                new("KB5", "Security Update", new DateTime(2026, 11, 12)),
                new("KB6", "Security Update", new DateTime(2026, 10, 5)),
            ],
        };

        var status = await Ops(s).ScanAsync(s.Host, CancellationToken.None);

        Assert.NotNull(status.RecentInstalledUpdates);
        Assert.Equal(5, status.RecentInstalledUpdates!.Count);
        Assert.Equal(["KB3", "KB5", "KB6", "KB4", "KB2"], status.RecentInstalledUpdates.Select(u => u.HotFixId));
    }

    [Fact]
    public void ParseHotFixDate_handles_us_iso_filetime_and_empty()
    {
        Assert.Equal(new DateTime(2026, 12, 11), Cim.ParseHotFixDate("12/11/2026"));
        Assert.Equal(new DateTime(2026, 5, 4), Cim.ParseHotFixDate("5/4/2026"));
        Assert.Equal(new DateTime(2026, 11, 20), Cim.ParseHotFixDate("2026-11-20"));
        var expectedUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var hex = expectedUtc.ToFileTimeUtc().ToString("x16");
        Assert.Equal(expectedUtc.ToLocalTime(), Cim.ParseHotFixDate(hex));
        Assert.Null(Cim.ParseHotFixDate(""));
        Assert.Null(Cim.ParseHotFixDate(null));
    }

    [Fact]
    public async Task Scan_detects_iis_when_enabled()
    {
        var s = new FakeServer { IisState = "Running" };
        var ops = new ServerOperations(s, () => new AppSettings { DetectIis = true }, new InstantTimeProvider());

        var status = await ops.ScanAsync(s.Host, CancellationToken.None);

        Assert.True(s.IisQueried);
        Assert.True(status.IisInstalled);
        Assert.Equal("Running", status.IisServiceState);
    }

    [Fact]
    public async Task TriggerScan_and_Install_fail_clearly_when_ccm_stopped()
    {
        var s = new FakeServer { CcmExecState = "Stopped" };

        var ex1 = await Assert.ThrowsAsync<RemoteOperationException>(() => Ops(s).TriggerUpdateScanAsync(s.Host, CancellationToken.None));
        var ex2 = await Assert.ThrowsAsync<RemoteOperationException>(() => Ops(s).InstallAllAsync(s.Host, null, CancellationToken.None));

        Assert.Contains("Stopped", ex1.Message);
        Assert.Contains("Stopped", ex2.Message);
    }

    [Fact]
    public void Local_fallback_scripts_escape_quotes_safely()
    {
        var installScript = CimServerConnection.BuildInstallUpdatesScript(["id'1", "id2"]);
        Assert.Contains("'id''1','id2'", installScript);
        Assert.Contains("CCM_SoftwareUpdatesManager", installScript);

        var scanScript = CimServerConnection.BuildTriggerScheduleScript("{00000000-0000-0000-0000-000000000113}");
        Assert.Contains("SMS_Client", scanScript);
        Assert.Contains("{00000000-0000-0000-0000-000000000113}", scanScript);
    }

    private sealed class TransientPollServer(FakeServer inner, Func<bool> shouldFailOnce) : IRemoteServerService, IServerConnection
    {
        private bool _failed;
        public string Host => inner.Host;
        public WinRmTransport Transport => inner.Transport;
        public async Task<IServerConnection> ConnectAsync(string host, CancellationToken ct)
        {
            await inner.ConnectAsync(host, ct);
            return this;
        }
        public Task<OperatingSystemInfo> GetOperatingSystemAsync(CancellationToken ct) => inner.GetOperatingSystemAsync(ct);
        public Task<string?> GetCcmExecStateAsync(CancellationToken ct) => inner.GetCcmExecStateAsync(ct);
        public Task<string?> GetIisStateAsync(CancellationToken ct) => inner.GetIisStateAsync(ct);
        public Task<IReadOnlyList<SoftwareUpdateInfo>> GetUpdatesAsync(CancellationToken ct)
        {
            if (!_failed && shouldFailOnce())
            {
                _failed = true;
                throw new RemoteOperationException("transient drop");
            }
            return inner.GetUpdatesAsync(ct);
        }
        public Task<IReadOnlySet<string>> GetInstalledUpdateIdsAsync(CancellationToken ct) => inner.GetInstalledUpdateIdsAsync(ct);
        public Task<IReadOnlyList<InstalledUpdateInfo>> GetRecentInstalledUpdatesAsync(int count, CancellationToken ct) =>
            inner.GetRecentInstalledUpdatesAsync(count, ct);
        public Task<uint> InstallUpdatesAsync(IReadOnlyCollection<string> updateIds, CancellationToken ct) => inner.InstallUpdatesAsync(updateIds, ct);
        public Task<RebootStatus> GetRebootStatusAsync(CancellationToken ct) => inner.GetRebootStatusAsync(ct);
        public Task RestartAsync(string comment, CancellationToken ct) => inner.RestartAsync(comment, ct);
        public Task TriggerScheduleAsync(string scheduleId, CancellationToken ct) => inner.TriggerScheduleAsync(scheduleId, ct);
        public void Dispose() => inner.Dispose();
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

public class ModelTests
{
    [Fact]
    public void Pending_file_rename_alone_is_not_a_pending_reboot()
    {
        var r = new RebootStatus(false, false, null, false, false, true);
        Assert.False(r.IsPending);
        Assert.Contains("PendingFileRename (info)", r.Reasons);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void Any_real_source_means_pending(bool ccm, bool cbs, bool wu)
    {
        Assert.True(new RebootStatus(ccm, false, null, cbs, wu, false).IsPending);
    }

    [Fact]
    public void Ad_container_is_parent_of_dn()
    {
        var c = new AdComputer("SRV01", "", "Windows Server 2022", "", "CN=SRV01,OU=Servers,DC=corp,DC=test", null, "");
        Assert.Equal("OU=Servers,DC=corp,DC=test", c.Container);
        Assert.Equal("SRV01", c.HostName);
    }

    [Fact]
    public void Ad_container_handles_escaped_comma_in_cn()
    {
        var c = new AdComputer("Web, 01", "", "Windows Server 2022", "", @"CN=Web\, 01,OU=Servers,DC=corp,DC=test", null, "");
        Assert.Equal("OU=Servers,DC=corp,DC=test", c.Container);
    }

    [Fact]
    public void Verifying_state_display_text_is_english()
    {
        Assert.Equal("Verifying", Verifying.ToDisplayText());
    }
}

public class CimErrorsTests
{
    [Theory]
    [InlineData(12045u, true)]
    [InlineData(0x80072F0Du, true)]  // HRESULT for 12045 (ERROR_WINHTTP_SECURE_INVALID_CA)
    [InlineData(1326u, true)]
    [InlineData(0x8007052Eu, true)]  // HRESULT for 1326 (ERROR_LOGON_FAILURE)
    [InlineData(0x80070005u, true)]  // E_ACCESSDENIED
    [InlineData(12029u, false)]      // ERROR_WINHTTP_CANNOT_CONNECT (should allow fallback)
    public void Cert_and_auth_codes_match_both_win32_and_hresult(uint code, bool expected)
    {
        Assert.Equal(expected, CimErrors.IsCertificateOrAuthCode(code));
    }
}

public class GroupStoreTests
{
    [Fact]
    public void Import_throws_on_invalid_json_without_creating_broken_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sum-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "bad.json");
            File.WriteAllText(file, "{ not valid json");

            Assert.Throws<InvalidDataException>(() => GroupStore.Import(file));
            Assert.False(File.Exists(file + ".broken"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Import_sanitizes_null_fields_and_assigns_new_ids()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sum-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "groups.json");
            var oldId = Guid.NewGuid();
            File.WriteAllText(file, $"[{{\"Id\":\"{oldId}\",\"Name\":null,\"Servers\":null}}, null]");

            var groups = GroupStore.Import(file);

            var g = Assert.Single(groups);
            Assert.NotEqual(oldId, g.Id);
            Assert.NotNull(g.Name);
            Assert.NotNull(g.Servers);
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class LdapFilterTests
{
    [Fact]
    public void No_name_filter_gives_server_filter()
    {
        Assert.Equal("(&(objectCategory=computer)(operatingSystem=*Server*)(!(userAccountControl:1.2.840.113556.1.4.803:=2)))",
            AdServerDirectory.BuildFilter(null));
    }

    [Fact]
    public void Name_filter_is_wrapped_and_escaped()
    {
        var f = AdServerDirectory.BuildFilter("sql(1)");
        Assert.EndsWith("(name=*sql\\281\\29*))", f);
    }

    [Fact]
    public void User_wildcard_is_kept()
    {
        Assert.EndsWith("(name=web*))", AdServerDirectory.BuildFilter("web*"));
    }

    [Fact]
    public void Workstation_filter_matches_windows_10_and_11()
    {
        var f = AdServerDirectory.BuildFilter(null, AdDeviceType.Workstations);
        Assert.Contains("(operatingSystem=*Windows 10*)", f);
        Assert.Contains("(operatingSystem=*Windows 11*)", f);
        Assert.DoesNotContain("*Server*", f);
    }

    [Fact]
    public void All_devices_filter_has_no_os_restriction()
    {
        var f = AdServerDirectory.BuildFilter(null, AdDeviceType.All);
        Assert.Contains("(objectCategory=computer)", f);
        Assert.DoesNotContain("operatingSystem=", f);
    }
}
