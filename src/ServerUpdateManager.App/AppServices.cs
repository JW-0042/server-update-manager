using ServerUpdateManager.Core.Directory;
using ServerUpdateManager.Core.Models;
using ServerUpdateManager.Core.Remoting;
using ServerUpdateManager.Core.Storage;

namespace ServerUpdateManager.App;

/// <summary>The few shared services of the app, created once at start.</summary>
public sealed class AppServices
{
    private AdminCredential? _credential;

    public AppServices()
    {
        Paths = new AppPaths();
        SettingsStore = new SettingsStore(Paths);
        Settings = SettingsStore.Load();
        Groups = new GroupStore(Paths);
        Log = new FileLog(Paths);
        Remote = new CimRemoteServerService(() => Credential, () => Settings);
        Operations = new ServerOperations(Remote, () => Settings);
        Directory = new AdServerDirectory(() => Credential);
    }

    public AppPaths Paths { get; }
    public SettingsStore SettingsStore { get; }
    public AppSettings Settings { get; }
    public GroupStore Groups { get; }
    public FileLog Log { get; }
    public IRemoteServerService Remote { get; }
    public ServerOperations Operations { get; }
    public IServerDirectory Directory { get; }

    public AdminCredential Credential => _credential ?? throw new InvalidOperationException("Nie ste prihlásený.");

    public string OperatorName => _credential?.DisplayName ?? Environment.UserName;

    public void SetCredential(AdminCredential credential)
    {
        _credential?.Dispose();
        _credential = credential;
    }

    public void SaveSettings() => SettingsStore.Save(Settings);
}
