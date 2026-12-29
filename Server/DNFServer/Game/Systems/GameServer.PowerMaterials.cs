using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    // CN100 原生 [special passive object item] 材料表（对照 110cn PR117 逻辑移植）：
    // DGN 表 index0 绑定地图 [special passive object] 的无条件 [item] 宣告。
    // 下表为 1.1 已按 100 PVF 实际放置整理的 (副本,地图,物件码)->数量；
    // 只看该房间实际放置的物件。70/311 等其余原生表副本因放置序号/数量
    // 需 PVF 萃取（服务器 PVF 封装金钥与 110cn 附带不匹配）尚未纳入。
    // 发放沿用 100 版既有直接入包+收据核销（非 PR117 的 N29 extra 地面掉落，
    // 因 extra item 需物件在地图中的序号，无 PVF 数据不可猜）；组队时 C39
    // 已由 RouteOrdinaryPartyAsync 扇出到每位队员，各自计数/抽取/收据。
    private static int PowerObjectCount(uint dungeon, uint map, uint code) => (dungeon, map, code) switch
    {
        (101, 42106, 11230) => 4,
        (101, 42106, 11231) => 1,
        (102, 42153 or 42165, 16111) => 4,
        (102, 42153 or 42157, 16112) => 3,
        (102, 42154, 16111) => 1,
        (102, 42157, 16111) => 3,
        (102, 42165, 16112) => 5,
        (103, 42053, 15102) => 4,
        (103, 42054 or 42055 or 42057, 15102) => 3,
        (103, 42054, 15103) => 2,
        (103, 42055, 15103) => 4,
        (103, 42056, 15102) => 2,
        (103, 42056 or 42057, 15103) => 1,
        (104, 42002, 10673) => 2,
        (104, 42003 or 42004, 10673) => 4,
        (104, 42004, 10674) => 5,
        (104, 42005 or 42008, 10674) => 2,
        (104, 42006, 10673) => 6,
        (104, 42006 or 42007, 10674) => 4,
        (104, 42007, 10673) => 5,
        (104, 42008 or 42009, 10673) => 3,
        (190, 58485 or 58488 or 58492 or 58493 or 58494 or 58495, 68001) => 2,
        (190, 58490, 68001) => 3,
        (191, 58498 or 58500 or 58503 or 58504 or 58507, 68002) => 2,
        (191, 58501 or 58502 or 58505 or 58508, 68002) => 1,
        (192, 38160 or 38165 or 38166 or 38168, 68003) => 2,
        (192, 38162 or 38163 or 38164 or 38169, 68003) => 1,
        (193, 58525 or 58527 or 58531 or 58532 or 58534, 68004) => 1,
        (193, 58528 or 58530 or 58533, 68004) => 2,
        (194, 38200 or 58512 or 58515 or 58521 or 58522, 68005) => 2,
        (194, 58516, 68005) => 1,
        (195, 58535 or 58538 or 58540 or 58541 or 58542 or 58544 or 58545 or 58547, 68006) => 1,
        (195, 58539 or 58543, 68006) => 2,
        _ => 0
    };

    // [special passive object item] 0 -1 1，原版每万份权重。未命中也消耗物件。
    internal static (int Item, int Weight) PowerObjectReward(uint dungeon) =>
        dungeon <= 104 ? (3341, 1500) : (10099829, 2600);

    // Consume one placement for a report. Returns the 1-based ordinal of
    // the consumed placement, or 0 when the report is a replay (same
    // stamp) or every placement in the room is already consumed.
    internal static int ConsumePowerObject(
        Dictionary<(uint Map, uint Code), int> used,
        HashSet<(uint Map, uint Code, ushort Stamp)> stamps,
        uint map, uint code, ushort stamp, int total)
    {
        if (total <= 0 || !stamps.Add((map, code, stamp))) return 0;
        var key = (map, code);
        int count = used.GetValueOrDefault(key);
        if (count >= total) return 0;
        used[key] = count + 1;
        return count + 1;
    }

    private async Task<bool> HandlePowerObjectAsync(Stream stream, GameSession s, uint code, byte[] body)
    {
        int total = PowerObjectCount(s.DungeonId, s.MapId, code);
        if (total == 0 || !QuestObjects.IsObjectReport(body)) return false;
        if (s.Phase != "Dungeon" || s.DungeonEnteredAt == default || s.PlayerDead ||
            s.SpecialRunKind != 0 || s.SirocoChainQuest != 0 ||
            s.SettlementStarted || s.SettlementPublished || !CurrentPlayer(s) ||
            s.Selected is not {} before) return true;

        // 同类物件共用报告编号。沿用本次入场计数，回房不还次数；
        // 同一报告 stamp 重放不重复消耗/抽取（重连/重送防重复）。
        ushort stamp = body.Length >= 41 ? BitConverter.ToUInt16(body, 39) : (ushort)0;
        int used = ConsumePowerObject(s.DestroyedQuestObjects, s.PowerObjectStamps,
            s.MapId, code, stamp, total);
        if (used == 0) return true;

        var (item, weight) = PowerObjectReward(s.DungeonId);
        if (Random.Shared.Next(10000) >= weight) return true;

        // 物件编号可超过 16 位，不能冒充怪物发 N38。按现有场景物件方式入包并通知。
        // 收据绑入场时间+地图+物件+序号，C43/重连重送都不能重复领取。
        string receipt = $"power:{s.DungeonEnteredAt.UtcTicks}:{s.MapId}:{code}:{used}";
        var saved = _store.GrantDungeonLoot(before, receipt, [(item, 1)]);
        if (saved == null)
        {
            await ActivityFeedbackAsync(stream, s, "材料未能放入，请检查材料栏剩余空间。");
            return true;
        }
        ApplyTicketRow(s, saved);
        await SendQuestInventoryChangesAsync(stream, s, before, saved);
        _log.Write($"DIAG power-object dungeon={s.DungeonId} map={s.MapId} code={code} used={used}/{total} item={item} party={s.PartyId}");
        return true;
    }

    internal static string PowerObjectSelfTest()
    {
        int failed = 0;
        void Check(string name, bool ok) { if (!ok) failed++; }
        // 已整理放置表：发电站/格蓝迪 101-104、190-195 有表，其余无表不发。
        Check("grandine", PowerObjectCount(104, 42006, 10673) == 6);
        Check("power101", PowerObjectCount(101, 42106, 11230) == 4);
        Check("harlem190", PowerObjectCount(190, 58490, 68001) == 3);
        Check("unknown-dungeon", PowerObjectCount(70, 42106, 11230) == 0);
        Check("unknown-map", PowerObjectCount(104, 99999, 10673) == 0);
        Check("reward-104", PowerObjectReward(104) == (3341, 1500));
        Check("reward-190", PowerObjectReward(190) == (10099829, 2600));
        // 消耗/防重：同 stamp 重放不消耗，超量不消耗，不同 stamp 依序消耗。
        var used = new Dictionary<(uint, uint), int>();
        var stamps = new HashSet<(uint, uint, ushort)>();
        Check("consume1", ConsumePowerObject(used, stamps, 42006, 10673, 7, 2) == 1);
        Check("replay", ConsumePowerObject(used, stamps, 42006, 10673, 7, 2) == 0);
        Check("consume2", ConsumePowerObject(used, stamps, 42006, 10673, 8, 2) == 2);
        Check("exhausted", ConsumePowerObject(used, stamps, 42006, 10673, 9, 2) == 0);
        Check("other-map", ConsumePowerObject(used, stamps, 42007, 10673, 7, 2) == 1);
        return $"power-object-selftest {(failed == 0 ? "PASS" : "FAIL")} failed={failed}";
    }
}
