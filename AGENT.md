# AGENT.md — AtlasRoguesServer Engineering Guide

Instructions and architectural invariants for AI agents and developers working on **AtlasRoguesServer**, a standalone cross-platform C# (.NET 11) Master / Directory / Lobby / Monitor server emulator for **Atlas Rogues** (`STABLE-1-33`).

---

## 1. Core Constraints

- **Target framework**: `.NET 11` (`net11.0`), **zero external NuGet packages** (pure BCL only). Do not add NuGet dependencies without explicit approval.
- **Cross-platform native executables**: Must build and run cleanly on both **Windows (`win-x64`)** and **Linux (`linux-x64` / `linux-arm64`)** as compressed single-file self-contained executables (`DLL count == 0` in `dist/`).
- **Decompiled ground truth**: The decompiled game client (`Assembly-CSharp.dll`) lives next door at `../Code/`. **Never guess a packet layout or enum value** — always read the matching `../Code/<MessageName>.cs` `Serialize` / `Deserialize` method before adding or editing any protocol handler.
- **Byte-exact protocol rule**: Every new or modified server packet MUST be verified in `Testing/ProtocolSelfTest.cs` with `reader.Remaining == 0` (zero unread trailing bytes).

---

## 2. Repository Layout

```text
AtlasRoguesServer/
├── AtlasRoguesServer.csproj       # net11.0; single-file self-contained when -r <rid> is set
├── Program.cs                     # Entrypoint, CLI/env flags, SIGTERM/SIGINT, console commands
├── Config/
│   └── ServerConfig.cs            # server-config.json loader + OS path normalizer
├── Crypto/
│   └── CertificateHelper.cs       # Self-signed CN=atlasrogues.triongames.com (.pfx/.cer/.crt)
├── Data/                          # Copied next to binary (excluded from single-file bundle)
│   ├── missions.json              # 54 real MissionMapData definitions from sharedassets1.assets
│   └── gears.json                 # 224 playable GearTemplate definitions from inventory bundles
├── Models/
│   ├── GameEnums.cs               # Exact client enum values (CharacterType, GameResult, etc.)
│   ├── PlayerProfile.cs           # Persisted account/character/currency/password model
│   ├── MatchModels.cs             # MissionDataDto, LobbyGameInfoDto, ActiveMatchSession, etc.
│   └── ProtocolMessages.cs        # Binary serializers matching client Deserialize() methods
├── Network/
│   ├── WebSocketServerHost.cs     # RFC 6455 WSS/WS host (TcpListener + SslStream + WebSocket)
│   ├── ClientConnection.cs        # Per-socket state + smart localhost/LAN host resolution
│   ├── InsightFrame.cs            # [Int16 msgType][Int32 callbackId][payload] framing
│   ├── InsightMessageType.cs      # 231 Lobby/Directory message IDs (0..230)
│   ├── MonitorMessageType.cs      # 20 Monitor/GameServer message IDs (0..19)
│   ├── MirrorBinaryReader.cs      # Mirror NetworkReader-compatible binary reader
│   └── MirrorBinaryWriter.cs      # Mirror NetworkWriter-compatible binary writer
├── Persistence/
│   ├── AccountIdentity.cs         # Deterministic FNV-1a AccountId per username + Handle#NNN
│   ├── ProfileStore.cs            # Atomic JSON profile store + PBKDF2-SHA256 password auth
│   ├── MissionCatalog.cs          # Loads Data/missions.json
│   └── GearCatalog.cs             # Loads Data/gears.json
├── Services/
│   ├── DirectoryServer.cs         # wss://:6050/DirectorySessionManager
│   ├── LobbyServer.cs             # wss://:6060/LobbyGameClientSessionManager
│   ├── MonitorServer.cs           # wss://:6070/MonitorGameServerSessionManager
│   ├── CoOpSessionRegistry.cs     # Co-Op lobby registry, GUID validation, LAN/WAN IP ordering
│   ├── CoOpInviteWebServer.cs     # http://:6080 (/ , /join/<guid>, /api/sessions, /health)
│   ├── CoOpRelayProtocol.cs       # Framed binary multiplex protocol for Co-Op reverse-tunnel relay
│   ├── CoOpRelayServer.cs         # tls://:6095 control + 16100-16200 public guest relay pool
│   ├── CoOpRelayClient.cs         # Outbound --relay host client (zero port forwarding!)
│   └── RunSaveEditor.cs           # Optional local .run save gear utility (--give-gear/--clear-gear)
├── Testing/
│   └── ProtocolSelfTest.cs        # Live end-to-end WSS + HTTP + Relay test suite (14 test groups)
├── deploy/
│   └── atlasrogues-server.service # Linux systemd unit file
├── build-releases.ps1             # Windows script: publishes dist/win-x64 + dist/linux-x64
└── build-linux.sh                 # Linux script: publishes dist/linux-x64 or dist/linux-arm64
```

---

## 3. Server Services & Port Topology

| Service | Default Port | Shifted by `--port-offset` | Protocol / Path |
|---|---:|---|---|
| `DirectoryServer` | `6050` | Yes | `wss://<host>:<port>/DirectorySessionManager` |
| `LobbyServer` | `6060` | Yes | `wss://<host>:<port>/LobbyGameClientSessionManager` |
| `MonitorServer` | `6070` | Yes | `wss://<host>:<port>/MonitorGameServerSessionManager` |
| `CoOpInviteWebServer` | `6080` | Yes (`0` disables) | `http://<host>:<port>/` (`/join/<guid>`, `/api/sessions`, `/health`) |
| `CoOpRelayServer` | `6095` (+ `16100–16200`) | Yes (`0` disables) | `tls://<host>:6095` Host outbound tunnel + public TCP guest ports |

**How matches actually execute (in-process GameServer):**
- `AtlasRogues.exe` embeds its own `ServerGameManager`.
- When `LobbyServer` replies to `RegisterGameClientRequest`, `RegisterGameClientResponse` supplies `DevServerConnectionUrl` + `DevServerConnectionPort` pointing to `MonitorServer` (`:6070`).
- The client's built-in `ServerGameManager` connects to `MonitorServer`, sends `RegisterGameServerRequest`, and later hosts tactical combat locally on **Telepathy TCP `:7777`** when `MonitorServer` sends `LaunchGameRequest`.
- Co-Op lobby sync runs between players via the host's built-in `CoOpSessionManager` on **TCP `:6090`** (default `CommonServerConfig.CoOpSessionHostListenPort`), discovered via `LobbyServer`'s `RegisterCoOpSession` / `JoinCoOpSession`.
- **Zero-port-forwarding Co-Op Relay**: Hosts behind NAT/CGNAT run `AtlasRoguesServer --relay --server <host> --user <user> --password <pass>`. `LobbyServer` automatically routes Co-Op guests to the host's allocated public relay ports on `AtlasRoguesServer` for both Lobby (`:6090`) and Combat (`:7777`).

---

## 4. Critical Protocol & Transport Invariants (Do Not Break!)

1. **WebSocket Keep-Alive MUST stay disabled (`Timeout.InfiniteTimeSpan`), while OS-level TCP Keep-Alive MUST stay enabled**:
   - In `Network/WebSocketServerHost.cs`, `WebSocket.CreateFromStream` uses `keepAliveInterval: Timeout.InfiniteTimeSpan` because Atlas Rogues' 2018 `Ninja.WebSockets` client drops idle sockets on unsolicited RFC 6455 Ping frames.
   - Instead, `ConfigureTcpKeepAlive` enables Layer-4 OS TCP Keep-Alive (`KeepAlive=true`, `15s` idle / `3s` interval / `3` retries) on `TcpClient.Client` so NAT/CGNAT/firewalls never drop idle Lobby/Monitor connections during 10–30 min boss fights (like Omni Stronghold) and half-open zombie sockets are cleaned up in ~24s.
2. **Subprotocol & Framing**:
   - Client requests `Sec-WebSocket-Protocol: binary` — server must negotiate `binary`.
   - Every binary frame starts with `[Int16 msgType][Int32 callbackId]`.
   - **Asymmetric `ResponseId`**: Client-to-server packets inherit `AllianceMessageBase.Serialize`, which writes an extra `Int32 ResponseId` right after `callbackId`. Server-to-client responses do **not** write `ResponseId` (`AllianceMessageBase.Deserialize` is empty).
   - **Mirror strings**: `[bool isNotNull]`; if `true`, 7-bit-encoded-int byte length followed by UTF-8 bytes.
   - **Nullable objects** (`AllianceMessageBase.DeserializeObject<T>`): `[bool hasValue]` followed by nested binary fields.
3. **Hardcoded TLS Hostname & Platform Key Storage**:
   - `Mirror.dll` hardcodes `SslStream.AuthenticateAsClient("atlasrogues.triongames.com")`. Self-signed certs MUST use `CN=atlasrogues.triongames.com`.
   - `CertificateHelper.cs` uses `X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet` on **Windows** (Schannel rejects `EphemeralKeySet`) and `X509KeyStorageFlags.EphemeralKeySet` on **Linux/macOS** (works in headless `systemd`/Docker without a user keystore).
   - Always export both `.cer` (Windows DER) and `.crt` (Linux PEM).
4. **Known Tricky Wire Formats**:
   - `UnequipGearRequest` (ID `172`): `byte characterType` comes **before** `int gearId` (opposite of `EquipGearRequest` ID `170`).
   - `MatchResultsNotification` (ID `157`): `MissionResult` is `Int32` (4 bytes), NOT `Int16`.
   - `LobbyGameplayOverrides.EnableAllGear`: controls whether the gear system is enabled (`true` by default in client); it does **not** grant all gear.

---

## 5. Gameplay & Session Invariants

- **Authentication (`ProfileStore.TryAuthenticate`)**:
  - Enforced on **both** `DirectoryServer` (`AssignGameClientRequest`) and `LobbyServer` (`RegisterGameClientRequest`) so Lobby cannot be bypassed directly.
  - Passwords use salted PBKDF2-SHA256 (`100,000` iterations, `FixedTimeEquals`); never persist plaintext passwords and never echo `AuthInfo.Password` back on responses.
  - Empty passwords / `AuthType.FakeTicket` are rejected whenever `RequirePassword == true`.
- **Single Active Login Per Account**:
  - `LobbyServer._activeClientsByAccountId` tracks live open sessions; both `DirectoryServer` and `LobbyServer` reject a second login for an already-connected `AccountId` with `"Account is already logged in."`.
  - Disconnect cleanup uses **value-checked atomic removal** (`TryRemove(new KeyValuePair<...>(key, conn))`) on both `LobbyServer` and `MonitorServer` to prevent stale sockets from wiping out newly reconnected sessions.
- **4-Slot Match Launch Synchronization (`LobbyServer.TryLaunchIfReadyAsync`)**:
  - Never fire `LaunchGameRequest` on `CreateGameRequest` alone; wait until `TeamPlayerInfo.Count >= GameMission.PlayerCount` **and** all human slots (`!IsNpcBot && ControllingPlayerId == 0`) have `ReadyState == Ready`.
- **Post-Match Progression & Natural Gear Drops**:
  - `HandleMonitorGameSummaryReceivedAsync` MUST preserve `match.GameInfo.GameResult = result` (and `HandleLeaveGameRequestAsync` must not overwrite `TeamAWon`/`TeamBWon` with `ClientLeft`).
  - `EndMatchForClientAsync` sends `GameAssignmentNotification(null, null, result)` — if `result == GameResult.NoResult`, `CombatNode.OnGameStopped` exits early and skips `PointOfInterestManager.OnNodeContentCompleted()`, breaking natural post-match gear/chest drops.
  - `MatchResultsNotification` MUST be sent to every match participant so `UIGameOverScreen` completes and unlocks the Continue button.
- **Co-Op Sessions & Link Generation**:
  - `CoOpSessionId` MUST be a valid RFC-4122 GUID (`Guid.NewGuid().ToString("D")`) because client `CoOp.Link.ValidateWeblink` runs `Guid.TryParse` on `https://atlasrogues.com/join/<GUID>`.
  - Same-host re-registration of an existing `SessionId` must succeed (required for **Continue Hosted Co-Op Run**).
  - `CoOpSessionInfo.GetCandidateAddressesForClient(clientIp)` returns LAN IPs first for same-network players and public WAN IPs first for remote internet players.
  - During `HandleMonitorLaunchGameResponseAsync`, remote WAN Co-Op guests receive the host's public IP + Telepathy port if the host only reported a private RFC1918 address.

---

## 6. Build, Test & Verification Workflow

### Run Protocol Self-Test (required after any code change)
Always use `--port-offset 100` when testing on a machine that may already have a live server on `6050–6080`:
```powershell
dotnet run -c Release --project AtlasRoguesServer.csproj -- --self-test --port-offset 100 --headless
```

### Publish Standalone Executables (Windows + Linux, zero `.dll`s)
- **From Windows** (builds both `dist/win-x64/AtlasRoguesServer.exe` and `dist/linux-x64/AtlasRoguesServer`):
  ```powershell
  .\build-releases.ps1
  ```
- **From Linux** (auto-detects `linux-x64` / `linux-arm64`):
  ```bash
  ./build-linux.sh
  ```
- **Verify standalone binary directly**:
  ```powershell
  .\dist\win-x64\AtlasRoguesServer.exe --self-test --port-offset 100 --headless
  ```
  *(Remove temporary `certs/`, `data/`, and `server-config.json` from `dist/win-x64/` after testing if packaging `dist/` for distribution.)*

### Adding a New Packet Handler
1. Read `../Code/<RequestName>.cs` and `../Code/<ResponseName>.cs` to verify exact field types, endianness, nullability flags, and wire order.
2. Confirm the enum value in `Network/InsightMessageType.cs` (or `MonitorMessageType.cs`) matches `../Code/LobbyGameClientInsightMessages.cs` (or `MonitorGameServerInsightMessages.cs`).
3. Add the `case` and handler in `Services/LobbyServer.cs` (or `MonitorServer.cs`).
4. Add a byte-exact round-trip assertion (`Assert(r.Remaining == 0, ...)`) in `Testing/ProtocolSelfTest.cs`.
5. Run `--self-test --port-offset 100 --headless` and rebuild `dist/`.

### Runtime CLI Flags & Env Vars
- `--config <path>` / `ATLAS_CONFIG`
- `--bind <ip>` / `ATLAS_BIND` (default `0.0.0.0`)
- `--advertise <ip|auto>` / `ATLAS_ADVERTISE` (`auto` serves `127.0.0.1` to local clients and the server's LAN/public interface IP to remote clients)
- `--public-host <hostname>` / `ATLAS_PUBLIC_HOST` (used in printed Co-Op web invite URLs)
- `--port-offset <n>` / `ATLAS_PORT_OFFSET`
- `--coop-web-port <port>` / `ATLAS_COOP_WEB_PORT` (`0` disables HTTP invite server)
- `--relay-port <port>` / `ATLAS_RELAY_PORT` (`0` disables Co-Op TCP relay server; default `6095`)
- `--relay-range-start <port>` / `ATLAS_RELAY_RANGE_START` (default `16100`)
- `--relay-range-end <port>` / `ATLAS_RELAY_RANGE_END` (default `16200`)
- `--relay [--server <host>] [--user <user>] [--password <pass>] [--relay-port <port>] [--port-offset <n>] [--game-config <path>] [--no-tls]` (runs Host-side Co-Op reverse-tunnel client — zero port forwarding needed!)
- `--data-dir <path>` / `ATLAS_DATA_DIR`
- `--headless` (auto-enabled when stdin is redirected; supports `SIGTERM` / `SIGINT`)
- `--set-password <username> <password>` (admin password reset / pre-registration)
- `--give-gear` / `--clear-gear` (`--run-dir <path>`, `--replace`, `--all`)
- `--self-test`
