using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AtlasRoguesServer.Config;
using AtlasRoguesServer.Crypto;
using AtlasRoguesServer.Persistence;
using AtlasRoguesServer.Services;
using AtlasRoguesServer.Testing;

bool runSelfTest = HasFlag(args, "--self-test");
bool runRelayClient = HasFlag(args, "--relay");
bool runGiveGear = HasFlag(args, "--give-gear");
bool runClearGear = HasFlag(args, "--clear-gear");
bool clearAllGear = HasFlag(args, "--all");
bool replaceGear = HasFlag(args, "--replace");
bool headlessMode = HasFlag(args, "--headless") || Console.IsInputRedirected;
string? runDirArg = GetArgValue(args, "--run-dir");

string configPath = GetArgValue(args, "--config")
    ?? Environment.GetEnvironmentVariable("ATLAS_CONFIG")
    ?? Path.Combine(AppContext.BaseDirectory, "server-config.json");

Console.WriteLine("============================================================");
Console.WriteLine($"  Atlas Rogues Server ({RuntimeInformation.OSDescription.Trim()} / {RuntimeInformation.ProcessArchitecture})");
Console.WriteLine("============================================================");

if (runRelayClient)
{
    return await RunCoOpRelayClientAsync(args, headlessMode);
}

if (runGiveGear)
{
    var cliGearCatalog = new GearCatalog();
    var cliSaveEditor = new RunSaveEditor(cliGearCatalog);
    PrintGearInjectionResults(cliSaveEditor.PopulateAllRunSaves(replaceExisting: replaceGear, customRoot: runDirArg));
    return 0;
}

if (runClearGear)
{
    var cliGearCatalog = new GearCatalog();
    var cliSaveEditor = new RunSaveEditor(cliGearCatalog);
    PrintGearInjectionResults(cliSaveEditor.ClearInjectedGearFromAllRunSaves(clearAll: clearAllGear, customRoot: runDirArg));
    return 0;
}

ServerConfig config = ServerConfig.LoadOrCreate(configPath);

// Optional CLI / environment variable overrides (handy for Linux systemd / Docker / multi-instance)
string? bindOverride = GetArgValue(args, "--bind") ?? Environment.GetEnvironmentVariable("ATLAS_BIND");
if (!string.IsNullOrWhiteSpace(bindOverride))
{
    config.BindAddress = bindOverride;
}

string? advertiseOverride = GetArgValue(args, "--advertise") ?? Environment.GetEnvironmentVariable("ATLAS_ADVERTISE");
if (!string.IsNullOrWhiteSpace(advertiseOverride))
{
    config.AdvertisedLobbyAddress = advertiseOverride;
}

string? publicHostOverride = GetArgValue(args, "--public-host") ?? Environment.GetEnvironmentVariable("ATLAS_PUBLIC_HOST");
if (!string.IsNullOrWhiteSpace(publicHostOverride))
{
    config.PublicHostname = publicHostOverride;
}

string? coopWebPortRaw = GetArgValue(args, "--coop-web-port") ?? Environment.GetEnvironmentVariable("ATLAS_COOP_WEB_PORT");
if (!string.IsNullOrWhiteSpace(coopWebPortRaw) && int.TryParse(coopWebPortRaw, out int coopWebPort))
{
    config.CoOpWebPort = coopWebPort;
}

string? relayPortRaw = GetArgValue(args, "--relay-port") ?? Environment.GetEnvironmentVariable("ATLAS_RELAY_PORT");
if (!string.IsNullOrWhiteSpace(relayPortRaw) && int.TryParse(relayPortRaw, out int relayPort))
{
    config.CoOpRelayPort = relayPort;
}

string? relayStartRaw = GetArgValue(args, "--relay-range-start") ?? Environment.GetEnvironmentVariable("ATLAS_RELAY_RANGE_START");
if (!string.IsNullOrWhiteSpace(relayStartRaw) && int.TryParse(relayStartRaw, out int relayStart))
{
    config.CoOpRelayRangeStart = relayStart;
}

string? relayEndRaw = GetArgValue(args, "--relay-range-end") ?? Environment.GetEnvironmentVariable("ATLAS_RELAY_RANGE_END");
if (!string.IsNullOrWhiteSpace(relayEndRaw) && int.TryParse(relayEndRaw, out int relayEnd))
{
    config.CoOpRelayRangeEnd = relayEnd;
}

string? dataDirOverride = GetArgValue(args, "--data-dir") ?? Environment.GetEnvironmentVariable("ATLAS_DATA_DIR");
if (!string.IsNullOrWhiteSpace(dataDirOverride))
{
    config.DataDirectory = dataDirOverride;
}

if (HasFlag(args, "--no-tls"))
{
    config.UseTls = false;
}

string? portOffsetRaw = GetArgValue(args, "--port-offset") ?? Environment.GetEnvironmentVariable("ATLAS_PORT_OFFSET");
if (!string.IsNullOrWhiteSpace(portOffsetRaw) && int.TryParse(portOffsetRaw, out int portOffset))
{
    config.DirectoryPort += portOffset;
    config.LobbyPort = (short)(config.LobbyPort + portOffset);
    config.MonitorPort = (short)(config.MonitorPort + portOffset);
    if (config.CoOpWebPort > 0)
    {
        config.CoOpWebPort += portOffset;
    }
    if (config.CoOpRelayPort > 0)
    {
        config.CoOpRelayPort += portOffset;
        config.CoOpRelayRangeStart += portOffset;
        config.CoOpRelayRangeEnd += portOffset;
    }
}

string pfxPath = ServerConfig.NormalizeConfigPath(config.CertificatePfxPath, AppContext.BaseDirectory);
string cerPath = ServerConfig.NormalizeConfigPath(config.CertificateCerPath, AppContext.BaseDirectory);

X509Certificate2? cert = null;
if (config.UseTls)
{
    cert = CertificateHelper.LoadOrCreateCertificate(pfxPath, cerPath, config.CertificatePassword);
    Console.WriteLine($"[TLS] Certificaat geladen: {cert.Subject}");
    Console.WriteLine($"[TLS] Publiek certificaat (Windows .cer): {cerPath}");
    Console.WriteLine($"[TLS] Publiek certificaat (Linux PEM .crt): {Path.ChangeExtension(cerPath, ".crt")}");
}

var profiles = new ProfileStore(config);

// CLI helper: --set-password <username> <new-password>
int setPwIdx = Array.FindIndex(args, a => a.Equals("--set-password", StringComparison.OrdinalIgnoreCase));
if (setPwIdx >= 0)
{
    if (setPwIdx + 2 >= args.Length)
    {
        Console.WriteLine("Gebruik: AtlasRoguesServer --set-password <username> <password>");
        return 1;
    }
    var updatedProfile = profiles.SetPasswordForUser(args[setPwIdx + 1], args[setPwIdx + 2]);
    Console.WriteLine($"[Auth] Wachtwoord opgeslagen (PBKDF2-SHA256) voor '{updatedProfile.Handle}' (AccountId={updatedProfile.AccountId}).");
    cert?.Dispose();
    return 0;
}

var missions = new MissionCatalog();
var gears = new GearCatalog();
var runSaveEditor = new RunSaveEditor(gears);
var coopRegistry = new CoOpSessionRegistry();

await using var monitorServer = new MonitorServer(config, cert);
await using var relayServer = new CoOpRelayServer(config, cert, profiles);
await using var lobbyServer = new LobbyServer(config, cert, profiles, missions, gears, coopRegistry, monitorServer, relayServer);
await using var directoryServer = new DirectoryServer(config, cert, profiles, id => lobbyServer.IsAccountLoggedIn(id, out _));
await using var coopWebServer = new CoOpInviteWebServer(config, coopRegistry, relayServer);

directoryServer.Start();
lobbyServer.Start();
monitorServer.Start();
relayServer.Start();
coopWebServer.Start();

if (runSelfTest)
{
    try
    {
        int exitCode = await ProtocolSelfTest.RunAsync(config);
        cert?.Dispose();
        return exitCode;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[FAIL] Self-test mislukt: {ex}");
        cert?.Dispose();
        return 1;
    }
}

using var shutdownCts = new CancellationTokenSource();

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdownCts.Cancel();
};

// Graceful SIGTERM / SIGINT handling on Linux (systemd, Docker, kill) and macOS
using PosixSignalRegistration? sigTermReg = !OperatingSystem.IsWindows()
    ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
    {
        ctx.Cancel = true;
        Console.WriteLine("[Signal] SIGTERM ontvangen — server sluit netjes af...");
        shutdownCts.Cancel();
    })
    : null;

using PosixSignalRegistration? sigIntReg = !OperatingSystem.IsWindows()
    ? PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
    {
        ctx.Cancel = true;
        shutdownCts.Cancel();
    })
    : null;

Console.WriteLine();
if (headlessMode)
{
    Console.WriteLine("Server draait in headless/service modus (stuur SIGTERM of Ctrl+C om af te sluiten).");
}
else
{
    Console.WriteLine("Server draait! Typ een commando ('status', 'players', 'coop', 'give-gear', 'test', 'quit') of druk op Ctrl+C.");
}
Console.WriteLine();

Task? consoleTask = headlessMode
    ? null
    : Task.Run(async () =>
    {
        while (!shutdownCts.IsCancellationRequested)
        {
            string? line = Console.ReadLine();
            if (line is null)
            {
                break;
            }

            string trimmed = line.Trim();
            string cmd = trimmed.ToLowerInvariant();
            if (cmd.StartsWith("set-password ", StringComparison.Ordinal))
            {
                string[] parts = trimmed.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3)
                {
                    Console.WriteLine("Gebruik: set-password <username> <password>");
                }
                else
                {
                    var p = profiles.SetPasswordForUser(parts[1], parts[2]);
                    Console.WriteLine($"[Auth] Wachtwoord bijgewerkt voor '{p.Handle}' (AccountId={p.AccountId}).");
                }
                continue;
            }

            switch (cmd)
            {
                case "accounts":
                    var allProfiles = profiles.ListAllProfilesOnDisk();
                    if (allProfiles.Count == 0)
                    {
                        Console.WriteLine("[Accounts] Nog geen geregistreerde accounts.");
                    }
                    else
                    {
                        foreach (var p in allProfiles)
                        {
                            string pwStatus = string.IsNullOrEmpty(p.PasswordHash) ? "NO PASSWORD" : "PASSWORD SET";
                            Console.WriteLine($"  {p.Handle} (User='{p.UserName}', AccountId={p.AccountId}, {pwStatus})");
                        }
                    }
                    break;

                case "status":
                    Console.WriteLine($"[Status] Directory: {directoryServer.ActiveConnectionCount} | Lobby: {lobbyServer.ActiveConnectionCount} | GameServers: {monitorServer.ActiveServerCount} | Matches: {lobbyServer.ActiveMatchCount} | Co-Op: {coopRegistry.ActiveSessions.Count} | Relays: {relayServer.ActiveTunnelCount}");
                    break;

                case "relays":
                    var tunnels = relayServer.ActiveTunnels;
                    if (tunnels.Count == 0)
                    {
                        Console.WriteLine("[Relays] Geen actieve Co-Op relay-tunnels.");
                    }
                    else
                    {
                        foreach (var t in tunnels)
                        {
                            Console.WriteLine($"  Host={t.Handle} (AccountId={t.AccountId}, IP={t.RemoteAddress}) | Lobby=:{t.PublicLobbyPort}->127.0.0.1:{t.TargetLobbyPort} | Combat=:{t.PublicCombatPort}->127.0.0.1:{t.TargetCombatPort} | Streams={t.ActiveGuestStreamCount}");
                        }
                    }
                    break;

                case "players":
                    var active = lobbyServer.ActiveConnections.ToArray();
                    if (active.Length == 0)
                    {
                        Console.WriteLine("[Players] Geen actieve lobby-verbindingen.");
                    }
                    else
                    {
                        foreach (var c in active)
                        {
                            Console.WriteLine($"  #{c.ConnectionId} {c.Handle} (AccountId={c.AccountId}, IP={c.RemoteAddress})");
                        }
                    }
                    break;

                case "coop":
                    var sessions = coopRegistry.ActiveSessions;
                    if (sessions.Count == 0)
                    {
                        Console.WriteLine("[CoOp] Geen actieve Co-Op sessies.");
                    }
                    else
                    {
                        foreach (var s in sessions)
                        {
                            bool isRelayed = relayServer.TryGetHostTunnel(s.HostAccountId, out RelayHostTunnel? rt) && rt is not null;
                            string relayTag = isRelayed ? $" | RELAY=:{rt!.PublicLobbyPort}/:{rt.PublicCombatPort}" : string.Empty;
                            Console.WriteLine($"  Host={s.HostHandle} | ID={s.SessionId} | Addr={s.ListenAddress}/{s.InternalListenAddress}:{s.ListenPort}{relayTag} | Locked={s.IsLocked} | Members={s.MemberAccountIds.Count}");
                            Console.WriteLine($"    In-game Link : {s.InGameJoinLink}");
                            if (config.CoOpWebPort > 0)
                            {
                                Console.WriteLine($"    Web Invite   : {coopWebServer.BuildShareableWebLink(s.SessionId)}");
                            }
                        }
                    }
                    break;

                case "give-gear":
                case "give-gear --replace":
                    PrintGearInjectionResults(runSaveEditor.PopulateAllRunSaves(replaceExisting: cmd.Contains("--replace"), customRoot: runDirArg));
                    break;

                case "clear-gear":
                case "clear-gear --all":
                    PrintGearInjectionResults(runSaveEditor.ClearInjectedGearFromAllRunSaves(clearAll: cmd.Contains("--all"), customRoot: runDirArg));
                    break;

                case "test":
                    try
                    {
                        await ProtocolSelfTest.RunAsync(config, shutdownCts.Token);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[FAIL] {ex.Message}");
                    }
                    break;

                case "quit":
                case "exit":
                    shutdownCts.Cancel();
                    break;

                case "help":
                case "?":
                    Console.WriteLine("Commando's: status, players, accounts, set-password <user> <pass>, coop, relays, give-gear, clear-gear, test, quit");
                    break;

                case "":
                    break;

                default:
                    Console.WriteLine($"Onbekend commando '{cmd}'. Typ 'help' voor opties.");
                    break;
            }
        }
    });

try
{
    await Task.Delay(Timeout.Infinite, shutdownCts.Token);
}
catch (OperationCanceledException)
{
    // Expected on Ctrl+C, SIGTERM, or 'quit'.
}

Console.WriteLine("Server wordt afgesloten...");
cert?.Dispose();
return 0;

static bool HasFlag(string[] args, string flag) =>
    args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

static string? GetArgValue(string[] args, string flag)
{
    int idx = Array.FindIndex(args, a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
    return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
}

static async Task<int> RunCoOpRelayClientAsync(string[] args, bool headlessMode)
{
    // Auto-read defaults from AtlasRoguesConfig.local.json / AtlasRoguesConfig.json if present nearby
    (string? cfgServer, int? cfgDirPort, string? cfgUser, string? cfgPass) = TryReadGameClientConfig(GetArgValue(args, "--game-config"));

    string? serverHost = GetArgValue(args, "--server")
        ?? Environment.GetEnvironmentVariable("ATLAS_SERVER")
        ?? cfgServer;
    string? userName = GetArgValue(args, "--user")
        ?? Environment.GetEnvironmentVariable("ATLAS_USER")
        ?? cfgUser;
    string? password = GetArgValue(args, "--password")
        ?? Environment.GetEnvironmentVariable("ATLAS_PASSWORD")
        ?? cfgPass;

    int relayPort = 6095;
    if (int.TryParse(GetArgValue(args, "--relay-port") ?? Environment.GetEnvironmentVariable("ATLAS_RELAY_PORT"), out int explicitRelayPort) && explicitRelayPort > 0)
    {
        relayPort = explicitRelayPort;
    }
    else if (int.TryParse(GetArgValue(args, "--port-offset") ?? Environment.GetEnvironmentVariable("ATLAS_PORT_OFFSET"), out int relayOffset))
    {
        relayPort += relayOffset;
    }
    else if (cfgDirPort.HasValue && cfgDirPort.Value > 0 && cfgDirPort.Value != 6050)
    {
        relayPort += cfgDirPort.Value - 6050;
    }

    int localLobbyPort = int.TryParse(GetArgValue(args, "--local-lobby-port"), out int llp) && llp > 0 ? llp : 6090;
    int localCombatPort = int.TryParse(GetArgValue(args, "--local-combat-port"), out int lcp) && lcp > 0 ? lcp : 7777;
    bool useTls = !HasFlag(args, "--no-tls");

    if (!headlessMode)
    {
        if (string.IsNullOrWhiteSpace(serverHost))
        {
            Console.Write("Server adres (bijv. rouges.evos.live): ");
            serverHost = Console.ReadLine()?.Trim();
        }
        if (string.IsNullOrWhiteSpace(userName))
        {
            Console.Write("PlatformUserName (zelfde als in AtlasRoguesConfig.json): ");
            userName = Console.ReadLine()?.Trim();
        }
        if (string.IsNullOrEmpty(password))
        {
            Console.Write("PlatformPassword: ");
            password = Console.ReadLine()?.Trim() ?? string.Empty;
        }
    }

    if (string.IsNullOrWhiteSpace(serverHost) || string.IsNullOrWhiteSpace(userName))
    {
        Console.WriteLine("Gebruik: AtlasRoguesServer --relay --server <host> --user <username> --password <password> [--relay-port 6095] [--port-offset N] [--no-tls]");
        return 1;
    }

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };
    using PosixSignalRegistration? sigTerm = !OperatingSystem.IsWindows()
        ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; cts.Cancel(); })
        : null;

    var client = new CoOpRelayClient(new CoOpRelayClientOptions
    {
        ServerHost = serverHost,
        RelayPort = relayPort,
        UseTls = useTls,
        UserName = userName,
        Password = password ?? string.Empty,
        LocalLobbyPort = localLobbyPort,
        LocalCombatPort = localCombatPort,
        AutoReconnect = true
    });

    await client.RunAsync(cts.Token);
    return 0;
}

static (string? Server, int? DirPort, string? User, string? Pass) TryReadGameClientConfig(string? explicitPath)
{
    var candidates = new List<string>();
    if (!string.IsNullOrWhiteSpace(explicitPath))
    {
        candidates.Add(explicitPath);
    }
    string cwd = Directory.GetCurrentDirectory();
    string exeDir = AppContext.BaseDirectory;
    foreach (string root in new[] { cwd, exeDir })
    {
        candidates.Add(Path.Combine(root, "AtlasRoguesConfig.local.json"));
        candidates.Add(Path.Combine(root, "AtlasRoguesConfig.json"));
        candidates.Add(Path.Combine(root, "Config", "AtlasRoguesConfig.local.json"));
        candidates.Add(Path.Combine(root, "Config", "AtlasRoguesConfig.json"));
        candidates.Add(Path.Combine(root, "..", "Config", "AtlasRoguesConfig.local.json"));
        candidates.Add(Path.Combine(root, "..", "Config", "AtlasRoguesConfig.json"));
    }

    string? server = null;
    int? dirPort = null;
    string? user = null;
    string? pass = null;

    // Read base config first, then .local.json overrides
    foreach (string path in candidates.Distinct(StringComparer.OrdinalIgnoreCase).Reverse())
    {
        if (!File.Exists(path)) continue;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("DirectoryServerAddress", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sEl.GetString()))
                server = sEl.GetString();
            if (root.TryGetProperty("DirectoryServerPort", out JsonElement pEl) && pEl.TryGetInt32(out int dp))
                dirPort = dp;
            if (root.TryGetProperty("PlatformUserName", out JsonElement uEl) && uEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(uEl.GetString()))
                user = uEl.GetString();
            if (root.TryGetProperty("PlatformPassword", out JsonElement pwEl) && pwEl.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(pwEl.GetString()))
                pass = pwEl.GetString();
        }
        catch { }
    }

    return (server, dirPort, user, pass);
}

static void PrintGearInjectionResults(List<RunGearInjectionResult> results)
{
    if (results.Count == 0)
    {
        Console.WriteLine($"[Gear] Geen .run save-bestanden gevonden in '{RunSaveEditor.GetAtlasRoguesSaveRoot()}'. Start eerst een run in-game of geef --run-dir op!");
        return;
    }

    foreach (RunGearInjectionResult r in results)
    {
        if (r.Error is not null)
        {
            Console.WriteLine($"[Gear] FOUT bij {r.FilePath}: {r.Error}");
        }
        else
        {
            Console.WriteLine($"[Gear] {r.FilePath}");
            string delta = r.AddedCount >= 0 ? $"+{r.AddedCount} toegevoegd" : $"{r.AddedCount} verwijderd";
            Console.WriteLine($"       {delta} -> totaal {r.TotalCount} gears (Offense={r.OffenseCount}, Defense={r.DefenseCount}, Utility={r.UtilityCount}).");
        }
    }
}
