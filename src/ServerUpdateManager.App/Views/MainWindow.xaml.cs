using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ServerUpdateManager.App.ViewModels;

namespace ServerUpdateManager.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Title = AppInfo.Title();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not MainViewModel vm) return;
            vm.Dialogs = new WpfDialogs(this);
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
