using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerUpdateManager.Core.Models;
using ServerUpdateManager.Core.Storage;

namespace ServerUpdateManager.App.ViewModels;

public sealed record AdDeviceTypeOption(AdDeviceType Value, string Label);

public sealed record TxtImportSummary(
    string SourceLabel,
    int TotalCount,
    int MatchedCount,
    int ShownCount,
    IReadOnlyList<string> Unmatched);

/// <summary>Search AD for devices and add them to the tool's groups.</summary>
public sealed partial class AdBrowserViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly MainViewModel _main;
    private List<AdComputer> _all = [];
    private List<AdComputer> _selected = [];
    private HashSet<string>? _importedHosts;
    private string _importedLabel = "";
    private CancellationTokenSource? _searchCts;
    private readonly string _cacheFile;

    public event Action? SelectAllRequested;
    public event Action<TxtImportSummary>? ImportSummaryRequested;

    public IReadOnlyList<string> UnmatchedImportedHosts { get; private set; } = [];

    public AdBrowserViewModel(AppServices services, MainViewModel main)
    {
        _services = services;
        _main = main;
        _cacheFile = services.Paths.AdCacheFile(services.Credential.Domain, services.Credential.UserName);
        _searchBase = services.Settings.SearchBase;
        _hideInactive = true;
        _selectedDeviceType = DeviceTypes.FirstOrDefault(d => d.Value == services.Settings.AdDeviceType) ?? DeviceTypes[0];
        TargetGroup = main.Groups.FirstOrDefault();

        // Show the last result at once; a new search refreshes it.
        _all = JsonFile.Load(_cacheFile, () => new List<AdComputer>());
        PopulateOusFromResults();
        ApplyFilter();
        if (_all.Count > 0) Status = $"From cache: {_all.Count} devices. Search reloads them from AD.";
    }

    public IReadOnlyList<AdDeviceTypeOption> DeviceTypes { get; } =
    [
        new(AdDeviceType.Servers, "Servers"),
        new(AdDeviceType.Workstations, "Windows 10 / 11"),
        new(AdDeviceType.All, "All devices"),
    ];

    public ObservableCollection<GroupViewModel> Groups => _main.Groups;
    public ObservableCollection<AdComputer> Results { get; } = new();
    public ObservableCollection<string> AvailableOus { get; } = new();
    public string HideInactiveLabel => $"Hide inactive (no logon for {_services.Settings.HideInactiveDays}+ days)";

    [ObservableProperty] private string _searchBase;
    [ObservableProperty] private string _nameFilter = "";
    [ObservableProperty] private string _osFilter = "";
    [ObservableProperty] private bool _hideInactive;
    [ObservableProperty] private AdDeviceTypeOption _selectedDeviceType;
    [ObservableProperty] private string _status = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand), nameof(LoadOusCommand), nameof(ImportTxtCommand), nameof(CancelCommand))]
    private bool _isSearching;
    [ObservableProperty] private bool _hasImportedFilter;
    [ObservableProperty] private bool _hasUnmatchedImportedHosts;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddToGroupCommand))]
    private GroupViewModel? _targetGroup;

    partial void OnOsFilterChanged(string value) => ApplyFilter();
    partial void OnHideInactiveChanged(bool value) => ApplyFilter();
    partial void OnNameFilterChanged(string value) => ApplyFilter();
    partial void OnSelectedDeviceTypeChanged(AdDeviceTypeOption value)
    {
        if (value is null) return;
        _services.Settings.AdDeviceType = value.Value;
        _services.SaveSettings();
        ApplyFilter();
    }

    public void SetSelected(IEnumerable<AdComputer> items)
    {
        _selected = items.ToList();
        AddToGroupCommand.NotifyCanExecuteChanged();
        NewGroupFromSelectionCommand.NotifyCanExecuteChanged();
    }

    public void CancelSearch() => _searchCts?.Cancel();

    [RelayCommand(CanExecute = nameof(IsSearching))]
    private void Cancel() => CancelSearch();

    private bool CanSearch() => !IsSearching;

    [RelayCommand(CanExecute = nameof(CanSearch))]
    private async Task LoadOus()
    {
        IsSearching = true;
        Status = "Loading OUs from AD…";
        using var cts = new CancellationTokenSource();
        _searchCts = cts;
        var progress = new Progress<int>(count =>
        {
            if (ReferenceEquals(_searchCts, cts) && !cts.IsCancellationRequested)
                Status = $"Loading OUs from AD… ({count} found)";
        });
        try
        {
            var ous = await _services.Directory.FindContainersAsync(SelectedDeviceType.Value, progress, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            SetAvailableOus(ous);
            Status = $"Loaded {AvailableOus.Count} OUs from AD";
        }
        catch (OperationCanceledException)
        {
            Status = "Loading OUs canceled.";
        }
        catch (Exception ex)
        {
            Status = "Error: " + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts)) _searchCts = null;
            IsSearching = false;
        }
    }

    private void PopulateOusFromResults() =>
        SetAvailableOus(_all.Select(c => c.Container)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase));

    private void SetAvailableOus(IEnumerable<string> ous)
    {
        var current = SearchBase ?? "";
        AvailableOus.Clear();
        foreach (var ou in ous) AvailableOus.Add(ou);
        SearchBase = current;
    }

    [RelayCommand(CanExecute = nameof(CanSearch))]
    private async Task Search()
    {
        IsSearching = true;
        Status = "Searching AD…";
        using var cts = new CancellationTokenSource();
        _searchCts = cts;
        try
        {
            // The name filter is applied locally, so one AD query serves every later filter.
            var found = await _services.Directory.FindServersAsync(SearchBase, null, SelectedDeviceType.Value, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            _all = found.ToList();
            JsonFile.Save(_cacheFile, _all);
            _services.Settings.SearchBase = (SearchBase ?? "").Trim();
            _services.Settings.AdDeviceType = SelectedDeviceType.Value;
            _services.SaveSettings();
            if (AvailableOus.Count == 0) PopulateOusFromResults();
            if (_importedHosts is not null)
                RecomputeUnmatched();
            ApplyFilter();
        }
        catch (OperationCanceledException)
        {
            Status = "Search canceled.";
        }
        catch (Exception ex)
        {
            Status = "Error: " + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts)) _searchCts = null;
            IsSearching = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSearch))]
    private async Task ImportTxt()
    {
        var path = _main.Dialogs.PickOpenFile("Text files (*.txt)|*.txt|All files (*.*)|*.*");
        if (string.IsNullOrWhiteSpace(path)) return;

        string[] lines;
        try
        {
            lines = await File.ReadAllLinesAsync(path);
        }
        catch (Exception ex)
        {
            Status = "Error reading TXT file: " + ex.Message;
            return;
        }

        // If AD hasn't been loaded yet, run a search first so we have AD entries to match against.
        if (_all.Count == 0)
        {
            await Search();
            if (_all.Count == 0) return;
        }

        ImportHostList(lines, Path.GetFileName(path));
    }

    public IReadOnlyList<string> ImportHostList(IEnumerable<string> lines, string sourceLabel = "TXT")
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            var normalized = NormalizeHost(raw);
            if (!string.IsNullOrEmpty(normalized)) hosts.Add(normalized);
        }

        if (hosts.Count == 0)
        {
            Status = $"No server names found in {sourceLabel}.";
            return [];
        }

        _importedHosts = hosts;
        _importedLabel = sourceLabel;
        HasImportedFilter = true;
        ApplyFilter();

        var missing = RecomputeUnmatched();
        var matchedCount = hosts.Count - missing.Count;
        var summary = $"TXT ({sourceLabel}): matched {matchedCount}/{hosts.Count} in AD (showing {Results.Count})";
        if (missing.Count > 0)
        {
            var sample = string.Join(", ", missing.Take(5));
            summary += missing.Count > 5
                ? $" — {missing.Count} not found: {sample}…"
                : $" — not found: {sample}";
        }
        Status = summary;
        if (Results.Count > 0) SelectAllRequested?.Invoke();
        if (missing.Count > 0)
            ImportSummaryRequested?.Invoke(new TxtImportSummary(sourceLabel, hosts.Count, matchedCount, Results.Count, missing));
        return missing;
    }

    private List<string> RecomputeUnmatched()
    {
        if (_importedHosts is null)
        {
            UnmatchedImportedHosts = [];
            HasUnmatchedImportedHosts = false;
            return [];
        }

        var matchedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in _all)
        {
            var dns = NormalizeHost(c.DnsHostName);
            var name = NormalizeHost(c.Name);
            if (_importedHosts.Contains(dns)) matchedKeys.Add(dns);
            if (_importedHosts.Contains(name)) matchedKeys.Add(name);
        }

        var missing = _importedHosts.Where(h => !matchedKeys.Contains(h))
            .OrderBy(h => h, StringComparer.OrdinalIgnoreCase)
            .ToList();
        UnmatchedImportedHosts = missing;
        HasUnmatchedImportedHosts = missing.Count > 0;
        return missing;
    }

    [RelayCommand]
    private void ClearTxtFilter()
    {
        _importedHosts = null;
        _importedLabel = "";
        UnmatchedImportedHosts = [];
        HasImportedFilter = false;
        HasUnmatchedImportedHosts = false;
        ApplyFilter();
    }

    private static string NormalizeHost(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new System.Text.StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch)
                || System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format)
                continue;
            sb.Append(ch);
        }
        return sb.ToString().Trim('"', '\'', ',', ';', '.');
    }

    private bool MatchesImportedHost(AdComputer c)
    {
        if (_importedHosts is null) return true;
        var dns = NormalizeHost(c.DnsHostName);
        if (dns.Length > 0 && _importedHosts.Contains(dns)) return true;
        var name = NormalizeHost(c.Name);
        return name.Length > 0 && _importedHosts.Contains(name);
    }

    private void ApplyFilter()
    {
        var cutoff = DateTime.Now.AddDays(-_services.Settings.HideInactiveDays);
        var deviceType = SelectedDeviceType.Value;
        var items = _all.Where(c =>
            MatchesDeviceType(c, deviceType)
            && MatchesImportedHost(c)
            && (string.IsNullOrWhiteSpace(NameFilter) || Matches(c.Name, NameFilter) || Matches(c.DnsHostName, NameFilter))
            && (string.IsNullOrWhiteSpace(OsFilter) || c.OperatingSystem.Contains(OsFilter.Trim(), StringComparison.OrdinalIgnoreCase))
            && (!HideInactive || c.LastLogon is null || c.LastLogon >= cutoff));
        Results.Clear();
        foreach (var c in items) Results.Add(c);
        Status = _importedHosts is not null
            ? $"Showing {Results.Count} matched devices from {_importedLabel} (AD cache: {_all.Count})"
            : $"Showing {Results.Count} of {_all.Count} devices";
    }

    private static bool MatchesDeviceType(AdComputer c, AdDeviceType type) => type switch
    {
        AdDeviceType.Servers => c.OperatingSystem.Contains("Server", StringComparison.OrdinalIgnoreCase),
        AdDeviceType.Workstations => c.OperatingSystem.Contains("Windows 10", StringComparison.OrdinalIgnoreCase)
            || c.OperatingSystem.Contains("Windows 11", StringComparison.OrdinalIgnoreCase),
        _ => true,
    };

    /// <summary>Substring match, or a wildcard pattern when the text contains '*'.</summary>
    private static bool Matches(string value, string filter)
    {
        filter = filter.Trim();
        if (!filter.Contains('*')) return value.Contains(filter, StringComparison.OrdinalIgnoreCase);
        var pattern = "^" + System.Text.RegularExpressions.Regex.Escape(filter).Replace("\\*", ".*") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(value, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private bool HasSelectionAndGroup() => _selected.Count > 0 && TargetGroup is not null;

    [RelayCommand(CanExecute = nameof(HasSelectionAndGroup))]
    private void AddToGroup()
    {
        _main.AddToGroup(TargetGroup!, _selected.Select(c => c.HostName));
        Status = $"Added {_selected.Count} servers to group {TargetGroup!.Name}";
    }

    private bool HasSelection() => _selected.Count > 0;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void NewGroupFromSelection()
    {
        var name = _main.Dialogs.AskText("New group", $"Name of the group for {_selected.Count} servers:");
        if (string.IsNullOrWhiteSpace(name)) return;
        var g = _main.CreateGroup(name);
        _main.AddToGroup(g, _selected.Select(c => c.HostName));
        TargetGroup = g;
        Status = $"Created group {g.Name} with {_selected.Count} servers";
    }
}
