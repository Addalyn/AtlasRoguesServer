using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace AtlasRoguesServer.Network;

/// <summary>
/// Standalone RFC 6455 WebSocket/WSS server compatible with Atlas Rogues' Mirror.Websocket (Ninja.WebSockets) client.
/// Uses TcpListener + SslStream (TLS 1.2/1.3) + WebSocket.CreateFromStream with subprotocol "binary".
/// </summary>
public sealed class WebSocketServerHost : IAsyncDisposable
{
    private const string WebSocketMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxMessageBytes = 1024 * 1024;

    private readonly string _serviceName;
    private readonly IPAddress _bindAddress;
    private readonly int _port;
    private readonly X509Certificate2? _certificate;
    private readonly Func<ClientConnection, InsightMessageType, int, MirrorBinaryReader, CancellationToken, Task> _onMessage;
    private readonly Func<ClientConnection, Task>? _onDisconnected;

    private readonly ConcurrentDictionary<int, ClientConnection> _connections = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoopTask;
    private int _nextConnectionId;

    public int Port => _port;
    public int ActiveConnectionCount => _connections.Count;
    public IEnumerable<ClientConnection> ActiveConnections => _connections.Values;

    public WebSocketServerHost(
        string serviceName,
        IPAddress bindAddress,
        int port,
        X509Certificate2? certificate,
        Func<ClientConnection, InsightMessageType, int, MirrorBinaryReader, CancellationToken, Task> onMessage,
        Func<ClientConnection, Task>? onDisconnected = null)
    {
        _serviceName = serviceName;
        _bindAddress = bindAddress;
        _port = port;
        _certificate = certificate;
        _onMessage = onMessage;
        _onDisconnected = onDisconnected;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(_bindAddress, _port);
        _listener.Server.NoDelay = true;
        _listener.Start();

        string scheme = _certificate is not null ? "wss" : "ws";
        Console.WriteLine($"[{_serviceName}] Luistert op {scheme}://{_bindAddress}:{_port}/{_serviceName}");

        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                TcpClient tcpClient = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                ConfigureTcpKeepAlive(tcpClient);
                _ = Task.Run(() => HandleTcpClientAsync(tcpClient, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{_serviceName}] Accept-fout: {ex.Message}");
            }
        }
    }

    private async Task HandleTcpClientAsync(TcpClient tcpClient, CancellationToken ct)
    {
        int connId = Interlocked.Increment(ref _nextConnectionId);
        ClientConnection? connection = null;

        try
        {
            using (tcpClient)
            {
                Stream stream = tcpClient.GetStream();

                if (_certificate is not null)
                {
                    var sslStream = new SslStream(stream, leaveInnerStreamOpen: false);
                    await sslStream.AuthenticateAsServerAsync(
                        new SslServerAuthenticationOptions
                        {
                            ServerCertificate = _certificate,
                            ClientCertificateRequired = false,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                        },
                        ct).ConfigureAwait(false);
                    stream = sslStream;
                }

                string rawHeader = await ReadHttpHeaderAsync(stream, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(rawHeader))
                {
                    return;
                }

                if (!TryParseWebSocketUpgrade(rawHeader, out string requestPath, out string wsKey, out string? requestedProtocol, out string? forwardedFor))
                {
                    byte[] badRequest = Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(badRequest, ct).ConfigureAwait(false);
                    return;
                }

                string? negotiatedProtocol = null;
                if (!string.IsNullOrWhiteSpace(requestedProtocol))
                {
                    // Atlas Rogues / Mirror.Websocket always requests Sec-WebSocket-Protocol: binary
                    string[] protocols = requestedProtocol.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    negotiatedProtocol = protocols.FirstOrDefault(p => p.Equals("binary", StringComparison.OrdinalIgnoreCase)) ?? protocols.FirstOrDefault();
                }

                string acceptKey = ComputeWebSocketAcceptKey(wsKey);
                var responseBuilder = new StringBuilder();
                responseBuilder.Append("HTTP/1.1 101 Switching Protocols\r\n");
                responseBuilder.Append("Upgrade: websocket\r\n");
                responseBuilder.Append("Connection: Upgrade\r\n");
                responseBuilder.Append($"Sec-WebSocket-Accept: {acceptKey}\r\n");
                if (!string.IsNullOrEmpty(negotiatedProtocol))
                {
                    responseBuilder.Append($"Sec-WebSocket-Protocol: {negotiatedProtocol}\r\n");
                }
                responseBuilder.Append("\r\n");

                byte[] responseBytes = Encoding.ASCII.GetBytes(responseBuilder.ToString());
                await stream.WriteAsync(responseBytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);

                using WebSocket webSocket = WebSocket.CreateFromStream(
                    stream,
                    isServer: true,
                    subProtocol: negotiatedProtocol,
                    keepAliveInterval: Timeout.InfiniteTimeSpan);

                connection = new ClientConnection(connId, webSocket, tcpClient.Client.RemoteEndPoint, tcpClient.Client.LocalEndPoint, requestPath, forwardedFor);
                _connections[connId] = connection;

                Console.WriteLine($"[{_serviceName}] Client #{connId} verbonden vanaf {connection.RemoteAddress} ({requestPath})");

                await ReceiveLoopAsync(connection, webSocket, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (AuthenticationException ex)
        {
            Console.WriteLine($"[{_serviceName}] TLS handshake fout voor client #{connId}: {ex.Message}");
        }
        catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
        {
            // Expected when client drops the TCP socket immediately (e.g. after Directory redirect).
        }
        catch (IOException ex)
        {
            Console.WriteLine($"[{_serviceName}] Verbinding #{connId} gesloten ({ex.Message})");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[{_serviceName}] Fout bij client #{connId}: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (connection is not null)
            {
                _connections.TryRemove(connId, out _);
                Console.WriteLine($"[{_serviceName}] Client #{connId} ({connection.Handle}) verbroken.");
                if (_onDisconnected is not null)
                {
                    try
                    {
                        await _onDisconnected(connection).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[{_serviceName}] Disconnect-handler fout: {ex.Message}");
                    }
                }
                connection.Dispose();
            }
        }
    }

    private async Task ReceiveLoopAsync(ClientConnection connection, WebSocket webSocket, CancellationToken ct)
    {
        byte[] buffer = new byte[64 * 1024];
        using var messageBuffer = new MemoryStream();

        while (!ct.IsCancellationRequested && webSocket.State == WebSocketState.Open)
        {
            WebSocketReceiveResult result = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);

            if (result.MessageType == WebSocketMessageType.Close)
            {
                await connection.CloseAsync("Client closed").ConfigureAwait(false);
                break;
            }

            if (result.Count > 0)
            {
                if (messageBuffer.Length + result.Count > MaxMessageBytes)
                {
                    await webSocket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message too large", CancellationToken.None).ConfigureAwait(false);
                    break;
                }
                messageBuffer.Write(buffer, 0, result.Count);
            }

            if (!result.EndOfMessage)
            {
                continue;
            }

            byte[] frameBytes = messageBuffer.ToArray();
            messageBuffer.SetLength(0);

            if (frameBytes.Length < 6)
            {
                Console.WriteLine($"[{_serviceName}] Client #{connection.ConnectionId}: te kort frame ({frameBytes.Length} bytes) genegeerd.");
                continue;
            }

            connection.TouchActivity();

            using var reader = new MirrorBinaryReader(frameBytes);
            InsightMessageType msgType = (InsightMessageType)reader.ReadInt16();
            int callbackId = reader.ReadInt32();

            try
            {
                await _onMessage(connection, msgType, callbackId, reader, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{_serviceName}] Fout bij verwerken van {msgType} ({(short)msgType}) van client #{connection.ConnectionId}: {ex.Message}");
            }
        }
    }

    private static async Task<string> ReadHttpHeaderAsync(Stream stream, CancellationToken ct)
    {
        byte[] buffer = new byte[MaxHeaderBytes];
        int totalRead = 0;

        while (totalRead < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return string.Empty;
            }

            totalRead += read;
            if (totalRead >= 4)
            {
                string current = Encoding.ASCII.GetString(buffer, 0, totalRead);
                int headerEnd = current.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (headerEnd >= 0)
                {
                    return current[..(headerEnd + 4)];
                }
            }
        }

        throw new InvalidOperationException("HTTP WebSocket upgrade header exceeded maximum length.");
    }

    private static bool TryParseWebSocketUpgrade(
        string rawHeader,
        out string requestPath,
        out string wsKey,
        out string? protocol,
        out string? forwardedFor)
    {
        requestPath = "/";
        wsKey = string.Empty;
        protocol = null;
        forwardedFor = null;

        string[] lines = rawHeader.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return false;
        }

        string[] requestParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestParts.Length >= 2 && requestParts[0].Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            requestPath = requestParts[1];
        }
        else
        {
            return false;
        }

        bool hasUpgrade = false;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            string name = lines[i][..colon].Trim();
            string value = lines[i][(colon + 1)..].Trim();

            if (name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase) && value.Equals("websocket", StringComparison.OrdinalIgnoreCase))
            {
                hasUpgrade = true;
            }
            else if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
            {
                wsKey = value;
            }
            else if (name.Equals("Sec-WebSocket-Protocol", StringComparison.OrdinalIgnoreCase))
            {
                protocol = value;
            }
            else if (name.Equals("X-Forwarded-For", StringComparison.OrdinalIgnoreCase))
            {
                forwardedFor = value;
            }
        }

        return hasUpgrade && !string.IsNullOrEmpty(wsKey);
    }

    private static void ConfigureTcpKeepAlive(TcpClient tcpClient)
    {
        tcpClient.NoDelay = true;
        Socket socket = tcpClient.Client;
        try
        {
            // OS-level Layer-4 TCP Keep-Alive keeps NAT/CGNAT/firewall mappings alive during long boss fights
            // (client only heartbeats every 20 min) WITHOUT sending RFC 6455 WebSocket Ping frames (which Ninja.WebSockets drops),
            // and detects half-open/dead sockets in ~24s instead of ~2 hours to prevent zombie "already logged in" lockouts.
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 3);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch
        {
            // Some restricted environments reject fine-grained TCP keepalive tuning; ignore if unsupported.
        }
    }

    private static string ComputeWebSocketAcceptKey(string secWebSocketKey)
    {
        byte[] hash = SHA1.HashData(Encoding.ASCII.GetBytes(secWebSocketKey + WebSocketMagicGuid));
        return Convert.ToBase64String(hash);
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        _listener?.Stop();

        foreach (ClientConnection conn in _connections.Values)
        {
            await conn.CloseAsync("Server shutdown").ConfigureAwait(false);
        }

        if (_acceptLoopTask is not null)
        {
            try
            {
                await _acceptLoopTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore shutdown exceptions.
            }
        }

        _cts?.Dispose();
    }
}
