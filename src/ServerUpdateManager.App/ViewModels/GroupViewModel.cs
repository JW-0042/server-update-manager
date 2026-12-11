using CommunityToolkit.Mvvm.ComponentModel;
using ServerUpdateManager.Core.Models;

namespace ServerUpdateManager.App.ViewModels;

public sealed partial class GroupViewModel : ObservableObject
{
    public GroupViewModel(ServerGroup model)
    {
        Model = model;
        _name = model.Name;
    }

    public ServerGroup Model { get; }

    [ObservableProperty] private string _name;

    partial void OnNameChanged(string value)
    {
        Model.Name = value;
        OnPropertyChanged(nameof(Label));
    }

    public int Count => Model.Servers.Count;

    public string Label => $"{Name} ({Count})";

    public bool Add(IEnumerable<string> hosts)
    {
        var added = false;
        foreach (var h in hosts)
        {
            if (Model.Servers.Contains(h, StringComparer.OrdinalIgnoreCase)) continue;
            Model.Servers.Add(h);
            added = true;
        }
        Model.Servers.Sort(StringComparer.OrdinalIgnoreCase);
        Refresh();
        return added;
    }

    public void Remove(IEnumerable<string> hosts)
    {
        var set = new HashSet<string>(hosts, StringComparer.OrdinalIgnoreCase);
        Model.Servers.RemoveAll(set.Contains);
        Refresh();
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(Label));
    }
}
