using System.Text;

namespace AtlasRoguesServer.Persistence;

public static class AccountIdentity
{
    private const long BaseLocalAccountId = 1_000_000_000_000_000L;

    /// <summary>
    /// Returns incomingAccountId when positive; otherwise derives a deterministic, unique AccountId
    /// from the username/handle using 64-bit FNV-1a so each PlatformUserName gets its own save profile.
    /// </summary>
    public static long ResolveAccountId(long incomingAccountId, string? userName, string? handle)
    {
        if (incomingAccountId > 0)
        {
            return incomingAccountId;
        }

        string key = !string.IsNullOrWhiteSpace(userName)
            ? userName.Trim().ToLowerInvariant()
            : (!string.IsNullOrWhiteSpace(handle) ? handle.Trim().ToLowerInvariant() : "defaultplayer");

        ulong hash = 14695981039346656037UL;
        foreach (byte b in Encoding.UTF8.GetBytes(key))
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }

        long offset = (long)(hash & 0x0000_FFFF_FFFF_FFFFUL);
        if (offset == 0)
        {
            offset = 1;
        }

        return BaseLocalAccountId + offset;
    }

    public static string NormalizeHandle(string? handle, string? userName, long accountId)
    {
        string baseName = !string.IsNullOrWhiteSpace(handle)
            ? handle.Trim()
            : (!string.IsNullOrWhiteSpace(userName) ? userName.Trim() : $"Player{accountId % 10000}");

        if (baseName.Contains('#'))
        {
            return baseName;
        }

        int suffix = (int)(Math.Abs(accountId) % 900) + 100;
        return $"{baseName}#{suffix}";
    }
}
