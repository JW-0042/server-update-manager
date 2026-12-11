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
    [ObservableProperty] private DateTime? _lastScan;
    [ObservableProperty] private int? _updateCount;
    [ObservableProperty] private string _rebootText = "";
    [ObservableProperty] private bool _rebootPending;
    [ObservableProperty] private string _jobState = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private int _progress;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private ServerHealth _health;
    [ObservableProperty] private IReadOnlyList<SoftwareUpdateInfo> _updates = [];
    [ObservableProperty] private RebootStatus? _reboot;

    public void ApplyStatus(ServerStatus s)
    {
        Connection = s.Transport == WinRmTransport.Https ? "HTTPS" : "HTTP";
        OperatingSystem = s.OperatingSystem.Caption.Replace("Microsoft ", "");
        LastBoot = s.OperatingSystem.LastBootUpTime;
        LastScan = DateTime.Now;
        Updates = s.Updates;
        UpdateCount = s.ConfigMgrClientPresent ? s.Updates.Count(u => !u.EvaluationState.NeedsReboot()) : null;
        ApplyReboot(s.Reboot);
        if (!s.ConfigMgrClientPresent) Message = "ConfigMgr klient nie je nainštalovaný";
        UpdateHealth();
    }

    public void ApplyReboot(RebootStatus r)
    {
        Reboot = r;
        RebootPending = r.IsPending;
        RebootText = r.IsPending ? "Áno: " + string.Join(", ", r.Reasons.Where(x => !x.EndsWith("(info)"))) : "Nie";
        UpdateHealth();
    }

    public void SetError(string message)
    {
        Message = message;
        Health = ServerHealth.Error;
    }

    public void UpdateHealth()
    {
        if (string.IsNullOrEmpty(Connection)) Health = ServerHealth.Unknown;
        else if (RebootPending || UpdateCount > 0 || Updates.Any(u => u.EvaluationState == UpdateEvaluationState.Error))
            Health = ServerHealth.Attention;
        else Health = ServerHealth.Ok;
    }
}
