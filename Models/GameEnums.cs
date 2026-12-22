namespace AtlasRoguesServer.Models;

public enum AuthType : short
{
    Unknown = 0,
    Ticket = 1,
    FakeTicket = 2,
    RequestTicket = 3
}

[Flags]
public enum ProcessType
{
    None = 0,
    DirectoryServer = 1,
    LobbyServer = 2,
    RelayServer = 8,
    MonitorServer = 0x10,
    LoadTestServer = 0x20,
    ReactorConsole = 0x400,
    AtlasRogues = 0x8000,
    AtlasReactorServer = 0x10000,
    AtlasRoguesDev = 0x20000,
    All = -1
}

public enum Region : short
{
    US = 0,
    EU = 1
}

public enum LobbyGameClientProxyStatus : short
{
    Unassigned = 0,
    Assigned = 1,
    Connected = 2,
    Disconnected = 3,
    Unloaded = 4
}

public enum ServerLockState : byte
{
    Unknown = 0,
    Unlocked = 1,
    Locked = 2,
    AutoLocked = 3
}

public enum ClientAccessLevel : short
{
    Unknown = 0,
    None = 1,
    Locked = 10,
    Queued = 11,
    Free = 20,
    Full = 22,
    VIP = 25,
    Agent = 30,
    Admin = 40
}

public enum EnvironmentType : byte
{
    Development = 0,
    Internal = 1,
    External = 2
}

public enum GameType : short
{
    None = -1,
    Custom = 0,
    Practice = 1,
    Tutorial = 2,
    Coop = 3,
    PvP = 4,
    Solo = 5,
    Duel = 6,
    PvE = 7,
    LoadTestPvP = 8,
    QuickPlay = 9,
    LoadTestSolo = 10,
    Ranked = 11,
    NewPlayerPvP = 12,
    LoadTestRanked = 13,
    NewPlayerSolo = 14,
    Casual = 15
}

public enum TutorialVersion : byte
{
    None = 0,
    Prologue1 = 1,
    NewPlayerSolo = 2,
    CargoShip_Tutorial1 = 3,
    Latest = CargoShip_Tutorial1
}

public enum CurrencyType
{
    ISO = 0,
    ModToken = 1,
    Credits = 2,
    GGPack = 3,
    Dust = 4,
    Experience = 5,
    RAFPoints = 6,
    RankedCurrency = 7,
    FreelancerCurrency = 8,
    UnlockFreelancerToken = 9,
    NONE = 1000
}

public enum UIStateIdentifier
{
    HasResetMods = 0,
    TutorialOverview = 1,
    TutorialPhases = 2,
    TutorialMovement = 3,
    TutorialCatalysts = 4,
    TutorialCooldowns = 5,
    TutorialPowerups = 6,
    TutorialCover = 7,
    TutorialFoW = 8,
    TutorialRespawn = 9,
    NONE = 10000
}

public enum CharacterType : short
{
    None = 0,
    BattleMonk = 1,
    BazookaGirl = 2,
    DigitalSorceress = 3,
    Gremlins = 4,
    NanoSmith = 5,
    RageBeast = 6,
    RobotAnimal = 7,
    Scoundrel = 8,
    Sniper = 9,
    SpaceMarine = 10,
    Spark = 11,
    TeleportingNinja = 12,
    Thief = 13,
    Tracker = 14,
    Trickster = 15,
    PunchingDummy = 16,
    Rampart = 17,
    Claymore = 18,
    Blaster = 19,
    FishMan = 20,
    Exo = 21,
    Soldier = 22,
    Martyr = 23,
    Sensei = 24,
    PendingWillFill = 25,
    Manta = 26,
    Valkyrie = 27,
    Archer = 28,
    TestFreelancer1 = 29,
    TestFreelancer2 = 30,
    Samurai = 31,
    Gryd = 32,
    Cleric = 33,
    Neko = 34,
    Scamp = 35,
    FemaleWillFill = 36,
    Last = 37
}

public enum CardType : short
{
    None = -1,
    NoOverride = 0
}

public enum UnlockProgressionCharacterResult : byte
{
    Success = 0,
    AlreadyUnlocked = 1,
    Failure = 2
}

public enum GameStatus : short
{
    None = 0,
    Assembling = 1,
    FreelancerSelecting = 2,
    LoadoutSelecting = 3,
    Launching = 4,
    Launched = 5,
    Connecting = 6,
    Connected = 7,
    Authenticated = 8,
    Loading = 9,
    Loaded = 10,
    Started = 11,
    Stopped = 12
}

public enum GameResult : short
{
    NoResult = 0,
    TieGame = 1,
    TeamAWon = 2,
    TeamBWon = 3,
    Requeued = 4,
    OwnerLeft = 5,
    ServerCrashed = 6,
    ClientKicked = 7,
    ClientLeft = 8,
    ClientShutDown = 9,
    EmptyPlayers = 10
}

public enum ReadyState : sbyte
{
    Unknown = 0,
    Accepted = 1,
    Declined = 2,
    Ready = 3
}

public enum Team : sbyte
{
    Invalid = -1,
    TeamA = 0,
    TeamB = 1,
    Objects = 2,
    Spectator = 3
}

public enum BotDifficulty : sbyte
{
    Tutorial = -1,
    Stupid = 0,
    Easy = 1,
    Medium = 2,
    Hard = 3,
    Expert = 4
}

public enum PlayerGameAccountType : sbyte
{
    Human = 0,
    LoadTest = 1,
    None = 2
}

public enum PlayerGameConnectionType : sbyte
{
    UNet = 0,
    RawSocket = 1,
    None = 2
}

[Flags]
public enum PlayerGameOptionFlag : sbyte
{
    None = 0,
    ReplaceHumanWithBot = 1
}

public enum FreelancerResolutionPhaseSubType : byte
{
    UNDEFINED = 0,
    DUPLICATE_FREELANCER = 1,
    WAITING_FOR_ALL_PLAYERS = 2,
    PICK_FREELANCER = 3
}

public static class PlayableCharacters
{
    public static readonly CharacterType[] AllPlayable =
    [
        CharacterType.BattleMonk,
        CharacterType.BazookaGirl,
        CharacterType.DigitalSorceress,
        CharacterType.Gremlins,
        CharacterType.NanoSmith,
        CharacterType.RageBeast,
        CharacterType.RobotAnimal,
        CharacterType.Scoundrel,
        CharacterType.Sniper,
        CharacterType.SpaceMarine,
        CharacterType.Spark,
        CharacterType.TeleportingNinja,
        CharacterType.Thief,
        CharacterType.Tracker,
        CharacterType.Trickster,
        CharacterType.Rampart,
        CharacterType.Claymore,
        CharacterType.Blaster,
        CharacterType.FishMan,
        CharacterType.Exo,
        CharacterType.Soldier,
        CharacterType.Martyr,
        CharacterType.Sensei,
        CharacterType.Manta,
        CharacterType.Valkyrie,
        CharacterType.Archer,
        CharacterType.Samurai,
        CharacterType.Gryd,
        CharacterType.Cleric,
        CharacterType.Neko,
        CharacterType.Scamp
    ];
}
