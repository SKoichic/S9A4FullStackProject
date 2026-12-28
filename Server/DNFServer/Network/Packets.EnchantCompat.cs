#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace FreshRoot;

// B 兼容垫片：1.2 将打造/附魔显示改为按 CharRow 读取，保留 A 对齐路径传入的
// Dictionary<int,CharStore.CraftState> 重载，避免丢失称号珠、徽章、增幅等包体字段。
public static partial class Packets
{
    private static void ApplyItemEnchant(Span<byte> row, int baseOffset, int key, long itemId,
        Dictionary<int, CharStore.CraftState>? enchant)
    {
        if (enchant == null || itemId <= 0) return;
        if (!enchant.TryGetValue(key, out var e) || e.Item != itemId) return;
        if (e.Upgrade != 0) row[baseOffset + 10] = (byte)e.Upgrade;
        if (e.Type != 0)
        {
            row[baseOffset + 19] = (byte)(e.Type >= 128 ? 128 : e.Type);
            BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(baseOffset + 20), (ushort)(e.Type >= 128 ? 0 : e.Value));
        }
        if (e.EnchantCard != 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(row.Slice(baseOffset + 14), e.EnchantCard);
            row[baseOffset + 18] = 0;
        }
        if (e.TitleTable != 0 && e.TitleOption != 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(baseOffset + 97), e.TitleTable);
            BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(baseOffset + 99), e.TitleOption);
        }
        if (e.Gems.Length == 16) Convert.FromHexString(e.Gems).CopyTo(row.Slice(baseOffset + 101));
    }

    public static byte[] ItemMain13(uint gold, List<(int Slot, long ItemId, long Count)> inventory,
        ushort extraSlots, Dictionary<int, (byte Count, byte[] Ids, byte[] W1, byte[] W2)>? unsealed,
        Dictionary<int, int>? durability, Dictionary<int, CharStore.CraftState>? enchant, HashSet<int>? sortLock)
        => ItemMain13Town(gold, inventory, extraSlots, unsealed, durability, enchant, sortLock);

    public static byte[] ItemMain13Town(uint gold, List<(int Slot, long ItemId, long Count)> inventory,
        ushort extraSlots, Dictionary<int, (byte Count, byte[] Ids, byte[] W1, byte[] W2)>? unsealed,
        Dictionary<int, int>? durability, Dictionary<int, CharStore.CraftState>? enchant, HashSet<int>? sortLock)
    {
        byte[] packet = ItemMain13Town(gold, inventory, extraSlots, unsealed, durability);
        const int headerSize = 5, rowSize = 153;
        if (packet.Length < headerSize) return packet;
        var rows = new List<(int Slot, long ItemId, long Count)>
        {
            (0, 0L, gold),
            (1, 1L, inventory.Where(i => i.ItemId == 1).Sum(i => i.Count))
        };
        rows.AddRange(inventory.Where(i => i.ItemId != 1).OrderBy(i => i.Slot));
        int offset = headerSize;
        foreach (var row in rows)
        {
            if (offset + rowSize > packet.Length) break;
            if (enchant != null) ApplyItemEnchant(packet.AsSpan(offset, rowSize), 0, row.Slot, row.ItemId, enchant);
            if (sortLock != null && sortLock.Contains(row.Slot)) packet[offset + 96] = 1;
            offset += rowSize;
        }
        return packet;
    }

    internal static byte[] InventoryRow156(int slot, long itemId, long count,
        Dictionary<int, (byte Count, byte[] Ids, byte[] W1, byte[] W2)>? unsealed,
        Dictionary<int, int>? durability, Dictionary<int, CharStore.CraftState>? enchant)
        => UpdateItem14(slot, itemId, count, unsealed, durability, enchant);

    public static byte[] UpdateItem14(int slot, long itemId, long count,
        Dictionary<int, (byte Count, byte[] Ids, byte[] W1, byte[] W2)>? unsealed,
        Dictionary<int, int>? durability, Dictionary<int, CharStore.CraftState>? enchant)
    {
        byte[] packet = UpdateItem14(slot, itemId, count, unsealed, durability);
        if (packet.Length >= 156 && enchant != null)
            ApplyItemEnchant(packet.AsSpan(3), 0, slot, itemId, enchant);
        return packet;
    }

    public static byte[] WornUpdate14(int actorSlot, int equipSlot, long itemId,
        Dictionary<int, (byte Count, byte[] Ids, byte[] W1, byte[] W2)>? unsealed,
        Dictionary<int, int>? durability, Dictionary<int, CharStore.CraftState>? enchant)
    {
        byte[] packet = WornUpdate14(actorSlot, equipSlot, itemId, unsealed, durability, (CharRow?)null);
        if (packet.Length == 156 && enchant != null)
            ApplyItemEnchant(packet.AsSpan(3), 0, 65536 + equipSlot, itemId, enchant);
        return packet;
    }
}
