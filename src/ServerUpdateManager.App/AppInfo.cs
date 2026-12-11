using System.Reflection;

namespace ServerUpdateManager.App;

public static class AppInfo
{
    /// <summary>Product version, e.g. "0.1.0" (from &lt;Version&gt; or the release tag).</summary>
    public static string Version { get; } = ReadVersion();

    public static string Title(string? suffix = null) =>
        $"Server Update Manager {Version}" + (suffix is null ? "" : $" – {suffix}");

    private static string ReadVersion()
    {
        var info = typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(info))
        {
            var plus = info.IndexOf('+'); // drop the "+<commit>" source revision suffix
            return plus < 0 ? info : info[..plus];
        }
        return typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "?";
    }
}
