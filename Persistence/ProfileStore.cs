using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AtlasRoguesServer.Config;
using AtlasRoguesServer.Models;

namespace AtlasRoguesServer.Persistence;

public sealed class ProfileStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _profilesDir;
    private readonly ServerConfig _config;
    private readonly ConcurrentDictionary<long, PlayerProfile> _cache = new();
    private readonly Lock _fileLock = new();

    public ProfileStore(ServerConfig config)
    {
        _config = config;
        string dataRoot = ServerConfig.NormalizeConfigPath(config.DataDirectory, AppContext.BaseDirectory);
        _profilesDir = Path.Combine(dataRoot, "profiles");
        Directory.CreateDirectory(_profilesDir);
    }

    public PlayerProfile GetOrCreateProfile(long accountId, string? userName, string? handle, string? languageCode)
    {
        if (accountId <= 0)
        {
            accountId = 1000000000000001L;
        }

        return _cache.GetOrAdd(accountId, id => LoadOrInitialize(id, userName, handle, languageCode));
    }

    private const int Pbkdf2Iterations = 100_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    public IReadOnlyCollection<PlayerProfile> GetLoadedProfiles() => _cache.Values.ToArray();

    public List<PlayerProfile> ListAllProfilesOnDisk()
    {
        var results = new List<PlayerProfile>();
        lock (_fileLock)
        {
            if (!Directory.Exists(_profilesDir))
            {
                return results;
            }

            foreach (string file in Directory.EnumerateFiles(_profilesDir, "*.json"))
            {
                try
                {
                    PlayerProfile? p = JsonSerializer.Deserialize<PlayerProfile>(File.ReadAllText(file), JsonOptions);
                    if (p is not null)
                    {
                        results.Add(p);
                    }
                }
                catch
                {
                    // Skip unreadable file
                }
            }
        }
        return results;
    }

    public bool TryAuthenticate(
        long accountId,
        string? rawUserName,
        string? normalizedHandle,
        string? languageCode,
        AuthInfoDto? authInfo,
        out PlayerProfile? profile,
        out string errorMessage)
    {
        string? submittedPassword = ExtractSubmittedPassword(authInfo);

        if (!_config.RequirePassword)
        {
            profile = GetOrCreateProfile(accountId, rawUserName, normalizedHandle, languageCode);
            errorMessage = string.Empty;
            return true;
        }

        if (string.IsNullOrEmpty(submittedPassword))
        {
            profile = null;
            errorMessage = "Password is required. Set PlatformPassword in AtlasRoguesConfig.local.json.";
            return false;
        }

        PlayerProfile? existing = TryGetExistingProfile(accountId);
        if (existing is null)
        {
            if (!_config.AllowAutoRegisterNewAccounts)
            {
                profile = null;
                errorMessage = "Account does not exist on this server.";
                return false;
            }

            PlayerProfile created = GetOrCreateProfile(accountId, rawUserName, normalizedHandle, languageCode);
            SetProfilePassword(created, submittedPassword);
            Save(created);
            Console.WriteLine($"[Auth] Nieuw account geregistreerd met wachtwoord: '{created.Handle}' (AccountId={created.AccountId}).");
            profile = created;
            errorMessage = string.Empty;
            return true;
        }

        // Legacy profile created before password authentication was enabled: bind password on first valid login.
        if (string.IsNullOrEmpty(existing.PasswordHash) || string.IsNullOrEmpty(existing.PasswordSalt))
        {
            SetProfilePassword(existing, submittedPassword);
            Save(existing);
            Console.WriteLine($"[Auth] Wachtwoord gekoppeld aan bestaand account '{existing.Handle}' (AccountId={existing.AccountId}).");
            profile = existing;
            errorMessage = string.Empty;
            return true;
        }

        if (!VerifyPassword(submittedPassword, existing.PasswordSalt, existing.PasswordHash))
        {
            profile = null;
            errorMessage = "Invalid username or password.";
            return false;
        }

        profile = existing;
        errorMessage = string.Empty;
        return true;
    }

    public PlayerProfile SetPasswordForUser(string userName, string newPassword)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("Username cannot be empty.", nameof(userName));
        }
        if (string.IsNullOrEmpty(newPassword))
        {
            throw new ArgumentException("Password cannot be empty.", nameof(newPassword));
        }

        long accountId = AccountIdentity.ResolveAccountId(0, userName, userName);
        string handle = AccountIdentity.NormalizeHandle(userName, userName, accountId);
        PlayerProfile profile = GetOrCreateProfile(accountId, userName, handle, "en");
        SetProfilePassword(profile, newPassword);
        Save(profile);
        return profile;
    }

    private PlayerProfile? TryGetExistingProfile(long accountId)
    {
        if (_cache.TryGetValue(accountId, out PlayerProfile? cached))
        {
            return cached;
        }

        string path = GetProfilePath(accountId);
        if (!File.Exists(path))
        {
            return null;
        }

        return GetOrCreateProfile(accountId, null, null, null);
    }

    private static string? ExtractSubmittedPassword(AuthInfoDto? authInfo)
    {
        if (authInfo is null)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(authInfo.Password))
        {
            return authInfo.Password;
        }

        if (authInfo.Type == AuthType.RequestTicket && !string.IsNullOrEmpty(authInfo.TicketData))
        {
            return authInfo.TicketData;
        }

        return null;
    }

    private static void SetProfilePassword(PlayerProfile profile, string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            HashBytes);

        profile.PasswordSalt = Convert.ToBase64String(salt);
        profile.PasswordHash = Convert.ToBase64String(hash);
    }

    private static bool VerifyPassword(string password, string saltBase64, string hashBase64)
    {
        try
        {
            byte[] salt = Convert.FromBase64String(saltBase64);
            byte[] expectedHash = Convert.FromBase64String(hashBase64);
            byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password),
                salt,
                Pbkdf2Iterations,
                HashAlgorithmName.SHA256,
                expectedHash.Length);

            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }
        catch
        {
            return false;
        }
    }

    public void Save(PlayerProfile profile)
    {
        profile.UpdateDateUtc = DateTime.UtcNow;
        string path = GetProfilePath(profile.AccountId);

        lock (_fileLock)
        {
            string tempPath = path + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(profile, JsonOptions));
            File.Move(tempPath, path, overwrite: true);
        }
    }

    public void ResetProfile(PlayerProfile profile)
    {
        profile.CompletedChallenges.Clear();
        profile.ChallengeConditions.Clear();
        profile.FreelancerXp.Clear();
        profile.CompletedMissionsAtDifficulty.Clear();
        profile.UiStates.Clear();
        profile.TutorialProgress = TutorialVersion.None;
        profile.InternalVersion = 1;
        InitializeDefaults(profile);
        Save(profile);
    }

    private PlayerProfile LoadOrInitialize(long accountId, string? userName, string? handle, string? languageCode)
    {
        string path = GetProfilePath(accountId);
        lock (_fileLock)
        {
            if (File.Exists(path))
            {
                try
                {
                    PlayerProfile? existing = JsonSerializer.Deserialize<PlayerProfile>(File.ReadAllText(path), JsonOptions);
                    if (existing is not null)
                    {
                        if (!string.IsNullOrWhiteSpace(handle))
                        {
                            existing.Handle = handle;
                        }
                        if (!string.IsNullOrWhiteSpace(userName))
                        {
                            existing.UserName = userName;
                        }
                        EnsureAllCharactersPresent(existing);
                        return existing;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ProfileStore] Kon profiel {accountId} niet lezen ({ex.Message}); maak nieuw profiel aan.");
                }
            }
        }

        string safeUser = string.IsNullOrWhiteSpace(userName) ? $"player{accountId % 10000}" : userName;
        string safeHandle = string.IsNullOrWhiteSpace(handle) ? $"{safeUser}#{accountId % 900 + 100}" : handle;

        var profile = new PlayerProfile
        {
            AccountId = accountId,
            UserName = safeUser,
            Handle = safeHandle,
            LanguageCode = string.IsNullOrWhiteSpace(languageCode) ? "en" : languageCode,
            CreateDateUtc = DateTime.UtcNow,
            UpdateDateUtc = DateTime.UtcNow,
            InternalVersion = 1
        };

        InitializeDefaults(profile);
        Save(profile);
        return profile;
    }

    private void InitializeDefaults(PlayerProfile profile)
    {
        profile.Currencies[CurrencyType.ISO] = new CurrencyBalanceModel
        {
            Type = CurrencyType.ISO,
            Amount = _config.DefaultISO
        };
        profile.Currencies[CurrencyType.FreelancerCurrency] = new CurrencyBalanceModel
        {
            Type = CurrencyType.FreelancerCurrency,
            Amount = _config.DefaultFreelancerCurrency
        };
        profile.Currencies[CurrencyType.UnlockFreelancerToken] = new CurrencyBalanceModel
        {
            Type = CurrencyType.UnlockFreelancerToken,
            Amount = _config.DefaultUnlockTokens
        };
        profile.Currencies[CurrencyType.ModToken] = new CurrencyBalanceModel
        {
            Type = CurrencyType.ModToken,
            Amount = 50
        };

        EnsureAllCharactersPresent(profile);
    }

    private void EnsureAllCharactersPresent(PlayerProfile profile)
    {
        foreach (CharacterType ch in PlayableCharacters.AllPlayable)
        {
            if (!profile.Characters.ContainsKey(ch))
            {
                bool defaultUnlock = _config.UnlockAllFreelancersByDefault || ch is CharacterType.Scoundrel or CharacterType.SpaceMarine or CharacterType.DigitalSorceress or CharacterType.BazookaGirl;
                profile.Characters[ch] = new CharacterProgressModel
                {
                    CharacterType = ch,
                    Unlocked = defaultUnlock
                };
            }
        }
    }

    private string GetProfilePath(long accountId) => Path.Combine(_profilesDir, $"{accountId}.json");
}
