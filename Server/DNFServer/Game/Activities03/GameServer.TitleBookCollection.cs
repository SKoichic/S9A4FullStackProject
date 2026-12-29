using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace FreshRoot;

// 称号簿收藏（展示栏）：C404 放入 / C405 取出或直接穿戴 / C415 查看他人 /
// C560 展示称号，进城以 N344 同步 5 个分类。数据包格式对齐 110cn
// Client110TitleBookPackets（原生客户端验证）：请求 20B = 5*U32，
// 成功 ACK 17B，失败 ACK 11B。失败也必须回 11B，否则客户端会把来源
// 容器（背包）与称号簿一起锁住，连带仓库存取、卖店、丢弃都发不出数据包。
// 存档：state["title_book_items"] = [[分类,格,物品],...]；物品属性
// （封印/耐久/打造/异变）沿用既有属性表，键 = 196608+分类*1024+格，
// 与背包裸槽、穿戴 65536+、仓库 131072+ 分段不重叠。
public sealed partial class CharStore
{
    internal const int TitleBookCategories = 5;
    internal const int TitleBookSlotsPerCategory = 1024;
    private const int TitleBookAttrBase = 196608;
    internal static int TitleBookAttrKey(int category, int slot)
        => TitleBookAttrBase + category * TitleBookSlotsPerCategory + slot;

    internal static List<(int Category, int Slot, long ItemId)> GetTitleBookItems(CharRow? row)
    {
        var result = new List<(int, int, long)>();
        if (row == null) return result;
        try
        {
            var root = JsonNode.Parse(row.StateJson)!.AsObject();
            if (root["title_book_items"] is not JsonArray rows) return result;
            foreach (var node in rows)
            {
                if (node is not JsonArray entry || entry.Count < 3) continue;
                int category = entry[0]!.GetValue<int>();
                int slot = entry[1]!.GetValue<int>();
                long item = entry[2]!.GetValue<long>();
                if (category is >= 0 and < TitleBookCategories &&
                    slot is >= 0 and < TitleBookSlotsPerCategory && item > 0 &&
                    !result.Any(e => e.Item1 == category && e.Item2 == slot))
                    result.Add((category, slot, item));
            }
        }
        catch { return new(); }
        return result;
    }

    private static void WriteTitleBookItems(JsonObject root,
        List<(int Category, int Slot, long ItemId)> items)
        => root["title_book_items"] = new JsonArray(items
            .OrderBy(i => i.Category).ThenBy(i => i.Slot)
            .Select(i => (JsonNode)new JsonArray(i.Category, i.Slot, i.ItemId)).ToArray());

    private static bool IsTitleItem(long item) => EquipmentMetadata.WornSlot(item) == 17;

    // C404：srcType 0=背包 3=穿戴（称号槽）。成功回传新列，失败 null。
    internal CharRow? TitleBookPut(CharRow expected, uint srcType, uint srcSlot,
        uint itemId, uint category, uint bookSlot)
    {
        if (expected == null || category >= TitleBookCategories ||
            bookSlot >= TitleBookSlotsPerCategory || srcType is not (0u or 3u))
            return null;
        var book = GetTitleBookItems(expected);
        if (book.Any(e => e.Category == (int)category && e.Slot == (int)bookSlot))
            return null;
        var bag = GetInventory(expected);
        var equipment = GetEquipment(expected).ToList();
        long item;
        int fromKey;
        if (srcType == 0)
        {
            if (srcSlot > int.MaxValue) return null;
            var source = bag.Where(i => i.Slot == (int)srcSlot).ToList();
            if (source.Count != 1 || source[0].Count != 1 ||
                LockedInBag(expected, (int)srcSlot)) return null;
            item = source[0].ItemId;
            fromKey = (int)srcSlot;
            bag.Remove(source[0]);
        }
        else
        {
            var worn = equipment.Where(e => e.EquipSlot == 17).ToList();
            if (worn.Count != 1) return null;
            item = worn[0].ItemId;
            fromKey = 65536 + 17;
            equipment.Remove(worn[0]);
        }
        if (!IsTitleItem(item) || (itemId != 0 && itemId != item)) return null;
        if (GetCraftState(expected).GetValueOrDefault(fromKey) is { GrowthUntil: > 0 } temporary &&
            temporary.Item == item) return null;
        book.Add(((int)category, (int)bookSlot, item));
        var root = JsonNode.Parse(WithEquipment(WithInventory(expected.StateJson, bag), equipment))!.AsObject();
        WriteTitleBookItems(root, book);
        int toKey = TitleBookAttrKey((int)category, (int)bookSlot);
        if (!MoveSortedAttributes(expected, root, new Dictionary<int, int> { [fromKey] = toKey }))
            return null;
        return CommitCharacterState(expected, root.ToJsonString());
    }

    // C405：dstType 0=背包 3/17=直接穿戴（原穿戴称号退回背包空位，不遗失）。
    // 成功回传 (新列, 解析后目标格)；穿戴时目标格回客户端惯用的 13。
    internal (CharRow? Row, uint DstSlot) TitleBookGet(CharRow expected, uint dstType,
        uint dstSlot, uint itemId, uint category, uint bookSlot)
    {
        if (expected == null || category >= TitleBookCategories ||
            bookSlot >= TitleBookSlotsPerCategory || dstType is not (0u or 3u or 17u))
            return (null, 0);
        var book = GetTitleBookItems(expected);
        var entry = book.Where(e => e.Category == (int)category && e.Slot == (int)bookSlot).ToList();
        if (entry.Count != 1) return (null, 0);
        long item = entry[0].ItemId;
        if (!IsTitleItem(item) || (itemId != 0 && itemId != item)) return (null, 0);
        var bag = GetInventory(expected);
        var equipment = GetEquipment(expected).ToList();
        var mapping = new Dictionary<int, int>();
        int fromKey = TitleBookAttrKey((int)category, (int)bookSlot);
        uint resolved;
        int FreeBagSlot()
        {
            var range = BagRange(expected, item);
            var used = bag.Select(i => i.Slot).ToHashSet();
            return Enumerable.Range(range.Start, range.End - range.Start + 1)
                .FirstOrDefault(slot => !used.Contains(slot) && !LockedInBag(expected, slot), -1);
        }
        if (dstType == 0)
        {
            int target = dstSlot <= int.MaxValue ? (int)dstSlot : -1;
            if (target < 0 || bag.Any(i => i.Slot == target) ||
                !AllowedBagPosition(expected, item, target) || LockedInBag(expected, target))
                target = FreeBagSlot();
            if (target < 0) return (null, 0);
            bag.Add((target, item, 1));
            mapping[fromKey] = target;
            resolved = (uint)target;
        }
        else
        {
            var worn = equipment.Where(e => e.EquipSlot == 17).ToList();
            if (worn.Count > 1) return (null, 0);
            if (worn.Count == 1)
            {
                int free = FreeBagSlot();
                if (free < 0) return (null, 0);
                equipment.Remove(worn[0]);
                bag.Add((free, worn[0].ItemId, 1));
                mapping[65536 + 17] = free;
            }
            equipment.Add((17, (uint)item));
            mapping[fromKey] = 65536 + 17;
            resolved = 13;
        }
        book.Remove(entry[0]);
        var root = JsonNode.Parse(WithEquipment(WithInventory(expected.StateJson, bag), equipment))!.AsObject();
        WriteTitleBookItems(root, book);
        if (!MoveSortedAttributes(expected, root, mapping)) return (null, 0);
        var row = CommitCharacterState(expected, root.ToJsonString());
        return (row, row == null ? 0u : resolved);
    }

    // C560 展示称号：只能选称号簿内现有的称号，0 = 取消展示。
    internal CharRow? SetCloneTitle(CharRow expected, uint titleId)
    {
        if (expected == null) return null;
        if (titleId != 0 && !GetTitleBookItems(expected).Any(e => e.ItemId == titleId))
            return null;
        var root = JsonNode.Parse(expected.StateJson)!.AsObject();
        if ((root["clone_title"]?.GetValue<long>() ?? 0) == titleId) return expected;
        root["clone_title"] = titleId;
        return CommitCharacterState(expected, root.ToJsonString());
    }

    internal static uint GetCloneTitle(CharRow? row)
    {
        if (row == null) return 0;
        try
        {
            var root = JsonNode.Parse(row.StateJson)!.AsObject();
            long id = root["clone_title"]?.GetValue<long>() ?? 0;
            return id > 0 && GetTitleBookItems(row).Any(e => e.ItemId == id) ? (uint)id : 0u;
        }
        catch { return 0; }
    }
}

public sealed partial class GameServer
{
    private static byte[] TitleBookAck(bool ok, uint a, uint b, uint c, uint d)
    {
        var body = new List<byte> { ok ? (byte)1 : (byte)0 };
        if (ok)
        {
            Wire.PutU32(body, a); Wire.PutU32(body, b);
            Wire.PutU32(body, c); Wire.PutU32(body, d);
        }
        else
        {
            Wire.PutU16(body, 2); Wire.PutU32(body, a); Wire.PutU32(body, c);
        }
        return body.ToArray();
    }

    // N344：U8 他人旗标 + U16 角色 + U32 分类 + U32 数量 + 每件 31B
    // （无称号附魔扩展时）。栏位对齐 110cn ListNotice。
    private static byte[] TitleBookListNotice(CharRow row, bool other, ushort peerId, int category)
    {
        var items = CharStore.GetTitleBookItems(row)
            .Where(e => e.Category == category).OrderBy(e => e.Slot).ToList();
        var craft = CharStore.GetCraftState(row);
        var durability = CharStore.GetDurability(row);
        var body = new List<byte> { other ? (byte)1 : (byte)0 };
        Wire.PutU16(body, peerId);
        Wire.PutU32(body, (uint)category);
        Wire.PutU32(body, (uint)items.Count);
        foreach (var entry in items)
        {
            int key = CharStore.TitleBookAttrKey(entry.Category, entry.Slot);
            craft.TryGetValue(key, out var state);
            bool hasState = state != null && state.Item == entry.ItemId;
            Wire.PutU16(body, (ushort)entry.Slot);
            Wire.PutU32(body, (uint)entry.ItemId);
            Wire.PutU32(body, hasState ? state!.Quality : 0u);
            int ampType = hasState && state!.Type is > 0 and < 128 ? state.Type : 0;
            body.Add((byte)(((hasState ? state!.Upgrade : 0) & 0x1F) | ((ampType & 0x07) << 5)));
            int maxDurability = RepairCatalog.MaxDurability((int)entry.ItemId);
            int current = durability.TryGetValue(key, out int saved)
                ? Math.Clamp(saved, 0, Math.Max(0, maxDurability)) : Math.Max(0, maxDurability);
            Wire.PutU16(body, (ushort)current);
            body.Add(0); // sealFlag
            Wire.PutU32(body, hasState && ModCatalog.ShowCard(state!.EnchantCard) ? state.EnchantCard : 0u);
            body.Add(0); body.Add(0);
            Wire.PutU16(body, (ushort)(hasState && ampType > 0 ? Math.Clamp(state!.Value, 0, 65535) : 0));
            Wire.PutU32(body, 0); // 无称号附魔扩展
            Wire.PutU32(body, uint.MaxValue); // 永久
            body.Add(0); // tailFlag
        }
        return body.ToArray();
    }

    private async Task SendTitleBookAsync(Stream stream, GameSession s, CharRow row,
        bool other = false, ushort peerId = 0)
    {
        for (int category = 0; category < CharStore.TitleBookCategories; category++)
            await SendAsync(stream, s, 0, 344,
                TitleBookListNotice(row, other, peerId, category),
                $"titlebook344-c{category}");
    }

    private async Task HandleTitleBookPutAsync(Stream stream, GameSession s, byte[] body)
    {
        uint srcType = body.Length >= 4 ? BitConverter.ToUInt32(body, 0) : 0;
        uint srcSlot = body.Length >= 8 ? BitConverter.ToUInt32(body, 4) : 0;
        uint itemId = body.Length >= 12 ? BitConverter.ToUInt32(body, 8) : 0;
        uint category = body.Length >= 16 ? BitConverter.ToUInt32(body, 12) : 0;
        uint bookSlot = body.Length >= 20 ? BitConverter.ToUInt32(body, 16) : 0;
        CharRow? row = body.Length == 20 && CurrentPlayer(s) && s.Phase == "Town"
            ? _store.TitleBookPut(s.Selected, srcType, srcSlot, itemId, category, bookSlot)
            : null;
        if (row == null)
        {
            await SendAsync(stream, s, 1, 404,
                TitleBookAck(false, srcType, srcSlot, category, bookSlot), "titlebook-put-rejected404");
            _log.Write($"DIAG titlebook-put-reject id={s.Selected?.Id} src={srcType}:{srcSlot} item={itemId} cat={category} slot={bookSlot}");
            return;
        }
        ApplyTicketRow(s, row);
        await SendAsync(stream, s, 1, 404,
            TitleBookAck(true, srcType, srcSlot, category, bookSlot), "titlebook-put404");
        await SendItemMain13Async(stream, s);
        if (srcType == 3) await ResyncWornTitleAsync(stream, s);
        _log.Write($"DIAG titlebook-put-ok id={s.Selected.Id} src={srcType}:{srcSlot} item={itemId} cat={category} slot={bookSlot}");
    }

    private async Task HandleTitleBookGetAsync(Stream stream, GameSession s, byte[] body)
    {
        uint dstType = body.Length >= 4 ? BitConverter.ToUInt32(body, 0) : 0;
        uint dstSlot = body.Length >= 8 ? BitConverter.ToUInt32(body, 4) : 0;
        uint itemId = body.Length >= 12 ? BitConverter.ToUInt32(body, 8) : 0;
        uint category = body.Length >= 16 ? BitConverter.ToUInt32(body, 12) : 0;
        uint bookSlot = body.Length >= 20 ? BitConverter.ToUInt32(body, 16) : 0;
        var (row, resolved) = body.Length == 20 && CurrentPlayer(s) && s.Phase == "Town"
            ? _store.TitleBookGet(s.Selected, dstType, dstSlot, itemId, category, bookSlot)
            : (null, 0u);
        if (row == null)
        {
            await SendAsync(stream, s, 1, 405,
                TitleBookAck(false, dstType, dstSlot, category, bookSlot), "titlebook-get-rejected405");
            _log.Write($"DIAG titlebook-get-reject id={s.Selected?.Id} dst={dstType}:{dstSlot} item={itemId} cat={category} slot={bookSlot}");
            return;
        }
        ApplyTicketRow(s, row);
        await SendAsync(stream, s, 1, 405,
            TitleBookAck(true, dstType, resolved, category, bookSlot), "titlebook-get405");
        await SendItemMain13Async(stream, s);
        if (dstType != 0) await ResyncWornTitleAsync(stream, s);
        _log.Write($"DIAG titlebook-get-ok id={s.Selected.Id} dst={dstType}:{resolved} item={itemId} cat={category} slot={bookSlot}");
    }

    private async Task ResyncWornTitleAsync(Stream stream, GameSession s)
    {
        var worn = CharStore.GetEquipment(s.Selected).FirstOrDefault(e => e.EquipSlot == 17);
        await SendAsync(stream, s, 0, 14,
            Packets.WornUpdate14(13, 17, worn.ItemId,
                CharStore.GetUnsealed(s.Selected), CharStore.GetDurability(s.Selected)),
            "titlebook-worn14");
        await SendAsync(stream, s, 0, 2, TownUserInfo549For(s), "titlebook-userinfo549");
    }

    private async Task HandleTitleBookOtherAsync(Stream stream, GameSession s, byte[] body)
    {
        if (body.Length != 2 || !CurrentPlayer(s)) return;
        ushort peerId = BitConverter.ToUInt16(body, 0);
        var target = _online.Values.FirstOrDefault(v =>
            CurrentPlayer(v) && v.Selected?.Id == peerId);
        if (target?.Selected != null)
            await SendTitleBookAsync(stream, s, target.Selected, other: true, peerId: peerId);
    }

    private async Task HandleCloneTitleAsync(Stream stream, GameSession s, byte[] body)
    {
        uint titleId = body.Length == 4 ? BitConverter.ToUInt32(body, 0) : uint.MaxValue;
        CharRow? row = titleId != uint.MaxValue && CurrentPlayer(s) && s.Phase == "Town"
            ? _store.SetCloneTitle(s.Selected, titleId) : null;
        if (row == null)
        {
            await SendAsync(stream, s, 1, 560, new byte[] { 0, 2, 0 }, "titlebook-clone-rejected560");
            return;
        }
        ApplyTicketRow(s, row);
        var ack = new List<byte> { 1 };
        Wire.PutU32(ack, CharStore.GetCloneTitle(s.Selected));
        await SendAsync(stream, s, 1, 560, ack.ToArray(), "titlebook-clone560");
        _log.Write($"DIAG titlebook-clone id={s.Selected.Id} title={titleId}");
    }
}
