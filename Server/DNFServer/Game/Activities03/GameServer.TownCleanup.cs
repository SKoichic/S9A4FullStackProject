using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    // 回城自动处理装备：登录进城（op4 选角进城）与地下城返回城镇
    // （op42 / 结算 op72->42 / 森林撤退等 Dungeon->Town 边）后各执行一次。
    // 背包白装（rarity 0 普通）自动卖店，蓝装（rarity 1 高级）自动分解，
    // 紫装（rarity 2 稀有）保留不碰；此前误把 rarity 2 当蓝装，真正的蓝装
    // （rarity 1）从未被选中而在背包累积，每趟只处理偶然掉的白装一件。
    // 分解优先用角色自己的副职业分解机（分解师，ExpertJobs.Current==3，
    // 含耐久消耗与经验），耐久不足或非分解师才用系统分解机。
    // 城镇间移动、地下城内都不触发；同一角色短时间内不重复触发
    // （巢状 dispatch 的内外层都会看到同一条 Dungeon->Town 边）。
    // 只处理装备栏（9..扩展上限）未穿戴、未锁定、无打造/封装/异界气息
    // 记录的单件装备；穿戴（不在背包栏）、锁定、任务物品、邮件一律不动。
    // 卖店与分解都走手动操作的同一原子提交（TryPrepareSale/CommitSale、
    // CommitDisassemblyWithPieces）：金币入帐、分解产物入包在同一存档内
    // 完成；产物放不下时该批提交被拒，逐件重试后仍放不下的留在背包，
    // 与手动分解一致（不走邮件、不丢弃）。
    private async Task AutoCleanupOnTownEntryAsync(Stream stream, GameSession s, string source)
    {
        if (!CurrentPlayer(s) || s.Selected == null || s.Phase != "Town" || s.Stream != stream)
            return;
        if (!s.BackpackInitSent || s.PendingChangeAbility != null) return;

        long now = Environment.TickCount64;
        if (s.LastTownCleanupChar == s.Selected.Id && now - s.LastTownCleanupTick < 1500)
            return;
        s.LastTownCleanupChar = s.Selected.Id;
        s.LastTownCleanupTick = now;

        var row = _store.FindCharacter(s.Selected.Id);
        if (row == null || row.AccountId != s.Account) return;
        ApplyTicketRow(s, row);

        // Rescue pets stranded in the main bag before any sell/disassemble
        // cleanup can see them. One atomic state write; a full pet tab
        // leaves the copy in place and says so instead of dropping it.
        var migration = _store.MigrateBagPets(row);
        if (migration != null && (migration.Moved > 0 || migration.Blocked > 0))
        {
            row = migration.Row;
            ApplyTicketRow(s, row);
            if (migration.Moved > 0)
            {
                await SendPetsAsync(stream, s);
                await SendItemMain13Async(stream, s);
            }
            await ActivityFeedbackAsync(stream, s, migration.Moved > 0
                ? $"宠物归位 · {migration.Moved} 件宠物物品已从背包移入宠物栏。" +
                  (migration.Blocked > 0 ? $"另有 {migration.Blocked} 件因宠物栏已满保留在背包。" : "")
                : $"宠物归位 · 宠物栏已满，{migration.Blocked} 件宠物物品保留在背包，腾出空位后回城会自动移入。");
            _log.Write($"DIAG pet-migration source={source} char={row.Id} moved={migration.Moved} blocked={migration.Blocked}");
        }

        int goldBefore = CharStore.GetGold(row);

        int sold = AutoSellWhiteGear(stream, s);
        row = _store.FindCharacter(s.Selected.Id) ?? s.Selected;
        ApplyTicketRow(s, row);
        var disjoint = AutoDisassembleBlueGear(s);
        row = _store.FindCharacter(s.Selected.Id) ?? s.Selected;
        ApplyTicketRow(s, row);
        // 卖/分解之后再修：留下的穿戴+背包全部装备免费修满耐久。
        var repaired = AutoRepairAllGear(s);
        if (sold <= 0 && disjoint.Count <= 0 && repaired.Count <= 0) return;

        await SendItemMain13Async(stream, s);
        if (repaired.Worn.Length > 0)
        {
            var seals = CharStore.GetUnsealed(s.Selected);
            var durability = CharStore.GetDurability(s.Selected);
            foreach (var worn in repaired.Worn)
                await SendAsync(stream, s, 0, 14,
                    Packets.WornUpdate14(CharStore.ActorSlotForEquipSlot(worn.EquipSlot),
                        worn.EquipSlot, worn.Item, seals, durability), "town-repair-worn14");
        }
        long goldGain = Math.Max(0L, (long)CharStore.GetGold(s.Selected) - goldBefore);
        if (sold > 0)
            await SendAsync(stream, s, 0, 14, Packets.GoldWallet14((uint)Math.Max(0, CharStore.GetGold(s.Selected))),
                "town-cleanup-wallet14");
        if (disjoint.Count > 0)
        {
            if (disjoint.EpicPieces) await SendEpicPieceListAsync(stream, s);
            if (disjoint.OwnMachine) await SendExpertProgressAsync(stream, s, row);
            if (_store.PostgresUp) await BattlePassFactAsync(stream, s, 17, disjoint.Count);
            else await RefreshPassViewAsync(stream, s);
            await PublishJourneyAsync(stream, s, rollover: true);
        }
        var parts = new List<string>();
        if (sold > 0) parts.Add($"白装卖店 {sold} 件，金币 +{goldGain}");
        if (disjoint.Count > 0)
            parts.Add($"蓝装分解 {disjoint.Count} 件" +
                (disjoint.OwnMachine && disjoint.SystemMachine ? "（副职业分解机优先，余用系统分解机）"
                 : disjoint.OwnMachine ? "（副职业分解机）" : "（系统分解机）"));
        if (repaired.Count > 0)
            parts.Add($"装备免费修满 {repaired.Count} 件（穿戴 {repaired.Worn.Length}、背包 {repaired.Count - repaired.Worn.Length}）");
        await ActivityFeedbackAsync(stream, s, "回城自动处理 · " + string.Join("；", parts));
        _log.Write($"DIAG town-cleanup source={source} char={s.Selected.Id} sold={sold} gold+{goldGain} disjoint={disjoint.Count} own={disjoint.OwnMachine} system={disjoint.SystemMachine} repaired={repaired.Count}");
    }

    // 回城自动修装备：穿戴与背包（快捷栏+装备栏等全部格位）中所有可修理、
    // 耐久未满的单件装备一次免费修满，不扣金币、不耗修理券、不计战令修理
    // 次数。走手动修理同一 CommitRepair 原子提交（cost=0）；无耐久记录
    // 视作满耐久不动，不可修理（称号/首饰等无修理表）自动跳过。
    private (int Count, (int EquipSlot, long Item)[] Worn) AutoRepairAllGear(GameSession s)
    {
        var row = s.Selected;
        if (row == null) return (0, []);
        var plan = PlanTownRepair(row);
        if (plan.Length == 0) return (0, []);
        var after = _store.CommitRepair(row, plan.Select(p => (p.Key, p.Max)), cost: 0, countPass: false);
        if (after == null) return (0, []);
        ApplyTicketRow(s, after);
        return (plan.Length,
            plan.Where(p => p.EquipSlot >= 0).Select(p => (p.EquipSlot, p.Item)).ToArray());
    }

    internal static (int Key, int Max, int EquipSlot, long Item)[] PlanTownRepair(CharRow row)
    {
        var plan = new List<(int Key, int Max, int EquipSlot, long Item)>();
        var seen = new HashSet<int>();
        foreach (var worn in CharStore.GetEquipment(row))
        {
            int max = RepairCatalog.MaxDurability((int)worn.ItemId);
            int key = 65536 + worn.EquipSlot;
            if (max <= 0 || !seen.Add(key) ||
                CharStore.GetDurabilityFor(row, (int)worn.ItemId, key) >= max) continue;
            plan.Add((key, max, worn.EquipSlot, worn.ItemId));
        }
        foreach (var bag in CharStore.GetInventory(row))
        {
            if (bag.Slot < 3 || bag.Count != 1 || bag.ItemId <= 0 || bag.ItemId > int.MaxValue) continue;
            int max = RepairCatalog.MaxDurability((int)bag.ItemId);
            if (max <= 0 || !seen.Add(bag.Slot) ||
                CharStore.GetDurabilityFor(row, (int)bag.ItemId, bag.Slot) >= max) continue;
            plan.Add((bag.Slot, max, -1, bag.ItemId));
        }
        return plan.ToArray();
    }

    internal static string TownRepairSelfTest()
    {
        var row = new CharRow(1, "selftest", 0, "selftest", 100, 0,
            "{\"equipment\":[[11,101011020],[12,100160672]]," +
            "\"inventory\":[[9,100060745,1],[10,101011020,1],[65,3033,10]]," +
            "\"durability\":{\"65547\":10,\"9\":0,\"10\":45}}");
        var plan = PlanTownRepair(row);
        bool ok = plan.Length == 2 &&
            plan.Any(p => p.Key == 65547 && p.EquipSlot == 11 && p.Max == 45) &&
            plan.Any(p => p.Key == 9 && p.EquipSlot == -1 && p.Max == 33);
        return $"town-repair-selftest {(ok ? "PASS" : "FAIL")} worn+bag={plan.Length} full-and-unrecorded-skipped";
    }

    private int AutoSellWhiteGear(Stream stream, GameSession s)
    {
        var row = s.Selected;
        if (row == null || !TryCollectCleanupTargets(row, rarity: 0, disjoint: false, out var targets) || targets.Length == 0)
            return 0;
        var items = targets.Select(i => (List: (byte)0, Slot: (ushort)i.Slot, Count: 1u)).ToArray();
        if (TryCommitWhiteSale(stream, s, items)) return items.Length;
        // 整批被一件异常装备挡下时逐件重试，能卖的先卖，卖不掉的留背包。
        int sold = 0;
        foreach (var item in items)
            if (TryCommitWhiteSale(stream, s, [item])) sold++;
        return sold;
    }

    private bool TryCommitWhiteSale(Stream stream, GameSession s,
        IReadOnlyList<(byte List, ushort Slot, uint Count)> items)
    {
        var row = s.Selected;
        if (row == null || items.Count == 0 ||
            !CharStore.TryPrepareSale(row, items, out var next, out long total, out var detail) || total <= 0)
            return false;
        if (!CurrentPlayer(s) || s.Stream != stream || s.Selected.Id != row.Id || s.Phase != "Town")
            return false;
        var after = _store.CommitSale(row, next);
        if (after == null) return false;
        ApplyTicketRow(s, after);
        _log.Write($"DIAG town-cleanup-sale char={after.Id} items={detail} gold+{total} balance={CharStore.GetGold(after)}");
        return true;
    }

    private (int Count, bool OwnMachine, bool SystemMachine, bool EpicPieces) AutoDisassembleBlueGear(GameSession s)
    {
        var row = s.Selected;
        // 1.1 equipment-meta 稀有度：0普通(白) 1高级(蓝) 2稀有(紫) 3神器 4史诗 5传说。
        // 分解整批只选蓝装（rarity 1），紫装保留，一次回城处理整个装备栏。
        if (row == null || !TryCollectCleanupTargets(row, rarity: 2, disjoint: true, out var targets) || targets.Length == 0)
            return (0, false, false, false);

        int done = 0;
        bool own = false, system = false, pieces = false;
        var remaining = targets.ToList();

        // 优先副职业分解机，直到耐久耗尽；剩余的才落到系统分解机。
        while (remaining.Count > 0 && CanUseOwnDisassembler(s.Selected, out int machine, out int durability))
        {
            int take = Math.Min(Math.Min(remaining.Count, durability), 56);
            var batch = remaining.Take(take).ToArray();
            var committed = TryCommitBlueDisassembly(s.Selected, batch, ownMachine: true, machine, out bool epic);
            if (committed.Row == null)
            {
                // 产物放不下或单件受保护会拒整批；逐件重试，留不下的给系统机再试。
                bool progressed = false;
                foreach (var item in batch)
                {
                    var one = TryCommitBlueDisassembly(s.Selected, [item], ownMachine: true, machine, out epic);
                    if (one.Row == null) continue;
                    ApplyTicketRow(s, one.Row);
                    remaining.RemoveAll(t => t.Slot == item.Slot);
                    done++;
                    own = true;
                    pieces |= epic;
                    progressed = true;
                    if (!CanUseOwnDisassembler(s.Selected, out machine, out durability)) break;
                }
                if (!progressed) break;
                continue;
            }
            ApplyTicketRow(s, committed.Row);
            remaining.RemoveRange(0, take);
            done += take;
            own = true;
            pieces |= epic;
        }

        while (remaining.Count > 0)
        {
            int take = Math.Min(remaining.Count, 56);
            var batch = remaining.Take(take).ToArray();
            var committed = TryCommitBlueDisassembly(s.Selected, batch, ownMachine: false, machine: 0, out bool epic);
            if (committed.Row == null)
            {
                bool progressed = false;
                foreach (var item in batch)
                {
                    var one = TryCommitBlueDisassembly(s.Selected, [item], ownMachine: false, machine: 0, out epic);
                    if (one.Row == null)
                    {
                        remaining.RemoveAll(t => t.Slot == item.Slot);
                        continue;
                    }
                    ApplyTicketRow(s, one.Row);
                    remaining.RemoveAll(t => t.Slot == item.Slot);
                    done++;
                    system = true;
                    pieces |= epic;
                    progressed = true;
                }
                if (!progressed) break;
                continue;
            }
            ApplyTicketRow(s, committed.Row);
            remaining.RemoveRange(0, take);
            done += take;
            system = true;
            pieces |= epic;
        }

        return (done, own, system, pieces);
    }

    private static bool CanUseOwnDisassembler(CharRow? row, out int machine, out int durability)
    {
        machine = 0;
        durability = 0;
        if (row == null || ExpertJobs.Current(row) != 3) return false;
        var job = ExpertJobs.State(row);
        machine = job?["machine_level"]?.GetValue<int>() ?? 0;
        durability = job?["durability"]?.GetValue<int>() ?? 0;
        return machine is >= 1 and <= 11 && durability > 0;
    }

    private (CharRow? Row, List<(ushort Slot, uint ItemId, uint Granted)>? Rewards) TryCommitBlueDisassembly(
        CharRow? row, IReadOnlyList<(int Slot, long ItemId, long Count)> batch, bool ownMachine, int machine, out bool epicPieces)
    {
        epicPieces = false;
        if (row == null || batch.Count == 0) return (null, null);
        var planned = new List<(uint ItemId, uint Qty)>();
        int gain = 0;
        foreach (var item in batch)
        {
            if (ownMachine)
            {
                // 与手动 op235 自己的分解机完全相同的产物/经验计算。
                var result = ExpertJobs.Recover(item.ItemId, 0, machine);
                if (result.Count == 0) return (null, null);
                planned.Add((result.Product, result.Count));
                gain += result.Exp;
                AppendDisassemblyMaterials(planned, (uint)item.ItemId,
                    EquipmentMetadata.Rarity(item.ItemId), true, Random.Shared);
                continue;
            }
            // 与手动 op26 城镇系统分解机完全相同的产物计算。
            var ordinary = DisassemblyRewards((uint)item.ItemId, Random.Shared, out bool known);
            if (!known || ordinary.Count == 0) return (null, null);
            planned.AddRange(ordinary);
        }
        var slots = batch.Select(t => (ushort)t.Slot).ToArray();
        var committed = _store.CommitDisassemblyWithPieces(row, slots, planned, out var epic, out _, ownMachine, -1, gain);
        epicPieces = epic.Count > 0;
        return committed;
    }

    private static bool TryCollectCleanupTargets(CharRow row, int rarity, bool disjoint,
        out (int Slot, long ItemId, long Count)[] targets)
    {
        targets = [];
        var inventory = CharStore.GetInventory(row);
        using var doc = JsonDocument.Parse(row.StateJson);
        var state = doc.RootElement;
        // 现行存档 inventory 恰为 [slot,item,count]；不熟悉的逐件格式不做批量处理。
        if (!state.TryGetProperty("inventory", out var raw) || raw.ValueKind != JsonValueKind.Array ||
            raw.GetArrayLength() != inventory.Count ||
            raw.EnumerateArray().Any(i => i.ValueKind != JsonValueKind.Array || i.GetArrayLength() != 3) ||
            inventory.Select(i => i.Slot).Distinct().Count() != inventory.Count)
            return false;

        // 打造/强化/附魔、异界气息、未封装与各类锁定记录所在的格子一律保留。
        var keep = new HashSet<int>();
        foreach (string key in new[] { "equipment_craft", "change_ability", "unsealed",
            "equipment_lock", "inventory_locks", "sort_lock" })
        {
            if (!state.TryGetProperty(key, out var map) || map.ValueKind == JsonValueKind.Null) continue;
            if (map.ValueKind != JsonValueKind.Object) return false;
            foreach (var field in map.EnumerateObject())
            {
                if (!int.TryParse(field.Name, out int slot)) return false;
                keep.Add(slot);
            }
        }

        int last = Math.Min(64, 40 + CharStore.GetExpansionExtraSlots(row));
        var craft = CharStore.GetCraftState(row);
        targets = inventory.Where(i => i.Slot >= 9 && i.Slot <= last && i.Count == 1 &&
                !keep.Contains(i.Slot) && CleanupGear(i.ItemId, rarity, disjoint) &&
                !(disjoint && craft.TryGetValue(i.Slot, out var mark) &&
                    (mark.NoDisassembly || mark.Fusion != null) && mark.Item == i.ItemId))
            .OrderBy(i => i.Slot).ToArray();
        return true;
    }

    // 只认可穿戴装备（武器/防具/首饰/特殊装备位），称号、宠物、时装、
    // 任务物品、租借装备都不处理；白装还必须有商店卖价。
    private static bool CleanupGear(long id, int rarity, bool disjoint)
    {
        int itemRarity = EquipmentMetadata.Rarity(id);
        if ((disjoint ? itemRarity != 1 : itemRarity != rarity) ||
            EquipmentMetadata.WornSlot(id) is < 11 or 17 or > 23 ||
            GiftCatalog.IsTitle(id) || GiftCatalog.IsCreature(id) || CharStore.AvatarWornSlot(id) >= 0 ||
            QuestCollectionDrops.IsQuestItem(id) ||
            PcRoomRental.IsRental(id) || PrivilegeRentals.Contains(id))
            return false;
        return disjoint || EquipmentMetadata.SellPrice(id) > 0;
    }
}
