using CommunityToolkit.Mvvm.ComponentModel;
using ServerUpdateManager.Core.Models;
using ServerUpdateManager.Core.Remoting;

namespace ServerUpdateManager.App.ViewModels;

public enum ServerHealth
{
    Unknown,
    Ok,
    Attention,
    Error,
}

/// <summary>One server in the main grid. The same instance is shared by every group it is in.</summary>
public sealed partial class ServerRowViewModel : ObservableObject
{
    public ServerRowViewModel(string host) => Host = host;

    public string Host { get; }

    [ObservableProperty] private string _connection = "";
    [ObservableProperty] private string _operatingSystem = "";
    [ObservableProperty] private DateTime? _serverTime;
    [ObservableProperty] private string _timeZone = "";
    [ObservableProperty] private DateTime? _lastBoot;
    [ObservableProperty] private TimeSpan? _uptime;
    [ObservableProperty] private string _uptimeText = "";
    [ObservableProperty] private DateTime? _lastUpdateInstalled;
    [ObservableProperty] private DateTime? _lastScan;
    [ObservableProperty] private DateTime? _updatesCheckedAt;
    private bool _needsFullScan;
    [ObservableProperty] private int? _updateCount;
    [ObservableProperty] private string _rebootText = "";
    [ObservableProperty] private bool _rebootPending;
    [ObservableProperty] private string _iisText = "";
    [ObservableProperty] private string _iis2BleedText = "";
    [ObservableProperty] private string _nemesIisText = "";
    [ObservableProperty] private string _cve2026105519Text = "";
    [ObservableProperty] private string _jobState = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private int _progress;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIndeterminate))]
    private bool _hasProgress;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIndeterminate))]
    private bool _isBusy;
    [ObservableProperty] private bool _isLocked;
    [ObservableProperty] private ServerHealth _health;
    [ObservableProperty] private IReadOnlyList<SoftwareUpdateInfo> _updates = [];
    [ObservableProperty] private IReadOnlyList<InstalledUpdateInfo> _recentInstalledUpdates = [];
    [ObservableProperty] private bool _isLoadingHistory;
    [ObservableProperty] private string _historyStatus = "";
    [ObservableProperty] private RebootStatus? _reboot;

    public bool HistoryLoaded { get; private set; }

    public bool IsIndeterminate => IsBusy && !HasProgress;

    public void ApplyUpdateProgress(IReadOnlyList<SoftwareUpdateInfo> updates)
    {
        ApplyUpdates(updates);
        if (Cve2026105519Text.Length > 0) Cve2026105519Text = PatchResult.Unknown.ToString();
        var reboot = (Reboot ?? RebootStatus.NotPending).WithUpdates(updates);
        if (reboot.IsPending || Reboot is not null) ApplyReboot(reboot);
        else UpdateHealth();
    }

    private void ApplyUpdates(IReadOnlyList<SoftwareUpdateInfo>? updates)
    {
        Updates = updates ?? [];
        UpdatesCheckedAt = updates is null ? null : DateTime.Now;
        UpdateCount = updates?.Count(u => u.CountsAsOutstanding);
    }

    public void ApplyStatus(ServerStatus s)
    {
        _needsFullScan = false;
        Connection = s.Transport == WinRmTransport.Https ? "HTTPS" : "HTTP";
        OperatingSystem = s.OperatingSystem.Caption.Replace("Microsoft ", "");
        ServerTime = s.OperatingSystem.LocalDateTime;
        TimeZone = s.OperatingSystem.TimeZone ?? "";
        LastBoot = s.OperatingSystem.LastBootUpTime > DateTime.MinValue ? s.OperatingSystem.LastBootUpTime : null;
        Uptime = LastBoot is { } boot ? MaxZero(DateTime.Now - boot) : null;
        UptimeText = FormatUptime(Uptime);
        LastScan = DateTime.Now;
        ApplyUpdates(s.ConfigMgrClientPresent ? s.Updates : null);
        RecentInstalledUpdates = s.RecentInstalledUpdates ?? [];
        HistoryLoaded = false;
        HistoryStatus = "";
        LastUpdateInstalled = RecentInstalledUpdates
            .Where(u => u.InstalledOn.HasValue)
            .Select(u => u.InstalledOn)
            .DefaultIfEmpty()
            .Max();
        IisText = s.IisInstalled switch
        {
            null => "",
            false => "No",
            true => string.IsNullOrEmpty(s.IisServiceState) ? "Yes" : $"Yes ({s.IisServiceState})",
        };
        Iis2BleedText = s.CvePatches?.Iis2BleedPatched?.ToString() ?? "";
        NemesIisText = s.CvePatches?.NemesIisPatched?.ToString() ?? "";
        Cve2026105519Text = s.CvePatches?.Cve2026105519Patched?.ToString() ?? "";
        ApplyReboot(s.Reboot);
        if (!s.ConfigMgrClientPresent) Message = "ConfigMgr client is not installed";
    }

    public void ApplyInstalledHistory(IReadOnlyList<InstalledUpdateInfo> history)
    {
        RecentInstalledUpdates = history;
        HistoryLoaded = true;
        var newest = history.Where(u => u.InstalledOn.HasValue).Select(u => u.InstalledOn).DefaultIfEmpty().Max();
        if (newest is not null && (LastUpdateInstalled is null || newest > LastUpdateInstalled))
            LastUpdateInstalled = newest;
    }

    public void ApplyRebootCheck(RebootCheckResult result)
    {
        Connection = result.Transport == WinRmTransport.Https ? "HTTPS" : "HTTP";
        ApplyUpdates(result.Updates);
        Cve2026105519Text = result.Cve2026105519?.ToString() ?? "";
        ApplyReboot(result.Reboot);
    }

    private void ApplyReboot(RebootStatus r)
    {
        Reboot = r;
        RebootPending = r.IsPending;
        RebootText = r.IsPending ? "Yes: " + string.Join(", ", r.Reasons.Where(x => !x.EndsWith("(info)"))) : "No";
        UpdateHealth();
    }

    public void SetError(string message, bool preserveSnapshot = false)
    {
        Message = message;
        Health = ServerHealth.Error;
        _needsFullScan = true;
        if (preserveSnapshot) return;
        // A partial check cannot revalidate a failed full scan or an interrupted installation.
        LastScan = UpdatesCheckedAt = ServerTime = LastBoot = LastUpdateInstalled = null;
        Uptime = null;
        UpdateCount = null;
        Reboot = null;
        RebootPending = false;
        Updates = [];
        RecentInstalledUpdates = [];
        HistoryLoaded = false;
        HistoryStatus = "";
        OperatingSystem = Connection = TimeZone = UptimeText = IisText = RebootText = "";
        Iis2BleedText = NemesIisText = Cve2026105519Text = "";
    }

    private static TimeSpan MaxZero(TimeSpan ts) => ts < TimeSpan.Zero ? TimeSpan.Zero : ts;

    internal static string FormatUptime(TimeSpan? uptime)
    {
        if (uptime is not { } u) return "";
        if (u.TotalDays >= 1) return $"{(int)u.TotalDays}d {u.Hours}h {u.Minutes}m";
        if (u.TotalHours >= 1) return $"{u.Hours}h {u.Minutes}m";
        return $"{u.Minutes}m";
    }

    public void UpdateHealth()
    {
        if (_needsFullScan) Health = ServerHealth.Error;
        else if (RebootPending || UpdateCount > 0 || Updates.Any(u => u.EvaluationState == UpdateEvaluationState.Error))
            Health = ServerHealth.Attention;
        else if (Iis2BleedText == "No" || NemesIisText == "No" || Cve2026105519Text == "No")
            Health = ServerHealth.Attention;
        else if (LastScan is null || Iis2BleedText == "Unknown" || NemesIisText == "Unknown" || Cve2026105519Text == "Unknown")
            Health = ServerHealth.Unknown;
        else
            Health = ServerHealth.Ok;
    }
}
