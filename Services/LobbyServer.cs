using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using AtlasRoguesServer.Config;
using AtlasRoguesServer.Models;
using AtlasRoguesServer.Network;
using AtlasRoguesServer.Persistence;

namespace AtlasRoguesServer.Services;

/// <summary>
/// Emulates the Atlas Rogues LobbyGameClientSessionManager (default wss://:6060/LobbyGameClientSessionManager).
/// Handles registration, account/character/progression persistence, missions, match creation/launch via MonitorServer,
/// heartbeats, settings, and P2P Co-Op session discovery.
/// </summary>
public sealed class LobbyServer : IAsyncDisposable
{
    private readonly ServerConfig _config;
    private readonly ProfileStore _profiles;
    private readonly MissionCatalog _missions;
    private readonly GearCatalog _gears;
    private readonly CoOpSessionRegistry _coopSessions;
    private readonly MonitorServer _monitorServer;
    private readonly CoOpRelayServer? _relayServer;
    private readonly WebSocketServerHost _host;

    private readonly ConcurrentDictionary<int, LobbySessionInfoDto> _sessionsByConnId = new();
    private readonly ConcurrentDictionary<long, ClientConnection> _activeClientsByAccountId = new();
    private readonly ConcurrentDictionary<string, ActiveMatchSession> _matchesByProcessCode = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, ActiveMatchSession> _matchesByConnId = new();
    private readonly object _loginLock = new();

    private long _nextSessionToken = 0x2000_0000;

    public int ActiveConnectionCount => _host.ActiveConnectionCount;
    public IEnumerable<ClientConnection> ActiveConnections => _host.ActiveConnections;
    public int ActiveMatchCount => _matchesByProcessCode.Count;

    public bool IsAccountLoggedIn(long accountId, out ClientConnection? existing)
    {
        if (accountId != 0 && _activeClientsByAccountId.TryGetValue(accountId, out ClientConnection? conn))
        {
            if (conn.IsOpen)
            {
                existing = conn;
                return true;
            }
            _activeClientsByAccountId.TryRemove(new KeyValuePair<long, ClientConnection>(accountId, conn));
        }

        existing = null;
        return false;
    }

    public LobbyServer(
        ServerConfig config,
        X509Certificate2? certificate,
        ProfileStore profiles,
        MissionCatalog missions,
        GearCatalog gears,
        CoOpSessionRegistry coopSessions,
        MonitorServer monitorServer,
        CoOpRelayServer? relayServer = null)
    {
        _config = config;
        _profiles = profiles;
        _missions = missions;
        _gears = gears;
        _coopSessions = coopSessions;
        _monitorServer = monitorServer;
        _relayServer = relayServer;

        _monitorServer.OnLaunchGameResponse += HandleMonitorLaunchGameResponseAsync;
        _monitorServer.OnGameServerStatusChanged += HandleMonitorGameStatusChangedAsync;
        _monitorServer.OnGameSummaryReceived += HandleMonitorGameSummaryReceivedAsync;

        IPAddress bindIp = IPAddress.Parse(config.BindAddress);
        _host = new WebSocketServerHost(
            serviceName: "LobbyGameClientSessionManager",
            bindAddress: bindIp,
            port: config.LobbyPort,
            certificate: certificate,
            onMessage: HandleMessageAsync,
            onDisconnected: HandleDisconnectAsync);
    }

    public void Start() => _host.Start();

    private Task HandleDisconnectAsync(ClientConnection conn)
    {
        _sessionsByConnId.TryRemove(conn.ConnectionId, out _);

        if (conn.AccountId != 0)
        {
            _activeClientsByAccountId.TryRemove(new KeyValuePair<long, ClientConnection>(conn.AccountId, conn));
        }

        if (_matchesByConnId.TryRemove(conn.ConnectionId, out ActiveMatchSession? match))
        {
            bool shouldRemoveMatch;
            lock (match.SyncRoot)
            {
                match.ParticipantConnections.Remove(conn.ConnectionId);
                shouldRemoveMatch = conn.ConnectionId == match.OwnerConnection.ConnectionId
                    || !match.ParticipantConnections.Values.Any(c => c.IsOpen);
            }
            if (shouldRemoveMatch)
            {
                _matchesByProcessCode.TryRemove(new KeyValuePair<string, ActiveMatchSession>(match.GameServerProcessCode, match));
            }
        }

        int closed = _coopSessions.CloseSessionsOwnedBy(conn.ConnectionId);
        if (closed > 0)
        {
            Console.WriteLine($"[Lobby] {closed} Co-Op sessie(s) opgeschoond na verbreken van {conn.Handle}.");
        }
        _coopSessions.RemoveActiveMemberFromAllSessions(conn.AccountId);
        return Task.CompletedTask;
    }

    private async Task HandleMessageAsync(
        ClientConnection conn,
        InsightMessageType msgType,
        int callbackId,
        MirrorBinaryReader reader,
        CancellationToken ct)
    {
        // Every AllianceMessageBase client packet starts with ResponseId (Int32).
        int responseId = reader.Remaining >= 4 ? reader.ReadInt32() : 0;

        if (_config.VerbosePacketLogging)
        {
            Console.WriteLine($"[Lobby] <- #{conn.ConnectionId} {msgType} (id={(short)msgType}, cb={callbackId}, respId={responseId}, rem={reader.Remaining}B)");
        }

        switch (msgType)
        {
            case InsightMessageType.RegisterGameClientRequest:
                await HandleRegisterGameClientAsync(conn, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.CheckAccountStatusRequest:
                await HandleCheckAccountStatusAsync(conn, callbackId, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.PricesRequest:
                await HandlePricesRequestAsync(conn, callbackId, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.PlayerUpdateStatusRequest:
                await HandlePlayerUpdateStatusAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.PlayerMatchDataRequest:
                await HandlePlayerMatchDataAsync(conn, callbackId, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.CrashReportArchiveNameRequest:
                await HandleCrashReportArchiveNameAsync(conn, callbackId, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.CheckRAFStatusRequest:
                await HandleCheckRafStatusAsync(conn, callbackId, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.MissionListRequest:
                await HandleMissionListRequestAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.ClearMissionsRequest:
                await HandleClearMissionsAsync(conn, callbackId, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.CreateGameRequest:
                await HandleCreateGameRequestAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.CreateDynamicGameRequest:
                await HandleCreateDynamicGameRequestAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.JoinGameRequest:
                await HandleJoinGameRequestAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.RejoinGameRequest:
                await HandleRejoinGameRequestAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.GameInfoUpdateRequest:
                await HandleGameInfoUpdateRequestAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.PlayerInfoUpdateRequest:
                await HandlePlayerInfoUpdateRequestAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.LeaveGameRequest:
                await HandleLeaveGameRequestAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.UnlockProgressionCharacterRequest:
                await HandleUnlockProgressionCharacterAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.ChangeProgressionCurrencyRequest:
                await HandleChangeProgressionCurrencyAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.ResetProgressionCurrencyRequest:
                await HandleResetProgressionCurrencyAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.StoreChallengeProgressRequest:
                await HandleStoreChallengeProgressAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.RefreshBankDataRequest:
                await HandleRefreshBankDataAsync(conn, callbackId, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.GameplayOverridesRequest:
                await HandleGameplayOverridesRequestAsync(conn, callbackId, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.PreviousGameInfoRequest:
                await HandlePreviousGameInfoRequestAsync(conn, callbackId, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.UpdateUIStateRequest:
                await HandleUpdateUiStateAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.MarkTutorialSkippedRequest:
                await HandleMarkTutorialSkippedAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.SelectTitleRequest:
                await HandleSelectTitleAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.SelectBannerRequest:
                await HandleSelectBannerAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.SelectRibbonRequest:
                await HandleSelectRibbonAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.SetDevTagRequest:
                await HandleSetDevTagAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.RegisterCoOpSessionRequest:
                await HandleRegisterCoOpSessionAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.JoinCoOpSessionRequest:
                await HandleJoinCoOpSessionAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.LockCoOpSessionRequest:
                await HandleLockCoOpSessionAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.CloseCoOpSessionNotification:
                HandleCloseCoOpSession(conn, reader);
                break;

            case InsightMessageType.LeaveCoOpSessionNotice:
                HandleLeaveCoOpSession(reader);
                break;

            case InsightMessageType.CustomKeyBindNotification:
                HandleCustomKeyBinds(conn, reader);
                break;

            case InsightMessageType.OverrideSessionLanguageCodeNotification:
                HandleOverrideLanguage(conn, reader);
                break;

            case InsightMessageType.ResetAllProgressRequest:
                await HandleResetAllProgressAsync(conn, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.EquipGearRequest:
                await HandleEquipGearAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.UnequipGearRequest:
                await HandleUnequipGearAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.RemoveGearsRequest:
                await HandleRemoveGearsAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.AddConsumableRequest:
                await HandleAddConsumableAsync(conn, callbackId, reader, ct).ConfigureAwait(false);
                break;

            case InsightMessageType.OptionsNotification:
            case InsightMessageType.UIActionNotification:
            case InsightMessageType.ClientStatusReport:
            case InsightMessageType.ClientErrorReport:
            case InsightMessageType.ClientErrorSummary:
            case InsightMessageType.ClientPerformanceReport:
            case InsightMessageType.StoreOpenedMessage:
            case InsightMessageType.FeedbackReviewOpenedMessage:
            case InsightMessageType.FeedbackReviewFeedbackClickedMessage:
            case InsightMessageType.FeedbackReviewDiscordClickedMessage:
            case InsightMessageType.SubscribeToCustomGamesRequest:
            case InsightMessageType.UnsubscribeFromCustomGamesRequest:
                // Fire-and-forget telemetry/notifications; no response expected.
                break;

            default:
                await HandleFallbackAsync(conn, msgType, callbackId, ct).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleRegisterGameClientAsync(ClientConnection conn, MirrorBinaryReader reader, CancellationToken ct)
    {
        LobbySessionInfoDto sessionInfo = reader.ReadNullable(LobbySessionInfoDto.Read) ?? new LobbySessionInfoDto();
        AuthInfoDto authInfo = reader.ReadNullable(AuthInfoDto.Read) ?? new AuthInfoDto();
        string? steamUserId = reader.ReadString();
        string? gpuName = reader.Remaining > 0 ? reader.ReadString() : string.Empty;

        long rawAccountId = authInfo.AccountId != 0 ? authInfo.AccountId : sessionInfo.AccountId;
        string? rawUserName = authInfo.UserName ?? sessionInfo.UserName;
        string? rawHandle = authInfo.Handle ?? sessionInfo.Handle;

        long accountId = AccountIdentity.ResolveAccountId(rawAccountId, rawUserName, rawHandle);
        string normalizedHandle = AccountIdentity.NormalizeHandle(rawHandle, rawUserName, accountId);

        if (!_profiles.TryAuthenticate(accountId, rawUserName, normalizedHandle, sessionInfo.LanguageCode, authInfo, out PlayerProfile? profile, out string authError) || profile is null)
        {
            Console.WriteLine($"[Lobby] Authenticatie geweigerd voor '{normalizedHandle}' (AccountId={accountId}): {authError}");
            await conn.SendMessageAsync(
                InsightMessageType.RegisterGameClientResponse,
                callbackId: 0,
                w => ProtocolWriters.WriteRegisterGameClientResponse(
                    w,
                    sessionInfo: null,
                    authInfo: null,
                    devServerUrl: string.Empty,
                    devServerPort: 0,
                    success: false,
                    errorMessage: authError),
                ct).ConfigureAwait(false);
            await conn.CloseAsync(authError).ConfigureAwait(false);
            return;
        }

        // Enforce single active login per account (atomic check + claim).
        ClientConnection? duplicateOf = null;
        lock (_loginLock)
        {
            if (_activeClientsByAccountId.TryGetValue(accountId, out ClientConnection? existing)
                && existing.IsOpen
                && existing.ConnectionId != conn.ConnectionId)
            {
                duplicateOf = existing;
            }
            else
            {
                _activeClientsByAccountId[accountId] = conn;
            }
        }

        if (duplicateOf is not null)
        {
            Console.WriteLine($"[Lobby] Dubbele login geweigerd voor '{normalizedHandle}' (AccountId={accountId}) — al actief op #{duplicateOf.ConnectionId} ({duplicateOf.RemoteAddress}).");
            await conn.SendMessageAsync(
                InsightMessageType.RegisterGameClientResponse,
                callbackId: 0,
                w => ProtocolWriters.WriteRegisterGameClientResponse(
                    w,
                    sessionInfo: null,
                    authInfo: null,
                    devServerUrl: string.Empty,
                    devServerPort: 0,
                    success: false,
                    errorMessage: "Account is already logged in."),
                ct).ConfigureAwait(false);
            await conn.CloseAsync("Account is already logged in.").ConfigureAwait(false);
            return;
        }

        long sessionToken = Interlocked.Increment(ref _nextSessionToken);
        string advertisedMonitor = conn.ResolveAdvertisedHost(_config.AdvertisedLobbyAddress);

        conn.AccountId = profile.AccountId;
        conn.UserName = profile.UserName;
        conn.Handle = profile.Handle;
        conn.LanguageCode = profile.LanguageCode;
        conn.ProcessCode = sessionInfo.ProcessCode ?? string.Empty;
        conn.SessionToken = sessionToken;
        conn.IsRegistered = true;

        sessionInfo.AccountId = profile.AccountId;
        sessionInfo.UserName = profile.UserName;
        sessionInfo.Handle = profile.Handle;
        sessionInfo.SessionToken = sessionToken;
        sessionInfo.ConnectionAddress = conn.RemoteAddress;
        sessionInfo.ExternalConnectionAddress = conn.ForwardedForAddress ?? conn.RemoteAddress;
        sessionInfo.IsBinary = true;
        _sessionsByConnId[conn.ConnectionId] = sessionInfo;

        authInfo.AccountId = profile.AccountId;
        authInfo.UserName = profile.UserName;
        authInfo.Handle = profile.Handle;
        authInfo.Password = string.Empty; // Never echo password back over the wire
        authInfo.AccountStatus = "ACTIVE";
        authInfo.AccountCurrency = string.IsNullOrEmpty(authInfo.AccountCurrency) ? "USD" : authInfo.AccountCurrency;

        Console.WriteLine($"[Lobby] Client geregistreerd: '{profile.Handle}' (AccountId={profile.AccountId}, Steam={steamUserId}, GPU='{gpuName}')");

        // 1) RegisterGameClientResponse points AtlasRogues.exe's built-in ServerGameManager to our MonitorServer!
        await conn.SendMessageAsync(
            InsightMessageType.RegisterGameClientResponse,
            callbackId: 0,
            w => ProtocolWriters.WriteRegisterGameClientResponse(
                w,
                sessionInfo,
                authInfo,
                devServerUrl: advertisedMonitor,
                devServerPort: _config.MonitorPort),
            ct).ConfigureAwait(false);

        // 2) LobbyServerReadyNotification with full account & character state.
        await conn.SendMessageAsync(
            InsightMessageType.LobbyServerReadyNotification,
            callbackId: 0,
            w => ProtocolWriters.WriteLobbyServerReadyNotification(w, profile),
            ct).ConfigureAwait(false);

        Console.WriteLine($"[Lobby] -> LobbyServerReadyNotification verzonden naar '{profile.Handle}' ({profile.Characters.Count} freelancers geladen, Monitor={advertisedMonitor}:{_config.MonitorPort}).");
    }

    // ==================== MATCH CREATION & LAUNCH FLOW ====================

    private async Task HandleCreateGameRequestAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        int missionId = reader.ReadInt32();
        int difficulty = reader.ReadInt16();
        ReadyState readyState = (ReadyState)reader.ReadByte();
        string? requestedProcessCode = reader.ReadString();

        List<string> debugTags = ReadStringList(reader);
        List<string> addedTags = ReadStringList(reader);
        List<string> removedTags = ReadStringList(reader);

        int replaceCount = reader.ReadInt32();
        var replaceTags = new Dictionary<string, string>(replaceCount);
        for (int i = 0; i < replaceCount; i++)
        {
            string k = reader.ReadString() ?? string.Empty;
            string v = reader.ReadString() ?? string.Empty;
            replaceTags[k] = v;
        }

        int randCount = reader.ReadInt32();
        for (int i = 0; i < randCount; i++)
        {
            _ = reader.ReadInt32();
            _ = reader.ReadInt32();
        }

        MissionDataDto mission = _missions.GetMissionOrFallback(missionId, difficulty);
        foreach (string tag in debugTags) mission.AddActiveMissionTag(tag);
        foreach (string tag in addedTags) mission.AddActiveMissionTag(tag);
        foreach (string tag in removedTags) mission.RemoveActiveMissionTag(tag);
        foreach (var kv in replaceTags) mission.ReplaceMissionTag(kv.Key, kv.Value);

        await StartMatchSessionAsync(
            conn,
            callbackId,
            InsightMessageType.CreateGameResponse,
            mission,
            readyState,
            requestedProcessCode,
            ct).ConfigureAwait(false);
    }

    private async Task HandleCreateDynamicGameRequestAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        MissionDataDto mission = reader.ReadNullable(MissionDataDto.Read) ?? _missions.GetMissionOrFallback(56);
        ReadyState readyState = (ReadyState)reader.ReadByte();
        string? requestedProcessCode = reader.ReadString();
        List<string> debugTags = ReadStringList(reader);
        foreach (string tag in debugTags) mission.AddActiveMissionTag(tag);

        if (mission.RandomSeed == 0)
        {
            mission.RandomSeed = Random.Shared.Next(1, int.MaxValue);
        }

        await StartMatchSessionAsync(
            conn,
            callbackId,
            InsightMessageType.CreateDynamicGameResponse,
            mission,
            readyState,
            requestedProcessCode,
            ct).ConfigureAwait(false);
    }

    private async Task StartMatchSessionAsync(
        ClientConnection conn,
        int callbackId,
        InsightMessageType responseType,
        MissionDataDto mission,
        ReadyState readyState,
        string? requestedProcessCode,
        CancellationToken ct)
    {
        // Clean up any previous match for this connection.
        if (_matchesByConnId.TryRemove(conn.ConnectionId, out ActiveMatchSession? oldMatch))
        {
            _matchesByProcessCode.TryRemove(oldMatch.GameServerProcessCode, out _);
        }

        if (!_monitorServer.TryGetGameServer(requestedProcessCode, conn.AccountId, out ClientConnection? gameServerConn) || gameServerConn is null)
        {
            Console.WriteLine($"[Lobby] CreateGame mislukt: geen geregistreerde lokale GameServer op MonitorServer voor '{conn.Handle}'.");
            await conn.SendMessageAsync(
                responseType,
                callbackId,
                w =>
                {
                    ProtocolWriters.WriteAllianceResponseHeader(w, success: false, errorMessage: "No local GameServer connected to MonitorServer");
                    w.Write(false); // LocalizedFailure
                    w.Write(true);  // AllowRetry
                    w.Write(string.Empty);
                },
                ct).ConfigureAwait(false);
            return;
        }

        PlayerProfile profile = GetProfileFor(conn);
        LobbySessionInfoDto ownerSession = _sessionsByConnId.GetValueOrDefault(conn.ConnectionId) ?? new LobbySessionInfoDto
        {
            AccountId = profile.AccountId,
            UserName = profile.UserName,
            Handle = profile.Handle,
            SessionToken = conn.SessionToken,
            ProcessCode = gameServerConn.ProcessCode,
            ProcessType = ProcessType.AtlasRogues,
            ConnectionAddress = conn.RemoteAddress,
            ExternalConnectionAddress = conn.ForwardedForAddress ?? conn.RemoteAddress,
            IsBinary = true,
            LanguageCode = profile.LanguageCode
        };

        string processCode = gameServerConn.ProcessCode;
        var ownerPlayer = new LobbyPlayerInfoDto
        {
            AccountId = profile.AccountId,
            PlayerId = 1,
            CustomGameVisualSlot = 0,
            Handle = profile.Handle,
            TitleId = profile.SelectedTitleId,
            BannerId = profile.SelectedForegroundBannerId,
            EmblemId = profile.SelectedBackgroundBannerId,
            RibbonId = profile.SelectedRibbonId,
            Level = profile.Level,
            IsGameOwner = true,
            Difficulty = BotDifficulty.Hard,
            TeamId = Team.TeamA,
            ReadyState = readyState,
            ControllingPlayerId = 0,
            EffectiveClientAccessLevel = ClientAccessLevel.Admin,
            CharacterInfo = new LobbyCharacterInfoDto
            {
                CharacterType = profile.LastCharacter == CharacterType.None ? CharacterType.Scoundrel : profile.LastCharacter,
                CharacterLevel = 1
            }
        };

        var gameInfo = new LobbyGameInfoDto
        {
            MonitorServerProcessCode = "local-monitor",
            GameServerProcessCode = processCode,
            GameServerAddress = string.Empty,
            GameServerHost = "localhost",
            CreateTimestamp = DateTime.UtcNow.Ticks,
            UpdateTimestamp = DateTime.UtcNow.Ticks,
            GameStatus = GameStatus.Assembling,
            GameResult = GameResult.NoResult,
            IsActive = true,
            ActivePlayers = 1,
            ActiveHumanPlayers = 1,
            AcceptedPlayers = 1,
            GameMission = mission
        };

        var teamInfo = new LobbyTeamInfoDto
        {
            TeamPlayerInfo = [ownerPlayer]
        };

        var match = new ActiveMatchSession
        {
            GameServerProcessCode = processCode,
            OwnerConnection = conn,
            OwnerSessionInfo = ownerSession,
            GameInfo = gameInfo,
            TeamInfo = teamInfo
        };
        match.ParticipantConnections[conn.ConnectionId] = conn;
        match.SessionInfoByAccountId[profile.AccountId] = ownerSession;

        _matchesByProcessCode[processCode] = match;
        _matchesByConnId[conn.ConnectionId] = match;

        Console.WriteLine($"[Lobby] Match aangemaakt: MissionId={mission.MissionId} ('{mission.RoomName}', Map='{mission.Map}', Enc='{mission.Encounter}') op GameServer '{processCode}' voor '{profile.Handle}'");

        // 1) Reply to CreateGameRequest / CreateDynamicGameRequest
        await conn.SendMessageAsync(
            responseType,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(false); // LocalizedFailure == null
                w.Write(false); // AllowRetry
                w.Write(processCode);
            },
            ct).ConfigureAwait(false);

        // 2) Send GameAssignmentNotification
        await conn.SendMessageAsync(
            InsightMessageType.GameAssignmentNotification,
            callbackId: 0,
            w => ProtocolWriters.WriteGameAssignmentNotification(w, gameInfo, ownerPlayer),
            ct).ConfigureAwait(false);

        // 3) Send GameInfoNotification -> triggers AppState_AllstarsMap.HandleGameInfoNotification to populate the 4-freelancer roster!
        await conn.SendMessageAsync(
            InsightMessageType.GameInfoNotification,
            callbackId: 0,
            w => ProtocolWriters.WriteGameInfoNotification(w, gameInfo, teamInfo, ownerPlayer),
            ct).ConfigureAwait(false);
    }

    private async Task HandleJoinGameRequestAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        string requestedProcessCode = reader.ReadString() ?? string.Empty;

        ActiveMatchSession? match = null;
        if (!string.IsNullOrWhiteSpace(requestedProcessCode))
        {
            _matchesByProcessCode.TryGetValue(requestedProcessCode, out match);
        }

        if (match is null)
        {
            Console.WriteLine($"[Lobby] JoinGame mislukt voor '{conn.Handle}': match '{requestedProcessCode}' niet gevonden.");
            await conn.SendMessageAsync(
                InsightMessageType.JoinGameResponse,
                callbackId,
                w =>
                {
                    ProtocolWriters.WriteAllianceResponseHeader(w, success: false, errorMessage: $"Match '{requestedProcessCode}' not found.");
                    w.Write(false); // LocalizedFailure
                },
                ct).ConfigureAwait(false);
            return;
        }

        PlayerProfile profile = GetProfileFor(conn);
        LobbySessionInfoDto joinSession = _sessionsByConnId.GetValueOrDefault(conn.ConnectionId) ?? new LobbySessionInfoDto
        {
            AccountId = profile.AccountId,
            UserName = profile.UserName,
            Handle = profile.Handle,
            SessionToken = conn.SessionToken,
            ProcessCode = conn.ProcessCode,
            ProcessType = ProcessType.AtlasRogues,
            ConnectionAddress = conn.RemoteAddress,
            ExternalConnectionAddress = conn.ForwardedForAddress ?? conn.RemoteAddress,
            IsBinary = true,
            LanguageCode = profile.LanguageCode
        };

        LobbyPlayerInfoDto joinedPlayer;
        bool alreadyLaunched;
        lock (match.SyncRoot)
        {
            alreadyLaunched = match.GameInfo.GameStatus is GameStatus.Launched or GameStatus.Connecting or GameStatus.Loading or GameStatus.Loaded or GameStatus.Started;
            match.ParticipantConnections[conn.ConnectionId] = conn;
            match.SessionInfoByAccountId[profile.AccountId] = joinSession;

            LobbyPlayerInfoDto? existingPlayer = match.TeamInfo.TeamPlayerInfo
                .FirstOrDefault(p => p.AccountId == profile.AccountId && p.ControllingPlayerId == 0);

            if (existingPlayer is not null)
            {
                joinedPlayer = existingPlayer;
                if (alreadyLaunched)
                {
                    joinedPlayer.ReadyState = ReadyState.Ready;
                }
            }
            else
            {
                int slotIndex = match.TeamInfo.TeamPlayerInfo.Count;
                joinedPlayer = new LobbyPlayerInfoDto
                {
                    AccountId = profile.AccountId,
                    PlayerId = match.NextPlayerId++,
                    CustomGameVisualSlot = slotIndex,
                    Handle = profile.Handle,
                    TitleId = profile.SelectedTitleId,
                    BannerId = profile.SelectedForegroundBannerId,
                    EmblemId = profile.SelectedBackgroundBannerId,
                    RibbonId = profile.SelectedRibbonId,
                    Level = profile.Level,
                    IsGameOwner = false,
                    Difficulty = BotDifficulty.Hard,
                    TeamId = Team.TeamA,
                    ReadyState = alreadyLaunched ? ReadyState.Ready : ReadyState.Accepted,
                    ControllingPlayerId = 0,
                    EffectiveClientAccessLevel = ClientAccessLevel.Admin,
                    CharacterInfo = new LobbyCharacterInfoDto
                    {
                        CharacterType = profile.LastCharacter == CharacterType.None ? CharacterType.DigitalSorceress : profile.LastCharacter,
                        CharacterLevel = 1
                    }
                };
                match.TeamInfo.TeamPlayerInfo.Add(joinedPlayer);
            }

            match.GameInfo.ActivePlayers = match.TeamInfo.TeamPlayerInfo.Count;
            match.GameInfo.ActiveHumanPlayers = match.TeamInfo.TeamPlayerInfo.Count(p => !p.IsNpcBot && p.ControllingPlayerId == 0);
            match.GameInfo.AcceptedPlayers = match.TeamInfo.TeamPlayerInfo.Count;
            match.GameInfo.UpdateTimestamp = DateTime.UtcNow.Ticks;
        }

        _matchesByConnId[conn.ConnectionId] = match;

        Console.WriteLine($"[Lobby] '{profile.Handle}' (PlayerId={joinedPlayer.PlayerId}) joint Co-Op match op GameServer '{match.GameServerProcessCode}' (totaal {match.ParticipantConnections.Count} spelers).");

        LobbyGameInfoDto gameInfoForGuest = ResolveMatchGameInfoForParticipant(match, conn);

        // 1) JoinGameResponse
        await conn.SendMessageAsync(
            InsightMessageType.JoinGameResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(false); // LocalizedFailure
            },
            ct).ConfigureAwait(false);

        // 2) GameAssignmentNotification (always tailored with Relay/WAN combat address for guests!)
        await conn.SendMessageAsync(
            InsightMessageType.GameAssignmentNotification,
            callbackId: 0,
            w => ProtocolWriters.WriteGameAssignmentNotification(w, gameInfoForGuest, joinedPlayer),
            ct).ConfigureAwait(false);

        // 3) Broadcast updated GameInfoNotification to all participants
        await BroadcastGameInfoAsync(match, ct).ConfigureAwait(false);

        // If the match already launched, also push GameStatusNotification(Launched) so the late-joining client connects immediately!
        if (alreadyLaunched)
        {
            await conn.SendMessageAsync(
                InsightMessageType.GameStatusNotification,
                callbackId: 0,
                w => ProtocolWriters.WriteGameStatusNotification(w, match.GameServerProcessCode, GameStatus.Launched),
                ct).ConfigureAwait(false);
        }
        else
        {
            await TryLaunchIfReadyAsync(match, ct).ConfigureAwait(false);
        }
    }

    private async Task BroadcastGameInfoAsync(ActiveMatchSession match, CancellationToken ct = default)
    {
        List<(ClientConnection Conn, LobbyPlayerInfoDto Player)> targets;
        lock (match.SyncRoot)
        {
            targets = new List<(ClientConnection, LobbyPlayerInfoDto)>();
            foreach (ClientConnection participant in match.ParticipantConnections.Values)
            {
                if (!participant.IsOpen) continue;
                LobbyPlayerInfoDto? player = match.TeamInfo.TeamPlayerInfo
                    .FirstOrDefault(p => p.AccountId == participant.AccountId && p.ControllingPlayerId == 0)
                    ?? match.TeamInfo.TeamPlayerInfo.FirstOrDefault();
                if (player is not null)
                {
                    targets.Add((participant, player));
                }
            }
        }

        foreach (var (participant, player) in targets)
        {
            LobbyGameInfoDto gameInfoToSend = ResolveMatchGameInfoForParticipant(match, participant);
            await participant.SendMessageAsync(
                InsightMessageType.GameInfoNotification,
                callbackId: 0,
                w => ProtocolWriters.WriteGameInfoNotification(w, gameInfoToSend, match.TeamInfo, player),
                ct).ConfigureAwait(false);
        }
    }

    private async Task HandleGameInfoUpdateRequestAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        LobbyGameInfoDto? incomingGameInfo = reader.ReadNullable(LobbyGameInfoDto.Read);
        LobbyTeamInfoDto? incomingTeamInfo = reader.ReadNullable(LobbyTeamInfoDto.Read);

        if (!_matchesByConnId.TryGetValue(conn.ConnectionId, out ActiveMatchSession? match))
        {
            await conn.SendMessageAsync(
                InsightMessageType.GameInfoUpdateResponse,
                callbackId,
                w =>
                {
                    ProtocolWriters.WriteAllianceResponseHeader(w, success: false, errorMessage: "No active match");
                    w.Write(false);
                    w.Write(false);
                    w.Write(false);
                },
                ct).ConfigureAwait(false);
            return;
        }

        lock (match.SyncRoot)
        {
            if (incomingGameInfo?.GameMission is not null && !string.IsNullOrEmpty(incomingGameInfo.GameMission.Encounter))
            {
                match.GameInfo.GameMission = incomingGameInfo.GameMission;
            }

            if (!match.LaunchRequested && incomingTeamInfo is not null && incomingTeamInfo.TeamPlayerInfo.Count > 0)
            {
                // Build lookup of existing primary human slots so a stale GameInfoUpdate from Host
                // NEVER downgrades a Guest's ReadyState (Ready -> Accepted) or clobbers their self-updated CharacterInfo!
                Dictionary<long, LobbyPlayerInfoDto> existingPrimaryByAccount = new();
                foreach (LobbyPlayerInfoDto prev in match.TeamInfo.TeamPlayerInfo)
                {
                    if (!prev.IsNpcBot && prev.ControllingPlayerId == 0 && prev.AccountId != 0)
                    {
                        existingPrimaryByAccount[prev.AccountId] = prev;
                    }
                }

                // Pass 1: preserve primary PlayerIds, ReadyState (never downgrade Ready -> Accepted), and Guest CharacterInfo.
                Dictionary<long, int> primaryPlayerIdByAccount = new();
                foreach (LobbyPlayerInfoDto p in incomingTeamInfo.TeamPlayerInfo)
                {
                    if (!p.IsNpcBot && p.ControllingPlayerId == 0 && p.AccountId != 0
                        && existingPrimaryByAccount.TryGetValue(p.AccountId, out LobbyPlayerInfoDto? prev))
                    {
                        p.PlayerId = prev.PlayerId;
                        if (prev.ReadyState == ReadyState.Ready)
                        {
                            p.ReadyState = ReadyState.Ready;
                        }
                        if (p.AccountId != conn.AccountId && match.SelfUpdatedAccountIds.Contains(p.AccountId))
                        {
                            p.CharacterInfo = prev.CharacterInfo;
                        }
                        primaryPlayerIdByAccount[p.AccountId] = p.PlayerId;
                    }
                    else if (!p.IsNpcBot && p.ControllingPlayerId == 0 && p.AccountId != 0)
                    {
                        if (p.PlayerId <= 0) p.PlayerId = match.NextPlayerId++;
                        primaryPlayerIdByAccount[p.AccountId] = p.PlayerId;
                    }
                }

                // Preserve any already-joined primary human player missing from a stale incoming snapshot.
                foreach (var (accId, prev) in existingPrimaryByAccount)
                {
                    if (!primaryPlayerIdByAccount.ContainsKey(accId))
                    {
                        incomingTeamInfo.TeamPlayerInfo.Add(prev);
                        primaryPlayerIdByAccount[accId] = prev.PlayerId;
                    }
                }

                // Pass 2: assign unique PlayerIds to cloned proxy slots and align ControllingPlayerId with primary PlayerId.
                foreach (LobbyPlayerInfoDto p in incomingTeamInfo.TeamPlayerInfo)
                {
                    if (p.PlayerId <= 0)
                    {
                        p.PlayerId = match.NextPlayerId++;
                    }
                    if (p.ControllingPlayerId != 0 && p.AccountId != 0
                        && primaryPlayerIdByAccount.TryGetValue(p.AccountId, out int primaryId))
                    {
                        p.ControllingPlayerId = primaryId;
                    }
                }

                match.TeamInfo.TeamPlayerInfo = incomingTeamInfo.TeamPlayerInfo;
                match.GameInfo.ActivePlayers = match.TeamInfo.TeamPlayerInfo.Count;
                match.GameInfo.ActiveHumanPlayers = match.TeamInfo.TeamPlayerInfo.Count(p => !p.IsNpcBot && p.ControllingPlayerId == 0);
            }

            match.GameInfo.UpdateTimestamp = DateTime.UtcNow.Ticks;
        }

        Console.WriteLine($"[Lobby] GameInfoUpdate: {match.TeamInfo.TeamPlayerInfo.Count} slots ({string.Join(", ", match.TeamInfo.TeamPlayerInfo.Select(p => $"{p.CharacterInfo.CharacterType}[id={p.PlayerId},ctrl={p.ControllingPlayerId},ready={p.ReadyState}]"))})");

        LobbyGameInfoDto gameInfoForCaller = ResolveMatchGameInfoForParticipant(match, conn);
        await conn.SendMessageAsync(
            InsightMessageType.GameInfoUpdateResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.WriteNullable(gameInfoForCaller, static (wr, g) => g.Write(wr));
                w.WriteNullable(match.TeamInfo, static (wr, t) => t.Write(wr));
                w.Write(false); // LocalizedFailure
            },
            ct).ConfigureAwait(false);

        await BroadcastGameInfoAsync(match, ct).ConfigureAwait(false);

        await TryLaunchIfReadyAsync(match, ct).ConfigureAwait(false);
    }

    private async Task HandlePlayerInfoUpdateRequestAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        LobbyPlayerInfoUpdateDto update = reader.ReadNullable(LobbyPlayerInfoUpdateDto.Read) ?? new LobbyPlayerInfoUpdateDto();
        _ = reader.Remaining >= 2 ? (GameType)reader.ReadInt16() : GameType.Custom;

        PlayerProfile profile = GetProfileFor(conn);

        if (!_matchesByConnId.TryGetValue(conn.ConnectionId, out ActiveMatchSession? match))
        {
            if (update.CharacterType.HasValue)
            {
                profile.LastCharacter = update.CharacterType.Value;
                _profiles.Save(profile);
            }

            var standaloneChar = new LobbyCharacterInfoDto { CharacterType = profile.LastCharacter };
            await conn.SendMessageAsync(
                InsightMessageType.PlayerInfoUpdateResponse,
                callbackId,
                w =>
                {
                    ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                    w.Write(false); // PlayerInfo
                    w.WriteNullable(standaloneChar, static (wr, c) => c.Write(wr));
                    w.WriteNullable(update, static (wr, u) => u.Write(wr));
                    w.Write(false); // LocalizedFailure
                },
                ct).ConfigureAwait(false);
            return;
        }

        LobbyPlayerInfoDto target;
        lock (match.SyncRoot)
        {
            target = match.TeamInfo.TeamPlayerInfo.FirstOrDefault(p => p.PlayerId == update.PlayerId)
                ?? match.TeamInfo.TeamPlayerInfo.FirstOrDefault(p => p.AccountId == conn.AccountId && p.ControllingPlayerId == 0)
                ?? match.TeamInfo.TeamPlayerInfo.First();

            if (update.CharacterType.HasValue)
            {
                target.CharacterInfo.CharacterType = update.CharacterType.Value;
                if (target.ControllingPlayerId == 0)
                {
                    profile.LastCharacter = update.CharacterType.Value;
                    _profiles.Save(profile);
                }
            }

            if (update.Skin is not null)
            {
                target.CharacterInfo.SkinIndex = update.Skin[0];
                target.CharacterInfo.PatternIndex = update.Skin[1];
                target.CharacterInfo.ColorIndex = update.Skin[2];
            }

            if (update.Cards is not null)
            {
                target.CharacterInfo.PrepCard = (CardType)update.Cards[0];
                target.CharacterInfo.CombatCard = (CardType)update.Cards[1];
                target.CharacterInfo.DashCard = (CardType)update.Cards[2];
            }

            if (update.Gears is not null)
            {
                target.CharacterInfo.Gears = update.Gears.ToArray();
            }

            if (update.VfxSwaps is not null)
            {
                target.CharacterInfo.VfxSwaps = update.VfxSwaps.ToArray();
            }

            if (update.ReadyState.HasValue)
            {
                // Never downgrade Ready -> Accepted once launch is already requested.
                if (!match.LaunchRequested || update.ReadyState.Value == ReadyState.Ready)
                {
                    target.ReadyState = update.ReadyState.Value;
                }
            }

            if (target.ControllingPlayerId == 0 && target.AccountId == conn.AccountId)
            {
                match.SelfUpdatedAccountIds.Add(conn.AccountId);
            }

            match.GameInfo.UpdateTimestamp = DateTime.UtcNow.Ticks;
        }

        await conn.SendMessageAsync(
            InsightMessageType.PlayerInfoUpdateResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.WriteNullable(target, static (wr, p) => p.Write(wr));
                w.WriteNullable(target.CharacterInfo, static (wr, c) => c.Write(wr));
                w.WriteNullable(update, static (wr, u) => u.Write(wr));
                w.Write(false); // LocalizedFailure
            },
            ct).ConfigureAwait(false);

        await BroadcastGameInfoAsync(match, ct).ConfigureAwait(false);

        await TryLaunchIfReadyAsync(match, ct).ConfigureAwait(false);
    }

    private async Task TryLaunchIfReadyAsync(ActiveMatchSession match, CancellationToken ct)
    {
        bool shouldLaunch;
        lock (match.SyncRoot)
        {
            if (match.LaunchRequested)
            {
                return;
            }

            int requiredPlayers = Math.Max(1, match.GameInfo.GameMission.PlayerCount);
            bool rosterComplete = match.TeamInfo.TeamPlayerInfo.Count >= requiredPlayers;
            List<LobbyPlayerInfoDto> primaryHumans = match.TeamInfo.TeamPlayerInfo
                .Where(p => !p.IsNpcBot && p.ControllingPlayerId == 0)
                .ToList();
            bool allHumansReady = primaryHumans.Count > 0 && primaryHumans.All(p => p.ReadyState == ReadyState.Ready);
            bool allHumansHaveSession = primaryHumans.All(p => match.SessionInfoByAccountId.ContainsKey(p.AccountId));

            shouldLaunch = rosterComplete && allHumansReady && allHumansHaveSession;
            if (shouldLaunch)
            {
                match.LaunchRequested = true;
            }
        }

        if (shouldLaunch)
        {
            await LaunchMatchOnMonitorAsync(match, ct).ConfigureAwait(false);
        }
    }

    private async Task LaunchMatchOnMonitorAsync(ActiveMatchSession match, CancellationToken ct)
    {
        match.GameInfo.GameStatus = GameStatus.Launching;
        match.GameInfo.UpdateTimestamp = DateTime.UtcNow.Ticks;

        if (!_monitorServer.TryGetGameServer(match.GameServerProcessCode, match.OwnerConnection.AccountId, out ClientConnection? gsConn) || gsConn is null)
        {
            Console.WriteLine($"[Lobby] Kan match niet starten: GameServer '{match.GameServerProcessCode}' niet meer verbonden.");
            return;
        }

        var sessionMap = new Dictionary<int, LobbySessionInfoDto>();
        lock (match.SyncRoot)
        {
            foreach (LobbyPlayerInfoDto p in match.TeamInfo.TeamPlayerInfo.Where(p => !p.IsNpcBot && p.ControllingPlayerId == 0))
            {
                if (match.SessionInfoByAccountId.TryGetValue(p.AccountId, out LobbySessionInfoDto? sess))
                {
                    sessionMap[p.PlayerId] = sess;
                }
                else
                {
                    sessionMap[p.PlayerId] = match.OwnerSessionInfo;
                }
            }
        }

        await _monitorServer.SendLaunchGameAsync(gsConn, match.GameInfo, match.TeamInfo, sessionMap, ct).ConfigureAwait(false);
    }

    private ActiveMatchSession? FindMatchByProcessOrAccount(string processCode, long accountId)
    {
        if (!string.IsNullOrWhiteSpace(processCode) && _matchesByProcessCode.TryGetValue(processCode, out ActiveMatchSession? byCode))
        {
            return byCode;
        }
        if (accountId != 0)
        {
            return _matchesByProcessCode.Values.FirstOrDefault(m => m.OwnerConnection.AccountId == accountId);
        }
        return null;
    }

    private async Task HandleMonitorLaunchGameResponseAsync(
        string processCode,
        long accountId,
        bool success,
        string errorMessage,
        LobbyGameInfoDto? updatedGameInfo,
        string serverAddress)
    {
        ActiveMatchSession? match = FindMatchByProcessOrAccount(processCode, accountId);
        if (match is null)
        {
            return;
        }

        if (!success)
        {
            Console.WriteLine($"[Lobby] LaunchGameResponse mislukt voor '{processCode}': {errorMessage}");
            await EndMatchForClientAsync(match, GameResult.ServerCrashed).ConfigureAwait(false);
            return;
        }

        if (updatedGameInfo is not null)
        {
            match.GameInfo.GameServerAddress = !string.IsNullOrEmpty(updatedGameInfo.GameServerAddress)
                ? updatedGameInfo.GameServerAddress
                : serverAddress;
            match.GameInfo.GameServerHost = updatedGameInfo.GameServerHost;
        }
        else if (!string.IsNullOrEmpty(serverAddress))
        {
            match.GameInfo.GameServerAddress = serverAddress;
        }

        match.GameInfo.GameStatus = GameStatus.Launched;
        match.GameInfo.UpdateTimestamp = DateTime.UtcNow.Ticks;

        List<ClientConnection> participants;
        lock (match.SyncRoot)
        {
            // Ensure every human participant's ReadyState is Ready so AppState_AllstarsMap.Update()
            // ("IsReady() && gameStatus >= GameStatus.Launched") transitions EVERY client into AppState_GameLoading!
            foreach (LobbyPlayerInfoDto p in match.TeamInfo.TeamPlayerInfo)
            {
                if (!p.IsNpcBot && p.ControllingPlayerId == 0)
                {
                    p.ReadyState = ReadyState.Ready;
                }
            }
            participants = match.ParticipantConnections.Values.Where(c => c.IsOpen).ToList();
        }

        Console.WriteLine($"[Lobby] -> Match LAUNCHED op {match.GameInfo.GameServerAddress}! Stuur GameInfo + GameStatus(Launched) naar {participants.Count} speler(s): {string.Join(", ", participants.Select(p => $"'{p.Handle}'"))}");

        // Update Host's CoOpRelayServer combat target port if Host has an active relay tunnel.
        SplitHostPort(match.GameInfo.GameServerAddress, out _, out string reportedPort);
        if (_relayServer is not null && _relayServer.TryGetHostTunnel(match.OwnerConnection.AccountId, out RelayHostTunnel? relayTunnel) && relayTunnel is not null)
        {
            if (int.TryParse(reportedPort, out int parsedCombatPort) && parsedCombatPort > 0)
            {
                _relayServer.UpdateTargetCombatPort(match.OwnerConnection.AccountId, parsedCombatPort);
            }
        }

        foreach (ClientConnection participant in participants)
        {
            LobbyPlayerInfoDto? player;
            lock (match.SyncRoot)
            {
                player = match.TeamInfo.TeamPlayerInfo
                    .FirstOrDefault(p => p.AccountId == participant.AccountId && p.ControllingPlayerId == 0)
                    ?? match.TeamInfo.TeamPlayerInfo.FirstOrDefault();
            }
            if (player is null) continue;

            LobbyGameInfoDto gameInfoToSend = ResolveMatchGameInfoForParticipant(match, participant);
            bool isGuest = participant.ConnectionId != match.OwnerConnection.ConnectionId;
            if (isGuest && !string.Equals(gameInfoToSend.GameServerAddress, match.GameInfo.GameServerAddress, StringComparison.Ordinal))
            {
                Console.WriteLine($"[Lobby] -> Co-Op combat adres voor gast '{participant.Handle}': {gameInfoToSend.GameServerAddress}");
            }

            await participant.SendMessageAsync(
                InsightMessageType.GameInfoNotification,
                callbackId: 0,
                w => ProtocolWriters.WriteGameInfoNotification(w, gameInfoToSend, match.TeamInfo, player)).ConfigureAwait(false);

            await participant.SendMessageAsync(
                InsightMessageType.GameStatusNotification,
                callbackId: 0,
                w => ProtocolWriters.WriteGameStatusNotification(w, match.GameServerProcessCode, GameStatus.Launched)).ConfigureAwait(false);
        }
    }

    private async Task HandleMonitorGameSummaryReceivedAsync(string processCode, long accountId, GameResult result)
    {
        ActiveMatchSession? match = FindMatchByProcessOrAccount(processCode, accountId);
        if (match is null)
        {
            Console.WriteLine($"[Lobby] Waarschuwing: ServerGameSummaryNotification ontvangen voor onbekende match '{processCode}' (AccountId={accountId}, result={result}).");
            return;
        }

        // Preserve the true match outcome so subsequent GameStatus.Stopped / GameAssignmentNotification
        // triggers CombatNode.OnGameStopped(TeamAWon/TeamBWon) and awards real post-match gear & rewards!
        if (result != GameResult.NoResult)
        {
            match.GameInfo.GameResult = result;
        }

        List<ClientConnection> participants;
        lock (match.SyncRoot)
        {
            participants = match.ParticipantConnections.Values.ToList();
        }

        int missionId = match.GameInfo.GameMission.MissionId;
        bool won = result == GameResult.TeamAWon;
        int isoGain = won ? 350 : 150;

        foreach (ClientConnection participant in participants)
        {
            PlayerProfile profile = GetProfileFor(participant);
            profile.Matches++;
            if (won)
            {
                profile.Wins++;
                if (missionId >= 0)
                {
                    profile.CompletedMissionsAtDifficulty[missionId] = match.GameInfo.GameMission.Difficulty;
                }
            }

            profile.ChangeCurrency(CurrencyType.ISO, isoGain);
            _profiles.Save(profile);

            Console.WriteLine($"[Lobby] Match resultaat verwerkt voor '{profile.Handle}': {result} (MissionId={missionId}, +{isoGain} ISO). Stuur MatchResultsNotification...");

            if (participant.IsOpen)
            {
                try
                {
                    // Push MatchResultsNotification so UIGameOverScreen completes the Victory/Defeat screen and exits cleanly back to the map!
                    await participant.SendMessageAsync(
                        InsightMessageType.MatchResultsNotification,
                        callbackId: 0,
                        w => ProtocolWriters.WriteMatchResultsNotification(w, profile, missionId, result)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Lobby] Kon MatchResultsNotification niet sturen naar '{profile.Handle}': {ex.Message}");
                }
            }
            else
            {
                Console.WriteLine($"[Lobby] Waarschuwing: Lobby-verbinding voor '{profile.Handle}' was al gesloten bij MatchResultsNotification.");
            }
        }
    }

    private async Task HandleMonitorGameStatusChangedAsync(string processCode, long accountId, GameStatus status)
    {
        ActiveMatchSession? match = FindMatchByProcessOrAccount(processCode, accountId);
        if (match is null)
        {
            return;
        }

        match.GameInfo.GameStatus = status;
        match.GameInfo.UpdateTimestamp = DateTime.UtcNow.Ticks;

        List<ClientConnection> participants;
        lock (match.SyncRoot)
        {
            participants = match.ParticipantConnections.Values.Where(c => c.IsOpen).ToList();
        }

        foreach (ClientConnection participant in participants)
        {
            try
            {
                await participant.SendMessageAsync(
                    InsightMessageType.GameStatusNotification,
                    callbackId: 0,
                    w => ProtocolWriters.WriteGameStatusNotification(w, match.GameServerProcessCode, status)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Lobby] Kon GameStatusNotification({status}) niet sturen naar '{participant.Handle}': {ex.Message}");
            }
        }

        if (status == GameStatus.Stopped)
        {
            await EndMatchForClientAsync(match, match.GameInfo.GameResult).ConfigureAwait(false);
        }
    }

    private async Task HandleLeaveGameRequestAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        bool isPermanent = reader.Remaining >= 1 && reader.ReadBoolean();
        GameResult clientResult = reader.Remaining >= 2 ? (GameResult)reader.ReadInt16() : GameResult.ClientLeft;

        Console.WriteLine($"[Lobby] LeaveGameRequest van '{conn.Handle}': permanent={isPermanent}, result={clientResult}");

        if (_matchesByConnId.TryRemove(conn.ConnectionId, out ActiveMatchSession? match))
        {
            bool shouldShutdownMatch;
            lock (match.SyncRoot)
            {
                match.ParticipantConnections.Remove(conn.ConnectionId);
                shouldShutdownMatch = conn.ConnectionId == match.OwnerConnection.ConnectionId
                    || !match.ParticipantConnections.Values.Any(c => c.IsOpen);
            }

            if (shouldShutdownMatch)
            {
                if (match.GameInfo.GameResult == GameResult.NoResult)
                {
                    match.GameInfo.GameResult = clientResult;
                }
                _matchesByProcessCode.TryRemove(new KeyValuePair<string, ActiveMatchSession>(match.GameServerProcessCode, match));
                await _monitorServer.SendShutdownGameAsync(match.GameServerProcessCode, ct).ConfigureAwait(false);
            }

            GameResult finalResult = match.GameInfo.GameResult != GameResult.NoResult ? match.GameInfo.GameResult : clientResult;
            await conn.SendMessageAsync(
                InsightMessageType.GameAssignmentNotification,
                callbackId: 0,
                w => ProtocolWriters.WriteGameAssignmentNotification(w, null, null, finalResult),
                ct).ConfigureAwait(false);
        }
        else if (isPermanent)
        {
            // Fallback: even if the match entry was already cleared (e.g. Monitor status race), still unassign the client
            // with its reported GameResult so UIGameOverScreen never gets stuck after settlement.
            await conn.SendMessageAsync(
                InsightMessageType.GameAssignmentNotification,
                callbackId: 0,
                w => ProtocolWriters.WriteGameAssignmentNotification(w, null, null, clientResult),
                ct).ConfigureAwait(false);
        }

        await conn.SendMessageAsync(
            InsightMessageType.LeaveGameResponse,
            callbackId,
            w => ProtocolWriters.WriteAllianceResponseHeader(w, success: true),
            ct).ConfigureAwait(false);
    }

    private async Task EndMatchForClientAsync(ActiveMatchSession match, GameResult result)
    {
        _matchesByProcessCode.TryRemove(new KeyValuePair<string, ActiveMatchSession>(match.GameServerProcessCode, match));

        List<ClientConnection> participants;
        lock (match.SyncRoot)
        {
            participants = match.ParticipantConnections.Values.ToList();
            match.ParticipantConnections.Clear();
        }

        foreach (ClientConnection participant in participants)
        {
            _matchesByConnId.TryRemove(participant.ConnectionId, out _);
            if (participant.IsOpen)
            {
                await participant.SendMessageAsync(
                    InsightMessageType.GameAssignmentNotification,
                    callbackId: 0,
                    w => ProtocolWriters.WriteGameAssignmentNotification(w, null, null, result)).ConfigureAwait(false);
            }
        }
    }

    // ==================== STARTUP, PROGRESSION & CO-OP HANDLERS ====================

    private async Task HandleCheckAccountStatusAsync(ClientConnection conn, int callbackId, CancellationToken ct)
    {
        await conn.SendMessageAsync(
            InsightMessageType.CheckAccountStatusResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(true); // QuestOffers != null
                ProtocolWriters.WriteQuestOfferNotification(w);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandlePricesRequestAsync(ClientConnection conn, int callbackId, CancellationToken ct)
    {
        await conn.SendMessageAsync(
            InsightMessageType.PricesResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(false); // NTH (PendingPurchaseDetails) == null
                w.Write(DateTime.UtcNow.AddHours(-8).Ticks);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandlePlayerUpdateStatusAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        long accountId = reader.Remaining >= 8 ? reader.ReadInt64() : conn.AccountId;
        string statusString = reader.Remaining > 0 ? (reader.ReadString() ?? "Online") : "Online";

        await conn.SendMessageAsync(
            InsightMessageType.PlayerUpdateStatusResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(accountId);
                w.Write(statusString);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandlePlayerMatchDataAsync(ClientConnection conn, int callbackId, CancellationToken ct)
    {
        await conn.SendMessageAsync(
            InsightMessageType.PlayerMatchDataResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(0);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleCrashReportArchiveNameAsync(ClientConnection conn, int callbackId, CancellationToken ct)
    {
        await conn.SendMessageAsync(
            InsightMessageType.CrashReportArchiveNameResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write($"local_{DateTime.UtcNow:yyyyMMdd_HHmmss}.zip");
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleCheckRafStatusAsync(ClientConnection conn, int callbackId, CancellationToken ct)
    {
        await conn.SendMessageAsync(
            InsightMessageType.CheckRAFStatusResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write("LOCAL-RAF");
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleMissionListRequestAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        int difficulty = reader.Remaining >= 2 ? reader.ReadInt16() : 0;

        await conn.SendMessageAsync(
            InsightMessageType.MissionListResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(true); // CompletedMissions
                ProtocolWriters.WriteLobbyMissionList(w, Array.Empty<MissionDataDto>(), difficulty);
                w.Write(true); // AvailableMissions (all real missions from missions.json)
                ProtocolWriters.WriteLobbyMissionList(w, _missions.AllMissions, difficulty);
                w.Write(true); // UnavailableMissions
                ProtocolWriters.WriteLobbyMissionList(w, Array.Empty<MissionDataDto>(), difficulty);
                w.Write(true); // AvailableContracts
                ProtocolWriters.WriteLobbyMissionList(w, Array.Empty<MissionDataDto>(), difficulty);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleClearMissionsAsync(ClientConnection conn, int callbackId, CancellationToken ct)
    {
        await conn.SendMessageAsync(
            InsightMessageType.ClearMissionsResponse,
            callbackId,
            w => ProtocolWriters.WriteAllianceResponseHeader(w, success: true),
            ct).ConfigureAwait(false);
    }

    private async Task HandleUnlockProgressionCharacterAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        CharacterType charType = (CharacterType)reader.ReadByte();
        PlayerProfile profile = GetProfileFor(conn);

        UnlockProgressionCharacterResult result;
        if (profile.Characters.TryGetValue(charType, out CharacterProgressModel? existing) && existing.Unlocked)
        {
            result = UnlockProgressionCharacterResult.AlreadyUnlocked;
        }
        else
        {
            if (existing is null)
            {
                existing = new CharacterProgressModel { CharacterType = charType, Unlocked = true };
                profile.Characters[charType] = existing;
            }
            else
            {
                existing.Unlocked = true;
            }

            _profiles.Save(profile);
            result = UnlockProgressionCharacterResult.Success;
            Console.WriteLine($"[Lobby] Freelancer {charType} ontgrendeld voor '{profile.Handle}'.");
        }

        await conn.SendMessageAsync(
            InsightMessageType.UnlockProgressionCharacterResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write((byte)result);
            },
            ct).ConfigureAwait(false);

        if (profile.Characters.TryGetValue(charType, out CharacterProgressModel? updated))
        {
            await conn.SendMessageAsync(
                InsightMessageType.PlayerCharacterDataUpdateNotification,
                callbackId: 0,
                w =>
                {
                    ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                    w.Write(true);
                    ProtocolWriters.WritePersistedCharacterData(w, updated, profile.UpdateDateUtc);
                },
                ct).ConfigureAwait(false);
        }
    }

    private async Task HandleChangeProgressionCurrencyAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        CurrencyType currencyType = (CurrencyType)reader.ReadByte();
        int delta = reader.ReadInt32();

        PlayerProfile profile = GetProfileFor(conn);
        int newTotal = profile.ChangeCurrency(currencyType, delta);
        _profiles.Save(profile);

        Console.WriteLine($"[Lobby] Valuta gewijzigd voor '{profile.Handle}': {currencyType} {(delta >= 0 ? "+" : "")}{delta} -> totaal {newTotal}");

        await conn.SendMessageAsync(
            InsightMessageType.ChangeProgressionCurrencyResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write((byte)currencyType);
                w.Write(delta);
                w.Write(newTotal);
            },
            ct).ConfigureAwait(false);

        CurrencyBalanceModel bal = profile.Currencies[currencyType];
        await conn.SendMessageAsync(
            InsightMessageType.BankBalanceChangeNotification,
            callbackId: 0,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(true);
                w.Write((int)bal.Type);
                w.Write(bal.Amount);
                w.Write(bal.TotalSpent);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleResetProgressionCurrencyAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        CurrencyType currencyType = (CurrencyType)reader.ReadByte();
        PlayerProfile profile = GetProfileFor(conn);
        profile.ResetCurrency(currencyType);
        _profiles.Save(profile);

        await conn.SendMessageAsync(
            InsightMessageType.ResetProgressionCurrencyResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write((byte)currencyType);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleStoreChallengeProgressAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        PlayerProfile profile = GetProfileFor(conn);

        int completedCount = reader.ReadInt32();
        for (int i = 0; i < completedCount; i++)
        {
            uint id = reader.ReadUInt32();
            bool complete = reader.ReadBoolean();
            profile.CompletedChallenges[id] = new ChallengeEntry { Complete = complete };
        }

        int conditionCount = reader.ReadInt32();
        for (int i = 0; i < conditionCount; i++)
        {
            uint id = reader.ReadUInt32();
            bool complete = reader.ReadBoolean();
            double value = reader.ReadDouble();
            profile.ChallengeConditions[id] = new ChallengeEntry { Complete = complete, Value = value };
        }

        int xpCount = reader.ReadInt32();
        for (int i = 0; i < xpCount; i++)
        {
            CharacterType ch = (CharacterType)reader.ReadInt32();
            double xp = reader.ReadDouble();
            profile.FreelancerXp[ch] = xp;
        }

        _profiles.Save(profile);
        Console.WriteLine($"[Lobby] Challenge-progressie opgeslagen voor '{profile.Handle}' (completed={completedCount}, conds={conditionCount}, xp={xpCount}).");

        await conn.SendMessageAsync(
            InsightMessageType.StoreChallengeProgressResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(true);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleRefreshBankDataAsync(ClientConnection conn, int callbackId, CancellationToken ct)
    {
        PlayerProfile profile = GetProfileFor(conn);
        await conn.SendMessageAsync(
            InsightMessageType.RefreshBankDataResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(true);
                ProtocolWriters.WriteCurrencyWallet(w, profile);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleGameplayOverridesRequestAsync(ClientConnection conn, int callbackId, CancellationToken ct)
    {
        await conn.SendMessageAsync(
            InsightMessageType.GameplayOverridesResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(true);
                ProtocolWriters.WriteLobbyGameplayOverrides(w);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandlePreviousGameInfoRequestAsync(ClientConnection conn, int callbackId, CancellationToken ct)
    {
        ActiveMatchSession? activeMatch = FindActiveMatchForAccount(conn.AccountId);
        LobbyGameInfoDto? prevInfo = activeMatch is not null
            ? ResolveMatchGameInfoForParticipant(activeMatch, conn)
            : null;

        if (prevInfo is not null)
        {
            Console.WriteLine($"[Lobby] PreviousGameInfo gevonden voor '{conn.Handle}': match '{prevInfo.GameServerProcessCode}' ({prevInfo.GameStatus}) op {prevInfo.GameServerAddress}.");
        }

        await conn.SendMessageAsync(
            InsightMessageType.PreviousGameInfoResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.WriteNullable(prevInfo, static (wr, g) => g.Write(wr));
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleRejoinGameRequestAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        LobbyGameInfoDto? requestedGameInfo = reader.ReadNullable(LobbyGameInfoDto.Read);
        bool accept = reader.Remaining >= 1 && reader.ReadBoolean();

        ActiveMatchSession? match = null;
        if (!string.IsNullOrWhiteSpace(requestedGameInfo?.GameServerProcessCode))
        {
            _matchesByProcessCode.TryGetValue(requestedGameInfo.GameServerProcessCode, out match);
        }
        match ??= FindActiveMatchForAccount(conn.AccountId);

        if (!accept || match is null)
        {
            await conn.SendMessageAsync(
                InsightMessageType.RejoinGameResponse,
                callbackId,
                w => ProtocolWriters.WriteAllianceResponseHeader(w, success: true),
                ct).ConfigureAwait(false);
            return;
        }

        LobbyPlayerInfoDto? player;
        lock (match.SyncRoot)
        {
            match.ParticipantConnections[conn.ConnectionId] = conn;
            if (_sessionsByConnId.TryGetValue(conn.ConnectionId, out LobbySessionInfoDto? sess))
            {
                match.SessionInfoByAccountId[conn.AccountId] = sess;
            }
            player = match.TeamInfo.TeamPlayerInfo
                .FirstOrDefault(p => p.AccountId == conn.AccountId && p.ControllingPlayerId == 0)
                ?? match.TeamInfo.TeamPlayerInfo.FirstOrDefault();
        }
        _matchesByConnId[conn.ConnectionId] = match;

        await _monitorServer.SendReconnectPlayerAsync(match.GameServerProcessCode, conn.AccountId, conn.SessionToken, ct).ConfigureAwait(false);

        LobbyGameInfoDto gameInfoToSend = ResolveMatchGameInfoForParticipant(match, conn);
        Console.WriteLine($"[Lobby] '{conn.Handle}' herverbindt met lopende match '{match.GameServerProcessCode}' op {gameInfoToSend.GameServerAddress}.");

        await conn.SendMessageAsync(
            InsightMessageType.RejoinGameResponse,
            callbackId,
            w => ProtocolWriters.WriteAllianceResponseHeader(w, success: true),
            ct).ConfigureAwait(false);

        await conn.SendMessageAsync(
            InsightMessageType.GameAssignmentNotification,
            callbackId: 0,
            w => ProtocolWriters.WriteGameAssignmentNotification(w, gameInfoToSend, player, GameResult.NoResult, reconnection: true),
            ct).ConfigureAwait(false);

        if (player is not null)
        {
            await conn.SendMessageAsync(
                InsightMessageType.GameInfoNotification,
                callbackId: 0,
                w => ProtocolWriters.WriteGameInfoNotification(w, gameInfoToSend, match.TeamInfo, player),
                ct).ConfigureAwait(false);
        }

        await conn.SendMessageAsync(
            InsightMessageType.GameStatusNotification,
            callbackId: 0,
            w => ProtocolWriters.WriteGameStatusNotification(w, match.GameServerProcessCode, GameStatus.Launched),
            ct).ConfigureAwait(false);
    }

    private ActiveMatchSession? FindActiveMatchForAccount(long accountId)
    {
        if (accountId == 0) return null;
        foreach (ActiveMatchSession m in _matchesByProcessCode.Values)
        {
            if (m.GameInfo.GameStatus is not (GameStatus.Launched or GameStatus.Connecting or GameStatus.Loading or GameStatus.Loaded or GameStatus.Started))
            {
                continue;
            }

            lock (m.SyncRoot)
            {
                if (m.TeamInfo.TeamPlayerInfo.Any(p => p.AccountId == accountId && p.ControllingPlayerId == 0))
                {
                    return m;
                }
            }
        }
        return null;
    }

    private LobbyGameInfoDto ResolveMatchGameInfoForParticipant(ActiveMatchSession match, ClientConnection participant)
    {
        bool isGuest = participant.ConnectionId != match.OwnerConnection.ConnectionId;
        if (!isGuest || string.IsNullOrWhiteSpace(match.GameInfo.GameServerAddress))
        {
            return match.GameInfo;
        }

        if (_relayServer is not null && _relayServer.TryGetHostTunnel(match.OwnerConnection.AccountId, out RelayHostTunnel? relayTunnel) && relayTunnel is not null)
        {
            string relayHost = ResolveRelayHostForClient(participant);
            return CloneGameInfoWithAddress(match.GameInfo, $"{relayHost}:{relayTunnel.PublicCombatPort}");
        }

        string hostPublicIp = ExtractIp(match.OwnerConnection.ForwardedForAddress ?? match.OwnerConnection.RemoteAddress);
        SplitHostPort(match.GameInfo.GameServerAddress, out string reportedHostIp, out string reportedPort);
        string participantIp = ExtractIp(participant.ForwardedForAddress ?? participant.RemoteAddress);
        bool isRemoteGuest = !string.Equals(participantIp, hostPublicIp, StringComparison.OrdinalIgnoreCase)
            && !CoOpSessionInfo.IsLoopback(participantIp)
            && !CoOpSessionInfo.IsPrivateIpv4(participantIp);

        if (isRemoteGuest
            && !string.IsNullOrEmpty(reportedPort)
            && (CoOpSessionInfo.IsPrivateIpv4(reportedHostIp) || CoOpSessionInfo.IsLoopback(reportedHostIp)))
        {
            string? wanTarget = !string.IsNullOrEmpty(hostPublicIp) && !CoOpSessionInfo.IsPrivateIpv4(hostPublicIp) && !CoOpSessionInfo.IsLoopback(hostPublicIp)
                ? hostPublicIp
                : (!string.IsNullOrWhiteSpace(_config.PublicHostname) ? _config.PublicHostname.Trim() : null);

            if (!string.IsNullOrEmpty(wanTarget))
            {
                return CloneGameInfoWithAddress(match.GameInfo, $"{wanTarget}:{reportedPort}");
            }
        }

        return match.GameInfo;
    }

    private async Task HandleUpdateUiStateAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        UIStateIdentifier uiState = (UIStateIdentifier)reader.ReadInt16();
        int stateValue = reader.ReadInt32();

        PlayerProfile profile = GetProfileFor(conn);
        profile.UiStates[uiState] = stateValue;
        _profiles.Save(profile);

        await conn.SendMessageAsync(
            InsightMessageType.UpdateUIStateResponse,
            callbackId,
            w => ProtocolWriters.WriteAllianceResponseHeader(w, success: true),
            ct).ConfigureAwait(false);
    }

    private async Task HandleMarkTutorialSkippedAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        TutorialVersion progress = (TutorialVersion)reader.ReadByte();
        PlayerProfile profile = GetProfileFor(conn);
        profile.TutorialProgress = progress;
        _profiles.Save(profile);

        await conn.SendMessageAsync(
            InsightMessageType.MarkTutorialSkippedResponse,
            callbackId,
            w => ProtocolWriters.WriteAllianceResponseHeader(w, success: true),
            ct).ConfigureAwait(false);
    }

    private async Task HandleSelectTitleAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        int titleId = reader.ReadInt32();
        PlayerProfile profile = GetProfileFor(conn);
        profile.SelectedTitleId = titleId;
        _profiles.Save(profile);

        await conn.SendMessageAsync(
            InsightMessageType.SelectTitleResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(profile.SelectedTitleId);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleSelectBannerAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        int bannerId = reader.ReadInt32();
        PlayerProfile profile = GetProfileFor(conn);
        profile.SelectedForegroundBannerId = bannerId;
        _profiles.Save(profile);

        await conn.SendMessageAsync(
            InsightMessageType.SelectBannerResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(profile.SelectedForegroundBannerId);
                w.Write(profile.SelectedBackgroundBannerId);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleSelectRibbonAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        int ribbonId = reader.ReadInt32();
        PlayerProfile profile = GetProfileFor(conn);
        profile.SelectedRibbonId = ribbonId;
        _profiles.Save(profile);

        await conn.SendMessageAsync(
            InsightMessageType.SelectRibbonResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(profile.SelectedRibbonId);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleSetDevTagAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        bool active = reader.ReadBoolean();
        PlayerProfile profile = GetProfileFor(conn);
        profile.DisplayDevTag = active;
        _profiles.Save(profile);

        await conn.SendMessageAsync(
            InsightMessageType.SetDevTagResponse,
            callbackId,
            w => ProtocolWriters.WriteAllianceResponseHeader(w, success: true),
            ct).ConfigureAwait(false);
    }

    private async Task HandleRegisterCoOpSessionAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        string rawSessionId = reader.ReadString() ?? string.Empty;
        string listenAddress = reader.ReadString() ?? string.Empty;
        string internalListenAddress = reader.ReadString() ?? string.Empty;
        short listenPort = reader.ReadInt16();

        string sessionId = CoOpSessionRegistry.NormalizeSessionId(rawSessionId);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            // Must be a full GUID because Link.ValidateWeblink() calls Guid.TryParse()!
            sessionId = Guid.NewGuid().ToString("D");
        }

        string hostPublicIp = ExtractIp(conn.ForwardedForAddress ?? conn.RemoteAddress);
        string effectiveListenAddress = string.IsNullOrWhiteSpace(listenAddress) ? hostPublicIp : listenAddress.Trim();
        string effectiveInternalAddress = string.IsNullOrWhiteSpace(internalListenAddress) ? effectiveListenAddress : internalListenAddress.Trim();

        var session = new CoOpSessionInfo
        {
            SessionId = sessionId,
            HostConnectionId = conn.ConnectionId,
            HostAccountId = conn.AccountId,
            HostHandle = conn.Handle,
            ListenAddress = effectiveListenAddress,
            InternalListenAddress = effectiveInternalAddress,
            HostPublicIp = hostPublicIp,
            ListenPort = listenPort,
            JoinBaseUrl = _config.CoOpJoinBaseUrl
        };
        session.MemberAccountIds.Add(conn.AccountId);
        session.KnownMemberAccountIds.Add(conn.AccountId);

        bool created = _coopSessions.TryRegister(session);
        Console.WriteLine($"[CoOp] Sessie '{sessionId}' registratie={(created ? "OK" : "BESTAAT_AL")} host='{conn.Handle}' ({effectiveListenAddress} / lan={effectiveInternalAddress} / wan={hostPublicIp} : {listenPort})");
        if (created)
        {
            if (_relayServer is not null && _relayServer.TryGetHostTunnel(conn.AccountId, out RelayHostTunnel? relayTunnel) && relayTunnel is not null)
            {
                ushort actualLobbyPort = unchecked((ushort)listenPort);
                _relayServer.UpdateTargetLobbyPort(conn.AccountId, actualLobbyPort);
                string relayHost = ResolveRelayHostForClient(conn);
                Console.WriteLine($"[CoOp]   Relay Tunnel ACTIEF: {relayHost}:{relayTunnel.PublicLobbyPort} -> host 127.0.0.1:{actualLobbyPort} (Combat :{relayTunnel.PublicCombatPort})");
            }
            Console.WriteLine($"[CoOp]   In-game Paste Link : {session.InGameJoinLink}");
            if (_config.CoOpWebPort > 0)
            {
                string webHost = !string.IsNullOrWhiteSpace(_config.PublicHostname)
                    ? _config.PublicHostname.Trim()
                    : conn.ResolveAdvertisedHost(_config.AdvertisedLobbyAddress);
                Console.WriteLine($"[CoOp]   Web Invite Link    : http://{webHost}:{_config.CoOpWebPort}/join/{session.SessionId}");
            }
        }

        await conn.SendMessageAsync(
            InsightMessageType.RegisterCoOpSessionResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: created, errorMessage: created ? string.Empty : "Session already exists");
                w.Write(sessionId);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleJoinCoOpSessionAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        string rawSessionId = reader.ReadString() ?? string.Empty;
        string sessionId = CoOpSessionRegistry.NormalizeSessionId(rawSessionId);
        bool hasSession = _coopSessions.TryGet(sessionId, out CoOpSessionInfo? session) && session is not null;
        bool allowed = hasSession && session!.CanJoinOrReconnect(conn.AccountId, _config.AllowRejoinLockedCoOpSessions);

        if (allowed && session is not null)
        {
            bool isReconnect;
            lock (session.MemberAccountIds)
            {
                isReconnect = session.IsLocked || session.KnownMemberAccountIds.Contains(conn.AccountId);
                session.MemberAccountIds.Add(conn.AccountId);
                session.KnownMemberAccountIds.Add(conn.AccountId);
            }

            string clientIp = ExtractIp(conn.ForwardedForAddress ?? conn.RemoteAddress);
            string[] addresses;
            short effectivePort;

            if (_relayServer is not null && _relayServer.TryGetHostTunnel(session.HostAccountId, out RelayHostTunnel? relayTunnel) && relayTunnel is not null)
            {
                _relayServer.UpdateTargetLobbyPort(session.HostAccountId, unchecked((ushort)session.ListenPort));
                string relayHost = ResolveRelayHostForClient(conn);
                addresses = new[] { relayHost };
                effectivePort = (short)relayTunnel.PublicLobbyPort;
                Console.WriteLine($"[CoOp] '{conn.Handle}' (IP={clientIp}) {(isReconnect ? "herverbindt met" : "joint")} sessie '{session.SessionId}' via RELAY -> [{relayHost}]:{effectivePort} (-> host 127.0.0.1:{relayTunnel.TargetLobbyPort})");
            }
            else
            {
                string? publicFallback = !string.IsNullOrWhiteSpace(_config.PublicHostname) ? _config.PublicHostname.Trim() : null;
                addresses = session.GetCandidateAddressesForClient(clientIp, publicFallback);
                effectivePort = session.ListenPort;
                Console.WriteLine($"[CoOp] '{conn.Handle}' (IP={clientIp}) joint sessie '{session.SessionId}' -> [{string.Join(", ", addresses)}]:{effectivePort}");
            }

            await conn.SendMessageAsync(
                InsightMessageType.JoinCoOpSessionResponse,
                callbackId,
                w =>
                {
                    ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                    w.Write(session.SessionId);
                    w.Write(addresses.Length);
                    foreach (string addr in addresses) w.Write(addr);
                    w.Write(effectivePort);
                },
                ct).ConfigureAwait(false);
            return;
        }

        string err = session is { IsLocked: true } ? "Co-op session is locked" : "Co-op session not found";
        Console.WriteLine($"[CoOp] Join geweigerd voor '{sessionId}': {err}");

        await conn.SendMessageAsync(
            InsightMessageType.JoinCoOpSessionResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: false, errorMessage: err);
                w.Write(sessionId);
                w.Write(0);
                w.Write((short)0);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleLockCoOpSessionAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        string sessionId = reader.ReadString() ?? string.Empty;
        bool ok = _coopSessions.TryLock(sessionId, out _);
        Console.WriteLine($"[CoOp] Sessie '{sessionId}' lock={(ok ? "OK" : "NIET_GEVONDEN")}");

        await conn.SendMessageAsync(
            InsightMessageType.LockCoOpSessionResponse,
            callbackId,
            w => ProtocolWriters.WriteAllianceResponseHeader(w, success: ok, errorMessage: ok ? string.Empty : "Session not found"),
            ct).ConfigureAwait(false);
    }

    private void HandleCloseCoOpSession(ClientConnection conn, MirrorBinaryReader reader)
    {
        string sessionId = reader.ReadString() ?? string.Empty;
        if (_coopSessions.Close(sessionId, out _))
        {
            Console.WriteLine($"[CoOp] Sessie '{sessionId}' gesloten door '{conn.Handle}'.");
        }
    }

    private void HandleLeaveCoOpSession(MirrorBinaryReader reader)
    {
        string sessionId = reader.ReadString() ?? string.Empty;
        long accountId = reader.ReadInt64();
        _coopSessions.RemoveMember(sessionId, accountId);
    }

    private void HandleCustomKeyBinds(ClientConnection conn, MirrorBinaryReader reader)
    {
        int count = reader.ReadInt32();
        PlayerProfile profile = GetProfileFor(conn);
        profile.KeyCodeMapping.Clear();
        for (int i = 0; i < count; i++)
        {
            int key = reader.ReadInt32();
            bool hasVal = reader.ReadBoolean();
            if (hasVal)
            {
                profile.KeyCodeMapping[key] = new KeyCodeDataModel
                {
                    Primary = reader.ReadInt32(),
                    ModifierKey1 = reader.ReadInt32(),
                    AdditionalModifierKey1 = reader.ReadInt32(),
                    Secondary = reader.ReadInt32(),
                    ModifierKey2 = reader.ReadInt32(),
                    AdditionalModifierKey2 = reader.ReadInt32()
                };
            }
        }
        _profiles.Save(profile);
    }

    private void HandleOverrideLanguage(ClientConnection conn, MirrorBinaryReader reader)
    {
        string? lang = reader.ReadString();
        if (!string.IsNullOrWhiteSpace(lang))
        {
            conn.LanguageCode = lang;
            PlayerProfile profile = GetProfileFor(conn);
            profile.LanguageCode = lang;
            _profiles.Save(profile);
        }
    }

    private async Task HandleResetAllProgressAsync(ClientConnection conn, CancellationToken ct)
    {
        PlayerProfile profile = GetProfileFor(conn);
        _profiles.ResetProfile(profile);
        Console.WriteLine($"[Lobby] Alle progressie gereset voor '{profile.Handle}'.");

        await conn.SendMessageAsync(
            InsightMessageType.PlayerAccountDataUpdateNotification,
            callbackId: 0,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(true);
                ProtocolWriters.WritePersistedAccountData(w, profile);
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleEquipGearAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        int gearId = reader.ReadInt32();
        int slot = reader.ReadInt32();
        var characterType = (CharacterType)reader.ReadByte();

        PlayerProfile profile = GetProfileFor(conn);
        if (profile.Characters.TryGetValue(characterType, out CharacterProgressModel? ch) && slot >= 0 && slot < ch.Gears.Length)
        {
            ch.Gears[slot] = gearId;
            _profiles.Save(profile);
        }

        GearInstanceDto? gearDto = null;
        if (gearId >= 0 && gearId < _gears.AllTemplates.Count)
        {
            gearDto = _gears.CreateGearInstance(_gears.AllTemplates[gearId], gearId, conn.AccountId);
            gearDto.EquippedTo = (short)characterType;
            gearDto.Slot = slot;
        }

        await conn.SendMessageAsync(
            InsightMessageType.EquipGearResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.WriteNullable(gearDto, static (wr, g) => g.Write(wr));
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleUnequipGearAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        // Note exact wire order in UnequipGearRequest.cs: characterType (byte) FIRST, then gearId (int32)!
        var characterType = (CharacterType)reader.ReadByte();
        int gearId = reader.ReadInt32();

        PlayerProfile profile = GetProfileFor(conn);
        if (profile.Characters.TryGetValue(characterType, out CharacterProgressModel? ch))
        {
            for (int i = 0; i < ch.Gears.Length; i++)
            {
                if (ch.Gears[i] == gearId)
                {
                    ch.Gears[i] = -1;
                }
            }
            _profiles.Save(profile);
        }

        GearInstanceDto? gearDto = null;
        if (gearId >= 0 && gearId < _gears.AllTemplates.Count)
        {
            gearDto = _gears.CreateGearInstance(_gears.AllTemplates[gearId], gearId, conn.AccountId);
            gearDto.EquippedTo = 0;
            gearDto.Slot = 0;
        }

        await conn.SendMessageAsync(
            InsightMessageType.UnequipGearResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.WriteNullable(gearDto, static (wr, g) => g.Write(wr));
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleRemoveGearsAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        int count = reader.ReadInt32();
        var removedIds = new List<int>(Math.Max(0, count));
        PlayerProfile profile = GetProfileFor(conn);

        for (int i = 0; i < count; i++)
        {
            var characterType = (CharacterType)reader.ReadByte();
            int gearId = reader.ReadInt32();
            removedIds.Add(gearId);

            if (profile.Characters.TryGetValue(characterType, out CharacterProgressModel? ch))
            {
                for (int s = 0; s < ch.Gears.Length; s++)
                {
                    if (ch.Gears[s] == gearId)
                    {
                        ch.Gears[s] = -1;
                    }
                }
            }
        }

        _profiles.Save(profile);

        await conn.SendMessageAsync(
            InsightMessageType.RemoveGearsResponse,
            callbackId,
            w =>
            {
                ProtocolWriters.WriteAllianceResponseHeader(w, success: true);
                w.Write(removedIds.Count);
                foreach (int id in removedIds)
                {
                    w.Write(id);
                }
                w.Write(0); // NotFoundIds
            },
            ct).ConfigureAwait(false);
    }

    private async Task HandleAddConsumableAsync(ClientConnection conn, int callbackId, MirrorBinaryReader reader, CancellationToken ct)
    {
        int guidCount = reader.ReadInt32();
        uint[] guids = new uint[Math.Max(0, guidCount)];
        for (int i = 0; i < guids.Length; i++)
        {
            guids[i] = reader.ReadUInt32();
        }

        int countLen = reader.ReadInt32();
        int[] counts = new int[Math.Max(0, countLen)];
        for (int i = 0; i < counts.Length; i++)
        {
            counts[i] = reader.ReadInt32();
        }

        PlayerProfile profile = GetProfileFor(conn);
        int pairs = Math.Min(guids.Length, counts.Length);
        for (int i = 0; i < pairs; i++)
        {
            profile.Consumables.TryGetValue(guids[i], out int current);
            profile.Consumables[guids[i]] = Math.Max(0, current + counts[i]);
        }
        _profiles.Save(profile);

        await conn.SendMessageAsync(
            InsightMessageType.AddConsumableResponse,
            callbackId,
            w => ProtocolWriters.WriteAllianceResponseHeader(w, success: true),
            ct).ConfigureAwait(false);
    }

    private async Task HandleFallbackAsync(ClientConnection conn, InsightMessageType msgType, int callbackId, CancellationToken ct)
    {
        Console.WriteLine($"[Lobby] Ongeïmplementeerd bericht ontvangen: {msgType} (id={(short)msgType}, cb={callbackId})");
        if (callbackId > 0)
        {
            InsightMessageType responseType = (InsightMessageType)((short)msgType + 1);
            await conn.SendMessageAsync(
                responseType,
                callbackId,
                w => ProtocolWriters.WriteAllianceResponseHeader(w, success: false, errorMessage: $"Not implemented on local server: {msgType}"),
                ct).ConfigureAwait(false);
        }
    }

    private static List<string> ReadStringList(MirrorBinaryReader reader)
    {
        int count = reader.ReadInt32();
        var list = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            string? s = reader.ReadString();
            if (!string.IsNullOrEmpty(s)) list.Add(s);
        }
        return list;
    }

    private PlayerProfile GetProfileFor(ClientConnection conn) =>
        _profiles.GetOrCreateProfile(conn.AccountId, conn.UserName, conn.Handle, conn.LanguageCode);

    private string ResolveRelayHostForClient(ClientConnection conn)
    {
        string clientIp = ExtractIp(conn.ForwardedForAddress ?? conn.RemoteAddress);
        if (CoOpSessionInfo.IsLoopback(clientIp))
        {
            return "127.0.0.1";
        }
        if (!string.IsNullOrWhiteSpace(_config.PublicHostname))
        {
            return _config.PublicHostname.Trim();
        }
        return conn.ResolveAdvertisedHost(_config.AdvertisedLobbyAddress);
    }

    private static string ExtractIp(string remoteEndPoint)
    {
        int lastColon = remoteEndPoint.LastIndexOf(':');
        string ip = lastColon > 0 ? remoteEndPoint[..lastColon].Trim('[', ']') : remoteEndPoint;
        if (ip.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase))
        {
            ip = ip[7..];
        }
        return ip;
    }

    private static void SplitHostPort(string address, out string host, out string port)
    {
        int lastColon = address.LastIndexOf(':');
        if (lastColon > 0 && lastColon < address.Length - 1)
        {
            host = address[..lastColon].Trim('[', ']');
            port = address[(lastColon + 1)..];
        }
        else
        {
            host = address;
            port = string.Empty;
        }
    }

    private static LobbyGameInfoDto CloneGameInfoWithAddress(LobbyGameInfoDto src, string newAddress) => new()
    {
        GameServerProcessCode = src.GameServerProcessCode,
        MonitorServerProcessCode = src.MonitorServerProcessCode,
        GameServerAddress = newAddress,
        GameServerHost = src.GameServerHost,
        CreateTimestamp = src.CreateTimestamp,
        UpdateTimestamp = src.UpdateTimestamp,
        GameStatus = src.GameStatus,
        GameResult = src.GameResult,
        IsActive = src.IsActive,
        ActivePlayers = src.ActivePlayers,
        ActiveHumanPlayers = src.ActiveHumanPlayers,
        AcceptedPlayers = src.AcceptedPlayers,
        GameMission = src.GameMission
    };

    public ValueTask DisposeAsync() => _host.DisposeAsync();
}
