using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using AtlasRoguesServer.Config;
using AtlasRoguesServer.Models;
using AtlasRoguesServer.Persistence;

namespace AtlasRoguesServer.Services;

/// <summary>
/// Built-in zero-dependency TCP reverse-tunnel relay for Co-Op hosts behind NAT/CGNAT/firewalls.
/// Hosts connect outbound to CoOpRelayPort (default 6095); the server allocates a public Lobby port
/// and Combat port from [CoOpRelayRangeStart..CoOpRelayRangeEnd] and forwards Guest TCP connections
/// back to the Host's local AtlasRogues.exe (default 6090 for Co-Op Lobby, 7777 for Tactical Combat).
/// </summary>
public sealed class CoOpRelayServer : IAsyncDisposable
{
    private readonly ServerConfig _config;
    private readonly X509Certificate2? _certificate;
    private readonly ProfileStore _profiles;
    private readonly ConcurrentDictionary<long, RelayHostTunnel> _tunnelsByAccountId = new();
    private readonly HashSet<int> _allocatedPorts = new();
    private readonly Lock _portLock = new();

    private TcpListener? _controlListener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    public int ControlPort => _config.CoOpRelayPort;
    public int ActiveTunnelCount => _tunnelsByAccountId.Count;
    public IReadOnlyCollection<RelayHostTunnel> ActiveTunnels => _tunnelsByAccountId.Values.ToArray();

    public CoOpRelayServer(ServerConfig config, X509Certificate2? certificate, ProfileStore profiles)
    {
        _config = config;
        _certificate = certificate;
        _profiles = profiles;
    }

    public void Start()
    {
        if (_config.CoOpRelayPort <= 0)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        IPAddress bindIp = IPAddress.Parse(_config.BindAddress);
        _controlListener = new TcpListener(bindIp, _config.CoOpRelayPort);
        _controlListener.Start();

        string tlsMode = _config.UseTls && _certificate is not null ? "TLS" : "TCP";
        Console.WriteLine($"[CoOpRelay] Relay control server luistert op {tlsMode}://{bindIp}:{_config.CoOpRelayPort} (publieke poortpool {_config.CoOpRelayRangeStart}-{_config.CoOpRelayRangeEnd})");
        _acceptTask = Task.Run(() => AcceptControlLoopAsync(_cts.Token));
    }

    public bool TryGetHostTunnel(long accountId, out RelayHostTunnel? tunnel)
    {
        if (accountId != 0 && _tunnelsByAccountId.TryGetValue(accountId, out tunnel) && tunnel.IsActive)
        {
            return true;
        }
        tunnel = null;
        return false;
    }

    public void UpdateTargetLobbyPort(long accountId, int port)
    {
        if (port is > 0 and <= 65535 && TryGetHostTunnel(accountId, out RelayHostTunnel? tunnel) && tunnel is not null)
        {
            tunnel.TargetLobbyPort = (ushort)port;
        }
    }

    public void UpdateTargetCombatPort(long accountId, int port)
    {
        if (port is > 0 and <= 65535 && TryGetHostTunnel(accountId, out RelayHostTunnel? tunnel) && tunnel is not null)
        {
            tunnel.TargetCombatPort = (ushort)port;
        }
    }

    private async Task AcceptControlLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _controlListener is not null)
        {
            try
            {
                TcpClient client = await _controlListener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                _ = Task.Run(() => HandleControlClientAsync(client, ct), ct);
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
                Console.WriteLine($"[CoOpRelay] Accept error: {ex.Message}");
            }
        }
    }

    private async Task HandleControlClientAsync(TcpClient tcpClient, CancellationToken ct)
    {
        RelayHostTunnel? tunnel = null;
        string remote = tcpClient.Client.RemoteEndPoint?.ToString() ?? "unknown";

        try
        {
            using (tcpClient)
            {
                Stream stream = tcpClient.GetStream();
                SslStream? sslStream = null;
                if (_config.UseTls && _certificate is not null)
                {
                    sslStream = new SslStream(stream, leaveInnerStreamOpen: false);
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

                await using (sslStream)
                using (var writeLock = new SemaphoreSlim(1, 1))
                {
                    // Expect AuthRequest within 10s
                    using var authTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    authTimeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

                    RelayFrame? firstFrame = await CoOpRelayProtocol.ReadFrameAsync(stream, authTimeoutCts.Token).ConfigureAwait(false);
                    if (firstFrame is null || firstFrame.Value.Type != RelayFrameType.AuthRequest)
                    {
                        return;
                    }

                    RelayAuthRequest? authReq = CoOpRelayProtocol.DeserializeJson<RelayAuthRequest>(firstFrame.Value.Payload);
                    if (authReq is null)
                    {
                        await SendAuthFailureAsync(stream, writeLock, "Invalid relay authentication request.", ct).ConfigureAwait(false);
                        return;
                    }

                    long accountId = AccountIdentity.ResolveAccountId(authReq.AccountId, authReq.UserName, null);
                    string handle = AccountIdentity.NormalizeHandle(null, authReq.UserName, accountId);
                    var authDto = new AuthInfoDto
                    {
                        Type = AuthType.RequestTicket,
                        AccountId = accountId,
                        UserName = authReq.UserName,
                        Password = authReq.Password,
                        Handle = handle,
                        TicketData = authReq.Password
                    };

                    if (!_profiles.TryAuthenticate(accountId, authReq.UserName, handle, "en", authDto, out PlayerProfile? profile, out string authErr) || profile is null)
                    {
                        Console.WriteLine($"[CoOpRelay] Auth geweigerd voor '{authReq.UserName}' vanaf {remote}: {authErr}");
                        await SendAuthFailureAsync(stream, writeLock, authErr, ct).ConfigureAwait(false);
                        return;
                    }

                    // Allocate 2 public TCP ports (Lobby + Combat)
                    if (!TryAllocatePortPair(out int publicLobbyPort, out int publicCombatPort, out TcpListener? lobbyListener, out TcpListener? combatListener)
                        || lobbyListener is null || combatListener is null)
                    {
                        Console.WriteLine($"[CoOpRelay] Geen vrije relay-poorten meer in bereik {_config.CoOpRelayRangeStart}-{_config.CoOpRelayRangeEnd}!");
                        await SendAuthFailureAsync(stream, writeLock, "No free relay ports available on server.", ct).ConfigureAwait(false);
                        return;
                    }

                    ushort targetLobbyPort = authReq.LocalLobbyPort is > 0 and <= 65535 ? (ushort)authReq.LocalLobbyPort : (ushort)6090;
                    ushort targetCombatPort = authReq.LocalCombatPort is > 0 and <= 65535 ? (ushort)authReq.LocalCombatPort : (ushort)7777;

                    tunnel = new RelayHostTunnel(
                        profile.AccountId,
                        profile.Handle,
                        remote,
                        stream,
                        writeLock,
                        publicLobbyPort,
                        publicCombatPort,
                        targetLobbyPort,
                        targetCombatPort,
                        lobbyListener,
                        combatListener,
                        ct);

                    // Replace any stale tunnel owned by the same account
                    if (_tunnelsByAccountId.TryGetValue(profile.AccountId, out RelayHostTunnel? previous))
                    {
                        Console.WriteLine($"[CoOpRelay] Vervang bestaande relay-tunnel voor '{profile.Handle}' (AccountId={profile.AccountId}).");
                        await previous.DisposeAsync().ConfigureAwait(false);
                    }
                    _tunnelsByAccountId[profile.AccountId] = tunnel;

                    var authResp = new RelayAuthResponse
                    {
                        Ok = true,
                        AccountId = profile.AccountId,
                        Handle = profile.Handle,
                        PublicLobbyPort = publicLobbyPort,
                        PublicCombatPort = publicCombatPort
                    };
                    await CoOpRelayProtocol.WriteFrameAsync(
                        stream,
                        writeLock,
                        RelayFrameType.AuthResponse,
                        0,
                        CoOpRelayProtocol.SerializeJson(authResp),
                        ct).ConfigureAwait(false);

                    Console.WriteLine($"[CoOpRelay] Tunnel ACTIEF voor '{profile.Handle}' (AccountId={profile.AccountId}, host={remote}) -> Lobby :{publicLobbyPort} (-> local:{targetLobbyPort}), Combat :{publicCombatPort} (-> local:{targetCombatPort})");

                    await tunnel.RunAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[CoOpRelay] Tunnel fout voor {tunnel?.Handle ?? remote}: {ex.Message}");
        }
        finally
        {
            if (tunnel is not null)
            {
                // Value-checked atomic removal so a stale disconnect never removes a newly reconnected tunnel!
                _tunnelsByAccountId.TryRemove(new KeyValuePair<long, RelayHostTunnel>(tunnel.AccountId, tunnel));
                await tunnel.DisposeAsync().ConfigureAwait(false);
                ReleasePort(tunnel.PublicLobbyPort);
                ReleasePort(tunnel.PublicCombatPort);
                Console.WriteLine($"[CoOpRelay] Tunnel gesloten voor '{tunnel.Handle}' (poorten :{tunnel.PublicLobbyPort}, :{tunnel.PublicCombatPort} vrijgegeven).");
            }
        }
    }

    private static Task SendAuthFailureAsync(Stream stream, SemaphoreSlim writeLock, string error, CancellationToken ct)
    {
        var resp = new RelayAuthResponse { Ok = false, Error = error };
        return CoOpRelayProtocol.WriteFrameAsync(
            stream,
            writeLock,
            RelayFrameType.AuthResponse,
            0,
            CoOpRelayProtocol.SerializeJson(resp),
            ct);
    }

    private bool TryAllocatePortPair(out int port1, out int port2, out TcpListener? listener1, out TcpListener? listener2)
    {
        port1 = 0;
        port2 = 0;
        listener1 = null;
        listener2 = null;

        IPAddress bindIp = IPAddress.Parse(_config.BindAddress);
        int start = Math.Max(1024, _config.CoOpRelayRangeStart);
        int end = Math.Min(65535, Math.Max(start, _config.CoOpRelayRangeEnd));

        lock (_portLock)
        {
            for (int p = start; p <= end; p++)
            {
                if (_allocatedPorts.Contains(p))
                {
                    continue;
                }

                TcpListener? candidate = TryBindListener(bindIp, p);
                if (candidate is null)
                {
                    continue;
                }

                if (listener1 is null)
                {
                    listener1 = candidate;
                    port1 = p;
                    _allocatedPorts.Add(p);
                }
                else
                {
                    listener2 = candidate;
                    port2 = p;
                    _allocatedPorts.Add(p);
                    return true;
                }
            }

            // Roll back partial allocation
            if (listener1 is not null)
            {
                try { listener1.Stop(); } catch { }
                _allocatedPorts.Remove(port1);
                listener1 = null;
                port1 = 0;
            }
            return false;
        }
    }

    private static TcpListener? TryBindListener(IPAddress bindIp, int port)
    {
        try
        {
            var l = new TcpListener(bindIp, port);
            l.Start();
            return l;
        }
        catch
        {
            return null;
        }
    }

    private void ReleasePort(int port)
    {
        if (port <= 0) return;
        lock (_portLock)
        {
            _allocatedPorts.Remove(port);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _cts.Dispose();
        }

        _controlListener?.Stop();

        foreach (RelayHostTunnel t in _tunnelsByAccountId.Values.ToArray())
        {
            await t.DisposeAsync().ConfigureAwait(false);
        }
        _tunnelsByAccountId.Clear();

        if (_acceptTask is not null)
        {
            try { await _acceptTask.ConfigureAwait(false); } catch { }
        }
    }
}

public sealed class RelayHostTunnel : IAsyncDisposable
{
    private readonly Stream _controlStream;
    private readonly SemaphoreSlim _controlWriteLock;
    private readonly TcpListener _lobbyListener;
    private readonly TcpListener _combatListener;
    private readonly CancellationTokenSource _cts;
    private readonly ConcurrentDictionary<int, GuestRelayStream> _guestStreams = new();

    private int _nextStreamId;
    private int _disposed;

    public long AccountId { get; }
    public string Handle { get; }
    public string RemoteAddress { get; }
    public int PublicLobbyPort { get; }
    public int PublicCombatPort { get; }
    public ushort TargetLobbyPort { get; set; }
    public ushort TargetCombatPort { get; set; }
    public DateTime ConnectedUtc { get; } = DateTime.UtcNow;
    public int ActiveGuestStreamCount => _guestStreams.Count;
    public bool IsActive => Volatile.Read(ref _disposed) == 0 && !_cts.IsCancellationRequested;

    public RelayHostTunnel(
        long accountId,
        string handle,
        string remoteAddress,
        Stream controlStream,
        SemaphoreSlim controlWriteLock,
        int publicLobbyPort,
        int publicCombatPort,
        ushort targetLobbyPort,
        ushort targetCombatPort,
        TcpListener lobbyListener,
        TcpListener combatListener,
        CancellationToken parentCt)
    {
        AccountId = accountId;
        Handle = handle;
        RemoteAddress = remoteAddress;
        _controlStream = controlStream;
        _controlWriteLock = controlWriteLock;
        PublicLobbyPort = publicLobbyPort;
        PublicCombatPort = publicCombatPort;
        TargetLobbyPort = targetLobbyPort;
        TargetCombatPort = targetCombatPort;
        _lobbyListener = lobbyListener;
        _combatListener = combatListener;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
    }

    public async Task RunAsync()
    {
        Task lobbyAccept = AcceptGuestsLoopAsync(_lobbyListener, RelayChannel.CoOpLobby, _cts.Token);
        Task combatAccept = AcceptGuestsLoopAsync(_combatListener, RelayChannel.CombatGame, _cts.Token);
        Task controlRead = ControlReadLoopAsync(_cts.Token);

        await controlRead.ConfigureAwait(false);
        await _cts.CancelAsync().ConfigureAwait(false);

        try { await Task.WhenAll(lobbyAccept, combatAccept).ConfigureAwait(false); } catch { }
    }

    private async Task AcceptGuestsLoopAsync(TcpListener listener, RelayChannel channel, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                TcpClient guest = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                guest.NoDelay = true;
                int streamId = Interlocked.Increment(ref _nextStreamId);
                _ = Task.Run(() => HandleGuestConnectionAsync(streamId, channel, guest, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
            }
        }
    }

    private async Task HandleGuestConnectionAsync(int streamId, RelayChannel channel, TcpClient guest, CancellationToken ct)
    {
        ushort targetPort = channel == RelayChannel.CoOpLobby ? TargetLobbyPort : TargetCombatPort;
        var entry = new GuestRelayStream(guest);
        _guestStreams[streamId] = entry;

        try
        {
            // Ask the Host relay client to open a local TCP socket to 127.0.0.1:<targetPort>
            byte[] openPayload = CoOpRelayProtocol.BuildOpenStreamPayload(channel, targetPort);
            await CoOpRelayProtocol.WriteFrameAsync(
                _controlStream,
                _controlWriteLock,
                RelayFrameType.OpenStream,
                streamId,
                openPayload,
                ct).ConfigureAwait(false);

            // Wait briefly for StreamOpened (or CloseStream if Host's AtlasRogues.exe isn't listening on that port)
            using var openTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            openTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            bool opened = await entry.WaitOpenedAsync(openTimeout.Token).ConfigureAwait(false);
            if (!opened)
            {
                return;
            }

            NetworkStream guestStream = guest.GetStream();
            byte[] buffer = new byte[CoOpRelayProtocol.ChunkSize];
            while (!ct.IsCancellationRequested)
            {
                int read = await guestStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                await CoOpRelayProtocol.WriteFrameAsync(
                    _controlStream,
                    _controlWriteLock,
                    RelayFrameType.Data,
                    streamId,
                    buffer.AsMemory(0, read),
                    ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // Normal on guest disconnect or tunnel shutdown
        }
        finally
        {
            if (_guestStreams.TryRemove(streamId, out _))
            {
                try
                {
                    if (!_cts.IsCancellationRequested)
                    {
                        await CoOpRelayProtocol.WriteFrameAsync(
                            _controlStream,
                            _controlWriteLock,
                            RelayFrameType.CloseStream,
                            streamId,
                            ReadOnlyMemory<byte>.Empty,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch { }
            }
            entry.Dispose();
        }
    }

    private async Task ControlReadLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            RelayFrame? frameOpt = await CoOpRelayProtocol.ReadFrameAsync(_controlStream, ct).ConfigureAwait(false);
            if (frameOpt is null)
            {
                break;
            }

            RelayFrame frame = frameOpt.Value;
            switch (frame.Type)
            {
                case RelayFrameType.Ping:
                    await CoOpRelayProtocol.WriteFrameAsync(
                        _controlStream,
                        _controlWriteLock,
                        RelayFrameType.Pong,
                        0,
                        ReadOnlyMemory<byte>.Empty,
                        ct).ConfigureAwait(false);
                    break;

                case RelayFrameType.StreamOpened:
                    if (_guestStreams.TryGetValue(frame.StreamId, out GuestRelayStream? openedGuest))
                    {
                        openedGuest.SignalOpened(true);
                    }
                    break;

                case RelayFrameType.Data:
                    if (_guestStreams.TryGetValue(frame.StreamId, out GuestRelayStream? targetGuest))
                    {
                        try
                        {
                            await targetGuest.WriteAsync(frame.Payload, ct).ConfigureAwait(false);
                        }
                        catch
                        {
                            CloseGuestStream(frame.StreamId);
                        }
                    }
                    break;

                case RelayFrameType.CloseStream:
                    CloseGuestStream(frame.StreamId);
                    break;
            }
        }
    }

    private void CloseGuestStream(int streamId)
    {
        if (_guestStreams.TryRemove(streamId, out GuestRelayStream? guest))
        {
            guest.SignalOpened(false);
            guest.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { await _cts.CancelAsync().ConfigureAwait(false); } catch { }
        try { _lobbyListener.Stop(); } catch { }
        try { _combatListener.Stop(); } catch { }

        foreach (int id in _guestStreams.Keys.ToArray())
        {
            CloseGuestStream(id);
        }

        _cts.Dispose();
    }

    private sealed class GuestRelayStream : IDisposable
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly TaskCompletionSource<bool> _openedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposed;

        public GuestRelayStream(TcpClient client)
        {
            _client = client;
            _stream = client.GetStream();
        }

        public void SignalOpened(bool success) => _openedTcs.TrySetResult(success);

        public async Task<bool> WaitOpenedAsync(CancellationToken ct)
        {
            using CancellationTokenRegistration reg = ct.Register(() => _openedTcs.TrySetResult(false));
            return await _openedTcs.Task.ConfigureAwait(false);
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
            _openedTcs.TrySetResult(false);
            try { _stream.Dispose(); } catch { }
            try { _client.Dispose(); } catch { }
            _writeLock.Dispose();
        }
    }
}
