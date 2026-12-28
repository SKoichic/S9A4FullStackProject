using System;
using System.Collections.Generic;
using System.Linq;

namespace FreshRoot;

// 团队攻坚（RaidLink）兼容扩展。
// poemtry 的四个攻坚 run 类在同一对象上叠加了“共享攻坚（RaidLink）+ 阶段门/棺/真棺进度”模型；
// S9A4 已在各自 partial 中维护准入（Admission）、单人支援、引导流程与固定队规则。
// 这里只为新迁入的 poemtry 文件（GameServer.RaidLink / RaidSettlement / RaidClock /
// CharStore.RaidEntry 等）补齐它们引用的成员，并尽量复用 S9A4 既有的
// Cleared/Symbols/Phase/InBreak/Finished 状态；不覆盖 S9A4 既有的单人/引导判定。
public sealed partial class SiroccoRun
{
    internal readonly RaidLink Link = new();
    public const uint NormalGate = 100000231u, HardGate = 100000343u;
    // FirstGate 由 S9A4 GameServer.SoloSirocco.cs 按准入路径计算（NormalGate / HardGate）。
    public uint CoffinStart => FirstGate == HardGate ? 100000359u : 100000261u;
    // PVF FLOOR 是追击阶段内的导航层：0=未开门, 1/2/3=一阶段三层, 4/5/6=二阶段三层。
    public int Floor => Phase == 2
        ? !Enumerable.Range(0, 4).All(i => Cleared.Contains(CoffinStart + (uint)i)) ? 4
            : Cleared.Contains(CoffinStart + 6) && Cleared.Contains(CoffinStart + 7) ? 6 : 5
        : !GatesOpen ? 0
            : !Cleared.Contains(FirstGate + 7) ? 1
            : Cleared.Contains(FirstGate + 8) && Cleared.Contains(FirstGate + 9) ? 3 : 2;
    public bool GatesOpen => GateProgress == 4;
    public int GateProgress { get; private set; }
    public int ResetCount { get; private set; }
    private readonly byte[] gateOrder = [1, 2, 3, 4];
    public int GateRank(uint id) => IsTeamGate(id) ? gateOrder[id - GateBase(id)] : 0;
    public static uint GateBase(uint id) => id is >= 100000343 and <= 100000346 ? HardGate : NormalGate;
    // poemtry 的静态 IsGate 与 S9A4 既有实例方法 IsGate（单人门判定）同名，故另起 IsTeamGate。
    public static bool IsTeamGate(uint id) => id is >= 100000231 and <= 100000234 or >= 100000343 and <= 100000346;
    public static bool IsTeamMap(uint id) => id is >= 100000231 and <= 100000246 or >= 100000261 and <= 100000274
        or >= 100000343 and <= 100000372 or 100000550;
    public bool CorrectSet(uint id) => FirstGate == 0 || (FirstGate == HardGate) == (id is >= 100000343 and <= 100000372 or 100000550);
    public uint NextGate => FirstGate == 0 || GatesOpen ? 0 : FirstGate + (uint)Array.IndexOf(gateOrder, (byte)(GateProgress + 1));
    internal void ResetGates()
    {
        if (GatesOpen) return;
        GateProgress = 0;
        ResetCount++;
        for (uint i = 0; i < 4; i++) Symbols[203 + i] = 0;
    }
    // 团队门的顺序信号：只有按正确顺序上报当前门才会推进全局进度；出错时复位。
    internal bool Signal(uint id, DateTimeOffset now)
    {
        Tick(now);
        if (Finished || Failed || Phase != 1 || InBreak || GatesOpen || !IsTeamGate(id) || !CorrectSet(id)) return false;
        if (GateRank(id) <= GateProgress) return false;
        if (id != NextGate) { ResetGates(); return false; }
        Symbols[203 + id - FirstGate] = 1;
        GateProgress++;
        if (GatesOpen)
        {
            for (uint i = 0; i < 4; i++) Cleared.Add(FirstGate + i);
            CoinsUsed = 0;
        }
        return true;
    }
    public bool SquadMode;
    public uint TrialOffset => SquadMode ? 60u : 0u;
    public int TrialFloor { get; private set; }
    public bool TrialOpen(uint id)
    {
        if (Finished || Failed || Cleared.Contains(id)) return false;
        uint b = TrialOffset;
        if (Phase == 1)
            return TrialFloor switch
            {
                0 => id == 100000387u + b,
                1 => id >= 100000391u + b && id <= 100000394u + b,
                2 => id == 100000395u + b || id == 100000397u + b,
                3 => id == 100000399u + b || id == 100000401u + b,
                _ => false
            };
        if (Phase == 2)
            return TrialFloor switch
            {
                4 => id == 100000403u + b,
                5 => id == 100000407u + b || id == 100000409u + b,
                6 => id == 100000414u + b || id == 100000415u + b ||
                     (id == 100000416u + b && Cleared.Contains(100000414u + b)) ||
                     (id == 100000411u + b && Cleared.Contains(100000416u + b)),
                _ => false
            };
        return false;
    }
    internal void TrialAdvance(uint id, DateTimeOffset now)
    {
        uint b = TrialOffset;
        if (Phase == 1)
        {
            if (TrialFloor == 0 && id == 100000387u + b) TrialFloor = 1;
            else if (TrialFloor == 1 && id == 100000394u + b) TrialFloor = 2;
            else if (TrialFloor == 2 && id == 100000397u + b) TrialFloor = 3;
            else if (TrialFloor == 3 && id == 100000401u + b)
            {
                // 引导/小队模式无中场休整，一阶段终点 401/461 通关后直接进入二阶段。
                Phase = 2;
                TrialFloor = 4;
                PhaseStartedAt = now;
                ExpiresAt = now.AddSeconds(SiroccoDungeons.Phase2Seconds);
            }
        }
        else if (Phase == 2)
        {
            if (TrialFloor == 4 && id == 100000403u + b) TrialFloor = 5;
            else if (TrialFloor == 5 && id == 100000409u + b) TrialFloor = 6;
            else if (TrialFloor == 6 && id == 100000411u + b) Finished = true;
        }
    }
    // 团队翻牌资格：按角色累计的“本人通关过 >=2 张图”。S9A4 既有的 FlipEligible 属性
    // 仍表示单人/引导的 Cleared.Count>=2，故方法名改为 FlipEligibleFor。
    private readonly Dictionary<int, HashSet<uint>> personal = new();
    internal void Credit(int character, uint dungeon)
    {
        if (!personal.TryGetValue(character, out var maps)) personal[character] = maps = new();
        maps.Add(dungeon);
    }
    internal bool FlipEligibleFor(int character) => personal.TryGetValue(character, out var maps) && maps.Count >= 2;
    public const uint SkyCastle = 100000550;
    public int TrueCoffins => Enumerable.Range(8, 3).Count(i => Cleared.Contains(CoffinStart + (uint)i));
}

public sealed partial class PreyRun
{
    internal readonly RaidLink Link = new();
    public bool GuideMode;
    public static readonly uint[] Phase1Dungeons = { 4988u, 4989u, 4990u, 4991u, 4992u, 4993u, 4994u, 4995u, 4996u, 4997u, 4998u, 400000032u, 400000033u, 400000034u, 400000035u, 400000036u, 400000037u, 400000038u, 400000039u, 400000040u, 400000041u, 400000042u };
    public static readonly uint[] Phase2Dungeons = { 4999u, 5001u, 5002u, 5003u, 400000043u, 400000044u, 400000045u, 400000046u };
    public static readonly uint[] Phase2Gated = { 4999u, 5001u, 400000043u, 400000044u };
}

public sealed partial class CosmoFiendWarRun
{
    internal readonly RaidLink Link = new();
    public static readonly uint[] Bases = [291100361, 291100362, 291100363];
    public static readonly uint[] Worlds = [291100339, 291100364];
    public bool BasesOpen => Bases.All(Cleared.Contains);
}

public sealed partial class OzmaRun
{
    internal readonly RaidLink Link = new();
    public const long EntryCostItemGuide = 490021190L;
}

public static partial class SiroccoDungeons
{
    public const long EntryCostItemGuide = 10316916L; // 小型净化之圣物（引导/小队）
}

public sealed partial class SettlementCardRound
{
    internal static uint RollGold(int level) => (uint)Random.Shared.Next(Math.Max(1, level) * 170, Math.Max(1, level) * 230 + 1);
}
