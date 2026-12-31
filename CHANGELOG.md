# Changelog

All notable changes to **AtlasRoguesServer** and the companion **ClientSpeedPatcher** (`Assembly-CSharp.dll` patcher) are documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

---

## [1.0.0] - 2026-12-27

### Added
- **Zero-Port-Forwarding Co-Op Relay (`--relay` mode)**
  - Added binary multiplexed TCP reverse-tunnel protocol (`Services/CoOpRelayProtocol.cs`), server (`Services/CoOpRelayServer.cs`), and client (`Services/CoOpRelayClient.cs`) on TLS port `6095` with public relay port pool `16100–16200` (`CoOpRelayPort`, `CoOpRelayRangeStart`, `CoOpRelayRangeEnd` in `ServerConfig`).
  - Automatically tunnels both Co-Op lobby and combat game-server connections through the server without requiring router port forwarding or UPnP on the host's network.
  - Added `relays` server console command and Protocol Self-Test Group 14 covering end-to-end relay authentication, lobby forwarding, and combat forwarding.
- **Co-Op Mid-Run Reconnect Support**
  - Added `AllowRejoinLockedCoOpSessions` (default `true`) in `ServerConfig` and `KnownMemberAccountIds` / `CanJoinOrReconnect()` in `Services/CoOpSessionRegistry.cs` so disconnected players (or friends with the private invite GUID, `< 4` players) can rejoin an in-progress/locked Co-Op session without relaunching.
  - Updated `Services/CoOpInviteWebServer.cs` so locked/in-progress invite pages keep copy/join controls available (`In Progress — Reconnect Allowed`) and expose `"canReconnect": true` / `"status": "in_progress"`.
- **Launcher-Friendly Co-Op JSON API & Custom Invite URL**
  - Added `CoOpJoinBaseUrl` (default `http://rouges.evos.live/join/`) and `BuildCoOpJoinLink()` in `Config/ServerConfig.cs`.
  - Added `GET /join/api.json` (and `/api.json` alias) with CORS (`Access-Control-Allow-Origin: *`), `OPTIONS` preflight, and `Cache-Control: no-store` returning live session metadata (`sessionId`, `host`, `players`, `maxPlayers`, `locked`, `canReconnect`, `status`, `relayed`, `joinUrl`, `inGameLink`, `protocolUri`, `shareLink`, `createdUtc`).
  - Added `/join/health` and `/join/api/sessions` aliases.
- **Client Patcher (`tools/ClientSpeedPatcher/`)**
  - Added standalone Mono.Cecil IL patcher (`tools/ClientSpeedPatcher/Program.cs`, excluded from `AtlasRoguesServer.csproj` to keep the server zero-dependency) with `--dry-run`, `--restore`, `--version <ver>` (default `1.0.0`), `--coop-url <url>` (default `http://rouges.evos.live/join/`), automatic `.orig.bak` backup, and full idempotency across **17 client patches**:
    1. Skip 10s UPnP discovery (`NATUtils.GetNATDevice`) and synchronous `ipinfo.io` lookup at login (`LobbyGameClientInterface.AssignGameClient`).
    2. Reduce Directory -> Lobby reconnect delay from `5.0s` to `0.1s` (`LobbyGameClientInterface.Update`).
    3. Reduce MonitorServer connect delay from `1.0s` to `0.1s` (`MonitorGameServerInterface.Update`).
    4. Raise Unity `Application.backgroundLoadingPriority` from `Low` to `High` during frontend loading (`AppState_FrontendLoadingScreen`, `UISplash`).
    5. Override `BuildVersion` (`FullVersionString`, `ShortVersionString`, `MiniVersionString`) from `STABLE-1-33-A-297596` to `1.0.0`.
    6. Skip Co-Op hosting 10s UPnP scan, Windows Defender Firewall UAC prompt, and dead `support.gamigo.com/hc` Double-NAT popup (`CoOpSessionManager.CheckAndConfigureExternalCommunications`).
    7. Replace dead `atlasrogues.com/join/` links (and stray leading space on Copy) with `http://rouges.evos.live/join/`, accept any `/join/<guid>` URL or bare GUID in `CoOp.Link.ValidateWeblink`, update validation hint text, and override the serialized `uiscenes.bundle` placeholder text at runtime in `UIAllstarsCharacterScreen.Awake`.
    8. Fix Co-Op guest disconnect handler leak (`5x RegisterHandler` -> `UnregisterHandler` in `CoOpSessionManager.HandleLocalClientDisconnectedFromServer`).
    9. Fix first-time hosted Co-Op run being hijacked into solo map by the forced intro trailer (`UIAllstarsTitleScreen.StartNewRun`).
    10. Disable dead Trion crash/exception uploader (`http://debug.triongames.com/`) and broken upload dialogs (`CrashReportSender`, `ClientCrashReportDetector`, `ClientExceptionDetector`).
    11. Disable dead Early Access Feedback / delisted Steam Review popup (`UIAllstarsTitleScreen.SetVisible`).
    12. Start splash loading on frame 1 instead of frame 5 (`UISplash.Update`) and allow instant key/click skip on `TitleSplash.PlaySplashScreen`.
    13. Show real server login rejection reasons (e.g. `Account is already logged in.`) on screen instead of `Failed to connect to lobby server: Failed to connect to lobby server` (`LobbyGameClientInterface`, `AppState_FrontendLoadingScreen`).
    14. Fix Co-Op mid-run reconnect without relaunching: clear stale `CoOpSessionId` in `UIAllstarsCharacterScreen.EnableCoOpPanels`, remove old `ConnectionId` from `m_pendingDisconnects` on rejoin in `CoOpSessionManager.HandleJoinSessionRequest`, and fix legacy `AppState_CharacterSelect` -> `AppState_AllstarsCharacter` in `ShouldConnectingPlayerGoToMap`.
    15. Fix Co-Op combat launch sync: unsubscribe `OnGameInfoNotification` and `OnGameStopped` in `AppState_AllstarsMap.OnLeave` to stop duplicate packet storms, and return guests from Gear/Talents to `AppState_AllstarsMap` before `JoinGame` in `CoOpSessionManager.HandleCoOpMatchJoinHostRequest`.
    16. Fix empty-map softlock before Doomsday: when `PointOfInterestManager.UpdateNodes` runs out of non-blacklisted POIs (`nodes.Count == 0` before Doomsday), recycle non-Stronghold/non-intro available mission & recon templates out of `blackListedNodes` and refill the map (and auto-recover already-softlocked saves on load in `PointOfInterestManager.Deserialize`).
    17. Restore Mission Accept button on Overworld Map POIs: stop `UIAllstarsMapScreen.ConfigurePOI` from auto-launching missions immediately on click, re-enable the inactive `CornerConfirmButton` in `UIAllstarsMapPOIInfoBox.Start` (`SetActive(true)`, `interactable = true`, `SetAsLastSibling()`, `alphaHitTestMinimumThreshold = 0.1f`) and wire `startButton.onClick` to `UIAllstarsMapScreen.Get().StartButtonClicked`, and show the negotiating indicator + double-click guard inside `UIAllstarsMapScreen.StartButtonClicked`.

### Fixed
- **Co-Op Guests Not Loading Into Combat With Host** (`Services/LobbyServer.cs`, `Models/MatchModels.cs`)
  - Routed all `GameInfo` / `GameAssignment` sends (`BroadcastGameInfoAsync`, `HandleJoinGameRequestAsync`, `HandleGameInfoUpdateRequestAsync`, `HandleMonitorLaunchGameResponseAsync`, `HandleRejoinGameRequestAsync`) through `ResolveMatchGameInfoForParticipant` so late updates never overwrite a guest's Relay/WAN combat address with the host's private LAN IP.
  - Merged `TeamPlayerInfo` in `HandleGameInfoUpdateRequestAsync` instead of replacing it wholesale, preventing stale host snapshots from downgrading guests from `Ready` back to `Accepted` or wiping self-updated guest `CharacterInfo`.
  - Added `lock (match.SyncRoot)` in `HandlePlayerInfoUpdateRequestAsync`, verified all primary human players have registered `SessionInfo` before launching in `TryLaunchIfReadyAsync`, and ensured all human participants have `ReadyState.Ready` on `GameStatus.Launched`.
- **Long Boss Fight Disconnects, Settlement Hangs & Zombie Logins** (`Network/WebSocketServerHost.cs`, `Network/ClientConnection.cs`, `Services/MonitorServer.cs`, `Services/LobbyServer.cs`)
  - Enabled OS-level Layer-4 TCP Keep-Alive (`15s` idle / `3s` interval / `3` retries) to keep NAT/router mappings alive during long encounters (e.g. OMNI Stronghold) and detect dead sockets in ~24s instead of ~2 hours.
  - Added `AccountId` fallback lookup in `MonitorServer` and `LobbyServer` so in-process GameServer reconnects after transient drops stay bound to active matches.
  - Hardened `HandleLeaveGameRequestAsync` to always send `GameAssignmentNotification(null, null, result)` on permanent leave so post-match settlement never hangs.
- **Reverse-Proxy `/join/<guid>` Routing** (`Services/CoOpInviteWebServer.cs`)
  - Handled stripped-prefix `GET /<guid>` requests alongside `GET /join/<guid>`, rendered the session index on `GET /join/` (with `302` redirect from `/join`), and switched page navigation to relative URLs (`{guid}` and `./`) so reverse proxies that strip `/join/` work identically to direct `:6080` access.
- **Lobby Rejection Error Handling** (`Models/ProtocolMessages.cs`)
  - Included `LocalizedFailure` (`FailedToConnectToLobbyServer@Frontend`) on failed `RegisterGameClientResponse` frames so `ClientGameManager.HandleConnectedToLobbyServer` always enters its error branch cleanly.
- **Signed 16-bit Port Overflow in Co-Op Relay** (`Services/LobbyServer.cs`)
  - Cast `ListenPort` with `unchecked((ushort)listenPort)` so ephemeral ports above `32767` do not wrap negative on the wire.

---

## [0.1.0] - 2026-12-22

### Added
- Initial pure-.NET 11 (zero NuGet dependencies) **Atlas Rogues Server** emulator implementing `DirectoryServer`, `LobbyServer`, `MonitorServer`, `CoOpSessionRegistry`, `CoOpInviteWebServer`, TLS certificate generation, JSON profile/progression persistence, 54 missions (`Data/missions.json`), 224 gear templates (`Data/gears.json`), `RunSaveEditor`, standalone `win-x64` / `linux-x64` native build scripts, systemd service template, and 13 byte-exact protocol self-test groups.
