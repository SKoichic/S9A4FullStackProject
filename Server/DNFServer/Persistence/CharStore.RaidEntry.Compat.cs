using System;
using System.Linq;
using System.Text.Json.Nodes;

namespace FreshRoot;

// poemtry 的 CharStore.*Entry 系列把“计数校验”和“提交”拆成 Plan*/Record*，并让 Record*Clear
// 在提交周计数时一并保存待发奖励（raid_pending）。S9A4 的 Entry 文件仍保留自身的重置日/困难本
// 计数规则（周六/周四差异、sirocco_hard_clear_week 等），这里只补新迁入的 CharStore.RaidEntry.cs
// 与 GameServer.RaidSettlement.cs 需要的 Plan*/6 参 Record* 入口，规则沿用 S9A4 现有实现。
public sealed partial class CharStore
{
    private string PlanCosmoFiendEntry(CharRow expected, DateTimeOffset now)
    {
        string state = NormalizeDungeonCountsState(expected.StateJson, now, out var counts);
        if (!GmPanelRates.UnlimitedEntries &&
            (counts.CosmoFiendDaily >= CosmoFiendWarRun.DailyEntryCap || counts.CosmoFiendWeekly >= CosmoFiendWarRun.WeeklyClearCap)) return null;
        var root = JsonNode.Parse(state)!.AsObject();
        if (!GmPanelRates.UnlimitedEntries) root["cosmofiend_daily"] = counts.CosmoFiendDaily + 1;
        return root.ToJsonString();
    }

    private string PlanOzmaEntry(CharRow expected, DateTimeOffset now)
    {
        string state = NormalizeDungeonCountsState(expected.StateJson, now, out var counts);
        if (!GmPanelRates.UnlimitedEntries && counts.OzmaDaily >= OzmaRun.DailyEntryCap) return null;
        var root = JsonNode.Parse(state)!.AsObject();
        if (!GmPanelRates.UnlimitedEntries) root["ozma_daily"] = counts.OzmaDaily + 1;
        return root.ToJsonString();
    }

    private string PlanPreyEntry(CharRow expected, DateTimeOffset now)
    {
        string state = NormalizeDungeonCountsState(expected.StateJson, now, out var counts);
        if (!GmPanelRates.UnlimitedEntries &&
            (counts.PreyDaily >= PreyRun.DailyEntryCap || counts.PreyWeekly >= PreyRun.WeeklyEntryCap)) return null;
        var root = JsonNode.Parse(state)!.AsObject();
        if (!GmPanelRates.UnlimitedEntries) { root["prey_daily"] = counts.PreyDaily + 1; root["prey_weekly"] = counts.PreyWeekly + 1; }
        return root.ToJsonString();
    }

    private string PlanSiroccoRaidEntry(CharRow expected, DateTimeOffset now)
    {
        string state = NormalizeDungeonCountsState(expected.StateJson, now, out var counts);
        if (!GmPanelRates.UnlimitedEntries &&
            (counts.SiroccoRaidDaily >= SiroccoDungeons.DailyEntryCap || counts.SiroccoRaidWeekly >= SiroccoDungeons.WeeklyClearCap)) return null;
        var root = JsonNode.Parse(state)!.AsObject();
        if (!GmPanelRates.UnlimitedEntries) root["sirocco_raid_daily"] = counts.SiroccoRaidDaily + 1;
        return root.ToJsonString();
    }

    private static string PlanSpendItem(CharRow expected, long itemId, long count)
    {
        var inv = GetInventory(expected);
        if (inv.Where(i => i.ItemId == itemId).Sum(i => i.Count) < count) return null;
        long left = count;
        foreach (var item in inv.Where(i => i.ItemId == itemId).OrderBy(i => i.Slot).ToArray())
        {
            var take = Math.Min(left, item.Count);
            inv.Remove(item);
            if (item.Count > take) inv.Add((item.Slot, item.ItemId, item.Count - take));
            left -= take;
            if (left == 0) break;
        }
        return WithInventory(expected.StateJson, inv);
    }

    // 6 参重载：在 S9A4 既有周计数规则之上，一并持久化待发奖励（raid_pending）。
    // 注意不能给可选参数默认值，否则会与 S9A4 既有的 3 参 Record*Clear 产生重载歧义。
    public CharRow RecordOzmaClear(CharRow expected, DateTimeOffset now, out bool granted, string rewardKey, (uint Item, uint Count)[] rewards, int gold)
    {
        granted = false;
        if (expected == null) return null;
        string state = NormalizeDungeonCountsState(expected.StateJson, now, out var counts);
        if (!GmPanelRates.UnlimitedEntries && counts.OzmaWeekly >= OzmaRun.WeeklyClearCap) return expected;
        var root = JsonNode.Parse(state)!.AsObject();
        if (!GmPanelRates.UnlimitedEntries) root["ozma_weekly"] = counts.OzmaWeekly + 1;
        granted = true;
        return SaveRaidReservation(expected, root, rewardKey, rewards, gold);
    }

    public CharRow RecordSiroccoRaidClear(CharRow expected, DateTimeOffset now, out bool granted, string rewardKey, (uint Item, uint Count)[] rewards, int gold)
    {
        granted = false;
        if (expected == null) return null;
        string state = NormalizeDungeonCountsState(expected.StateJson, now, out var counts);
        if (!GmPanelRates.UnlimitedEntries && counts.SiroccoRaidWeekly >= SiroccoDungeons.WeeklyClearCap) return expected;
        var root = JsonNode.Parse(state)!.AsObject();
        if (!GmPanelRates.UnlimitedEntries) root["sirocco_raid_weekly"] = counts.SiroccoRaidWeekly + 1;
        granted = true;
        return SaveRaidReservation(expected, root, rewardKey, rewards, gold);
    }

    public CharRow RecordCosmoFiendClear(CharRow expected, DateTimeOffset now, out bool granted, string rewardKey, (uint Item, uint Count)[] rewards, int gold)
    {
        granted = false;
        if (expected == null) return null;
        string state = NormalizeDungeonCountsState(expected.StateJson, now, out var counts);
        if (!GmPanelRates.UnlimitedEntries && counts.CosmoFiendWeekly >= CosmoFiendWarRun.WeeklyClearCap) return expected;
        var root = JsonNode.Parse(state)!.AsObject();
        if (!GmPanelRates.UnlimitedEntries) root["cosmofiend_weekly"] = counts.CosmoFiendWeekly + 1;
        granted = true;
        return SaveRaidReservation(expected, root, rewardKey, rewards, gold);
    }
}
