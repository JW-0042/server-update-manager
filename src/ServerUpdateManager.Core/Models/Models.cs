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
    Unverified = uint.MaxValue,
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
        UpdateEvaluationState.None => "Pending",
        UpdateEvaluationState.Available => "Available",
        UpdateEvaluationState.Submitted => "Submitted",
        UpdateEvaluationState.Detecting => "Detecting",
        UpdateEvaluationState.PreDownload => "Preparing download",
        UpdateEvaluationState.Downloading => "Downloading",
        UpdateEvaluationState.WaitInstall => "Waiting to install",
        UpdateEvaluationState.Installing => "Installing",
        UpdateEvaluationState.PendingSoftReboot => "Pending restart",
        UpdateEvaluationState.PendingHardReboot => "Pending restart (hard)",
        UpdateEvaluationState.WaitReboot => "Pending restart",
        UpdateEvaluationState.Verifying => "Verifying",
        UpdateEvaluationState.InstallComplete => "Installed",
        UpdateEvaluationState.Error => "Error",
        UpdateEvaluationState.WaitServiceWindow => "Waiting for maintenance window",
        UpdateEvaluationState.WaitUserLogon => "Waiting for user logon",
        UpdateEvaluationState.WaitUserLogoff => "Waiting for user logoff",
        UpdateEvaluationState.WaitJobUserLogon => "Waiting for user logon",
        UpdateEvaluationState.WaitUserReconnect => "Waiting for user reconnect",
        UpdateEvaluationState.PendingUserLogoff => "Waiting for user logoff",
        UpdateEvaluationState.PendingUpdate => "Waiting for another update",
        UpdateEvaluationState.WaitingRetry => "Waiting to retry",
        UpdateEvaluationState.WaitPresModeOff => "Waiting for presentation mode off",
        UpdateEvaluationState.WaitForOrchestration => "Waiting for orchestration",
        UpdateEvaluationState.Unverified => "Not verified",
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
    public bool CountsAsOutstanding => !EvaluationState.NeedsReboot() && EvaluationState != UpdateEvaluationState.InstallComplete;
    public bool IsUnverified => EvaluationState == UpdateEvaluationState.Unverified || !Enum.IsDefined(EvaluationState);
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
    public bool UpdatePending { get; init; }
    public bool UpdateHardPending { get; init; }

    public RebootStatus WithUpdates(IReadOnlyList<SoftwareUpdateInfo> updates) => this with
    {
        UpdatePending = updates.Any(u => u.EvaluationState.NeedsReboot()),
        UpdateHardPending = updates.Any(u => u.EvaluationState == UpdateEvaluationState.PendingHardReboot)
    };

    /// <summary>PendingFileRenameOperations alone is noisy (often set by AV, drivers), so it is shown but does not count.</summary>
    public bool IsPending => ConfigMgrPending || ConfigMgrHardPending || UpdatePending || UpdateHardPending || ComponentBasedServicing || WindowsUpdate;

    public IReadOnlyList<string> Reasons
    {
        get
        {
            var r = new List<string>();
            if (ConfigMgrPending || ConfigMgrHardPending) r.Add(ConfigMgrHardPending ? "ConfigMgr (hard)" : "ConfigMgr");
            if (UpdatePending || UpdateHardPending) r.Add(UpdateHardPending ? "SCCM update (hard)" : "SCCM update");
            if (ComponentBasedServicing) r.Add("CBS");
            if (WindowsUpdate) r.Add("Windows Update");
            if (PendingFileRename) r.Add("PendingFileRename (info)");
            return r;
        }
    }

    public static RebootStatus NotPending { get; } = new(false, false, null, false, false, false);
}

public sealed record OperatingSystemInfo(
    string Caption,
    string Version,
    DateTime LastBootUpTime,
    int? Ubr = null,
    DateTime? LocalDateTime = null,
    string? TimeZone = null);

/// <summary>An installed Windows hotfix/update from Win32_QuickFixEngineering, optionally enriched with its full SCCM title.</summary>
public sealed record InstalledUpdateInfo(
    string HotFixId,
    string Description,
    DateTime? InstalledOn,
    string? Title = null)
{
    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? Description : Title;
}

/// <summary>Device filter for Active Directory search.</summary>
public enum AdDeviceType
{
    Servers,
    Workstations,
    All,
}

public enum PatchResult { Unknown, No, Yes }

/// <summary>Patch compliance results for specific tracked CVEs (null = check disabled).</summary>
public sealed record CvePatchStatus(
    PatchResult? Iis2BleedPatched = null,
    PatchResult? NemesIisPatched = null,
    PatchResult? Cve2026105519Patched = null);

/// <summary>Result of a status scan of one server.</summary>
public sealed record ServerStatus(
    WinRmTransport Transport,
    OperatingSystemInfo OperatingSystem,
    bool ConfigMgrClientPresent,
    IReadOnlyList<SoftwareUpdateInfo> Updates,
    RebootStatus Reboot,
    bool? IisInstalled = null,
    string? IisServiceState = null,
    IReadOnlyList<InstalledUpdateInfo>? RecentInstalledUpdates = null,
    CvePatchStatus? CvePatches = null);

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
    public string Container => ParentContainer(DistinguishedName);

    public static string ParentContainer(string distinguishedName)
    {
        for (var i = 0; i < distinguishedName.Length; i++)
        {
            if (distinguishedName[i] == '\\') { i++; continue; }
            if (distinguishedName[i] == ',') return distinguishedName[(i + 1)..];
        }
        return distinguishedName;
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
