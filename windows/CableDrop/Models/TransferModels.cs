using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace CableDrop.Models;

public enum ConnectionBannerState
{
    ServiceUnavailable,
    WaitingForIphone,
    IphoneDetectedWaitingApp,
    Connected
}

public enum TransferDirection
{
    Send,
    Receive
}

public enum TransferItemStatus
{
    Queued,
    Resuming,
    Transferring,
    Verifying,
    Completed,
    Skipped,
    Failed,
    Cancelled
}

public sealed class OutgoingFileSpec
{
    public Guid Id { get; } = Guid.NewGuid();
    public required string SourcePath { get; init; }
    public required string RelativePath { get; init; }
    public required ulong FileSize { get; init; }
    public required long ModifiedUnixMs { get; init; }
    public required bool IsDirectory { get; init; }
}

public sealed class TransferQueueItem : INotifyPropertyChanged
{
    private ulong _bytesTransferred;
    private TransferItemStatus _status;
    private string _statusDetail = "Queued";
    private string? _savedLocalPath;

    public Guid Id { get; }
    public TransferDirection Direction { get; }
    public string RelativePath { get; }
    public ulong TotalBytes { get; }
    public bool IsDirectory { get; }
    public OutgoingFileSpec? OutgoingSpec { get; }

    public TransferQueueItem(
        Guid id,
        TransferDirection direction,
        string relativePath,
        ulong totalBytes,
        bool isDirectory,
        OutgoingFileSpec? outgoingSpec = null)
    {
        Id = id;
        Direction = direction;
        RelativePath = relativePath;
        TotalBytes = totalBytes;
        IsDirectory = isDirectory;
        OutgoingSpec = outgoingSpec;
        _status = TransferItemStatus.Queued;
    }

    public string DirectionSymbol => Direction == TransferDirection.Send ? "↑" : "↓";

    public Brush DirectionBrush => Direction == TransferDirection.Send
        ? new SolidColorBrush(Color.FromRgb(0x47, 0x90, 0xFF))
        : new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));

    public ulong BytesTransferred
    {
        get => _bytesTransferred;
        set
        {
            if (_bytesTransferred == value) return;
            _bytesTransferred = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProgressPercent));
            OnPropertyChanged(nameof(ProgressText));
        }
    }

    public double ProgressPercent
    {
        get
        {
            if (Status == TransferItemStatus.Completed) return 100.0;
            if (TotalBytes == 0) return IsDirectory ? 100.0 : 0.0;
            return Math.Clamp((double)BytesTransferred / TotalBytes * 100.0, 0.0, 100.0);
        }
    }

    public string ProgressText => IsDirectory
        ? "Folder"
        : $"{FormatHelpers.FormatBytes(BytesTransferred)} / {FormatHelpers.FormatBytes(TotalBytes)}";

    public TransferItemStatus Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProgressPercent));
            OnPropertyChanged(nameof(StatusBrush));
            OnPropertyChanged(nameof(CanRetry));
        }
    }

    public string StatusDetail
    {
        get => _statusDetail;
        set
        {
            if (_statusDetail == value) return;
            _statusDetail = value;
            OnPropertyChanged();
        }
    }

    public string? SavedLocalPath
    {
        get => _savedLocalPath;
        set
        {
            if (_savedLocalPath == value) return;
            _savedLocalPath = value;
            OnPropertyChanged();
        }
    }

    public bool CanRetry => Direction == TransferDirection.Send &&
                            OutgoingSpec is not null &&
                            Status is TransferItemStatus.Failed or TransferItemStatus.Cancelled;

    public Brush StatusBrush => Status switch
    {
        TransferItemStatus.Completed => new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)),
        TransferItemStatus.Failed => new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
        TransferItemStatus.Cancelled => new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)),
        TransferItemStatus.Transferring or TransferItemStatus.Verifying or TransferItemStatus.Resuming
            => new SolidColorBrush(Color.FromRgb(0x47, 0x90, 0xFF)),
        _ => new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8))
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed record OverallTransferStats(
    bool IsActive,
    TransferDirection Direction,
    ulong BatchTransferredBytes,
    ulong BatchTotalBytes,
    double SpeedBytesPerSec,
    double? EtaSeconds,
    string StatusMessage);

public sealed record ActivityLogItem(DateTime Timestamp, string Message, bool IsError)
{
    public string FormattedTime => Timestamp.ToString("HH:mm:ss");
}

public static class FormatHelpers
{
    public static string FormatBytes(ulong bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unitIndex = 0;
        while (value >= 1024.0 && unitIndex < units.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }
        return unitIndex == 0 ? $"{bytes} B" : $"{value:F2} {units[unitIndex]}";
    }

    public static string FormatSpeedMBps(double bytesPerSec)
    {
        double mbps = bytesPerSec / (1024.0 * 1024.0);
        if (mbps >= 100) return $"{mbps:F0} MB/s";
        if (mbps >= 10) return $"{mbps:F1} MB/s";
        return $"{mbps:F2} MB/s";
    }

    public static string FormatEta(double? seconds)
    {
        if (seconds is null || double.IsNaN(seconds.Value) || double.IsInfinity(seconds.Value) || seconds.Value < 0)
        {
            return "--:--";
        }

        int total = (int)Math.Round(seconds.Value);
        int hours = total / 3600;
        int minutes = (total % 3600) / 60;
        int secs = total % 60;
        return hours > 0 ? $"{hours}:{minutes:D2}:{secs:D2}" : $"{minutes:D2}:{secs:D2}";
    }
}