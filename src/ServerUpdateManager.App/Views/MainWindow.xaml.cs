using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ServerUpdateManager.App.ViewModels;

namespace ServerUpdateManager.App.Views;

public partial class MainWindow : Window
{
    private GridLength _savedGroupsWidth = new(240);
    private string _rightClickedCellText = "";
    private ServerRowViewModel? _rightClickedRow;
    private bool _logScrollPending;

    public MainWindow()
    {
        InitializeComponent();
        Title = AppInfo.Title();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not MainViewModel vm) return;
            vm.Dialogs = new WpfDialogs(this);
            ApplyGroupsVisibility(vm.ShowGroups);
            ApplyColumnVisibility(vm);
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainViewModel.ShowGroups))
                    ApplyGroupsVisibility(vm.ShowGroups);
                else if (args.PropertyName is nameof(MainViewModel.CheckIis2Bleed)
                         or nameof(MainViewModel.CheckNemesIis)
                         or nameof(MainViewModel.CheckCve2026105519))
                    ApplyColumnVisibility(vm);
            };
            vm.SelectRowsRequested += rows =>
            {
                ServerGrid.SelectedItems.Clear();
                foreach (var r in rows) ServerGrid.SelectedItems.Add(r);
            };
            ((INotifyCollectionChanged)vm.LogLines).CollectionChanged += (_, _) =>
            {
                // This handler can run before the ListBox has processed the same change. Scrolling right away
                // forces a layout pass on an out-of-date item generator ("ItemsControl is inconsistent with
                // its items source"), so scroll once the change has been processed. Several lines in a row
                // need only one scroll.
                if (_logScrollPending) return;
                _logScrollPending = true;
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    _logScrollPending = false;
                    if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[LogList.Items.Count - 1]);
                });
            };
        };
    }

    private static string ColumnKey(DataGridColumn col) => col.Header?.ToString() ?? "";

    private bool IsColumnEnabled(DataGridColumn col, MainViewModel vm)
    {
        if (ReferenceEquals(col, Iis2BleedColumn)) return vm.CheckIis2Bleed;
        if (ReferenceEquals(col, NemesIisColumn)) return vm.CheckNemesIis;
        if (ReferenceEquals(col, Cve2026105519Column)) return vm.CheckCve2026105519;
        return true;
    }

    private void ApplyColumnVisibility(MainViewModel vm)
    {
        foreach (var col in ServerGrid.Columns)
        {
            var key = ColumnKey(col);
            var visible = IsColumnEnabled(col, vm) && !vm.IsColumnHidden(key);
            col.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private ContextMenu BuildColumnsMenu(MainViewModel vm, DataGridColumn? headerColumn = null)
    {
        var menu = new ContextMenu();
        if (headerColumn is not null)
        {
            var key = ColumnKey(headerColumn);
            if (!string.IsNullOrEmpty(key))
            {
                var hideItem = new MenuItem { Header = $"Hide \"{key}\"" };
                hideItem.Click += (_, _) =>
                {
                    vm.SetColumnHidden(key, true);
                    ApplyColumnVisibility(vm);
                };
                menu.Items.Add(hideItem);
                menu.Items.Add(new Separator());
            }
        }

        var showAll = new MenuItem
        {
            Header = "Show all columns",
            IsEnabled = vm.HiddenColumnCount > 0,
        };
        showAll.Click += (_, _) =>
        {
            vm.ShowAllColumns();
            ApplyColumnVisibility(vm);
        };

        foreach (var col in ServerGrid.Columns)
        {
            if (!IsColumnEnabled(col, vm)) continue;
            var key = ColumnKey(col);
            if (string.IsNullOrEmpty(key)) continue;
            var item = new MenuItem
            {
                Header = key,
                IsCheckable = true,
                IsChecked = !vm.IsColumnHidden(key),
                StaysOpenOnClick = true,
            };
            item.Click += (_, _) =>
            {
                vm.SetColumnHidden(key, !item.IsChecked);
                ApplyColumnVisibility(vm);
                showAll.IsEnabled = vm.HiddenColumnCount > 0;
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(showAll);
        return menu;
    }

    private void OnColumnsButtonClick(object sender, RoutedEventArgs e)
    {
        var menu = BuildColumnsMenu(Vm);
        menu.PlacementTarget = ColumnsButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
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

    private void OnServerContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var header = FindVisualParent<DataGridColumnHeader>(e.OriginalSource as DependencyObject);
        if (header?.Column is not null)
        {
            var menu = BuildColumnsMenu(Vm, header.Column);
            menu.PlacementTarget = header;
            menu.Placement = PlacementMode.MousePoint;
            menu.IsOpen = true;
            e.Handled = true;
        }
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
        var fields = new List<string>
        {
            r.Host,
            r.Connection,
            r.OperatingSystem,
            r.ServerTime?.ToString("g") ?? "",
            r.TimeZone,
            r.IisText,
        };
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
