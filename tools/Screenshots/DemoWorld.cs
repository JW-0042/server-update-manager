using System.Security;
using ServerUpdateManager.Core.Directory;
using ServerUpdateManager.Core.Models;
using ServerUpdateManager.Core.Remoting;

namespace ServerUpdateManager.Screenshots;

/// <summary>
/// A clock that runs <see cref="Factor"/> times faster than real time, so the real install and restart
/// workflows (10 s polls, 15 s restart probes, 30 s settle time) finish in a few seconds.
/// </summary>
internal sealed class FastTimeProvider(double factor) : TimeProvider
{
    private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
    private readonly global::System.Diagnostics.Stopwatch _watch = global::System.Diagnostics.Stopwatch.StartNew();

    public double Factor { get; } = factor;

    public override DateTimeOffset GetUtcNow() => _start + _watch.Elapsed * Factor;

    private TimeSpan Scale(TimeSpan t) =>
        t == Timeout.InfiniteTimeSpan || t <= TimeSpan.Zero ? t : t / Factor;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        System.CreateTimer(callback, state, Scale(dueTime), Scale(period));
}

/// <summary>One scripted demo update as Software Center would list it.</summary>
internal sealed class DemoUpdate(string kb, string name, double installSeconds, bool needsRestart, UpdateEvaluationState initial = UpdateEvaluationState.Available)
{
    public string Kb { get; } = kb;
    public string Name { get; } = name;
    public string UpdateId { get; } = $"Site_6B1E2A4F-0C1D-4E55-9C2B-A1B2C3D4E5F6/SUM_{Guid.NewGuid()}";
    public double InstallSeconds { get; } = installSeconds;
    public bool NeedsRestart { get; } = needsRestart;
    public UpdateEvaluationState Initial { get; } = initial;
    public DateTime? Deadline { get; init; }
}

/// <summary>A scripted server. Everything is in memory; install progress and restarts follow the real clock.</summary>
internal sealed class DemoServer
{
    private readonly object _lock = new();
    private DateTime? _installStarted;
    private DateTime? _restartRequested;
    private bool _installedAll;

    public required string Host { get; init; }
    public WinRmTransport Transport { get; init; } = WinRmTransport.Https;
    public string Caption { get; init; } = "Microsoft Windows Server 2022 Standard";
    public string Version { get; init; } = "10.0.20348";
    public int Ubr { get; set; }
    public int PatchedUbr { get; init; }
    public DateTime LastBoot { get; set; }
    public string TimeZone { get; init; } = "(UTC+01:00) Amsterdam, Berlin, Bern, Rome, Stockholm, Vienna";
    public TimeSpan UtcOffset { get; init; } = TimeSpan.FromHours(1);
    public string? Iis { get; init; }
    public string? CcmExec { get; init; } = "Running";
    public string? DotNetVersion { get; set; }
    public string? PatchedDotNetVersion { get; init; }
    public bool RebootPending { get; set; }
    public string? ConnectError { get; init; }
    public int LatencyMs { get; set; } = 250;
    public List<DemoUpdate> Updates { get; init; } = [];
    public List<InstalledUpdateInfo> Installed { get; init; } = [];

    public double RestartDownSeconds { get; init; } = 4;

    private static readonly Dictionary<string, string> Titles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["KB5143584"] = "2026-12 Cumulative Update for Microsoft server operating system version 21H2 for x64-based Systems (KB5143584)",
        ["KB5143582"] = "2026-12 Cumulative Update for Windows Server 2019 for x64-based Systems (KB5143582)",
        ["KB5143581"] = "2026-12 Cumulative Update for Windows Server 2016 for x64-based Systems (KB5143581)",
        ["KB5143580"] = "2026-12 Cumulative Update for Microsoft server operating system version 24H2 for x64-based Systems (KB5143580)",
        ["KB5133464"] = "2026-12 Cumulative Update for Microsoft server operating system version 21H2 for x64-based Systems (KB5133464)",
        ["KB5139776"] = "2026-12 Cumulative Update for .NET Framework 3.5 and 4.8 for Microsoft server operating system version 21H2 for x64 (KB5139776)",
        ["KB5137295"] = "2026-12 Cumulative Update for .NET Framework 4.8 for Windows Server 2016 for x64 (KB5137295)",
        ["KB5137289"] = "2026-12 Cumulative Update for .NET Framework 3.5 and 4.8 for Windows Server 2019 for x64 (KB5137289)",
        ["KB5137282"] = "2026-12 Cumulative Update for .NET Framework 3.5 and 4.8.1 for Microsoft server operating system version 24H2 for x64 (KB5137282)",
        ["KB5128190"] = "2026-11 Cumulative Update for Microsoft server operating system version 21H2 for x64-based Systems (KB5128190)",
        ["KB5128188"] = "2026-11 Cumulative Update for Windows Server 2019 for x64-based Systems (KB5128188)",
        ["KB5128187"] = "2026-11 Cumulative Update for Windows Server 2016 for x64-based Systems (KB5128187)",
        ["KB5126845"] = "2026-11 Cumulative Update for .NET Framework 3.5 and 4.8 for Microsoft server operating system version 21H2 for x64 (KB5126845)",
        ["KB5126840"] = "2026-11 Cumulative Update for .NET Framework 4.8 for Windows Server 2016 for x64 (KB5126840)",
        ["KB5034439"] = "2026-10 Cumulative Update for Microsoft server operating system version 21H2 for x64-based Systems (KB5034439)",
        ["KB5143600"] = "2026-12 Servicing Stack Update for Windows Server 2016 for x64-based Systems (KB5143600)",
    };

    public static string Title(string kb) => Titles.TryGetValue(kb, out var t) ? t : kb;

    private static Task Latency(int ms, CancellationToken ct) => Task.Delay(ms + Random.Shared.Next(0, ms / 2 + 1), ct);

    public async Task<OperatingSystemInfo> GetOperatingSystemAsync(CancellationToken ct)
    {
        await Latency(LatencyMs, ct);
        lock (_lock)
        {
            if (_restartRequested is { } r)
            {
                var since = (DateTime.Now - r).TotalSeconds;
                if (since < 1.0)
                {
                    // Still shutting down: old boot time.
                }
                else if (since < RestartDownSeconds)
                {
                    throw new RemoteOperationException("HTTPS: The WinRM client cannot complete the operation within the time specified. (0x80338126)");
                }
                else
                {
                    LastBoot = r.AddSeconds(RestartDownSeconds - 1);
                    _restartRequested = null;
                    RebootPending = false;
                    Ubr = Math.Max(Ubr, PatchedUbr);
                    if (PatchedDotNetVersion is not null && _installedAll) DotNetVersion = PatchedDotNetVersion;
                    Updates.RemoveAll(u => _installedAll || u.Initial.NeedsReboot());
                    _installStarted = null;
                }
            }
            var utcNow = DateTime.UtcNow;
            return new OperatingSystemInfo(Caption, Version, LastBoot, Ubr, utcNow + UtcOffset, TimeZone);
        }
    }

    public async Task<IReadOnlyList<SoftwareUpdateInfo>> GetUpdatesAsync(CancellationToken ct)
    {
        await Latency(LatencyMs, ct);
        lock (_lock) return Snapshot();
    }

    private List<SoftwareUpdateInfo> Snapshot()
    {
        var list = new List<SoftwareUpdateInfo>();
        var elapsed = _installStarted is { } s ? (DateTime.Now - s).TotalSeconds : -1;
        var offset = 0.0;
        foreach (var u in Updates)
        {
            UpdateEvaluationState state;
            uint percent = 0;
            if (elapsed < 0 || !u.Initial.IsInstallable())
            {
                state = u.Initial;
                if (state.NeedsReboot()) percent = 100;
            }
            else
            {
                var local = elapsed - offset;
                if (local < 0) state = UpdateEvaluationState.WaitInstall;
                else if (local < u.InstallSeconds * 0.35)
                {
                    state = UpdateEvaluationState.Downloading;
                    percent = (uint)(local / (u.InstallSeconds * 0.35) * 100);
                }
                else if (local < u.InstallSeconds)
                {
                    state = UpdateEvaluationState.Installing;
                    percent = (uint)((local - u.InstallSeconds * 0.35) / (u.InstallSeconds * 0.65) * 100);
                }
                else
                {
                    state = u.NeedsRestart ? UpdateEvaluationState.PendingSoftReboot : UpdateEvaluationState.InstallComplete;
                    percent = 100;
                }
                offset += u.InstallSeconds;
            }
            list.Add(new SoftwareUpdateInfo(u.UpdateId, u.Kb.Replace("KB", ""), Title(u.Kb), state, percent, 0, u.Deadline));
        }

        if (elapsed >= 0 && !_installedAll && list.All(x => !x.EvaluationState.IsInProgress() && x.EvaluationState != UpdateEvaluationState.WaitInstall))
        {
            _installedAll = true;
            RebootPending |= list.Any(x => x.EvaluationState.NeedsReboot());
            var today = DateTime.Today;
            foreach (var u in Updates.Where(u => u.Initial.IsInstallable()))
                Installed.Add(new InstalledUpdateInfo(u.Kb, u.Name.Contains(".NET") ? "Update" : "Security Update", today));
        }
        return list;
    }

    public async Task<uint> InstallUpdatesAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        await Latency(LatencyMs, ct);
        lock (_lock)
        {
            _installStarted = DateTime.Now;
            _installedAll = false;
        }
        return 0;
    }

    public async Task<RebootStatus> GetRebootStatusAsync(CancellationToken ct)
    {
        await Latency(LatencyMs, ct);
        lock (_lock)
            return RebootPending
                ? new RebootStatus(true, false, DateTime.Today.AddDays(3).AddHours(22), true, false, true)
                : new RebootStatus(false, false, null, false, false, false);
    }

    public async Task RestartAsync(CancellationToken ct)
    {
        await Latency(LatencyMs, ct);
        lock (_lock) _restartRequested = DateTime.Now;
    }

    public async Task<IReadOnlyList<InstalledUpdateInfo>> GetRecentInstalledAsync(int count, CancellationToken ct)
    {
        await Latency(LatencyMs / 2, ct);
        lock (_lock)
        {
            var ordered = Installed.OrderByDescending(u => u.InstalledOn ?? DateTime.MinValue).ToList();
            return count > 0 ? ordered.Take(count).ToList() : ordered;
        }
    }
}

internal sealed class DemoConnection(DemoServer s) : IServerConnection
{
    public string Host => s.Host;
    public WinRmTransport Transport => s.Transport;
    public Task<OperatingSystemInfo> GetOperatingSystemAsync(CancellationToken ct) => s.GetOperatingSystemAsync(ct);
    public Task<string?> GetCcmExecStateAsync(CancellationToken ct) => Task.FromResult(s.CcmExec);
    public Task<string?> GetIisStateAsync(CancellationToken ct) => Task.FromResult(s.Iis);
    public Task<IReadOnlyList<SoftwareUpdateInfo>> GetUpdatesAsync(CancellationToken ct) => s.GetUpdatesAsync(ct);
    public Task<IReadOnlySet<string>> GetInstalledUpdateIdsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
    public Task<IReadOnlyList<InstalledUpdateInfo>> GetRecentInstalledUpdatesAsync(int count, CancellationToken ct) => s.GetRecentInstalledAsync(count, ct);
    public Task<IReadOnlyDictionary<string, string>> GetUpdateTitlesByKbAsync(IReadOnlyCollection<string> hotFixIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(hotFixIds.ToDictionary(k => k, DemoServer.Title, StringComparer.OrdinalIgnoreCase));
    public Task<string?> GetDotNetSystemWebVersionAsync(CancellationToken ct) => Task.FromResult(s.DotNetVersion);
    public Task<uint> InstallUpdatesAsync(IReadOnlyCollection<string> updateIds, CancellationToken ct) => s.InstallUpdatesAsync(updateIds, ct);
    public Task<RebootStatus> GetRebootStatusAsync(CancellationToken ct) => s.GetRebootStatusAsync(ct);
    public Task RestartAsync(string comment, CancellationToken ct) => s.RestartAsync(ct);
    public Task TriggerScheduleAsync(string scheduleId, CancellationToken ct) => Task.Delay(150, ct);
    public void Dispose() { }
}

/// <summary>The demo environment: a fictional corp.example.com domain with a handful of servers.</summary>
internal sealed class DemoWorld : IRemoteServerService, IServerDirectory
{
    public const string Domain = "corp.example.com";
    public const string User = "adm.ops";

    private readonly Dictionary<string, DemoServer> _servers = new(StringComparer.OrdinalIgnoreCase);

    public DemoWorld()
    {
        var now = DateTime.Now;
        DateTime Day(int d, int h = 0, int m = 0) => new DateTime(2026, 12, d, h, m, 0);

        List<InstalledUpdateInfo> History(params (string kb, string type, DateTime when)[] items) =>
            items.Select(i => new InstalledUpdateInfo(i.kb, i.type, i.when)).ToList();

        Add(new DemoServer
        {
            Host = "web01.corp.example.com", Caption = "Microsoft Windows Server 2022 Datacenter", Ubr = 6019, PatchedUbr = 6019,
            LastBoot = now.AddDays(-2).AddHours(-3).AddMinutes(-12), Iis = "Running", DotNetVersion = "4.8.4815.0",
            Installed = History(("KB5143584", "Security Update", Day(10)), ("KB5139776", "Update", Day(9)),
                ("KB5128190", "Security Update", Day(1).AddDays(-20)), ("KB5034439", "Update", Day(1).AddDays(-55))),
        });
        Add(new DemoServer
        {
            Host = "web02.corp.example.com", Caption = "Microsoft Windows Server 2022 Standard", Ubr = 5874, PatchedUbr = 6019,
            LastBoot = now.AddDays(-34).AddHours(-5).AddMinutes(-41), Iis = "Running", DotNetVersion = "4.8.4795.0", PatchedDotNetVersion = "4.8.4815.0",
            RestartDownSeconds = 5,
            Updates =
            [
                new DemoUpdate("KB5143584", "Windows cumulative update", 16, true) { Deadline = Day(23, 22) },
                new DemoUpdate("KB5139776", ".NET Framework cumulative update", 7, true) { Deadline = Day(23, 22) },
            ],
            Installed = History(("KB5128190", "Security Update", Day(1).AddDays(-20)), ("KB5126845", "Update", Day(1).AddDays(-20)),
                ("KB5034439", "Update", Day(1).AddDays(-55))),
        });
        Add(new DemoServer
        {
            Host = "web03.corp.example.com", Caption = "Microsoft Windows Server 2019 Datacenter", Version = "10.0.17763", Ubr = 9601, PatchedUbr = 9625,
            LastBoot = now.AddDays(-12).AddHours(-7).AddMinutes(-5), Iis = "Running", DotNetVersion = "4.8.4815.0", RebootPending = true,
            TimeZone = "(UTC) Coordinated Universal Time", UtcOffset = TimeSpan.Zero, RestartDownSeconds = 4,
            Updates = [new DemoUpdate("KB5143582", "Windows cumulative update", 0, true, UpdateEvaluationState.PendingSoftReboot)],
            Installed = History(("KB5143582", "Security Update", Day(20)), ("KB5137289", "Update", Day(20)),
                ("KB5128188", "Security Update", Day(1).AddDays(-19))),
        });
        Add(new DemoServer
        {
            Host = "web04.corp.example.com", Caption = "Microsoft Windows Server 2025 Datacenter", Version = "10.0.26100", Ubr = 34034, PatchedUbr = 34034,
            LastBoot = now.AddHours(-6).AddMinutes(-23), Iis = "Stopped", DotNetVersion = "4.8.9366.0",
            Installed = History(("KB5143580", "Security Update", Day(11)), ("KB5137282", "Update", Day(10))),
        });
        Add(new DemoServer { Host = "web05.corp.example.com", ConnectError = "HTTPS: Access is denied.  (0x80070005)" });
        Add(new DemoServer
        {
            Host = "web06.corp.example.com", Transport = WinRmTransport.Http, Caption = "Microsoft Windows Server 2016 Standard", Version = "10.0.14393",
            Ubr = 9710, PatchedUbr = 9784, LastBoot = now.AddDays(-23).AddHours(-20).AddMinutes(-58), Iis = "Running",
            DotNetVersion = "4.8.4790.0", PatchedDotNetVersion = "4.8.4815.0", LatencyMs = 400,
            Updates =
            [
                new DemoUpdate("KB5143600", "Servicing stack update", 6, false),
                new DemoUpdate("KB5143581", "Windows cumulative update", 24, true) { Deadline = Day(23, 22) },
                new DemoUpdate("KB5137295", ".NET Framework cumulative update", 9, true) { Deadline = Day(23, 22) },
            ],
            Installed = History(("KB5128187", "Security Update", Day(1).AddDays(-19)), ("KB5126840", "Update", Day(1).AddDays(-19))),
        });

        // Other groups are only listed, but give them plausible answers in case they are scanned.
        foreach (var h in OtherHosts)
            Add(new DemoServer
            {
                Host = h, Ubr = 6019, PatchedUbr = 6019, LastBoot = now.AddDays(-9), DotNetVersion = "4.8.4815.0",
                Installed = History(("KB5143584", "Security Update", Day(10)), ("KB5139776", "Update", Day(10))),
            });
    }

    public static readonly string[] WebHosts = Enumerable.Range(1, 6).Select(i => $"web0{i}.corp.example.com").ToArray();

    private static readonly string[] OtherHosts =
    [
        "sql01.corp.example.com", "sql02.corp.example.com", "sql03.corp.example.com",
        "fs01.corp.example.com", "prn01.corp.example.com",
        "dc01.corp.example.com", "dc02.corp.example.com",
    ];

    public static List<ServerGroup> Groups() =>
    [
        new() { Name = "Web farm (IIS)", Servers = WebHosts.ToList() },
        new() { Name = "SQL servers", Servers = OtherHosts[..3].ToList() },
        new() { Name = "File & print", Servers = OtherHosts[3..5].ToList() },
        new() { Name = "Domain controllers – one by one", Servers = OtherHosts[5..].ToList() },
    ];

    public DemoServer this[string host] => _servers[host];

    private void Add(DemoServer s) => _servers[s.Host] = s;

    public async Task<IServerConnection> ConnectAsync(string host, CancellationToken ct)
    {
        await Task.Delay(120 + Random.Shared.Next(0, 120), ct);
        if (!_servers.TryGetValue(host, out var s))
            throw new RemoteOperationException("Unreachable over HTTPS and HTTP: The client cannot connect to the destination specified in the request. (0x803380E4)");
        if (s.ConnectError is not null) throw new RemoteOperationException(s.ConnectError);
        return new DemoConnection(s);
    }

    // ---------- AD ----------

    public Task ValidateCredentialAsync(CancellationToken ct) => Task.CompletedTask;

    public async Task<IReadOnlyList<AdComputer>> FindServersAsync(string? searchBase, string? nameFilter, AdDeviceType deviceType, CancellationToken ct)
    {
        await Task.Delay(400, ct);
        return Directory().Where(c => deviceType switch
            {
                AdDeviceType.Servers => c.OperatingSystem.Contains("Server"),
                AdDeviceType.Workstations => !c.OperatingSystem.Contains("Server"),
                _ => true,
            })
            .Where(c => string.IsNullOrWhiteSpace(searchBase) || c.DistinguishedName.EndsWith(searchBase, StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<string>> FindContainersAsync(AdDeviceType deviceType, IProgress<int>? progress, CancellationToken ct)
    {
        var all = await FindServersAsync(null, null, deviceType, ct);
        return all.Select(c => c.Container).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToList();
    }

    public static List<AdComputer> Directory()
    {
        var now = DateTime.Now;
        const string dc = "DC=corp,DC=example,DC=com";
        AdComputer C(string name, string os, string ver, string ou, double daysAgo, string desc) =>
            new(name.ToUpperInvariant(), $"{name}.corp.example.com", os, ver, $"CN={name.ToUpperInvariant()},{ou},{dc}", now.AddDays(-daysAgo), desc);

        const string s22 = "Windows Server 2022 Standard", d22 = "Windows Server 2022 Datacenter", s19 = "Windows Server 2019 Datacenter",
            s16 = "Windows Server 2016 Standard", d25 = "Windows Server 2025 Datacenter";
        return
        [
            C("web01", d22, "10.0 (20348)", "OU=Web,OU=Servers", 1, "IIS – public website node 1"),
            C("web02", s22, "10.0 (20348)", "OU=Web,OU=Servers", 2, "IIS – public website node 2"),
            C("web03", s19, "10.0 (17763)", "OU=Web,OU=Servers", 1, "IIS – intranet portal"),
            C("web04", d25, "10.0 (26100)", "OU=Web,OU=Servers", 3, "IIS – API gateway (standby)"),
            C("web05", s22, "10.0 (20348)", "OU=Web,OU=Servers", 4, "IIS – partner extranet (DMZ)"),
            C("web06", s16, "10.0 (14393)", "OU=Web,OU=Servers", 2, "IIS – legacy HR application"),
            C("web07", s16, "10.0 (14393)", "OU=Web,OU=Servers", 140, "Decommissioned – old CMS"),
            C("sql01", s22, "10.0 (20348)", "OU=Database,OU=Servers", 1, "SQL Server AG node A"),
            C("sql02", s22, "10.0 (20348)", "OU=Database,OU=Servers", 1, "SQL Server AG node B"),
            C("sql03", s19, "10.0 (17763)", "OU=Database,OU=Servers", 2, "SQL Server reporting"),
            C("fs01", s19, "10.0 (17763)", "OU=File,OU=Servers", 1, "File server – departments"),
            C("prn01", s16, "10.0 (14393)", "OU=File,OU=Servers", 5, "Print server"),
            C("app01", s22, "10.0 (20348)", "OU=Application,OU=Servers", 2, "ERP application server"),
            C("app02", s22, "10.0 (20348)", "OU=Application,OU=Servers", 2, "ERP batch jobs"),
            C("app03", d25, "10.0 (26100)", "OU=Application,OU=Servers", 1, "Document management"),
            C("sccm01", s22, "10.0 (20348)", "OU=Management,OU=Servers", 1, "ConfigMgr primary site"),
            C("wsus01", s22, "10.0 (20348)", "OU=Management,OU=Servers", 1, "Software update point"),
            C("dc01", d22, "10.0 (20348)", "OU=Domain Controllers", 1, "Domain controller – HQ"),
            C("dc02", d22, "10.0 (20348)", "OU=Domain Controllers", 1, "Domain controller – DR site"),
            C("pc-it-001", "Windows 11 Enterprise", "10.0 (26100)", "OU=IT,OU=Workstations", 1, "IT pilot ring"),
            C("pc-it-002", "Windows 11 Enterprise", "10.0 (26100)", "OU=IT,OU=Workstations", 3, "IT pilot ring"),
            C("pc-fin-014", "Windows 10 Enterprise", "10.0 (19045)", "OU=Finance,OU=Workstations", 7, "Finance"),
        ];
    }
}
