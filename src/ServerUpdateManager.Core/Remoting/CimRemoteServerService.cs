using System.Collections.Concurrent;
using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;
using ServerUpdateManager.Core.Models;

namespace ServerUpdateManager.Core.Remoting;

/// <summary>
/// CIM over WS-Man (WinRM) using Microsoft.Management.Infrastructure. Nothing runs as a script on the
/// server, so the server's PowerShell version does not matter: WinRM serves the WMI calls directly.
/// </summary>
public sealed class CimRemoteServerService : IRemoteServerService
{
    private readonly Func<AdminCredential> _credential;
    private readonly Func<AppSettings> _settings;

    // Remembers which transport worked last time, so later connections go straight to it.
    private readonly ConcurrentDictionary<string, WinRmTransport> _knownTransport = new(StringComparer.OrdinalIgnoreCase);

    public CimRemoteServerService(Func<AdminCredential> credential, Func<AppSettings> settings)
    {
        _credential = credential;
        _settings = settings;
    }

    public async Task<IServerConnection> ConnectAsync(string host, CancellationToken ct)
    {
        var settings = _settings();
        var order = TransportOrder(host, settings);
        Exception? last = null;

        foreach (var transport in order)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var session = await Task.Run(() => OpenSession(host, transport, settings), ct).ConfigureAwait(false);
                _knownTransport[host] = transport;
                return new CimServerConnection(host, transport, session, settings);
            }
            catch (CimException ex) when (transport == WinRmTransport.Https && order.Count > 1 && !CimErrors.IsCertificateOrAuthError(ex))
            {
                // HTTPS listener missing or port closed: try HTTP.
                last = ex;
            }
            catch (CimException ex)
            {
                throw new RemoteOperationException($"{transport.ToString().ToUpperInvariant()}: {CimErrors.Describe(ex)}", ex);
            }
        }

        throw new RemoteOperationException(
            last is CimException cex ? $"Unreachable over HTTPS and HTTP: {CimErrors.Describe(cex)}" : "Unreachable.", last);
    }

    private List<WinRmTransport> TransportOrder(string host, AppSettings settings)
    {
        var order = new List<WinRmTransport>();
        if (settings.PreferHttps) order.Add(WinRmTransport.Https);
        if (!settings.PreferHttps || settings.AllowHttpFallback) order.Add(WinRmTransport.Http);

        // A server that answered on HTTP last time is tried on HTTP first, but HTTPS stays in the list.
        if (_knownTransport.TryGetValue(host, out var known) && order.Remove(known))
            order.Insert(0, known);
        return order;
    }

    private CimSession OpenSession(string host, WinRmTransport transport, AppSettings settings)
    {
        var cred = _credential();
        var options = new WSManSessionOptions
        {
            UseSsl = transport == WinRmTransport.Https,
            DestinationPort = transport == WinRmTransport.Https ? 5986u : 5985u,
            Timeout = TimeSpan.FromSeconds(settings.ConnectTimeoutSeconds),
        };
        options.AddDestinationCredentials(new CimCredential(
            PasswordAuthenticationMechanism.Kerberos, cred.Domain, cred.UserName, cred.Password));

        var session = CimSession.Create(host, options);
        try
        {
            if (!session.TestConnection(out var identity, out var error))
                throw error ?? throw new RemoteOperationException("Connection test failed.");
            identity?.Dispose();
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }
}

internal sealed class CimServerConnection : IServerConnection
{
    private const string ClientSdk = @"root\ccm\ClientSDK";
    private const string Ccm = @"root\ccm";
    private const string Cimv2 = @"root\cimv2";
    private const uint HKLM = 0x80000002;

    private readonly CimSession _session;
    private readonly AppSettings _settings;

    public CimServerConnection(string host, WinRmTransport transport, CimSession session, AppSettings settings)
    {
        Host = host;
        Transport = transport;
        _session = session;
        _settings = settings;
    }

    public string Host { get; }
    public WinRmTransport Transport { get; }

    private CimOperationOptions Options(CancellationToken ct) => new()
    {
        Timeout = TimeSpan.FromSeconds(_settings.OperationTimeoutSeconds),
        CancellationToken = ct,
    };

    private Task<T> Run<T>(Func<T> work, CancellationToken ct) =>
        Task.Run(() =>
        {
            try { return work(); }
            catch (CimException ex) when (ex.NativeErrorCode == NativeErrorCode.Failed && ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            catch (CimException ex)
            {
                throw new RemoteOperationException(CimErrors.Describe(ex), ex);
            }
        }, ct);

    private List<CimInstance> Query(string ns, string wql, CancellationToken ct) =>
        _session.QueryInstances(ns, "WQL", wql, Options(ct)).ToList();

    public Task<OperatingSystemInfo> GetOperatingSystemAsync(CancellationToken ct) => Run(() =>
    {
        var list = Query(Cimv2, "SELECT Caption, Version, LastBootUpTime FROM Win32_OperatingSystem", ct);
        try
        {
            var os = list.First();
            return new OperatingSystemInfo(
                Cim.Str(os, "Caption"),
                Cim.Str(os, "Version"),
                Cim.Date(os, "LastBootUpTime") ?? DateTime.MinValue);
        }
        finally { list.ForEach(i => i.Dispose()); }
    }, ct);

    public Task<string?> GetCcmExecStateAsync(CancellationToken ct) => Run(() =>
    {
        var list = Query(Cimv2, "SELECT Name, State FROM Win32_Service WHERE Name = 'CcmExec'", ct);
        try { return list.Count == 0 ? null : Cim.Str(list[0], "State"); }
        finally { list.ForEach(i => i.Dispose()); }
    }, ct);

    public Task<IReadOnlyList<SoftwareUpdateInfo>> GetUpdatesAsync(CancellationToken ct) => Run<IReadOnlyList<SoftwareUpdateInfo>>(() =>
    {
        var list = QueryUpdates(ct);
        try
        {
            return list.Select(u => new SoftwareUpdateInfo(
                    Cim.Str(u, "UpdateID"),
                    Cim.Str(u, "ArticleID"),
                    Cim.Str(u, "Name"),
                    (UpdateEvaluationState)Cim.UInt(u, "EvaluationState"),
                    Cim.UInt(u, "PercentComplete"),
                    Cim.UInt(u, "ErrorCode"),
                    Cim.Date(u, "Deadline")))
                .OrderBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        finally { list.ForEach(i => i.Dispose()); }
    }, ct);

    private List<CimInstance> QueryUpdates(CancellationToken ct) =>
        Query(ClientSdk, "SELECT * FROM CCM_SoftwareUpdate WHERE ComplianceState = 0", ct);

    public Task<uint> InstallUpdatesAsync(IReadOnlyCollection<string> updateIds, CancellationToken ct) => Run(() =>
    {
        var wanted = new HashSet<string>(updateIds, StringComparer.OrdinalIgnoreCase);
        var all = QueryUpdates(ct);
        try
        {
            var selected = all.Where(u => wanted.Contains(Cim.Str(u, "UpdateID"))).ToArray();
            if (selected.Length == 0) return 0u;

            var args = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("CCMUpdates", selected, CimType.InstanceArray, CimFlags.In),
            };
            using var result = _session.InvokeMethod(ClientSdk, "CCM_SoftwareUpdatesManager", "InstallUpdates", args, Options(ct));
            return Cim.ToUInt(result.ReturnValue?.Value);
        }
        finally { all.ForEach(i => i.Dispose()); }
    }, ct);

    public Task<RebootStatus> GetRebootStatusAsync(CancellationToken ct) => Run(() =>
    {
        bool ccmPending = false, ccmHard = false;
        DateTime? deadline = null;
        try
        {
            using var r = _session.InvokeMethod(ClientSdk, "CCM_ClientUtilities", "DetermineIfRebootPending",
                new CimMethodParametersCollection(), Options(ct));
            ccmPending = Cim.ToBool(r.OutParameters["RebootPending"]?.Value);
            ccmHard = Cim.ToBool(r.OutParameters["IsHardRebootPending"]?.Value);
            deadline = Cim.ToDate(r.OutParameters["RebootDeadline"]?.Value);
        }
        catch (CimException ex) when (ex.NativeErrorCode is NativeErrorCode.InvalidNamespace or NativeErrorCode.InvalidClass or NativeErrorCode.NotFound)
        {
            // No ConfigMgr client: fall through to the Windows checks.
        }

        var cbs = RegistryKeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending", ct);
        var wu = RegistryKeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired", ct);
        var pfro = RegistryMultiStringHasValue(@"SYSTEM\CurrentControlSet\Control\Session Manager", "PendingFileRenameOperations", ct);
        return new RebootStatus(ccmPending, ccmHard, deadline, cbs, wu, pfro);
    }, ct);

    private bool RegistryKeyExists(string key, CancellationToken ct)
    {
        var args = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("hDefKey", HKLM, CimType.UInt32, CimFlags.In),
            CimMethodParameter.Create("sSubKeyName", key, CimType.String, CimFlags.In),
        };
        using var r = _session.InvokeMethod(Cimv2, "StdRegProv", "EnumKey", args, Options(ct));
        return Cim.ToUInt(r.ReturnValue?.Value) == 0;
    }

    private bool RegistryMultiStringHasValue(string key, string value, CancellationToken ct)
    {
        var args = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("hDefKey", HKLM, CimType.UInt32, CimFlags.In),
            CimMethodParameter.Create("sSubKeyName", key, CimType.String, CimFlags.In),
            CimMethodParameter.Create("sValueName", value, CimType.String, CimFlags.In),
        };
        using var r = _session.InvokeMethod(Cimv2, "StdRegProv", "GetMultiStringValue", args, Options(ct));
        return Cim.ToUInt(r.ReturnValue?.Value) == 0
               && r.OutParameters["sValue"]?.Value is string[] values
               && values.Any(v => !string.IsNullOrWhiteSpace(v));
    }

    public Task RestartAsync(string comment, CancellationToken ct) => Run(() =>
    {
        var list = Query(Cimv2, "SELECT * FROM Win32_OperatingSystem", ct);
        try
        {
            var args = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("Timeout", 0u, CimType.UInt32, CimFlags.In),
                CimMethodParameter.Create("Comment", comment, CimType.String, CimFlags.In),
                // SHTDN_REASON_FLAG_PLANNED | MAJOR_SOFTWARE | MINOR_SECURITYFIX
                CimMethodParameter.Create("ReasonCode", 0x80030012u, CimType.UInt32, CimFlags.In),
                // 2 = reboot, 4 = forced
                CimMethodParameter.Create("Flags", 6, CimType.SInt32, CimFlags.In),
            };
            try
            {
                using var r = _session.InvokeMethod(Cimv2, list.First(), "Win32ShutdownTracker", args, Options(ct));
                var rv = Cim.ToUInt(r.ReturnValue?.Value);
                if (rv != 0)
                    throw new RemoteOperationException($"Win32ShutdownTracker returned {rv} (0x{rv:X}).");
            }
            catch (CimException ex) when (CimErrors.IsConnectionLost(ex))
            {
                // The server can drop the connection before answering; the caller waits for the reboot.
            }
            return true;
        }
        finally { list.ForEach(i => i.Dispose()); }
    }, ct);

    public Task TriggerScheduleAsync(string scheduleId, CancellationToken ct) => Run(() =>
    {
        var args = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("sScheduleID", scheduleId, CimType.String, CimFlags.In),
        };
        using var r = _session.InvokeMethod(Ccm, "SMS_Client", "TriggerSchedule", args, Options(ct));
        return true;
    }, ct);

    public void Dispose() => _session.Dispose();
}

/// <summary>Reading CIM property values safely.</summary>
internal static class Cim
{
    public static string Str(CimInstance i, string name) => i.CimInstanceProperties[name]?.Value?.ToString() ?? "";
    public static uint UInt(CimInstance i, string name) => ToUInt(i.CimInstanceProperties[name]?.Value);
    public static DateTime? Date(CimInstance i, string name) => ToDate(i.CimInstanceProperties[name]?.Value);

    public static uint ToUInt(object? v) => v switch
    {
        null => 0,
        uint u => u,
        int n => unchecked((uint)n),
        _ => Convert.ToUInt32(v),
    };

    public static bool ToBool(object? v) => v is bool b ? b : v is not null && Convert.ToBoolean(v);

    public static DateTime? ToDate(object? v) => v switch
    {
        DateTime d when d.Year > 1971 => d.ToLocalTime(),
        _ => null,
    };
}

internal static class CimErrors
{
    // WinHTTP certificate errors and Win32 access denied / logon failure.
    private static readonly HashSet<uint> CertOrAuthCodes =
    [
        12037, 12038, 12044, 12045, 12057, 12169, 12175, 12179, // ERROR_WINHTTP_SECURE_* / cert errors
        5, 1326, 0x80070005, 0x8009030C, 0x80090322,           // access denied, logon failure, SEC_E_*
    ];

    public static uint ErrorCode(CimException ex)
    {
        try
        {
            var p = ex.ErrorData?.CimInstanceProperties["error_Code"]?.Value;
            if (p is not null) return Cim.ToUInt(p);
        }
        catch { /* ErrorData can be incomplete */ }
        return unchecked((uint)ex.HResult);
    }

    public static bool IsCertificateOrAuthError(CimException ex) =>
        ex.NativeErrorCode == NativeErrorCode.AccessDenied || CertOrAuthCodes.Contains(ErrorCode(ex));

    public static bool IsConnectionLost(CimException ex) =>
        ex.NativeErrorCode is NativeErrorCode.Failed or NativeErrorCode.ServerIsShuttingDown
        || ErrorCode(ex) is 12030 or 12152 or 0x80338126;

    public static string Describe(CimException ex)
    {
        var code = ErrorCode(ex);
        var msg = ex.Message.Trim();
        return code == 0 ? msg : $"{msg} (0x{code:X})";
    }
}
