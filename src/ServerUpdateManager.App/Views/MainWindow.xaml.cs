using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ServerUpdateManager.App.ViewModels;

namespace ServerUpdateManager.App.Views;

public partial class MainWindow : Window
{
    private GridLength _savedGroupsWidth = new(240);

    public MainWindow()
    {
        InitializeComponent();
        Title = AppInfo.Title();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not MainViewModel vm) return;
            vm.Dialogs = new WpfDialogs(this);
            ApplyGroupsVisibility(vm.ShowGroups);
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainViewModel.ShowGroups))
                    ApplyGroupsVisibility(vm.ShowGroups);
            };
            vm.SelectRowsRequested += rows =>
            {
                ServerGrid.SelectedItems.Clear();
                foreach (var r in rows) ServerGrid.SelectedItems.Add(r);
            };
            ((INotifyCollectionChanged)vm.LogLines).CollectionChanged += (_, _) =>
            {
                if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[LogList.Items.Count - 1]);
            };
        };
    }

    private void ApplyGroupsVisibility(bool visible)
    {
        if (visible)
        {
            GroupsColumn.MinWidth = 160;
            GroupsColumn.Width = _savedGroupsWidth;
            SplitterColumn.Width = new GridLength(5);
            GroupsPanel.Visibility = Visibility.Visible;
            GroupsSplitter.Visibility = Visibility.Visible;
        }
        else
        {
            if (GroupsColumn.ActualWidth >= 160)
                _savedGroupsWidth = new GridLength(GroupsColumn.ActualWidth);
            GroupsColumn.MinWidth = 0;
            GroupsColumn.Width = new GridLength(0);
            SplitterColumn.Width = new GridLength(0);
            GroupsPanel.Visibility = Visibility.Collapsed;
            GroupsSplitter.Visibility = Visibility.Collapsed;
        }
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    private void OnGroupSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        Vm.SetSelectedGroups(GroupList.SelectedItems.Cast<GroupViewModel>());

    private void OnServerSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        Vm.SetSelectedServers(ServerGrid.SelectedItems.Cast<ServerRowViewModel>());

    private void OnServerDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ServerGrid.SelectedItem is ServerRowViewModel row) Vm.ShowDetailCommand.Execute(row);
    }
}
