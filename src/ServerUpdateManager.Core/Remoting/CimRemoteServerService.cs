using System.Collections.Concurrent;
using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;
using ServerUpdateManager.Core.Models;

namespace ServerUpdateManager.Core.Remoting;

/// <summary>
/// CIM over WS-Man (WinRM). The ConfigMgr fallback invokes Windows PowerShell on the target.
/// </summary>
public sealed class CimRemoteServerService : IRemoteServerService
{
    private readonly Func<AdminCredential> _credential;
    private readonly Func<AppSettings> _settings;

    // Native mi.dll / wsmsvc.dll can access-violate when 15-20+ threads simultaneously call
    // CimSession.Create / CimSession.Dispose or hammer WS-Man handshakes all at once.
    internal static readonly object SessionLifecycleLock = new();
    private static readonly SemaphoreSlim HandshakeGate = new(4, 4);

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
        CimException? firstError = null;
        for (var i = 0; i < order.Count; i++)
        {
            var transport = order[i];
            var hasNext = i < order.Count - 1;
            ct.ThrowIfCancellationRequested();
            try
            {
                await HandshakeGate.WaitAsync(ct).ConfigureAwait(false);
                CimSession session;
                try
                {
                    session = await Task.Run(() => OpenSession(host, transport, settings), ct).ConfigureAwait(false);
                }
                finally
                {
                    HandshakeGate.Release();
                }
                _knownTransport[host] = transport;
                return new CimServerConnection(host, transport, session, settings);
            }
            catch (CimException ex) when (hasNext && !CimErrors.IsCertificateOrAuthError(ex))
            {
                // Listener missing or port closed: try the other transport.
                firstError ??= ex;
            }
            catch (CimException ex)
            {
                if (firstError is not null)
                    throw new RemoteOperationException($"Unreachable over HTTPS and HTTP: {CimErrors.Describe(ex)}", ex);
                throw new RemoteOperationException($"{transport.ToString().ToUpperInvariant()}: {CimErrors.Describe(ex)}", ex);
            }
        }

        throw new RemoteOperationException(
            firstError is not null ? $"Unreachable over HTTPS and HTTP: {CimErrors.Describe(firstError)}" : "Unreachable.", firstError);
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
        using var passwordCopy = cred.Password.Copy();
        passwordCopy.MakeReadOnly();
        using var options = new WSManSessionOptions
        {
            UseSsl = transport == WinRmTransport.Https,
            DestinationPort = transport == WinRmTransport.Https
                ? AppSettings.NormalizePort(settings.WinRmHttpsPort, 5986u)
                : AppSettings.NormalizePort(settings.WinRmHttpPort, 5985u),
            Timeout = TimeSpan.FromSeconds(Math.Max(1, settings.ConnectTimeoutSeconds)),
        };
        options.AddDestinationCredentials(new CimCredential(
            PasswordAuthenticationMechanism.Kerberos, cred.Domain, cred.UserName, passwordCopy));

        CimSession session;
        lock (SessionLifecycleLock)
            session = CimSession.Create(host, options);
        try
        {
            CimInstance? identity = null;
            try
            {
                if (!session.TestConnection(out identity, out var error))
                    throw error ?? throw new RemoteOperationException("Connection test failed.");
            }
            finally
            {
                identity?.Dispose();
            }
            return session;
        }
        catch
        {
            lock (SessionLifecycleLock)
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
    private string _windowsDir = @"C:\Windows";

    public CimServerConnection(string host, WinRmTransport transport, CimSession session, AppSettings settings)
    {
        Host = host;
        Transport = transport;
        _session = session;
        _settings = settings;
    }

    public string Host { get; }
    public WinRmTransport Transport { get; }

    private CimOperationOptions Options(CancellationToken ct, TimeSpan? timeoutOverride = null) => new()
    {
        Timeout = timeoutOverride ?? TimeSpan.FromSeconds(Math.Max(1, _settings.OperationTimeoutSeconds)),
        CancellationToken = ct,
    };

    private Task<T> Run<T>(Func<T> work, CancellationToken ct) =>
        Task.Run(() =>
        {
            try { return work(); }
            catch (CimException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            catch (CimException ex)
            {
                throw new RemoteOperationException(CimErrors.Describe(ex), ex);
            }
        }, ct);

    private List<CimInstance> Query(string ns, string wql, CancellationToken ct, TimeSpan? timeoutOverride = null)
    {
        using var opts = Options(ct, timeoutOverride);
        return _session.QueryInstances(ns, "WQL", wql, opts).ToList();
    }

    /// <summary>Retries a core WMI query once on a transient WS-Man operation timeout (0x80338029, e.g. WmiPrvSE recycle).</summary>
    private List<CimInstance> QueryWithTimeoutRetry(string ns, string wql, CancellationToken ct)
    {
        try
        {
            return Query(ns, wql, ct);
        }
        catch (CimException ex) when (!ct.IsCancellationRequested && CimErrors.IsOperationTimeoutError(ex))
        {
            var retryTimeout = TimeSpan.FromSeconds(Math.Clamp(_settings.OperationTimeoutSeconds, 10, 45));
            return Query(ns, wql, ct, retryTimeout);
        }
    }

    public Task<OperatingSystemInfo> GetOperatingSystemAsync(CancellationToken ct) => Run(() =>
    {
        var list = QueryWithTimeoutRetry(Cimv2, "SELECT Caption, Version, LastBootUpTime, WindowsDirectory, LocalDateTime, CurrentTimeZone FROM Win32_OperatingSystem", ct);
        try
        {
            if (list.Count == 0)
                throw new RemoteOperationException("Win32_OperatingSystem returned no instances.");
            var os = list[0];
            var winDir = Cim.Str(os, "WindowsDirectory");
            if (!string.IsNullOrWhiteSpace(winDir)) _windowsDir = winDir.TrimEnd('\\');
            int? ubr = null;
            try
            {
                var dword = RegistryDWordValue(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR", ct);
                if (dword is uint u && u <= int.MaxValue) ubr = (int)u;
            }
            catch (CimException) when (!ct.IsCancellationRequested)
            {
                // Older/restricted hosts without UBR still return OS info.
            }

            var tzOffset = Cim.ToNullableInt(os.CimInstanceProperties["CurrentTimeZone"]?.Value);
            var serverLocalTime = Cim.ToServerLocalTime(os.CimInstanceProperties["LocalDateTime"]?.Value, tzOffset);
            string? tzName = null;
            try
            {
                var tzList = Query(Cimv2, "SELECT StandardName FROM Win32_TimeZone", ct);
                try
                {
                    if (tzList.Count > 0)
                        tzName = Cim.Str(tzList[0], "StandardName");
                }
                finally { tzList.ForEach(i => i.Dispose()); }
            }
            catch (CimException) when (!ct.IsCancellationRequested)
            {
                // Fall back to numeric UTC offset if Win32_TimeZone is unavailable.
            }

            return new OperatingSystemInfo(
                Cim.Str(os, "Caption"),
                Cim.Str(os, "Version"),
                Cim.Date(os, "LastBootUpTime") ?? DateTime.MinValue,
                ubr,
                serverLocalTime,
                Cim.FormatTimeZone(tzOffset, tzName));
        }
        finally { list.ForEach(i => i.Dispose()); }
    }, ct);

    public Task<string?> GetDotNetSystemWebVersionAsync(CancellationToken ct) => Run<string?>(() =>
    {
        string[] paths =
        [
            $@"{_windowsDir}\Microsoft.NET\Framework64\v4.0.30319\System.Web.dll",
            $@"{_windowsDir}\Microsoft.NET\Framework\v4.0.30319\System.Web.dll",
        ];
        foreach (var path in paths)
        {
            var escaped = path.Replace("\\", "\\\\").Replace("'", "\\'");
            try
            {
                var fileTimeout = TimeSpan.FromSeconds(Math.Clamp(_settings.OperationTimeoutSeconds, 10, 30));
                var list = Query(Cimv2, $"SELECT Version FROM CIM_DataFile WHERE Name = '{escaped}'", ct, fileTimeout);
                try
                {
                    if (list.Count == 0) continue;
                    var ver = Cim.Str(list[0], "Version");
                    if (!string.IsNullOrWhiteSpace(ver)) return ver;
                }
                finally { list.ForEach(i => i.Dispose()); }
            }
            catch (CimException) when (!ct.IsCancellationRequested)
            {
                // File missing or unreadable; try next path or return null.
            }
        }
        return null;
    }, ct);

    public Task<string?> GetCcmExecStateAsync(CancellationToken ct) => GetServiceStateAsync("CcmExec", ct);

    public Task<string?> GetIisStateAsync(CancellationToken ct) => GetServiceStateAsync("W3SVC", ct);

    private Task<string?> GetServiceStateAsync(string serviceName, CancellationToken ct) => Run(() =>
    {
        var list = QueryWithTimeoutRetry(Cimv2, $"SELECT Name, State FROM Win32_Service WHERE Name = '{serviceName}'", ct);
        try { return list.Count == 0 ? null : Cim.Str(list[0], "State"); }
        finally { list.ForEach(i => i.Dispose()); }
    }, ct);

    public Task<IReadOnlyList<SoftwareUpdateInfo>> GetUpdatesAsync(CancellationToken ct) => Run<IReadOnlyList<SoftwareUpdateInfo>>(() =>
    {
        // Select only the fields we need so large Description/Summary blobs don't exceed WinRM MaxEnvelopeSizekb (0x80338048).
        var list = QueryWithTimeoutRetry(ClientSdk,
            "SELECT UpdateID, ArticleID, Name, EvaluationState, PercentComplete, ErrorCode, Deadline FROM CCM_SoftwareUpdate WHERE ComplianceState = 0",
            ct);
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

    private List<CimInstance> QueryUpdatesFull(CancellationToken ct) =>
        Query(ClientSdk, "SELECT * FROM CCM_SoftwareUpdate WHERE ComplianceState = 0", ct);

    public Task<IReadOnlySet<string>> GetInstalledUpdateIdsAsync(CancellationToken ct) => Run<IReadOnlySet<string>>(() =>
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Collect(string ns, string query, string property)
        {
            var rows = Query(ns, query, ct);
            try
            {
                foreach (var row in rows)
                {
                    var id = Cim.Str(row, property);
                    if (!string.IsNullOrWhiteSpace(id)) ids.Add(id);
                }
            }
            finally { rows.ForEach(i => i.Dispose()); }
        }

        Collect(ClientSdk, "SELECT UpdateID FROM CCM_SoftwareUpdate WHERE ComplianceState = 1", "UpdateID");
        // Some client versions remove completed deployments from ClientSDK entirely.
        try
        {
            Collect(@"root\ccm\SoftwareUpdates\UpdatesStore",
                "SELECT UniqueId FROM CCM_UpdateStatus WHERE Status = 'Installed'", "UniqueId");
        }
        catch (CimException ex) when (ex.NativeErrorCode is NativeErrorCode.InvalidNamespace or NativeErrorCode.InvalidClass or NativeErrorCode.NotFound
            || (!ct.IsCancellationRequested && CimErrors.IsEnvelopeSizeError(ex)))
        {
            // Only explicit ClientSDK positives can be trusted on this client.
        }
        return ids;
    }, ct);

    public Task<IReadOnlyList<InstalledUpdateInfo>> GetRecentInstalledUpdatesAsync(int count, CancellationToken ct) =>
        Run<IReadOnlyList<InstalledUpdateInfo>>(() =>
        {
            // Cap QFE timeout at 45s so a slow/hung CBS store doesn't stall a parallel scan slot for 2 minutes
            // and never fails the whole server scan (OS UBR + System.Web.dll still evaluate CVEs accurately).
            var qfeTimeout = TimeSpan.FromSeconds(Math.Clamp(_settings.OperationTimeoutSeconds, 10, 45));
            List<CimInstance> list;
            var includeDescription = true;
            try
            {
                list = Query(Cimv2, "SELECT HotFixID, Description, InstalledOn FROM Win32_QuickFixEngineering", ct, qfeTimeout);
            }
            catch (CimException ex) when (!ct.IsCancellationRequested && CimErrors.IsEnvelopeSizeError(ex))
            {
                // Retry with a smaller projection when the server has a tight WinRM MaxEnvelopeSizekb limit.
                includeDescription = false;
                try
                {
                    list = Query(Cimv2, "SELECT HotFixID, InstalledOn FROM Win32_QuickFixEngineering", ct, qfeTimeout);
                }
                catch (CimException ex2) when (!ct.IsCancellationRequested && (CimErrors.IsEnvelopeSizeError(ex2) || CimErrors.IsOperationTimeoutError(ex2)))
                {
                    return [];
                }
            }
            catch (CimException ex) when (!ct.IsCancellationRequested && CimErrors.IsOperationTimeoutError(ex))
            {
                return [];
            }
            try
            {
                var ordered = list.Select(h => new InstalledUpdateInfo(
                        Cim.Str(h, "HotFixID"),
                        includeDescription ? Cim.Str(h, "Description") : "",
                        Cim.ParseHotFixDate(h.CimInstanceProperties["InstalledOn"]?.Value)))
                    .OrderByDescending(h => h.InstalledOn ?? DateTime.MinValue)
                    .ThenByDescending(h => h.HotFixId, StringComparer.OrdinalIgnoreCase);
                return (count > 0 ? ordered.Take(count) : ordered).ToList();
            }
            finally { list.ForEach(i => i.Dispose()); }
        }, ct);

    public Task<IReadOnlyDictionary<string, string>> GetUpdateTitlesByKbAsync(
        IReadOnlyList<InstalledUpdateInfo> hotFixes, CancellationToken ct) =>
        Run<IReadOnlyDictionary<string, string>>(() =>
        {
            var articles = hotFixes
                .Select(h => ExtractArticleId(h.HotFixId))
                .Where(a => a.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (articles.Count == 0) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // Targeted lookup (at most a handful of rows) so bulk Check status stays fast and under WinRM 500 KB limit.
            var candidates = CollectTargetedSccmCandidates(articles, ct);
            return UpdateTitleMatcher.Match(hotFixes, candidates);
        }, ct);

    public async Task<IReadOnlyList<InstalledUpdateInfo>> GetInstalledUpdateHistoryAsync(int maxCount, CancellationToken ct)
    {
        var qfe = await GetRecentInstalledUpdatesAsync(0, ct).ConfigureAwait(false);
        return await Run<IReadOnlyList<InstalledUpdateInfo>>(() =>
        {
            var candidates = new List<UpdateTitleCandidate>();
            try
            {
                var payload = RunLocalPowerShellWithOutput(BuildInstalledHistoryScript(), ct, timeoutSeconds: 30);
                candidates.AddRange(UpdateTitleMatcher.ParseHistoryPayload(payload));
            }
            catch (RemoteOperationException) when (!ct.IsCancellationRequested)
            {
                // Fall back to targeted SCCM + QFE if local history script cannot run on this host.
            }
            catch (CimException) when (!ct.IsCancellationRequested)
            {
                // Fall back to targeted SCCM + QFE.
            }

            var topArticles = qfe.Take(Math.Max(maxCount, 10))
                .Select(h => ExtractArticleId(h.HotFixId))
                .Where(a => a.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (topArticles.Count > 0)
                candidates.AddRange(CollectTargetedSccmCandidates(topArticles, ct));

            return UpdateTitleMatcher.BuildInstalledHistory(qfe, candidates, maxCount);
        }, ct).ConfigureAwait(false);
    }

    private List<UpdateTitleCandidate> CollectTargetedSccmCandidates(IReadOnlyList<string> articles, CancellationToken ct)
    {
        var candidates = new List<UpdateTitleCandidate>();
        var lookupTimeout = TimeSpan.FromSeconds(Math.Clamp(_settings.OperationTimeoutSeconds, 10, 15));
        void Lookup(string ns, string className, string articleProp, string titleProp, string? extraSelect,
            Func<CimInstance, UpdateTitleCandidate> map)
        {
            var where = string.Join(" OR ", articles.Select(a => $"{articleProp} = '{a}'"));
            var select = string.IsNullOrEmpty(extraSelect) ? $"{articleProp}, {titleProp}" : $"{articleProp}, {titleProp}, {extraSelect}";
            try
            {
                var rows = Query(ns, $"SELECT {select} FROM {className} WHERE {where}", ct, lookupTimeout);
                try
                {
                    foreach (var row in rows)
                    {
                        var c = map(row);
                        if (c.Title.Length > 0) candidates.Add(c);
                    }
                }
                finally { rows.ForEach(i => i.Dispose()); }
            }
            catch (CimException) when (!ct.IsCancellationRequested)
            {
                // Optional SCCM title enrichment must never fail a scan.
            }
        }

        Lookup(@"root\ccm\SoftwareUpdates\UpdatesStore", "CCM_UpdateStatus", "Article", "Title", "Status",
            row => UpdateTitleCandidate.Create(Cim.Str(row, "Article"), Cim.Str(row, "Title"), UpdateTitleSource.SccmUpdatesStore,
                installed: string.Equals(Cim.Str(row, "Status"), "Installed", StringComparison.OrdinalIgnoreCase)));
        var found = candidates.SelectMany(c => c.Articles).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = articles.Where(a => !found.Contains(a)).ToList();
        if (missing.Count > 0)
        {
            var where = string.Join(" OR ", missing.Select(a => $"ArticleID = '{a}'"));
            try
            {
                var rows = Query(ClientSdk, $"SELECT ArticleID, Name FROM CCM_SoftwareUpdate WHERE {where}", ct, lookupTimeout);
                try
                {
                    foreach (var row in rows)
                    {
                        var c = UpdateTitleCandidate.Create(Cim.Str(row, "ArticleID"), Cim.Str(row, "Name"), UpdateTitleSource.SccmClientSdk);
                        if (c.Title.Length > 0) candidates.Add(c);
                    }
                }
                finally { rows.ForEach(i => i.Dispose()); }
            }
            catch (CimException) when (!ct.IsCancellationRequested)
            {
                // Optional ClientSDK lookup.
            }
        }
        return candidates;
    }

    internal static string ExtractArticleId(string? hotFixId) => UpdateTitleMatcher.ExtractArticleId(hotFixId);

    public Task<uint> InstallUpdatesAsync(IReadOnlyCollection<string> updateIds, CancellationToken ct) => Run(() =>
    {
        var wanted = new HashSet<string>(updateIds, StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return 0u;

        List<CimInstance> all;
        try
        {
            all = QueryUpdatesFull(ct);
        }
        catch (CimException ex) when (!ct.IsCancellationRequested && CimErrors.IsEnvelopeSizeError(ex))
        {
            // Full CCM_SoftwareUpdate instances exceeded WinRM MaxEnvelopeSizekb; invoke locally on the server.
            foreach (var batch in wanted.Chunk(15))
                RunLocalPowerShell(BuildInstallUpdatesScript(batch), ct);
            return 0u;
        }
        try
        {
            var matched = all.Where(u => wanted.Contains(Cim.Str(u, "UpdateID"))).ToArray();
            if (matched.Length == 0) return 0u;

            // Clone instances so they are detached from the query result before passing back over WS-Man.
            var clones = matched.Select(u => new CimInstance(u)).ToArray();
            try
            {
                using var args = new CimMethodParametersCollection
                {
                    CimMethodParameter.Create("CCMUpdates", clones, CimType.InstanceArray, CimFlags.In),
                };
                using var opts = Options(ct);
                using var result = _session.InvokeMethod(ClientSdk, "CCM_SoftwareUpdatesManager", "InstallUpdates", args, opts);
                return RequireReturnCode(result.ReturnValue?.Value, "InstallUpdates");
            }
            catch (CimException ex) when (!ct.IsCancellationRequested && ShouldFallbackToLocalInvoke(ex))
            {
                // WS-Man often rejects embedded CCM_SoftwareUpdate instance arrays (0x80041008 / 0x80041001 / NotFound / 0x80338048).
                // Fall back to invoking InstallUpdates locally on the target server via Win32_Process.Create.
                // Chunk to stay well under the Win32_Process.Create command-line length limit.
                foreach (var batch in matched.Select(u => Cim.Str(u, "UpdateID")).Chunk(15))
                    RunLocalPowerShell(BuildInstallUpdatesScript(batch), ct);
                return 0u;
            }
            finally
            {
                foreach (var clone in clones) clone.Dispose();
            }
        }
        finally { all.ForEach(i => i.Dispose()); }
    }, ct);

    public Task<RebootStatus> GetRebootStatusAsync(CancellationToken ct) => Run(() =>
    {
        bool ccmPending = false, ccmHard = false;
        DateTime? deadline = null;
        try
        {
            using var r = InvokeDetermineIfRebootPending(ct);
            if (r.ReturnValue?.Value is not null)
            {
                var rv = Cim.ToUInt(r.ReturnValue.Value);
                if (rv != 0) throw new RemoteOperationException($"DetermineIfRebootPending returned 0x{rv:X8}.");
            }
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

    private CimMethodResult InvokeDetermineIfRebootPending(CancellationToken ct)
    {
        try
        {
            using var emptyArgs = new CimMethodParametersCollection();
            using var opts = Options(ct);
            return _session.InvokeMethod(ClientSdk, "CCM_ClientUtilities", "DetermineIfRebootPending", emptyArgs, opts);
        }
        catch (CimException ex) when (!ct.IsCancellationRequested && CimErrors.IsOperationTimeoutError(ex))
        {
            using var emptyArgs = new CimMethodParametersCollection();
            var retryTimeout = TimeSpan.FromSeconds(Math.Clamp(_settings.OperationTimeoutSeconds, 10, 30));
            using var opts = Options(ct, retryTimeout);
            return _session.InvokeMethod(ClientSdk, "CCM_ClientUtilities", "DetermineIfRebootPending", emptyArgs, opts);
        }
    }

    private bool RegistryKeyExists(string key, CancellationToken ct)
    {
        using var args = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("hDefKey", HKLM, CimType.UInt32, CimFlags.In),
            CimMethodParameter.Create("sSubKeyName", key, CimType.String, CimFlags.In),
        };
        using var opts = Options(ct);
        using var r = _session.InvokeMethod(Cimv2, "StdRegProv", "EnumKey", args, opts);
        return RequireReturnCode(r.ReturnValue?.Value, "EnumKey") switch
        {
            0 => true,
            2 or 3 => false,
            var code => throw new RemoteOperationException($"Cannot verify pending restart (registry error {code}).")
        };
    }

    private uint? RegistryDWordValue(string key, string value, CancellationToken ct)
    {
        using var args = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("hDefKey", HKLM, CimType.UInt32, CimFlags.In),
            CimMethodParameter.Create("sSubKeyName", key, CimType.String, CimFlags.In),
            CimMethodParameter.Create("sValueName", value, CimType.String, CimFlags.In),
        };
        using var opts = Options(ct);
        using var r = _session.InvokeMethod(Cimv2, "StdRegProv", "GetDWORDValue", args, opts);
        return Cim.ToUInt(r.ReturnValue?.Value) == 0 && r.OutParameters["uValue"]?.Value is { } v
            ? Cim.ToUInt(v)
            : null;
    }

    private bool RegistryMultiStringHasValue(string key, string value, CancellationToken ct)
    {
        using var args = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("hDefKey", HKLM, CimType.UInt32, CimFlags.In),
            CimMethodParameter.Create("sSubKeyName", key, CimType.String, CimFlags.In),
            CimMethodParameter.Create("sValueName", value, CimType.String, CimFlags.In),
        };
        using var opts = Options(ct);
        try
        {
            using var r = _session.InvokeMethod(Cimv2, "StdRegProv", "GetMultiStringValue", args, opts);
            return Cim.ToUInt(r.ReturnValue?.Value) == 0
                   && r.OutParameters["sValue"]?.Value is string[] values
                   && values.Any(v => !string.IsNullOrWhiteSpace(v));
        }
        catch (CimException ex) when (!ct.IsCancellationRequested && CimErrors.IsEnvelopeSizeError(ex))
        {
            // A multi-string value (e.g. PendingFileRenameOperations) that exceeds WinRM MaxEnvelopeSizekb is definitely non-empty.
            return true;
        }
    }

    public Task RestartAsync(string comment, CancellationToken ct) => Run(() =>
    {
        var list = Query(Cimv2, "SELECT Name FROM Win32_OperatingSystem", ct);
        try
        {
            using var args = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("Timeout", 0u, CimType.UInt32, CimFlags.In),
                CimMethodParameter.Create("Comment", comment, CimType.String, CimFlags.In),
                // SHTDN_REASON_FLAG_PLANNED | MAJOR_SOFTWARE | MINOR_SECURITYFIX
                CimMethodParameter.Create("ReasonCode", 0x80030012u, CimType.UInt32, CimFlags.In),
                // 2 = reboot, 4 = forced
                CimMethodParameter.Create("Flags", 6, CimType.SInt32, CimFlags.In),
            };
            using var opts = Options(ct);
            try
            {
                if (list.Count == 0)
                    throw new RemoteOperationException("Win32_OperatingSystem returned no instances.");
                using var r = _session.InvokeMethod(Cimv2, list[0], "Win32ShutdownTracker", args, opts);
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
        try
        {
            using var args = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("sScheduleID", scheduleId, CimType.String, CimFlags.In),
            };
            using var opts = Options(ct);
            using var r = _session.InvokeMethod(Ccm, "SMS_Client", "TriggerSchedule", args, opts);
            if (r.ReturnValue?.Value is not null)
            {
                var rv = Cim.ToUInt(r.ReturnValue.Value);
                if (rv != 0)
                    throw new RemoteOperationException($"TriggerSchedule({scheduleId}) returned 0x{rv:X8}.");
            }
            return true;
        }
        catch (CimException ex) when (!ct.IsCancellationRequested && ShouldFallbackToLocalInvoke(ex))
        {
            // Fall back to invoking TriggerSchedule locally on the target server via Win32_Process.Create.
            RunLocalPowerShell(BuildTriggerScheduleScript(scheduleId), ct, allowVoidReturn: true);
            return true;
        }
    }, ct);

    private static bool ShouldFallbackToLocalInvoke(CimException ex) =>
        ex.NativeErrorCode is not (NativeErrorCode.AccessDenied or NativeErrorCode.InvalidNamespace or NativeErrorCode.InvalidClass);

    private void RunLocalPowerShell(string script, CancellationToken ct, bool allowVoidReturn = false)
    {
        var key = $@"SOFTWARE\SUM-{Guid.NewGuid():N}";
        var raw = ExecuteLocalPowerShell(WrapScript(script, key, allowVoidReturn), key, ct, timeoutSeconds: 60);
        ValidateFallbackResult(raw);
    }

    private string RunLocalPowerShellWithOutput(string script, CancellationToken ct, int timeoutSeconds = 30)
    {
        var key = $@"SOFTWARE\SUM-{Guid.NewGuid():N}";
        var raw = ExecuteLocalPowerShell(WrapOutputScript(script, key), key, ct, timeoutSeconds);
        if (raw is null || !raw.StartsWith("OK:", StringComparison.Ordinal))
            throw new RemoteOperationException($"PowerShell query failed: {raw ?? "no result returned"}");
        return raw[3..];
    }

    private string? ExecuteLocalPowerShell(string wrappedScript, string key, CancellationToken ct, int timeoutSeconds)
    {
        // Win32_Process.Create only acknowledges startup. Use a unique, volatile result key
        // restricted by the HKLM software ACL, then remove it via the same CIM session.
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(wrappedScript));
        var cmd = $"powershell.exe -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -EncodedCommand {encoded}";

        uint pid;
        using (var args = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("CommandLine", cmd, CimType.String, CimFlags.In),
        })
        using (var opts = Options(ct))
        using (var r = _session.InvokeMethod(Cimv2, "Win32_Process", "Create", args, opts))
        {
            var rv = RequireReturnCode(r.ReturnValue?.Value, "Win32_Process.Create");
            if (rv != 0)
                throw new RemoteOperationException($"Win32_Process.Create failed with code {rv}.");
            pid = Cim.ToUInt(r.OutParameters["ProcessId"]?.Value);
        }

        if (pid == 0) throw new RemoteOperationException("PowerShell did not return a process ID.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                var token = timeout.Token;
                while (true)
                {
                    if (token.WaitHandle.WaitOne(350)) token.ThrowIfCancellationRequested();
                    var running = Query(Cimv2, $"SELECT ProcessId FROM Win32_Process WHERE ProcessId = {pid}", token);
                    running.ForEach(i => i.Dispose());
                    if (running.Count == 0) break;
                }
                using var args = new CimMethodParametersCollection
                {
                    CimMethodParameter.Create("hDefKey", HKLM, CimType.UInt32, CimFlags.In),
                    CimMethodParameter.Create("sSubKeyName", key, CimType.String, CimFlags.In),
                    CimMethodParameter.Create("sValueName", "Result", CimType.String, CimFlags.In),
                };
                using var readOptions = Options(token);
                using var read = _session.InvokeMethod(Cimv2, "StdRegProv", "GetStringValue", args, readOptions);
                var code = RequireReturnCode(read.ReturnValue?.Value, "GetStringValue");
                if (code != 0)
                    throw new RemoteOperationException($"PowerShell result unavailable (registry error {code}).");
                return read.OutParameters["sValue"]?.Value as string;
            }
            catch (Exception ex) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new RemoteOperationException($"PowerShell timed out after {timeoutSeconds} seconds.", ex);
            }
        }
        finally
        {
            try
            {
                using var cleanup = new CimMethodParametersCollection
                {
                    CimMethodParameter.Create("hDefKey", HKLM, CimType.UInt32, CimFlags.In),
                    CimMethodParameter.Create("sSubKeyName", key, CimType.String, CimFlags.In),
                };
                using var opts = new CimOperationOptions { Timeout = TimeSpan.FromSeconds(5) };
                using var result = _session.InvokeMethod(Cimv2, "StdRegProv", "DeleteKey", cleanup, opts);
            }
            catch (CimException) { /* Volatile key also expires at reboot. */ }
        }
    }

    internal static string WrapOutputScript(string script, string key) => $$"""
        $ErrorActionPreference = 'Stop'
        $key = [Microsoft.Win32.Registry]::LocalMachine.CreateSubKey('{{key}}', [Microsoft.Win32.RegistryKeyPermissionCheck]::ReadWriteSubTree, [Microsoft.Win32.RegistryOptions]::Volatile)
        try {
            $lines = @(& { {{script}} })
            $text = ($lines -join "`n")
            if ($text.Length -gt 60000) { $text = $text.Substring(0, 60000) }
            $key.SetValue('Result', 'OK:' + $text)
        } catch {
            $key.SetValue('Result', 'Error: ' + $_.Exception.Message)
            exit 1
        } finally { $key.Dispose() }
        """;

    /// <summary>
    /// Fast local collector for installed OS, .NET Framework, and Servicing Stack updates:
    /// 1) WUA COM QueryHistory (~100 ms), 2) indexed Get-WinEvent fallback (~400 ms), 3) CBS Servicing Stack packages.
    /// </summary>
    internal static string BuildInstalledHistoryScript() => """
        $noise = 'KB2267602|KB4052623|KB890830|KB915597|KB2461484|KB4023057|KB5001716|Security Intelligence|Defender Antivirus|Malicious Software Removal|WindowsAppRuntime'
        $rows = New-Object System.Collections.Generic.List[string]
        $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        function Add-Row([DateTime]$dt, [string]$title) {
            if ([string]::IsNullOrWhiteSpace($title) -or $title -match $noise) { return }
            $t = ($title -replace '[\r\n\t]+', ' ').Trim()
            if ($t -notmatch 'KB\d{5,8}|Servicing Stack|\.NET') { return }
            if ($seen.Add($t)) { $rows.Add($dt.ToString('yyyy-MM-dd HH:mm:ss') + "`t" + $t) }
        }
        try {
            $s = (New-Object -ComObject Microsoft.Update.Session).CreateUpdateSearcher()
            $n = $s.GetTotalHistoryCount()
            if ($n -gt 0) {
                foreach ($h in $s.QueryHistory(0, [Math]::Min($n, 300))) {
                    if ($h.ResultCode -eq 2 -and $h.Operation -eq 1) {
                        Add-Row $h.Date.ToLocalTime() $h.Title
                        if ($rows.Count -ge 25) { break }
                    }
                }
            }
        } catch { }
        if ($rows.Count -lt 10) {
            try {
                $evs = Get-WinEvent -FilterHashtable @{ LogName='System'; ProviderName='Microsoft-Windows-WindowsUpdateClient'; Id=19 } -MaxEvents 300 -ErrorAction SilentlyContinue
                foreach ($e in $evs) {
                    if ($e.Properties.Count -gt 0 -and $e.TimeCreated) {
                        Add-Row $e.TimeCreated ([string]$e.Properties[0].Value)
                        if ($rows.Count -ge 25) { break }
                    }
                }
            } catch { }
        }
        try {
            $cbsRoot = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\Packages'
            $hasDotNet = @($rows | Where-Object { $_ -match '\.NET' }).Count -gt 0
            $cbsKeys = (Get-Item $cbsRoot -ErrorAction SilentlyContinue).GetSubKeyNames() | Where-Object {
                $_ -like 'Package_for_ServicingStack*' -or (-not $hasDotNet -and $_ -like 'Package_for_DotNetRollup*')
            }
            foreach ($k in $cbsKeys) {
                $p = Get-ItemProperty "$cbsRoot\$k" -ErrorAction SilentlyContinue
                if ($p.CurrentState -eq 112 -and $null -ne $p.InstallTimeHigh -and $null -ne $p.InstallTimeLow) {
                    $ft = ([Int64]$p.InstallTimeHigh -shl 32) -bor ([Int64]$p.InstallTimeLow -band 0xFFFFFFFFL)
                    if ($ft -gt 0) {
                        $ver = ($k -split '~~')[-1]
                        $label = if ($k -like 'Package_for_DotNetRollup*') { ".NET Framework Cumulative Update ($ver)" } else { "Servicing Stack Update ($ver)" }
                        Add-Row ([DateTime]::FromFileTime($ft)) $label
                    }
                }
            }
        } catch { }
        $rows
        """;

    private static uint RequireReturnCode(object? value, string method) =>
        value is null ? throw new RemoteOperationException($"{method} did not return a result.") : Cim.ToUInt(value);

    internal static void ValidateFallbackResult(string? result)
    {
        if (result != "OK")
            throw new RemoteOperationException($"SCCM PowerShell fallback failed: {result ?? "no result returned"}");
    }

    internal static string WrapScript(string script, string key, bool allowVoidReturn = false)
    {
        var check = allowVoidReturn
            ? "if ($null -ne $result -and $null -ne $result.ReturnValue -and $result.ReturnValue -ne 0) { throw ('SCCM error 0x{0:X8}' -f $result.ReturnValue) }"
            : "if ($null -eq $result -or $null -eq $result.ReturnValue) { throw 'No SCCM return code' }; if ($result.ReturnValue -ne 0) { throw ('SCCM error 0x{0:X8}' -f $result.ReturnValue) }";
        return $$"""
            $ErrorActionPreference = 'Stop'
            $key = [Microsoft.Win32.Registry]::LocalMachine.CreateSubKey('{{key}}', [Microsoft.Win32.RegistryKeyPermissionCheck]::ReadWriteSubTree, [Microsoft.Win32.RegistryOptions]::Volatile)
            try {
                $result = & { {{script}} }
                {{check}}
                $key.SetValue('Result', 'OK')
            } catch {
                $key.SetValue('Result', 'Error: ' + $_.Exception.Message)
                exit 1
            } finally { $key.Dispose() }
            """;
    }

    internal static string BuildInstallUpdatesScript(IEnumerable<string> updateIds)
    {
        var quoted = string.Join(",", updateIds.Select(id => "'" + id.Replace("'", "''") + "'"));
        return $"$ids = @({quoted}); " +
               "$u = @(Get-CimInstance -Namespace 'root\\ccm\\ClientSDK' -ClassName 'CCM_SoftwareUpdate' -Filter 'ComplianceState = 0' | Where-Object { $ids -contains $_.UpdateID }); " +
               "if ($u.Count -eq 0) { @{ ReturnValue = 0 } } else { Invoke-CimMethod -Namespace 'root\\ccm\\ClientSDK' -ClassName 'CCM_SoftwareUpdatesManager' -MethodName 'InstallUpdates' -Arguments @{ CCMUpdates = [CimInstance[]]$u } }";
    }

    internal static string BuildTriggerScheduleScript(string scheduleId)
    {
        var quoted = "'" + scheduleId.Replace("'", "''") + "'";
        return $"Invoke-CimMethod -Namespace 'root\\ccm' -ClassName 'SMS_Client' -MethodName 'TriggerSchedule' -Arguments @{{ sScheduleID = {quoted} }}";
    }

    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (CimRemoteServerService.SessionLifecycleLock)
            _session.Dispose();
    }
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

    public static int? ToNullableInt(object? v) => v switch
    {
        null => null,
        short s => s,
        int i => i,
        long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
        ushort us => us,
        uint ui when ui <= int.MaxValue => (int)ui,
        _ => int.TryParse(v.ToString(), out var parsed) ? parsed : null,
    };

    /// <summary>
    /// Converts CIM LocalDateTime to the remote server's own wall-clock time using its CurrentTimeZone offset
    /// (in minutes from UTC), so servers in other time zones display their own local time instead of the admin PC's.
    /// </summary>
    public static DateTime? ToServerLocalTime(object? v, int? offsetMinutes)
    {
        if (v is not DateTime d || d.Year <= 1971) return null;
        if (offsetMinutes is int off && off is >= -840 and <= 840)
            return DateTime.SpecifyKind(d.ToUniversalTime().AddMinutes(off), DateTimeKind.Unspecified);
        return d.ToLocalTime();
    }

    public static string? FormatTimeZone(int? offsetMinutes, string? standardName)
    {
        string? utc = null;
        if (offsetMinutes is int off && off is >= -840 and <= 840)
        {
            var sign = off >= 0 ? "+" : "-";
            var abs = Math.Abs(off);
            utc = $"UTC{sign}{abs / 60:D2}:{abs % 60:D2}";
        }
        var name = standardName?.Trim();
        if (string.IsNullOrEmpty(name)) return utc;
        return utc is null ? name : $"{utc} ({name})";
    }

    /// <summary>
    /// Parses Win32_QuickFixEngineering.InstalledOn, which is usually a US date string ("M/d/yyyy"),
    /// occasionally an ISO date or a 16-hex-digit FILETIME string.
    /// </summary>
    public static DateTime? ParseHotFixDate(object? v)
    {
        if (v is DateTime d) return d.Year > 1971 ? d.ToLocalTime() : null;
        var s = v?.ToString()?.Trim();
        if (string.IsNullOrEmpty(s)) return null;

        if (s.Length == 16 && long.TryParse(s, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var ft) && ft > 0)
        {
            try { return DateTime.FromFileTimeUtc(ft).ToLocalTime(); }
            catch (ArgumentOutOfRangeException) { /* fall through */ }
        }

        string[] formats = ["M/d/yyyy", "MM/dd/yyyy", "yyyy-MM-dd", "M/d/yyyy h:mm:ss tt"];
        if (DateTime.TryParseExact(s, formats, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var exact))
            return exact;

        if (DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var inv))
            return inv;

        if (DateTime.TryParse(s, System.Globalization.CultureInfo.CurrentCulture,
                System.Globalization.DateTimeStyles.None, out var cur))
            return cur;

        return null;
    }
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

    internal static bool IsCertificateOrAuthCode(uint code)
    {
        if (CertOrAuthCodes.Contains(code)) return true;
        return (code & 0xFFFF0000u) == 0x80070000u && CertOrAuthCodes.Contains(code & 0xFFFFu);
    }

    public static bool IsCertificateOrAuthError(CimException ex) =>
        ex.NativeErrorCode == NativeErrorCode.AccessDenied || IsCertificateOrAuthCode(ErrorCode(ex));

    internal static bool IsEnvelopeSizeCode(uint code) => code == 0x80338048u;

    public static bool IsEnvelopeSizeError(CimException ex) =>
        IsEnvelopeSizeCode(ErrorCode(ex))
        || IsEnvelopeSizeCode(unchecked((uint)ex.HResult))
        || (ex.Message?.Contains("0x80338048", StringComparison.OrdinalIgnoreCase) == true)
        || (ex.Message?.Contains("maximum envelope size", StringComparison.OrdinalIgnoreCase) == true);

    internal static bool IsOperationTimeoutCode(uint code) => code == 0x80338029u;

    public static bool IsOperationTimeoutError(CimException ex) =>
        IsOperationTimeoutCode(ErrorCode(ex))
        || IsOperationTimeoutCode(unchecked((uint)ex.HResult))
        || (ex.Message?.Contains("0x80338029", StringComparison.OrdinalIgnoreCase) == true)
        || (ex.Message?.Contains("operation timeout", StringComparison.OrdinalIgnoreCase) == true);

    public static bool IsConnectionLost(CimException ex)
    {
        if (ex.NativeErrorCode is NativeErrorCode.Failed or NativeErrorCode.ServerIsShuttingDown)
            return true;
        var code = ErrorCode(ex);
        var win32 = (code & 0xFFFF0000u) == 0x80070000u ? code & 0xFFFFu : code;
        return win32 is 12030 or 12152 || code == 0x80338126;
    }

    public static string Describe(CimException ex)
    {
        var code = ErrorCode(ex);
        var msg = ex.Message.Trim();
        return code == 0 ? msg : $"{msg} (0x{code:X})";
    }
}
