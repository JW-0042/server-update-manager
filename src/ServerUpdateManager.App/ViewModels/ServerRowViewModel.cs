using CommunityToolkit.Mvvm.ComponentModel;
using ServerUpdateManager.Core.Models;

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
    [ObservableProperty] private DateTime? _lastBoot;
    [ObservableProperty] private TimeSpan? _uptime;
    [ObservableProperty] private string _uptimeText = "";
    [ObservableProperty] private DateTime? _lastUpdateInstalled;
    [ObservableProperty] private DateTime? _lastScan;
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
    [ObservableProperty] private RebootStatus? _reboot;

    public bool IsIndeterminate => IsBusy && !HasProgress;

    public void ApplyStatus(ServerStatus s)
    {
        Connection = s.Transport == WinRmTransport.Https ? "HTTPS" : "HTTP";
        OperatingSystem = s.OperatingSystem.Caption.Replace("Microsoft ", "");
        LastBoot = s.OperatingSystem.LastBootUpTime > DateTime.MinValue ? s.OperatingSystem.LastBootUpTime : null;
        Uptime = LastBoot is { } boot ? MaxZero(DateTime.Now - boot) : null;
        UptimeText = FormatUptime(Uptime);
        LastScan = DateTime.Now;
        Updates = s.Updates;
        RecentInstalledUpdates = s.RecentInstalledUpdates ?? [];
        LastUpdateInstalled = RecentInstalledUpdates
            .Where(u => u.InstalledOn.HasValue)
            .Select(u => u.InstalledOn)
            .DefaultIfEmpty()
            .Max();
        UpdateCount = s.ConfigMgrClientPresent ? s.Updates.Count(u => !u.EvaluationState.NeedsReboot()) : null;
        IisText = s.IisInstalled switch
        {
            null => "",
            false => "No",
            true => string.IsNullOrEmpty(s.IisServiceState) ? "Yes" : $"Yes ({s.IisServiceState})",
        };
        Iis2BleedText = YesNo(s.CvePatches?.Iis2BleedPatched);
        NemesIisText = YesNo(s.CvePatches?.NemesIisPatched);
        Cve2026105519Text = YesNo(s.CvePatches?.Cve2026105519Patched);
        ApplyReboot(s.Reboot);
        if (!s.ConfigMgrClientPresent) Message = "ConfigMgr client is not installed";
        UpdateHealth();
    }

    public void ApplyReboot(RebootStatus r, WinRmTransport? transport = null)
    {
        if (transport is WinRmTransport t)
            Connection = t == WinRmTransport.Https ? "HTTPS" : "HTTP";
        Reboot = r;
        RebootPending = r.IsPending;
        RebootText = r.IsPending ? "Yes: " + string.Join(", ", r.Reasons.Where(x => !x.EndsWith("(info)"))) : "No";
        UpdateHealth();
    }

    public void SetError(string message)
    {
        Message = message;
        Health = ServerHealth.Error;
    }

    private static TimeSpan MaxZero(TimeSpan ts) => ts < TimeSpan.Zero ? TimeSpan.Zero : ts;

    internal static string FormatUptime(TimeSpan? uptime)
    {
        if (uptime is not { } u) return "";
        if (u.TotalDays >= 1) return $"{(int)u.TotalDays}d {u.Hours}h {u.Minutes}m";
        if (u.TotalHours >= 1) return $"{u.Hours}h {u.Minutes}m";
        return $"{u.Minutes}m";
    }

    private static string YesNo(bool? value) => value switch
    {
        true => "Yes",
        false => "No",
        null => "",
    };

    public void UpdateHealth()
    {
        if (RebootPending || UpdateCount > 0 || Updates.Any(u => u.EvaluationState == UpdateEvaluationState.Error))
            Health = ServerHealth.Attention;
        else if (string.IsNullOrEmpty(Connection) && Reboot is null)
            Health = ServerHealth.Unknown;
        else
            Health = ServerHealth.Ok;
    }
}
