using System.Security;

namespace ServerUpdateManager.Core.Models;

/// <summary>
/// The account the tool signs in with. The password lives only in memory as a SecureString
/// and is never written to disk or to a log.
/// </summary>
public sealed class AdminCredential : IDisposable
{
    public AdminCredential(string domain, string userName, SecureString password)
    {
        Domain = domain.Trim();
        UserName = userName.Trim();
        Password = password.Copy();
        Password.MakeReadOnly();
    }

    /// <summary>DNS name of the domain, e.g. corp.example.com.</summary>
    public string Domain { get; }

    /// <summary>sAMAccountName (without domain).</summary>
    public string UserName { get; }

    public SecureString Password { get; }

    public string DisplayName => $"{Domain}\\{UserName}";

    public void Dispose() => Password.Dispose();
}

/// <summary>Settings persisted between runs (never the password).</summary>
public sealed class AppSettings
{
    public string Domain { get; set; } = "";
    public string UserName { get; set; } = "";
    public string SearchBase { get; set; } = "";

    /// <summary>Try WinRM over HTTPS first.</summary>
    public bool PreferHttps { get; set; } = true;

    /// <summary>If HTTPS is not reachable, use HTTP. Kerberos still encrypts the payload.</summary>
    public bool AllowHttpFallback { get; set; } = true;

    public int WinRmHttpsPort { get; set; } = 5986;
    public int WinRmHttpPort { get; set; } = 5985;

    public static uint NormalizePort(int port, uint fallback) =>
        port is >= 1 and <= 65535 ? (uint)port : fallback;

    public int MaxParallel { get; set; } = 10;
    public int ConnectTimeoutSeconds { get; set; } = 30;
    public int OperationTimeoutSeconds { get; set; } = 120;
    public int InstallTimeoutMinutes { get; set; } = 120;
    public int RebootTimeoutMinutes { get; set; } = 20;
    public int InstallPollSeconds { get; set; } = 10;
    public int HideInactiveDays { get; set; } = 90;
    public bool DetectIis { get; set; }
    public bool CheckIis2Bleed { get; set; }
    public bool CheckNemesIis { get; set; }
    public bool CheckCve2026105519 { get; set; }
    public bool ShowGroups { get; set; } = true;
    public List<string> HiddenColumns { get; set; } = new();
    public AdDeviceType AdDeviceType { get; set; } = AdDeviceType.Servers;
}
