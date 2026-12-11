using System.DirectoryServices;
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
/// PowerShell module are not needed. The bind is Kerberos with signing and sealing.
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

    private DirectoryEntry Entry(string path)
    {
        var c = _credential();
        return new DirectoryEntry($"LDAP://{c.Domain}/{path}", $"{c.Domain}\\{c.UserName}",
            new System.Net.NetworkCredential("", c.Password).Password,
            AuthenticationTypes.Secure | AuthenticationTypes.Signing | AuthenticationTypes.Sealing);
    }

    public Task ValidateCredentialAsync(CancellationToken ct) => Task.Run(() =>
    {
        using var root = Entry("RootDSE");
        try
        {
            _ = root.NativeObject; // forces the bind
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            throw new InvalidOperationException($"Domain sign-in failed: {ex.Message.Trim()}", ex);
        }
    }, ct);

    public Task<IReadOnlyList<AdComputer>> FindServersAsync(string? searchBase, string? nameFilter, AdDeviceType deviceType, CancellationToken ct) =>
        Task.Run<IReadOnlyList<AdComputer>>(() =>
        {
            using var rootDse = Entry("RootDSE");
            var baseDn = string.IsNullOrWhiteSpace(searchBase)
                ? rootDse.Properties["defaultNamingContext"].Value?.ToString() ?? throw new InvalidOperationException("defaultNamingContext not found.")
                : searchBase.Trim();

            using var root = Entry(baseDn);
            using var searcher = new DirectorySearcher(root, BuildFilter(nameFilter, deviceType), Properties, SearchScope.Subtree)
            {
                PageSize = 1000,
                CacheResults = false,
                ReferralChasing = ReferralChasingOption.None,
                ServerTimeLimit = TimeSpan.FromSeconds(45),
                ClientTimeout = TimeSpan.FromSeconds(60),
            };

            var result = new List<AdComputer>();
            using var found = searcher.FindAll();
            foreach (SearchResult r in found)
            {
                ct.ThrowIfCancellationRequested();
                result.Add(new AdComputer(
                    Get(r, "name"),
                    Get(r, "dNSHostName"),
                    Get(r, "operatingSystem"),
                    Get(r, "operatingSystemVersion"),
                    Get(r, "distinguishedName"),
                    r.Properties["lastLogonTimestamp"] is { Count: > 0 } ts && ts[0] is long ft && ft > 0
                        ? DateTime.FromFileTime(ft) : null,
                    Get(r, "description")));
            }
            return result.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }, ct);

    public Task<IReadOnlyList<string>> FindContainersAsync(AdDeviceType deviceType, IProgress<int>? progress, CancellationToken ct) =>
        Task.Run<IReadOnlyList<string>>(() =>
        {
            using var rootDse = Entry("RootDSE");
            var baseDn = rootDse.Properties["defaultNamingContext"].Value?.ToString()
                ?? throw new InvalidOperationException("defaultNamingContext not found.");

            using var root = Entry(baseDn);
            using var searcher = new DirectorySearcher(root, BuildFilter(null, deviceType), ["distinguishedName"], SearchScope.Subtree)
            {
                PageSize = 1000,
                CacheResults = false,
                ReferralChasing = ReferralChasingOption.None,
                ServerTimeLimit = TimeSpan.FromSeconds(30),
                ClientTimeout = TimeSpan.FromSeconds(45),
            };

            var containers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var found = searcher.FindAll();
            foreach (SearchResult r in found)
            {
                ct.ThrowIfCancellationRequested();
                var dn = Get(r, "distinguishedName");
                if (string.IsNullOrEmpty(dn)) continue;
                var container = AdComputer.ParentContainer(dn);
                if (!string.IsNullOrWhiteSpace(container) && containers.Add(container))
                    progress?.Report(containers.Count);
            }
            return containers.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
        }, ct);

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

    private static string Get(SearchResult r, string name) =>
        r.Properties[name] is { Count: > 0 } v ? v[0]?.ToString() ?? "" : "";
}
