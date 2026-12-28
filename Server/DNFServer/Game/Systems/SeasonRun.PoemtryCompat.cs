using System;
using System.Collections.Generic;
using System.Linq;

namespace FreshRoot;

// poemtry SeasonCatalog.cs 中的 SeasonRun 主定义（S9A4 旧版 SeasonCatalog.cs 无此类；
// DestinyResult.cs / GameServer.Destiny.cs 为其余分片）。
public sealed partial class SeasonRun
{
    public readonly SeasonCatalog.Dungeon Dungeon;
    public SeasonCatalog.Room Current;
    public DateTimeOffset Started;
    public (ushort, uint, byte, byte, byte, byte)[] Monsters = [];
    public int Phase, Node, Points, CompletedBoss;
    public bool InNode;
    private ushort _actor = 402;
    private readonly uint _visitor;
    internal static uint Visitor(uint dungeon, int ring, int roll, bool prionBoosted = false, bool prionPerfect = false)
    {
        // One roll per admission. Re-entering a cleared room never rerolls a visitor.
        if (dungeon == 100002511)
        {
            // 完美的普利昂追击药水：本次进入 100% 出现普利昂。
            if (prionPerfect) return 109013261;
            int bonus = ring == 21 ? 30000 : 0;
            // 普利昂追击药水：普利昂(109013261)出现率 15% -> 30%（+150000），不改变 Sponger 区间宽度。
            int prion = prionBoosted ? 150000 : 0;
            int prionEnd = 150000 + bonus + prion;
            if (roll < prionEnd) return 109013261;
            if (roll < prionEnd + 5500 + bonus) return 109013271;
        }
        if (dungeon == 100002512)
        {
            int bonus = ring == 31 ? 15000 : 0;
            int span = 10500 + bonus;
            if (roll < 5 * span) return 109013265u + (uint)(roll / span);
            if (roll < 5 * span + 5500 + bonus) return 109013271;
        }
        return 0;
    }
    public SeasonRun(SeasonCatalog.Dungeon dungeon, int ring = 0, bool prionBoosted = false, bool prionPerfect = false)
    {
        Dungeon = dungeon;
        _visitor = Visitor(dungeon.Id, ring, Random.Shared.Next(1000000), prionBoosted, prionPerfect);
        Enter(dungeon.At(dungeon.First));
    }
    public void Enter(SeasonCatalog.Room next)
    {
        Current = next;
        Monsters = Dungeon.Id == SeasonCatalog.Destiny ? [] : next.Enemies.Select((e, i) =>
            ((ushort)(402 + i), e[0], Dungeon.Level, (byte)e[1], (byte)0, (byte)255)).ToArray();
        if (_visitor != 0 && next.Id == Dungeon.Boss)
            Monsters = [.. Monsters, ((ushort)(402 + Monsters.Length), _visitor, Dungeon.Level, 1, 0, 255)];
    }
    public bool Expired(DateTimeOffset now) => Dungeon.Timeout > 0 && Started != default && (now - Started).TotalSeconds > Dungeon.Timeout;
    public bool Select(int id)
    {
        if (Dungeon.Id != SeasonCatalog.Destiny || InNode || Phase >= 5) return false;
        var data = SeasonCatalog.Data;
        var grid = data.Grids[Phase];
        if (!grid[Node].Next.Contains(id) || !grid.TryGetValue(id, out var node)) return false;
        var phase = data.Phases[Phase];
        var maps = phase.MapPhaseList;

        // Keys and offsets alternate. Some values are keys too.
        int at = Enumerable.Range(0, maps.Length / 2).Select(i => i * 2).FirstOrDefault(i => maps[i] == node.Kind, -1);
        if (at < 0) return false;
        var pool = node.Kind switch { 2 => phase.Normal, 3 => phase.Boss, 4 => phase.Named, 7 => new[] { 57 }, _ => Array.Empty<int>() };
        var mobs = new List<(ushort, uint, byte, byte, byte, byte)>();
        // Multiple packs occupy a node. Give every actor a unique ID for the run.
        foreach (int wave in pool.OrderBy(_ => Random.Shared.Next()).Take(node.Count))
            foreach (var monster in data.Waves[wave])
                for (int n = 0; n < monster[1]; n++)
                    mobs.Add((_actor++, (uint)monster[0], (byte)monster[2], (byte)(node.Kind == 3 ? 3 : node.Kind == 4 ? 1 : 0), 0, 255));
        Current = new(node.Kind switch { 5 => 400005357u, 7 => 400005358u, _ => 400005147u + (uint)maps[at + 1] }, 0, 0, []);
        Monsters = mobs.ToArray(); Node = id; InNode = true;
        return true;
    }
    public bool FinishNode(HashSet<uint> dead)
    {
        if (!InNode || Monsters.Any(m => dead?.Contains(m.Item1) != true)) return false;
        return CreditNode(SeasonCatalog.Data.Grids[Phase][Node].Kind);
    }
    private bool CreditNode(int kind)
    {
        int award = kind switch { 2 => 100 + 10 * Phase, 3 => 200 + 100 * Phase, 4 => 120 + 30 * Phase, 5 => 50 + 5 * Phase, 6 => 80 + 10 * Phase, 7 => 600, _ => 0 };
        Points += award + (award*DestinyRules.Bonus(SinScore)+99)/100;
        if (kind == 3) { CompletedBoss = Node; Phase++; Node = 0; }
        InNode = false;
        return true;
    }
}
