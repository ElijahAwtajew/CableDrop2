using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace CableDrop.Usbmuxd;

public enum UsbmuxdServiceStatus
{
    Starting,
    Listening,
    ServiceUnavailable
}

public sealed record UsbmuxDevice(
    int DeviceId,
    string SerialNumber,
    int ProductId,
    string ConnectionType);

public sealed class UsbmuxdConnectResult
{
    public Socket? Socket { get; init; }
    public int ErrorNumber { get; init; }
    public bool ServiceUnavailable { get; init; }
    public string? ErrorMessage { get; init; }

    public bool IsSuccess => Socket is not null && ErrorNumber == 0;
}

/// <summary>
/// Pure C# Apple usbmuxd v1 XML plist client communicating over TCP 127.0.0.1:27015.
/// Header format: 16-byte little-endian (uint32 length, uint32 version=1, uint32 message=8, uint32 tag).
/// </summary>
public sealed class UsbmuxdClient : IDisposable
{
    public const string Host = "127.0.0.1";
    public const int Port = 27015;
    private const uint ProtocolVersionPlist = 1;
    private const uint MessageTypePlist = 8;
    private const int HeaderSize = 16;

    private readonly ConcurrentDictionary<int, UsbmuxDevice> _usbDevices = new();
    private CancellationTokenSource? _watcherCts;
    private Task? _watcherTask;
    private uint _tagCounter;

    public event Action<UsbmuxdServiceStatus, string>? ServiceStatusChanged;
    public event Action<UsbmuxDevice>? DeviceAttached;
    public event Action<int>? DeviceDetached;

    public IReadOnlyCollection<UsbmuxDevice> AttachedUsbDevices => _usbDevices.Values.ToArray();

    public void StartListening()
    {
        StopListening();
        _watcherCts = new CancellationTokenSource();
        _watcherTask = Task.Run(() => RunListenLoopAsync(_watcherCts.Token));
    }

    public void StopListening()
    {
        try { _watcherCts?.Cancel(); } catch { }
        _watcherCts?.Dispose();
        _watcherCts = null;
        _usbDevices.Clear();
    }

    /// <summary>
    /// Opens a raw TCP-over-USB tunnel to the specified iPhone port via usbmuxd Connect.
    /// The target port (e.g. 23456) is byte-swapped to big-endian 16-bit network byte order.
    /// </summary>
    public async Task<UsbmuxdConnectResult> ConnectAsync(int deviceId, ushort devicePort, CancellationToken ct)
    {
        Socket? socket = null;
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };

            await socket.ConnectAsync(IPAddress.Loopback, Port, ct).ConfigureAwait(false);
            using var stream = new NetworkStream(socket, ownsSocket: false);

            // usbmuxd requires PortNumber byte-swapped to big-endian 16-bit integer.
            ushort networkOrderPort = BinaryPrimitives.ReverseEndianness(devicePort);
            uint tag = NextTag();

            var request = new Dictionary<string, object>
            {
                ["MessageType"] = "Connect",
                ["DeviceID"] = deviceId,
                ["PortNumber"] = (int)networkOrderPort,
                ["ClientVersionString"] = "CableDrop-1.0",
                ["ProgName"] = "CableDrop",
                ["kLibUSBMuxVersion"] = 3
            };

            await SendPlistPacketAsync(stream, tag, request, ct).ConfigureAwait(false);
            var (_, response) = await ReadPlistPacketAsync(stream, ct).ConfigureAwait(false);

            string? msgType = PlistCodec.GetString(response, "MessageType");
            long resultNum = PlistCodec.GetLong(response, "Number") ?? -1;

            if (string.Equals(msgType, "Result", StringComparison.Ordinal) && resultNum == 0)
            {
                Socket connectedSocket = socket;
                socket = null; // Ownership transferred to caller.
                return new UsbmuxdConnectResult
                {
                    Socket = connectedSocket,
                    ErrorNumber = 0
                };
            }

            string errDesc = resultNum switch
            {
                2 => "USB device is no longer connected.",
                3 => "iPhone refused connection on port 23456 (ensure CableDrop is open on your iPhone).",
                _ => $"usbmuxd Connect failed with Result Number {resultNum}."
            };

            return new UsbmuxdConnectResult
            {
                ErrorNumber = (int)resultNum,
                ErrorMessage = errDesc
            };
        }
        catch (SocketException ex)
        {
            return new UsbmuxdConnectResult
            {
                ErrorNumber = -1,
                ServiceUnavailable = true,
                ErrorMessage = $"Cannot reach Apple Mobile Device Service on 127.0.0.1:27015 ({ex.SocketErrorCode})."
            };
        }
        finally
        {
            socket?.Dispose();
        }
    }

    private async Task RunListenLoopAsync(CancellationToken ct)
    {
        ServiceStatusChanged?.Invoke(UsbmuxdServiceStatus.Starting, "Connecting to Apple Mobile Device Service (127.0.0.1:27015)...");

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                await socket.ConnectAsync(IPAddress.Loopback, Port, ct).ConfigureAwait(false);
                using var stream = new NetworkStream(socket, ownsSocket: false);

                uint tag = NextTag();
                var listenReq = new Dictionary<string, object>
                {
                    ["MessageType"] = "Listen",
                    ["ClientVersionString"] = "CableDrop-1.0",
                    ["ProgName"] = "CableDrop",
                    ["kLibUSBMuxVersion"] = 3
                };

                await SendPlistPacketAsync(stream, tag, listenReq, ct).ConfigureAwait(false);
                var (_, ack) = await ReadPlistPacketAsync(stream, ct).ConfigureAwait(false);

                long ackNumber = PlistCodec.GetLong(ack, "Number") ?? -1;
                if (ackNumber != 0)
                {
                    throw new InvalidOperationException($"usbmuxd Listen rejected with Number {ackNumber}.");
                }

                ServiceStatusChanged?.Invoke(UsbmuxdServiceStatus.Listening, "Listening for USB iPhones via Apple Mobile Device Service.");

                while (!ct.IsCancellationRequested)
                {
                    var (_, evt) = await ReadPlistPacketAsync(stream, ct).ConfigureAwait(false);
                    HandleListenEvent(evt);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException)
            {
                ClearTrackedDevices();
                ServiceStatusChanged?.Invoke(
                    UsbmuxdServiceStatus.ServiceUnavailable,
                    "Apple Mobile Device Service (usbmuxd) is not running on 127.0.0.1:27015. Install/open Apple Devices (Microsoft Store) or iTunes and ensure 'Apple Mobile Device Service' is started.");
            }
            catch (Exception ex)
            {
                ClearTrackedDevices();
                ServiceStatusChanged?.Invoke(
                    UsbmuxdServiceStatus.ServiceUnavailable,
                    $"Lost connection to usbmuxd: {ex.Message}");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void HandleListenEvent(Dictionary<string, object?> evt)
    {
        string? messageType = PlistCodec.GetString(evt, "MessageType");
        if (string.Equals(messageType, "Attached", StringComparison.Ordinal))
        {
            var props = PlistCodec.GetDict(evt, "Properties");
            string connectionType = props is not null
                ? (PlistCodec.GetString(props, "ConnectionType") ?? string.Empty)
                : string.Empty;

            // Strictly USB only — ignore Wi-Fi / Network muxed devices.
            if (!string.Equals(connectionType, "USB", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            int deviceId = (int)(PlistCodec.GetLong(evt, "DeviceID")
                ?? (props is not null ? PlistCodec.GetLong(props, "DeviceID") : null)
                ?? 0);
            if (deviceId <= 0)
            {
                return;
            }

            string serial = props is not null
                ? (PlistCodec.GetString(props, "SerialNumber") ?? $"USB-{deviceId}")
                : $"USB-{deviceId}";
            int productId = (int)(props is not null ? (PlistCodec.GetLong(props, "ProductID") ?? 0) : 0);

            var device = new UsbmuxDevice(deviceId, serial, productId, connectionType);
            _usbDevices[deviceId] = device;
            DeviceAttached?.Invoke(device);
        }
        else if (string.Equals(messageType, "Detached", StringComparison.Ordinal))
        {
            int deviceId = (int)(PlistCodec.GetLong(evt, "DeviceID") ?? 0);
            if (deviceId > 0 && _usbDevices.TryRemove(deviceId, out _))
            {
                DeviceDetached?.Invoke(deviceId);
            }
        }
    }

    private void ClearTrackedDevices()
    {
        var ids = _usbDevices.Keys.ToArray();
        _usbDevices.Clear();
        foreach (int id in ids)
        {
            DeviceDetached?.Invoke(id);
        }
    }

    private uint NextTag() => Interlocked.Increment(ref _tagCounter);

    private static async Task SendPlistPacketAsync(
        NetworkStream stream,
        uint tag,
        IReadOnlyDictionary<string, object> payloadDict,
        CancellationToken ct)
    {
        byte[] payload = PlistCodec.EncodeDictionary(payloadDict);
        uint totalLength = checked((uint)(HeaderSize + payload.Length));

        byte[] header = new byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), totalLength);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), ProtocolVersionPlist);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), MessageTypePlist);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), tag);

        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
    }

    private static async Task<(uint Tag, Dictionary<string, object?> Dict)> ReadPlistPacketAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        byte[] header = new byte[HeaderSize];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);

        uint totalLength = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4));
        uint message = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
        uint tag = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4));

        if (totalLength < HeaderSize || totalLength > 8 * 1024 * 1024)
        {
            throw new InvalidDataException($"Invalid usbmuxd packet length: {totalLength}");
        }

        if (version != ProtocolVersionPlist || message != MessageTypePlist)
        {
            throw new InvalidDataException($"Unexpected usbmuxd header version={version}, message={message}.");
        }

        int payloadLength = (int)(totalLength - HeaderSize);
        byte[] payload = new byte[payloadLength];
        if (payloadLength > 0)
        {
            await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        }

        var dict = PlistCodec.DecodeDictionary(payload);
        return (tag, dict);
    }

    public void Dispose()
    {
        StopListening();
    }
}