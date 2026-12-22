namespace AtlasRoguesServer.Models;

public sealed class ChallengeEntry
{
    public bool Complete { get; set; }
    public double Value { get; set; }
}

public sealed class KeyCodeDataModel
{
    public int Primary { get; set; }
    public int ModifierKey1 { get; set; }
    public int AdditionalModifierKey1 { get; set; }
    public int Secondary { get; set; }
    public int ModifierKey2 { get; set; }
    public int AdditionalModifierKey2 { get; set; }
}

public sealed class CurrencyBalanceModel
{
    public CurrencyType Type { get; set; }
    public int Amount { get; set; }
    public int TotalSpent { get; set; }
}

public sealed class CharacterProgressModel
{
    public CharacterType CharacterType { get; set; }
    public bool Unlocked { get; set; } = true;
    public int SkinIndex { get; set; }
    public int PatternIndex { get; set; }
    public int ColorIndex { get; set; }
    public int Level { get; set; } = 1;
    public int XpProgressThroughLevel { get; set; }
    public int[] Gears { get; set; } = [-1, -1, -1, -1, -1];
}

public sealed class PlayerProfile
{
    public long AccountId { get; set; }
    public string UserName { get; set; } = "localplayer";
    public string Handle { get; set; } = "LocalPlayer#100";
    public string? PasswordSalt { get; set; }
    public string? PasswordHash { get; set; }
    public DateTime CreateDateUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdateDateUtc { get; set; } = DateTime.UtcNow;

    public int InternalVersion { get; set; } = 1;
    public CharacterType LastCharacter { get; set; } = CharacterType.Scoundrel;
    public int SelectedTitleId { get; set; } = -1;
    public int SelectedForegroundBannerId { get; set; } = -1;
    public int SelectedBackgroundBannerId { get; set; } = -1;
    public int SelectedRibbonId { get; set; } = -1;
    public bool DisplayDevTag { get; set; }
    public int LastMission { get; set; }
    public short LastDifficulty { get; set; }
    public string LanguageCode { get; set; } = "en";

    public int Level { get; set; } = 1;
    public int XpProgressThroughLevel { get; set; }
    public TutorialVersion TutorialProgress { get; set; } = TutorialVersion.None;
    public int Matches { get; set; }
    public int Wins { get; set; }
    public int Kills { get; set; }

    public Dictionary<CurrencyType, CurrencyBalanceModel> Currencies { get; set; } = new();
    public Dictionary<CharacterType, CharacterProgressModel> Characters { get; set; } = new();
    public Dictionary<uint, ChallengeEntry> CompletedChallenges { get; set; } = new();
    public Dictionary<uint, ChallengeEntry> ChallengeConditions { get; set; } = new();
    public Dictionary<CharacterType, double> FreelancerXp { get; set; } = new();
    public Dictionary<UIStateIdentifier, int> UiStates { get; set; } = new();
    public Dictionary<int, KeyCodeDataModel> KeyCodeMapping { get; set; } = new();
    public Dictionary<int, int> CompletedMissionsAtDifficulty { get; set; } = new();
    public Dictionary<uint, int> Consumables { get; set; } = new();

    public int ChangeCurrency(CurrencyType type, int delta)
    {
        if (!Currencies.TryGetValue(type, out CurrencyBalanceModel? balance))
        {
            balance = new CurrencyBalanceModel { Type = type, Amount = 0, TotalSpent = 0 };
            Currencies[type] = balance;
        }

        int updated = Math.Max(0, balance.Amount + delta);
        if (delta < 0)
        {
            balance.TotalSpent += -delta;
        }
        balance.Amount = updated;
        UpdateDateUtc = DateTime.UtcNow;
        return balance.Amount;
    }

    public void ResetCurrency(CurrencyType type)
    {
        if (Currencies.TryGetValue(type, out CurrencyBalanceModel? balance))
        {
            balance.Amount = 0;
        }
        else
        {
            Currencies[type] = new CurrencyBalanceModel { Type = type, Amount = 0, TotalSpent = 0 };
        }
        UpdateDateUtc = DateTime.UtcNow;
    }
}
