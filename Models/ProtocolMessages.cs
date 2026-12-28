using AtlasRoguesServer.Network;

namespace AtlasRoguesServer.Models;

public sealed class LobbySessionInfoDto
{
    public long AccountId { get; set; }
    public string? UserName { get; set; }
    public string? BuildVersion { get; set; }
    public string? ProtocolVersion { get; set; }
    public long SessionToken { get; set; }
    public long ReconnectSessionToken { get; set; }
    public string? ProcessCode { get; set; }
    public ProcessType ProcessType { get; set; } = ProcessType.AtlasRogues;
    public string? ConnectionAddress { get; set; }
    public string? ExternalConnectionAddress { get; set; }
    public string? Handle { get; set; }
    public bool IsBinary { get; set; } = true;
    public string? FakeEntitlements { get; set; }
    public Region Region { get; set; } = Region.US;
    public string? LanguageCode { get; set; } = "en";

    public static LobbySessionInfoDto Read(MirrorBinaryReader r) => new()
    {
        AccountId = r.ReadInt64(),
        UserName = r.ReadString(),
        BuildVersion = r.ReadString(),
        ProtocolVersion = r.ReadString(),
        SessionToken = r.ReadInt64(),
        ReconnectSessionToken = r.ReadInt64(),
        ProcessCode = r.ReadString(),
        ProcessType = (ProcessType)r.ReadInt16(),
        ConnectionAddress = r.ReadString(),
        ExternalConnectionAddress = r.ReadString(),
        Handle = r.ReadString(),
        IsBinary = r.ReadBoolean(),
        FakeEntitlements = r.ReadString(),
        Region = (Region)r.ReadInt16(),
        LanguageCode = r.ReadString()
    };

    public void Write(MirrorBinaryWriter w)
    {
        w.Write(AccountId);
        w.Write(UserName);
        w.Write(BuildVersion);
        w.Write(ProtocolVersion);
        w.Write(SessionToken);
        w.Write(ReconnectSessionToken);
        w.Write(ProcessCode);
        w.Write((short)ProcessType);
        w.Write(ConnectionAddress);
        w.Write(ExternalConnectionAddress);
        w.Write(Handle);
        w.Write(IsBinary);
        w.Write(FakeEntitlements);
        w.Write((short)Region);
        w.Write(LanguageCode);
    }
}

public sealed class AuthInfoDto
{
    public AuthType Type { get; set; } = AuthType.FakeTicket;
    public long AccountId { get; set; }
    public string? UserName { get; set; }
    public string? Password { get; set; }
    public string? Handle { get; set; }
    public string? TicketData { get; set; }
    public string? AccountStatus { get; set; } = "ACTIVE";
    public string? AccountCurrency { get; set; } = "USD";
    public long SteamId { get; set; }

    public static AuthInfoDto Read(MirrorBinaryReader r) => new()
    {
        Type = (AuthType)r.ReadInt16(),
        AccountId = r.ReadInt64(),
        UserName = r.ReadString(),
        Password = r.ReadString(),
        Handle = r.ReadString(),
        TicketData = r.ReadString(),
        AccountStatus = r.ReadString(),
        AccountCurrency = r.ReadString(),
        SteamId = r.ReadInt64()
    };

    public void Write(MirrorBinaryWriter w)
    {
        w.Write((short)Type);
        w.Write(AccountId);
        w.Write(UserName);
        w.Write(Password);
        w.Write(Handle);
        w.Write(TicketData);
        w.Write(AccountStatus);
        w.Write(AccountCurrency);
        w.Write(SteamId);
    }
}

public sealed class LobbyGameClientProxyInfoDto
{
    public long AccountId { get; set; }
    public long SessionToken { get; set; }
    public long AssignmentTime { get; set; }
    public string? Handle { get; set; }
    public LobbyGameClientProxyStatus Status { get; set; } = LobbyGameClientProxyStatus.Assigned;

    public void Write(MirrorBinaryWriter w)
    {
        w.Write(AccountId);
        w.Write(SessionToken);
        w.Write(AssignmentTime);
        w.Write(Handle);
        w.Write((short)Status);
    }

    public static LobbyGameClientProxyInfoDto Read(MirrorBinaryReader r) => new()
    {
        AccountId = r.ReadInt64(),
        SessionToken = r.ReadInt64(),
        AssignmentTime = r.ReadInt64(),
        Handle = r.ReadString(),
        Status = (LobbyGameClientProxyStatus)r.ReadInt16()
    };
}

/// <summary>
/// Byte-exact wire writers matching the Atlas Rogues client's Deserialize() implementations.
/// </summary>
public static class ProtocolWriters
{
    public static void WriteAllianceResponseHeader(MirrorBinaryWriter w, bool success, string? errorMessage = null)
    {
        w.Write(success);
        w.Write(errorMessage ?? string.Empty);
    }

    public static void WriteAssignGameClientResponse(
        MirrorBinaryWriter w,
        bool success,
        string? errorMessage,
        LobbyGameClientProxyInfoDto? proxyInfo,
        string lobbyAddress,
        short lobbyPort)
    {
        WriteAllianceResponseHeader(w, success, errorMessage);
        w.WriteNullable(proxyInfo, static (writer, info) => info.Write(writer));
        w.Write(lobbyAddress);
        w.Write(lobbyPort);
    }

    public static void WriteLobbyGameplayOverrides(MirrorBinaryWriter w)
    {
        // 5 empty override dictionaries: CharacterConfigOverrides, CharacterConfigs, CardConfigOverrides,
        // CharacterAbilityConfigOverrides, CharacterSkinConfigOverrides.
        // Client's GameManager.SetGameplayOverrides() fills base CharacterConfigs from GameWideData.Get().
        w.Write(0);
        w.Write(0);
        w.Write(0);
        w.Write(0);
        w.Write(0);

        // 3 empty disabled lists: DisabledMaps, DisabledMissions, DisabledGameTypes
        w.Write(0);
        w.Write(0);
        w.Write(0);

        // Feature toggles (exact order from LobbyGameplayOverrides.Deserialize)
        w.Write(true);  // EnableMods
        w.Write(true);  // EnableCards
        w.Write(true);  // EnableTaunts
        w.Write(true);  // EnableQuests
        w.Write(false); // EnableHiddenCharacters
        w.Write(true);  // EnableAllMods
        w.Write(true);  // EnableAllGear
        w.Write(false); // EnableAllAbilityVfxSwaps
        w.Write(true);  // EnableShop
        w.Write(true);  // EnableConversations
        w.Write(false); // EnableClientPerformanceCollecting
        w.Write(false); // EnableSteamAchievements

        // Event bonuses
        w.Write(0); // EventFreePlayerXPBonusPercent
        w.Write(0); // EventPaidPlayerXPBonusPercent
        w.Write(0); // EventISOBonusPercent
        w.Write(0); // EventGGBoostBonusPercent
        w.Write(0); // EventTrustInfluenceBonusPercent
        w.Write(0); // EventFreelancerCurrencyPerMatchBonusPercent

        w.Write(DateTime.MinValue.Ticks); // EventBonusStartDate
        w.Write(DateTime.MaxValue.Ticks); // EventBonusEndDate
        w.Write(false);                   // DisableControlPadInput
        w.Write(string.Empty);            // RequiredEventBonusEntitlement
    }

    public static void WriteLobbyStatusNotificationBody(MirrorBinaryWriter w, bool includeGameplayOverrides = true)
    {
        DateTime utcNow = DateTime.UtcNow;
        DateTime pacificNow = utcNow.AddHours(-8);

        w.Write(false); // LocalizedFailure == null
        w.Write(true);  // AllowRelogin
        w.Write((byte)ServerLockState.Unlocked);
        w.Write(false); // ConnectionQueueInfo == null
        w.Write((short)ClientAccessLevel.Admin);
        w.Write(true);  // HasPurchasedGame
        w.Write(3);     // HighestPurchasedGamePack

        if (includeGameplayOverrides)
        {
            w.Write(true);
            WriteLobbyGameplayOverrides(w);
        }
        else
        {
            w.Write(false);
        }

        w.Write(utcNow.Ticks);
        w.Write(pacificNow.Ticks);
        w.Write(TimeSpan.Zero.Ticks);
        w.Write(TimeSpan.FromMinutes(3).Ticks);
    }

    public static void WriteRegisterGameClientResponse(
        MirrorBinaryWriter w,
        LobbySessionInfoDto? sessionInfo,
        AuthInfoDto? authInfo,
        string devServerUrl = "",
        short devServerPort = 0,
        bool success = true,
        string errorMessage = "")
    {
        WriteAllianceResponseHeader(w, success: success, errorMessage: errorMessage);
        w.WriteNullable(sessionInfo, static (writer, s) => s.Write(writer));
        w.WriteNullable(authInfo, static (writer, a) => a.Write(writer));

        // Nested LobbyStatusNotification
        w.Write(success);
        if (success)
        {
            WriteLobbyStatusNotificationBody(w, includeGameplayOverrides: true);
        }

        w.Write(devServerUrl);  // DevServerConnectionUrl -> triggers client's built-in ServerGameManager!
        w.Write(devServerPort); // DevServerConnectionPort
        if (success)
        {
            w.Write(false);     // LocalizedFailure == null
        }
        else
        {
            // Non-null LocalizedFailure ensures ClientGameManager.HandleConnectedToLobbyServer enters its failure path cleanly.
            w.Write(true);
            w.Write("FailedToConnectToLobbyServer");
            w.Write("Frontend");
            w.Write(0);         // ArgumentsAsBinaryData count = 0
        }
    }

    public static void WriteCurrencyWallet(MirrorBinaryWriter w, PlayerProfile profile)
    {
        w.Write(profile.Currencies.Count);
        foreach (CurrencyBalanceModel bal in profile.Currencies.Values)
        {
            w.Write((int)bal.Type);
            w.Write(bal.Amount);
            w.Write(bal.TotalSpent);
        }
    }

    public static void WritePersistedAccountData(MirrorBinaryWriter w, PlayerProfile profile)
    {
        w.Write(profile.AccountId);
        w.Write(profile.UserName);
        w.Write(profile.Handle);
        w.Write(0UL); // SchemaVersion.IntValue
        w.Write(profile.CreateDateUtc.Ticks);
        w.Write(profile.UpdateDateUtc.Ticks);

        // --- AccountComponent.Deserialize ---
        w.Write((short)profile.LastCharacter);
        w.Write(0); // TitleLevels count
        w.Write(0); // UnlockedTitleIDs count
        w.Write(0); // UnlockedEmojiIDs count
        w.Write(0); // UnlockedOverconIDs count

        w.Write(profile.CompletedMissionsAtDifficulty.Count);
        foreach (var kv in profile.CompletedMissionsAtDifficulty)
        {
            w.Write(kv.Key);
            w.Write(kv.Value);
        }

        w.Write(0); // UnlockedBannerIDs count
        w.Write(0); // UnlockedRibbonIDs count
        w.Write(profile.SelectedTitleId);
        w.Write(profile.SelectedForegroundBannerId);
        w.Write(profile.SelectedBackgroundBannerId);
        w.Write(profile.SelectedRibbonId);
        w.Write(0); // AppliedEntitlements count
        w.Write(2); // NumGlobalCharacterLoadouts

        w.Write(profile.UiStates.Count);
        foreach (var kv in profile.UiStates)
        {
            w.Write((int)kv.Key);
            w.Write(kv.Value);
        }

        w.Write(profile.DisplayDevTag);
        w.Write(0); // FreeRotationCharacters count
        w.Write(DateTime.UtcNow.AddDays(7).Ticks); // FreeRotationNextUpdateDate

        w.Write(profile.KeyCodeMapping.Count);
        foreach (var kv in profile.KeyCodeMapping)
        {
            w.Write(kv.Key);
            w.Write(kv.Value.Primary);
            w.Write(kv.Value.ModifierKey1);
            w.Write(kv.Value.AdditionalModifierKey1);
            w.Write(kv.Value.Secondary);
            w.Write(kv.Value.ModifierKey2);
            w.Write(kv.Value.AdditionalModifierKey2);
        }

        w.Write(string.Empty); // RAFReferralCode
        w.Write(profile.LastMission);
        w.Write(profile.LastDifficulty);
        w.Write(profile.InternalVersion); // >= 1 prevents client ResetAllProgress()

        // --- AdminComponent.Deserialize (empty!) ---

        // --- BankComponent.Deserialize ---
        w.Write(true); // CurrentAmounts != null
        WriteCurrencyWallet(w, profile);

        // --- ExperienceComponent.Deserialize ---
        WriteExperienceComponent(w, profile);

        // --- InventoryComponent.Deserialize ---
        w.Write(0); // Consumables
        w.Write(0); // Karmas
        w.Write(0); // Loots

        // --- QuestComponent.Deserialize ---
        w.Write(0); // Progress
        w.Write(DateTime.MinValue.Ticks); // StartOfMostRecentDailyPick
        w.Write(DateTime.MinValue.Ticks); // StartOfMostRecentDailyList
        w.Write(0); // OfferedDailies
        w.Write(0); // QuestMetaDatas

        // --- SocialComponent.Deserialize ---
        w.Write(0); // FriendInfo
        w.Write(0); // ReportedPermanentPoints
        w.Write(0); // ReportedTemporaryPoints
        w.Write(DateTime.MinValue.Ticks); // TimeOfDecay
        w.Write(0); // GrantedRAFRewards

        // --- EscalationComponent.Deserialize ---
        w.Write(0); // escalationScheduleIndex
        w.Write(0); // escalationEvents
        w.Write(0); // infiltration
    }

    private static void WriteExperienceComponent(MirrorBinaryWriter w, PlayerProfile profile)
    {
        w.Write(profile.Level);
        w.Write(profile.XpProgressThroughLevel);
        w.Write(0); // EnteredTutorial
        w.Write((byte)profile.TutorialProgress);
        w.Write(profile.Matches);
        w.Write(profile.Wins);
        w.Write(profile.Kills);
        w.Write(0); // LossStreak
        w.Write(DateTime.MinValue.Ticks); // LastWin
        w.Write(0); // MatchesPerGameType
        w.Write(0); // WinsPerGameType

        w.Write(profile.CompletedChallenges.Count);
        foreach (var kv in profile.CompletedChallenges)
        {
            w.Write(kv.Key);
            w.Write(kv.Value.Complete);
        }

        w.Write(profile.ChallengeConditions.Count);
        foreach (var kv in profile.ChallengeConditions)
        {
            w.Write(kv.Key);
            w.Write(kv.Value.Complete);
            w.Write(kv.Value.Value);
        }

        w.Write(profile.FreelancerXp.Count);
        foreach (var kv in profile.FreelancerXp)
        {
            w.Write((int)kv.Key);
            w.Write(kv.Value);
        }
    }

    private static void WriteCharacterExperienceComponent(MirrorBinaryWriter w, CharacterProgressModel ch)
    {
        w.Write(ch.Level);
        w.Write(ch.XpProgressThroughLevel);
        w.Write(0); // EnteredTutorial
        w.Write((byte)TutorialVersion.None);
        w.Write(0); // Matches
        w.Write(0); // Wins
        w.Write(0); // Kills
        w.Write(0); // LossStreak
        w.Write(DateTime.MinValue.Ticks);
        w.Write(0); // MatchesPerGameType
        w.Write(0); // WinsPerGameType
        w.Write(0); // ChallengeData
        w.Write(0); // ChallengeConditionData
        w.Write(0); // FreelancerXP
    }

    public static void WritePersistedCharacterData(MirrorBinaryWriter w, CharacterProgressModel ch, DateTime timestampUtc)
    {
        w.Write(0UL); // SchemaVersion
        w.Write(timestampUtc.Ticks); // CreateDate
        w.Write(timestampUtc.Ticks); // UpdateDate
        w.Write((short)ch.CharacterType);

        // --- CharacterComponent.Deserialize ---
        w.Write(ch.Unlocked);

        // LastSkin (CharacterVisualInfo)
        w.Write(ch.SkinIndex);
        w.Write(ch.PatternIndex);
        w.Write(ch.ColorIndex);

        // LastCards (CharacterCardInfo: 3x short)
        w.Write((short)CardType.NoOverride);
        w.Write((short)CardType.NoOverride);
        w.Write((short)CardType.NoOverride);

        // LastGear (CharacterGearInfo: 5x int)
        for (int i = 0; i < 5; i++)
        {
            w.Write(i < ch.Gears.Length ? ch.Gears[i] : -1);
        }

        // LastAbilityVfxSwaps (5x short)
        for (int i = 0; i < 5; i++)
        {
            w.Write((short)0);
        }

        w.Write(0);  // CharacterLoadouts count
        w.Write(-1); // LastSelectedLoadout
        w.Write(0);  // NumCharacterLoadouts

        // Default skin 0 -> pattern 0 -> color 0 unlocked
        w.Write(1);    // Skins count
        w.Write(true); // Skin[0].Unlocked
        w.Write(1);    // Patterns count
        w.Write(true); // Pattern[0].Unlocked
        w.Write(1);    // Colors count
        w.Write(true); // Color[0].Unlocked

        w.Write(0); // Taunts
        w.Write(0); // Mods
        w.Write(0); // AbilityVfxSwaps

        // Gears[5]
        for (int i = 0; i < 5; i++)
        {
            w.Write(i < ch.Gears.Length ? ch.Gears[i] : -1);
        }

        w.Write(0);  // UnlockedTalentTrees
        w.Write(-1); // SelectedTalentTree
        w.Write(0);  // Talents
        w.Write(0);  // ResetSelectionVersion

        // --- ExperienceComponent ---
        WriteCharacterExperienceComponent(w, ch);
    }

    public static void WriteLobbyServerReadyNotification(MirrorBinaryWriter w, PlayerProfile profile)
    {
        WriteAllianceResponseHeader(w, success: true, errorMessage: string.Empty);

        // AccountData (nullable)
        w.Write(true);
        WritePersistedAccountData(w, profile);

        // Status (nullable LobbyStatusNotification)
        w.Write(true);
        WriteLobbyStatusNotificationBody(w, includeGameplayOverrides: true);

        // CharacterDataList
        w.Write(profile.Characters.Count);
        foreach (CharacterProgressModel ch in profile.Characters.Values)
        {
            WritePersistedCharacterData(w, ch, profile.UpdateDateUtc);
        }

        // GroupInfo (nullable LobbyPlayerGroupInfo)
        w.Write(true);
        w.Write(false); // InAGroup
        w.Write(true);  // IsLeader
        w.Write((short)GameType.Solo);
        w.Write(profile.Handle);
        w.Write(0);     // Members count

        // FriendStatus (nullable FriendStatusNotification)
        w.Write(true);
        w.Write(true);  // FriendList != null
        w.Write(0);     // Friends count
        w.Write(false); // IsDelta
        w.Write(false); // IsError

        w.Write(string.Empty);                // CommerceURL
        w.Write((byte)EnvironmentType.Development); // EnvironmentType
    }

    public static void WriteQuestOfferNotification(MirrorBinaryWriter w)
    {
        w.Write(false); // OfferDailyQuest
        w.Write(0);     // DailyQuestIds
        w.Write(0);     // RejectedQuestCount
    }

    public static void WriteLobbyMissionList(MirrorBinaryWriter w, IReadOnlyCollection<MissionDataDto> missions, int difficulty = 0)
    {
        w.Write(missions.Count);
        foreach (MissionDataDto m in missions)
        {
            w.Write(true); // MissionData != null
            MissionDataDto copy = m.Clone();
            copy.Difficulty = difficulty;
            copy.Write(w);
        }
    }

    public static void WriteGameAssignmentNotification(
        MirrorBinaryWriter w,
        LobbyGameInfoDto? gameInfo,
        LobbyPlayerInfoDto? playerInfo,
        GameResult gameResult = GameResult.NoResult,
        bool reconnection = false)
    {
        w.WriteNullable(gameInfo, static (wr, g) => g.Write(wr));
        if (gameInfo is not null)
        {
            w.Write(true);
            WriteLobbyGameplayOverrides(w);
        }
        else
        {
            w.Write(false);
        }
        w.WriteNullable(playerInfo, static (wr, p) => p.Write(wr));
        w.Write((short)gameResult);
        w.Write(reconnection);
    }

    public static void WriteGameInfoNotification(
        MirrorBinaryWriter w,
        LobbyGameInfoDto gameInfo,
        LobbyTeamInfoDto teamInfo,
        LobbyPlayerInfoDto playerInfo)
    {
        w.WriteNullable(gameInfo, static (wr, g) => g.Write(wr));
        w.WriteNullable(teamInfo, static (wr, t) => t.Write(wr));
        w.WriteNullable(playerInfo, static (wr, p) => p.Write(wr));
    }

    public static void WriteGameStatusNotification(MirrorBinaryWriter w, string processCode, GameStatus status)
    {
        w.Write(processCode);
        w.Write((byte)status);
    }

    public static void WriteMatchResultsNotification(
        MirrorBinaryWriter w,
        PlayerProfile profile,
        int missionId,
        GameResult result,
        int isoReward = 250,
        int baseXp = 100,
        int winXp = 150)
    {
        bool won = result == GameResult.TeamAWon;

        // CurrencyRewards list
        w.Write(1); // count = 1
        w.Write(true); // CurrencyReward != null
        w.Write((short)CurrencyType.ISO);
        w.Write(isoReward);          // BaseGained
        w.Write(0);                  // EventGained
        w.Write(won ? 100 : 0);      // WinGained
        w.Write(0);                  // QuestGained
        w.Write(0);                  // GGGained
        w.Write(0);                  // LevelUpGained

        w.Write(baseXp);                      // BaseXpGained
        w.Write(won ? winXp : 0);             // WinXpGained
        w.Write(0);                           // GGXpGained
        w.Write(0);                           // ConsumableXpGained
        w.Write(0);                           // PlayWithFriendXpGained
        w.Write(0);                           // QuestXpGained
        w.Write(0);                           // EventBonusXpGained
        w.Write(0);                           // FirstWinXpGained
        w.Write(0);                           // QueueTimeXpGained
        w.Write(0);                           // FreelancerOwnedXPGained
        w.Write(profile.Level);               // AccountLevelAtStart
        w.Write(1);                           // CharacterLevelAtStart
        w.Write(profile.XpProgressThroughLevel); // AccountXpAtStart
        w.Write(0);                           // CharacterXpAtStart

        w.Write(0);                           // BadgeAndParticipantsInfo count
        w.Write(false);                       // FirstWinOccured
        w.Write(0f);                          // TotalBadgePoints
        w.Write(missionId);                   // MissionId
        w.Write((int)result);                 // MissionResult (Int32!)
    }

    public static void WriteLaunchGameRequest(
        MirrorBinaryWriter w,
        LobbyGameInfoDto gameInfo,
        LobbyTeamInfoDto teamInfo,
        Dictionary<int, LobbySessionInfoDto> sessionInfoByPlayerId)
    {
        w.WriteNullable(gameInfo, static (wr, g) => g.Write(wr));
        w.Write(true); // LobbyServerTeamInfo != null
        teamInfo.WriteAsServerTeamInfo(w);

        w.Write(sessionInfoByPlayerId.Count);
        foreach (var kv in sessionInfoByPlayerId)
        {
            w.Write(kv.Key);
            kv.Value.Write(w);
        }

        w.Write(true); // GameplayOverrides != null
        WriteLobbyGameplayOverrides(w);
    }
}
