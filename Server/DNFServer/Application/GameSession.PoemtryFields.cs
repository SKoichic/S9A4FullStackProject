using System;
using System.Collections.Generic;

namespace FreshRoot;

// poemtry 29 个三类模块迁移所需的 GameSession 内存态字段（不持久化，不改变既有字段语义）。
// 逐字段取自 poemtry GameSession.cs，字段名与类型保持一致。
public sealed partial class GameSession
{
    internal (int Character, string Stamp)? TowerPage;
    internal bool StellaEncounter;
    internal int StellaOwner;
    internal int StellaShow = -1;
    internal int StellaViewer;
    internal uint StellaDungeon;
    internal DateTimeOffset StellaRun;
    internal bool ChallengeVisitor;
    internal int TrialCharacter;
    internal Guid TrialAdmission;
    public bool ProductionFatiguePaid;
    public readonly HashSet<(SiroccoRun Run, uint Id)> TrialFacts = new();
    public bool LayerBossConfirmed;
    public bool LayerSceneConfirmed;
    public long MineLoginMs;
    internal AdventureRun? AdventureBattle;
    public bool Blade21Settled;
    internal SiroccoDraw? RaidDraw;
    internal string? RaidFinalKey;
    internal uint RaidFinalGold;
    internal (uint Item, uint Count)[] RaidFinalItems = [];
    public SeasonRun Season;
    public List<(uint Item, uint Count)> GrowthClearRewards;
    internal long NextRuneChange;
    public (int Character, DateTimeOffset Until, byte[] Presets)? DestinyEntry;
    public long JewelExpUntil;
    internal readonly System.Threading.SemaphoreSlim RaidMarkLock = new(1, 1);
    internal readonly Dictionary<int, uint> RaidMarks = new();
    public uint RaidClockDue;
    public byte RaidClockPhase;
    public AntonState RaidClockState;
    public readonly SettlementExperience KillSummary = new();
    internal StoryPartyRun? StoryParty;
    // poemtry 新版活动特权（2484）面板状态；S9A4 既有 PrivilegeView 是节日特权元组，不能混用。
    internal PrivilegePass? PrivilegePassView;
    // poemtry 权益契约相关会话态：达人契约到期后的技能刷新时点、本次副本局是否已用 HP/MP 恢复服务。
    internal long SkillMasterRefreshAt;
    public DateTimeOffset? HpMpRecoveryUsedRun;
    internal byte[]? LastAccountMaterial44;
}
