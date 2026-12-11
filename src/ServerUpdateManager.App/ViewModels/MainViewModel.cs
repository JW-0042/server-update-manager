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
    private List<GroupViewModel> _selectedGroups = [];
    private List<ServerRowViewModel> _selectedServers = [];
    private CancellationTokenSource? _jobCts;

    public MainViewModel(AppServices services)
    {
        _services = services;
        foreach (var g in services.Groups.Load().OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
            Groups.Add(new GroupViewModel(g));

        _maxParallel = services.Settings.MaxParallel;
        _detectIis = services.Settings.DetectIis;
        services.Log.LineWritten += line => Application.Current?.Dispatcher.BeginInvoke(() =>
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
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand), nameof(InstallCommand), nameof(CheckRebootCommand),
        nameof(RestartCommand), nameof(TriggerScanCommand), nameof(CancelJobCommand))]
    private bool _isJobRunning;
    [ObservableProperty] private string _jobSummary = "";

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

    public string TargetDescription => _selectedServers.Count > 0
        ? $"Target: {_selectedServers.Count} selected servers"
        : $"Target: all servers shown ({Servers.Count})";

    private IReadOnlyList<ServerRowViewModel> Targets() =>
        _selectedServers.Count > 0 ? _selectedServers.ToList() : Servers.ToList();

    public ServerRowViewModel Row(string host)
    {
        if (!_rows.TryGetValue(host, out var row))
            _rows[host] = row = new ServerRowViewModel(host);
        return row;
    }

    // ---------- selection ----------

    public void SetSelectedGroups(IEnumerable<GroupViewModel> groups)
    {
        _selectedGroups = groups.ToList();
        RefreshServers();
    }

    public void SetSelectedServers(IEnumerable<ServerRowViewModel> rows)
    {
        _selectedServers = rows.ToList();
        OnPropertyChanged(nameof(TargetDescription));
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
        OnPropertyChanged(nameof(TargetDescription));
        RenameGroupCommand.NotifyCanExecuteChanged();
        DeleteGroupCommand.NotifyCanExecuteChanged();
        AddServersCommand.NotifyCanExecuteChanged();
        RemoveFromGroupCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void SelectPendingReboot() =>
        SelectRowsRequested?.Invoke(Servers.Where(s => s.RebootPending).ToList());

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

    private bool CanRunJob() => !IsJobRunning;

    [RelayCommand(CanExecute = nameof(CanRunJob))]
    private Task Scan() => RunJobAsync("Check status", async (row, ct) =>
    {
        var status = await _services.Operations.ScanAsync(row.Host, ct);
        row.ApplyStatus(status);
        return status.ConfigMgrClientPresent
            ? $"{row.UpdateCount} updates, restart pending: {row.RebootText}"
            : $"ConfigMgr client is not installed; restart pending: {row.RebootText}";
    });

    [RelayCommand(CanExecute = nameof(CanRunJob))]
    private Task Install()
    {
        var targets = Targets();
        if (targets.Count == 0) return Task.CompletedTask;
        if (!Dialogs.Confirm("Install updates",
                $"Install all updates that Software Center offers on {targets.Count} servers?\n\n" +
                "Installation starts now, also outside maintenance windows. Servers are not restarted."))
            return Task.CompletedTask;

        return RunJobAsync("Install", async (row, ct) =>
        {
            var progress = new RowProgress(row);
            var r = await _services.Operations.InstallAllAsync(row.Host, progress, ct);
            row.ApplyStatus(await _services.Operations.ScanAsync(row.Host, ct));

            var summary = r.Requested == 0 && r.NeedReboot == 0
                ? "No updates to install"
                : $"Installed {r.Installed}/{r.Requested}, pending restart {r.NeedReboot}, failed {r.Failed}, blocked {r.Blocked}";
            if (r.TimedOut) summary += ", timed out";
            row.Message = summary;
            if (r.Failed > 0 || r.Blocked > 0 || r.TimedOut) throw new RemoteOperationException(summary);
            return summary;
        }, targets);
    }

    [RelayCommand(CanExecute = nameof(CanRunJob))]
    private Task CheckReboot() => RunJobAsync("Check restart", async (row, ct) =>
    {
        var result = await _services.Operations.GetRebootStatusAsync(row.Host, ct);
        row.ApplyReboot(result.Reboot, result.Transport);
        return row.RebootText;
    });

    [RelayCommand(CanExecute = nameof(CanRunJob))]
    private Task Restart()
    {
        var targets = Targets();
        if (targets.Count == 0) return Task.CompletedTask;
        var list = string.Join("\n", targets.Take(25).Select(t => "  " + t.Host)) + (targets.Count > 25 ? $"\n  … and {targets.Count - 25} more" : "");
        var mode = Parallel ? $"in parallel ({MaxParallel} at a time)" : "one by one, the next after the previous one is back";
        if (!Dialogs.Confirm("Restart servers", $"Restart {targets.Count} servers {mode}?\n\n{list}"))
            return Task.CompletedTask;

        var comment = $"Server Update Manager: restart after installing updates ({_services.OperatorName})";
        return RunJobAsync("Restart", async (row, ct) =>
        {
            var boot = await _services.Operations.RestartAndWaitAsync(row.Host, comment, new RowProgress(row), ct);
            row.ApplyStatus(await _services.Operations.ScanAsync(row.Host, ct));
            return $"Online, boot {boot:g}";
        }, targets);
    }

    [RelayCommand(CanExecute = nameof(CanRunJob))]
    private Task TriggerScan() => RunJobAsync("SCCM scan", async (row, ct) =>
    {
        await _services.Operations.TriggerUpdateScanAsync(row.Host, ct);
        return "Scan started; run Check status in a few minutes";
    });

    private bool CanCancel() => IsJobRunning;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void CancelJob() => _jobCts?.Cancel();

    private async Task RunJobAsync(string action, Func<ServerRowViewModel, CancellationToken, Task<string>> work,
        IReadOnlyList<ServerRowViewModel>? targets = null)
    {
        targets ??= Targets();
        if (targets.Count == 0)
        {
            Dialogs.ShowError("Select a group or servers.");
            return;
        }

        IsJobRunning = true;
        _jobCts = new CancellationTokenSource();
        var options = new JobOptions(Parallel ? ExecutionMode.Parallel : ExecutionMode.Sequential, Math.Clamp(MaxParallel, 1, 50), StopOnError);
        var op = _services.OperatorName;
        JobSummary = $"{action}: running on {targets.Count} servers";
        _services.Log.Write(op, "-", action, $"Start: {targets.Count} servers, {options.Mode}, max {options.MaxParallel}");

        foreach (var t in targets)
        {
            t.JobState = "Queued";
            t.HasProgress = false;
            t.Progress = 0;
            t.Message = "";
        }

        try
        {
            var results = await JobRunner.RunAsync(targets, options, async (row, ct) =>
            {
                row.IsBusy = true;
                row.JobState = action;
                try
                {
                    var msg = await work(row, ct);
                    row.Message = msg;
                    _services.Log.Write(op, row.Host, action, "OK: " + msg);
                }
                finally
                {
                    row.IsBusy = false;
                }
            }, (row, outcome, error) =>
            {
                row.JobState = outcome switch
                {
                    JobItemOutcome.Succeeded => "Done",
                    JobItemOutcome.Failed => "Failed",
                    JobItemOutcome.Skipped => "Skipped",
                    JobItemOutcome.Canceled => "Canceled",
                    _ => outcome.ToString(),
                };
                if (error is not null)
                {
                    row.SetError(error.Message);
                    _services.Log.Write(op, row.Host, action, "ERROR: " + error.Message);
                }
                else if (outcome != JobItemOutcome.Succeeded)
                {
                    _services.Log.Write(op, row.Host, action, row.JobState);
                }
            }, _jobCts.Token);

            var ok = results.Values.Count(v => v == JobItemOutcome.Succeeded);
            var failed = results.Values.Count(v => v == JobItemOutcome.Failed);
            var skipped = results.Count - ok - failed;
            JobSummary = $"{action}: done {ok}, failed {failed}, skipped/canceled {skipped} ({DateTime.Now:t})";
            _services.Log.Write(op, "-", action, JobSummary);
        }
        finally
        {
            IsJobRunning = false;
            _jobCts.Dispose();
            _jobCts = null;
        }
    }

    [RelayCommand]
    private void ExportCsv()
    {
        var path = Dialogs.PickSaveFile($"servers-{DateTime.Now:yyyyMMdd-HHmm}.csv", "CSV (*.csv)|*.csv");
        if (path is null) return;
        static string Q(object? v) => "\"" + (v?.ToString() ?? "").Replace("\"", "\"\"") + "\"";
        var lines = new List<string> { "Server;WinRM;OS;IIS;Last boot;Updates;Pending restart;Job;Message" };
        lines.AddRange(Servers.Select(s => string.Join(";",
            Q(s.Host), Q(s.Connection), Q(s.OperatingSystem), Q(s.IisText), Q(s.LastBoot), Q(s.UpdateCount), Q(s.RebootText), Q(s.JobState), Q(s.Message))));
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

    /// <summary>Writes progress straight into the row (WPF marshals scalar property changes to the UI thread).</summary>
    private sealed class RowProgress(ServerRowViewModel row) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value)
        {
            row.Message = value.Message;
            if (value.Percent is int p)
            {
                row.HasProgress = true;
                row.Progress = p;
            }
        }
    }
}
