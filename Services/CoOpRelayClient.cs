using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using AtlasRoguesServer.Crypto;

namespace AtlasRoguesServer.Services;

public sealed class CoOpRelayClientOptions
{
    public required string ServerHost { get; init; }
    public int RelayPort { get; init; } = 6095;
    public bool UseTls { get; init; } = true;
    public long AccountId { get; init; }
    public required string UserName { get; init; }
    public string Password { get; init; } = string.Empty;
    public int LocalLobbyPort { get; init; } = 6090;
    public int LocalCombatPort { get; init; } = 7777;
    public bool AutoReconnect { get; init; } = true;
    public Action<RelayAuthResponse>? OnConnected { get; init; }
}

/// <summary>
/// Outbound Co-Op Host Relay client. Runs on the Host PC (zero port forwarding required!)
/// and tunnels incoming Guest Lobby (default 6090) and Combat (default 7777) TCP streams from
/// AtlasRoguesServer directly to the local AtlasRogues.exe process on 127.0.0.1.
/// </summary>
public sealed class CoOpRelayClient
{
    private readonly CoOpRelayClientOptions _options;

    public CoOpRelayClient(CoOpRelayClientOptions options)
    {
        _options = options;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunSingleSessionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[RelayClient] Verbinding verbroken/mislukt: {ex.Message}");
            }

            if (!_options.AutoReconnect || ct.IsCancellationRequested)
            {
                break;
            }

            Console.WriteLine("[RelayClient] Opnieuw verbinden over 3 seconden...");
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunSingleSessionAsync(CancellationToken ct)
    {
        Console.WriteLine($"[RelayClient] Verbinden met {_options.ServerHost}:{_options.RelayPort} (TLS={_options.UseTls})...");

        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(_options.ServerHost, _options.RelayPort, ct).ConfigureAwait(false);

        Stream stream = tcp.GetStream();
        SslStream? sslStream = null;
        if (_options.UseTls)
        {
            sslStream = new SslStream(
                stream,
                leaveInnerStreamOpen: false,
                (_, cert, _, _) => cert is not null && cert.Subject.Contains(CertificateHelper.ExpectedClientHostname, StringComparison.OrdinalIgnoreCase));

            await sslStream.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = CertificateHelper.ExpectedClientHostname,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                },
                ct).ConfigureAwait(false);
            stream = sslStream;
        }

        await using (sslStream)
        using (var writeLock = new SemaphoreSlim(1, 1))
        {
            var authReq = new RelayAuthRequest
            {
                AccountId = _options.AccountId,
                UserName = _options.UserName,
                Password = _options.Password,
                LocalLobbyPort = _options.LocalLobbyPort,
                LocalCombatPort = _options.LocalCombatPort
            };

            await CoOpRelayProtocol.WriteFrameAsync(
                stream,
                writeLock,
                RelayFrameType.AuthRequest,
                0,
                CoOpRelayProtocol.SerializeJson(authReq),
                ct).ConfigureAwait(false);

            RelayFrame? respFrame = await CoOpRelayProtocol.ReadFrameAsync(stream, ct).ConfigureAwait(false);
            if (respFrame is null || respFrame.Value.Type != RelayFrameType.AuthResponse)
            {
                throw new InvalidOperationException("Server closed connection before relay authentication response.");
            }

            RelayAuthResponse? authResp = CoOpRelayProtocol.DeserializeJson<RelayAuthResponse>(respFrame.Value.Payload);
            if (authResp is null || !authResp.Ok)
            {
                throw new InvalidOperationException($"Relay authentication failed: {authResp?.Error ?? "unknown error"}");
            }

            Console.WriteLine($"[RelayClient] VERBONDEN als '{authResp.Handle}' (AccountId={authResp.AccountId})!");
            Console.WriteLine($"[RelayClient]   Publieke Lobby Relay  : {_options.ServerHost}:{authResp.PublicLobbyPort}  -> 127.0.0.1:{_options.LocalLobbyPort} (auto-updates op in-game poort)");
            Console.WriteLine($"[RelayClient]   Publieke Combat Relay : {_options.ServerHost}:{authResp.PublicCombatPort} -> 127.0.0.1:{_options.LocalCombatPort} (auto-updates op in-game poort)");
            Console.WriteLine("[RelayClient] Klaar! Host nu gewoon een Co-Op run in Atlas Rogues — geen port forwarding nodig.");

            _options.OnConnected?.Invoke(authResp);

            var localStreams = new ConcurrentDictionary<int, LocalTargetStream>();
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            Task pingTask = Task.Run(async () =>
            {
                try
                {
                    while (!sessionCts.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(15), sessionCts.Token).ConfigureAwait(false);
                        await CoOpRelayProtocol.WriteFrameAsync(
                            stream,
                            writeLock,
                            RelayFrameType.Ping,
                            0,
                            ReadOnlyMemory<byte>.Empty,
                            sessionCts.Token).ConfigureAwait(false);
                    }
                }
                catch { }
            }, sessionCts.Token);

            try
            {
                while (!sessionCts.IsCancellationRequested)
                {
                    RelayFrame? frameOpt = await CoOpRelayProtocol.ReadFrameAsync(stream, sessionCts.Token).ConfigureAwait(false);
                    if (frameOpt is null)
                    {
                        break;
                    }

                    RelayFrame frame = frameOpt.Value;
                    switch (frame.Type)
                    {
                        case RelayFrameType.OpenStream:
                        {
                            (RelayChannel channel, ushort requestedPort) = CoOpRelayProtocol.ParseOpenStreamPayload(frame.Payload);
                            int targetPort = requestedPort > 0
                                ? requestedPort
                                : (channel == RelayChannel.CoOpLobby ? _options.LocalLobbyPort : _options.LocalCombatPort);
                            _ = Task.Run(() => OpenLocalStreamAsync(frame.StreamId, channel, targetPort, stream, writeLock, localStreams, sessionCts.Token), sessionCts.Token);
                            break;
                        }

                        case RelayFrameType.Data:
                            if (localStreams.TryGetValue(frame.StreamId, out LocalTargetStream? target))
                            {
                                try
                                {
                                    await target.WriteAsync(frame.Payload, sessionCts.Token).ConfigureAwait(false);
                                }
                                catch
                                {
                                    CloseLocalStream(frame.StreamId, localStreams);
                                }
                            }
                            break;

                        case RelayFrameType.CloseStream:
                            CloseLocalStream(frame.StreamId, localStreams);
                            break;

                        case RelayFrameType.Pong:
                            break;
                    }
                }
            }
            finally
            {
                await sessionCts.CancelAsync().ConfigureAwait(false);
                foreach (int id in localStreams.Keys.ToArray())
                {
                    CloseLocalStream(id, localStreams);
                }
                try { await pingTask.ConfigureAwait(false); } catch { }
            }
        }
    }

    private static async Task OpenLocalStreamAsync(
        int streamId,
        RelayChannel channel,
        int targetPort,
        Stream controlStream,
        SemaphoreSlim controlWriteLock,
        ConcurrentDictionary<int, LocalTargetStream> localStreams,
        CancellationToken ct)
    {
        TcpClient? localTcp = null;
        LocalTargetStream? entry = null;
        try
        {
            localTcp = new TcpClient { NoDelay = true };
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            await localTcp.ConnectAsync("127.0.0.1", targetPort, connectTimeout.Token).ConfigureAwait(false);

            entry = new LocalTargetStream(localTcp);
            localStreams[streamId] = entry;

            await CoOpRelayProtocol.WriteFrameAsync(
                controlStream,
                controlWriteLock,
                RelayFrameType.StreamOpened,
                streamId,
                ReadOnlyMemory<byte>.Empty,
                ct).ConfigureAwait(false);

            Console.WriteLine($"[RelayClient] Gast-stream #{streamId} ({channel}) verbonden met 127.0.0.1:{targetPort}.");

            NetworkStream localNet = localTcp.GetStream();
            byte[] buf = new byte[CoOpRelayProtocol.ChunkSize];
            while (!ct.IsCancellationRequested)
            {
                int read = await localNet.ReadAsync(buf, ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                await CoOpRelayProtocol.WriteFrameAsync(
                    controlStream,
                    controlWriteLock,
                    RelayFrameType.Data,
                    streamId,
                    buf.AsMemory(0, read),
                    ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Console.WriteLine($"[RelayClient] Gast-stream #{streamId} ({channel} -> 127.0.0.1:{targetPort}) gestopt: {ex.Message}");
        }
        finally
        {
            localStreams.TryRemove(streamId, out _);
            entry?.Dispose();
            if (entry is null)
            {
                localTcp?.Dispose();
            }

            try
            {
                if (!ct.IsCancellationRequested)
                {
                    await CoOpRelayProtocol.WriteFrameAsync(
                        controlStream,
                        controlWriteLock,
                        RelayFrameType.CloseStream,
                        streamId,
                        ReadOnlyMemory<byte>.Empty,
                        CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch { }
        }
    }

    private static void CloseLocalStream(int streamId, ConcurrentDictionary<int, LocalTargetStream> localStreams)
    {
        if (localStreams.TryRemove(streamId, out LocalTargetStream? target))
        {
            target.Dispose();
        }
    }

    private sealed class LocalTargetStream : IDisposable
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private int _disposed;

        public LocalTargetStream(TcpClient client)
        {
            _client = client;
            _stream = client.GetStream();
        }

        public async Task WriteAsync(byte[] data, CancellationToken ct)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    await _stream.WriteAsync(data, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _stream.Dispose(); } catch { }
            try { _client.Dispose(); } catch { }
            _writeLock.Dispose();
        }
    }
}
