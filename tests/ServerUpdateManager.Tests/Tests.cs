using System.Collections.Concurrent;
using ServerUpdateManager.Core.Directory;
using ServerUpdateManager.Core.Jobs;
using ServerUpdateManager.Core.Models;
using ServerUpdateManager.Core.Remoting;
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

        var progress = new List<OperationProgress>();
        var result = await Ops(s).InstallAllAsync(s.Host, new SyncProgress<OperationProgress>(progress.Add), CancellationToken.None);

        Assert.Single(s.InstallCalls);
        Assert.Equal(["KB1", "KB2", "KB3"], s.InstallCalls[0].Order());
        Assert.Equal(3, result.Requested);
        Assert.Equal(1, result.Installed);   // KB2 left the list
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
}
