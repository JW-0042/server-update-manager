using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ServerUpdateManager.App.ViewModels;
using ServerUpdateManager.Core.Models;

namespace ServerUpdateManager.App.Views;

public partial class AdBrowserWindow : Window
{
    private string _rightClickedCellText = "";
    private AdComputer? _rightClickedComputer;

    public AdBrowserWindow()
    {
        InitializeComponent();
        Title = AppInfo.Title("AD browser");
        Closed += (_, _) => (DataContext as AdBrowserViewModel)?.CancelSearch();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ((AdBrowserViewModel)DataContext).SetSelected(ResultGrid.SelectedItems.Cast<AdComputer>());

    private void OnResultRightClick(object sender, MouseButtonEventArgs e)
    {
        _rightClickedCellText = "";
        _rightClickedComputer = null;

        var cell = FindVisualParent<DataGridCell>(e.OriginalSource as DependencyObject);
        if (cell is null) return;

        var row = FindVisualParent<DataGridRow>(cell);
        _rightClickedComputer = row?.Item as AdComputer;

        _rightClickedCellText = cell.Content switch
        {
            TextBlock tb => tb.Text ?? "",
            ContentPresenter cp when cp.Content is string s => s,
            _ => "",
        };
    }

    private void OnResultContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (_rightClickedComputer is null)
        {
            ((ContextMenu)sender).IsOpen = false;
            return;
        }
        CopyCellMenuItem.IsEnabled = !string.IsNullOrEmpty(_rightClickedCellText);
        CopyHostMenuItem.IsEnabled = true;
        CopyRowMenuItem.IsEnabled = true;
    }

    private void OnCopyCell(object sender, RoutedEventArgs e) => CopyToClipboard(_rightClickedCellText);

    private void OnCopyHost(object sender, RoutedEventArgs e)
    {
        if (_rightClickedComputer is not null) CopyToClipboard(_rightClickedComputer.HostName);
    }

    private void OnCopyRow(object sender, RoutedEventArgs e)
    {
        if (_rightClickedComputer is not { } c) return;
        CopyToClipboard(string.Join("\t",
            c.Name, c.DnsHostName, c.OperatingSystem, c.LastLogon?.ToString("d") ?? "", c.Container, c.Description));
    }

    private static void CopyToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException) { /* clipboard temporarily locked */ }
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
