using System.Net;
using System.Security.Cryptography.X509Certificates;
using AtlasRoguesServer.Config;
using AtlasRoguesServer.Models;
using AtlasRoguesServer.Network;
using AtlasRoguesServer.Persistence;

namespace AtlasRoguesServer.Services;

/// <summary>
/// Emulates the Atlas Rogues DirectorySessionManager (default wss://:6050/DirectorySessionManager).
/// Handles AssignGameClientRequest and redirects the client to the local LobbyGameClientSessionManager.
/// </summary>
public sealed class DirectoryServer : IAsyncDisposable
{
    private readonly ServerConfig _config;
    private readonly ProfileStore _profiles;
    private readonly WebSocketServerHost _host;
    private readonly Func<long, bool>? _isAccountLoggedIn;
    private long _nextSessionToken = 0x1000_0000;

    public int ActiveConnectionCount => _host.ActiveConnectionCount;

    public DirectoryServer(ServerConfig config, X509Certificate2? certificate, ProfileStore profiles, Func<long, bool>? isAccountLoggedIn = null)
    {
        _config = config;
        _profiles = profiles;
        _isAccountLoggedIn = isAccountLoggedIn;
        IPAddress bindIp = IPAddress.Parse(config.BindAddress);
        _host = new WebSocketServerHost(
            serviceName: "DirectorySessionManager",
            bindAddress: bindIp,
            port: config.DirectoryPort,
            certificate: certificate,
            onMessage: HandleMessageAsync);
    }

    public void Start() => _host.Start();

    private async Task HandleMessageAsync(
        ClientConnection conn,
        InsightMessageType msgType,
        int callbackId,
        MirrorBinaryReader reader,
        CancellationToken ct)
    {
        // All client-sent AllianceMessageBase frames begin with ResponseId (Int32).
        int responseId = reader.Remaining >= 4 ? reader.ReadInt32() : 0;

        if (_config.VerbosePacketLogging)
        {
            Console.WriteLine($"[Directory] <- #{conn.ConnectionId} {msgType} (id={(short)msgType}, cb={callbackId}, respId={responseId})");
        }

        if (msgType != InsightMessageType.AssignGameClientRequest)
        {
            Console.WriteLine($"[Directory] Onverwacht bericht op DirectoryServer: {msgType}");
            return;
        }

        LobbySessionInfoDto? sessionInfo = reader.ReadNullable(LobbySessionInfoDto.Read);
        AuthInfoDto? authInfo = reader.ReadNullable(AuthInfoDto.Read);
        int preferredLobbyIndex = reader.Remaining >= 4 ? reader.ReadInt32() : 0;

        long rawAccountId = authInfo?.AccountId ?? sessionInfo?.AccountId ?? 0L;
        string? rawUserName = authInfo?.UserName ?? sessionInfo?.UserName;
        string? rawHandle = authInfo?.Handle ?? sessionInfo?.Handle;

        long accountId = AccountIdentity.ResolveAccountId(rawAccountId, rawUserName, rawHandle);
        string handle = AccountIdentity.NormalizeHandle(rawHandle, rawUserName, accountId);

        if (!_profiles.TryAuthenticate(accountId, rawUserName, handle, sessionInfo?.LanguageCode, authInfo, out PlayerProfile? profile, out string authError) || profile is null)
        {
            Console.WriteLine($"[Directory] Authenticatie geweigerd voor '{handle}' (AccountId={accountId}): {authError}");
            await conn.SendMessageAsync(
                InsightMessageType.AssignGameClientResponse,
                callbackId,
                w => ProtocolWriters.WriteAssignGameClientResponse(
                    w,
                    success: false,
                    errorMessage: authError,
                    proxyInfo: null,
                    lobbyAddress: string.Empty,
                    lobbyPort: 0),
                ct).ConfigureAwait(false);
            return;
        }

        if (_isAccountLoggedIn is not null && _isAccountLoggedIn(accountId))
        {
            Console.WriteLine($"[Directory] Dubbele login geweigerd voor '{handle}' (AccountId={accountId}) — dit account is al actief ingelogd.");
            await conn.SendMessageAsync(
                InsightMessageType.AssignGameClientResponse,
                callbackId,
                w => ProtocolWriters.WriteAssignGameClientResponse(
                    w,
                    success: false,
                    errorMessage: "Account is already logged in.",
                    proxyInfo: null,
                    lobbyAddress: string.Empty,
                    lobbyPort: 0),
                ct).ConfigureAwait(false);
            return;
        }

        long sessionToken = Interlocked.Increment(ref _nextSessionToken);
        string advertisedLobby = conn.ResolveAdvertisedHost(_config.AdvertisedLobbyAddress);

        conn.AccountId = accountId;
        conn.Handle = handle;
        conn.SessionToken = sessionToken;

        Console.WriteLine(
            $"[Directory] AssignGameClientRequest van '{handle}' (AccountId={accountId}, Build='{sessionInfo?.BuildVersion}', PrefLobby={preferredLobbyIndex}) -> Lobby {advertisedLobby}:{_config.LobbyPort}");

        var proxyInfo = new LobbyGameClientProxyInfoDto
        {
            AccountId = accountId,
            SessionToken = sessionToken,
            AssignmentTime = DateTime.UtcNow.Ticks,
            Handle = handle,
            Status = LobbyGameClientProxyStatus.Assigned
        };

        await conn.SendMessageAsync(
            InsightMessageType.AssignGameClientResponse,
            callbackId,
            w => ProtocolWriters.WriteAssignGameClientResponse(
                w,
                success: true,
                errorMessage: string.Empty,
                proxyInfo: proxyInfo,
                lobbyAddress: advertisedLobby,
                lobbyPort: _config.LobbyPort),
            ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();
}
