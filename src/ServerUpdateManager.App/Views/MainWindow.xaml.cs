using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ServerUpdateManager.App.ViewModels;

namespace ServerUpdateManager.App.Views;

public partial class MainWindow : Window
{
    private GridLength _savedGroupsWidth = new(240);
    private string _rightClickedCellText = "";
    private ServerRowViewModel? _rightClickedRow;

    public MainWindow()
    {
        InitializeComponent();
        Title = AppInfo.Title();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not MainViewModel vm) return;
            vm.Dialogs = new WpfDialogs(this);
            ApplyGroupsVisibility(vm.ShowGroups);
            ApplyCveColumnVisibility(vm);
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainViewModel.ShowGroups))
                    ApplyGroupsVisibility(vm.ShowGroups);
                else if (args.PropertyName is nameof(MainViewModel.CheckIis2Bleed)
                         or nameof(MainViewModel.CheckNemesIis)
                         or nameof(MainViewModel.CheckCve2026105519))
                    ApplyCveColumnVisibility(vm);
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

    private void ApplyCveColumnVisibility(MainViewModel vm)
    {
        Iis2BleedColumn.Visibility = vm.CheckIis2Bleed ? Visibility.Visible : Visibility.Collapsed;
        NemesIisColumn.Visibility = vm.CheckNemesIis ? Visibility.Visible : Visibility.Collapsed;
        Cve2026105519Column.Visibility = vm.CheckCve2026105519 ? Visibility.Visible : Visibility.Collapsed;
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
        var rowElement = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        if (rowElement?.Item is ServerRowViewModel row)
            Vm.ShowDetailCommand.Execute(row);
    }

    private void OnServerRightClick(object sender, MouseButtonEventArgs e)
    {
        _rightClickedCellText = "";
        _rightClickedRow = null;

        var cell = FindVisualParent<DataGridCell>(e.OriginalSource as DependencyObject);
        if (cell is null) return;

        var row = FindVisualParent<DataGridRow>(cell);
        _rightClickedRow = row?.Item as ServerRowViewModel;

        _rightClickedCellText = cell.Content switch
        {
            TextBlock tb => tb.Text ?? "",
            ContentPresenter cp when cp.Content is string s => s,
            _ when _rightClickedRow is not null && string.Equals(cell.Column?.Header?.ToString(), "Progress", StringComparison.OrdinalIgnoreCase)
                => $"{_rightClickedRow.Progress}%",
            _ => "",
        };
    }

    private void OnServerContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (_rightClickedRow is null)
        {
            ((ContextMenu)sender).IsOpen = false;
            return;
        }
        CopyCellMenuItem.IsEnabled = !string.IsNullOrEmpty(_rightClickedCellText);
        CopyHostMenuItem.IsEnabled = true;
        CopyRowMenuItem.IsEnabled = true;
        ShowDetailMenuItem.IsEnabled = true;
    }

    private void OnCopyCell(object sender, RoutedEventArgs e) => CopyToClipboard(_rightClickedCellText);

    private void OnCopyHost(object sender, RoutedEventArgs e)
    {
        if (_rightClickedRow is not null) CopyToClipboard(_rightClickedRow.Host);
    }

    private void OnCopyRow(object sender, RoutedEventArgs e)
    {
        if (_rightClickedRow is not { } r) return;
        var fields = new List<string> { r.Host, r.Connection, r.OperatingSystem, r.IisText };
        if (Vm.CheckIis2Bleed) fields.Add(r.Iis2BleedText);
        if (Vm.CheckNemesIis) fields.Add(r.NemesIisText);
        if (Vm.CheckCve2026105519) fields.Add(r.Cve2026105519Text);
        fields.AddRange([
            r.UpdateCount?.ToString() ?? "",
            r.LastUpdateInstalled?.ToString("d") ?? "",
            r.RebootText,
            r.LastBoot?.ToString("g") ?? "",
            r.UptimeText,
            r.JobState,
            r.Message,
        ]);
        CopyToClipboard(string.Join("\t", fields));
    }

    private void OnContextShowDetail(object sender, RoutedEventArgs e)
    {
        if (_rightClickedRow is not null) Vm.ShowDetailCommand.Execute(_rightClickedRow);
    }

    private static void CopyToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException) { /* clipboard temporarily locked by another app */ }
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T match) return match;
            child = child is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(child)
                : LogicalTreeHelper.GetParent(child);
        }
        return null;
    }
}
