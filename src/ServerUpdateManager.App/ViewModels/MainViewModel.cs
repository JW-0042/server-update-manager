using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerUpdateManager.Core.Jobs;
using ServerUpdateManager.Core.Models;
using ServerUpdateManager.Core.Remoting;
using ServerUpdateManager.Core.Storage;

namespace ServerUpdateManager.App.ViewModels;

/// <summary>What the main window needs from the UI layer: dialogs and other windows.</summary>
public interface IUiDialogs
{
    bool Confirm(string title, string text);
    string? AskText(string title, string prompt, string initial = "");
    string? PickSaveFile(string defaultName, string filter);
    string? PickOpenFile(string filter);
    void ShowServerDetail(ServerRowViewModel row);
    void ShowAdBrowser(MainViewModel main);
    void ShowError(string text);
}

public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly Dictionary<string, ServerRowViewModel> _rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly ServerLockManager _locks = new();
    private List<GroupViewModel> _selectedGroups = [];
    private List<ServerRowViewModel> _selectedServers = [];
    private int _activeJobCount;
    private bool _emptyRestartSelection;

    public MainViewModel(AppServices services)
    {
        _services = services;
        foreach (var g in services.Groups.Load().OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
            Groups.Add(new GroupViewModel(g));

        _maxParallel = services.Settings.MaxParallel;
        _detectIis = services.Settings.DetectIis;
        _checkIis2Bleed = services.Settings.CheckIis2Bleed;
        _checkNemesIis = services.Settings.CheckNemesIis;
        _checkCve2026105519 = services.Settings.CheckCve2026105519;
        _showGroups = services.Settings.ShowGroups;
        services.Log.LineWritten += line => PostUi(() =>
        {
            LogLines.Add(line);
            while (LogLines.Count > 2000) LogLines.RemoveAt(0);
        });
    }

    public IUiDialogs Dialogs { get; set; } = null!;

    public string SignedInAs => $"Signed in as {_services.OperatorName}";

    public ObservableCollection<GroupViewModel> Groups { get; } = new();
    public ObservableCollection<ServerRowViewModel> Servers { get; } = new();
    public ObservableCollection<string> LogLines { get; } = new();

    [ObservableProperty] private bool _parallel = true;
    [ObservableProperty] private int _maxParallel;
    [ObservableProperty] private bool _stopOnError;
    [ObservableProperty] private bool _detectIis;
    [ObservableProperty] private bool _checkIis2Bleed;
    [ObservableProperty] private bool _checkNemesIis;
    [ObservableProperty] private bool _checkCve2026105519;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleGroupsLabel))]
    private bool _showGroups = true;
    [ObservableProperty] private string _jobSummary = "";

    public string ToggleGroupsLabel => ShowGroups ? "Hide groups" : "Show groups";

    public int HiddenColumnCount => _services.Settings.HiddenColumns?.Count ?? 0;

    public string ColumnsButtonLabel => HiddenColumnCount > 0
        ? $"Columns ({HiddenColumnCount} hidden) ▾"
        : "Columns ▾";

    public bool IsColumnHidden(string key) =>
        _services.Settings.HiddenColumns?.Any(c => string.Equals(c, key, StringComparison.OrdinalIgnoreCase)) == true;

    public void SetColumnHidden(string key, bool hidden)
    {
        _services.Settings.HiddenColumns ??= new List<string>();
        var list = _services.Settings.HiddenColumns;
        var changed = false;
        if (hidden)
        {
            if (!list.Any(c => string.Equals(c, key, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(key);
                changed = true;
            }
        }
        else
        {
            changed = list.RemoveAll(c => string.Equals(c, key, StringComparison.OrdinalIgnoreCase)) > 0;
        }
        if (!changed) return;
        _services.SaveSettings();
        OnPropertyChanged(nameof(HiddenColumnCount));
        OnPropertyChanged(nameof(ColumnsButtonLabel));
    }

    public void ShowAllColumns()
    {
        if (_services.Settings.HiddenColumns is not { Count: > 0 } list) return;
        list.Clear();
        _services.SaveSettings();
        OnPropertyChanged(nameof(HiddenColumnCount));
        OnPropertyChanged(nameof(ColumnsButtonLabel));
    }

    [RelayCommand]
    private void ToggleGroups() => ShowGroups = !ShowGroups;

    partial void OnMaxParallelChanged(int value)
    {
        var clamped = Math.Clamp(value, 1, 50);
        if (clamped != value)
        {
            MaxParallel = clamped;
            return;
        }
        _services.Settings.MaxParallel = clamped;
        _services.SaveSettings();
    }

    partial void OnDetectIisChanged(bool value)
    {
        _services.Settings.DetectIis = value;
        _services.SaveSettings();
    }

    partial void OnCheckIis2BleedChanged(bool value)
    {
        _services.Settings.CheckIis2Bleed = value;
        _services.SaveSettings();
    }

    partial void OnCheckNemesIisChanged(bool value)
    {
        _services.Settings.CheckNemesIis = value;
        _services.SaveSettings();
    }

    partial void OnCheckCve2026105519Changed(bool value)
    {
        _services.Settings.CheckCve2026105519 = value;
        _services.SaveSettings();
    }

    partial void OnShowGroupsChanged(bool value)
    {
        _services.Settings.ShowGroups = value;
        _services.SaveSettings();
    }

    public string TargetDescription
    {
        get
        {
            if (_emptyRestartSelection) return "No pending restarts. Select servers to restart. Other actions target all available servers shown.";
            var all = Targets();
            var busy = all.Count(r => _locks.IsLocked(r.Host));
            var free = all.Count - busy;
            if (_selectedServers.Count > 0)
            {
                if (busy == 0) return $"Target: {all.Count} selected servers";
                if (free == 0) return $"Target: all {all.Count} selected servers are busy";
                return $"Target: {free} of {all.Count} selected servers ({busy} busy)";
            }

            if (busy == 0) return $"Target: all servers shown ({all.Count})";
            if (free == 0) return $"Target: all {all.Count} servers shown are busy";
            return $"Target: {free} of {all.Count} servers shown ({busy} busy)";
        }
    }

    private IReadOnlyList<ServerRowViewModel> Targets() =>
        _selectedServers.Count > 0 ? _selectedServers.ToList() : Servers.ToList();

    private IReadOnlyList<ServerRowViewModel> AvailableTargets() =>
        Targets().Where(r => !_locks.IsLocked(r.Host)).ToList();

    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
        try
        {
            dispatcher.Invoke(action);
        }
        catch (TaskCanceledException) when (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            // App is closing while a background worker finished.
        }
    }

    private static void PostUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
        dispatcher.BeginInvoke(action);
    }

    private void NotifyJobStateChanged()
    {
        PostUi(() =>
        {
            OnPropertyChanged(nameof(TargetDescription));
            ScanCommand.NotifyCanExecuteChanged();
            InstallCommand.NotifyCanExecuteChanged();
            CheckRebootCommand.NotifyCanExecuteChanged();
            RestartCommand.NotifyCanExecuteChanged();
            TriggerScanCommand.NotifyCanExecuteChanged();
            CancelJobCommand.NotifyCanExecuteChanged();
        });
    }

    public ServerRowViewModel Row(string host)
    {
        if (!_rows.TryGetValue(host, out var row))
            _rows[host] = row = new ServerRowViewModel(host);
        return row;
    }

    // ---------- selection ----------

    public void SetSelectedGroups(IEnumerable<GroupViewModel> groups)
    {
        _emptyRestartSelection = false;
        _selectedGroups = groups.ToList();
        RefreshServers();
    }

    public void SetSelectedServers(IEnumerable<ServerRowViewModel> rows)
    {
        _selectedServers = rows.ToList();
        if (_selectedServers.Count > 0) _emptyRestartSelection = false;
        NotifyJobStateChanged();
        RemoveFromGroupCommand.NotifyCanExecuteChanged();
    }

    public event Action<IReadOnlyList<ServerRowViewModel>>? SelectRowsRequested;

    private void RefreshServers()
    {
        var hosts = _selectedGroups.SelectMany(g => g.Model.Servers)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(h => h, StringComparer.OrdinalIgnoreCase);
        Servers.Clear();
        foreach (var h in hosts) Servers.Add(Row(h));
        _selectedServers.RemoveAll(r => !Servers.Contains(r));
        NotifyJobStateChanged();
        RenameGroupCommand.NotifyCanExecuteChanged();
        DeleteGroupCommand.NotifyCanExecuteChanged();
        AddServersCommand.NotifyCanExecuteChanged();
        RemoveFromGroupCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void SelectPendingReboot()
    {
        var pending = Servers.Where(s => s.RebootPending).ToList();
        _emptyRestartSelection = pending.Count == 0;
        SelectRowsRequested?.Invoke(pending);
        NotifyJobStateChanged();
        if (_emptyRestartSelection)
            Dialogs.ShowError("No servers report a pending restart. Run Check restart or select servers manually.");
    }

    [RelayCommand]
    private void ShowDetail(ServerRowViewModel? row)
    {
        if (row is not null) Dialogs.ShowServerDetail(row);
    }

    // ---------- groups ----------

    private void SaveGroups() => _services.Groups.Save(Groups.Select(g => g.Model));

    public GroupViewModel CreateGroup(string name)
    {
        var g = new GroupViewModel(new ServerGroup { Name = name.Trim() });
        Groups.Add(g);
        SaveGroups();
        return g;
    }

    public void AddToGroup(GroupViewModel group, IEnumerable<string> hosts)
    {
        group.Add(hosts);
        SaveGroups();
        if (_selectedGroups.Contains(group)) RefreshServers();
    }

    [RelayCommand]
    private void NewGroup()
    {
        var name = Dialogs.AskText("New group", "Group name:");
        if (!string.IsNullOrWhiteSpace(name)) CreateGroup(name);
    }

    private bool OneGroupSelected() => _selectedGroups.Count == 1;

    [RelayCommand(CanExecute = nameof(OneGroupSelected))]
    private void RenameGroup()
    {
        var g = _selectedGroups[0];
        var name = Dialogs.AskText("Rename group", "New name:", g.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        g.Name = name.Trim();
        SaveGroups();
    }

    private bool AnyGroupSelected() => _selectedGroups.Count > 0;

    [RelayCommand(CanExecute = nameof(AnyGroupSelected))]
    private void DeleteGroup()
    {
        var names = string.Join(", ", _selectedGroups.Select(g => g.Name));
        if (!Dialogs.Confirm("Delete group", $"Delete groups: {names}?\nNothing changes in AD.")) return;
        foreach (var g in _selectedGroups.ToList()) Groups.Remove(g);
        SaveGroups();
        SetSelectedGroups([]);
    }

    [RelayCommand(CanExecute = nameof(OneGroupSelected))]
    private void AddServers()
    {
        var text = Dialogs.AskText("Add servers", "Server FQDNs separated by commas, spaces or new lines:");
        if (string.IsNullOrWhiteSpace(text)) return;
        var hosts = text.Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
        AddToGroup(_selectedGroups[0], hosts);
    }

    private bool CanRemoveFromGroup() => _selectedGroups.Count == 1 && _selectedServers.Count > 0;

    [RelayCommand(CanExecute = nameof(CanRemoveFromGroup))]
    private void RemoveFromGroup()
    {
        var g = _selectedGroups[0];
        if (!Dialogs.Confirm("Remove from group", $"Remove {_selectedServers.Count} servers from group {g.Name}?")) return;
        g.Remove(_selectedServers.Select(s => s.Host));
        SaveGroups();
        RefreshServers();
    }

    [RelayCommand]
    private void ExportGroups()
    {
        var path = Dialogs.PickSaveFile("server-groups.json", "JSON (*.json)|*.json");
        if (path is null) return;
        var groups = (_selectedGroups.Count > 0 ? _selectedGroups : Groups.ToList()).Select(g => g.Model);
        GroupStore.Export(path, groups);
    }

    [RelayCommand]
    private void ImportGroups()
    {
        var path = Dialogs.PickOpenFile("JSON (*.json)|*.json");
        if (path is null) return;
        try
        {
            var imported = GroupStore.Import(path);
            foreach (var g in imported)
            {
                if (Groups.Any(x => string.Equals(x.Name, g.Name, StringComparison.CurrentCultureIgnoreCase)))
                    g.Name += " (imported)";
                Groups.Add(new GroupViewModel(g));
            }
            SaveGroups();
        }
        catch (Exception ex)
        {
            Dialogs.ShowError($"Failed to import groups: {ex.Message}");
        }
    }

    [RelayCommand]
    private void OpenAdBrowser() => Dialogs.ShowAdBrowser(this);

    // ---------- server actions ----------

    private sealed class InstallOutcomeException(string summary) : RemoteOperationException(summary);

    private bool CanRunJob() => AvailableTargets().Count > 0;

    [RelayCommand(CanExecute = nameof(CanRunJob), AllowConcurrentExecutions = true)]
    private Task Scan() => RunJobAsync("Check status", async (row, ct) =>
    {
        var status = await _services.Operations.ScanAsync(row.Host, ct);
        int? updateCount = null;
        string rebootText = "";
        OnUi(() =>
        {
            row.ApplyStatus(status);
            updateCount = row.UpdateCount;
            rebootText = row.RebootText;
        });
        return status.ConfigMgrClientPresent
            ? $"{updateCount} updates, restart pending: {rebootText}"
            : $"ConfigMgr client is not installed; restart pending: {rebootText}";
    });

    [RelayCommand(CanExecute = nameof(CanRunJob), AllowConcurrentExecutions = true)]
    private Task Install()
    {
        var targets = AvailableTargets();
        if (targets.Count == 0) return Task.CompletedTask;
        if (!Dialogs.Confirm("Install updates",
                $"Install all updates that Software Center offers on {targets.Count} servers?\n\n" +
                "SUM requests installation now. ConfigMgr policies may defer updates. SUM does not initiate a restart."))
            return Task.CompletedTask;

        return RunJobAsync("Install", async (row, ct) =>
        {
            var progress = new RowProgress(row);
            InstallResult r;
            try
            {
                r = await _services.Operations.InstallAllAsync(row.Host, progress, ct);
            }
            finally
            {
                // Progress updates still queued for the UI must not overwrite the final result or an error.
                progress.Complete();
            }
            var status = await _services.Operations.ScanWithRetryAsync(row.Host, 3, TimeSpan.FromSeconds(5), ct);

            var summary = r.Requested == 0
                ? "No updates to install"
                : $"Installed {r.Installed}/{r.Requested}, pending restart {r.NeedReboot}, failed {r.Failed}, blocked {r.Blocked}, unverified {r.Unverified}";
            if (r.Unverified > 0)
            {
                var unknown = r.FinalState.Where(u => u.IsUnverified);
                summary += " (" + string.Join(", ", unknown.Select(u => string.IsNullOrEmpty(u.Kb) ? u.UpdateId : u.Kb)) + ")";
            }
            if (r.TimedOut) summary += ", monitoring timed out. SCCM may still be installing. Check status before restarting.";
            OnUi(() =>
            {
                row.ApplyStatus(status);
                row.Message = summary;
            });
            if (r.Failed > 0 || r.Blocked > 0 || r.Unverified > 0 || r.TimedOut) throw new InstallOutcomeException(summary);
            return summary;
        }, targets);
    }

    [RelayCommand(CanExecute = nameof(CanRunJob), AllowConcurrentExecutions = true)]
    private Task CheckReboot() => RunJobAsync("Check restart", async (row, ct) =>
    {
        var result = await _services.Operations.GetRebootStatusAsync(row.Host, ct);
        string rebootText = "";
        OnUi(() =>
        {
            row.ApplyRebootCheck(result);
            rebootText = row.RebootText;
        });
        return rebootText;
    });

    private bool CanRestart() => !_emptyRestartSelection && CanRunJob();

    [RelayCommand(CanExecute = nameof(CanRestart), AllowConcurrentExecutions = true)]
    private Task Restart()
    {
        if (!CanRestart()) return Task.CompletedTask;
        var targets = AvailableTargets();
        if (targets.Count == 0) return Task.CompletedTask;
        var list = string.Join("\n", targets.Take(25).Select(t => "  " + t.Host)) + (targets.Count > 25 ? $"\n  … and {targets.Count - 25} more" : "");
        var mode = Parallel ? $"in parallel ({MaxParallel} at a time)" : "one by one, the next after the previous one is back";
        if (!Dialogs.Confirm("Restart servers", $"Restart {targets.Count} servers {mode}?\n\n{list}"))
            return Task.CompletedTask;

        var comment = $"Server Update Manager: restart after installing updates ({_services.OperatorName})";
        return RunJobAsync("Restart", async (row, ct) =>
        {
            var progress = new RowProgress(row);
            ServerStatus status;
            try
            {
                status = await _services.Operations.RestartAndScanAsync(row.Host, comment, progress, ct);
            }
            finally
            {
                // The last "Online after restart" report must not reset the patch checks of the final scan.
                progress.Complete();
            }
            OnUi(() => row.ApplyStatus(status));
            return $"Online, boot {status.OperatingSystem.LastBootUpTime:g}";
        }, targets);
    }

    [RelayCommand(CanExecute = nameof(CanRunJob), AllowConcurrentExecutions = true)]
    private Task TriggerScan() => RunJobAsync("SCCM scan", async (row, ct) =>
    {
        await _services.Operations.TriggerUpdateScanAsync(row.Host, ct);
        return "Scan started; run Check status in a few minutes";
    });

    private bool CanCancel() => _locks.LockedCount > 0;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void CancelJob()
    {
        var selectedBusy = _selectedServers.Where(s => _locks.IsLocked(s.Host)).Select(s => s.Host).ToList();
        if (selectedBusy.Count > 0)
            _locks.Cancel(selectedBusy);
        else
            _locks.CancelAll();
    }

    private async Task RunJobAsync(string action, Func<ServerRowViewModel, CancellationToken, Task<string>> work,
        IReadOnlyList<ServerRowViewModel>? targets = null)
    {
        var candidates = targets ?? AvailableTargets();
        if (candidates.Count == 0)
        {
            Dialogs.ShowError(Targets().Count == 0 ? "Select a group or servers." : "All targeted servers are currently busy.");
            return;
        }

        var tokens = _locks.TryAcquire(candidates.Select(t => t.Host));
        var lockedTargets = candidates
            .Where(t => tokens.ContainsKey(t.Host))
            .DistinctBy(t => t.Host, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (lockedTargets.Count == 0)
        {
            Dialogs.ShowError("All targeted servers are currently busy.");
            return;
        }

        var activeJobs = Interlocked.Increment(ref _activeJobCount);
        var options = new JobOptions(Parallel ? ExecutionMode.Parallel : ExecutionMode.Sequential, Math.Clamp(MaxParallel, 1, 50), StopOnError);
        var op = _services.OperatorName;
        JobSummary = activeJobs == 1
            ? $"{action}: running on {lockedTargets.Count} servers"
            : $"Running {activeJobs} jobs ({_locks.LockedCount} servers busy) — started {action} on {lockedTargets.Count}";
        _services.Log.Write(op, "-", action, $"Start: {lockedTargets.Count} servers, {options.Mode}, max {options.MaxParallel}");

        foreach (var t in lockedTargets)
        {
            t.IsLocked = true;
            t.JobState = "Queued";
            t.HasProgress = false;
            t.Progress = 0;
            t.Message = "";
        }
        NotifyJobStateChanged();

        try
        {
            var results = await JobRunner.RunAsync(lockedTargets, options, async (row, ct) =>
            {
                OnUi(() =>
                {
                    row.IsBusy = true;
                    row.JobState = action;
                });
                try
                {
                    var msg = await work(row, ct);
                    OnUi(() => row.Message = msg);
                    _services.Log.Write(op, row.Host, action, "OK: " + msg);
                }
                finally
                {
                    OnUi(() => row.IsBusy = false);
                }
            }, (row, outcome, error) =>
            {
                var stateText = outcome switch
                {
                    JobItemOutcome.Succeeded => "Done",
                    JobItemOutcome.Failed => "Failed",
                    JobItemOutcome.Skipped => "Skipped",
                    JobItemOutcome.Canceled => "Canceled",
                    _ => outcome.ToString(),
                };
                if (error is not null)
                    _services.Log.Write(op, row.Host, action, "ERROR: " + error.Message);
                else if (outcome != JobItemOutcome.Succeeded)
                    _services.Log.Write(op, row.Host, action, stateText);

                // Release this server's lock immediately so another job can target it while other servers continue.
                var released = _locks.Release(row.Host, tokens[row.Host]);
                OnUi(() =>
                {
                    row.JobState = stateText;
                    if (error is not null)
                        row.SetError(error.Message, error is InstallOutcomeException);
                    else if (outcome == JobItemOutcome.Canceled)
                        row.SetError("Monitoring canceled. Run Check status to refresh server data.");
                    if (released)
                        row.IsLocked = false;
                });
                NotifyJobStateChanged();
            }, row => tokens[row.Host]);

            var ok = results.Values.Count(v => v == JobItemOutcome.Succeeded);
            var failed = results.Values.Count(v => v == JobItemOutcome.Failed);
            var skipped = results.Count - ok - failed;
            var summary = $"{action}: done {ok}, failed {failed}, skipped/canceled {skipped} ({DateTime.Now:t})";
            _services.Log.Write(op, "-", action, summary);
            var remainingBusy = _locks.LockedCount;
            JobSummary = remainingBusy > 0
                ? $"{summary} | {remainingBusy} servers still busy"
                : summary;
        }
        finally
        {
            foreach (var t in lockedTargets)
            {
                if (_locks.Release(t.Host, tokens[t.Host]))
                    t.IsLocked = false;
            }
            Interlocked.Decrement(ref _activeJobCount);
            NotifyJobStateChanged();
        }
    }

    [RelayCommand]
    private void ExportCsv()
    {
        var path = Dialogs.PickSaveFile($"servers-{DateTime.Now:yyyyMMdd-HHmm}.csv", "CSV (*.csv)|*.csv");
        if (path is null) return;
        static string Q(object? v) => "\"" + (v?.ToString() ?? "").Replace("\"", "\"\"") + "\"";
        var lines = new List<string> { "Server;WinRM;OS;Server time;Time zone;IIS;IIS2Bleed;NemesIIS;CVE-2026-105519;Last boot;Uptime;Last update;Updates;Pending restart;Job;Message" };
        lines.AddRange(Servers.Select(s => string.Join(";",
            Q(s.Host), Q(s.Connection), Q(s.OperatingSystem), Q(s.ServerTime?.ToString("g")), Q(s.TimeZone), Q(s.IisText),
            Q(s.Iis2BleedText), Q(s.NemesIisText), Q(s.Cve2026105519Text),
            Q(s.LastBoot), Q(s.UptimeText), Q(s.LastUpdateInstalled?.ToString("d")), Q(s.UpdateCount), Q(s.RebootText), Q(s.JobState), Q(s.Message))));
        System.IO.File.WriteAllLines(path, lines, new System.Text.UTF8Encoding(true));
    }

    [RelayCommand]
    private void OpenLogFolder()
    {
        System.IO.Directory.CreateDirectory(_services.Paths.LogDirectory);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = _services.Paths.LogDirectory,
            UseShellExecute = true,
        });
    }

    /// <summary>
    /// Marshals progress updates onto the WPF UI thread. Reports are posted asynchronously, so one can still be
    /// queued when the job applies its final result through a synchronous dispatcher call. After
    /// <see cref="Complete"/>, queued and later reports are dropped instead of overwriting that result.
    /// </summary>
    internal sealed class RowProgress(ServerRowViewModel row) : IProgress<OperationProgress>
    {
        private volatile bool _completed;

        public void Complete() => _completed = true;

        public void Report(OperationProgress value) => PostUi(() =>
        {
            if (_completed) return;
            row.Message = value.Message;
            if (value.Updates is { } updates) row.ApplyUpdateProgress(updates);
            if (value.Percent is int p)
            {
                row.HasProgress = true;
                row.Progress = p;
            }
        });
    }
}
