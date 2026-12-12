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
        bool checkCve2026105519,
        IReadOnlyList<SoftwareUpdateInfo>? pendingUpdates = null,
        string? dotNetSystemWebVersion = null)
    {
        var oob = installedHotFixes.FirstOrDefault(h => Dec10OobWindowsKbs.Contains(h.HotFixId));
        var hasDec8WindowsKb = oob is not null || installedHotFixes.Any(h => Dec8WindowsKbs.Contains(h.HotFixId));
        var hasDec8DotNetKb = installedHotFixes.Any(h => Dec8DotNetKbs.Contains(h.HotFixId));

        return new CvePatchStatus(
            checkIis2Bleed ? EvaluateIis2Bleed(os, hasDec8WindowsKb, pendingUpdates) : null,
            checkNemesIis ? EvaluateNemesIis(hasDec8DotNetKb, pendingUpdates, dotNetSystemWebVersion) : null,
            checkCve2026105519 ? EvaluateCve2026105519(oob, os, reboot, pendingUpdates) : null);
    }

    private static PatchResult EvaluateIis2Bleed(
        OperatingSystemInfo os,
        bool hasDec8WindowsKb,
        IReadOnlyList<SoftwareUpdateInfo>? pendingUpdates)
    {
        if (HasPendingKb(pendingUpdates, Dec8WindowsKbs) || HasPendingKb(pendingUpdates, Dec10OobWindowsKbs))
            return PatchResult.No;

        if (TryGetBuildAndUbr(os, out var build, out var ubr)
            && TryGetMinUbrs(build, IsServerOs(os.Caption), out var dec8Ubr, out _))
        {
            return ubr >= dec8Ubr ? PatchResult.Yes : PatchResult.No;
        }

        return hasDec8WindowsKb ? PatchResult.Yes : PatchResult.Unknown;
    }

    private static PatchResult EvaluateNemesIis(
        bool hasDec8DotNetKb,
        IReadOnlyList<SoftwareUpdateInfo>? pendingUpdates,
        string? dotNetSystemWebVersion)
    {
        if (HasPendingKb(pendingUpdates, Dec8DotNetKbs))
            return PatchResult.No;

        if (TryParseVersion(dotNetSystemWebVersion, out var ver) && ver.Major == 4 && ver.Minor == 8)
        {
            // .NET Framework 4.8.1 uses 4.8.9xxx (patched >= 4.8.9366.0); .NET 4.8 uses 4.8.4xxx (patched >= 4.8.4813.0).
            var minBuild = ver.Build >= 9000 ? 9366 : 4813;
            return ver.Build >= minBuild ? PatchResult.Yes : PatchResult.No;
        }

        return hasDec8DotNetKb ? PatchResult.Yes : PatchResult.Unknown;
    }

    private static PatchResult EvaluateCve2026105519(
        InstalledUpdateInfo? oob,
        OperatingSystemInfo os,
        RebootStatus reboot,
        IReadOnlyList<SoftwareUpdateInfo>? pendingUpdates)
    {
        if (HasPendingKb(pendingUpdates, Dec10OobWindowsKbs))
            return PatchResult.No;

        if (TryGetBuildAndUbr(os, out var build, out var ubr)
            && TryGetMinUbrs(build, IsServerOs(os.Caption), out _, out var dec10OobUbr))
        {
            if (ubr < dec10OobUbr) return PatchResult.No;
            if (reboot.IsPending) return PatchResult.No;
            return PatchResult.Yes;
        }

        return CheckRestart(oob, os.LastBootUpTime, reboot);
    }

    private static PatchResult CheckRestart(InstalledUpdateInfo? update, DateTime boot, RebootStatus reboot)
    {
        if (update is null) return PatchResult.Unknown;
        if (reboot.IsPending) return PatchResult.No;
        if (update.HotFixId.Equals("KB5143588", StringComparison.OrdinalIgnoreCase)
            || update.HotFixId.Equals("KB5143587", StringComparison.OrdinalIgnoreCase))
            return PatchResult.Yes;
        if (update.InstalledOn is not { } installed || boot == DateTime.MinValue)
            return PatchResult.Unknown;
        if (boot < installed) return PatchResult.No;
        // A date-only QFE value cannot establish the order of events on the same day.
        if (boot == installed || (installed.TimeOfDay == TimeSpan.Zero && boot.Date == installed.Date))
            return PatchResult.Unknown;
        return PatchResult.Yes;
    }

    private static bool HasPendingKb(IReadOnlyList<SoftwareUpdateInfo>? pendingUpdates, HashSet<string> kbSet) =>
        pendingUpdates is not null && pendingUpdates.Any(u =>
            u.EvaluationState != UpdateEvaluationState.InstallComplete
            && !string.IsNullOrEmpty(u.Kb)
            && kbSet.Contains(u.Kb));

    private static bool IsServerOs(string caption) =>
        caption.Contains("Server", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetBuildAndUbr(OperatingSystemInfo os, out int build, out int ubr)
    {
        build = 0;
        ubr = 0;
        if (string.IsNullOrWhiteSpace(os.Version)) return false;
        var parts = os.Version.Split('.', StringSplitOptions.TrimEntries);
        if (parts.Length < 3 || !int.TryParse(parts[2], out build)) return false;
        if (os.Ubr is { } regUbr)
        {
            ubr = regUbr;
            return true;
        }
        return parts.Length >= 4 && int.TryParse(parts[3], out ubr);
    }

    /// <summary>
    /// Minimum OS Update Build Revision (UBR) for Dec 8, 2026 (IIS2Bleed) and Dec 10, 2026 OOB (CVE-2026-105519).
    /// Build 26100 is shared by Windows Server 2025 (34029/34034) and Windows 11 24H2 (10248/10251).
    /// </summary>
    private static bool TryGetMinUbrs(int build, bool isServer, out int dec8Ubr, out int dec10OobUbr)
    {
        (dec8Ubr, dec10OobUbr) = (build, isServer) switch
        {
            (14393, _) => (9782, 9784),       // Server 2016 / Win10 1607
            (17763, _) => (9623, 9625),       // Server 2019 / Win10 1809
            (19044, _) => (7943, 7943),       // Win10 21H2 (Dec 10 OOB KB5143583)
            (19045, _) => (7943, 7943),       // Win10 22H2 (Dec 10 OOB KB5143583)
            (20348, _) => (6016, 6019),       // Server 2022
            (26100, true) => (34029, 34034),  // Server 2025
            (26100, false) => (10248, 10251), // Win11 24H2
            (26200, _) => (10248, 10251),     // Win11 25H2
            (26300, _) => (10248, 10251),     // Win11 26H2
            (28000, _) => (3779, 3782),       // Win11 26H1
            _ => (0, 0),
        };
        return dec8Ubr > 0;
    }

    private static bool TryParseVersion(string? raw, out Version version)
    {
        version = new Version();
        if (string.IsNullOrWhiteSpace(raw)) return false;
        // CIM_DataFile.Version can occasionally include trailing build info after a space.
        var token = raw.Trim().Split(' ')[0];
        return Version.TryParse(token, out version!);
    }
}
