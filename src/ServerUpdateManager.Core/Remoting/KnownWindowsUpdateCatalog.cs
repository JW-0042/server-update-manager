using System.Collections.Frozen;
using System.Text;

namespace ServerUpdateManager.Core.Remoting;

/// <summary>
/// Embedded offline catalog of known Microsoft update titles (Windows Server 2016/2019/2022/2025 OS updates,
/// Servicing Stack Updates, .NET Framework rollups, WinRE, Secure Boot, Flash removal, and microcode updates).
/// Used only as a fallback when live remote sources (Event Log, WUA, SCCM, CBS) cannot resolve an old/expired KB.
/// </summary>
internal static class KnownWindowsUpdateCatalog
{
    private const string ResourceName = "ServerUpdateManager.Core.Remoting.KnownWindowsUpdates.tsv";

    private static readonly Lazy<FrozenDictionary<string, string>> Entries = new(LoadCatalog);

    internal static int Count => Entries.Value.Count;

    internal static bool TryGetTitle(string? hotFixIdOrArticle, out string title)
    {
        var article = UpdateTitleMatcher.ExtractArticleId(hotFixIdOrArticle);
        if (article.Length > 0 && Entries.Value.TryGetValue(article, out var found))
        {
            title = found;
            return true;
        }
        title = "";
        return false;
    }

    private static FrozenDictionary<string, string> LoadCatalog()
    {
        var map = new Dictionary<string, string>(1024, StringComparer.OrdinalIgnoreCase);
        using var stream = typeof(KnownWindowsUpdateCatalog).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null) return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var tab = line.IndexOf('\t');
            if (tab <= 0 || tab >= line.Length - 1) continue;
            var article = line[..tab].Trim();
            var title = line[(tab + 1)..].Trim();
            if (article.Length > 0 && title.Length > 0)
                map.TryAdd(article, title);
        }
        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }
}
