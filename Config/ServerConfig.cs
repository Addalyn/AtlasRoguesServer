using System.Text.Json;

namespace AtlasRoguesServer.Config;

public sealed class ServerConfig
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public string BindAddress { get; set; } = "0.0.0.0";

    public string AdvertisedLobbyAddress { get; set; } = "127.0.0.1";

    public string PublicHostname { get; set; } = string.Empty;

    public int DirectoryPort { get; set; } = 6050;

    public short LobbyPort { get; set; } = 6060;

    public short MonitorPort { get; set; } = 6070;

    public int CoOpWebPort { get; set; } = 6080;

    public string CoOpJoinBaseUrl { get; set; } = "http://rouges.evos.live/join/";

    public int CoOpRelayPort { get; set; } = 6095;

    public int CoOpRelayRangeStart { get; set; } = 16100;

    public int CoOpRelayRangeEnd { get; set; } = 16200;

    public bool UseTls { get; set; } = true;

    public string CertificatePfxPath { get; set; } = "certs/atlasrogues.pfx";

    public string CertificateCerPath { get; set; } = "certs/atlasrogues.cer";

    public string CertificatePassword { get; set; } = "atlasrogues-local";

    public string DataDirectory { get; set; } = "data";

    public string BuildCoOpJoinLink(string sessionId)
    {
        string prefix = string.IsNullOrWhiteSpace(CoOpJoinBaseUrl)
            ? "http://rouges.evos.live/join/"
            : CoOpJoinBaseUrl.Trim();
        if (!prefix.EndsWith('/'))
        {
            prefix += "/";
        }
        return $"{prefix}{sessionId}";
    }

    public static string NormalizeConfigPath(string path, string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return baseDirectory;
        }

        // Convert Windows backslashes or Unix slashes to the host OS separator
        string normalized = path
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);

        return Path.IsPathRooted(normalized)
            ? normalized
            : Path.Combine(baseDirectory, normalized);
    }

    public bool UnlockAllFreelancersByDefault { get; set; } = true;

    public int DefaultISO { get; set; } = 50000;

    public int DefaultFreelancerCurrency { get; set; } = 10000;

    public int DefaultUnlockTokens { get; set; } = 25;

    public bool RequirePassword { get; set; } = true;

    public bool AllowAutoRegisterNewAccounts { get; set; } = true;

    public bool AllowRejoinLockedCoOpSessions { get; set; } = true;

    public bool VerbosePacketLogging { get; set; } = true;

    public static ServerConfig LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            string json = File.ReadAllText(path);
            ServerConfig? loaded = JsonSerializer.Deserialize<ServerConfig>(json, JsonOptions);
            if (loaded is not null)
            {
                return loaded;
            }
        }

        ServerConfig defaults = new();
        defaults.Save(path);
        return defaults;
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}
