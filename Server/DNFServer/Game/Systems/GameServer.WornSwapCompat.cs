#nullable enable
using System.Collections.Generic;
using System.Linq;

namespace FreshRoot;

// 实机修复保留：流浪武士点击切换主副武器按钮（C19 list=3 穿戴槽 3:12 <-> 3:24）。
// 1.2 主分发仅处理已穿戴 <-> 背包的交换，未覆盖两条 list=3 记录，此处补回。
public sealed partial class GameServer
{
    private MoveOutcome SwapWornItemspace(GameSession s, ushort firstSlot, uint firstCode, ushort secondSlot, uint secondCode, uint count)
    {
        if (count != 0) return MoveFail("equipment swap is not stackable");
        if (firstSlot == secondSlot) return MoveFail("same worn slot");
        var row = s.Selected;
        if (row == null) return MoveFail("no selected character");
        int equipA = CharStore.InternalSlotForActorSlot(firstSlot);
        int equipB = CharStore.InternalSlotForActorSlot(secondSlot);
        if (((equipA < 11 || equipA > 23) && equipA != CharStore.OffHandSlot) ||
            CharStore.ActorSlotForEquipSlot(equipA) != firstSlot ||
            ((equipB < 11 || equipB > 23) && equipB != CharStore.OffHandSlot) ||
            CharStore.ActorSlotForEquipSlot(equipB) != secondSlot ||
            !((equipA == 11 && equipB == CharStore.OffHandSlot) || (equipA == CharStore.OffHandSlot && equipB == 11)))
            return MoveFail("unsupported worn swap");
        var worn = CharStore.GetEquipment(row);
        if (worn.Count(i => i.EquipSlot == equipA) > 1 || worn.Count(i => i.EquipSlot == equipB) > 1)
            return MoveFail("ambiguous worn slot");
        var a = worn.FirstOrDefault(i => i.EquipSlot == equipA);
        var b = worn.FirstOrDefault(i => i.EquipSlot == equipB);
        static long Item(uint code) => code == uint.MaxValue ? 0L : code;
        if (Item(firstCode) != a.ItemId || Item(secondCode) != b.ItemId)
            return MoveFail("equipment positions changed") with { RefreshEquipment = true };
        if (a.ItemId == 0 && b.ItemId == 0) return MoveFail("both worn slots are empty");
        if (a.ItemId > 0 && !_store.CanPutOn(row, a.ItemId, equipB)) return MoveFail("main weapon cannot fit offhand");
        if (b.ItemId > 0 && !_store.CanPutOn(row, b.ItemId, equipA)) return MoveFail("offhand weapon cannot fit main hand");
        var saved = _store.SwapEquipment(row, equipA, equipB, a.ItemId, b.ItemId);
        if (saved == null) return MoveFail("equipment swap save rejected") with { RefreshEquipment = true };
        ApplyTicketRow(s, saved);
        return new MoveOutcome(true, "", b.ItemId > 0 ? b.ItemId : a.ItemId, 0u, secondSlot, false, true, new List<int>());
    }
}
