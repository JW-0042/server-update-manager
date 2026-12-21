using System.ComponentModel;
using System.Windows;
using ServerUpdateManager.App.ViewModels;
using ServerUpdateManager.Core.Remoting;

namespace ServerUpdateManager.App.Views;

public partial class ServerDetailWindow : Window
{
    private readonly ServerOperations? _operations;
    private CancellationTokenSource? _historyCts;
    private ServerRowViewModel? _subscribedRow;
    private bool _closed;

    public ServerDetailWindow(ServerOperations? operations = null)
    {
        InitializeComponent();
        _operations = operations;
        Loaded += async (_, _) =>
        {
            if (DataContext is ServerRowViewModel row)
            {
                _subscribedRow = row;
                row.PropertyChanged += OnRowPropertyChanged;
                if (!row.HistoryLoaded)
                    await LoadHistoryAsync(row);
            }
        };
        Closed += (_, _) =>
        {
            _closed = true;
            if (_subscribedRow is not null)
            {
                _subscribedRow.PropertyChanged -= OnRowPropertyChanged;
                _subscribedRow.IsLoadingHistory = false;
                _subscribedRow = null;
            }
            _historyCts?.Cancel();
        };
    }

    private async void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_closed && e.PropertyName == nameof(ServerRowViewModel.LastScan)
            && sender is ServerRowViewModel row && !row.HistoryLoaded)
        {
            await LoadHistoryAsync(row);
        }
    }

    private async void OnRefreshHistory(object sender, RoutedEventArgs e)
    {
        if (DataContext is ServerRowViewModel row)
            await LoadHistoryAsync(row);
    }

    private async Task LoadHistoryAsync(ServerRowViewModel row)
    {
        if (_operations is null || row.IsLoadingHistory) return;
        _historyCts?.Cancel();
        using var cts = new CancellationTokenSource();
        _historyCts = cts;
        row.IsLoadingHistory = true;
        row.HistoryStatus = "Loading OS / .NET / SSU history…";
        try
        {
            var history = await _operations.GetInstalledUpdateHistoryAsync(row.Host, 15, cts.Token);
            if (_closed || cts.IsCancellationRequested) return;
            row.ApplyInstalledHistory(history);
            row.HistoryStatus = $"Loaded {history.Count} updates ({DateTime.Now:HH:mm:ss})";
        }
        catch (OperationCanceledException)
        {
            if (!_closed) row.HistoryStatus = "";
        }
        catch (Exception ex)
        {
            if (!_closed) row.HistoryStatus = "History error: " + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_historyCts, cts))
            {
                _historyCts = null;
                if (!_closed) row.IsLoadingHistory = false;
            }
        }
    }
}
