using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using AtlasRoguesServer.Config;
using AtlasRoguesServer.Models;
using AtlasRoguesServer.Network;

namespace AtlasRoguesServer.Services;

/// <summary>
/// Emulates the Atlas Rogues MonitorGameServerSessionManager (default wss://:6070/MonitorGameServerSessionManager).
/// AtlasRogues.exe's built-in ServerGameManager connects here automatically when RegisterGameClientResponse
/// supplies DevServerConnectionUrl/Port, allowing local single-process hosting of tactical combat matches!
/// </summary>
public sealed class MonitorServer : IAsyncDisposable
{
    private readonly ServerConfig _config;
    private readonly WebSocketServerHost _host;
    private readonly ConcurrentDictionary<string, ClientConnection> _serversByProcessCode = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, ClientConnection> _serversByAccountId = new();

    public event Func<string, long, bool, string, LobbyGameInfoDto?, string, Task>? OnLaunchGameResponse;
    public event Func<string, long, GameStatus, Task>? OnGameServerStatusChanged;
    public event Func<string, long, GameResult, Task>? OnGameSummaryReceived;

    public int ActiveServerCount => _serversByProcessCode.Values.Count(c => c.IsOpen);
    public IEnumerable<ClientConnection> ActiveGameServers => _serversByProcessCode.Values.Where(c => c.IsOpen);

    public MonitorServer(ServerConfig config, X509Certificate2? certificate)
    {
        _config = config;
        IPAddress bindIp = IPAddress.Parse(config.BindAddress);
        _host = new WebSocketServerHost(
            serviceName: "MonitorGameServerSessionManager",
            bindAddress: bindIp,
            port: config.MonitorPort,
            certificate: certificate,
            onMessage: HandleMessageAsync,
            onDisconnected: HandleDisconnectAsync);
    }

    public void Start() => _host.Start();

    public bool TryGetGameServer(string? processCode, long accountId, out ClientConnection? serverConn)
    {
        if (!string.IsNullOrWhiteSpace(processCode) && _serversByProcessCode.TryGetValue(processCode, out serverConn) && serverConn.IsOpen)
        {
            return true;
        }
        if (accountId != 0 && _serversByAccountId.TryGetValue(accountId, out serverConn) && serverConn.IsOpen)
        {
            return true;
        }
        serverConn = _serversByProcessCode.Values.FirstOrDefault(c => c.IsOpen);
        return serverConn is not null;
    }

    public async Task<bool> SendLaunchGameAsync(
        ClientConnection gameServerConn,
        LobbyGameInfoDto gameInfo,
        LobbyTeamInfoDto teamInfo,
        Dictionary<int, LobbySessionInfoDto> sessionInfoByPlayerId,
        CancellationToken ct = default)
    {
        if (!gameServerConn.IsOpen)
        {
            return false;
        }

        Console.WriteLine($"[Monitor] -> LaunchGameRequest naar GameServer '{gameServerConn.ProcessCode}' (Map='{gameInfo.GameMission.Map}', Encounter='{gameInfo.GameMission.Encounter}', Players={teamInfo.TeamPlayerInfo.Count})");
        await gameServerConn.SendMonitorMessageAsync(
            MonitorMessageType.LaunchGameRequest,
            callbackId: 0,
            w => ProtocolWriters.WriteLaunchGameRequest(w, gameInfo, teamInfo, sessionInfoByPlayerId),
            ct).ConfigureAwait(false);
        return true;
    }

    public async Task SendShutdownGameAsync(string processCode, CancellationToken ct = default)
    {
        if (_serversByProcessCode.TryGetValue(processCode, out ClientConnection? conn) && conn.IsOpen)
        {
            await conn.SendMonitorMessageAsync(MonitorMessageType.ShutdownGameRequest, callbackId: 0, _ => { }, ct).ConfigureAwait(false);
        }
    }

    public async Task<bool> SendReconnectPlayerAsync(string processCode, long accountId, long newSessionToken, CancellationToken ct = default)
    {
        if (!_serversByProcessCode.TryGetValue(processCode, out ClientConnection? conn) || !conn.IsOpen)
        {
            return false;
        }

        Console.WriteLine($"[Monitor] -> ReconnectPlayerRequest naar GameServer '{processCode}' (AccountId={accountId}, NewSessionToken=0x{newSessionToken:x})");
        await conn.SendMonitorMessageAsync(
            MonitorMessageType.ReconnectPlayerRequest,
            callbackId: 0,
            w =>
            {
                w.Write(accountId);
                w.Write(newSessionToken);
            },
            ct).ConfigureAwait(false);
        return true;
    }

    private Task HandleDisconnectAsync(ClientConnection conn)
    {
        // Only remove dictionary entries if they still point to THIS exact connection (prevents reconnect race!).
        if (!string.IsNullOrEmpty(conn.ProcessCode))
        {
            _serversByProcessCode.TryRemove(new KeyValuePair<string, ClientConnection>(conn.ProcessCode, conn));
        }
        if (conn.AccountId != 0)
        {
            _serversByAccountId.TryRemove(new KeyValuePair<long, ClientConnection>(conn.AccountId, conn));
        }
        return Task.CompletedTask;
    }

    private async Task HandleMessageAsync(
        ClientConnection conn,
        InsightMessageType rawMsgType,
        int callbackId,
        MirrorBinaryReader reader,
        CancellationToken ct)
    {
        MonitorMessageType msgType = (MonitorMessageType)(short)rawMsgType;
        int responseId = reader.Remaining >= 4 ? reader.ReadInt32() : 0;

        if (_config.VerbosePacketLogging)
        {
            Console.WriteLine($"[Monitor] <- #{conn.ConnectionId} {msgType} (id={(short)msgType}, cb={callbackId}, respId={responseId}, rem={reader.Remaining}B)");
        }

        switch (msgType)
        {
            case MonitorMessageType.RegisterGameServerRequest:
            {
                LobbySessionInfoDto? sessionInfo = reader.ReadNullable(LobbySessionInfoDto.Read);
                bool isPrivate = reader.Remaining > 0 && reader.ReadBoolean();

                string processCode = !string.IsNullOrWhiteSpace(sessionInfo?.ProcessCode)
                    ? sessionInfo.ProcessCode
                    : $"local-gs-{conn.ConnectionId}";
                long accountId = sessionInfo?.AccountId ?? 0;

                conn.ProcessCode = processCode;
                conn.AccountId = accountId;
                conn.Handle = $"GameServer:{processCode}";
                conn.IsRegistered = true;

                _serversByProcessCode[processCode] = conn;
                if (accountId != 0)
                {
                    _serversByAccountId[accountId] = conn;
                }

                Console.WriteLine($"[Monitor] In-process GameServer geregistreerd: ProcessCode='{processCode}', AccountId={accountId}, Private={isPrivate}");

                await conn.SendMonitorMessageAsync(
                    MonitorMessageType.RegisterGameServerResponse,
                    callbackId,
                    w => ProtocolWriters.WriteAllianceResponseHeader(w, success: true),
                    ct).ConfigureAwait(false);
                break;
            }

            case MonitorMessageType.LaunchGameResponse:
            {
                bool success = reader.ReadBoolean();
                string errorMessage = reader.ReadString() ?? string.Empty;
                LobbyGameInfoDto? gameInfo = reader.ReadNullable(LobbyGameInfoDto.Read);
                string serverAddress = reader.Remaining > 0 ? (reader.ReadString() ?? string.Empty) : string.Empty;

                Console.WriteLine($"[Monitor] LaunchGameResponse van '{conn.ProcessCode}': success={success}, addr='{gameInfo?.GameServerAddress ?? serverAddress}', err='{errorMessage}'");

                if (OnLaunchGameResponse is not null)
                {
                    await OnLaunchGameResponse(conn.ProcessCode, conn.AccountId, success, errorMessage, gameInfo, serverAddress).ConfigureAwait(false);
                }
                break;
            }

            case MonitorMessageType.ServerGameStatusNotification:
            {
                GameStatus status = (GameStatus)reader.ReadByte();
                Console.WriteLine($"[Monitor] GameServer '{conn.ProcessCode}' status -> {status}");
                if (OnGameServerStatusChanged is not null)
                {
                    await OnGameServerStatusChanged(conn.ProcessCode, conn.AccountId, status).ConfigureAwait(false);
                }
                break;
            }

            case MonitorMessageType.MonitorHeartbeatNotification:
            {
                await conn.SendMonitorMessageAsync(
                    MonitorMessageType.MonitorHeartbeatResponse,
                    callbackId,
                    _ => { },
                    ct).ConfigureAwait(false);
                break;
            }

            case MonitorMessageType.ServerGameSummaryNotification:
            {
                GameResult result = GameResult.TeamAWon;
                if (reader.Remaining >= 1 && reader.ReadBoolean() && reader.Remaining >= 2)
                {
                    result = (GameResult)reader.ReadInt16();
                }

                Console.WriteLine($"[Monitor] ServerGameSummaryNotification van '{conn.ProcessCode}': result={result}");
                if (OnGameSummaryReceived is not null)
                {
                    await OnGameSummaryReceived(conn.ProcessCode, conn.AccountId, result).ConfigureAwait(false);
                }
                break;
            }

            case MonitorMessageType.ServerGameMetricsNotification:
            case MonitorMessageType.PlayerDisconnectedNotification:
            case MonitorMessageType.ReconnectPlayerResponse:
                // Logged via verbose logging; no response expected.
                break;

            default:
                Console.WriteLine($"[Monitor] Onbekend/ongeïmplementeerd monitor-bericht: {msgType}");
                break;
        }
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();
}
