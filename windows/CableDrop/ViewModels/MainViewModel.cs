using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using CableDrop.Models;
using CableDrop.Services;

namespace CableDrop.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly AppSettings _settings;
    private readonly CableDropClient _client;
    private readonly Dictionary<Guid, TransferQueueItem> _itemsById = new();

    private ConnectionBannerState _bannerState = ConnectionBannerState.WaitingForIphone;
    private string _bannerTitle = "Starting USB Monitor...";
    private string _bannerSubtitle = "Connecting to Apple Mobile Device Service on 127.0.0.1:27015...";
    private string _destinationFolder;
    private bool _isTransferActive;
    private double _overallProgressPercent;
    private string _overallSpeedText = "0.00 MB/s";
    private string _overallEtaText = "--:--";
    private string _overallStatusText = "Idle — Drop files or folders above to transfer over USB";
    private string _overallBytesText = "0 B / 0 B";

    public ObservableCollection<TransferQueueItem> TransferQueue { get; } = new();
    public ObservableCollection<ActivityLogItem> ActivityLog { get; } = new();

    public MainViewModel()
    {
        _settings = SettingsService.Load();
        _destinationFolder = _settings.DestinationFolder;

        _client = new CableDropClient(_destinationFolder);
        _client.ConnectionBannerChanged += OnConnectionBannerChanged;
        _client.OverallStatsUpdated += OnOverallStatsUpdated;
        _client.IncomingItemCreated += OnIncomingItemCreated;
        _client.ItemProgressUpdated += OnItemProgressUpdated;
        _client.LogEmitted += OnLogEmitted;

        _client.Start();
    }

    public ConnectionBannerState BannerState
    {
        get => _bannerState;
        private set
        {
            if (_bannerState == value) return;
            _bannerState = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(BannerBackground));
            OnPropertyChanged(nameof(BannerBorderBrush));
            OnPropertyChanged(nameof(BannerIndicatorBrush));
            OnPropertyChanged(nameof(ShowServiceHelpButton));
        }
    }

    public string BannerTitle
    {
        get => _bannerTitle;
        private set { if (_bannerTitle != value) { _bannerTitle = value; OnPropertyChanged(); } }
    }

    public string BannerSubtitle
    {
        get => _bannerSubtitle;
        private set { if (_bannerSubtitle != value) { _bannerSubtitle = value; OnPropertyChanged(); } }
    }

    public Brush BannerBackground => BannerState switch
    {
        ConnectionBannerState.Connected => new SolidColorBrush(Color.FromRgb(0x11, 0x2A, 0x1E)),
        ConnectionBannerState.ServiceUnavailable => new SolidColorBrush(Color.FromRgb(0x31, 0x16, 0x1A)),
        ConnectionBannerState.IphoneDetectedWaitingApp => new SolidColorBrush(Color.FromRgb(0x2D, 0x24, 0x12)),
        _ => new SolidColorBrush(Color.FromRgb(0x16, 0x20, 0x33))
    };

    public Brush BannerBorderBrush => BannerState switch
    {
        ConnectionBannerState.Connected => new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)),
        ConnectionBannerState.ServiceUnavailable => new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
        ConnectionBannerState.IphoneDetectedWaitingApp => new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)),
        _ => new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6))
    };

    public Brush BannerIndicatorBrush => BannerBorderBrush;

    public Visibility ShowServiceHelpButton => BannerState == ConnectionBannerState.ServiceUnavailable
        ? Visibility.Visible
        : Visibility.Collapsed;

    public string DestinationFolder
    {
        get => _destinationFolder;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || _destinationFolder == value) return;
            _destinationFolder = value;
            _settings.DestinationFolder = value;
            _client.DestinationFolder = value;
            SettingsService.Save(_settings);
            OnPropertyChanged();
            AddLog($"Destination folder set to: {value}", false);
        }
    }

    public bool IsTransferActive
    {
        get => _isTransferActive;
        private set
        {
            if (_isTransferActive == value) return;
            _isTransferActive = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanCancel));
            OnPropertyChanged(nameof(CanRetryAny));
        }
    }

    public bool CanCancel => IsTransferActive;

    public bool CanRetryAny => !IsTransferActive && TransferQueue.Any(x => x.CanRetry);

    public double OverallProgressPercent
    {
        get => _overallProgressPercent;
        private set { if (Math.Abs(_overallProgressPercent - value) > 0.01) { _overallProgressPercent = value; OnPropertyChanged(); } }
    }

    public string OverallSpeedText
    {
        get => _overallSpeedText;
        private set { if (_overallSpeedText != value) { _overallSpeedText = value; OnPropertyChanged(); } }
    }

    public string OverallEtaText
    {
        get => _overallEtaText;
        private set { if (_overallEtaText != value) { _overallEtaText = value; OnPropertyChanged(); } }
    }

    public string OverallStatusText
    {
        get => _overallStatusText;
        private set { if (_overallStatusText != value) { _overallStatusText = value; OnPropertyChanged(); } }
    }

    public string OverallBytesText
    {
        get => _overallBytesText;
        private set { if (_overallBytesText != value) { _overallBytesText = value; OnPropertyChanged(); } }
    }

    public Visibility EmptyQueueVisibility => TransferQueue.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    // MARK: - User Actions

    public void EnqueuePaths(IEnumerable<string> paths)
    {
        var specs = TransferStorage.ExpandDroppedPaths(paths);
        if (specs.Count == 0)
        {
            return;
        }

        var toSend = new List<(OutgoingFileSpec Spec, Guid ItemId)>(specs.Count);
        foreach (var spec in specs)
        {
            var uiItem = new TransferQueueItem(
                spec.Id,
                TransferDirection.Send,
                spec.RelativePath,
                spec.FileSize,
                spec.IsDirectory,
                spec);

            _itemsById[uiItem.Id] = uiItem;
            TransferQueue.Insert(0, uiItem);
            toSend.Add((spec, uiItem.Id));
        }

        OnPropertyChanged(nameof(EmptyQueueVisibility));
        OnPropertyChanged(nameof(CanRetryAny));
        _client.EnqueueOutgoing(toSend);
    }

    public void CancelTransfer()
    {
        _client.CancelActiveTransfer();
    }

    public void RetryFailedOrCancelled()
    {
        var retryItems = TransferQueue
            .Where(i => i.CanRetry && i.OutgoingSpec is not null)
            .Reverse()
            .ToList();

        if (retryItems.Count == 0)
        {
            return;
        }

        var batch = new List<(OutgoingFileSpec Spec, Guid ItemId)>(retryItems.Count);
        foreach (var item in retryItems)
        {
            item.Status = TransferItemStatus.Queued;
            item.StatusDetail = "Queued for resume/retry...";
            batch.Add((item.OutgoingSpec!, item.Id));
        }

        OnPropertyChanged(nameof(CanRetryAny));
        _client.EnqueueOutgoing(batch);
    }

    public void RetrySingleItem(TransferQueueItem item)
    {
        if (!item.CanRetry || item.OutgoingSpec is null)
        {
            return;
        }

        item.Status = TransferItemStatus.Queued;
        item.StatusDetail = "Queued for resume/retry...";
        OnPropertyChanged(nameof(CanRetryAny));
        _client.EnqueueOutgoing([(item.OutgoingSpec, item.Id)]);
    }

    public void ClearCompleted()
    {
        var finished = TransferQueue
            .Where(i => i.Status is TransferItemStatus.Completed or TransferItemStatus.Skipped or TransferItemStatus.Cancelled or TransferItemStatus.Failed)
            .ToList();

        foreach (var item in finished)
        {
            TransferQueue.Remove(item);
            _itemsById.Remove(item.Id);
        }

        OnPropertyChanged(nameof(EmptyQueueVisibility));
        OnPropertyChanged(nameof(CanRetryAny));
    }

    public void ReconnectUsb()
    {
        _client.TriggerReconnect();
    }

    public void OpenDestinationFolder()
    {
        try
        {
            Directory.CreateDirectory(DestinationFolder);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{DestinationFolder}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AddLog($"Failed to open folder: {ex.Message}", true);
        }
    }

    public void OpenServicesConsole()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "services.msc",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AddLog($"Failed to open Services console: {ex.Message}", true);
        }
    }

    // MARK: - Client Callbacks Marshaled to UI Thread

    private void OnConnectionBannerChanged(ConnectionBannerState state, string title, string subtitle)
    {
        Dispatch(() =>
        {
            BannerState = state;
            BannerTitle = title;
            BannerSubtitle = subtitle;
        });
    }

    private void OnOverallStatsUpdated(OverallTransferStats stats)
    {
        Dispatch(() =>
        {
            IsTransferActive = stats.IsActive;
            if (!stats.IsActive)
            {
                OverallProgressPercent = 0;
                OverallSpeedText = "0.00 MB/s";
                OverallEtaText = "--:--";
                OverallBytesText = "0 B / 0 B";
                OverallStatusText = "Idle — Drop files or folders above to transfer over USB";
                OnPropertyChanged(nameof(CanRetryAny));
                return;
            }

            double pct = stats.BatchTotalBytes > 0
                ? Math.Clamp((double)stats.BatchTransferredBytes / stats.BatchTotalBytes * 100.0, 0.0, 100.0)
                : 0.0;
            OverallProgressPercent = pct;
            OverallSpeedText = FormatHelpers.FormatSpeedMBps(stats.SpeedBytesPerSec);
            OverallEtaText = FormatHelpers.FormatEta(stats.EtaSeconds);
            OverallBytesText = $"{FormatHelpers.FormatBytes(stats.BatchTransferredBytes)} / {FormatHelpers.FormatBytes(stats.BatchTotalBytes)}";
            OverallStatusText = stats.StatusMessage;
        });
    }

    private void OnIncomingItemCreated(TransferQueueItem item)
    {
        Dispatch(() =>
        {
            _itemsById[item.Id] = item;
            TransferQueue.Insert(0, item);
            OnPropertyChanged(nameof(EmptyQueueVisibility));
        });
    }

    private void OnItemProgressUpdated(Guid itemId, ulong bytesTransferred, TransferItemStatus status, string detail, string? savedPath)
    {
        Dispatch(() =>
        {
            if (!_itemsById.TryGetValue(itemId, out var item))
            {
                return;
            }

            if (bytesTransferred > 0 || status is TransferItemStatus.Completed or TransferItemStatus.Queued)
            {
                item.BytesTransferred = bytesTransferred;
            }
            item.Status = status;
            item.StatusDetail = detail;
            if (!string.IsNullOrEmpty(savedPath))
            {
                item.SavedLocalPath = savedPath;
            }
            OnPropertyChanged(nameof(CanRetryAny));
        });
    }

    private void OnLogEmitted(string message, bool isError)
    {
        Dispatch(() => AddLog(message, isError));
    }

    private void AddLog(string message, bool isError)
    {
        ActivityLog.Insert(0, new ActivityLogItem(DateTime.Now, message, isError));
        while (ActivityLog.Count > 150)
        {
            ActivityLog.RemoveAt(ActivityLog.Count - 1);
        }
    }

    private static void Dispatch(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public void Dispose()
    {
        _client.Dispose();
    }
}