using System.DirectoryServices.Protocols;
using System.Text;
using ServerUpdateManager.Core.Models;

namespace ServerUpdateManager.Core.Directory;

public interface IServerDirectory
{
    /// <summary>Binds to the domain with the credential; throws when the sign-in fails.</summary>
    Task ValidateCredentialAsync(CancellationToken ct);

    /// <summary>Enabled computer accounts matching the selected device type.</summary>
    Task<IReadOnlyList<AdComputer>> FindServersAsync(string? searchBase, string? nameFilter, AdDeviceType deviceType, CancellationToken ct);

    /// <summary>Distinct OU/container DNs that contain at least one enabled computer matching the selected device type.</summary>
    Task<IReadOnlyList<string>> FindContainersAsync(AdDeviceType deviceType, IProgress<int>? progress, CancellationToken ct);
}

/// <summary>
/// LDAP search through System.DirectoryServices (bundled in the exe), so RSAT and the ActiveDirectory
/// PowerShell module are not needed. The bind uses Negotiate with signing and sealing.
/// </summary>
public sealed class AdServerDirectory : IServerDirectory
{
    private const string ServerFilter =
        "(&(objectCategory=computer)(operatingSystem=*Server*)(!(userAccountControl:1.2.840.113556.1.4.803:=2)))";

    private const string WorkstationFilter =
        "(&(objectCategory=computer)(|(operatingSystem=*Windows 10*)(operatingSystem=*Windows 11*))(!(userAccountControl:1.2.840.113556.1.4.803:=2)))";

    private const string AllDevicesFilter =
        "(&(objectCategory=computer)(!(userAccountControl:1.2.840.113556.1.4.803:=2)))";

    private static readonly string[] Properties =
        ["name", "dNSHostName", "operatingSystem", "operatingSystemVersion", "distinguishedName", "lastLogonTimestamp", "description"];

    private readonly Func<AdminCredential> _credential;

    public AdServerDirectory(Func<AdminCredential> credential) => _credential = credential;

    private LdapConnection Connect(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var c = _credential();
        var connection = new LdapConnection(new LdapDirectoryIdentifier(c.Domain),
            new System.Net.NetworkCredential(c.UserName, c.Password, c.Domain), AuthType.Negotiate)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        try
        {
            connection.SessionOptions.ProtocolVersion = 3;
            connection.SessionOptions.Signing = true;
            connection.SessionOptions.Sealing = true;
            connection.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
            connection.Bind();
            ct.ThrowIfCancellationRequested();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public Task ValidateCredentialAsync(CancellationToken ct) => Task.Run(() =>
    {
        using var connection = Connect(ct);
    }, ct).WaitAsync(ct);

    // Keep the synchronous bind off the dispatcher. Abort outstanding LDAP requests, including
    // RootDSE and subsequent pages, even if the server hasn't sent a single entry yet.
    private static SearchResponse Fetch(LdapConnection connection, SearchRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var pending = connection.BeginSendRequest(request, TimeSpan.FromSeconds(45),
            PartialResultProcessing.NoPartialResultSupport, null, null);
        // The UI can dispose its cancellation source while this worker unwinds.
        using var ready = pending.AsyncWaitHandle;
        while (!ready.WaitOne(100))
        {
            if (!ct.IsCancellationRequested) continue;
            try { connection.Abort(pending); }
            catch (ArgumentException) { /* request already completed */ }
            ct.ThrowIfCancellationRequested();
        }
        return (SearchResponse)connection.EndSendRequest(pending);
    }

    private IEnumerable<SearchResultEntry> Search(string? searchBase, string filter, string[] attributes, CancellationToken ct)
    {
        using var connection = Connect(ct);
        var baseDn = searchBase?.Trim();
        if (string.IsNullOrEmpty(baseDn))
        {
            var root = Fetch(connection, new SearchRequest("", "(objectClass=*)", SearchScope.Base,
                "defaultNamingContext"), ct);
            baseDn = root.Entries.Count == 0 ? "" : Get(root.Entries[0], "defaultNamingContext");
            if (string.IsNullOrEmpty(baseDn)) throw new InvalidOperationException("defaultNamingContext not found.");
        }

        var request = new SearchRequest(baseDn, filter, SearchScope.Subtree, attributes)
        {
            TimeLimit = TimeSpan.FromSeconds(30)
        };
        var page = new PageResultRequestControl(1000);
        request.Controls.Add(page);
        do
        {
            var response = Fetch(connection, request, ct);
            foreach (SearchResultEntry entry in response.Entries)
            {
                ct.ThrowIfCancellationRequested();
                yield return entry;
            }
            page.Cookie = response.Controls.OfType<PageResultResponseControl>().FirstOrDefault()?.Cookie ?? [];
        } while (page.Cookie.Length > 0);
    }

    public Task<IReadOnlyList<AdComputer>> FindServersAsync(string? searchBase, string? nameFilter, AdDeviceType deviceType, CancellationToken ct) =>
        Task.Run<IReadOnlyList<AdComputer>>(() =>
        {
            var result = new List<AdComputer>();
            foreach (var r in Search(searchBase, BuildFilter(nameFilter, deviceType), Properties, ct))
            {
                result.Add(new AdComputer(
                    Get(r, "name"), Get(r, "dNSHostName"), Get(r, "operatingSystem"),
                    Get(r, "operatingSystemVersion"), Get(r, "distinguishedName"),
                    long.TryParse(Get(r, "lastLogonTimestamp"), out var ft) && ft > 0 ? DateTime.FromFileTime(ft) : null,
                    Get(r, "description")));
            }
            return result.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }, ct).WaitAsync(ct);

    public Task<IReadOnlyList<string>> FindContainersAsync(AdDeviceType deviceType, IProgress<int>? progress, CancellationToken ct) =>
        Task.Run<IReadOnlyList<string>>(() =>
        {
            var containers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in Search(null, BuildFilter(null, deviceType), ["distinguishedName"], ct))
            {
                var container = AdComputer.ParentContainer(Get(r, "distinguishedName"));
                if (!string.IsNullOrWhiteSpace(container) && containers.Add(container))
                    progress?.Report(containers.Count);
            }
            return containers.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
        }, ct).WaitAsync(ct);

    internal static string BuildFilter(string? nameFilter, AdDeviceType deviceType = AdDeviceType.Servers)
    {
        var baseFilter = deviceType switch
        {
            AdDeviceType.Workstations => WorkstationFilter,
            AdDeviceType.All => AllDevicesFilter,
            _ => ServerFilter,
        };
        if (string.IsNullOrWhiteSpace(nameFilter)) return baseFilter;
        var term = EscapeLdap(nameFilter.Trim()).Replace("\\2a", "*");
        if (!term.Contains('*')) term = $"*{term}*";
        return $"(&{baseFilter}(name={term}))";
    }

    /// <summary>RFC 4515 escaping of a filter value.</summary>
    internal static string EscapeLdap(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(ch switch
            {
                '\\' => "\\5c",
                '*' => "\\2a",
                '(' => "\\28",
                ')' => "\\29",
                '\0' => "\\00",
                _ => ch.ToString(),
            });
        }
        return sb.ToString();
    }

    private static string Get(SearchResultEntry r, string name) =>
        r.Attributes[name] is { Count: > 0 } v && v.GetValues(typeof(string)) is string[] { Length: > 0 } vals
            ? vals[0] ?? ""
            : "";
}
