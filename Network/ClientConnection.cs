using System.Net;
using System.Net.WebSockets;

namespace AtlasRoguesServer.Network;

public sealed class ClientConnection : IDisposable
{
    private readonly WebSocket _webSocket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public int ConnectionId { get; }
    public string RemoteAddress { get; }
    public string LocalAddress { get; }
    public string? ForwardedForAddress { get; }
    public string RequestPath { get; }

    public long AccountId { get; set; }
    public long SessionToken { get; set; }
    public string ProcessCode { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string LanguageCode { get; set; } = "en";
    public bool IsRegistered { get; set; }
    public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;

    public void TouchActivity() => LastActivityUtc = DateTime.UtcNow;

    public ClientConnection(
        int connectionId,
        WebSocket webSocket,
        EndPoint? remoteEndPoint,
        EndPoint? localEndPoint,
        string requestPath,
        string? forwardedForAddress)
    {
        ConnectionId = connectionId;
        _webSocket = webSocket;
        RemoteAddress = remoteEndPoint?.ToString() ?? "unknown";
        LocalAddress = localEndPoint?.ToString() ?? "127.0.0.1";
        RequestPath = requestPath;
        ForwardedForAddress = forwardedForAddress;
    }

    public string ResolveAdvertisedHost(string configuredAddress)
    {
        // If user explicitly configured a non-loopback IP/hostname, honor it.
        if (!string.IsNullOrWhiteSpace(configuredAddress)
            && !configuredAddress.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            && !configuredAddress.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            && !configuredAddress.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return configuredAddress;
        }

        string remoteIp = StripPort(RemoteAddress);
        if (remoteIp is "127.0.0.1" or "::1" or "::ffff:127.0.0.1")
        {
            return "127.0.0.1";
        }

        // Remote LAN player: advertise the local interface IP they connected to!
        string localIp = StripPort(LocalAddress);
        if (localIp.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase))
        {
            localIp = localIp[7..];
        }
        return string.IsNullOrWhiteSpace(localIp) || localIp == "0.0.0.0" ? "127.0.0.1" : localIp;
    }

    private static string StripPort(string endpoint)
    {
        int lastColon = endpoint.LastIndexOf(':');
        return lastColon > 0 ? endpoint[..lastColon].Trim('[', ']') : endpoint;
    }

    public bool IsOpen => _webSocket.State == WebSocketState.Open;

    public async Task SendRawAsync(byte[] payload, CancellationToken cancellationToken = default)
    {
        if (!IsOpen)
        {
            return;
        }

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsOpen)
            {
                await _webSocket.SendAsync(
                    new ArraySegment<byte>(payload),
                    WebSocketMessageType.Binary,
                    endOfMessage: true,
                    cancellationToken).ConfigureAwait(false);
                TouchActivity();
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public Task SendMessageAsync(
        InsightMessageType messageType,
        int callbackId,
        Action<MirrorBinaryWriter> writePayload,
        CancellationToken cancellationToken = default)
    {
        byte[] frame = InsightFrame.BuildServerMessage(messageType, callbackId, writePayload);
        return SendRawAsync(frame, cancellationToken);
    }

    public Task SendMonitorMessageAsync(
        MonitorMessageType messageType,
        int callbackId,
        Action<MirrorBinaryWriter> writePayload,
        CancellationToken cancellationToken = default)
    {
        using var writer = new MirrorBinaryWriter();
        writer.Write((short)messageType);
        writer.Write(callbackId);
        writePayload(writer);
        return SendRawAsync(writer.ToArray(), cancellationToken);
    }

    public async Task CloseAsync(string reason = "Server closing")
    {
        try
        {
            if (_webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore close handshake errors during teardown.
        }
    }

    public void Dispose()
    {
        _sendLock.Dispose();
        _webSocket.Dispose();
    }
}
