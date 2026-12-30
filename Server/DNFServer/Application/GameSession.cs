using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace FreshRoot;

public sealed partial class GameSession
{
    internal SoloPerks Perks = SoloPerks.Legacy;
    internal uint PcRoomBuff;
	public uint SirocoChainQuest;
	public SirocoQuestChain.Layout ActiveDungeonRoute;
	// True only while the server fans a leader-validated C45 out to this
	// member (or a member follows the leader); per-member room gates that
	// the leader already satisfied must not strand this member behind.
	internal bool PartyMoveFanout;
	// Ordinary-party door readiness: this member reached a door and sent
	// C45 for it; the request is held (no ack) until every living member in
	// the room is ready at the same door, then all cross together.
	internal (uint Party, uint Dungeon, uint From, byte Tx, byte Ty, long At, string Remote, byte[] Body)? PartyDoorReady;
	// True only while the leader's settlement return pulls the whole
	// cleared party to town: those members must not auto-leave one by
	// one (the party stays together for the next run). An individual
	// return while teammates are still in the dungeon does auto-leave.
	internal bool SuppressPartyAutoLeave;
    internal TimeRiftVisit RiftVisit;
    internal SoulTournament SoulTournament;
    internal int AishaHintCharacter;
    internal uint LessonMeetHintQuest;
    internal int AnnouncementShownCharacter;
    internal int LoginBroadcastCharacter;
    internal WatcherDungeons.Run WatcherRun;
    internal Sanctuary.Run SanctuaryRun;
    internal DarkDimensionCN.Run DarkRun;
    internal (int Owner,uint Dungeon,long Entry)? WeddingEntry;
    internal WeddingFlight WeddingRun;
    // C1452 can trigger C7 followed by C4 on the same channel. Keep IDs, never wire indices.
    internal (int Captain,int Partner,byte Realm)? EmpireArenaTeam;
    internal EmpireArenaRun? EmpireReady, EmpireFight;
    internal AbaddonCN.Run Abaddon;
    internal GraveTowerCN.Run Grave;
    internal GriefTowerCN.Run Grief;
    internal SoulRushCN.Run SoulRush;
    internal BloodAltar Altar;
    internal (uint Mission,bool Hidden)? AssaultPick;
    internal DazzlementCN.Run Dazzle;
    internal DazzlementCN.Page? DazzlePage;
    internal LostLandCN.Run Land;
    internal GoldenDreamCN.Run GoldenDream;
    internal AeternaCN.Run Expedition;
    internal AeternaCN.View ExpeditionView;
    internal readonly List<(byte Type,int Id)> RecentSkins=new();
    internal (int Character,int Slot,int Fingerprint,long At)? LastExpeditionSpeech;
    internal NeoDimensionCN.Run Neo;
    internal Guid RevelationEntry;
    internal long BastetToken;
    internal Guid EkernEntry;
    internal Guid ElfDefensePlay;
    internal Guid ElfDefenseNotice;
    internal OperationHope.Run Hope;
	public string? Account;
    internal string? NativeOptionsAccount;

	public string? Mac;

	public bool IsLoopback;
    internal SoloLogin.Client? LoginClient;
    internal long? LoginListDue;
    internal bool LoginRejected;

	public string? AdventureGroup;
    internal (string Account, string Name)? PendingAdventureName;
    internal AdventureProgress Adventure;
    internal int AdventureOwner;
    internal int AdventureDay;
    internal bool CapsuleFullNotified;
    internal long AradRefreshAt;
    internal byte AradRegion;
    internal string? LastChallengeState;
    internal ChallengeView[]? ChallengeRows;
    internal int FeaturedChallenge;
    internal GatheringRun? Gathering;
    internal EliteParty? LoadedEliteParty;
    internal int EliteOwner;
#if CN100_SHORTCUTS
    internal CompanionDeparture? CompanionTrip;
    internal CompanionDeployment? CompanionVisit;
    internal CompanionFormation? CompanionGroup;
    internal ushort CompanionRosterNumber;
#endif
    // GameServer.Relay 的无条件会话代次计数，不依赖内辅开关。
    internal int RelayVisit;
    internal bool ChallengeAwardPending;
    internal int ChallengeMasteryLevel;
    internal ulong LastMasteryExperience;
    // Client duel win-point wallet as last synced via NOTI37 gain
    // deltas; null value = not synced yet this session/character.
    internal int DuelWinPointSyncedCharacter;
    internal int? DuelWinPointSyncedValue;

	public int Peer;

	public int GamePort;
    public bool RaidWaiting;

	public bool Authed;

	public int TicketProjectionCharacter;

    public byte[]? LastOculusCounts;
    public bool ChannelReconnect;

    public bool ChannelEntryAreaPending;
    public bool InLoginRoom;
    internal long SeriaDoorSentUntil;
    internal uint SeriaEntryTown;
    internal uint SeriaWarpTown;
    internal (int Character,uint Dungeon,DateTimeOffset Entered)? AwakeningTitleReport;
    internal (int Character,uint Serial)? PetRenameTarget;
    // poemtry 新功能模块（史诗操作去重、冒险团/故事对象、技能切换等）所需的会话状态。
    internal ushort? EpicSequence = null;
    internal long EpicFrame = 0;
    internal readonly Queue<(int Character,ushort Op,ushort Sequence,long Frame)> EpicRequests = new();
    public readonly Dictionary<(uint Map, uint Object), int> StoryObjectReports = new();
    public bool SkillSwitchPushed;
    public long ConquestWake;
    public int AdventureRegionDay;
    public int GroundDropCounter;
    public int PrionBuffShown = -1;
    internal SoulTournament Tournament { get => SoulTournament; set => SoulTournament = value; }
    internal bool AdventureRosterSent;

    public bool EntryQuestSyncPending;
    public bool DuelReadySent;
    // 自动加点 C483(action=1) 成功后待 C29 批量加点提交的风云儿任务与期限。
    internal uint PendingAutoAddQuest;
    internal long PendingAutoAddUntil;
    internal ushort DuelPracticeRoom;
    // 决斗房模式6练习/10AI决斗与难度1普通2冒险3勇士, 及AI决斗回合进度。
    internal byte DuelRoomMode;
    internal byte DuelRoomDifficulty;
    // 上一场决斗房号, 新房随机分配时避开, 避免AI对手种子连续重复。
    internal ushort DuelLastRoomId;
    internal int DuelArcadeWins;
    internal int DuelArcadeTotal;
    internal int DuelArcadeRound;
    internal bool DuelArcadeCleared;
    // 世界树任务已接但人在活动城镇外时，每会话只自动传送一次，避免出村后被拉回。
    internal bool WorldTreeQuestTeleported;

    public byte[]? AuctionSearchRequest;
    public ushort AuctionSearchOpcode=186;

    public string? RemoteAddress;

	public List<CharRow> Roster = new List<CharRow>();

	public CharRow? Selected;
    internal int AssaultPotionClears;
    internal long JoannPotion;
    internal int JoannPotionClears;
    internal long JoannReadyAt;
    internal long AssaultPotionReadyAt;
    internal long PortableAmplifyReadyAt;
    internal (int Character,byte List,ushort Slot,uint Item,ushort Material,long Until) LastRemodel;
    internal (int Character,byte List,ushort Slot,uint Item,long Until) LastLightRoll;
    internal readonly Dictionary<int,long> PotionReadyAt = new();
	// 永恒大陆喇叭（op17）节流：下次可发言的 TickCount64。
	internal long NextHorn;

	public string Phase = "CharacterList";
	// Explicit MySQL session snapshot published only after op4 commits; clearing
	// it returns the connection to CharacterList without touching local-file state.
	internal FreshRoot.MySqlSessionSnapshot? MySqlSession;
	internal int MySqlSelectedCharacterId;
	internal int MySqlLastMoveTick;
	// 副本日志内存缓冲（Boss结算/回城/断线/上限才落档）。
	internal FileLog.DungeonLogBuffer? DungeonLog;
	internal bool DungeonLogSettlementFlushed;
    // N2 mode1 重建角色会清掉客户端 Buff 强化登记，置位后于本次请求尾部恢复。
    internal bool SwitchRestorePending;
    internal bool ItemLockRestorePending;
    // 已检查过契约的存档列；存档列一换（获得道具、换角、收信）就再检查一次。
    internal CharRow ContractsCheckedRow;

	public uint Town = 38u;

	public uint Area;
    internal (int Owner,uint Quest,uint Town,uint Area,long Tick)? PendingStoryWalk;
    internal (int Owner,byte Profession,uint Town,uint Area,uint Price)? ExpertStall;

	public int X = 1677;

	public int Y = 222;

	public byte Dir = 5;

	// DIAG fix-exit-return: town position before entering the dungeon, so
	// op42 returns the player to the pre-entry spot (defaults = old hardcoded
	// Elvenguard point, used only if op16 never saved a position).
	public uint PreDungeonTown = 38u;

	public uint PreDungeonArea = 2u;

	public int PreDungeonX = 131;

	public int PreDungeonY = 249;

	public byte PreDungeonDir = 5;

	// DIAG fix-boss-clear: noti 31 already sent for this dungeon run.
	internal RaidTitleProgress RaidTitles;
	public bool SettlementStarted = false;

	public bool SettlementPublished = false;
    public uint EntryPetSerial;
    internal bool MaterialRunPaid;
    public int PetFatiguePaid;
	public SettlementCardRound? CardRound;
	public int FreeCardIndex=-1, PaidCardIndex=-1;
	public bool CardScrollReady;

	// DIAG ticket507-awaken: UTC time of the last successful ticket use
	// (awakening tickets, 1000ms cooldown per S100 UseCompletionTicket).
	public DateTimeOffset LastTicketUse;
	public DateTimeOffset LastAirshipUse;
	public int AirshipUser;
	public DateTimeOffset AutoCardDue; public bool CardLayoutReady;
	// 祭坛/悲叹专用结算页播完后服务器主动回城（100客户端不回C72菜单，
	// 11:41日志208/209/37全送仍暗屏靠ESC C42退出）。Run以物件身分守卫，
	// 玩家先手动回城/再挑战换了run就不触发。
	public DateTimeOffset SettlementAutoReturnDue; public object? SettlementAutoReturnRun;
	public bool FreeCardClaimed;
	public bool PaidCardRevealed;

	// DIAG fix-settle31: UTC time the current dungeon run started (stamped
	// in op16). op46 uses it for the PLAY_RESULT clear time (elapsed ms).
	public DateTimeOffset DungeonEnteredAt;
    internal ushort? EpicMachineSeq;
    internal long EpicMachineFrame;
    internal readonly Queue<(int Char,ushort Op,ushort Seq,long Frame,byte[] Data)> EpicMachineOpens=new();
    internal (int Character,uint Dungeon,DateTimeOffset Entered) CombatTitleRun;
    internal readonly HashSet<(ushort Quest,ushort Sequence)> CombatTitleReports=new();
    internal ushort TrialSequence;
    internal DateTimeOffset PaidRevivalEntry;
    internal DateTimeOffset SpecialRewardEntry;
    internal byte[] LastActivityDisplay=Array.Empty<byte>();
    internal GameServer.FestivalSample? FestivalSample;
    internal (int Character,int Week,long Revision)? WeeklyView;
    internal (int Character,long Day,long Revision)? BattlePassView;
    internal GameServer.Ring? ElfRing;
    internal string? ElfRingAccount;
    internal TownBeast? Beast;
    internal GameServer.JarView? JarsShown;
    internal GameServer.JourneyView? JourneyShown;
    internal GameServer.KnightTrip? KnightTrip;
    internal long DanjinTownSpeedUntil;
    internal string? PrivilegeAccount;
    internal DateTimeOffset PrivilegeFrom, PrivilegeTo;
    internal (int Character,int Day,bool Enabled,DateTimeOffset Start)? PrivilegeView;
    internal long PrivilegeTravelReady;
    internal DateTimeOffset TracePrivilege;
    internal long PrivilegeBuffEntry;

	// DIAG fix-exit-avatar2: op2 sent on op42 exit is discarded by the client
	// mid-transition (fashion stays missing in town). Re-send it on the
	// client's first op31 after entering town, when the client is fully in
	// town and consumes the refresh.
	public bool NeedTownAvatarResend = false;

	public uint DungeonId;
    internal (int Character,uint Dungeon,long Tick,byte[] Body)? PreviousEventSkill;
    internal (int Character,uint Dungeon,uint Room,long At,int Count)? PaidSkillCubes;

    internal GrowthDungeons.Run? GrowthRun;
    internal LevelAcceleration.Run? AccelerationRun;
    internal ElfForest.Run ForestRun;
    internal (string Account,int Character,int Day)? ForestSpiceChecked;

	public byte DungeonDifficulty;

	public bool OculusMovieDone; public int OculusNotifyState=-1; public (uint Item,uint Count)[] OculusRewards=Array.Empty<(uint,uint)>();
	public (uint Item,uint Count)[] EvildomRewards=[];
	public (uint Item,uint Count)[] ExileRewards=Array.Empty<(uint,uint)>(); public (uint Item,uint Count)[] ExileTalismanRewards=Array.Empty<(uint,uint)>();
	public (uint Item,uint Count)[] BlackCrowRewards=Array.Empty<(uint,uint)>();
	internal (CharRow Row, CharStore.PurgatoryTarget Target, byte Rolled)? PendingChangeAbility;
	public (uint Item,uint Count)[] SiroccoRewards=Array.Empty<(uint,uint)>();
	public (uint Item,uint Count)[] OzmaRewards=Array.Empty<(uint,uint)>();
	public (uint Item,uint Count)[] PreyRewards=Array.Empty<(uint,uint)>();
	public CosmoFiendWarRun CosmoFiend; public (uint Item,uint Count)[] CosmoFiendRewards=Array.Empty<(uint,uint)>();
	public int MiangPlacedSlot = -1;
    internal int MiangPlacedOwner;
    internal JadeItem MiangPreview;
	public int MiangFundingPrice = 0;
	public MiangRunState? MiangRun;
	public DateTimeOffset OculusGridReplayDue; public uint OculusGridReplayMap;
	public bool SpecialPeerActorsInitialized;
    public HashSet<int> ThroneVisibleActors = new();
	public uint SpecialPeerReadyMap, SpecialPeerPublishedMap; public bool PlayerDead; public Dictionary<uint,DungeonGroundDrop> GroundDrops=new(); public bool AutoPickupBusy; public HashSet<string> AutoPickupPrompted=new(); public uint CardEquipment; public bool WisdomLootGranted; public DungeonRewards.WisdomPlan? WisdomRewardPlan; public bool WisdomPillarInitialized; public List<(long Item,long Count)>? WisdomLootPlan; public uint WisdomBossMap; public uint MapId;

	public int Kills;

	public int Room;

	public int Op43Count;

	public HashSet<uint> PickedDrops = new HashSet<uint>();

	public HashSet<uint> RoomKills = new HashSet<uint>();

    // Only a completed load (C37) establishes a room that the client can reuse.
    internal readonly Dictionary<(byte X, byte Y), uint> LoadedRooms = new();
    internal (byte X, byte Y, uint Map)? PendingRoom;
    internal RoomLoadTiming? RoomLoad;

	// DIAG fix-cleared-room: actor IDs killed per MapId in this dungeon run.
	// A room re-entered after all its monsters died stays empty.
	public Dictionary<uint, HashSet<uint>> KilledByMap = new Dictionary<uint, HashSet<uint>>();

    // A quest object uses its PVF code. Several copies can share one map.
    internal readonly Dictionary<(uint Map, uint Code), int> DestroyedQuestObjects = new();
    // Native special-passive-object material reports already consumed in
    // this run, keyed by the client report stamp (C39 +39). A replayed
    // report must not consume another placement or roll again.
    internal readonly HashSet<(uint Map, uint Code, ushort Stamp)> PowerObjectStamps = new();
    // C16 classic-hell option (Field7=1) on the current entry request.
    internal bool ClassicHellRequested;
    internal QuestObjects.EarlyReport PendingStoryObject;
    internal uint StoryCinematicQuest;

	public bool Op31Sent;

	public uint PartyId;
    public ushort SpecialPartyMode;
    public int SpecialRunMembers; public uint SpecialRunPartyId; public byte SpecialRunKind; public EvildomRun Evildom; public OculusRun Oculus;
	public OzmaRun? Ozma;
	public PreyRun? Prey;
	public AntonRaid? Anton;
	public Guid AntonVisitToken;
	public ExileRun? Exile;
	public BlackCrowRun? BlackCrow;
	public SiroccoChallengeRun? SiroccoChallenge;
	public SiroccoRun? Sirocco;

    public readonly ConcurrentDictionary<int,byte> KnownTownActors = new();

	public Stream? Stream;

    internal long LastPassBonusAt;

	public readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);

	public PartyUdp.UdpEndpoint? UdpEndpoint;

	public byte? LastUdpHostSlot;

	public List<uint> AcceptedQuests = new List<uint>();

	public bool BackpackInitSent;

    public bool TownAvatarRefreshPending;

    // 回城自动处理装备的防重复触发戳（同角色 1.5 秒内只跑一次）。
    public int LastTownCleanupChar;
    public long LastTownCleanupTick;

	internal readonly Dictionary<ushort, int> InteractionTraceCounts = new();

	internal ushort? GoodsSequence;
	internal (int Owner, byte[] Body)? PendingCashOrder;
	internal long GoodsFrame;
	internal bool FatigueNoticeSent;
	internal bool PendingEpicWishes;
	internal GuildDungeonVisit GuildVisit;
	internal volatile bool Closing;
	internal bool ExitHandled;
	internal bool RosterReleased { get; set; }
	internal bool RaidMapOpen;
	internal int AccelerationHintLevel;
	internal (int Owner,int Stage)? AccelerationTrip;
	internal (uint Id, DateTimeOffset Start, bool Active, bool Locked) OzmaZoneView;
	internal (uint Id, DateTimeOffset Start, bool Active, bool Locked) OzmaSanityZoneView;
	internal byte[] RaidBoardView;
	internal uint RaidBoardDue;
	internal bool RaidBoardStopped;
	internal readonly Queue<(int Owner, ushort Op, ushort Seq, long Frame, byte[] Data)> GoodsReceipts = new();
	public ushort Seq;

    // ==== S9A4 (1.2) 独有字段，对齐迁移时保留 ====
    public NativeDisassemblyShop? DisassemblyShop;
    public NativeDisassemblyShop? VisitingMachine;
    public string? CrystalCycleScene;
    public DateTimeOffset CrystalCycleStartedAt;
    public Dictionary<byte, long>? PremiumDeadlines;
    internal uint ProfileMasteryLevel;
    internal long SeriaOverlapUntil;
    internal long SeriaWarpUntil;
    internal (int Character, byte Grow, byte Style, string Phase, int Mode)? PendingSkillWindow;
    internal (int Character, ushort Quest, long Until) VideoCall;
    public int BeastCharacter;
    public int BeastSet;
    public byte BeastAction;
    public byte ActiveAvatarType = byte.MaxValue;
    public HashSet<uint> ListedTownParties = new();
    public readonly HashSet<uint> LoadedStoryRooms = new();
    public readonly HashSet<uint> FatigueRooms = new();
    public string? ClientGuildName;
    public string? ClientGuildIntro;
    public string? ClientGuildWitness;
    public bool ClientGuildCertified;
    public int GuildInviteGuild;
    public int GuildInviteFrom;
    public long GuildInviteExpires;
    public (int Char, uint Quest, bool Combo)? PracticeRound;
    public int PracticeAuto;
    internal CancellationToken RelayReadStop { get; init; }
}
