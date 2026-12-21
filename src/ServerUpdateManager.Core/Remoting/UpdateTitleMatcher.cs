using System.Text.RegularExpressions;
using ServerUpdateManager.Core.Models;

namespace ServerUpdateManager.Core.Remoting;

/// <summary>Where an extended update title came from (lower = preferred for exact KB matches).</summary>
internal enum UpdateTitleSource
{
    SccmUpdatesStore = 0,
    SccmClientSdk = 1,
    WindowsUpdateHistory = 2,
}

/// <summary>A full update title with the KB numbers it names and, for install history, when it was installed.</summary>
internal sealed record UpdateTitleCandidate(
    string Title,
    IReadOnlyList<string> Articles,
    UpdateTitleSource Source,
    bool Installed = true,
    DateTime? InstalledAt = null)
{
    /// <summary>Builds a candidate from an SCCM article ID (may be empty) and a title; KBs named in the title are added.</summary>
    public static UpdateTitleCandidate Create(string? article, string? title, UpdateTitleSource source,
        bool installed = true, DateTime? installedAt = null)
    {
        var t = (title ?? "").Trim();
        var arts = new List<string>();
        var a = UpdateTitleMatcher.ExtractArticleId(article);
        if (a.Length > 0) arts.Add(a);
        foreach (var kb in UpdateTitleMatcher.KbsInTitle(t))
            if (!arts.Contains(kb, StringComparer.OrdinalIgnoreCase)) arts.Add(kb);
        return new UpdateTitleCandidate(t, arts, source, installed, installedAt);
    }
}

/// <summary>
/// Pairs Win32_QuickFixEngineering hotfixes with full update titles.
/// QFE often reports a different KB than the update that was installed: on Windows Server 2019 the combined
/// SSU+LCU package registers a KB a few numbers away from the published LCU, and .NET cumulative updates register
/// their per-version sub-KBs instead of the rollup KB. Matching therefore runs in three passes:
/// 1. the title or SCCM article names the QFE KB exactly;
/// 2. an install-history entry from around the same day names a KB within <see cref="NearbyKbDistance"/>;
/// 3. exactly one unclaimed install-history entry with a KB was installed around that day.
/// </summary>
internal static partial class UpdateTitleMatcher
{
    internal const int NearbyKbDistance = 50;
    private static readonly TimeSpan WindowBefore = TimeSpan.FromDays(7);
    private static readonly TimeSpan WindowAfter = TimeSpan.FromDays(2);

    // Updates that Windows Update history lists but that never register as a QFE hotfix
    // (Defender platform/definitions, MSRT, Office/Defender definition packages, WU reliability updates).
    private static readonly HashSet<string> NonHotFixArticles = new(StringComparer.OrdinalIgnoreCase)
    {
        "2267602", "4052623", "890830", "915597", "2461484", "4023057", "5001716",
    };

    [GeneratedRegex(@"(?<![A-Za-z0-9])KB(\d{5,8})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex KbRegex();

    internal static IEnumerable<string> KbsInTitle(string title) =>
        KbRegex().Matches(title).Select(m => m.Groups[1].Value).Distinct();

    internal static string ExtractArticleId(string? hotFixId)
    {
        if (string.IsNullOrWhiteSpace(hotFixId)) return "";
        var trimmed = hotFixId.Trim();
        if (trimmed.StartsWith("KB", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..];
        return trimmed.All(char.IsAsciiLetterOrDigit) ? trimmed : "";
    }

    /// <summary>Returns full titles keyed by the QFE HotFixId as given.</summary>
    internal static Dictionary<string, string> Match(
        IReadOnlyList<InstalledUpdateInfo> hotFixes, IEnumerable<UpdateTitleCandidate> candidates)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var all = candidates.Where(c => c.Title.Length > 0).ToList();
        var history = all
            .Where(c => c.Source == UpdateTitleSource.WindowsUpdateHistory && c.InstalledAt is not null
                && c.Articles.Count > 0 && !c.Articles.Any(NonHotFixArticles.Contains))
            // The same update can be logged more than once (retries, re-detection): keep its latest install.
            .GroupBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.MaxBy(c => c.InstalledAt)!)
            .ToList();
        var claimed = new HashSet<UpdateTitleCandidate>(ReferenceEqualityComparer.Instance);
        var pending = new List<(InstalledUpdateInfo Fix, string Article, long Number)>();

        // Pass 1: exact KB.
        foreach (var fix in hotFixes)
        {
            var art = ExtractArticleId(fix.HotFixId);
            if (art.Length == 0 || result.ContainsKey(fix.HotFixId)) continue;
            var exact = all
                .Where(c => c.Articles.Contains(art, StringComparer.OrdinalIgnoreCase))
                .OrderBy(c => c.Installed ? 0 : 1)
                .ThenBy(c => c.Source)
                .ThenBy(c => DistanceInDays(fix.InstalledOn, c.InstalledAt))
                .FirstOrDefault();
            if (exact is not null)
            {
                result[fix.HotFixId] = exact.Title;
                claimed.Add(exact);
            }
            else if (long.TryParse(art, out var n))
                pending.Add((fix, art, n));
        }
        // A history entry that names a listed hotfix's KB exactly belongs to that hotfix, never to a neighbour.
        var listed = hotFixes.Select(f => ExtractArticleId(f.HotFixId)).Where(a => a.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var c in history.Where(c => c.Articles.Any(listed.Contains))) claimed.Add(c);

        // Pass 2: same-day install whose KB is only a few numbers away (combined SSU+LCU packages).
        var nearby = pending
            .SelectMany(p => InWindow(p.Fix, history)
                .SelectMany(c => c.Articles.Select(a => (p, c, Diff: long.TryParse(a, out var n) ? Math.Abs(n - p.Number) : long.MaxValue))))
            .Where(x => x.Diff <= NearbyKbDistance)
            .OrderBy(x => x.Diff)
            .ThenBy(x => DistanceInDays(x.p.Fix.InstalledOn, x.c.InstalledAt))
            .ToList();
        foreach (var (p, c, _) in nearby)
        {
            if (result.ContainsKey(p.Fix.HotFixId) || claimed.Contains(c)) continue;
            result[p.Fix.HotFixId] = c.Title;
            claimed.Add(c);
        }

        // Pass 3: the only unclaimed history entry installed around that day (e.g. a .NET rollup for its sub-KB).
        foreach (var p in pending)
        {
            if (result.ContainsKey(p.Fix.HotFixId)) continue;
            var open = InWindow(p.Fix, history).Where(c => !claimed.Contains(c)).Take(2).ToList();
            if (open.Count != 1) continue;
            result[p.Fix.HotFixId] = open[0].Title;
            claimed.Add(open[0]);
        }

        // Pass 4: offline catalog fallback for old/expired KBs whose live history rolled over.
        foreach (var fix in hotFixes)
        {
            if (result.ContainsKey(fix.HotFixId)) continue;
            if (KnownWindowsUpdateCatalog.TryGetTitle(fix.HotFixId, out var knownTitle))
                result[fix.HotFixId] = knownTitle;
        }
        return result;
    }

    private static IEnumerable<UpdateTitleCandidate> InWindow(InstalledUpdateInfo fix, IEnumerable<UpdateTitleCandidate> history)
    {
        if (fix.InstalledOn is not { } day) return [];
        var from = day.Date - WindowBefore;
        var to = day.Date + WindowAfter;
        return history.Where(c => c.InstalledAt >= from && c.InstalledAt < to);
    }

    private static double DistanceInDays(DateTime? a, DateTime? b) =>
        a is { } x && b is { } y ? Math.Abs((x.Date - y.Date).TotalDays) : double.MaxValue;

    internal static bool IsServicingStack(string title) =>
        title.Contains("Servicing Stack", StringComparison.OrdinalIgnoreCase);

    internal static bool IsDotNet(string title) =>
        title.Contains(".NET", StringComparison.OrdinalIgnoreCase);

    internal static bool IsNoiseTitle(string title) =>
        title.Contains("Security Intelligence", StringComparison.OrdinalIgnoreCase)
        || title.Contains("Defender Antivirus", StringComparison.OrdinalIgnoreCase)
        || title.Contains("Malicious Software Removal", StringComparison.OrdinalIgnoreCase)
        || title.Contains("WindowsAppRuntime", StringComparison.OrdinalIgnoreCase)
        || title.Contains("Microsoft.NET.Native", StringComparison.OrdinalIgnoreCase)
        || IsStoreProductTitle(title);

    // Windows Store UWP packages log titles like "9NBLGGH1HX9G-Microsoft.StorePurchaseApp".
    private static bool IsStoreProductTitle(string title) =>
        title.Length > 13 && title[12] == '-' && title[..12].All(char.IsAsciiLetterOrDigit);

    internal static string ClassifyUpdate(string title, string fallbackDescription)
    {
        if (IsServicingStack(title)) return "Servicing Stack";
        if (IsDotNet(title)) return ".NET Framework";
        if (title.Contains("Windows", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Cumulative Update", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Security Update", StringComparison.OrdinalIgnoreCase))
            return "OS Update";
        return string.IsNullOrWhiteSpace(fallbackDescription) ? "Update" : fallbackDescription;
    }

    /// <summary>Parses tab-separated "yyyy-MM-dd HH:mm:ss\tTitle" lines produced by the local history collector.</summary>
    internal static List<UpdateTitleCandidate> ParseHistoryPayload(string? payload)
    {
        var list = new List<UpdateTitleCandidate>();
        if (string.IsNullOrWhiteSpace(payload)) return list;
        foreach (var line in payload.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            var tab = trimmed.IndexOf('\t');
            if (tab <= 0 || tab >= trimmed.Length - 1) continue;
            var dateStr = trimmed[..tab].Trim();
            var title = trimmed[(tab + 1)..].Trim();
            if (title.Length == 0 || IsNoiseTitle(title)) continue;
            DateTime? dt = DateTime.TryParseExact(dateStr, "yyyy-MM-dd HH:mm:ss",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var parsed)
                ? parsed
                : null;
            var candidate = UpdateTitleCandidate.Create(null, title, UpdateTitleSource.WindowsUpdateHistory, installedAt: dt);
            if (candidate.Articles.Any(NonHotFixArticles.Contains)) continue;
            if (candidate.Articles.Count == 0 && !IsServicingStack(title) && !IsDotNet(title)) continue;
            list.Add(candidate);
        }
        return list;
    }

    /// <summary>
    /// Combines WUA / EventLog / CBS Servicing Stack history with QFE hotfixes into a single deduplicated,
    /// categorized list covering OS updates, .NET Framework updates, and Servicing Stack updates.
    /// </summary>
    internal static IReadOnlyList<InstalledUpdateInfo> BuildInstalledHistory(
        IReadOnlyList<InstalledUpdateInfo> qfeHotFixes,
        IEnumerable<UpdateTitleCandidate> candidates,
        int maxCount = 15)
    {
        var all = candidates.Where(c => c.Title.Length > 0 && !IsNoiseTitle(c.Title)
            && !c.Articles.Any(NonHotFixArticles.Contains)).ToList();
        var matchedTitles = Match(qfeHotFixes, all);

        var historyEntries = all
            .Where(c => c.Source == UpdateTitleSource.WindowsUpdateHistory
                && (c.Articles.Count > 0 || IsServicingStack(c.Title) || IsDotNet(c.Title)))
            .GroupBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.MaxBy(c => c.InstalledAt ?? DateTime.MinValue)!)
            .OrderByDescending(c => c.InstalledAt ?? DateTime.MinValue)
            .ToList();

        var items = new List<InstalledUpdateInfo>();
        var coveredTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var coveredKbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var h in historyEntries)
        {
            var primaryArt = h.Articles.FirstOrDefault() ?? "";
            if (primaryArt.Length > 0 && !coveredKbs.Add(primaryArt)) continue;
            foreach (var a in h.Articles) coveredKbs.Add(a);
            coveredTitles.Add(h.Title);

            var kb = primaryArt.Length > 0 ? "KB" + primaryArt : (IsServicingStack(h.Title) ? "SSU" : "");
            items.Add(new InstalledUpdateInfo(kb, ClassifyUpdate(h.Title, "Update"), h.InstalledAt, h.Title));
        }

        // Also keep QFE hotfixes not already represented by a history entry (e.g. manual .msu installs).
        foreach (var fix in qfeHotFixes)
        {
            var art = ExtractArticleId(fix.HotFixId);
            if (art.Length > 0 && coveredKbs.Contains(art)) continue;

            // Avoid showing a .NET sub-KB twice when a live .NET rollup was already captured in the same window.
            if (fix.InstalledOn is not null
                && string.Equals(fix.Description, "Update", StringComparison.OrdinalIgnoreCase)
                && InWindow(fix, historyEntries.Where(h => IsDotNet(h.Title))).Any()
                && (!matchedTitles.TryGetValue(fix.HotFixId, out var maybeDotNet) || IsDotNet(maybeDotNet)))
                continue;

            if (matchedTitles.TryGetValue(fix.HotFixId, out var matchedTitle))
            {
                if (coveredTitles.Contains(matchedTitle)) continue;
                coveredTitles.Add(matchedTitle);
                if (art.Length > 0) coveredKbs.Add(art);
                items.Add(fix with { Title = matchedTitle, Description = ClassifyUpdate(matchedTitle, fix.Description) });
                continue;
            }

            items.Add(fix);
        }

        var ordered = items
            .OrderByDescending(u => u.InstalledOn ?? DateTime.MinValue)
            .ThenByDescending(u => u.HotFixId, StringComparer.OrdinalIgnoreCase);
        return (maxCount > 0 ? ordered.Take(maxCount) : ordered).ToList();
    }
}
