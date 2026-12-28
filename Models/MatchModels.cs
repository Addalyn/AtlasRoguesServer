using AtlasRoguesServer.Network;

namespace AtlasRoguesServer.Models;

public sealed class MissionTagDto
{
    public string Tag { get; set; } = string.Empty;
    public int TagSet { get; set; }
    public int Weight { get; set; } = -1;

    public MissionTagDto Clone() => new() { Tag = Tag, TagSet = TagSet, Weight = Weight };
}

public sealed class MissionPrerequisiteDto
{
    public int MissionCompleted { get; set; } = -1;
    public int RequiredAccountLevel { get; set; }
    public List<int> AvailableAtDifficulties { get; set; } = new();
    public string? RequiredEntitlement { get; set; }

    public void Write(MirrorBinaryWriter w)
    {
        w.Write(MissionCompleted);
        w.Write(RequiredAccountLevel);
        w.Write((byte)AvailableAtDifficulties.Count);
        foreach (int d in AvailableAtDifficulties)
        {
            w.Write((short)d);
        }
        w.Write(RequiredEntitlement);
    }

    public static MissionPrerequisiteDto Read(MirrorBinaryReader r)
    {
        var dto = new MissionPrerequisiteDto
        {
            MissionCompleted = r.ReadInt32(),
            RequiredAccountLevel = r.ReadInt32()
        };
        int count = r.ReadByte();
        for (int i = 0; i < count; i++)
        {
            dto.AvailableAtDifficulties.Add(r.ReadInt16());
        }
        dto.RequiredEntitlement = r.ReadString();
        return dto;
    }
}

public sealed class MissionDataDto
{
    public int MissionId { get; set; }
    public string RoomName { get; set; } = string.Empty;
    public string Encounter { get; set; } = string.Empty;
    public string CoverLayout { get; set; } = string.Empty;
    public string Map { get; set; } = string.Empty;
    public string LocalizedName { get; set; } = string.Empty;
    public string[] DynamicMissionTags { get; set; } = Array.Empty<string>();
    public List<MissionTagDto> MissionTags { get; set; } = new();
    public ulong ActiveMissionTagsMask { get; set; }
    public int PlayerCount { get; set; } = 4;
    public int[] MissionTagRandomCount { get; set; } = Array.Empty<int>();
    public int ItemLevel { get; set; } = 1;
    public List<MissionPrerequisiteDto> Prereqs { get; set; } = new();
    public int Difficulty { get; set; }
    public int RandomSeed { get; set; }

    public MissionDataDto Clone() => new()
    {
        MissionId = MissionId,
        RoomName = RoomName,
        Encounter = Encounter,
        CoverLayout = CoverLayout,
        Map = Map,
        LocalizedName = LocalizedName,
        DynamicMissionTags = DynamicMissionTags.ToArray(),
        MissionTags = MissionTags.Select(t => t.Clone()).ToList(),
        ActiveMissionTagsMask = ActiveMissionTagsMask,
        PlayerCount = PlayerCount,
        MissionTagRandomCount = MissionTagRandomCount.ToArray(),
        ItemLevel = ItemLevel,
        Prereqs = Prereqs.ToList(),
        Difficulty = Difficulty,
        RandomSeed = RandomSeed
    };

    public void AddActiveMissionTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        int idx = MissionTags.FindIndex(t => t.Tag.Equals(tag, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
        {
            MissionTags.Add(new MissionTagDto { Tag = tag, TagSet = 0, Weight = -1 });
            idx = MissionTags.Count - 1;
        }
        if (idx < 64) ActiveMissionTagsMask |= 1UL << idx;
    }

    public void RemoveActiveMissionTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        int idx = MissionTags.FindIndex(t => t.Tag.Equals(tag, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0 && idx < 64)
        {
            ActiveMissionTagsMask &= ~(1UL << idx);
        }
    }

    public void ReplaceMissionTag(string oldTag, string newTag)
    {
        int idx = MissionTags.FindIndex(t => t.Tag.Equals(oldTag, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            MissionTags[idx].Tag = newTag;
        }
        else
        {
            AddActiveMissionTag(newTag);
        }
    }

    public void Write(MirrorBinaryWriter w)
    {
        w.Write(MissionId);
        w.Write(RoomName);
        w.Write(Encounter);
        w.Write(CoverLayout);
        w.Write(Map);
        w.Write(LocalizedName);
        w.Write(DynamicMissionTags.Length);
        foreach (string s in DynamicMissionTags) w.Write(s);
        w.Write(MissionTags.Count);
        foreach (MissionTagDto t in MissionTags)
        {
            w.Write(t.Tag);
            w.Write((byte)t.TagSet);
            w.Write(t.Weight);
        }
        w.Write(ActiveMissionTagsMask);
        w.Write((byte)PlayerCount);
        w.Write((byte)MissionTagRandomCount.Length);
        foreach (int c in MissionTagRandomCount) w.Write((byte)c);
        w.Write(ItemLevel);
        w.Write((byte)Prereqs.Count);
        foreach (MissionPrerequisiteDto p in Prereqs)
        {
            w.Write(true);
            p.Write(w);
        }
        w.Write(false); // NpcStatsGear == null
        w.Write((short)Difficulty);
        w.Write(RandomSeed);
    }

    public static MissionDataDto Read(MirrorBinaryReader r)
    {
        var dto = new MissionDataDto
        {
            MissionId = r.ReadInt32(),
            RoomName = r.ReadString() ?? string.Empty,
            Encounter = r.ReadString() ?? string.Empty,
            CoverLayout = r.ReadString() ?? string.Empty,
            Map = r.ReadString() ?? string.Empty,
            LocalizedName = r.ReadString() ?? string.Empty
        };

        int dynLen = r.ReadInt32();
        dto.DynamicMissionTags = new string[dynLen];
        for (int i = 0; i < dynLen; i++) dto.DynamicMissionTags[i] = r.ReadString() ?? string.Empty;

        int tagCount = r.ReadInt32();
        for (int i = 0; i < tagCount; i++)
        {
            dto.MissionTags.Add(new MissionTagDto
            {
                Tag = r.ReadString() ?? string.Empty,
                TagSet = r.ReadByte(),
                Weight = r.ReadInt32()
            });
        }

        dto.ActiveMissionTagsMask = r.ReadUInt64();
        dto.PlayerCount = r.ReadByte();

        int rcLen = r.ReadByte();
        dto.MissionTagRandomCount = new int[rcLen];
        for (int i = 0; i < rcLen; i++) dto.MissionTagRandomCount[i] = r.ReadByte();

        dto.ItemLevel = r.ReadInt32();

        int prereqCount = r.ReadByte();
        for (int i = 0; i < prereqCount; i++)
        {
            MissionPrerequisiteDto? p = r.ReadNullable(MissionPrerequisiteDto.Read);
            if (p is not null) dto.Prereqs.Add(p);
        }

        // Skip NpcStatsGear if present (not expected from client, but handle safely)
        if (r.ReadBoolean())
        {
            throw new NotSupportedException("Non-null NpcStatsGear deserialization is not implemented.");
        }

        dto.Difficulty = r.ReadInt16();
        dto.RandomSeed = r.ReadInt32();
        return dto;
    }
}

public sealed class LobbyCharacterInfoDto
{
    public CharacterType CharacterType { get; set; } = CharacterType.Scoundrel;
    public int SkinIndex { get; set; }
    public int PatternIndex { get; set; }
    public int ColorIndex { get; set; }
    public CardType PrepCard { get; set; } = CardType.NoOverride;
    public CardType CombatCard { get; set; } = CardType.NoOverride;
    public CardType DashCard { get; set; } = CardType.NoOverride;
    public int[] Gears { get; set; } = [-1, -1, -1, -1, -1];
    public short[] VfxSwaps { get; set; } = [0, 0, 0, 0, 0];
    public List<bool> Taunts { get; set; } = new();
    public int CharacterMatches { get; set; }
    public int CharacterLevel { get; set; } = 1;
    public int SelectedTalentTree { get; set; } = -1;
    public List<int> Talents { get; set; } = new();

    public void Write(MirrorBinaryWriter w)
    {
        w.Write((short)CharacterType);
        w.Write(SkinIndex);
        w.Write(PatternIndex);
        w.Write(ColorIndex);
        w.Write((short)PrepCard);
        w.Write((short)CombatCard);
        w.Write((short)DashCard);
        for (int i = 0; i < 5; i++) w.Write(i < Gears.Length ? Gears[i] : -1);
        for (int i = 0; i < 5; i++) w.Write(i < VfxSwaps.Length ? VfxSwaps[i] : (short)0);
        w.Write(Taunts.Count);
        foreach (bool unlocked in Taunts) w.Write(unlocked);
        w.Write(0); // CharacterLoadouts count
        w.Write(CharacterMatches);
        w.Write(CharacterLevel);
        w.Write(SelectedTalentTree);
        w.Write(Talents.Count);
        foreach (int t in Talents) w.Write(t);
    }

    public static LobbyCharacterInfoDto Read(MirrorBinaryReader r)
    {
        var dto = new LobbyCharacterInfoDto
        {
            CharacterType = (CharacterType)r.ReadInt16(),
            SkinIndex = r.ReadInt32(),
            PatternIndex = r.ReadInt32(),
            ColorIndex = r.ReadInt32(),
            PrepCard = (CardType)r.ReadInt16(),
            CombatCard = (CardType)r.ReadInt16(),
            DashCard = (CardType)r.ReadInt16()
        };
        for (int i = 0; i < 5; i++) dto.Gears[i] = r.ReadInt32();
        for (int i = 0; i < 5; i++) dto.VfxSwaps[i] = r.ReadInt16();

        int tauntCount = r.ReadInt32();
        for (int i = 0; i < tauntCount; i++) dto.Taunts.Add(r.ReadBoolean());

        int loadoutCount = r.ReadInt32();
        for (int i = 0; i < loadoutCount; i++)
        {
            _ = r.ReadString(); // LoadoutName
            for (int g = 0; g < 5; g++) _ = r.ReadInt32();
            for (int v = 0; v < 5; v++) _ = r.ReadInt16();
        }

        dto.CharacterMatches = r.ReadInt32();
        dto.CharacterLevel = r.ReadInt32();
        dto.SelectedTalentTree = r.ReadInt32();

        int talentCount = r.ReadInt32();
        for (int i = 0; i < talentCount; i++) dto.Talents.Add(r.ReadInt32());
        return dto;
    }
}

public sealed class LobbyPlayerInfoDto
{
    public long AccountId { get; set; }
    public int PlayerId { get; set; }
    public int CustomGameVisualSlot { get; set; }
    public string Handle { get; set; } = string.Empty;
    public int TitleId { get; set; } = -1;
    public int TitleLevel { get; set; }
    public int BannerId { get; set; } = -1;
    public int EmblemId { get; set; } = -1;
    public int RibbonId { get; set; } = -1;
    public int Level { get; set; } = 1;
    public bool IsGameOwner { get; set; }
    public bool IsLoadTestBot { get; set; }
    public bool IsNpcBot { get; set; }
    public bool BotsMasqueradeAsHumans { get; set; }
    public bool ReplacedWithBots { get; set; }
    public BotDifficulty Difficulty { get; set; } = BotDifficulty.Hard;
    public bool BotCanTaunt { get; set; }
    public Team TeamId { get; set; } = Team.TeamA;
    public LobbyCharacterInfoDto CharacterInfo { get; set; } = new();
    public ReadyState ReadyState { get; set; } = ReadyState.Accepted;
    public int ControllingPlayerId { get; set; }
    public ClientAccessLevel EffectiveClientAccessLevel { get; set; } = ClientAccessLevel.Admin;

    public void Write(MirrorBinaryWriter w)
    {
        w.Write(AccountId);
        w.Write(PlayerId);
        w.Write(CustomGameVisualSlot);
        w.Write(Handle);
        w.Write(TitleId);
        w.Write(TitleLevel);
        w.Write(BannerId);
        w.Write(EmblemId);
        w.Write(RibbonId);
        w.Write(Level);
        w.Write(IsGameOwner);
        w.Write(IsLoadTestBot);
        w.Write(IsNpcBot);
        w.Write(BotsMasqueradeAsHumans);
        w.Write(ReplacedWithBots);
        w.Write((short)Difficulty);
        w.Write(BotCanTaunt);
        w.Write((sbyte)TeamId);
        w.WriteNullable(CharacterInfo, static (wr, c) => c.Write(wr));
        w.Write((sbyte)ReadyState);
        w.Write(ControllingPlayerId);
        w.Write((short)EffectiveClientAccessLevel);
    }

    public static LobbyPlayerInfoDto Read(MirrorBinaryReader r) => new()
    {
        AccountId = r.ReadInt64(),
        PlayerId = r.ReadInt32(),
        CustomGameVisualSlot = r.ReadInt32(),
        Handle = r.ReadString() ?? string.Empty,
        TitleId = r.ReadInt32(),
        TitleLevel = r.ReadInt32(),
        BannerId = r.ReadInt32(),
        EmblemId = r.ReadInt32(),
        RibbonId = r.ReadInt32(),
        Level = r.ReadInt32(),
        IsGameOwner = r.ReadBoolean(),
        IsLoadTestBot = r.ReadBoolean(),
        IsNpcBot = r.ReadBoolean(),
        BotsMasqueradeAsHumans = r.ReadBoolean(),
        ReplacedWithBots = r.ReadBoolean(),
        Difficulty = (BotDifficulty)r.ReadInt16(),
        BotCanTaunt = r.ReadBoolean(),
        TeamId = (Team)r.ReadSByte(),
        CharacterInfo = r.ReadNullable(LobbyCharacterInfoDto.Read) ?? new LobbyCharacterInfoDto(),
        ReadyState = (ReadyState)r.ReadSByte(),
        ControllingPlayerId = r.ReadInt32(),
        EffectiveClientAccessLevel = (ClientAccessLevel)r.ReadInt16()
    };

    public void WriteAsServerPlayerInfo(MirrorBinaryWriter w, IReadOnlyList<int> proxyPlayerIds)
    {
        // LobbyPlayerCommonInfo.Deserialize
        w.Write(AccountId);
        w.Write(PlayerId);
        w.Write(CustomGameVisualSlot);
        w.Write(Handle);
        w.Write(TitleId);
        w.Write(TitleLevel);
        w.Write(BannerId);
        w.Write(EmblemId);
        w.Write(RibbonId);
        w.Write(IsGameOwner);
        w.Write((sbyte)Difficulty);
        w.Write(BotCanTaunt);
        w.Write((sbyte)TeamId);
        w.WriteNullable(CharacterInfo, static (wr, c) => c.Write(wr));
        w.Write((sbyte)ReadyState);
        w.Write(ControllingPlayerId);

        PlayerGameAccountType acctType = IsNpcBot ? PlayerGameAccountType.None : PlayerGameAccountType.Human;
        PlayerGameConnectionType connType = (!IsNpcBot && ControllingPlayerId == 0)
            ? PlayerGameConnectionType.UNet
            : PlayerGameConnectionType.None;
        w.Write((sbyte)acctType);
        w.Write((sbyte)connType);
        w.Write((sbyte)PlayerGameOptionFlag.None);

        // LobbyServerPlayerInfo.Deserialize
        w.Write(Level); // AccountLevel
        w.Write(0);     // NumWins
        w.Write(0);     // AccMatchmakingCount
        w.Write(0);     // CharMatchmakingCount
        w.Write(proxyPlayerIds.Count);
        foreach (int pid in proxyPlayerIds) w.Write(pid);
        w.Write(0L);    // GroupIdAtStartOfMatch
        w.Write(1);     // GroupSizeAtStartOfMatch
        w.Write(IsGameOwner); // GroupLeader
        w.Write((short)EffectiveClientAccessLevel);
    }
}

public sealed class LobbyTeamInfoDto
{
    public List<LobbyPlayerInfoDto> TeamPlayerInfo { get; set; } = new();

    public void Write(MirrorBinaryWriter w)
    {
        w.Write(TeamPlayerInfo.Count);
        foreach (LobbyPlayerInfoDto p in TeamPlayerInfo)
        {
            p.Write(w);
        }
    }

    public static LobbyTeamInfoDto Read(MirrorBinaryReader r)
    {
        int count = r.ReadInt32();
        var dto = new LobbyTeamInfoDto();
        for (int i = 0; i < count; i++)
        {
            dto.TeamPlayerInfo.Add(LobbyPlayerInfoDto.Read(r));
        }
        return dto;
    }

    public void WriteAsServerTeamInfo(MirrorBinaryWriter w)
    {
        w.Write(TeamPlayerInfo.Count);
        foreach (LobbyPlayerInfoDto p in TeamPlayerInfo)
        {
            List<int> proxies = TeamPlayerInfo
                .Where(other => other.ControllingPlayerId == p.PlayerId)
                .Select(other => other.PlayerId)
                .ToList();
            p.WriteAsServerPlayerInfo(w, proxies);
        }
    }
}

public sealed class LobbyGameInfoDto
{
    public string MonitorServerProcessCode { get; set; } = "local-monitor";
    public string GameServerProcessCode { get; set; } = string.Empty;
    public string GameServerAddress { get; set; } = string.Empty;
    public string GameServerHost { get; set; } = "localhost";
    public long CreateTimestamp { get; set; } = DateTime.UtcNow.Ticks;
    public long UpdateTimestamp { get; set; } = DateTime.UtcNow.Ticks;
    public long SelectionStartTimestamp { get; set; }
    public long SelectionSubPhaseStartTimestamp { get; set; }
    public long LoadoutSelectionStartTimestamp { get; set; }
    public GameStatus GameStatus { get; set; } = GameStatus.Assembling;
    public GameResult GameResult { get; set; } = GameResult.NoResult;
    public FreelancerResolutionPhaseSubType SelectionSubPhase { get; set; } = FreelancerResolutionPhaseSubType.WAITING_FOR_ALL_PLAYERS;
    public TimeSpan AcceptTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan SelectTimeout { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan LoadoutSelectTimeout { get; set; } = TimeSpan.FromSeconds(20);
    public TimeSpan SelectSubPhaseFreelancerSelectTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan SelectSubPhaseTradeTimeout { get; set; } = TimeSpan.FromSeconds(15);
    public bool IsActive { get; set; } = true;
    public int ActivePlayers { get; set; } = 1;
    public int ActiveHumanPlayers { get; set; } = 1;
    public int AcceptedPlayers { get; set; } = 1;
    public BotDifficulty SelectedBotSkillTeamA { get; set; } = BotDifficulty.Hard;
    public BotDifficulty SelectedBotSkillTeamB { get; set; } = BotDifficulty.Hard;
    public MissionDataDto GameMission { get; set; } = new();

    public void Write(MirrorBinaryWriter w)
    {
        w.Write(MonitorServerProcessCode);
        w.Write(GameServerProcessCode);
        w.Write(GameServerAddress);
        w.Write(GameServerHost);
        w.Write(CreateTimestamp);
        w.Write(UpdateTimestamp);
        w.Write(SelectionStartTimestamp);
        w.Write(SelectionSubPhaseStartTimestamp);
        w.Write(LoadoutSelectionStartTimestamp);
        w.Write((short)GameStatus);
        w.Write((short)GameResult);
        w.Write((byte)SelectionSubPhase);
        w.Write(AcceptTimeout.Ticks);
        w.Write(SelectTimeout.Ticks);
        w.Write(LoadoutSelectTimeout.Ticks);
        w.Write(SelectSubPhaseFreelancerSelectTimeout.Ticks);
        w.Write(SelectSubPhaseTradeTimeout.Ticks);
        w.Write(IsActive);
        w.Write(ActivePlayers);
        w.Write(ActiveHumanPlayers);
        w.Write(AcceptedPlayers);
        w.Write((byte)SelectedBotSkillTeamA);
        w.Write((byte)SelectedBotSkillTeamB);
        w.Write(0); // ggPackUsedAccountIDs
        w.Write(0); // AccountIdToOverconIdToCount
        w.WriteNullable(GameMission, static (wr, m) => m.Write(wr));
    }

    public static LobbyGameInfoDto Read(MirrorBinaryReader r)
    {
        var dto = new LobbyGameInfoDto
        {
            MonitorServerProcessCode = r.ReadString() ?? string.Empty,
            GameServerProcessCode = r.ReadString() ?? string.Empty,
            GameServerAddress = r.ReadString() ?? string.Empty,
            GameServerHost = r.ReadString() ?? string.Empty,
            CreateTimestamp = r.ReadInt64(),
            UpdateTimestamp = r.ReadInt64(),
            SelectionStartTimestamp = r.ReadInt64(),
            SelectionSubPhaseStartTimestamp = r.ReadInt64(),
            LoadoutSelectionStartTimestamp = r.ReadInt64(),
            GameStatus = (GameStatus)r.ReadInt16(),
            GameResult = (GameResult)r.ReadInt16(),
            SelectionSubPhase = (FreelancerResolutionPhaseSubType)r.ReadByte(),
            AcceptTimeout = new TimeSpan(r.ReadInt64()),
            SelectTimeout = new TimeSpan(r.ReadInt64()),
            LoadoutSelectTimeout = new TimeSpan(r.ReadInt64()),
            SelectSubPhaseFreelancerSelectTimeout = new TimeSpan(r.ReadInt64()),
            SelectSubPhaseTradeTimeout = new TimeSpan(r.ReadInt64()),
            IsActive = r.ReadBoolean(),
            ActivePlayers = r.ReadInt32(),
            ActiveHumanPlayers = r.ReadInt32(),
            AcceptedPlayers = r.ReadInt32(),
            SelectedBotSkillTeamA = (BotDifficulty)r.ReadByte(),
            SelectedBotSkillTeamB = (BotDifficulty)r.ReadByte()
        };

        int ggCount = r.ReadInt32();
        for (int i = 0; i < ggCount; i++) { _ = r.ReadInt64(); _ = r.ReadInt32(); }

        int overconAccCount = r.ReadInt32();
        for (int i = 0; i < overconAccCount; i++)
        {
            _ = r.ReadInt64();
            int innerCount = r.ReadInt32();
            for (int j = 0; j < innerCount; j++) { _ = r.ReadInt32(); _ = r.ReadInt32(); }
        }

        dto.GameMission = r.ReadNullable(MissionDataDto.Read) ?? new MissionDataDto();
        return dto;
    }
}

public sealed class LobbyPlayerInfoUpdateDto
{
    public int PlayerId { get; set; }
    public CharacterType? CharacterType { get; set; }
    public ReadyState? ReadyState { get; set; }
    public string? ReadyGameProcessCode { get; set; }
    public int[]? Skin { get; set; }
    public short[]? Cards { get; set; }
    public int[]? Gears { get; set; }
    public short[]? VfxSwaps { get; set; }
    public int? LastSelectedLoadout { get; set; }
    public BotDifficulty? AllyDifficulty { get; set; }
    public BotDifficulty? EnemyDifficulty { get; set; }
    public int? SelectedTalentTree { get; set; }
    public int? TalentToAdd { get; set; }
    public int? TalentToRemove { get; set; }

    public static LobbyPlayerInfoUpdateDto Read(MirrorBinaryReader r)
    {
        var dto = new LobbyPlayerInfoUpdateDto
        {
            PlayerId = r.ReadInt32()
        };

        if (r.ReadBoolean()) dto.CharacterType = (CharacterType)r.ReadInt16();

        if (r.ReadBoolean()) // ContextualReadyState
        {
            dto.ReadyState = (ReadyState)r.ReadByte();
            dto.ReadyGameProcessCode = r.ReadString();
        }

        if (r.ReadBoolean()) // CharacterSkin
            dto.Skin = [r.ReadInt32(), r.ReadInt32(), r.ReadInt32()];

        if (r.ReadBoolean()) // CharacterCards
            dto.Cards = [r.ReadInt16(), r.ReadInt16(), r.ReadInt16()];

        if (r.ReadBoolean()) // CharacterGear
            dto.Gears = [r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32()];

        if (r.ReadBoolean()) // CharacterAbilityVfxSwaps
            dto.VfxSwaps = [r.ReadInt16(), r.ReadInt16(), r.ReadInt16(), r.ReadInt16(), r.ReadInt16()];

        if (r.ReadBoolean()) // CharacterLoadoutChanges
        {
            int count = r.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                _ = r.ReadString();
                for (int g = 0; g < 5; g++) _ = r.ReadInt32();
                for (int v = 0; v < 5; v++) _ = r.ReadInt16();
            }
        }

        if (r.ReadBoolean()) dto.LastSelectedLoadout = r.ReadInt32();
        if (r.ReadBoolean()) dto.AllyDifficulty = (BotDifficulty)r.ReadByte();
        if (r.ReadBoolean()) dto.EnemyDifficulty = (BotDifficulty)r.ReadByte();
        if (r.ReadBoolean()) dto.SelectedTalentTree = r.ReadInt32();
        if (r.ReadBoolean()) dto.TalentToAdd = r.ReadInt32();
        if (r.ReadBoolean()) dto.TalentToRemove = r.ReadInt32();
        return dto;
    }

    public void Write(MirrorBinaryWriter w)
    {
        w.Write(PlayerId);
        w.Write(CharacterType.HasValue);
        if (CharacterType.HasValue) w.Write((short)CharacterType.Value);

        w.Write(ReadyState.HasValue);
        if (ReadyState.HasValue)
        {
            w.Write((byte)ReadyState.Value);
            w.Write(ReadyGameProcessCode);
        }

        w.Write(Skin is not null);
        if (Skin is not null)
        {
            w.Write(Skin[0]);
            w.Write(Skin[1]);
            w.Write(Skin[2]);
        }

        w.Write(Cards is not null);
        if (Cards is not null)
        {
            w.Write(Cards[0]);
            w.Write(Cards[1]);
            w.Write(Cards[2]);
        }

        w.Write(Gears is not null);
        if (Gears is not null)
        {
            for (int i = 0; i < 5; i++) w.Write(Gears[i]);
        }

        w.Write(VfxSwaps is not null);
        if (VfxSwaps is not null)
        {
            for (int i = 0; i < 5; i++) w.Write(VfxSwaps[i]);
        }

        w.Write(false); // CharacterLoadoutChanges

        w.Write(LastSelectedLoadout.HasValue);
        if (LastSelectedLoadout.HasValue) w.Write(LastSelectedLoadout.Value);

        w.Write(AllyDifficulty.HasValue);
        if (AllyDifficulty.HasValue) w.Write((byte)AllyDifficulty.Value);

        w.Write(EnemyDifficulty.HasValue);
        if (EnemyDifficulty.HasValue) w.Write((byte)EnemyDifficulty.Value);

        w.Write(SelectedTalentTree.HasValue);
        if (SelectedTalentTree.HasValue) w.Write(SelectedTalentTree.Value);

        w.Write(TalentToAdd.HasValue);
        if (TalentToAdd.HasValue) w.Write(TalentToAdd.Value);

        w.Write(TalentToRemove.HasValue);
        if (TalentToRemove.HasValue) w.Write(TalentToRemove.Value);
    }
}

public sealed class ActiveMatchSession
{
    public object SyncRoot { get; } = new();
    public required string GameServerProcessCode { get; init; }
    public required ClientConnection OwnerConnection { get; init; }
    public required LobbySessionInfoDto OwnerSessionInfo { get; init; }
    public required LobbyGameInfoDto GameInfo { get; init; }
    public required LobbyTeamInfoDto TeamInfo { get; init; }
    public Dictionary<int, ClientConnection> ParticipantConnections { get; } = new();
    public Dictionary<long, LobbySessionInfoDto> SessionInfoByAccountId { get; } = new();
    public HashSet<long> SelfUpdatedAccountIds { get; } = new();
    public bool LaunchRequested { get; set; }
    public int NextPlayerId { get; set; } = 2;
}
