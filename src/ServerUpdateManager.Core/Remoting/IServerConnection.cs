using ServerUpdateManager.Core.Models;

namespace ServerUpdateManager.Core.Remoting;

/// <summary>Opens connections to servers. One connection per server and job step.</summary>
public interface IRemoteServerService
{
    /// <summary>
    /// Connects to <paramref name="host"/> over WinRM: HTTPS first when configured,
    /// HTTP when HTTPS is unreachable and fallback is allowed.
    /// </summary>
    Task<IServerConnection> ConnectAsync(string host, CancellationToken ct);
}

/// <summary>Low-level CIM calls against one server. Everything here is a single remote call.</summary>
public interface IServerConnection : IDisposable
{
    string Host { get; }
    WinRmTransport Transport { get; }

    Task<OperatingSystemInfo> GetOperatingSystemAsync(CancellationToken ct);

    /// <summary>State of the CcmExec service, or null when the ConfigMgr client is not installed.</summary>
    Task<string?> GetCcmExecStateAsync(CancellationToken ct);

    /// <summary>State of the W3SVC service, or null when IIS is not installed.</summary>
    Task<string?> GetIisStateAsync(CancellationToken ct);

    /// <summary>CCM_SoftwareUpdate where ComplianceState = 0 (what Software Center lists).</summary>
    Task<IReadOnlyList<SoftwareUpdateInfo>> GetUpdatesAsync(CancellationToken ct);

    /// <summary>Explicitly confirmed installed IDs for updates no longer listed as missing.</summary>
    Task<IReadOnlySet<string>> GetInstalledUpdateIdsAsync(CancellationToken ct);

    /// <summary>Most recently installed Windows updates (Win32_QuickFixEngineering), newest first.</summary>
    Task<IReadOnlyList<InstalledUpdateInfo>> GetRecentInstalledUpdatesAsync(int count, CancellationToken ct);

    /// <summary>
    /// Full update titles for QFE hotfixes (Windows Update install history and SCCM), keyed by HotFixId
    /// (e.g. "KB5143584" -> "2026-12 Cumulative Update for Windows Server 2019 ... (KB5143584)").
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> GetUpdateTitlesByKbAsync(IReadOnlyList<InstalledUpdateInfo> hotFixes, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>File version of .NET Framework 4.x System.Web.dll, or null if not present/readable.</summary>
    Task<string?> GetDotNetSystemWebVersionAsync(CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>CCM_SoftwareUpdatesManager.InstallUpdates for the given UpdateIDs. Returns the method's return value.</summary>
    Task<uint> InstallUpdatesAsync(IReadOnlyCollection<string> updateIds, CancellationToken ct);

    Task<RebootStatus> GetRebootStatusAsync(CancellationToken ct);

    /// <summary>Forced restart through Win32_OperatingSystem.Win32ShutdownTracker, logged with the comment.</summary>
    Task RestartAsync(string comment, CancellationToken ct);

    /// <summary>SMS_Client.TriggerSchedule, e.g. the software update scan cycle.</summary>
    Task TriggerScheduleAsync(string scheduleId, CancellationToken ct);
}

/// <summary>ConfigMgr client schedule IDs used by the tool.</summary>
public static class ClientSchedules
{
    public const string SoftwareUpdatesScan = "{00000000-0000-0000-0000-000000000113}";
    public const string SoftwareUpdatesDeploymentEvaluation = "{00000000-0000-0000-0000-000000000108}";
}

/// <summary>A remote call failed in a way the user should read as-is.</summary>
public class RemoteOperationException : Exception
{
    public RemoteOperationException(string message, Exception? inner = null) : base(message, inner) { }
}
