# Atlas Rogues – Lokale C# Server Emulator

Een standalone C# (.NET 11) lokale **Directory + Lobby server-emulator** voor **Atlas Rogues**, gebouwd op basis van reverse engineering van de gedecompileerde `Assembly-CSharp.dll` en `Mirror.dll`.

## Wat is er gereverse-engineered?
- **Transportlaag (`Mirror.Websocket` / `Ninja.WebSockets`)**:
  - Directory Server: `wss://<host>:6050/DirectorySessionManager`
  - Lobby Server: `wss://<host>:6060/LobbyGameClientSessionManager`
  - WebSocket subprotocol: `Sec-WebSocket-Protocol: binary`
  - TLS: De client valideert het servercertificaat strikt tegen de hardcoded hostnaam `atlasrogues.triongames.com`.
- **Framing & Serialisatie (`InsightClient` + `Mirror.NetworkWriter`)**:
  - Elk WebSocket binary frame heeft de layout `[Int16 msgType][Int32 callbackId][payload]`.
  - `msgType` is de 0-based index in `LobbyGameClientInsightMessages.MessageTypes` (231 berichttypes, `0..230`).
  - Client-requests schrijven eerst `Int32 ResponseId` (via `AllianceMessageBase.Serialize`); server-responses slaan dit over (`AllianceMessageBase.Deserialize` is leeg).
  - Mirror strings zijn `[bool isNotNull]` gevolgd door .NET `BinaryWriter.Write(string)` (7-bit length-prefixed UTF-8).
- **Ondersteunde functies**:
  - `AssignGameClientRequest` -> `AssignGameClientResponse` (Directory redirect naar lokale Lobby)
  - `RegisterGameClientRequest` -> `RegisterGameClientResponse` + `LobbyServerReadyNotification`
  - Persistente spelersprofielen (JSON in `data/profiles/<accountId>.json`) met valuta, Freelancer-unlocks, challenge-progressie, Freelancer XP, UI-statussen, cosmetics en keybinds
  - Volledige lokale **Co-Op sessie-registratie** (`RegisterCoOpSession`, `JoinCoOpSession`, `LockCoOpSession`, `LeaveCoOpSession`, `CloseCoOpSession`)
  - Ingebouwde protocol self-test (`--self-test`)

## Starten & Testen

### 1. Server starten
```powershell
dotnet run --project "F:\Atlas Rogues\Games\AtlasRogues\AtlasRoguesServer\AtlasRoguesServer.csproj"
```

### 2. Geautomatiseerde protocol self-test draaien
```powershell
dotnet run --project "F:\Atlas Rogues\Games\AtlasRogues\AtlasRoguesServer\AtlasRoguesServer.csproj" -- --self-test
```

### 3. `AtlasRogues.exe` verbinden met de lokale server
1. **TLS-certificaat vertrouwen (eenmalig)**:
   De server genereert automatisch `certs/atlasrogues.cer` voor `CN=atlasrogues.triongames.com`. Omdat `Ninja.WebSockets` in `Mirror.dll` een geldige vertrouwensketen vereist, kun je dit certificaat eenmalig installeren in **Huidige gebruiker -> Vertrouwde basiscertificeringsinstanties** (`CurrentUser\Root`) via PowerShell:
   ```powershell
   Import-Certificate -FilePath "F:\Atlas Rogues\Games\AtlasRogues\AtlasRoguesServer\bin\Debug\net11.0\certs\atlasrogues.cer" -CertStoreLocation Cert:\CurrentUser\Root
   ```
2. **Client-configuratie plaatsen**:
   Kopieer `AtlasRoguesConfig.local.json.example` naar:
   `F:\Atlas Rogues\Games\AtlasRogues\Live\Config\AtlasRoguesConfig.local.json`
   *(Let op: `ClientBootstrap.cs` laadt `Application.dataPath + "/../../Config/AtlasRoguesConfig.json"`, dus direct onder `Live\Config\`, niet `Live\Win64\Config\` — tenzij je expliciet `-c Config\AtlasRoguesConfig.json` meegeeft.)*
3. **Spel starten**:
   Start eerst de C# server-emulator en daarna `AtlasRogues.exe` (of start direct met `-s 127.0.0.1`).

---

## Native Linux & Windows Server Deployment

The server runs natively on **Windows** (`win-x64`) and **Linux** (`linux-x64` / `linux-arm64`) with zero external dependencies.

### Build self-contained native binaries (no .NET runtime needed on target server)
- **On Windows** (builds both Windows & Linux binaries into `dist/win-x64` and `dist/linux-x64`):
  ```powershell
  .\build-releases.ps1
  ```
- **On Linux** (auto-detects `x64` / `arm64`):
  ```bash
  chmod +x build-linux.sh
  ./build-linux.sh
  ```

### Running on a Linux Server
1. Copy `dist/linux-x64/` to your Linux machine (e.g. `/opt/atlasrogues/`), keeping `Data/missions.json` and `Data/gears.json` next to `AtlasRoguesServer`.
2. Make the binary executable and open TCP ports **6050**, **6060**, **6070**, **6080** (Co-Op web invites), and **6095 + 16100–16200** (optional zero-port-forwarding Co-Op relay):
   ```bash
   chmod +x /opt/atlasrogues/AtlasRoguesServer
   /opt/atlasrogues/AtlasRoguesServer --bind 0.0.0.0 --advertise auto --public-host your-server-domain.com
   ```
   Or install as a `systemd` service using `deploy/atlasrogues-server.service`:
   ```bash
   sudo cp deploy/atlasrogues-server.service /etc/systemd/system/
   sudo systemctl daemon-reload
   sudo systemctl enable --now atlasrogues-server
   ```

### Co-Op Without Port Forwarding (Built-in Relay Mode)
Normally Atlas Rogues Co-Op requires the Host to forward **TCP 6090** (Co-Op Lobby) and **TCP 7777** (Combat). With the built-in relay, **neither player needs to port-forward anything**:
1. On your server, ensure TCP **6095** and the relay pool (**16100–16200**, configurable via `--relay-range-start` / `--relay-range-end`) are open and `--public-host <your-domain-or-ip>` is set.
2. On the **Host PC**, run the same binary in `--relay` mode (auto-reads `AtlasRoguesConfig.json` / `.local.json` if nearby, or pass flags directly):
   ```powershell
   .\AtlasRoguesServer.exe --relay --server rouges.evos.live --user YourUser --password YourPassword
   ```
   *(If your server uses a `--port-offset` like `1` so Directory is `6051`, pass `--port-offset 1` or `--relay-port 6096`.)*
3. Host Co-Op in `AtlasRogues.exe` as usual and share the invite link. Guests automatically connect through your server's public relay ports for both the Overworld lobby and Tactical Combat!
3. **Trust the generated certificate on every game client**:
   On first launch, the server creates both `certs/atlasrogues.cer` (Windows DER) and `certs/atlasrogues.crt` (Linux PEM).
   - **Windows client**: `Import-Certificate -FilePath atlasrogues.cer -CertStoreLocation Cert:\CurrentUser\Root`
   - **Linux / Proton client**: copy `atlasrogues.crt` to `/usr/local/share/ca-certificates/atlasrogues.crt` and run `sudo update-ca-certificates`.
4. **Point each client's `AtlasRoguesConfig.local.json`** to your server IP:
   `"DirectoryServerAddress": "<your-server-ip>"` (each player should use a different `PlatformUserName`; duplicate logins for the same account are rejected automatically).

### CLI Flags & Environment Variables
| Flag | Env Var | Purpose |
|---|---|---|
| `--config <path>` | `ATLAS_CONFIG` | Custom path to `server-config.json` |
| `--bind <ip>` | `ATLAS_BIND` | Bind IP (default `0.0.0.0`) |
| `--advertise <ip\|auto>` | `ATLAS_ADVERTISE` | Lobby/Monitor IP advertised to clients (`auto` returns `127.0.0.1` for local clients and the LAN IP for remote clients) |
| `--data-dir <path>` | `ATLAS_DATA_DIR` | Directory for `profiles/` persistence |
| `--port-offset <n>` | `ATLAS_PORT_OFFSET` | Shift ports 6050/6060/6070/6080/6095 + relay pool by `n` |
| `--public-host <host>` | `ATLAS_PUBLIC_HOST` | Public hostname/IP advertised to remote Co-Op guests & invite links |
| `--relay-port <port>` | `ATLAS_RELAY_PORT` | Co-Op relay control port (default `6095`; `0` disables) |
| `--relay-range-start <p>` | `ATLAS_RELAY_RANGE_START` | Start of public TCP guest relay port pool (default `16100`) |
| `--relay-range-end <p>` | `ATLAS_RELAY_RANGE_END` | End of public TCP guest relay port pool (default `16200`) |
| `--relay [--server <h>] [--user <u>] [--password <p>]` | `ATLAS_SERVER`, `ATLAS_USER`, `ATLAS_PASSWORD` | Run as Host-side Co-Op reverse-tunnel client (no port forwarding needed) |
| `--headless` | *(auto when stdin redirected)* | Run without interactive console prompt (`SIGTERM`/`SIGINT` supported) |
| `--give-gear [--run-dir <path>] [--replace]` | — | Inject all 224 playable gears into local `.run` save files |
| `--self-test` | — | Run the full byte-exact WSS protocol test suite and exit |
