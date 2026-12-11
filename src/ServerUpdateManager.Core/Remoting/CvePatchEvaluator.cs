using ServerUpdateManager.Core.Models;

namespace ServerUpdateManager.Core.Remoting;

/// <summary>
/// Evaluates whether a server is patched against specific tracked December 2026 IIS / Windows / .NET CVEs
/// based on installed Win32_QuickFixEngineering hotfixes, last boot time, and pending reboot state.
/// </summary>
public static class CvePatchEvaluator
{
    // Dec 8, 2026 Patch Tuesday Windows cumulative updates (fixes IIS2Bleed / CVE-2026-145705).
    private static readonly HashSet<string> Dec8WindowsKbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "KB5134635", // Windows Server 2025
        "KB5134633", // Windows Server 2025 Azure Edition Hotpatch
        "KB5133464", // Windows Server 2022
        "KB5134640", // Windows Server 2019 / Windows 10 1809
        "KB5134786", // Windows Server 2016 / Windows 10 1607
        "KB5135566", // Windows 11 24H2 / 25H2 / 26H2
        "KB5135564", // Windows 11 26H1
    };

    // Dec 10, 2026 out-of-band emergency Windows updates (fixes CVE-2026-105519 and supersedes Dec 8 OS updates).
    private static readonly HashSet<string> Dec10OobWindowsKbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "KB5143580", // Windows Server 2025
        "KB5143588", // Windows Server 2025 Hotpatch
        "KB5143584", // Windows Server 2022
        "KB5143582", // Windows Server 2019 / Windows 10 1809
        "KB5143581", // Windows Server 2016 / Windows 10 1607
        "KB5143579", // Windows 11 24H2 / 25H2 / 26H2
        "KB5143587", // Windows 11 24H2 / 25H2 / 26H2 Hotpatch
        "KB5143578", // Windows 11 26H1
        "KB5143583", // Windows 10 21H2 / 22H2
    };

    // Dec 8, 2026 .NET Framework cumulative updates (fixes NemesIIS / CVE-2026-142748).
    private static readonly HashSet<string> Dec8DotNetKbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "KB5137282", // Windows Server 2025 (.NET 3.5 & 4.8.1)
        "KB5137283",
        "KB5137284",
        "KB5137285", // Windows 10 21H2 / 22H2
        "KB5137286",
        "KB5137287", // Windows Server 2022 (.NET 3.5 & 4.8.1)
        "KB5137288",
        "KB5137289", // Windows Server 2019 (.NET 3.5 & 4.8)
        "KB5137290", // Windows Server 2019 (.NET 3.5 & 4.7.2)
        "KB5137291",
        "KB5137292",
        "KB5137293",
        "KB5137294",
        "KB5137295", // Windows Server 2016 (.NET 4.8)
        "KB5137296",
        "KB5139772", // Windows Server 2019 (.NET offering KB)
        "KB5139773",
        "KB5139774",
        "KB5139775",
        "KB5139776", // Windows Server 2022 (.NET 3.5 & 4.8)
    };

    public static CvePatchStatus Evaluate(
        IReadOnlyList<InstalledUpdateInfo> installedHotFixes,
        OperatingSystemInfo os,
        RebootStatus reboot,
        bool checkIis2Bleed,
        bool checkNemesIis,
        bool checkCve2026105519)
    {
        bool? iis2Bleed = null;
        bool? nemesIis = null;
        bool? cve105519 = null;

        if (checkIis2Bleed)
        {
            iis2Bleed = installedHotFixes.Any(h =>
                Dec8WindowsKbs.Contains(h.HotFixId) || Dec10OobWindowsKbs.Contains(h.HotFixId));
        }

        if (checkNemesIis)
        {
            nemesIis = installedHotFixes.Any(h => Dec8DotNetKbs.Contains(h.HotFixId));
        }

        if (checkCve2026105519)
        {
            var oob = installedHotFixes.FirstOrDefault(h => Dec10OobWindowsKbs.Contains(h.HotFixId));
            var isHotpatch = oob is not null && (oob.HotFixId.Equals("KB5143588", StringComparison.OrdinalIgnoreCase)
                || oob.HotFixId.Equals("KB5143587", StringComparison.OrdinalIgnoreCase));
            var rebootedSinceInstall = !reboot.IsPending
                && (isHotpatch || oob?.InstalledOn is null || os.LastBootUpTime.Date >= oob.InstalledOn.Value.Date);
            cve105519 = oob is not null && rebootedSinceInstall;
        }

        return new CvePatchStatus(iis2Bleed, nemesIis, cve105519);
    }
}
