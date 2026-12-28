using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;

namespace AtlasRoguesServer.Services;

public sealed class CoOpSessionInfo
{
    public required string SessionId { get; init; }
    public required int HostConnectionId { get; set; }
    public required long HostAccountId { get; init; }
    public string HostHandle { get; set; } = string.Empty;
    public required string ListenAddress { get; set; }
    public required string InternalListenAddress { get; set; }
    public string HostPublicIp { get; set; } = string.Empty;
    public required short ListenPort { get; set; }
    public bool IsLocked { get; set; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public HashSet<long> MemberAccountIds { get; } = new();
    public HashSet<long> KnownMemberAccountIds { get; } = new();

    public string JoinBaseUrl { get; init; } = "http://rouges.evos.live/join/";
    public string InGameJoinLink => $"{(JoinBaseUrl.EndsWith('/') ? JoinBaseUrl : JoinBaseUrl + "/")}{SessionId}";
    public string ProtocolLaunchUri => $"atlasrogues://game/155/region/live/{SessionId}";

    public bool CanJoinOrReconnect(long accountId, bool allowRejoinLockedByLink)
    {
        if (!IsLocked)
        {
            return true;
        }

        lock (MemberAccountIds)
        {
            if (KnownMemberAccountIds.Contains(accountId) || MemberAccountIds.Contains(accountId))
            {
                return true;
            }

            // Allow a friend with the private GUID link to reconnect/drop-in if a slot (< 4) is open.
            return allowRejoinLockedByLink && MemberAccountIds.Count < 4;
        }
    }

    /// <summary>
    /// Builds an ordered list of candidate host IPs for a joining client.
    /// Atlas Rogues' CoOpSessionManager automatically iterates through all returned addresses on connect failure.
    /// - Same-LAN / same-WAN-IP clients try InternalListenAddress first, then ListenAddress, then HostPublicIp.
    /// - Remote internet clients try external/public IPs first, then InternalListenAddress as fallback.
    /// </summary>
    public string[] GetCandidateAddressesForClient(string clientIp, string? serverPublicFallback = null)
    {
        bool sameNetwork = !string.IsNullOrWhiteSpace(clientIp)
            && (string.Equals(clientIp, HostPublicIp, StringComparison.OrdinalIgnoreCase)
                || IsLoopback(clientIp)
                || (IsPrivateIpv4(clientIp) && IsPrivateIpv4(HostPublicIp)));

        var candidates = new List<string>(4);
        void AddIfValid(string? ip)
        {
            if (string.IsNullOrWhiteSpace(ip)) return;
            string clean = ip.Trim();
            if (clean is "0.0.0.0" or "::" or "unknown") return;
            if (!candidates.Contains(clean, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(clean);
            }
        }

        if (sameNetwork)
        {
            AddIfValid(InternalListenAddress);
            AddIfValid(ListenAddress);
            AddIfValid(HostPublicIp);
        }
        else
        {
            // Remote internet friend: prioritize public/non-private addresses first!
            if (!IsPrivateIpv4(ListenAddress) && !IsLoopback(ListenAddress))
            {
                AddIfValid(ListenAddress);
            }
            if (!IsPrivateIpv4(HostPublicIp) && !IsLoopback(HostPublicIp))
            {
                AddIfValid(HostPublicIp);
            }
            if (!string.IsNullOrWhiteSpace(serverPublicFallback)
                && !IsPrivateIpv4(serverPublicFallback)
                && !IsLoopback(serverPublicFallback))
            {
                AddIfValid(serverPublicFallback);
            }
            AddIfValid(ListenAddress);
            AddIfValid(InternalListenAddress);
        }

        return candidates.ToArray();
    }

    public static bool IsLoopback(string? ip) =>
        !string.IsNullOrWhiteSpace(ip)
        && (ip.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || ip.Equals("::1", StringComparison.OrdinalIgnoreCase)
            || ip.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    public static bool IsPrivateIpv4(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip, out IPAddress? parsed))
        {
            return false;
        }

        if (parsed.IsIPv4MappedToIPv6)
        {
            parsed = parsed.MapToIPv4();
        }

        if (parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return false;
        }

        byte[] b = parsed.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 127);
    }
}

public sealed class CoOpSessionRegistry
{
    private static readonly Regex WebLinkRegex = new(@"https?://[^/\s]+/join/([a-zA-Z0-9-]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ProtocolLinkRegex = new(@"\w+://game/\d+/region/[^/]+/([a-zA-Z0-9-]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ConcurrentDictionary<string, CoOpSessionInfo> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<CoOpSessionInfo> ActiveSessions => _sessions.Values.ToArray();

    /// <summary>
    /// Extracts a clean Co-Op session ID from either a raw GUID or a pasted join link.
    /// </summary>
    public static string NormalizeSessionId(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        string trimmed = input.Trim();
        Match webMatch = WebLinkRegex.Match(trimmed);
        if (webMatch.Success)
        {
            return webMatch.Groups[1].Value;
        }

        Match protoMatch = ProtocolLinkRegex.Match(trimmed);
        if (protoMatch.Success)
        {
            return protoMatch.Groups[1].Value;
        }

        return trimmed;
    }

    public bool TryRegister(CoOpSessionInfo session)
    {
        if (_sessions.TryAdd(session.SessionId, session))
        {
            return true;
        }

        // Allow the SAME host to re-register / resume a Continued Co-Op Run with the same SessionId!
        if (_sessions.TryGetValue(session.SessionId, out CoOpSessionInfo? existing)
            && existing.HostAccountId == session.HostAccountId)
        {
            _sessions[session.SessionId] = session;
            return true;
        }

        return false;
    }

    public bool TryGet(string sessionId, out CoOpSessionInfo? session)
    {
        string normalized = NormalizeSessionId(sessionId);
        return _sessions.TryGetValue(normalized, out session);
    }

    public bool TryLock(string sessionId, out CoOpSessionInfo? session)
    {
        string normalized = NormalizeSessionId(sessionId);
        if (_sessions.TryGetValue(normalized, out session))
        {
            session.IsLocked = true;
            return true;
        }
        return false;
    }

    public bool Close(string sessionId, out CoOpSessionInfo? removed)
    {
        string normalized = NormalizeSessionId(sessionId);
        return _sessions.TryRemove(normalized, out removed);
    }

    public void RemoveMember(string sessionId, long accountId)
    {
        string normalized = NormalizeSessionId(sessionId);
        if (_sessions.TryGetValue(normalized, out CoOpSessionInfo? session))
        {
            lock (session.MemberAccountIds)
            {
                session.MemberAccountIds.Remove(accountId);
            }
        }
    }

    public void RemoveActiveMemberFromAllSessions(long accountId)
    {
        if (accountId == 0) return;
        foreach (CoOpSessionInfo session in _sessions.Values)
        {
            lock (session.MemberAccountIds)
            {
                session.MemberAccountIds.Remove(accountId);
            }
        }
    }

    public int CloseSessionsOwnedBy(int connectionId)
    {
        int removed = 0;
        foreach (CoOpSessionInfo session in _sessions.Values)
        {
            if (session.HostConnectionId == connectionId && _sessions.TryRemove(session.SessionId, out _))
            {
                removed++;
            }
        }
        return removed;
    }
}
