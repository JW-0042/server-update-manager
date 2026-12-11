using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerUpdateManager.Core.Models;
using ServerUpdateManager.Core.Storage;

namespace ServerUpdateManager.App.ViewModels;

/// <summary>Search AD for servers and add them to the tool's groups.</summary>
public sealed partial class AdBrowserViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly MainViewModel _main;
    private List<AdComputer> _all = [];
    private List<AdComputer> _selected = [];

    public AdBrowserViewModel(AppServices services, MainViewModel main)
    {
        _services = services;
        _main = main;
        _searchBase = services.Settings.SearchBase;
        _hideInactive = true;
        TargetGroup = main.Groups.FirstOrDefault();

        // Show the last result at once; a new search refreshes it.
        _all = JsonFile.Load(services.Paths.AdCacheFile, () => new List<AdComputer>());
        ApplyFilter();
        if (_all.Count > 0) Status = $"Z cache: {_all.Count} serverov. Vyhľadať = načítať znova z AD.";
    }

    public ObservableCollection<GroupViewModel> Groups => _main.Groups;
    public ObservableCollection<AdComputer> Results { get; } = new();

    [ObservableProperty] private string _searchBase;
    [ObservableProperty] private string _nameFilter = "";
    [ObservableProperty] private string _osFilter = "";
    [ObservableProperty] private bool _hideInactive;
    [ObservableProperty] private string _status = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand))]
    private bool _isSearching;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddToGroupCommand))]
    private GroupViewModel? _targetGroup;

    partial void OnOsFilterChanged(string value) => ApplyFilter();
    partial void OnHideInactiveChanged(bool value) => ApplyFilter();
    partial void OnNameFilterChanged(string value) => ApplyFilter();

    public void SetSelected(IEnumerable<AdComputer> items)
    {
        _selected = items.ToList();
        AddToGroupCommand.NotifyCanExecuteChanged();
        NewGroupFromSelectionCommand.NotifyCanExecuteChanged();
    }

    private bool CanSearch() => !IsSearching;

    [RelayCommand(CanExecute = nameof(CanSearch))]
    private async Task Search()
    {
        IsSearching = true;
        Status = "Hľadám v AD…";
        try
        {
            // The name filter is applied locally, so one AD query serves every later filter.
            _all = (await _services.Directory.FindServersAsync(SearchBase, null, CancellationToken.None)).ToList();
            JsonFile.Save(_services.Paths.AdCacheFile, _all);
            _services.Settings.SearchBase = SearchBase.Trim();
            _services.SaveSettings();
            ApplyFilter();
        }
        catch (Exception ex)
        {
            Status = "Chyba: " + ex.Message;
        }
        finally
        {
            IsSearching = false;
        }
    }

    private void ApplyFilter()
    {
        var cutoff = DateTime.Now.AddDays(-_services.Settings.HideInactiveDays);
        var items = _all.Where(c =>
            (string.IsNullOrWhiteSpace(NameFilter) || Matches(c.Name, NameFilter) || Matches(c.DnsHostName, NameFilter))
            && (string.IsNullOrWhiteSpace(OsFilter) || c.OperatingSystem.Contains(OsFilter.Trim(), StringComparison.OrdinalIgnoreCase))
            && (!HideInactive || c.LastLogon is null || c.LastLogon >= cutoff));
        Results.Clear();
        foreach (var c in items) Results.Add(c);
        Status = $"Zobrazených {Results.Count} z {_all.Count} serverov";
    }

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
        Status = $"Pridaných {_selected.Count} serverov do skupiny {TargetGroup!.Name}";
    }

    private bool HasSelection() => _selected.Count > 0;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void NewGroupFromSelection()
    {
        var name = _main.Dialogs.AskText("Nová skupina", $"Názov skupiny pre {_selected.Count} serverov:");
        if (string.IsNullOrWhiteSpace(name)) return;
        var g = _main.CreateGroup(name);
        _main.AddToGroup(g, _selected.Select(c => c.HostName));
        TargetGroup = g;
        Status = $"Vytvorená skupina {g.Name} s {_selected.Count} servermi";
    }
}
