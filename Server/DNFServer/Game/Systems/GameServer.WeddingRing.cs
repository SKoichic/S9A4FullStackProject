using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class CharStore
{
    // Only the five named coupons from shop 1207. The last two STKs refer
    // to localized keys in reverse order. Use the resolved names and the
    // independent contents of boxes 490706250..253, not the key suffix.
    private static int WeddingNextRing(long item) => item switch
    {
        10002611 => 1, 10002612 => 2, 10002613 => 3,
        10002614 => 4, 10002615 => 5, _ => -1
    };

    internal static byte WeddingRing(CharRow row)
    {
        var root=JsonNode.Parse(row.StateJson)!.AsObject();
        if (!root.ContainsKey("wedding_ring")) return 0;
        return root["wedding_ring"] is JsonValue value && value.TryGetValue<int>(out var rank) &&
            rank is >=0 and <=5 ? (byte)rank : byte.MaxValue;
    }

    internal CharRow UpgradeWeddingRing(CharRow row,int slot,byte goal)
    {
        if (!WeddingMarried(row) || WeddingPartner(row) is not {} partner || goal is <1 or >5 ||
            WeddingRing(row)!=goal-1 || WeddingRing(partner)!=goal-1) return null;
        var inv=GetInventory(row);
        if (inv.Count(i=>i.Slot==slot)!=1) return null;
        var source=inv.First(i=>i.Slot==slot);
        if (source.Count!=1 || WeddingNextRing(source.ItemId)!=goal ||
            !AllowedBagPosition(row,source.ItemId,slot)) return null;
        var root=JsonNode.Parse(row.StateJson)!.AsObject();
        if (LockedForCraft(root,slot) || !ConsumeCraft(inv,slot,source.ItemId,1) ||
            !ClearBagPosition(root,row,slot,false)) return null;
        var other=JsonNode.Parse(partner.StateJson)!.AsObject();
        root["wedding_ring"]=(int)goal;
        other["wedding_ring"]=(int)goal;
        if (WriteReceivedItems(row,root.ToJsonString(),inv) is not {} next) return null;
        var payer=row with {StateJson=DropMissingSwitchItems(row,next)};
        var spouse=partner with {StateJson=other.ToJsonString()};
        return SaveMiangParty([row,partner],[payer,spouse]) ? payer : null;
    }
}

public sealed partial class GameServer
{
    private async Task UpgradeWeddingRingAsync(Stream stream,GameSession s,byte[] body)
    {
        const ushort op=1030;
        if (CurrentPlayer(s) && s.Phase=="Town" && s.Selected is {} row && body.Length==18)
        {
            byte[] key=body.AsSpan(13,5).ToArray();
            int slot=BitConverter.ToInt32(key,0);
            // 490706254 sends target 0. Its own STK expires on 2020-06-05.
            if (CharStore.GetInventory(row).Any(i=>i.Slot==slot && i.ItemId==490706254))
            {
                await SendAsync(stream,s,1,op,Packets.Fail(20),"wedding-ring-expired1030");
                await ActivityFeedbackAsync(stream,s,"婚戒升级券 (1阶段) 已于 2020 年 6 月 5 日到期，未扣升级券。");
                return;
            }
            if (!GoodsReplay(s,row.Id,op,key) &&
                _store.UpgradeWeddingRing(row,slot,key[4]) is {} saved)
            {
                GoodsReplay(s,row.Id,op,key,true);
                ApplyTicketRow(s,saved);
                await SendAsync(stream,s,1,op,new byte[]{1,0,0,0,0,CharStore.WeddingRing(saved)},"wedding-ring1030");
                await SendCraftChangesAsync(stream,s,row);
                await ActivityFeedbackAsync(stream,s,"婚戒升级成功，双方婚戒已同步。");
                return;
            }
        }
        await SendAsync(stream,s,1,op,Packets.Fail(20),"wedding-ring-denied1030");
        if (CurrentPlayer(s)) await ActivityFeedbackAsync(stream,s,
            "请检查婚姻状态、双方婚戒阶段和升级券。只能使用当前阶段对应的升级券，未扣道具。");
    }
}
