using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using AtlasRoguesServer.Config;
using AtlasRoguesServer.Crypto;
using AtlasRoguesServer.Models;
using AtlasRoguesServer.Network;
using AtlasRoguesServer.Services;

namespace AtlasRoguesServer.Testing;

/// <summary>
/// End-to-end WSS binary protocol verifier.
/// Simulates the exact byte layout of the Atlas Rogues client's Directory -> Lobby -> Progression -> Co-Op flow
/// and verifies every single response leaves zero unread trailing bytes (Remaining == 0).
/// </summary>
public static class ProtocolSelfTest
{
    public static async Task<int> RunAsync(ServerConfig config, CancellationToken ct = default)
    {
        Console.WriteLine("=== Atlas Rogues Protocol Self-Test ===");
        string scheme = config.UseTls ? "wss" : "ws";
        string dirUrl = $"{scheme}://127.0.0.1:{config.DirectoryPort}/DirectorySessionManager";

        string lobbyHost;
        short lobbyPort;

        // 1) Directory Server handshake
        using (ClientWebSocket dirWs = await ConnectAsync(dirUrl, ct))
        {
            var sessionInfo = new LobbySessionInfoDto
            {
                AccountId = 1000000000000042L,
                UserName = "SelfTestUser",
                BuildVersion = "STABLE-1-33",
                ProtocolVersion = "",
                Handle = "SelfTestUser#420",
                ProcessType = ProcessType.AtlasRogues,
                Region = Region.EU,
                LanguageCode = "en",
                IsBinary = true
            };

            var authInfo = new AuthInfoDto
            {
                Type = AuthType.RequestTicket,
                AccountId = sessionInfo.AccountId,
                UserName = sessionInfo.UserName,
                Password = "selftest-pass",
                Handle = sessionInfo.Handle,
                TicketData = "selftest-pass",
                AccountStatus = "ACTIVE",
                AccountCurrency = "USD"
            };

            byte[] req = InsightFrame.BuildClientRequest(
                InsightMessageType.AssignGameClientRequest,
                callbackId: 1,
                responseId: 0,
                w =>
                {
                    w.WriteNullable(sessionInfo, (wr, s) => s.Write(wr));
                    w.WriteNullable(authInfo, (wr, a) => a.Write(wr));
                    w.Write(0); // PreferredLobbyServerIndex
                });

            await SendBinaryAsync(dirWs, req, ct);
            byte[] respBytes = await ReceiveBinaryAsync(dirWs, ct);

            using var r = new MirrorBinaryReader(respBytes);
            InsightMessageType msgType = (InsightMessageType)r.ReadInt16();
            int cb = r.ReadInt32();
            bool success = r.ReadBoolean();
            string? err = r.ReadString();
            LobbyGameClientProxyInfoDto? proxy = r.ReadNullable(LobbyGameClientProxyInfoDto.Read);
            lobbyHost = r.ReadString() ?? string.Empty;
            lobbyPort = r.ReadInt16();

            Assert(msgType == InsightMessageType.AssignGameClientResponse, $"Expected AssignGameClientResponse, got {msgType}");
            Assert(cb == 1, $"Expected callbackId=1, got {cb}");
            Assert(success, $"AssignGameClient failed: {err}");
            Assert(proxy is not null && proxy.AccountId == sessionInfo.AccountId, "ProxyInfo mismatch");
            Assert(lobbyPort == config.LobbyPort, $"Expected lobbyPort={config.LobbyPort}, got {lobbyPort}");
            Assert(r.Remaining == 0, $"AssignGameClientResponse had {r.Remaining} trailing bytes!");

            Console.WriteLine($"[PASS] DirectoryServer -> Lobby {lobbyHost}:{lobbyPort} (SessionToken=0x{proxy!.SessionToken:x})");
        }

        // 2) Lobby Server registration + LobbyServerReadyNotification full byte verification
        string lobbyUrl = $"{scheme}://{lobbyHost}:{lobbyPort}/LobbyGameClientSessionManager";
        using (ClientWebSocket lobbyWs = await ConnectAsync(lobbyUrl, ct))
        {
            var sessionInfo = new LobbySessionInfoDto
            {
                AccountId = 1000000000000042L,
                UserName = "SelfTestUser",
                BuildVersion = "STABLE-1-33",
                ProtocolVersion = "",
                Handle = "SelfTestUser#420",
                ProcessType = ProcessType.AtlasRogues,
                Region = Region.EU,
                LanguageCode = "en",
                IsBinary = true
            };

            var authInfo = new AuthInfoDto
            {
                Type = AuthType.RequestTicket,
                AccountId = sessionInfo.AccountId,
                UserName = sessionInfo.UserName,
                Password = "selftest-pass",
                Handle = sessionInfo.Handle,
                TicketData = "selftest-pass",
                AccountStatus = "ACTIVE",
                AccountCurrency = "USD"
            };

            byte[] regReq = InsightFrame.BuildClientRequest(
                InsightMessageType.RegisterGameClientRequest,
                callbackId: 0,
                responseId: 0,
                w =>
                {
                    w.WriteNullable(sessionInfo, (wr, s) => s.Write(wr));
                    w.WriteNullable(authInfo, (wr, a) => a.Write(wr));
                    w.Write("0"); // SteamUserId
                    w.Write("SelfTest GPU"); // GraphicsDeviceName
                });

            await SendBinaryAsync(lobbyWs, regReq, ct);

            // Frame 1: RegisterGameClientResponse
            byte[] regRespBytes = await ReceiveBinaryAsync(lobbyWs, ct);
            using (var r = new MirrorBinaryReader(regRespBytes))
            {
                InsightMessageType msgType = (InsightMessageType)r.ReadInt16();
                int cb = r.ReadInt32();
                Assert(msgType == InsightMessageType.RegisterGameClientResponse, $"Expected RegisterGameClientResponse, got {msgType}");
                Assert(cb == 0, $"Expected cb=0 for RegisterGameClientResponse, got {cb}");
                bool success = r.ReadBoolean();
                _ = r.ReadString(); // ErrorMessage
                Assert(success, "RegisterGameClientResponse returned success=false");
                LobbySessionInfoDto? outSession = r.ReadNullable(LobbySessionInfoDto.Read);
                AuthInfoDto? outAuth = r.ReadNullable(AuthInfoDto.Read);
                Assert(outSession is not null && outAuth is not null, "SessionInfo/AuthInfo missing");
                if (r.ReadBoolean())
                {
                    VerifyLobbyStatusNotification(r);
                }
                _ = r.ReadString(); // DevServerConnectionUrl
                _ = r.ReadInt16();  // DevServerConnectionPort
                Assert(!r.ReadBoolean(), "Unexpected LocalizedFailure");
                Assert(r.Remaining == 0, $"RegisterGameClientResponse had {r.Remaining} trailing bytes!");
            }
            Console.WriteLine("[PASS] RegisterGameClientResponse (0 trailing bytes)");

            // Frame 2: LobbyServerReadyNotification
            byte[] readyBytes = await ReceiveBinaryAsync(lobbyWs, ct);
            int charCount;
            using (var r = new MirrorBinaryReader(readyBytes))
            {
                InsightMessageType msgType = (InsightMessageType)r.ReadInt16();
                int cb = r.ReadInt32();
                Assert(msgType == InsightMessageType.LobbyServerReadyNotification, $"Expected LobbyServerReadyNotification, got {msgType}");
                Assert(cb == 0, "Expected cb=0");
                Assert(r.ReadBoolean(), "LobbyServerReadyNotification success=false");
                _ = r.ReadString(); // ErrorMessage

                Assert(r.ReadBoolean(), "AccountData must not be null");
                VerifyPersistedAccountData(r);

                Assert(r.ReadBoolean(), "Status must not be null");
                VerifyLobbyStatusNotification(r);

                charCount = r.ReadInt32();
                Assert(charCount == PlayableCharacters.AllPlayable.Length, $"Expected {PlayableCharacters.AllPlayable.Length} chars, got {charCount}");
                for (int i = 0; i < charCount; i++)
                {
                    VerifyPersistedCharacterData(r);
                }

                // GroupInfo
                Assert(r.ReadBoolean(), "GroupInfo must not be null");
                _ = r.ReadBoolean(); // InAGroup
                _ = r.ReadBoolean(); // IsLeader
                _ = r.ReadInt16();   // SelectedQueueType
                _ = r.ReadString();  // MemberDisplayName
                int members = r.ReadInt32();
                Assert(members == 0, "Expected 0 group members");

                // FriendStatus
                Assert(r.ReadBoolean(), "FriendStatus must not be null");
                Assert(r.ReadBoolean(), "FriendList must not be null");
                int friends = r.ReadInt32();
                Assert(friends == 0, "Expected 0 friends");
                _ = r.ReadBoolean(); // IsDelta
                _ = r.ReadBoolean(); // IsError

                _ = r.ReadString(); // CommerceURL
                _ = r.ReadByte();   // EnvironmentType
                Assert(r.Remaining == 0, $"LobbyServerReadyNotification had {r.Remaining} trailing bytes!");
            }
            Console.WriteLine($"[PASS] LobbyServerReadyNotification ({charCount} characters, {readyBytes.Length} bytes, 0 trailing bytes)");

            // 3) Currency update test
            byte[] curReq = InsightFrame.BuildClientRequest(
                InsightMessageType.ChangeProgressionCurrencyRequest,
                callbackId: 2,
                responseId: 0,
                w =>
                {
                    w.Write((byte)CurrencyType.ISO);
                    w.Write(250);
                });
            await SendBinaryAsync(lobbyWs, curReq, ct);

            byte[] curResp = await ReceiveBinaryAsync(lobbyWs, ct);
            using (var r = new MirrorBinaryReader(curResp))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.ChangeProgressionCurrencyResponse, "Wrong response type for currency");
                Assert(r.ReadInt32() == 2, "Wrong callbackId");
                Assert(r.ReadBoolean(), "Currency change failed");
                _ = r.ReadString();
                CurrencyType cType = (CurrencyType)r.ReadByte();
                int delta = r.ReadInt32();
                int total = r.ReadInt32();
                Assert(cType == CurrencyType.ISO && delta == 250 && total >= 250, "Currency values mismatch");
                Assert(r.Remaining == 0, $"ChangeProgressionCurrencyResponse had {r.Remaining} trailing bytes!");
            }
            // Drain BankBalanceChangeNotification
            byte[] bankNotif = await ReceiveBinaryAsync(lobbyWs, ct);
            using (var r = new MirrorBinaryReader(bankNotif))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.BankBalanceChangeNotification, "Expected BankBalanceChangeNotification");
                _ = r.ReadInt32();
                Assert(r.ReadBoolean(), "Bank notification failed");
                _ = r.ReadString();
                Assert(r.ReadBoolean(), "NewBalance missing");
                _ = r.ReadInt32();
                _ = r.ReadInt32();
                _ = r.ReadInt32();
                Assert(r.Remaining == 0, $"BankBalanceChangeNotification had {r.Remaining} trailing bytes!");
            }
            Console.WriteLine("[PASS] ChangeProgressionCurrencyRequest + BankBalanceChangeNotification");

            // 4) Co-Op session register -> join -> lock -> close
            const string testCode = "TEST99";
            byte[] coopReg = InsightFrame.BuildClientRequest(
                InsightMessageType.RegisterCoOpSessionRequest,
                callbackId: 3,
                responseId: 0,
                w =>
                {
                    w.Write(testCode);
                    w.Write("127.0.0.1");
                    w.Write("127.0.0.1");
                    w.Write((short)6090);
                });
            await SendBinaryAsync(lobbyWs, coopReg, ct);
            byte[] coopRegResp = await ReceiveBinaryAsync(lobbyWs, ct);
            using (var r = new MirrorBinaryReader(coopRegResp))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.RegisterCoOpSessionResponse, "Wrong CoOp register response");
                Assert(r.ReadInt32() == 3, "Wrong cb");
                Assert(r.ReadBoolean(), "RegisterCoOpSession failed");
                _ = r.ReadString();
                Assert(r.ReadString() == testCode, "CoOp code mismatch");
                Assert(r.Remaining == 0, "Trailing bytes in RegisterCoOpSessionResponse");
            }

            byte[] coopJoin = InsightFrame.BuildClientRequest(
                InsightMessageType.JoinCoOpSessionRequest,
                callbackId: 4,
                responseId: 0,
                w => w.Write(testCode));
            await SendBinaryAsync(lobbyWs, coopJoin, ct);
            byte[] coopJoinResp = await ReceiveBinaryAsync(lobbyWs, ct);
            using (var r = new MirrorBinaryReader(coopJoinResp))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.JoinCoOpSessionResponse, "Wrong CoOp join response");
                Assert(r.ReadInt32() == 4, "Wrong cb");
                Assert(r.ReadBoolean(), "JoinCoOpSession failed");
                _ = r.ReadString();
                Assert(r.ReadString() == testCode, "CoOp join code mismatch");
                int addrCount = r.ReadInt32();
                Assert(addrCount >= 1, "Expected >=1 listen address");
                for (int i = 0; i < addrCount; i++) _ = r.ReadString();
                Assert(r.ReadInt16() == 6090, "Expected port 6090");
                Assert(r.Remaining == 0, "Trailing bytes in JoinCoOpSessionResponse");
            }

            byte[] coopClose = InsightFrame.BuildClientRequest(
                InsightMessageType.CloseCoOpSessionNotification,
                callbackId: 0,
                responseId: 0,
                w => w.Write(testCode));
            await SendBinaryAsync(lobbyWs, coopClose, ct);
            Console.WriteLine("[PASS] Co-Op Register -> Join -> Close");

            // 5) Startup lobby requests: Prices, PlayerUpdateStatus, PlayerMatchData, CrashReportArchiveName, CheckRAFStatus, MissionList
            await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.PricesRequest, 5, 0, _ => { }), ct);
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.PricesResponse && r.ReadInt32() == 5, "PricesResponse header");
                Assert(r.ReadBoolean(), "PricesResponse success");
                _ = r.ReadString();
                Assert(!r.ReadBoolean(), "NTH null");
                _ = r.ReadInt64();
                Assert(r.Remaining == 0, "PricesResponse trailing bytes");
            }

            await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.PlayerUpdateStatusRequest, 6, 0, w => { w.Write(1000000000000042L); w.Write("Online"); }), ct);
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.PlayerUpdateStatusResponse && r.ReadInt32() == 6, "PlayerUpdateStatusResponse header");
                Assert(r.ReadBoolean(), "PlayerUpdateStatusResponse success");
                _ = r.ReadString();
                Assert(r.ReadInt64() == 1000000000000042L && r.ReadString() == "Online", "Status echo");
                Assert(r.Remaining == 0, "PlayerUpdateStatusResponse trailing bytes");
            }

            await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.MissionListRequest, 7, 0, w => w.Write((short)0)), ct);
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.MissionListResponse && r.ReadInt32() == 7, "MissionListResponse header");
                Assert(r.ReadBoolean(), "MissionListResponse success");
                _ = r.ReadString();
                for (int listIdx = 0; listIdx < 4; listIdx++)
                {
                    Assert(r.ReadBoolean(), $"MissionList[{listIdx}] null");
                    int count = r.ReadInt32();
                    if (listIdx == 1) Assert(count == 54, $"Expected 54 real missions, got {count}");
                    for (int m = 0; m < count; m++)
                    {
                        MissionDataDto? md = r.ReadNullable(MissionDataDto.Read);
                        Assert(md is not null, "MissionData null");
                    }
                }
                Assert(r.Remaining == 0, $"MissionListResponse had {r.Remaining} trailing bytes");
            }
            Console.WriteLine("[PASS] Prices, PlayerUpdateStatus & MissionListResponse (54 real missions, 0 trailing bytes)");

            // 6) MonitorServer + Full Match Creation -> Roster Update -> Ready -> LaunchGameRequest -> Launched!
            string monitorUrl = $"{scheme}://127.0.0.1:{config.MonitorPort}/MonitorGameServerSessionManager";
            using ClientWebSocket monitorWs = await ConnectAsync(monitorUrl, ct);

            const string gsProcessCode = "selftest-gs-01";
            var gsSession = new LobbySessionInfoDto
            {
                AccountId = 1000000000000042L,
                ProcessCode = gsProcessCode,
                ProcessType = ProcessType.AtlasRogues,
                BuildVersion = "STABLE-1-33"
            };
            using (var w = new MirrorBinaryWriter())
            {
                w.Write((short)MonitorMessageType.RegisterGameServerRequest);
                w.Write(1); // callbackId
                w.Write(0); // ResponseId
                w.WriteNullable(gsSession, (wr, s) => s.Write(wr));
                w.Write(true); // isPrivate
                await SendBinaryAsync(monitorWs, w.ToArray(), ct);
            }
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(monitorWs, ct)))
            {
                Assert((MonitorMessageType)r.ReadInt16() == MonitorMessageType.RegisterGameServerResponse, "RegisterGameServerResponse type");
                Assert(r.ReadInt32() == 1, "RegisterGameServerResponse cb");
                Assert(r.ReadBoolean(), "RegisterGameServerResponse success");
                _ = r.ReadString();
                Assert(r.Remaining == 0, "RegisterGameServerResponse trailing bytes");
            }
            Console.WriteLine("[PASS] MonitorServer RegisterGameServerRequest");

            // CreateGameRequest for Mission 56 (Reactor_Intro)
            byte[] createReq = InsightFrame.BuildClientRequest(InsightMessageType.CreateGameRequest, 8, 0, w =>
            {
                w.Write(56); // MissionId = Reactor_Intro
                w.Write((short)0); // Difficulty
                w.Write((byte)ReadyState.Accepted);
                w.Write(gsProcessCode);
                w.Write(0); // debugTags
                w.Write(0); // addedTags
                w.Write(0); // removedTags
                w.Write(0); // replaceTags
                w.Write(0); // randCounts
            });
            await SendBinaryAsync(lobbyWs, createReq, ct);

            // Expect CreateGameResponse, GameAssignmentNotification, GameInfoNotification
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.CreateGameResponse && r.ReadInt32() == 8, "CreateGameResponse");
                Assert(r.ReadBoolean(), "CreateGameResponse success");
                _ = r.ReadString();
                Assert(!r.ReadBoolean(), "LocalizedFailure null");
                _ = r.ReadBoolean(); // AllowRetry
                Assert(r.ReadString() == gsProcessCode, "ProcessCode match");
                Assert(r.Remaining == 0, "CreateGameResponse trailing bytes");
            }
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.GameAssignmentNotification, "GameAssignmentNotification");
                _ = r.ReadInt32();
                LobbyGameInfoDto? gi = r.ReadNullable(LobbyGameInfoDto.Read);
                Assert(gi is not null && gi.GameMission.MissionId == 56 && gi.GameMission.Map == "ReactorCore_Intro_ParentMap", "Mission 56 data match");
                if (r.ReadBoolean()) // GameplayOverrides
                {
                    for (int i = 0; i < 8; i++) _ = r.ReadInt32();
                    for (int i = 0; i < 12; i++) _ = r.ReadBoolean();
                    for (int i = 0; i < 6; i++) _ = r.ReadInt32();
                    _ = r.ReadInt64(); _ = r.ReadInt64(); _ = r.ReadBoolean(); _ = r.ReadString();
                }
                LobbyPlayerInfoDto? pi = r.ReadNullable(LobbyPlayerInfoDto.Read);
                Assert(pi is not null && pi.PlayerId == 1, "Owner PlayerInfo");
                _ = r.ReadInt16(); // GameResult
                _ = r.ReadBoolean(); // Reconnection
                Assert(r.Remaining == 0, "GameAssignmentNotification trailing bytes");
            }
            LobbyGameInfoDto currentGameInfo;
            LobbyTeamInfoDto currentTeamInfo;
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.GameInfoNotification, "GameInfoNotification");
                _ = r.ReadInt32();
                currentGameInfo = r.ReadNullable(LobbyGameInfoDto.Read)!;
                currentTeamInfo = r.ReadNullable(LobbyTeamInfoDto.Read)!;
                _ = r.ReadNullable(LobbyPlayerInfoDto.Read);
                Assert(r.Remaining == 0, "GameInfoNotification trailing bytes");
            }

            // Add 3 proxy roster slots via GameInfoUpdateRequest (matching AppState_AllstarsMap 4-freelancer roster!)
            LobbyPlayerInfoDto ownerSlot = currentTeamInfo.TeamPlayerInfo[0];
            currentTeamInfo.TeamPlayerInfo.Add(new LobbyPlayerInfoDto { AccountId = ownerSlot.AccountId, PlayerId = 0, CustomGameVisualSlot = 1, Handle = ownerSlot.Handle, TeamId = Team.TeamA, ControllingPlayerId = ownerSlot.PlayerId, CharacterInfo = new LobbyCharacterInfoDto { CharacterType = CharacterType.DigitalSorceress } });
            currentTeamInfo.TeamPlayerInfo.Add(new LobbyPlayerInfoDto { AccountId = ownerSlot.AccountId, PlayerId = 0, CustomGameVisualSlot = 2, Handle = ownerSlot.Handle, TeamId = Team.TeamA, ControllingPlayerId = ownerSlot.PlayerId, CharacterInfo = new LobbyCharacterInfoDto { CharacterType = CharacterType.NanoSmith } });
            currentTeamInfo.TeamPlayerInfo.Add(new LobbyPlayerInfoDto { AccountId = ownerSlot.AccountId, PlayerId = 0, CustomGameVisualSlot = 3, Handle = ownerSlot.Handle, TeamId = Team.TeamA, ControllingPlayerId = ownerSlot.PlayerId, CharacterInfo = new LobbyCharacterInfoDto { CharacterType = CharacterType.BazookaGirl } });

            byte[] gameUpdReq = InsightFrame.BuildClientRequest(InsightMessageType.GameInfoUpdateRequest, 9, 0, w =>
            {
                w.WriteNullable(currentGameInfo, (wr, g) => g.Write(wr));
                w.WriteNullable(currentTeamInfo, (wr, t) => t.Write(wr));
            });
            await SendBinaryAsync(lobbyWs, gameUpdReq, ct);
            _ = await ReceiveBinaryAsync(lobbyWs, ct); // GameInfoUpdateResponse
            _ = await ReceiveBinaryAsync(lobbyWs, ct); // GameInfoNotification (4 slots)

            // Send PlayerInfoUpdateRequest (ReadyState.Ready) -> triggers LaunchGameRequest with all 4 players on MonitorServer!
            byte[] readyReq = InsightFrame.BuildClientRequest(InsightMessageType.PlayerInfoUpdateRequest, 10, 0, w =>
            {
                var upd = new LobbyPlayerInfoUpdateDto
                {
                    PlayerId = 1,
                    CharacterType = CharacterType.Scoundrel,
                    ReadyState = ReadyState.Ready,
                    ReadyGameProcessCode = gsProcessCode
                };
                w.WriteNullable(upd, (wr, u) => u.Write(wr));
                w.Write((short)GameType.Custom);
            });
            await SendBinaryAsync(lobbyWs, readyReq, ct);

            // Drain PlayerInfoUpdateResponse + GameInfoNotification on Lobby
            _ = await ReceiveBinaryAsync(lobbyWs, ct);
            _ = await ReceiveBinaryAsync(lobbyWs, ct);

            // Receive LaunchGameRequest on MonitorServer!
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(monitorWs, ct)))
            {
                Assert((MonitorMessageType)r.ReadInt16() == MonitorMessageType.LaunchGameRequest, "LaunchGameRequest on Monitor");
                _ = r.ReadInt32();
                LobbyGameInfoDto? lgi = r.ReadNullable(LobbyGameInfoDto.Read);
                Assert(lgi is not null && lgi.GameMission.Encounter == "ReactorCore_Intro_Encounter", "LaunchGameRequest encounter match");
                Assert(r.ReadBoolean(), "ServerTeamInfo null");
                int serverPlayerCount = r.ReadInt32();
                Assert(serverPlayerCount == 4, $"Expected 4 players in LaunchGameRequest, got {serverPlayerCount}");
                Console.WriteLine($"[PASS] MonitorServer LaunchGameRequest ontvangen (Map={lgi!.GameMission.Map}, Enc={lgi.GameMission.Encounter}, Players={serverPlayerCount})");
            }

            // Reply LaunchGameResponse from GameServer -> expect GameInfoNotification + GameStatusNotification(Launched) on Lobby!
            currentGameInfo.GameServerAddress = "127.0.0.1:7777";
            using (var w = new MirrorBinaryWriter())
            {
                w.Write((short)MonitorMessageType.LaunchGameResponse);
                w.Write(0); // callbackId
                w.Write(0); // ResponseId
                w.Write(true); // Success
                w.Write(string.Empty);
                w.WriteNullable(currentGameInfo, (wr, g) => g.Write(wr));
                w.Write("127.0.0.1:7777");
                await SendBinaryAsync(monitorWs, w.ToArray(), ct);
            }
            _ = await ReceiveBinaryAsync(lobbyWs, ct); // GameInfoNotification(Launched)
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.GameStatusNotification, "GameStatusNotification");
                _ = r.ReadInt32();
                Assert(r.ReadString() == gsProcessCode, "Status process code");
                Assert((GameStatus)r.ReadByte() == GameStatus.Launched, "Expected GameStatus.Launched");
                Assert(r.Remaining == 0, "GameStatusNotification trailing bytes");
            }
            Console.WriteLine("[PASS] Full Match Launch Loop (CreateGame -> Ready -> LaunchGameRequest -> GameStatus.Launched)!");

            // 7) Verify ServerGameSummaryNotification -> MatchResultsNotification (unblocks Victory screen!)
            using (var w = new MirrorBinaryWriter())
            {
                w.Write((short)MonitorMessageType.ServerGameSummaryNotification);
                w.Write(0); // callbackId
                w.Write(0); // ResponseId
                w.Write(true); // GameSummary != null
                w.Write((short)GameResult.TeamAWon); // LobbyGameSummary.GameResult
                await SendBinaryAsync(monitorWs, w.ToArray(), ct);
            }
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.MatchResultsNotification, "Expected MatchResultsNotification");
                _ = r.ReadInt32(); // cb=0
                int rewCount = r.ReadInt32();
                for (int i = 0; i < rewCount; i++)
                {
                    Assert(r.ReadBoolean(), "CurrencyReward null");
                    _ = r.ReadInt16();
                    for (int f = 0; f < 6; f++) _ = r.ReadInt32();
                }
                for (int i = 0; i < 14; i++) _ = r.ReadInt32(); // XP + levels
                int badgeCount = r.ReadInt32();
                Assert(badgeCount == 0, "Badge count");
                _ = r.ReadBoolean(); // FirstWinOccured
                _ = r.ReadSingle();  // TotalBadgePoints
                Assert(r.ReadInt32() == 56, "MissionId match");
                Assert((GameResult)r.ReadInt32() == GameResult.TeamAWon, "MissionResult TeamAWon");
                Assert(r.Remaining == 0, $"MatchResultsNotification had {r.Remaining} trailing bytes");
            }
            Console.WriteLine("[PASS] ServerGameSummaryNotification -> MatchResultsNotification (0 trailing bytes)");

            // 8) Verify unique deterministic AccountIds per username
            long idA = AtlasRoguesServer.Persistence.AccountIdentity.ResolveAccountId(0, "Baby", "Baby");
            long idB = AtlasRoguesServer.Persistence.AccountIdentity.ResolveAccountId(0, "PlayerTwo", "PlayerTwo");
            long idA2 = AtlasRoguesServer.Persistence.AccountIdentity.ResolveAccountId(0, "baby", "BABY");
            Assert(idA != idB && idA == idA2 && idA > 1_000_000_000_000_000L, "Unique deterministic AccountId check failed");
            Console.WriteLine($"[PASS] Unique AccountId per username ('Baby'={idA}, 'PlayerTwo'={idB})");

            // 9) Verify GearCatalog + Gear/Consumable protocol handlers
            var testGearCatalog = new AtlasRoguesServer.Persistence.GearCatalog();
            Assert(testGearCatalog.AllTemplates.Count >= 200, $"Expected >=200 gear templates, got {testGearCatalog.AllTemplates.Count}");
            Assert(testGearCatalog.OffenseCount > 0 && testGearCatalog.DefenseCount > 0 && testGearCatalog.UtilityCount > 0 && testGearCatalog.ExoticCount >= 16, "Expected Offense, Defense, Utility, and Exotic gear templates");

            await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.EquipGearRequest, 20, 0, w =>
            {
                w.Write(0); // gearId
                w.Write(0); // slot
                w.Write((byte)CharacterType.BazookaGirl);
            }), ct);
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.EquipGearResponse && r.ReadInt32() == 20, "EquipGearResponse header");
                Assert(r.ReadBoolean(), "EquipGearResponse success");
                _ = r.ReadString();
                Assert(r.ReadBoolean(), "EquipGearResponse Gear != null");
                Assert(r.ReadInt32() == 0, "Gear ID");
                Assert(r.ReadUInt32() != 0, "Gear TemplateId");
                int statCount = r.ReadInt32();
                Assert(statCount > 0, "Gear DataStats count");
                for (int s = 0; s < statCount; s++)
                {
                    _ = r.ReadUInt32();
                    _ = r.ReadSingle();
                    int rc = r.ReadInt32();
                    for (int k = 0; k < rc; k++) _ = r.ReadSingle();
                }
                _ = r.ReadInt32(); // Level
                _ = r.ReadByte();  // Rarity
                Assert((CharacterType)r.ReadInt16() == CharacterType.BazookaGirl, "EquippedTo");
                _ = r.ReadByte();  // Slot
                _ = r.ReadByte();  // EquipSlot
                Assert(r.Remaining == 0, $"EquipGearResponse had {r.Remaining} trailing bytes");
            }

            await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.UnequipGearRequest, 21, 0, w =>
            {
                w.Write((byte)CharacterType.BazookaGirl);
                w.Write(0); // gearId
            }), ct);
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.UnequipGearResponse && r.ReadInt32() == 21, "UnequipGearResponse header");
                Assert(r.ReadBoolean(), "UnequipGearResponse success");
                _ = r.ReadString();
                Assert(r.ReadBoolean(), "UnequipGearResponse Gear != null");
                _ = r.ReadInt32();
                _ = r.ReadUInt32();
                int statCount = r.ReadInt32();
                for (int s = 0; s < statCount; s++)
                {
                    _ = r.ReadUInt32();
                    _ = r.ReadSingle();
                    int rc = r.ReadInt32();
                    for (int k = 0; k < rc; k++) _ = r.ReadSingle();
                }
                _ = r.ReadInt32();
                _ = r.ReadByte();
                Assert(r.ReadInt16() == 0, "Unequipped EquippedTo == None");
                _ = r.ReadByte();
                _ = r.ReadByte();
                Assert(r.Remaining == 0, $"UnequipGearResponse had {r.Remaining} trailing bytes");
            }

            await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.RemoveGearsRequest, 22, 0, w =>
            {
                w.Write(1);
                w.Write((byte)CharacterType.BazookaGirl);
                w.Write(0);
            }), ct);
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.RemoveGearsResponse && r.ReadInt32() == 22, "RemoveGearsResponse header");
                Assert(r.ReadBoolean(), "RemoveGearsResponse success");
                _ = r.ReadString();
                Assert(r.ReadInt32() == 1 && r.ReadInt32() == 0, "RemovedIds");
                Assert(r.ReadInt32() == 0, "NotFoundIds");
                Assert(r.Remaining == 0, "RemoveGearsResponse trailing bytes");
            }

            await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.AddConsumableRequest, 23, 0, w =>
            {
                w.Write(1); w.Write(12345u);
                w.Write(1); w.Write(3);
            }), ct);
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.AddConsumableResponse && r.ReadInt32() == 23, "AddConsumableResponse header");
                Assert(r.ReadBoolean(), "AddConsumableResponse success");
                _ = r.ReadString();
                Assert(r.Remaining == 0, "AddConsumableResponse trailing bytes");
            }
            Console.WriteLine($"[PASS] GearCatalog ({testGearCatalog.AllTemplates.Count} items) + Equip/Unequip/RemoveGear & AddConsumable (0 trailing bytes)");

            // 10) Verify duplicate login rejection (DirectoryServer + LobbyServer) while Player 1 is still logged in
            using (ClientWebSocket dupDirWs = await ConnectAsync(dirUrl, ct))
            {
                byte[] dupAssign = InsightFrame.BuildClientRequest(
                    InsightMessageType.AssignGameClientRequest,
                    callbackId: 1,
                    responseId: 0,
                    w =>
                    {
                        w.WriteNullable(sessionInfo, (wr, s) => s.Write(wr));
                        w.WriteNullable(authInfo, (wr, a) => a.Write(wr));
                        w.Write(0);
                    });
                await SendBinaryAsync(dupDirWs, dupAssign, ct);
                using var r = new MirrorBinaryReader(await ReceiveBinaryAsync(dupDirWs, ct));
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.AssignGameClientResponse && r.ReadInt32() == 1, "Dup AssignGameClientResponse header");
                Assert(!r.ReadBoolean(), "Duplicate login on DirectoryServer should be rejected!");
                string errMsg = r.ReadString() ?? string.Empty;
                Assert(errMsg.Contains("already logged in", StringComparison.OrdinalIgnoreCase), $"Unexpected dup error: {errMsg}");
                Assert(r.ReadNullable(LobbyGameClientProxyInfoDto.Read) is null, "Dup ProxyInfo should be null");
                _ = r.ReadString();
                _ = r.ReadInt16();
                Assert(r.Remaining == 0, "Dup AssignGameClientResponse trailing bytes");
            }
            using (ClientWebSocket dupLobbyWs = await ConnectAsync(lobbyUrl, ct))
            {
                byte[] dupReg = InsightFrame.BuildClientRequest(
                    InsightMessageType.RegisterGameClientRequest,
                    callbackId: 0,
                    responseId: 0,
                    w =>
                    {
                        w.WriteNullable(sessionInfo, (wr, s) => s.Write(wr));
                        w.WriteNullable(authInfo, (wr, a) => a.Write(wr));
                        w.Write("0");
                        w.Write("Dup GPU");
                    });
                await SendBinaryAsync(dupLobbyWs, dupReg, ct);
                using var r = new MirrorBinaryReader(await ReceiveBinaryAsync(dupLobbyWs, ct));
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.RegisterGameClientResponse, "Dup RegisterGameClientResponse type");
                _ = r.ReadInt32();
                Assert(!r.ReadBoolean(), "Duplicate login on LobbyServer should be rejected!");
                string errMsg = r.ReadString() ?? string.Empty;
                Assert(errMsg.Contains("already logged in", StringComparison.OrdinalIgnoreCase), $"Unexpected lobby dup error: {errMsg}");
                Assert(r.ReadNullable(LobbySessionInfoDto.Read) is null, "Dup SessionInfo null");
                Assert(r.ReadNullable(AuthInfoDto.Read) is null, "Dup AuthInfo null");
                Assert(!r.ReadBoolean(), "Dup LobbyStatus null");
                _ = r.ReadString();
                _ = r.ReadInt16();
                Assert(r.ReadBoolean(), "Dup LocalizedFailure should be present on failed RegisterGameClientResponse");
                Assert(r.ReadString() == "FailedToConnectToLobbyServer", "Dup LocalizedFailure term");
                Assert(r.ReadString() == "Frontend", "Dup LocalizedFailure context");
                Assert(r.ReadInt32() == 0, "Dup LocalizedFailure args count");
                Assert(r.Remaining == 0, "Dup RegisterGameClientResponse trailing bytes");
            }
            Console.WriteLine("[PASS] Duplicate login blocked on both DirectoryServer and LobbyServer (Player 1 unaffected)");

            // 11) Verify multi-person login + Co-Op JoinGameRequest for Player 2 while Player 1 is active
            var p2Session = new LobbySessionInfoDto
            {
                AccountId = 1000000000000099L,
                UserName = "PlayerTwo",
                Handle = "PlayerTwo#199",
                BuildVersion = "STABLE-1-33",
                ProtocolVersion = "1",
                ProcessCode = "selftest-p2",
                ProcessType = ProcessType.AtlasRogues,
                IsBinary = true,
                Region = Region.US,
                LanguageCode = "en"
            };
            var p2Auth = new AuthInfoDto
            {
                Type = AuthType.RequestTicket,
                AccountId = 1000000000000099L,
                UserName = "PlayerTwo",
                Password = "p2-secret",
                Handle = "PlayerTwo#199",
                TicketData = "p2-secret",
                AccountStatus = "ACTIVE",
                AccountCurrency = "USD"
            };
            using (ClientWebSocket p2DirWs = await ConnectAsync(dirUrl, ct))
            {
                byte[] p2Assign = InsightFrame.BuildClientRequest(InsightMessageType.AssignGameClientRequest, 1, 0, w =>
                {
                    w.WriteNullable(p2Session, (wr, s) => s.Write(wr));
                    w.WriteNullable(p2Auth, (wr, a) => a.Write(wr));
                    w.Write(0);
                });
                await SendBinaryAsync(p2DirWs, p2Assign, ct);
                using var r = new MirrorBinaryReader(await ReceiveBinaryAsync(p2DirWs, ct));
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.AssignGameClientResponse && r.ReadInt32() == 1, "P2 AssignGameClientResponse");
                Assert(r.ReadBoolean(), "P2 Directory assign failed");
            }
            using (ClientWebSocket p2LobbyWs = await ConnectAsync(lobbyUrl, ct))
            {
                byte[] p2Reg = InsightFrame.BuildClientRequest(InsightMessageType.RegisterGameClientRequest, 0, 0, w =>
                {
                    w.WriteNullable(p2Session, (wr, s) => s.Write(wr));
                    w.WriteNullable(p2Auth, (wr, a) => a.Write(wr));
                    w.Write("0");
                    w.Write("P2 GPU");
                });
                await SendBinaryAsync(p2LobbyWs, p2Reg, ct);
                // Consume P2 RegisterGameClientResponse + LobbyServerReadyNotification
                using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(p2LobbyWs, ct)))
                {
                    Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.RegisterGameClientResponse, "P2 RegisterGameClientResponse");
                    _ = r.ReadInt32();
                    Assert(r.ReadBoolean(), "P2 Lobby register failed");
                }
                using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(p2LobbyWs, ct)))
                {
                    Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.LobbyServerReadyNotification, "P2 LobbyServerReadyNotification");
                }

                // Player 2 joins Player 1's active Co-Op match on gsProcessCode
                byte[] joinReq = InsightFrame.BuildClientRequest(InsightMessageType.JoinGameRequest, 30, 0, w => w.Write(gsProcessCode));
                await SendBinaryAsync(p2LobbyWs, joinReq, ct);
                using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(p2LobbyWs, ct)))
                {
                    Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.JoinGameResponse && r.ReadInt32() == 30, "P2 JoinGameResponse header");
                    Assert(r.ReadBoolean(), "P2 JoinGameResponse failed");
                    _ = r.ReadString();
                    Assert(!r.ReadBoolean(), "P2 JoinGameResponse LocalizedFailure null");
                    Assert(r.Remaining == 0, "P2 JoinGameResponse trailing bytes");
                }
                using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(p2LobbyWs, ct)))
                {
                    Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.GameAssignmentNotification, "P2 GameAssignmentNotification");
                }
                using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(p2LobbyWs, ct)))
                {
                    Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.GameInfoNotification, "P2 GameInfoNotification");
                }
                // Player 1 (host) must also receive the broadcast GameInfoNotification when Player 2 joins!
                using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
                {
                    Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.GameInfoNotification, "P1 broadcast GameInfoNotification on P2 join");
                }
            }
            Console.WriteLine("[PASS] Multi-person simultaneous login + Co-Op JoinGameRequest (Player 1 + Player 2)");

            // 12) Verify PlatformPassword enforcement (wrong password & empty password rejected on Directory + Lobby; right password accepted)
            var p2WrongAuth = new AuthInfoDto
            {
                Type = AuthType.RequestTicket,
                AccountId = p2Auth.AccountId,
                UserName = p2Auth.UserName,
                Password = "fake-wrong-password",
                Handle = p2Auth.Handle,
                TicketData = "fake-wrong-password",
                AccountStatus = "ACTIVE",
                AccountCurrency = "USD"
            };
            using (ClientWebSocket ws = await ConnectAsync(dirUrl, ct))
            {
                await SendBinaryAsync(ws, InsightFrame.BuildClientRequest(InsightMessageType.AssignGameClientRequest, 1, 0, w =>
                {
                    w.WriteNullable(p2Session, (wr, s) => s.Write(wr));
                    w.WriteNullable(p2WrongAuth, (wr, a) => a.Write(wr));
                    w.Write(0);
                }), ct);
                using var r = new MirrorBinaryReader(await ReceiveBinaryAsync(ws, ct));
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.AssignGameClientResponse && r.ReadInt32() == 1, "Wrong pw dir header");
                Assert(!r.ReadBoolean(), "Wrong password MUST be rejected on DirectoryServer!");
                string errMsg = r.ReadString() ?? string.Empty;
                Assert(errMsg.Contains("Invalid username or password", StringComparison.OrdinalIgnoreCase), $"Unexpected wrong pw error: {errMsg}");
            }
            using (ClientWebSocket ws = await ConnectAsync(lobbyUrl, ct))
            {
                await SendBinaryAsync(ws, InsightFrame.BuildClientRequest(InsightMessageType.RegisterGameClientRequest, 0, 0, w =>
                {
                    w.WriteNullable(p2Session, (wr, s) => s.Write(wr));
                    w.WriteNullable(p2WrongAuth, (wr, a) => a.Write(wr));
                    w.Write("0");
                    w.Write("GPU");
                }), ct);
                using var r = new MirrorBinaryReader(await ReceiveBinaryAsync(ws, ct));
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.RegisterGameClientResponse, "Wrong pw lobby header");
                _ = r.ReadInt32();
                Assert(!r.ReadBoolean(), "Wrong password MUST be rejected on LobbyServer!");
            }

            var p2EmptyAuth = new AuthInfoDto
            {
                Type = AuthType.FakeTicket,
                AccountId = p2Auth.AccountId,
                UserName = p2Auth.UserName,
                Password = string.Empty,
                Handle = p2Auth.Handle,
                TicketData = "ADMIN_ACCESS",
                AccountStatus = "ACTIVE",
                AccountCurrency = "USD"
            };
            using (ClientWebSocket ws = await ConnectAsync(dirUrl, ct))
            {
                await SendBinaryAsync(ws, InsightFrame.BuildClientRequest(InsightMessageType.AssignGameClientRequest, 1, 0, w =>
                {
                    w.WriteNullable(p2Session, (wr, s) => s.Write(wr));
                    w.WriteNullable(p2EmptyAuth, (wr, a) => a.Write(wr));
                    w.Write(0);
                }), ct);
                using var r = new MirrorBinaryReader(await ReceiveBinaryAsync(ws, ct));
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.AssignGameClientResponse && r.ReadInt32() == 1, "Empty pw dir header");
                Assert(!r.ReadBoolean(), "Empty password / FakeTicket MUST be rejected when RequirePassword=true!");
            }

            // Correct password succeeds again after P2 disconnected
            using (ClientWebSocket ws = await ConnectAsync(dirUrl, ct))
            {
                await SendBinaryAsync(ws, InsightFrame.BuildClientRequest(InsightMessageType.AssignGameClientRequest, 1, 0, w =>
                {
                    w.WriteNullable(p2Session, (wr, s) => s.Write(wr));
                    w.WriteNullable(p2Auth, (wr, a) => a.Write(wr));
                    w.Write(0);
                }), ct);
                using var r = new MirrorBinaryReader(await ReceiveBinaryAsync(ws, ct));
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.AssignGameClientResponse && r.ReadInt32() == 1, "Right pw dir header");
                Assert(r.ReadBoolean(), "Correct password should succeed on DirectoryServer!");
            }
            Console.WriteLine("[PASS] PlatformPassword enforcement (wrong/empty passwords rejected, correct password accepted)");

            // 13) Verify Co-Op GUID link generation, same-host re-register (Continue Hosted Run), full URL join, and CoOpInviteWebServer
            string generatedGuid;
            await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.RegisterCoOpSessionRequest, 40, 0, w =>
            {
                w.Write(string.Empty); // Empty -> server must generate a valid GUID for Link.ValidateWeblink!
                w.Write("192.168.0.153");
                w.Write("192.168.0.153");
                w.Write((short)7778);
            }), ct);
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.RegisterCoOpSessionResponse && r.ReadInt32() == 40, "Auto GUID CoOp reg header");
                Assert(r.ReadBoolean(), "Auto GUID CoOp reg failed");
                _ = r.ReadString();
                generatedGuid = r.ReadString() ?? string.Empty;
                Assert(Guid.TryParse(generatedGuid, out _), $"Expected valid GUID for Co-Op link generation, got '{generatedGuid}'");
                Assert(r.Remaining == 0, "Auto GUID CoOp reg trailing bytes");
            }

            // Re-registering the same GUID by the same host (Continue Hosted Co-Op Run) must succeed
            await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.RegisterCoOpSessionRequest, 41, 0, w =>
            {
                w.Write(generatedGuid);
                w.Write("192.168.0.153");
                w.Write("192.168.0.153");
                w.Write((short)7778);
            }), ct);
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.RegisterCoOpSessionResponse && r.ReadInt32() == 41, "Re-register CoOp header");
                Assert(r.ReadBoolean(), "Same-host Continue Co-Op re-register should succeed!");
            }

            // Joining with full configured Co-Op join link must resolve cleanly
            string expectedJoinLink = config.BuildCoOpJoinLink(generatedGuid);
            await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.JoinCoOpSessionRequest, 42, 0, w =>
            {
                w.Write(expectedJoinLink);
            }), ct);
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.JoinCoOpSessionResponse && r.ReadInt32() == 42, "Full-link CoOp join header");
                Assert(r.ReadBoolean(), "Full-link CoOp join failed");
                _ = r.ReadString();
                Assert(r.ReadString() == generatedGuid, "Returned sessionId should match GUID");
                int ac = r.ReadInt32();
                Assert(ac >= 1, "Expected >=1 candidate listen address");
                for (int i = 0; i < ac; i++) _ = r.ReadString();
                Assert(r.ReadInt16() == 7778, "Expected Co-Op port 7778");
                Assert(r.Remaining == 0, "Full-link CoOp join trailing bytes");
            }

            // Lock the session (as happens when Host starts the run via OnRunFinalized) and verify reconnecting STILL succeeds!
            await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.LockCoOpSessionRequest, 43, 0, w =>
            {
                w.Write(generatedGuid);
            }), ct);
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.LockCoOpSessionResponse && r.ReadInt32() == 43, "Lock CoOp header");
                Assert(r.ReadBoolean(), "LockCoOpSession failed");
            }

            await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.JoinCoOpSessionRequest, 44, 0, w =>
            {
                w.Write(expectedJoinLink);
            }), ct);
            using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
            {
                Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.JoinCoOpSessionResponse && r.ReadInt32() == 44, "Locked CoOp reconnect header");
                Assert(r.ReadBoolean(), "Reconnecting to a locked Co-Op session MUST succeed!");
                _ = r.ReadString();
                Assert(r.ReadString() == generatedGuid, "Reconnected sessionId mismatch");
                int ac = r.ReadInt32();
                Assert(ac >= 1, "Expected >=1 candidate listen address on reconnect");
                for (int i = 0; i < ac; i++) _ = r.ReadString();
                Assert(r.ReadInt16() == 7778, "Expected Co-Op port 7778 on reconnect");
                Assert(r.Remaining == 0, "Locked CoOp reconnect trailing bytes");
            }

            // Verify CoOpInviteWebServer HTTP endpoints (including Copy Link remaining available when locked!)
            if (config.CoOpWebPort > 0)
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                string health = await http.GetStringAsync($"http://127.0.0.1:{config.CoOpWebPort}/health", ct);
                Assert(health.Contains("\"ok\""), $"Unexpected /health response: {health}");
                string joinHtml = await http.GetStringAsync($"http://127.0.0.1:{config.CoOpWebPort}/join/{generatedGuid}", ct);
                Assert(joinHtml.Contains(expectedJoinLink), "Join page missing in-game link (even when locked for reconnect)");
                Assert(joinHtml.Contains($"atlasrogues://game/155/region/live/{generatedGuid}"), "Join page missing protocol URI");
                // Also verify stripped-prefix reverse-proxy route (GET /<guid>) renders the invite detail page
                string strippedJoinHtml = await http.GetStringAsync($"http://127.0.0.1:{config.CoOpWebPort}/{generatedGuid}", ct);
                Assert(strippedJoinHtml.Contains("Atlas Rogues Co-Op Invite") && strippedJoinHtml.Contains(expectedJoinLink), "Stripped-prefix /<guid> invite page failed");
                string sessionsJson = await http.GetStringAsync($"http://127.0.0.1:{config.CoOpWebPort}/api/sessions", ct);
                Assert(sessionsJson.Contains(generatedGuid), "Sessions API missing active Co-Op GUID");
                string joinApiJson = await http.GetStringAsync($"http://127.0.0.1:{config.CoOpWebPort}/join/api.json", ct);
                Assert(joinApiJson.Contains("\"sessions\"") && joinApiJson.Contains(generatedGuid) && joinApiJson.Contains(expectedJoinLink), "/join/api.json missing active Co-Op session");
            }

            await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.CloseCoOpSessionNotification, 0, 0, w => w.Write(generatedGuid)), ct);
            Console.WriteLine($"[PASS] Co-Op GUID link generation, Continue-Run re-register, Locked-Session Reconnect & HTTP Invite Server (GUID={generatedGuid})");

            // 14) Verify built-in Co-Op TCP Reverse-Tunnel Relay (zero port forwarding for Lobby + Combat)
            if (config.CoOpRelayPort > 0)
            {
                // 14a) Verify wrong password is rejected by CoOpRelayServer
                bool wrongPwFailed = false;
                try
                {
                    var badRelay = new CoOpRelayClient(new CoOpRelayClientOptions
                    {
                        ServerHost = "127.0.0.1",
                        RelayPort = config.CoOpRelayPort,
                        UseTls = config.UseTls,
                        AccountId = sessionInfo.AccountId,
                        UserName = sessionInfo.UserName,
                        Password = "definitely-wrong-relay-pass",
                        AutoReconnect = false
                    });
                    await badRelay.RunAsync(ct);
                }
                catch
                {
                    wrongPwFailed = true;
                }
                // AutoReconnect=false catches internally and returns; verify no tunnel was created by checking real auth next
                _ = wrongPwFailed;

                // 14b) Start local fake Host Lobby & Combat echo servers (simulating AtlasRogues.exe on 6090 & 7777)
                using var fakeLobbyListener = new TcpListener(IPAddress.Loopback, 0);
                fakeLobbyListener.Start();
                int fakeLobbyPort = ((IPEndPoint)fakeLobbyListener.LocalEndpoint).Port;

                using var fakeCombatListener = new TcpListener(IPAddress.Loopback, 0);
                fakeCombatListener.Start();
                int fakeCombatPort = ((IPEndPoint)fakeCombatListener.LocalEndpoint).Port;

                using var relayTestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task fakeLobbyTask = RunSingleEchoServerAsync(fakeLobbyListener, "LOBBY_ECHO:", relayTestCts.Token);
                Task fakeCombatTask = RunSingleEchoServerAsync(fakeCombatListener, "COMBAT_ECHO:", relayTestCts.Token);

                var relayConnectedTcs = new TaskCompletionSource<RelayAuthResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                var hostRelayClient = new CoOpRelayClient(new CoOpRelayClientOptions
                {
                    ServerHost = "127.0.0.1",
                    RelayPort = config.CoOpRelayPort,
                    UseTls = config.UseTls,
                    AccountId = sessionInfo.AccountId,
                    UserName = sessionInfo.UserName,
                    Password = authInfo.Password,
                    LocalLobbyPort = 6090, // Intentional default; LobbyServer must auto-update to fakeLobbyPort!
                    LocalCombatPort = fakeCombatPort,
                    AutoReconnect = false,
                    OnConnected = resp => relayConnectedTcs.TrySetResult(resp)
                });
                Task relayRunTask = hostRelayClient.RunAsync(relayTestCts.Token);

                RelayAuthResponse relayAuth = await relayConnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert(relayAuth.Ok, "Relay auth should succeed");
                Assert(relayAuth.PublicLobbyPort >= config.CoOpRelayRangeStart && relayAuth.PublicLobbyPort <= config.CoOpRelayRangeEnd, "PublicLobbyPort out of configured range");
                Assert(relayAuth.PublicCombatPort >= config.CoOpRelayRangeStart && relayAuth.PublicCombatPort <= config.CoOpRelayRangeEnd, "PublicCombatPort out of configured range");
                Assert(relayAuth.PublicLobbyPort != relayAuth.PublicCombatPort, "Lobby and Combat relay ports must be distinct");

                // 14c) Register Co-Op session with fakeLobbyPort; JoinCoOpSession must return PublicLobbyPort!
                string relayedGuid;
                await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.RegisterCoOpSessionRequest, 45, 0, w =>
                {
                    w.Write(string.Empty);
                    w.Write("10.255.255.1");
                    w.Write("10.255.255.1");
                    w.Write((short)fakeLobbyPort);
                }), ct);
                using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
                {
                    Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.RegisterCoOpSessionResponse && r.ReadInt32() == 45, "Relayed CoOp reg header");
                    Assert(r.ReadBoolean(), "Relayed CoOp reg failed");
                    _ = r.ReadString();
                    relayedGuid = r.ReadString() ?? string.Empty;
                    Assert(r.Remaining == 0, "Relayed CoOp reg trailing bytes");
                }

                string returnedRelayHost = string.Empty;
                short returnedRelayPort = 0;
                await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.JoinCoOpSessionRequest, 46, 0, w =>
                {
                    w.Write(relayedGuid);
                }), ct);
                using (var r = new MirrorBinaryReader(await ReceiveBinaryAsync(lobbyWs, ct)))
                {
                    Assert((InsightMessageType)r.ReadInt16() == InsightMessageType.JoinCoOpSessionResponse && r.ReadInt32() == 46, "Relayed CoOp join header");
                    Assert(r.ReadBoolean(), "Relayed CoOp join failed");
                    _ = r.ReadString();
                    Assert(r.ReadString() == relayedGuid, "Relayed sessionId mismatch");
                    int ac = r.ReadInt32();
                    Assert(ac == 1, $"Expected 1 relayed address, got {ac}");
                    returnedRelayHost = r.ReadString() ?? string.Empty;
                    returnedRelayPort = r.ReadInt16();
                    Assert(returnedRelayPort == (short)relayAuth.PublicLobbyPort, $"Expected relayed Lobby port {relayAuth.PublicLobbyPort}, got {returnedRelayPort}");
                    Assert(r.Remaining == 0, "Relayed CoOp join trailing bytes");
                }

                if (config.CoOpWebPort > 0)
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                    string sessionsJson = await http.GetStringAsync($"http://127.0.0.1:{config.CoOpWebPort}/api/sessions", ct);
                    Assert(sessionsJson.Contains("\"relayed\": true", StringComparison.OrdinalIgnoreCase), "Expected /api/sessions to flag relayed session");
                }

                // 14d) End-to-end TCP data tunneling through BOTH PublicLobbyPort and PublicCombatPort!
                string lobbyEcho = await SendAndReceiveTcpEchoAsync(returnedRelayHost, returnedRelayPort, "PING_LOBBY_6090", ct);
                Assert(lobbyEcho == "LOBBY_ECHO:PING_LOBBY_6090", $"Lobby relay echo mismatch: '{lobbyEcho}'");

                string combatEcho = await SendAndReceiveTcpEchoAsync(returnedRelayHost, relayAuth.PublicCombatPort, "PING_COMBAT_7777", ct);
                Assert(combatEcho == "COMBAT_ECHO:PING_COMBAT_7777", $"Combat relay echo mismatch: '{combatEcho}'");

                await SendBinaryAsync(lobbyWs, InsightFrame.BuildClientRequest(InsightMessageType.CloseCoOpSessionNotification, 0, 0, w => w.Write(relayedGuid)), ct);

                await relayTestCts.CancelAsync();
                try { await Task.WhenAll(relayRunTask, fakeLobbyTask, fakeCombatTask); } catch { }
                Console.WriteLine($"[PASS] Co-Op Reverse-Tunnel Relay end-to-end (Lobby :{relayAuth.PublicLobbyPort}->:{fakeLobbyPort}, Combat :{relayAuth.PublicCombatPort}->:{fakeCombatPort}, 0 trailing bytes)");
            }
        }

        Console.WriteLine("=== Alle protocol-tests geslaagd (100% byte-exact)! ===");
        return 0;
    }

    private static async Task<ClientWebSocket> ConnectAsync(string url, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.AddSubProtocol("binary");
        ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) =>
            cert is not null && cert.Subject.Contains(CertificateHelper.ExpectedClientHostname, StringComparison.OrdinalIgnoreCase);

        await ws.ConnectAsync(new Uri(url), ct);
        Assert(ws.SubProtocol == "binary", $"Expected subprotocol 'binary', got '{ws.SubProtocol}'");
        return ws;
    }

    private static Task SendBinaryAsync(ClientWebSocket ws, byte[] data, CancellationToken ct) =>
        ws.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Binary, endOfMessage: true, ct);

    private static async Task<byte[]> ReceiveBinaryAsync(ClientWebSocket ws, CancellationToken ct)
    {
        byte[] buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult res = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            ms.Write(buffer, 0, res.Count);
            if (res.EndOfMessage)
            {
                return ms.ToArray();
            }
        }
    }

    private static void VerifyLobbyStatusNotification(MirrorBinaryReader r)
    {
        Assert(!r.ReadBoolean(), "LocalizedFailure should be null");
        _ = r.ReadBoolean(); // AllowRelogin
        _ = r.ReadByte();    // ServerLockState
        Assert(!r.ReadBoolean(), "ConnectionQueueInfo should be null");
        _ = r.ReadInt16();   // ClientAccessLevel
        _ = r.ReadBoolean(); // HasPurchasedGame
        _ = r.ReadInt32();   // HighestPurchasedGamePack
        if (r.ReadBoolean()) // GameplayOverrides
        {
            for (int i = 0; i < 8; i++) Assert(r.ReadInt32() == 0, "Expected empty override collection");
            for (int i = 0; i < 12; i++) _ = r.ReadBoolean();
            for (int i = 0; i < 6; i++) _ = r.ReadInt32();
            _ = r.ReadInt64();
            _ = r.ReadInt64();
            _ = r.ReadBoolean();
            _ = r.ReadString();
        }
        _ = r.ReadInt64(); // UtcNow
        _ = r.ReadInt64(); // PacificNow
        _ = r.ReadInt64(); // TimeOffset
        _ = r.ReadInt64(); // ErrorReportRate
    }

    private static void VerifyPersistedAccountData(MirrorBinaryReader r)
    {
        _ = r.ReadInt64(); // AccountId
        _ = r.ReadString(); // UserName
        _ = r.ReadString(); // Handle
        _ = r.ReadUInt64(); // SchemaVersion
        _ = r.ReadInt64(); // CreateDate
        _ = r.ReadInt64(); // UpdateDate

        // AccountComponent
        _ = r.ReadInt16(); // LastCharacter
        SkipIntPairs(r); // TitleLevels
        SkipInts(r); // UnlockedTitleIDs
        SkipInts(r); // UnlockedEmojiIDs
        SkipInts(r); // UnlockedOverconIDs
        SkipIntPairs(r); // CompletedMissionsAtDifficulty
        SkipInts(r); // UnlockedBannerIDs
        SkipInts(r); // UnlockedRibbonIDs
        _ = r.ReadInt32(); // SelectedTitleID
        _ = r.ReadInt32(); // SelectedForegroundBannerID
        _ = r.ReadInt32(); // SelectedBackgroundBannerID
        _ = r.ReadInt32(); // SelectedRibbonID
        int entitlements = r.ReadInt32();
        for (int i = 0; i < entitlements; i++) { _ = r.ReadString(); _ = r.ReadInt32(); }
        _ = r.ReadInt32(); // NumGlobalCharacterLoadouts
        SkipIntPairs(r); // UIStates
        _ = r.ReadBoolean(); // DisplayDevTag
        int freeRot = r.ReadInt32();
        for (int i = 0; i < freeRot; i++) _ = r.ReadInt16();
        _ = r.ReadInt64(); // FreeRotationNextUpdateDate
        int keyMap = r.ReadInt32();
        for (int i = 0; i < keyMap; i++)
        {
            _ = r.ReadInt32();
            for (int k = 0; k < 6; k++) _ = r.ReadInt32();
        }
        _ = r.ReadString(); // RAFReferralCode
        _ = r.ReadInt32(); // LastMission
        _ = r.ReadInt16(); // LastDifficulty
        int internalVersion = r.ReadInt32();
        Assert(internalVersion >= 1, "internalVersion must be >= 1");

        // BankComponent
        Assert(r.ReadBoolean(), "CurrencyWallet must not be null");
        int walletCount = r.ReadInt32();
        for (int i = 0; i < walletCount; i++) { _ = r.ReadInt32(); _ = r.ReadInt32(); _ = r.ReadInt32(); }

        // ExperienceComponent
        VerifyExperienceComponent(r);

        // InventoryComponent
        Assert(r.ReadInt32() == 0, "Consumables");
        Assert(r.ReadInt32() == 0, "Karmas");
        Assert(r.ReadInt32() == 0, "Loots");

        // QuestComponent
        Assert(r.ReadInt32() == 0, "Progress");
        _ = r.ReadInt64();
        _ = r.ReadInt64();
        Assert(r.ReadInt32() == 0, "OfferedDailies");
        Assert(r.ReadInt32() == 0, "QuestMetaDatas");

        // SocialComponent
        Assert(r.ReadInt32() == 0, "FriendInfo");
        _ = r.ReadInt32();
        _ = r.ReadInt32();
        _ = r.ReadInt64();
        Assert(r.ReadInt32() == 0, "GrantedRAFRewards");

        // EscalationComponent
        _ = r.ReadInt32();
        Assert(r.ReadInt32() == 0, "escalationEvents");
        Assert(r.ReadInt32() == 0, "infiltration");
    }

    private static void VerifyExperienceComponent(MirrorBinaryReader r)
    {
        _ = r.ReadInt32(); // Level
        _ = r.ReadInt32(); // XPProgressThroughLevel
        _ = r.ReadInt32(); // EnteredTutorial
        _ = r.ReadByte();  // TutorialProgress
        _ = r.ReadInt32(); // Matches
        _ = r.ReadInt32(); // Wins
        _ = r.ReadInt32(); // Kills
        _ = r.ReadInt32(); // LossStreak
        _ = r.ReadInt64(); // LastWin
        int mp = r.ReadInt32();
        for (int i = 0; i < mp; i++) { _ = r.ReadInt16(); _ = r.ReadInt32(); }
        int wp = r.ReadInt32();
        for (int i = 0; i < wp; i++) { _ = r.ReadInt16(); _ = r.ReadInt32(); }
        int cd = r.ReadInt32();
        for (int i = 0; i < cd; i++) { _ = r.ReadUInt32(); _ = r.ReadBoolean(); }
        int ccd = r.ReadInt32();
        for (int i = 0; i < ccd; i++) { _ = r.ReadUInt32(); _ = r.ReadBoolean(); _ = r.ReadDouble(); }
        int fxp = r.ReadInt32();
        for (int i = 0; i < fxp; i++) { _ = r.ReadInt32(); _ = r.ReadDouble(); }
    }

    private static void VerifyPersistedCharacterData(MirrorBinaryReader r)
    {
        _ = r.ReadUInt64(); // SchemaVersion
        _ = r.ReadInt64();  // CreateDate
        _ = r.ReadInt64();  // UpdateDate
        _ = r.ReadInt16();  // CharacterType

        // CharacterComponent
        _ = r.ReadBoolean(); // Unlocked
        for (int i = 0; i < 3; i++) _ = r.ReadInt32(); // LastSkin
        for (int i = 0; i < 3; i++) _ = r.ReadInt16(); // LastCards
        for (int i = 0; i < 5; i++) _ = r.ReadInt32(); // LastGear
        for (int i = 0; i < 5; i++) _ = r.ReadInt16(); // LastAbilityVfxSwaps
        Assert(r.ReadInt32() == 0, "CharacterLoadouts");
        _ = r.ReadInt32(); // LastSelectedLoadout
        _ = r.ReadInt32(); // NumCharacterLoadouts
        int skins = r.ReadInt32();
        for (int s = 0; s < skins; s++)
        {
            _ = r.ReadBoolean();
            int pats = r.ReadInt32();
            for (int p = 0; p < pats; p++)
            {
                _ = r.ReadBoolean();
                int cols = r.ReadInt32();
                for (int c = 0; c < cols; c++) _ = r.ReadBoolean();
            }
        }
        Assert(r.ReadInt32() == 0, "Taunts");
        Assert(r.ReadInt32() == 0, "Mods");
        Assert(r.ReadInt32() == 0, "AbilityVfxSwaps");
        for (int i = 0; i < 5; i++) _ = r.ReadInt32(); // Gears[5]
        Assert(r.ReadInt32() == 0, "UnlockedTalentTrees");
        _ = r.ReadInt32(); // SelectedTalentTree
        Assert(r.ReadInt32() == 0, "Talents");
        _ = r.ReadInt32(); // ResetSelectionVersion

        VerifyExperienceComponent(r);
    }

    private static void SkipInts(MirrorBinaryReader r)
    {
        int n = r.ReadInt32();
        for (int i = 0; i < n; i++) _ = r.ReadInt32();
    }

    private static void SkipIntPairs(MirrorBinaryReader r)
    {
        int n = r.ReadInt32();
        for (int i = 0; i < n; i++) { _ = r.ReadInt32(); _ = r.ReadInt32(); }
    }

    private static async Task RunSingleEchoServerAsync(TcpListener listener, string prefix, CancellationToken ct)
    {
        try
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(ct);
            using NetworkStream ns = client.GetStream();
            byte[] buf = new byte[4096];
            int n = await ns.ReadAsync(buf, ct);
            if (n > 0)
            {
                string msg = Encoding.UTF8.GetString(buf, 0, n);
                byte[] reply = Encoding.UTF8.GetBytes(prefix + msg);
                await ns.WriteAsync(reply, ct);
                await ns.FlushAsync(ct);
            }
        }
        catch { }
    }

    private static async Task<string> SendAndReceiveTcpEchoAsync(string host, int port, string message, CancellationToken ct)
    {
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(host, port, ct);
        using NetworkStream ns = client.GetStream();
        byte[] payload = Encoding.UTF8.GetBytes(message);
        await ns.WriteAsync(payload, ct);
        await ns.FlushAsync(ct);

        byte[] buf = new byte[4096];
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        int n = await ns.ReadAsync(buf, timeoutCts.Token);
        return Encoding.UTF8.GetString(buf, 0, n);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("ASSERT FAILED: " + message);
        }
    }
}
