namespace ServerUpdateManager.Core.Models;

/// <summary>Transport used for the WinRM (WS-Man) connection to a server.</summary>
public enum WinRmTransport
{
    Https,
    Http,
}

/// <summary>
/// EvaluationState of CCM_SoftwareUpdate (ROOT\ccm\ClientSDK).
/// See https://learn.microsoft.com/mem/configmgr/develop/reference/core/clients/sdk/ccm_softwareupdate-client-wmi-class
/// </summary>
public enum UpdateEvaluationState : uint
{
    None = 0,
    Available = 1,
    Submitted = 2,
    Detecting = 3,
    PreDownload = 4,
    Downloading = 5,
    WaitInstall = 6,
    Installing = 7,
    PendingSoftReboot = 8,
    PendingHardReboot = 9,
    WaitReboot = 10,
    Verifying = 11,
    InstallComplete = 12,
    Error = 13,
    WaitServiceWindow = 14,
    WaitUserLogon = 15,
    WaitUserLogoff = 16,
    WaitJobUserLogon = 17,
    WaitUserReconnect = 18,
    PendingUserLogoff = 19,
    PendingUpdate = 20,
    WaitingRetry = 21,
    WaitPresModeOff = 22,
    WaitForOrchestration = 23,
}

public static class UpdateEvaluationStateExtensions
{
    /// <summary>Updates in these states can be handed to InstallUpdates.</summary>
    public static bool IsInstallable(this UpdateEvaluationState s) =>
        s is UpdateEvaluationState.None or UpdateEvaluationState.Available or UpdateEvaluationState.Error;

    /// <summary>The client is working on the update.</summary>
    public static bool IsInProgress(this UpdateEvaluationState s) =>
        s is UpdateEvaluationState.Submitted or UpdateEvaluationState.Detecting or UpdateEvaluationState.PreDownload
            or UpdateEvaluationState.Downloading or UpdateEvaluationState.WaitInstall or UpdateEvaluationState.Installing
            or UpdateEvaluationState.Verifying or UpdateEvaluationState.PendingUpdate or UpdateEvaluationState.WaitingRetry
            or UpdateEvaluationState.WaitForOrchestration;

    /// <summary>Installed, but the server needs a restart.</summary>
    public static bool NeedsReboot(this UpdateEvaluationState s) =>
        s is UpdateEvaluationState.PendingSoftReboot or UpdateEvaluationState.PendingHardReboot or UpdateEvaluationState.WaitReboot;

    /// <summary>The client will not continue without something outside this tool (maintenance window, user session...).</summary>
    public static bool IsBlocked(this UpdateEvaluationState s) =>
        s is UpdateEvaluationState.WaitServiceWindow or UpdateEvaluationState.WaitUserLogon or UpdateEvaluationState.WaitUserLogoff
            or UpdateEvaluationState.WaitJobUserLogon or UpdateEvaluationState.WaitUserReconnect
            or UpdateEvaluationState.PendingUserLogoff or UpdateEvaluationState.WaitPresModeOff;

    public static string ToDisplayText(this UpdateEvaluationState s) => s switch
    {
        UpdateEvaluationState.None => "Čaká",
        UpdateEvaluationState.Available => "Dostupný",
        UpdateEvaluationState.Submitted => "Odoslaný",
        UpdateEvaluationState.Detecting => "Zisťuje sa",
        UpdateEvaluationState.PreDownload => "Príprava sťahovania",
        UpdateEvaluationState.Downloading => "Sťahuje sa",
        UpdateEvaluationState.WaitInstall => "Čaká na inštaláciu",
        UpdateEvaluationState.Installing => "Inštaluje sa",
        UpdateEvaluationState.PendingSoftReboot => "Čaká na reštart",
        UpdateEvaluationState.PendingHardReboot => "Čaká na reštart (hard)",
        UpdateEvaluationState.WaitReboot => "Čaká na reštart",
        UpdateEvaluationState.Verifying => "Overuje sa",
        UpdateEvaluationState.InstallComplete => "Nainštalovaný",
        UpdateEvaluationState.Error => "Chyba",
        UpdateEvaluationState.WaitServiceWindow => "Čaká na maintenance window",
        UpdateEvaluationState.WaitUserLogon => "Čaká na prihlásenie používateľa",
        UpdateEvaluationState.WaitUserLogoff => "Čaká na odhlásenie používateľa",
        UpdateEvaluationState.WaitJobUserLogon => "Čaká na prihlásenie používateľa",
        UpdateEvaluationState.WaitUserReconnect => "Čaká na pripojenie používateľa",
        UpdateEvaluationState.PendingUserLogoff => "Čaká na odhlásenie používateľa",
        UpdateEvaluationState.PendingUpdate => "Čaká na update",
        UpdateEvaluationState.WaitingRetry => "Čaká na opakovanie",
        UpdateEvaluationState.WaitPresModeOff => "Čaká na vypnutie prezentačného režimu",
        UpdateEvaluationState.WaitForOrchestration => "Čaká na orchestráciu",
        _ => s.ToString(),
    };
}

/// <summary>One update as Software Center shows it.</summary>
public sealed record SoftwareUpdateInfo(
    string UpdateId,
    string ArticleId,
    string Name,
    UpdateEvaluationState EvaluationState,
    uint PercentComplete,
    uint ErrorCode,
    DateTime? Deadline)
{
    public string Kb => string.IsNullOrEmpty(ArticleId) ? "" : "KB" + ArticleId;
    public string StateText => EvaluationState.ToDisplayText();
    public string ErrorText => ErrorCode == 0 ? "" : $"0x{ErrorCode:X8}";
}

/// <summary>Why a server is waiting for a restart.</summary>
public sealed record RebootStatus(
    bool ConfigMgrPending,
    bool ConfigMgrHardPending,
    DateTime? ConfigMgrRebootDeadline,
    bool ComponentBasedServicing,
    bool WindowsUpdate,
    bool PendingFileRename)
{
    /// <summary>PendingFileRenameOperations alone is noisy (often set by AV, drivers), so it is shown but does not count.</summary>
    public bool IsPending => ConfigMgrPending || ComponentBasedServicing || WindowsUpdate;

    public IReadOnlyList<string> Reasons
    {
        get
        {
            var r = new List<string>();
            if (ConfigMgrPending) r.Add(ConfigMgrHardPending ? "ConfigMgr (hard)" : "ConfigMgr");
            if (ComponentBasedServicing) r.Add("CBS");
            if (WindowsUpdate) r.Add("Windows Update");
            if (PendingFileRename) r.Add("PendingFileRename (info)");
            return r;
        }
    }

    public static RebootStatus NotPending { get; } = new(false, false, null, false, false, false);
}

public sealed record OperatingSystemInfo(string Caption, string Version, DateTime LastBootUpTime);

/// <summary>Result of a status scan of one server.</summary>
public sealed record ServerStatus(
    WinRmTransport Transport,
    OperatingSystemInfo OperatingSystem,
    bool ConfigMgrClientPresent,
    IReadOnlyList<SoftwareUpdateInfo> Updates,
    RebootStatus Reboot);

/// <summary>A computer account found in Active Directory.</summary>
public sealed record AdComputer(
    string Name,
    string DnsHostName,
    string OperatingSystem,
    string OperatingSystemVersion,
    string DistinguishedName,
    DateTime? LastLogon,
    string Description)
{
    /// <summary>The OU part of the distinguished name.</summary>
    public string Container
    {
        get
        {
            var i = DistinguishedName.IndexOf(",", StringComparison.Ordinal);
            return i < 0 ? DistinguishedName : DistinguishedName[(i + 1)..];
        }
    }

    public string HostName => string.IsNullOrWhiteSpace(DnsHostName) ? Name : DnsHostName;
}

/// <summary>A tool-local group of servers (not an AD group).</summary>
public sealed class ServerGroup
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> Servers { get; set; } = new();
}
