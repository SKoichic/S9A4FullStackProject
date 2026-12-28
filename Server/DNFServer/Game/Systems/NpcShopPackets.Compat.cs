#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FreshRoot;

public static partial class Packets
{
    // 100 客户端 op13 list=44（账号绑定材料，PVF [stack in account inventory] 1）。
    // 客户端商店按该列表统计货币持有量，虚拟槽位固定 0..23。
    public static byte[] AccountMaterialInventory44(CharRow? row)
    {
        var body = new List<byte> { 44 };
        var items = row == null
            ? new List<(long ItemId, long Count)>()
            : CharStore.GetInventory(row)
                .Where(i => CharStore.IsPvfAccountMaterial(i.ItemId))
                .GroupBy(i => i.ItemId)
                .Select(g => (ItemId: g.Key, Count: Math.Min((long)int.MaxValue, g.Sum(x => x.Count))))
                .OrderBy(x => x.ItemId).Take(24).ToList();
        Wire.PutU16(body, (ushort)items.Count);
        int virtualSlot = 0;
        foreach (var item in items)
            body.AddRange(UpdateItem14(virtualSlot++, item.ItemId, item.Count).AsSpan(3).ToArray());
        return body.ToArray();
    }
}
