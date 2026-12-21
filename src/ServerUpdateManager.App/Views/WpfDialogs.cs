using System.Windows;
using Microsoft.Win32;
using ServerUpdateManager.App.ViewModels;

namespace ServerUpdateManager.App.Views;

public sealed class WpfDialogs(Window owner) : IUiDialogs
{
    public bool Confirm(string title, string text) =>
        MessageBox.Show(owner, text, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    public string? AskText(string title, string prompt, string initial = "")
    {
        var dlg = new InputDialog(title, prompt, initial) { Owner = owner };
        return dlg.ShowDialog() == true ? dlg.Value : null;
    }

    public string? PickSaveFile(string defaultName, string filter)
    {
        var dlg = new SaveFileDialog { FileName = defaultName, Filter = filter };
        return dlg.ShowDialog(owner) == true ? dlg.FileName : null;
    }

    public string? PickOpenFile(string filter)
    {
        var dlg = new OpenFileDialog { Filter = filter };
        return dlg.ShowDialog(owner) == true ? dlg.FileName : null;
    }

    public void ShowServerDetail(ServerRowViewModel row) =>
        new ServerDetailWindow(App.Services.Operations) { Owner = owner, DataContext = row }.Show();

    public void ShowAdBrowser(MainViewModel main) =>
        new AdBrowserWindow { Owner = owner, DataContext = new AdBrowserViewModel(App.Services, main) }.Show();

    public void ShowError(string text) =>
        MessageBox.Show(owner, text, "Server Update Manager", MessageBoxButton.OK, MessageBoxImage.Warning);
}
