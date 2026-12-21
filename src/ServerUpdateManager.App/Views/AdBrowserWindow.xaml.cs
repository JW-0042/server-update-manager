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
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is AdBrowserViewModel oldVm)
            {
                oldVm.SelectAllRequested -= OnSelectAllRequested;
                oldVm.ImportSummaryRequested -= ShowImportSummary;
            }
            if (e.NewValue is AdBrowserViewModel vm)
            {
                vm.SelectAllRequested += OnSelectAllRequested;
                vm.ImportSummaryRequested += ShowImportSummary;
            }
        };
        Closed += (_, _) => (DataContext as AdBrowserViewModel)?.CancelSearch();
    }

    private void OnSelectAllRequested() => ResultGrid.SelectAll();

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

    private void OnCopyUnmatched(object sender, RoutedEventArgs e)
    {
        if (DataContext is not AdBrowserViewModel vm || vm.UnmatchedImportedHosts.Count == 0) return;
        CopyToClipboard(string.Join(Environment.NewLine, vm.UnmatchedImportedHosts));
        vm.Status = $"Copied {vm.UnmatchedImportedHosts.Count} unmatched server name(s) to clipboard.";
    }

    private void ShowImportSummary(TxtImportSummary summary)
    {
        if (!IsLoaded || !IsVisible) return;
        var text = string.Join(Environment.NewLine, summary.Unmatched);
        var dlg = new Window
        {
            Title = $"TXT import summary — {summary.SourceLabel}",
            Owner = this,
            Width = 520,
            Height = 380,
            MinWidth = 400,
            MinHeight = 260,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Icon = Icon,
        };

        var copiedLabel = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(0x2E, 0x7D, 0x32)),
            FontWeight = FontWeights.SemiBold,
        };

        var copyBtn = new Button { Content = "Copy unmatched list", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 4, 12, 4) };
        copyBtn.Click += (_, _) =>
        {
            CopyToClipboard(text);
            copiedLabel.Text = $"Copied {summary.Unmatched.Count} line(s) to clipboard.";
        };

        var closeBtn = new Button { Content = "Close", IsDefault = true, IsCancel = true, Padding = new Thickness(14, 4, 14, 4) };
        closeBtn.Click += (_, _) => dlg.Close();

        var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(copyBtn);
        buttons.Children.Add(closeBtn);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        footer.Children.Add(copiedLabel);

        var header = new TextBlock
        {
            Text = $"Matched {summary.MatchedCount} of {summary.TotalCount} server(s) in AD (showing {summary.ShownCount}).\n" +
                   $"The following {summary.Unmatched.Count} entry(ies) could not be matched in AD:",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };

        var listBox = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        var root = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(header);
        root.Children.Add(footer);
        root.Children.Add(listBox);

        dlg.Content = root;
        dlg.ShowDialog();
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
