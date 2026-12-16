using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Channels;
using CableDrop.Models;
using CableDrop.Protocol;
using CableDrop.Usbmuxd;

namespace CableDrop.Services;

public sealed class CableDropClient : IDisposable
{
    private readonly UsbmuxdClient _usbmuxd = new();
    private readonly object _queueLock = new();
    private readonly Queue<(OutgoingFileSpec Spec, Guid ItemId)> _pendingQueue = new();

    private CancellationTokenSource? _lifecycleCts;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _transferCancelCts;

    private FramedTcpClient? _connection;
    private Channel<WireFrame>? _controlChannel;
    private UsbmuxDevice? _connectedDevice;
    private string _destinationFolder;

    private volatile bool _isConnected;
    private volatile bool _isSendingBatch;
    private volatile bool _isAwaitingBatchAck;
    private volatile bool _isReceivingBatch;
    private volatile UsbmuxdServiceStatus _usbmuxdStatus = UsbmuxdServiceStatus.Starting;

    private Task? _connectManagerTask;
    private Task? _sendTask;

    public string DestinationFolder
    {
        get => _destinationFolder;
        set
        {
            _destinationFolder = value;
            Directory.CreateDirectory(value);
        }
    }

    public bool IsConnected => _isConnected;
    public bool IsTransferActive => _isSendingBatch || _isReceivingBatch;

    public event Action<ConnectionBannerState, string, string>? ConnectionBannerChanged;
    public event Action<OverallTransferStats>? OverallStatsUpdated;
    public event Action<TransferQueueItem>? IncomingItemCreated;
    public event Action<Guid, ulong, TransferItemStatus, string, string?>? ItemProgressUpdated;
    public event Action<string, bool>? LogEmitted;

    public CableDropClient(string destinationFolder)
    {
        _destinationFolder = destinationFolder;
        Directory.CreateDirectory(_destinationFolder);

        _usbmuxd.ServiceStatusChanged += OnUsbmuxdServiceStatusChanged;
        _usbmuxd.DeviceAttached += OnUsbDeviceAttached;
        _usbmuxd.DeviceDetached += OnUsbDeviceDetached;
    }

    public void Start()
    {
        _lifecycleCts = new CancellationTokenSource();
        _usbmuxd.StartListening();
        _connectManagerTask = Task.Run(() => RunConnectionManagerAsync(_lifecycleCts.Token));
    }

    public void TriggerReconnect()
    {
        Log("Manual USB reconnect requested.");
        TeardownSession("Reconnecting...");
        if (_usbmuxdStatus == UsbmuxdServiceStatus.ServiceUnavailable)
        {
            _usbmuxd.StartListening();
        }
    }

    public void EnqueueOutgoing(IEnumerable<(OutgoingFileSpec Spec, Guid ItemId)> items)
    {
        int count = 0;
        lock (_queueLock)
        {
            foreach (var entry in items)
            {
                _pendingQueue.Enqueue(entry);
                count++;
            }
        }

        if (count > 0)
        {
            Log($"Queued {count} item(s) to send to iPhone.");
            TryStartSendingQueue();
        }
    }

    public void CancelActiveTransfer()
    {
        if (!IsTransferActive)
        {
            return;
        }

        Log("Cancelling active transfer...");
        try { _transferCancelCts?.Cancel(); } catch { }

        var conn = _connection;
        if (conn is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await conn.SendFrameAsync(new CancelPayload("Cancelled on Windows").ToFrame(), CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Ignore send error during cancellation.
                }
            });
        }
    }

    // MARK: - usbmuxd Events & Auto-Connect Loop

    private void OnUsbmuxdServiceStatusChanged(UsbmuxdServiceStatus status, string detail)
    {
        _usbmuxdStatus = status;
        switch (status)
        {
            case UsbmuxdServiceStatus.ServiceUnavailable:
                TeardownSession("Apple Mobile Device Service unavailable");
                ConnectionBannerChanged?.Invoke(
                    ConnectionBannerState.ServiceUnavailable,
                    "Apple Mobile Device Service Not Running",
                    detail);
                Log(detail, isError: true);
                break;

            case UsbmuxdServiceStatus.Listening:
                if (!_isConnected)
                {
                    ConnectionBannerChanged?.Invoke(
                        ConnectionBannerState.WaitingForIphone,
                        "Waiting for iPhone",
                        "Connect your iPhone with a USB cable and open CableDrop on your iPhone.");
                }
                Log(detail);
                break;

            case UsbmuxdServiceStatus.Starting:
                ConnectionBannerChanged?.Invoke(
                    ConnectionBannerState.WaitingForIphone,
                    "Starting USB Monitor...",
                    detail);
                break;
        }
    }

    private void OnUsbDeviceAttached(UsbmuxDevice device)
    {
        Log($"USB iPhone attached (DeviceID={device.DeviceId}, Serial={device.SerialNumber})");
    }

    private void OnUsbDeviceDetached(int deviceId)
    {
        Log($"USB iPhone detached (DeviceID={deviceId})");
        if (_connectedDevice?.DeviceId == deviceId)
        {
            TeardownSession("iPhone unplugged from USB");
        }
    }

    private async Task RunConnectionManagerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_isConnected || _usbmuxdStatus != UsbmuxdServiceStatus.Listening)
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    continue;
                }

                var devices = _usbmuxd.AttachedUsbDevices;
                if (devices.Count == 0)
                {
                    ConnectionBannerChanged?.Invoke(
                        ConnectionBannerState.WaitingForIphone,
                        "Waiting for iPhone",
                        "Plug in your iPhone via USB cable and unlock it (tap 'Trust' if prompted).");
                    await Task.Delay(800, ct).ConfigureAwait(false);
                    continue;
                }

                var target = devices.First();
                var result = await _usbmuxd.ConnectAsync(target.DeviceId, WireProtocol.UsbPort, ct).ConfigureAwait(false);

                if (result.ServiceUnavailable)
                {
                    ConnectionBannerChanged?.Invoke(
                        ConnectionBannerState.ServiceUnavailable,
                        "Apple Mobile Device Service Not Running",
                        result.ErrorMessage ?? "Cannot connect to usbmuxd on 127.0.0.1:27015.");
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                    continue;
                }

                if (!result.IsSuccess || result.Socket is null)
                {
                    ConnectionBannerChanged?.Invoke(
                        ConnectionBannerState.IphoneDetectedWaitingApp,
                        "iPhone Detected via USB — Open CableDrop on iPhone",
                        $"DeviceID {target.DeviceId} connected over USB. Waiting for CableDrop on port {WireProtocol.UsbPort}...");
                    await Task.Delay(1500, ct).ConfigureAwait(false);
                    continue;
                }

                await RunConnectedSessionAsync(target, result.Socket, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"USB connection manager error: {ex.Message}", isError: true);
                await Task.Delay(1500, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task RunConnectedSessionAsync(UsbmuxDevice device, System.Net.Sockets.Socket socket, CancellationToken lifecycleCt)
    {
        _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(lifecycleCt);
        var sessionCt = _sessionCts.Token;
        var conn = new FramedTcpClient(socket);
        var controlChannel = Channel.CreateUnbounded<WireFrame>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        _connection = conn;
        _controlChannel = controlChannel;
        _connectedDevice = device;

        Task? keepaliveTask = null;

        try
        {
            // HELLO handshake
            var hello = new HelloPayload(WireProtocol.Version, PlatformType.Windows, Environment.MachineName);
            await conn.SendFrameAsync(hello.ToFrame(), sessionCt).ConfigureAwait(false);

            var peerFrame = await conn.ReadFrameAsync(sessionCt).ConfigureAwait(false);
            if (peerFrame.Type != FrameType.Hello)
            {
                throw new WireProtocolException($"Expected HELLO, received {peerFrame.Type}");
            }

            var peerHello = HelloPayload.Decode(peerFrame.Payload);
            if (peerHello.Version != WireProtocol.Version)
            {
                throw new WireProtocolException($"Unsupported protocol version {peerHello.Version}");
            }

            _isConnected = true;
            ConnectionBannerChanged?.Invoke(
                ConnectionBannerState.Connected,
                $"Connected via USB — {peerHello.DeviceName}",
                $"Direct usbmuxd TCP tunnel active (127.0.0.1:27015 → iPhone:{WireProtocol.UsbPort} • DeviceID {device.DeviceId})");
            Log($"Connected to {peerHello.DeviceName} over USB (DeviceID={device.DeviceId})");

            keepaliveTask = Task.Run(() => RunKeepaliveLoopAsync(conn, sessionCt), sessionCt);
            TryStartSendingQueue();

            await RunReceiveLoopAsync(conn, controlChannel, sessionCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (sessionCt.IsCancellationRequested)
        {
            // Clean shutdown or detach.
        }
        catch (EndOfStreamException)
        {
            Log("iPhone closed the USB connection.");
        }
        catch (Exception ex)
        {
            Log($"USB session ended: {ex.Message}", isError: true);
        }
        finally
        {
            controlChannel.Writer.TryComplete();
            TeardownSession("Disconnected");
            if (keepaliveTask is not null)
            {
                try { await keepaliveTask.ConfigureAwait(false); } catch { }
            }
        }
    }

    private async Task RunKeepaliveLoopAsync(FramedTcpClient conn, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            if (!IsTransferActive)
            {
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await conn.SendFrameAsync(new PingPongPayload(nowMs).ToFrame(FrameType.Ping), ct).ConfigureAwait(false);
            }
        }
    }

    private void TeardownSession(string reason)
    {
        bool wasConnected = _isConnected;
        _isConnected = false;
        _isSendingBatch = false;
        _isAwaitingBatchAck = false;
        _isReceivingBatch = false;

        try { _transferCancelCts?.Cancel(); } catch { }
        try { _sessionCts?.Cancel(); } catch { }

        _controlChannel?.Writer.TryComplete(new IOException(reason));
        _connection?.Dispose();
        _connection = null;
        _connectedDevice = null;

        OverallStatsUpdated?.Invoke(new OverallTransferStats(false, TransferDirection.Send, 0, 0, 0, null, string.Empty));

        if (wasConnected && _usbmuxdStatus == UsbmuxdServiceStatus.Listening)
        {
            ConnectionBannerChanged?.Invoke(
                ConnectionBannerState.WaitingForIphone,
                "Waiting for iPhone",
                "USB link disconnected. Reconnect cable or reopen CableDrop on your iPhone.");
        }
    }

    // MARK: - Outgoing Batch Sender (Disk -> USB Socket Streaming)

    private void TryStartSendingQueue()
    {
        if (!_isConnected || _isSendingBatch || _isReceivingBatch)
        {
            return;
        }

        List<(OutgoingFileSpec Spec, Guid ItemId)> batchItems;
        lock (_queueLock)
        {
            if (_pendingQueue.Count == 0)
            {
                return;
            }
            batchItems = new List<(OutgoingFileSpec, Guid)>(_pendingQueue);
            _pendingQueue.Clear();
        }

        var conn = _connection;
        var controlChannel = _controlChannel;
        var sessionCt = _sessionCts?.Token ?? CancellationToken.None;
        if (conn is null || controlChannel is null)
        {
            RequeueFront(batchItems);
            return;
        }

        _isSendingBatch = true;
        _transferCancelCts?.Dispose();
        _transferCancelCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
        var transferCt = _transferCancelCts.Token;

        _sendTask = Task.Run(() => PerformSendBatchAsync(batchItems, conn, controlChannel, transferCt));
    }

    private void RequeueFront(List<(OutgoingFileSpec Spec, Guid ItemId)> items)
    {
        if (items.Count == 0) return;
        lock (_queueLock)
        {
            var existing = _pendingQueue.ToList();
            _pendingQueue.Clear();
            foreach (var item in items) _pendingQueue.Enqueue(item);
            foreach (var item in existing) _pendingQueue.Enqueue(item);
        }
    }

    private async Task PerformSendBatchAsync(
        List<(OutgoingFileSpec Spec, Guid ItemId)> items,
        FramedTcpClient conn,
        Channel<WireFrame> controlChannel,
        CancellationToken ct)
    {
        byte[] batchId = Guid.NewGuid().ToByteArray();
        ulong totalBytes = 0;
        foreach (var entry in items) totalBytes += entry.Spec.FileSize;

        ulong completedPriorBytes = 0;
        ulong sessionWireBytes = 0;
        var batchStopwatch = Stopwatch.StartNew();
        var uiStopwatch = Stopwatch.StartNew();
        var windowStopwatch = Stopwatch.StartNew();
        ulong windowBytes = 0;
        double smoothedSpeed = 0;
        byte[] chunkBuffer = new byte[WireProtocol.DefaultChunkSize];
        int currentIndex = 0;

        try
        {
            OverallStatsUpdated?.Invoke(new OverallTransferStats(
                true, TransferDirection.Send, 0, totalBytes, 0, null, $"Starting batch ({items.Count} item(s))..."));

            _isAwaitingBatchAck = true;
            await conn.SendFrameAsync(
                new BatchStartPayload(batchId, (uint)items.Count, totalBytes).ToFrame(), ct).ConfigureAwait(false);

            var ackFrame = await controlChannel.Reader.ReadAsync(ct).ConfigureAwait(false);
            _isAwaitingBatchAck = false;

            if (ackFrame.Type == FrameType.Cancel)
            {
                throw new RemoteCancelledException(CancelPayload.Decode(ackFrame.Payload).Reason);
            }
            if (ackFrame.Type != FrameType.BatchAck)
            {
                throw new WireProtocolException($"Expected BATCH_ACK, got {ackFrame.Type}");
            }

            var batchAck = BatchAckPayload.Decode(ackFrame.Payload);
            if (batchAck.Status == BatchAckStatus.Busy)
            {
                Log("iPhone is busy with an incoming batch; deferring outgoing queue until idle.");
                RequeueFront(items);
                return;
            }

            for (currentIndex = 0; currentIndex < items.Count; currentIndex++)
            {
                ct.ThrowIfCancellationRequested();

                var (spec, itemId) = items[currentIndex];
                uint fileIndex = (uint)currentIndex;

                ItemProgressUpdated?.Invoke(itemId, 0, TransferItemStatus.Transferring, "Offering to iPhone...", null);

                var offer = new FileOfferPayload(
                    fileIndex,
                    spec.FileSize,
                    spec.ModifiedUnixMs,
                    spec.IsDirectory,
                    spec.RelativePath);
                await conn.SendFrameAsync(offer.ToFrame(), ct).ConfigureAwait(false);

                var acceptFrame = await controlChannel.Reader.ReadAsync(ct).ConfigureAwait(false);
                if (acceptFrame.Type == FrameType.Cancel)
                {
                    throw new RemoteCancelledException(CancelPayload.Decode(acceptFrame.Payload).Reason);
                }
                if (acceptFrame.Type != FrameType.FileAccept)
                {
                    throw new WireProtocolException($"Expected FILE_ACCEPT, got {acceptFrame.Type}");
                }

                var accept = FileAcceptPayload.Decode(acceptFrame.Payload);
                if (accept.Decision is FileDecision.Skip or FileDecision.Reject)
                {
                    completedPriorBytes += spec.FileSize;
                    ItemProgressUpdated?.Invoke(
                        itemId,
                        spec.FileSize,
                        accept.Decision == FileDecision.Skip ? TransferItemStatus.Skipped : TransferItemStatus.Failed,
                        accept.Decision == FileDecision.Skip ? "Skipped" : "Rejected by iPhone",
                        null);
                    continue;
                }

                if (spec.IsDirectory)
                {
                    ItemProgressUpdated?.Invoke(itemId, 0, TransferItemStatus.Completed, "Folder created", null);
                    continue;
                }

                await using var fs = new FileStream(
                    spec.SourcePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: WireProtocol.DefaultChunkSize,
                    useAsync: true);

                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                ulong startOffset = 0;

                if (accept.ResumeOffset > 0 && accept.ResumeOffset <= spec.FileSize)
                {
                    ItemProgressUpdated?.Invoke(
                        itemId,
                        0,
                        TransferItemStatus.Resuming,
                        $"Verifying resume offset ({FormatHelpers.FormatBytes(accept.ResumeOffset)})...",
                        null);

                    ulong remainingPrefix = accept.ResumeOffset;
                    while (remainingPrefix > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        int toRead = (int)Math.Min(remainingPrefix, (ulong)chunkBuffer.Length);
                        int read = await fs.ReadAsync(chunkBuffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                        if (read <= 0) break;
                        hasher.AppendData(chunkBuffer, 0, read);
                        remainingPrefix -= (ulong)read;
                    }

                    byte[] localPrefixHash = hasher.GetCurrentHash();
                    if (localPrefixHash.AsSpan().SequenceEqual(accept.PartialSha256))
                    {
                        startOffset = accept.ResumeOffset;
                        Log($"Resuming {spec.RelativePath} at {FormatHelpers.FormatBytes(startOffset)}");
                    }
                    else
                    {
                        // Mismatch: reset stream and hasher to start from 0.
                        _ = hasher.GetHashAndReset();
                        fs.Seek(0, SeekOrigin.Begin);
                        startOffset = 0;
                        Log($"Partial hash mismatch for {spec.RelativePath}; restarting from 0.");
                    }
                }

                await conn.SendFrameAsync(new FileStartPayload(fileIndex, startOffset).ToFrame(), ct).ConfigureAwait(false);

                ulong offset = startOffset;
                windowStopwatch.Restart();
                windowBytes = 0;

                while (offset < spec.FileSize)
                {
                    ct.ThrowIfCancellationRequested();

                    int toRead = (int)Math.Min(spec.FileSize - offset, (ulong)chunkBuffer.Length);
                    int bytesRead = await fs.ReadAsync(chunkBuffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                    if (bytesRead <= 0)
                    {
                        throw new EndOfStreamException($"Unexpected EOF reading {spec.RelativePath}");
                    }

                    hasher.AppendData(chunkBuffer, 0, bytesRead);
                    await conn.SendFileChunkAsync(fileIndex, offset, chunkBuffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);

                    offset += (ulong)bytesRead;
                    sessionWireBytes += (ulong)bytesRead;
                    windowBytes += (ulong)bytesRead;

                    if (uiStopwatch.ElapsedMilliseconds >= 100 || offset == spec.FileSize)
                    {
                        double windowSec = Math.Max(0.001, windowStopwatch.Elapsed.TotalSeconds);
                        double instantSpeed = windowBytes / windowSec;
                        if (windowSec >= 0.35)
                        {
                            windowStopwatch.Restart();
                            windowBytes = 0;
                        }

                        double avgSpeed = sessionWireBytes / Math.Max(0.001, batchStopwatch.Elapsed.TotalSeconds);
                        smoothedSpeed = smoothedSpeed <= 0 ? instantSpeed : (smoothedSpeed * 0.6 + instantSpeed * 0.4);
                        double effectiveSpeed = smoothedSpeed > 0 ? smoothedSpeed : avgSpeed;

                        ulong transferredNow = completedPriorBytes + offset;
                        ulong bytesLeft = totalBytes > transferredNow ? totalBytes - transferredNow : 0;
                        double? eta = effectiveSpeed > 1 ? bytesLeft / effectiveSpeed : null;

                        uiStopwatch.Restart();
                        ItemProgressUpdated?.Invoke(
                            itemId,
                            offset,
                            TransferItemStatus.Transferring,
                            FormatHelpers.FormatSpeedMBps(effectiveSpeed),
                            null);

                        OverallStatsUpdated?.Invoke(new OverallTransferStats(
                            true,
                            TransferDirection.Send,
                            transferredNow,
                            totalBytes,
                            effectiveSpeed,
                            eta,
                            $"Sending {spec.RelativePath} ({currentIndex + 1}/{items.Count})"));
                    }
                }

                byte[] finalHash = hasher.GetHashAndReset();
                ItemProgressUpdated?.Invoke(itemId, spec.FileSize, TransferItemStatus.Verifying, "Verifying SHA-256...", null);
                await conn.SendFrameAsync(new FileEndPayload(fileIndex, finalHash).ToFrame(), ct).ConfigureAwait(false);

                var fileAckFrame = await controlChannel.Reader.ReadAsync(ct).ConfigureAwait(false);
                if (fileAckFrame.Type == FrameType.Cancel)
                {
                    throw new RemoteCancelledException(CancelPayload.Decode(fileAckFrame.Payload).Reason);
                }
                if (fileAckFrame.Type != FrameType.FileAck)
                {
                    throw new WireProtocolException($"Expected FILE_ACK, got {fileAckFrame.Type}");
                }

                var fileAck = FileAckPayload.Decode(fileAckFrame.Payload);
                if (fileAck.Status != FileAckStatus.Ok)
                {
                    throw new IOException($"iPhone rejected {spec.RelativePath} ({fileAck.Status}).");
                }

                completedPriorBytes += spec.FileSize;
                ItemProgressUpdated?.Invoke(itemId, spec.FileSize, TransferItemStatus.Completed, "SHA-256 Verified", null);
                Log($"Sent & verified {spec.RelativePath} ({FormatHelpers.FormatBytes(spec.FileSize)})");
            }

            await conn.SendFrameAsync(new BatchEndPayload(batchId, BatchEndStatus.Completed).ToFrame(), ct).ConfigureAwait(false);
            double overallSpeed = sessionWireBytes / Math.Max(0.001, batchStopwatch.Elapsed.TotalSeconds);
            Log($"Outgoing batch complete: {items.Count} item(s), avg {FormatHelpers.FormatSpeedMBps(overallSpeed)}");
        }
        catch (Exception ex)
        {
            bool isCancel = ex is OperationCanceledException or RemoteCancelledException;
            string msg = ex is OperationCanceledException ? "Cancelled" : ex.Message;

            for (int i = currentIndex; i < items.Count; i++)
            {
                var (_, failedId) = items[i];
                ItemProgressUpdated?.Invoke(
                    failedId,
                    0,
                    isCancel ? TransferItemStatus.Cancelled : TransferItemStatus.Failed,
                    isCancel ? "Cancelled (click Retry to resume)" : $"Failed: {msg}",
                    null);
            }

            Log($"Send batch stopped: {msg}", isError: !isCancel);
            try
            {
                await conn.SendFrameAsync(new BatchEndPayload(batchId, BatchEndStatus.Cancelled).ToFrame(), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Ignore if socket already closed.
            }
        }
        finally
        {
            _isSendingBatch = false;
            _isAwaitingBatchAck = false;
            if (!_isReceivingBatch)
            {
                OverallStatsUpdated?.Invoke(new OverallTransferStats(false, TransferDirection.Send, 0, 0, 0, null, string.Empty));
            }
            TryStartSendingQueue();
        }
    }

    // MARK: - Incoming Receive Loop (USB Socket -> Disk Streaming + SHA-256 + Resume)

    private async Task RunReceiveLoopAsync(
        FramedTcpClient conn,
        Channel<WireFrame> controlChannel,
        CancellationToken ct)
    {
        IncomingBatchState? activeRx = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await conn.ReadFrameAsync(ct).ConfigureAwait(false);

                switch (frame.Type)
                {
                    case FrameType.Ping:
                    {
                        var ping = PingPongPayload.Decode(frame.Payload);
                        await conn.SendFrameAsync(ping.ToFrame(FrameType.Pong), ct).ConfigureAwait(false);
                        break;
                    }

                    case FrameType.Pong:
                        break;

                    case FrameType.BatchAck:
                    case FrameType.FileAccept:
                    case FrameType.FileAck:
                        await controlChannel.Writer.WriteAsync(frame, ct).ConfigureAwait(false);
                        break;

                    case FrameType.Cancel:
                    {
                        var cancel = CancelPayload.Decode(frame.Payload);
                        if (_isSendingBatch)
                        {
                            try { _transferCancelCts?.Cancel(); } catch { }
                            await controlChannel.Writer.WriteAsync(frame, ct).ConfigureAwait(false);
                        }

                        if (activeRx is not null)
                        {
                            if (activeRx.CurrentFile is not null)
                            {
                                ItemProgressUpdated?.Invoke(
                                    activeRx.CurrentFile.UiItemId,
                                    activeRx.CurrentFile.CurrentOffset,
                                    TransferItemStatus.Cancelled,
                                    "Cancelled by iPhone (partial saved for resume)",
                                    null);
                            }
                            activeRx.DisposeCurrentFile();
                            activeRx = null;
                            _isReceivingBatch = false;
                            OverallStatsUpdated?.Invoke(new OverallTransferStats(false, TransferDirection.Receive, 0, 0, 0, null, string.Empty));
                            Log($"Incoming transfer cancelled by iPhone: {cancel.Reason}");
                        }
                        break;
                    }

                    case FrameType.BatchStart:
                    {
                        var batchStart = BatchStartPayload.Decode(frame.Payload);
                        // Windows (Platform 0x02) wins on glare; reply Busy if sending or already receiving.
                        if (_isSendingBatch || _isAwaitingBatchAck || _isReceivingBatch)
                        {
                            await conn.SendFrameAsync(
                                new BatchAckPayload(batchStart.BatchId, BatchAckStatus.Busy).ToFrame(), ct).ConfigureAwait(false);
                            break;
                        }

                        _isReceivingBatch = true;
                        activeRx = new IncomingBatchState(batchStart);
                        await conn.SendFrameAsync(
                            new BatchAckPayload(batchStart.BatchId, BatchAckStatus.Accepted).ToFrame(), ct).ConfigureAwait(false);

                        Log($"Receiving batch from iPhone: {batchStart.FileCount} item(s), {FormatHelpers.FormatBytes(batchStart.TotalBytes)}");
                        OverallStatsUpdated?.Invoke(new OverallTransferStats(
                            true,
                            TransferDirection.Receive,
                            0,
                            batchStart.TotalBytes,
                            0,
                            null,
                            $"Receiving {batchStart.FileCount} item(s)..."));
                        break;
                    }

                    case FrameType.FileOffer:
                    {
                        if (activeRx is null)
                        {
                            throw new WireProtocolException("FILE_OFFER received outside active batch.");
                        }

                        var offer = FileOfferPayload.Decode(frame.Payload);
                        activeRx.DisposeCurrentFile();

                        string cleanRelPath;
                        try
                        {
                            cleanRelPath = TransferStorage.SanitizeRelativePath(offer.RelativePath);
                        }
                        catch
                        {
                            await conn.SendFrameAsync(
                                new FileAcceptPayload(offer.FileIndex, FileDecision.Reject, 0, WireProtocol.ZeroSha256).ToFrame(), ct)
                                .ConfigureAwait(false);
                            break;
                        }

                        var uiItem = new TransferQueueItem(
                            Guid.NewGuid(),
                            TransferDirection.Receive,
                            cleanRelPath,
                            offer.FileSize,
                            offer.IsDirectory);
                        IncomingItemCreated?.Invoke(uiItem);

                        if (offer.IsDirectory)
                        {
                            string createdDir = TransferStorage.CreateSubdirectory(_destinationFolder, cleanRelPath);
                            ItemProgressUpdated?.Invoke(uiItem.Id, 0, TransferItemStatus.Completed, "Folder created", createdDir);
                            await conn.SendFrameAsync(
                                new FileAcceptPayload(offer.FileIndex, FileDecision.Accept, 0, WireProtocol.ZeroSha256).ToFrame(), ct)
                                .ConfigureAwait(false);
                            break;
                        }

                        string partialPath = TransferStorage.GetPartialFilePath(
                            _destinationFolder, cleanRelPath, offer.FileSize, offer.ModifiedUnixMs);

                        ulong resumeOffset = 0;
                        byte[] partialHash = WireProtocol.ZeroSha256;
                        IncrementalHash primedHasher;

                        if (File.Exists(partialPath))
                        {
                            ulong existingLen = (ulong)Math.Max(0, new FileInfo(partialPath).Length);
                            if (existingLen > 0 && existingLen <= offer.FileSize)
                            {
                                ItemProgressUpdated?.Invoke(
                                    uiItem.Id,
                                    existingLen,
                                    TransferItemStatus.Resuming,
                                    "Hashing partial file for resume...",
                                    null);
                                var (hasher, digest) = await TransferStorage.ComputePrefixSha256Async(partialPath, existingLen, ct)
                                    .ConfigureAwait(false);
                                primedHasher = hasher;
                                partialHash = digest;
                                resumeOffset = existingLen;
                                Log($"Offering resume for {cleanRelPath} at {FormatHelpers.FormatBytes(resumeOffset)}");
                            }
                            else
                            {
                                primedHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                            }
                        }
                        else
                        {
                            primedHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        }

                        activeRx.CurrentFile = new IncomingFileState(
                            offer,
                            uiItem.Id,
                            cleanRelPath,
                            partialPath,
                            resumeOffset,
                            primedHasher);

                        await conn.SendFrameAsync(
                            new FileAcceptPayload(offer.FileIndex, FileDecision.Accept, resumeOffset, partialHash).ToFrame(), ct)
                            .ConfigureAwait(false);
                        break;
                    }

                    case FrameType.FileStart:
                    {
                        if (activeRx?.CurrentFile is null)
                        {
                            throw new WireProtocolException("FILE_START received without pending FILE_OFFER.");
                        }

                        var start = FileStartPayload.Decode(frame.Payload);
                        var fileCtx = activeRx.CurrentFile;
                        if (start.FileIndex != fileCtx.Offer.FileIndex)
                        {
                            throw new WireProtocolException("FILE_START fileIndex mismatch.");
                        }

                        var fs = new FileStream(
                            fileCtx.PartialPath,
                            FileMode.OpenOrCreate,
                            FileAccess.Write,
                            FileShare.None,
                            bufferSize: WireProtocol.DefaultChunkSize,
                            useAsync: true);

                        if (start.StartOffset == 0 || start.StartOffset != fileCtx.ResumeOffset)
                        {
                            fs.SetLength(0);
                            fs.Seek(0, SeekOrigin.Begin);
                            _ = fileCtx.Hasher.GetHashAndReset();
                            fileCtx.CurrentOffset = 0;
                        }
                        else
                        {
                            fs.Seek((long)start.StartOffset, SeekOrigin.Begin);
                            fileCtx.CurrentOffset = start.StartOffset;
                        }

                        fileCtx.Stream = fs;
                        activeRx.WindowStopwatch.Restart();
                        activeRx.WindowBytes = 0;

                        ItemProgressUpdated?.Invoke(
                            fileCtx.UiItemId,
                            fileCtx.CurrentOffset,
                            TransferItemStatus.Transferring,
                            "Receiving...",
                            null);
                        break;
                    }

                    case FrameType.FileChunk:
                    {
                        if (activeRx?.CurrentFile?.Stream is null)
                        {
                            throw new WireProtocolException("FILE_CHUNK received without active FILE_START.");
                        }

                        var fileCtx = activeRx.CurrentFile;
                        var reader = new BinaryPayloadReader(frame.Payload);
                        uint chunkFileIndex = reader.ReadUInt32();
                        ulong chunkOffset = reader.ReadUInt64();
                        int dataStart = 12;
                        int dataLen = frame.Payload.Length - dataStart;

                        if (chunkFileIndex != fileCtx.Offer.FileIndex)
                        {
                            throw new WireProtocolException("FILE_CHUNK fileIndex mismatch.");
                        }
                        if (chunkOffset != fileCtx.CurrentOffset)
                        {
                            throw new WireProtocolException($"FILE_CHUNK offset mismatch: expected {fileCtx.CurrentOffset}, got {chunkOffset}");
                        }

                        if (dataLen > 0)
                        {
                            await fileCtx.Stream.WriteAsync(frame.Payload.AsMemory(dataStart, dataLen), ct).ConfigureAwait(false);
                            fileCtx.Hasher.AppendData(frame.Payload, dataStart, dataLen);

                            ulong count = (ulong)dataLen;
                            fileCtx.CurrentOffset += count;
                            activeRx.SessionWireBytes += count;
                            activeRx.WindowBytes += count;
                        }

                        if (activeRx.UiStopwatch.ElapsedMilliseconds >= 100 || fileCtx.CurrentOffset == fileCtx.Offer.FileSize)
                        {
                            double windowSec = Math.Max(0.001, activeRx.WindowStopwatch.Elapsed.TotalSeconds);
                            double instantSpeed = activeRx.WindowBytes / windowSec;
                            if (windowSec >= 0.35)
                            {
                                activeRx.WindowStopwatch.Restart();
                                activeRx.WindowBytes = 0;
                            }

                            double avgSpeed = activeRx.SessionWireBytes / Math.Max(0.001, activeRx.BatchStopwatch.Elapsed.TotalSeconds);
                            activeRx.SmoothedSpeed = activeRx.SmoothedSpeed <= 0
                                ? instantSpeed
                                : (activeRx.SmoothedSpeed * 0.6 + instantSpeed * 0.4);
                            double effectiveSpeed = activeRx.SmoothedSpeed > 0 ? activeRx.SmoothedSpeed : avgSpeed;

                            ulong transferredNow = activeRx.BatchCompletedBytes + fileCtx.CurrentOffset;
                            ulong bytesLeft = activeRx.Batch.TotalBytes > transferredNow
                                ? activeRx.Batch.TotalBytes - transferredNow
                                : 0;
                            double? eta = effectiveSpeed > 1 ? bytesLeft / effectiveSpeed : null;

                            activeRx.UiStopwatch.Restart();
                            ItemProgressUpdated?.Invoke(
                                fileCtx.UiItemId,
                                fileCtx.CurrentOffset,
                                TransferItemStatus.Transferring,
                                FormatHelpers.FormatSpeedMBps(effectiveSpeed),
                                null);

                            OverallStatsUpdated?.Invoke(new OverallTransferStats(
                                true,
                                TransferDirection.Receive,
                                transferredNow,
                                activeRx.Batch.TotalBytes,
                                effectiveSpeed,
                                eta,
                                $"Receiving {fileCtx.SanitizedPath} ({fileCtx.Offer.FileIndex + 1}/{activeRx.Batch.FileCount})"));
                        }
                        break;
                    }

                    case FrameType.FileEnd:
                    {
                        if (activeRx?.CurrentFile is null)
                        {
                            throw new WireProtocolException("FILE_END received without active file.");
                        }

                        var endPayload = FileEndPayload.Decode(frame.Payload);
                        var fileCtx = activeRx.CurrentFile;
                        ItemProgressUpdated?.Invoke(
                            fileCtx.UiItemId,
                            fileCtx.Offer.FileSize,
                            TransferItemStatus.Verifying,
                            "Verifying SHA-256...",
                            null);

                        if (fileCtx.Stream is not null)
                        {
                            await fileCtx.Stream.FlushAsync(ct).ConfigureAwait(false);
                            await fileCtx.Stream.DisposeAsync().ConfigureAwait(false);
                            fileCtx.Stream = null;
                        }

                        byte[] computedHash = fileCtx.Hasher.GetHashAndReset();
                        if (!computedHash.AsSpan().SequenceEqual(endPayload.Sha256))
                        {
                            try { File.Delete(fileCtx.PartialPath); } catch { }
                            ItemProgressUpdated?.Invoke(
                                fileCtx.UiItemId,
                                fileCtx.CurrentOffset,
                                TransferItemStatus.Failed,
                                "SHA-256 mismatch!",
                                null);
                            Log($"SHA-256 verification failed for {fileCtx.SanitizedPath}!", isError: true);
                            await conn.SendFrameAsync(
                                new FileAckPayload(endPayload.FileIndex, FileAckStatus.HashMismatch).ToFrame(), ct)
                                .ConfigureAwait(false);
                            activeRx.DisposeCurrentFile();
                            break;
                        }

                        try
                        {
                            string finalPath = TransferStorage.FinalizeReceivedFile(
                                _destinationFolder,
                                fileCtx.PartialPath,
                                fileCtx.SanitizedPath,
                                fileCtx.Offer.ModifiedUnixMs);

                            activeRx.BatchCompletedBytes += fileCtx.Offer.FileSize;
                            ItemProgressUpdated?.Invoke(
                                fileCtx.UiItemId,
                                fileCtx.Offer.FileSize,
                                TransferItemStatus.Completed,
                                "SHA-256 Verified",
                                finalPath);
                            Log($"Received & verified {fileCtx.SanitizedPath} ({FormatHelpers.FormatBytes(fileCtx.Offer.FileSize)})");

                            await conn.SendFrameAsync(
                                new FileAckPayload(endPayload.FileIndex, FileAckStatus.Ok).ToFrame(), ct)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            ItemProgressUpdated?.Invoke(
                                fileCtx.UiItemId,
                                fileCtx.CurrentOffset,
                                TransferItemStatus.Failed,
                                $"I/O error: {ex.Message}",
                                null);
                            Log($"I/O error finalizing {fileCtx.SanitizedPath}: {ex.Message}", isError: true);
                            await conn.SendFrameAsync(
                                new FileAckPayload(endPayload.FileIndex, FileAckStatus.IoError).ToFrame(), ct)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            activeRx.DisposeCurrentFile();
                        }
                        break;
                    }

                    case FrameType.BatchEnd:
                    {
                        var batchEnd = BatchEndPayload.Decode(frame.Payload);
                        if (activeRx is not null)
                        {
                            activeRx.DisposeCurrentFile();
                            double avgSpeed = activeRx.SessionWireBytes / Math.Max(0.001, activeRx.BatchStopwatch.Elapsed.TotalSeconds);
                            Log(batchEnd.Status == BatchEndStatus.Completed
                                ? $"Incoming batch finished ({activeRx.Batch.FileCount} item(s), avg {FormatHelpers.FormatSpeedMBps(avgSpeed)})"
                                : "Incoming batch ended as cancelled.");
                            activeRx = null;
                        }
                        _isReceivingBatch = false;
                        OverallStatsUpdated?.Invoke(new OverallTransferStats(false, TransferDirection.Receive, 0, 0, 0, null, string.Empty));
                        TryStartSendingQueue();
                        break;
                    }
                }
            }
        }
        finally
        {
            activeRx?.DisposeCurrentFile();
            _isReceivingBatch = false;
        }
    }

    private void Log(string message, bool isError = false)
        => LogEmitted?.Invoke(message, isError);

    public void Dispose()
    {
        try { _lifecycleCts?.Cancel(); } catch { }
        TeardownSession("Application shutting down");
        _usbmuxd.Dispose();
        _transferCancelCts?.Dispose();
        _sessionCts?.Dispose();
        _lifecycleCts?.Dispose();
    }

    private sealed class IncomingBatchState
    {
        public BatchStartPayload Batch { get; }
        public Stopwatch BatchStopwatch { get; } = Stopwatch.StartNew();
        public Stopwatch UiStopwatch { get; } = Stopwatch.StartNew();
        public Stopwatch WindowStopwatch { get; } = Stopwatch.StartNew();
        public ulong BatchCompletedBytes { get; set; }
        public ulong SessionWireBytes { get; set; }
        public ulong WindowBytes { get; set; }
        public double SmoothedSpeed { get; set; }
        public IncomingFileState? CurrentFile { get; set; }

        public IncomingBatchState(BatchStartPayload batch) => Batch = batch;

        public void DisposeCurrentFile()
        {
            CurrentFile?.Dispose();
            CurrentFile = null;
        }
    }

    private sealed class IncomingFileState : IDisposable
    {
        public FileOfferPayload Offer { get; }
        public Guid UiItemId { get; }
        public string SanitizedPath { get; }
        public string PartialPath { get; }
        public ulong ResumeOffset { get; }
        public IncrementalHash Hasher { get; }
        public ulong CurrentOffset { get; set; }
        public FileStream? Stream { get; set; }

        public IncomingFileState(
            FileOfferPayload offer,
            Guid uiItemId,
            string sanitizedPath,
            string partialPath,
            ulong resumeOffset,
            IncrementalHash hasher)
        {
            Offer = offer;
            UiItemId = uiItemId;
            SanitizedPath = sanitizedPath;
            PartialPath = partialPath;
            ResumeOffset = resumeOffset;
            Hasher = hasher;
        }

        public void Dispose()
        {
            try { Stream?.Dispose(); } catch { }
            Stream = null;
            try { Hasher.Dispose(); } catch { }
        }
    }
}