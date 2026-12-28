using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AtlasRoguesServer.Config;

namespace AtlasRoguesServer.Services;

/// <summary>
/// Lightweight, zero-dependency cross-platform HTTP server (works on Linux & Windows without admin ACLs)
/// that serves shareable Co-Op invite pages (/join/{guid}), active session listing (/), and JSON API (/api/sessions).
/// </summary>
public sealed class CoOpInviteWebServer : IAsyncDisposable
{
    private readonly ServerConfig _config;
    private readonly CoOpSessionRegistry _registry;
    private readonly CoOpRelayServer? _relayServer;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    public int Port => _config.CoOpWebPort;

    public CoOpInviteWebServer(ServerConfig config, CoOpSessionRegistry registry, CoOpRelayServer? relayServer = null)
    {
        _config = config;
        _registry = registry;
        _relayServer = relayServer;
    }

    public void Start()
    {
        if (_config.CoOpWebPort <= 0)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        IPAddress bindIp = IPAddress.Parse(_config.BindAddress);
        _listener = new TcpListener(bindIp, _config.CoOpWebPort);
        _listener.Start();

        string displayHost = GetPublicHostDisplay();
        Console.WriteLine($"[CoOpWeb] Co-Op invite link server luistert op http://{displayHost}:{_config.CoOpWebPort}/ (GET /join/<guid>, /join/api.json, /api/sessions)");

        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public string BuildShareableWebLink(string sessionId, string? hostOverride = null)
    {
        string host = !string.IsNullOrWhiteSpace(hostOverride) ? hostOverride : GetPublicHostDisplay();
        return $"http://{host}:{_config.CoOpWebPort}/join/{sessionId}";
    }

    private string GetPublicHostDisplay()
    {
        if (!string.IsNullOrWhiteSpace(_config.PublicHostname))
        {
            return _config.PublicHostname.Trim();
        }
        if (!string.IsNullOrWhiteSpace(_config.AdvertisedLobbyAddress)
            && !_config.AdvertisedLobbyAddress.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return _config.AdvertisedLobbyAddress.Trim();
        }
        return "127.0.0.1";
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleHttpClientAsync(client, ct), ct);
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
                Console.WriteLine($"[CoOpWeb] Accept error: {ex.Message}");
            }
        }
    }

    private async Task HandleHttpClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using (client)
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using NetworkStream stream = client.GetStream();

                byte[] buf = new byte[4096];
                int bytesRead = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                if (bytesRead <= 0) return;

                string requestText = Encoding.UTF8.GetString(buf, 0, bytesRead);
                string firstLine = requestText.Split("\r\n", StringSplitOptions.None)[0];
                string[] parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                string method = parts.Length >= 1 ? parts[0] : "GET";
                string path = parts.Length >= 2 ? parts[1] : "/";
                int queryIdx = path.IndexOf('?');
                if (queryIdx >= 0) path = path[..queryIdx];

                if (method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(stream, "204 No Content", "text/plain; charset=utf-8", string.Empty, ct, cors: true).ConfigureAwait(false);
                    return;
                }

                string? hostHeader = null;
                foreach (string line in requestText.Split("\r\n"))
                {
                    if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
                    {
                        hostHeader = line[5..].Trim();
                        break;
                    }
                }

                if (path.Equals("/health", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/join/health", StringComparison.OrdinalIgnoreCase))
                {
                    string json = JsonSerializer.Serialize(new { status = "ok", activeCoOpSessions = _registry.ActiveSessions.Count });
                    await WriteResponseAsync(stream, "200 OK", "application/json; charset=utf-8", json, ct, cors: true).ConfigureAwait(false);
                    return;
                }

                if (path.Equals("/join/api.json", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api.json", StringComparison.OrdinalIgnoreCase))
                {
                    var sessionList = _registry.ActiveSessions
                        .OrderByDescending(s => s.CreatedUtc)
                        .Select(s =>
                        {
                            string joinUrl = _config.BuildCoOpJoinLink(s.SessionId);
                            return new
                            {
                                sessionId = s.SessionId,
                                host = s.HostHandle,
                                players = s.MemberAccountIds.Count,
                                maxPlayers = 4,
                                locked = s.IsLocked,
                                canReconnect = !s.IsLocked || _config.AllowRejoinLockedCoOpSessions,
                                status = s.IsLocked ? (_config.AllowRejoinLockedCoOpSessions ? "in_progress" : "locked") : "open",
                                relayed = _relayServer is not null && _relayServer.TryGetHostTunnel(s.HostAccountId, out _),
                                joinUrl,
                                inGameLink = joinUrl,
                                protocolUri = s.ProtocolLaunchUri,
                                shareLink = hostHeader is not null ? $"http://{hostHeader}/join/{s.SessionId}" : BuildShareableWebLink(s.SessionId),
                                createdUtc = s.CreatedUtc
                            };
                        })
                        .ToList();

                    string json = JsonSerializer.Serialize(new
                    {
                        updatedUtc = DateTime.UtcNow,
                        count = sessionList.Count,
                        sessions = sessionList
                    }, new JsonSerializerOptions { WriteIndented = true });
                    await WriteResponseAsync(stream, "200 OK", "application/json; charset=utf-8", json, ct, cors: true).ConfigureAwait(false);
                    return;
                }

                if (path.Equals("/api/sessions", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/join/api/sessions", StringComparison.OrdinalIgnoreCase))
                {
                    var sessions = _registry.ActiveSessions.Select(s => new
                    {
                        sessionId = s.SessionId,
                        host = s.HostHandle,
                        members = s.MemberAccountIds.Count,
                        maxPlayers = 4,
                        locked = s.IsLocked,
                        canReconnect = !s.IsLocked || _config.AllowRejoinLockedCoOpSessions,
                        status = s.IsLocked ? (_config.AllowRejoinLockedCoOpSessions ? "in_progress" : "locked") : "open",
                        relayed = _relayServer is not null && _relayServer.TryGetHostTunnel(s.HostAccountId, out _),
                        inGameLink = _config.BuildCoOpJoinLink(s.SessionId),
                        protocolUri = s.ProtocolLaunchUri,
                        shareLink = hostHeader is not null ? $"http://{hostHeader}/join/{s.SessionId}" : BuildShareableWebLink(s.SessionId),
                        createdUtc = s.CreatedUtc
                    });
                    string json = JsonSerializer.Serialize(sessions, new JsonSerializerOptions { WriteIndented = true });
                    await WriteResponseAsync(stream, "200 OK", "application/json; charset=utf-8", json, ct, cors: true).ConfigureAwait(false);
                    return;
                }

                if (path.Equals("/join", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] redirectBytes = Encoding.ASCII.GetBytes("HTTP/1.1 302 Found\r\nLocation: /join/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(redirectBytes, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    return;
                }

                if (path.StartsWith("/join/", StringComparison.OrdinalIgnoreCase))
                {
                    string rawId = Uri.UnescapeDataString(path[6..]).Trim('/');
                    if (!string.IsNullOrEmpty(rawId))
                    {
                        string html = BuildJoinPageHtml(rawId);
                        string status = _registry.TryGet(rawId, out _) ? "200 OK" : "404 Not Found";
                        await WriteResponseAsync(stream, status, "text/html; charset=utf-8", html, ct).ConfigureAwait(false);
                        return;
                    }
                }
                else
                {
                    // Also handle reverse proxies that strip the "/join/" prefix (e.g. proxy_pass http://127.0.0.1:6080/;)
                    // so requests to http://rouges.evos.live/join/<guid> arriving as GET /<guid> still render the invite page!
                    string stripped = Uri.UnescapeDataString(path.Trim('/'));
                    if (!string.IsNullOrEmpty(stripped)
                        && !stripped.Contains('/')
                        && (Guid.TryParse(stripped, out _) || _registry.TryGet(stripped, out _)))
                    {
                        string html = BuildJoinPageHtml(stripped);
                        string status = _registry.TryGet(stripped, out _) ? "200 OK" : "404 Not Found";
                        await WriteResponseAsync(stream, status, "text/html; charset=utf-8", html, ct).ConfigureAwait(false);
                        return;
                    }
                }

                // Default "/" or "/join/" -> active Co-Op sessions directory
                string indexHtml = BuildIndexPageHtml();
                await WriteResponseAsync(stream, "200 OK", "text/html; charset=utf-8", indexHtml, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore malformed or aborted HTTP probes.
        }
    }

    private string BuildJoinPageHtml(string sessionId)
    {
        bool exists = _registry.TryGet(sessionId, out CoOpSessionInfo? session) && session is not null;
        string safeId = WebUtility.HtmlEncode(sessionId);
        string inGameLink = WebUtility.HtmlEncode(_config.BuildCoOpJoinLink(sessionId));
        string protocolUri = $"atlasrogues://game/155/region/live/{safeId}";
        string statusBadge = !exists
            ? "<span class=\"badge closed\">Session Not Found / Closed</span>"
            : session!.IsLocked
                ? "<span class=\"badge locked\">In Progress — Reconnect Allowed</span>"
                : "<span class=\"badge open\">Open — Ready to Join</span>";

        string hostLine = exists
            ? $"<p><strong>Host:</strong> {WebUtility.HtmlEncode(session!.HostHandle)} &nbsp;|&nbsp; <strong>Players:</strong> {session.MemberAccountIds.Count}/4</p>"
            : "<p>This Co-Op session is no longer active. Ask the host to start or continue their Co-Op run and share a new link.</p>";

        string actions = exists
            ? $@"
                <div class=""code-box"" id=""linkBox"">{inGameLink}</div>
                <div class=""buttons"">
                    <button class=""btn primary"" onclick=""copyLink()"">Copy In-Game Join Link</button>
                    <a class=""btn secondary"" href=""{protocolUri}"">Launch Atlas Rogues</a>
                </div>
                <p class=""hint"" id=""copyStatus"">Paste this link in Atlas Rogues &rarr; <strong>Co-Op &rarr; Join &rarr; Paste Link</strong>.</p>
                <details>
                    <summary>Command-line auto-join</summary>
                    <pre>AtlasRogues.exe -url &quot;{protocolUri}&quot;</pre>
                </details>"
            : "";

        const string backHref = "./";
        return $@"<!DOCTYPE html>
<html lang=""en"">
<head>
<meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<title>Atlas Rogues Co-Op Invite</title>
<style>
  body {{ font-family: system-ui, -apple-system, sans-serif; background: #0f1221; color: #eef2ff; margin: 0; display: grid; place-items: center; min-height: 100vh; padding: 20px; }}
  .card {{ background: #1a1f36; border: 1px solid #2f3860; border-radius: 14px; padding: 28px; max-width: 560px; width: 100%; box-shadow: 0 18px 40px rgba(0,0,0,.45); }}
  h1 {{ margin: 0 0 10px; font-size: 1.5rem; color: #a5b4fc; }}
  .badge {{ display: inline-block; padding: 4px 10px; border-radius: 999px; font-size: .82rem; font-weight: 600; margin-bottom: 14px; }}
  .badge.open {{ background: #14532d; color: #86efac; }}
  .badge.locked {{ background: #713f12; color: #fde047; }}
  .badge.closed {{ background: #7f1d1d; color: #fca5a5; }}
  .code-box {{ background: #0b0e1a; border: 1px solid #394473; padding: 12px; border-radius: 8px; font-family: monospace; word-break: break-all; margin: 14px 0; color: #fde68a; }}
  .buttons {{ display: flex; gap: 10px; flex-wrap: wrap; }}
  .btn {{ border: 0; border-radius: 8px; padding: 10px 16px; font-weight: 600; cursor: pointer; text-decoration: none; font-size: .95rem; }}
  .btn.primary {{ background: #6366f1; color: #fff; }}
  .btn.secondary {{ background: #2d3659; color: #e0e7ff; }}
  .hint {{ color: #94a3b8; font-size: .9rem; margin-top: 12px; }}
  pre {{ background: #0b0e1a; padding: 10px; border-radius: 6px; overflow-x: auto; font-size: .82rem; }}
  a.back {{ color: #93c5fd; font-size: .88rem; display: inline-block; margin-top: 16px; }}
</style>
</head>
<body>
  <div class=""card"">
    <h1>Atlas Rogues Co-Op Invite</h1>
    {statusBadge}
    {hostLine}
    {actions}
    <a class=""back"" href=""{backHref}"">&larr; View all active Co-Op sessions</a>
  </div>
  <script>
    function copyLink() {{
      const text = document.getElementById('linkBox').innerText;
      navigator.clipboard.writeText(text).then(() => {{
        document.getElementById('copyStatus').innerText = 'Copied! Now click Paste Link inside Atlas Rogues Co-Op Join.';
      }});
    }}
  </script>
</body>
</html>";
    }

    private string BuildIndexPageHtml()
    {
        var sessions = _registry.ActiveSessions.OrderByDescending(s => s.CreatedUtc).ToList();
        var sb = new StringBuilder();
        if (sessions.Count == 0)
        {
            sb.Append("<p class=\"hint\">No active Co-Op sessions right now. Host a Co-Op run in-game to appear here automatically!</p>");
        }
        else
        {
            foreach (CoOpSessionInfo s in sessions)
            {
                string safeHost = WebUtility.HtmlEncode(s.HostHandle);
                string safeId = WebUtility.HtmlEncode(s.SessionId);
                string badge = s.IsLocked
                    ? "<span class=\"badge locked\">Locked</span>"
                    : "<span class=\"badge open\">Open</span>";
                string relayBadge = _relayServer is not null && _relayServer.TryGetHostTunnel(s.HostAccountId, out _)
                    ? "<span class=\"badge open\">Relayed</span>"
                    : "";
                string inGameLink = _config.BuildCoOpJoinLink(s.SessionId);
                string joinHref = safeId;
                sb.Append($@"
                <div class=""item"">
                  <div><strong>{safeHost}</strong> ({s.MemberAccountIds.Count}/4) {badge}{relayBadge}</div>
                  <div class=""small"">{WebUtility.HtmlEncode(inGameLink)}</div>
                  <div class=""buttons"">
                    <button class=""btn primary"" onclick=""navigator.clipboard.writeText('{WebUtility.HtmlEncode(inGameLink)}')"">Copy In-Game Link</button>
                    <a class=""btn secondary"" href=""{joinHref}"">Invite Page</a>
                  </div>
                </div>");
            }
        }

        return $@"<!DOCTYPE html>
<html lang=""en"">
<head>
<meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<title>Atlas Rogues — Active Co-Op Sessions</title>
<style>
  body {{ font-family: system-ui, -apple-system, sans-serif; background: #0f1221; color: #eef2ff; margin: 0; display: grid; place-items: center; min-height: 100vh; padding: 20px; }}
  .card {{ background: #1a1f36; border: 1px solid #2f3860; border-radius: 14px; padding: 28px; max-width: 640px; width: 100%; box-shadow: 0 18px 40px rgba(0,0,0,.45); }}
  h1 {{ margin: 0 0 14px; font-size: 1.5rem; color: #a5b4fc; }}
  .item {{ background: #111528; border: 1px solid #2e375c; border-radius: 10px; padding: 14px; margin-bottom: 12px; }}
  .small {{ font-family: monospace; font-size: .82rem; color: #fde68a; word-break: break-all; margin: 8px 0; }}
  .badge {{ display: inline-block; padding: 2px 8px; border-radius: 999px; font-size: .75rem; font-weight: 600; margin-left: 6px; }}
  .badge.open {{ background: #14532d; color: #86efac; }}
  .badge.locked {{ background: #713f12; color: #fde047; }}
  .buttons {{ display: flex; gap: 8px; flex-wrap: wrap; }}
  .btn {{ border: 0; border-radius: 8px; padding: 8px 12px; font-weight: 600; cursor: pointer; text-decoration: none; font-size: .88rem; }}
  .btn.primary {{ background: #6366f1; color: #fff; }}
  .btn.secondary {{ background: #2d3659; color: #e0e7ff; }}
  .hint {{ color: #94a3b8; }}
</style>
</head>
<body>
  <div class=""card"">
    <h1>Atlas Rogues — Active Co-Op Sessions</h1>
    {sb}
  </div>
</body>
</html>";
    }

    private static async Task WriteResponseAsync(NetworkStream stream, string status, string contentType, string body, CancellationToken ct, bool cors = false)
    {
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        string extraHeaders = cors
            ? "Access-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: GET, OPTIONS\r\nCache-Control: no-store, max-age=0\r\n"
            : string.Empty;
        string header = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\n{extraHeaders}Content-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _cts.Dispose();
        }
        _listener?.Stop();
        if (_acceptTask is not null)
        {
            try { await _acceptTask.ConfigureAwait(false); } catch { }
        }
    }
}
