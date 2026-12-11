using System.Windows;
using System.Windows.Controls;
using ServerUpdateManager.App.ViewModels;
using ServerUpdateManager.Core.Models;

namespace ServerUpdateManager.App.Views;

public partial class AdBrowserWindow : Window
{
    public AdBrowserWindow() => InitializeComponent();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ((AdBrowserViewModel)DataContext).SetSelected(ResultGrid.SelectedItems.Cast<AdComputer>());
}
