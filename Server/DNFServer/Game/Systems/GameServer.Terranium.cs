#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace FreshRoot;

// tradingsystem.etc [item list] and [shop item], 10158700/10158964.stk.
// The CN client truncates each unit price (6666 * 1.25f) before multiplying by quantity.
internal static class TerraniumCN
{
    internal const int Stone=10158700, Refined=10158964, Ore=10312876;
    internal const int BuyGold=8332, SellGold=6666, DailyBuy=2800, DailySell=80;
    internal readonly record struct Used(int Bought,int Sold);
}

public sealed partial class CharStore
{
    private const string TerraniumDay="earring_trade_day", TerraniumBought="earring_trade_count",
        TerraniumSold="terranium_sale_count";

    private static TerraniumCN.Used ReadTerranium(JsonObject state,string day)
        => state[TerraniumDay]?.GetValue<string>()==day
            ? new(Math.Clamp(state[TerraniumBought]?.GetValue<int>()??0,0,TerraniumCN.DailyBuy),
                  Math.Clamp(state[TerraniumSold]?.GetValue<int>()??0,0,TerraniumCN.DailySell))
            : default;

    private TerraniumCN.Used AccountTerranium(CharRow row,string day)
    {
        int bought=0, sold=0;
        foreach(var chr in _file.Characters)
        {
            if(chr.AccountId!=row.AccountId ||
                !chr.StateJson.Contains("\"earring_trade_day\"",StringComparison.Ordinal)) continue;
            var count=ReadTerranium(JsonNode.Parse(chr.StateJson)!.AsObject(),day);
            bought+=count.Bought;
            sold+=count.Sold;
        }
        return new(bought,sold);
    }

    internal TerraniumCN.Used TerraniumUsage(CharRow row)
    {
        lock(_gate) return AccountTerranium(row,FatigueRules.FatigueDay(DateTimeOffset.UtcNow));
    }

    // Called under _gate. The caller commits the tentative counters with bag and wallet.
    private bool ReserveTerranium(CharRow row,JsonObject state,int buy,int sell)
    {
        if(buy is <0 or >TerraniumCN.DailyBuy || sell is <0 or >TerraniumCN.DailySell) return false;
        var day=FatigueRules.FatigueDay(DateTimeOffset.UtcNow);
        var account=AccountTerranium(row,day);
        if(account.Bought+buy>TerraniumCN.DailyBuy || account.Sold+sell>TerraniumCN.DailySell) return false;
        var own=ReadTerranium(state,day);
        state[TerraniumDay]=day;
        state[TerraniumBought]=own.Bought+buy;
        state[TerraniumSold]=own.Sold+sell;
        return true;
    }

    private bool CurrentTerraniumRow(CharRow row)
        => !PostgresUp && _file.Characters.Any(c=>c.Id==row.Id && c.AccountId==row.AccountId &&
            c.StateJson==row.StateJson);

    internal NpcBuyResult? ExchangeTerranium(CharRow row,uint item,uint qty,byte mode)
    {
        bool raw=item==TerraniumCN.Stone;
        if(qty==0 || (raw ? mode is not (1 or 2) || qty>TerraniumCN.DailyBuy
                         : item!=TerraniumCN.Refined || mode!=0 || qty>int.MaxValue/10)) return null;
        int n=(int)qty;
        int input=raw ? mode==1 ? 0 : TerraniumCN.Ore : TerraniumCN.Stone;
        int units=raw ? mode==1 ? TerraniumCN.BuyGold : 1 : 10;
        lock(_gate)
        {
            if(!CurrentTerraniumRow(row))return null;
            var started=DateTimeOffset.UtcNow;
            var state=JsonNode.Parse(row.StateJson)!.AsObject();
            var inv=GetInventory(row);
            if(inv.Any(i=>i.Count<=0) || inv.Select(i=>i.Slot).Distinct().Count()!=inv.Count ||
                inv.Any(i=>(i.ItemId==item || i.ItemId==input) &&
                    !AllowedBagPosition(row,i.ItemId,i.Slot)))return null;
            // ConsumeQuestItems skips locked material stacks. PlaceInBag also
            // skips locked targets, so an unrelated locked copy does not block trade.
            if(raw && !ReserveTerranium(row,state,n,0))return null;
            int gold=GetGold(row);
            if(!ConsumeQuestItems(row,inv,[input,n*units],ref gold))return null;
            foreach(var prior in GetInventory(row))
                if(!inv.Any(i=>i.Slot==prior.Slot) && !ClearBagPosition(state,row,prior.Slot,false))return null;
            if(!PlaceInBag(row,inv,item,n,out var added) || LockedForCraft(state,added.Slot))return null;
            state["gold"]=gold;
            var json=WriteReceivedItems(row,state.ToJsonString(),inv);
            if(json==null || CrossedBagExpiry(row,started,inv) || CommitCharacterState(row,json) is not {} saved)return null;
            return new(saved,added.Slot,item,added.Count);
        }
    }

    internal CharRow? SellTerranium(CharRow row,IReadOnlyList<(byte List,ushort Slot,uint Count)> lines)
    {
        lock(_gate)
        {
            if(!CurrentTerraniumRow(row) || lines.Count==0)return null;
            int qty=0, gold=GetGold(row);
            var inv=GetInventory(row);
            var state=JsonNode.Parse(row.StateJson)!.AsObject();
            var seen=new HashSet<ushort>();
            foreach(var (list,slot,count) in lines)
            {
                if(list!=0 || !seen.Add(slot) || count==0 || count>TerraniumCN.DailySell-qty ||
                    inv.Count(i=>i.Slot==slot)!=1 || LockedForCraft(state,slot) ||
                    !AllowedBagPosition(row,TerraniumCN.Stone,slot))return null;
                int index=inv.FindIndex(i=>i.Slot==slot);
                var entry=inv[index];
                if(entry.ItemId!=TerraniumCN.Stone || entry.Count<count)return null;
                qty+=(int)count;
                if(entry.Count>count) inv[index]=(slot,entry.ItemId,entry.Count-count);
                else
                {
                    inv.RemoveAt(index);
                    if(!ClearBagPosition(state,row,slot,false))return null;
                }
            }
            int credit=qty*TerraniumCN.SellGold;
            if(gold>int.MaxValue-credit || !ReserveTerranium(row,state,0,qty))return null;
            state["gold"]=gold+credit;
            var json=WriteReceivedItems(row,state.ToJsonString(),inv);
            return json==null ? null : CommitCharacterState(row,json);
        }
    }
}


public sealed partial class GameServer
{
    private sealed record TerraniumWindow(int Character,string Account,uint Npc,string Day);
    private readonly ConditionalWeakTable<GameSession,TerraniumWindow> _terraniumWindows=new();

    private bool AtTerranium(GameSession s,uint npc)
    {
        if(s.Phase!="Town" || s.SpecialRunKind!=0 || !CurrentPlayer(s) || s.Selected is not {} row ||
           s.Account!=row.AccountId)return false;
        bool Near(int x,int y,int extraY=0)=>Math.Abs((long)s.X-x)<=180 && Math.Abs((long)s.Y-y)<=100+extraY;
        bool Done(uint id)=>CharStore.GetCompletedQuests(row).Contains(id);
        // 29122/29123 are travel flags, never business quests. Use C36's live
        // eligibility for the matching area. A cached bit cannot open the shop.
        bool Road()=>QuestCatalog.RoadAllowed(row,AccelerationRoadStage(s,row),s.Town,s.Area);
        // Each town MAP [NPC] entry begins with its NPC number, then facing, X, Y, Z.
        // Do not enable the retired Luke channel (459) or event 10005 (400001105).
        return npc switch
        {
            618=>s.Town==38 && s.Area==0 && row.Level>=1 && LoginChannelType(s)==22 && Near(2062,160),
            624=>s.Town==57 && s.Area==1 && row.Level>=90 && IsSpecialChannel(s,115) && Done(8672) && Near(862,315),
            400001000=>s.Town==59 && s.Area==1 && row.Level>=95 && IsSpecialChannel(s,114) && Near(1159,199),
            326=>s.Town==19 && s.Area==1 && row.Level>=100 && IsAntonChannel(s) && Near(1048,180),
            609=>s.Town==54 && s.Area<=1 && row.Level>=90 &&
                 (Done(5936) || s.Area==1 && Road()) && Near(863,82,30),
            476=>s.Town==31 && s.Area==3 && row.Level>=87 && (Done(4840) || Road()) && Near(873,200,30),
            100000270=>s.Town==60 && s.Area==1 && row.Level>=93 && (Done(6201)||Done(6212)) && Near(1030,190),
            _=>false
        };
    }

    private bool HasTerraniumWindow(GameSession s,uint npc,uint shop)
        => shop==uint.MaxValue && AtTerranium(s,npc) && s.Selected is {} row &&
            _terraniumWindows.TryGetValue(s,out var win) && win.Npc==npc && win.Character==row.Id &&
            win.Account==row.AccountId && win.Day==FatigueRules.FatigueDay(DateTimeOffset.UtcNow);

    private static byte[] TerraniumLimits(TerraniumCN.Used used)
    {
        var b=new List<byte>{1};
        // C707: character buys, character sales, account buys, account sales.
        foreach(int count in new[]{0,0,used.Bought,used.Sold})
        {
            Wire.PutU32(b,count>0 ? 1u : 0u);
            if(count>0){ Wire.PutU32(b,TerraniumCN.Stone); Wire.PutU32(b,(uint)count); }
        }
        return b.ToArray();
    }

    // C707 是通用 NPC 商店限购查询（body=U32 NPC id），不是时空石专属：
    // 客户端点 NPC 先发 C707 等 ACK 才开菜单/商店。此前非时空石 NPC 一律
    // 落 unknown 无回复，缇娜（2514 可见后）及熊猫/袖珍罐/像素/飞空艇/
    // 骑士/巴恩/探险迷妹/长老等有限购商店的 NPC 点了都没菜单。
    // ACK707 四组：角色买/角色卖/账号买/账号卖，每组 U32 笔数+(物品,已购)。
    // 本服限购皆账号级（Festival），故只填第三组；购买端仍各自验上限。
    internal static byte[] NpcShopCounts707(IReadOnlyList<(uint Item,int Quantity)> rows)
    {
        var b=new List<byte>{1};
        Wire.PutU32(b,0); Wire.PutU32(b,0);
        var sorted=rows.Where(r=>r.Item!=0 && r.Quantity>0).OrderBy(r=>r.Item).ToArray();
        Wire.PutU32(b,(uint)sorted.Length);
        foreach(var (item,quantity) in sorted){ Wire.PutU32(b,item); Wire.PutU32(b,(uint)quantity); }
        Wire.PutU32(b,0);
        return b.ToArray();
    }

    private static byte[] ShopLimitCounts707(Festival festival,int day)
    {
        // Period 三种值域互不重叠：活动期=0、日=FestivalDay、周=(day-3)/7。
        int week=(day-3)/7;
        var counts=new Dictionary<uint,int>();
        void Add(Dictionary<uint,ShopCount> source)
        {
            foreach(var (item,count) in source)
                if(count.Quantity>0 && (count.Period==0 || count.Period==day || count.Period==week))
                    counts[item]=Math.Max(counts.GetValueOrDefault(item),count.Quantity);
        }
        Add(festival.MayPurchases03);
        Add(festival.SidePurchases03);
        Add(festival.SanctuaryPurchases);
        Add(festival.Elder);
        Add(festival.DustCN.Shop);
        return NpcShopCounts707(counts.Select(kv=>(kv.Key,kv.Value)).ToArray());
    }

    private static byte[] TerraniumRates(uint npc)
    {
        // C885: no rotating additions. Fixed stock comes from [shop item].
        // The 64-byte table contains a count and three parallel arrays of five DWORDs.
        var b=new List<byte>{1};
        Wire.PutU32(b,npc);
        b.AddRange(new byte[124]);
        Wire.PutU32(b,1);
        foreach(uint value in new uint[]{TerraniumCN.Stone,TerraniumCN.BuyGold,TerraniumCN.SellGold})
        {
            Wire.PutU32(b,value); b.AddRange(new byte[16]);
        }
        return b.ToArray();
    }

    private async Task<bool> TryTerraniumAsync(Stream stream,GameSession s,ushort op,byte[] body)
    {
        if(op is 707 or 885)
        {
            uint npc=body.Length==4 ? BitConverter.ToUInt32(body) : 0;
            _terraniumWindows.Remove(s);
            // Even closed/unknown traders must end the previous window and
            // receive a refusal. Never carry an authorization into another stall.

            if(!AtTerranium(s,npc) || s.Selected is not {} row)
            {
                await SendAsync(stream,s,1,op,Packets.Fail(4),"terranium-location");
                return true;
            }
            // CN opens with C707 every time. Its per-NPC daily price cache may skip C885.
            _terraniumWindows.Add(s,new(row.Id,row.AccountId,npc,FatigueRules.FatigueDay(DateTimeOffset.UtcNow)));
            if(op==707)
                await SendAsync(stream,s,1,op,TerraniumLimits(_store.TerraniumUsage(row)),"terranium-limits707");
            else
                await SendAsync(stream,s,1,op,TerraniumRates(npc),"terranium-rates885");
            return true;
        }
        if(body.Length<4 || BitConverter.ToUInt32(body) is not (TerraniumCN.Stone or TerraniumCN.Refined))
            return false;
        var before=s.Selected;
        if (before!=null && body.Length==17 && GoodsReplay(s,before.Id,21,body))
        {
            await SendAsync(stream,s,1,21,Packets.Fail(Packets.NpcShopExplained),"terranium-replay21");
            await ActivityFeedbackAsync(stream,s,"这笔时空石交易已经完成，未重复扣除金币、材料或购买次数。");
            return true;
        }
        var result=before!=null && body.Length==17 &&
            HasTerraniumWindow(s,BitConverter.ToUInt32(body,12),BitConverter.ToUInt32(body,8))
            ? _store.ExchangeTerranium(before,BitConverter.ToUInt32(body),BitConverter.ToUInt32(body,4),body[16])
            : null;
        if(result==null)
        {
            await SendAsync(stream,s,1,21,Packets.Fail(Packets.NpcShopExplained),"terranium-rejected21");
            if(CurrentPlayer(s))await ActivityFeedbackAsync(stream,s,
                "时空石交易未扣款。请在对应交易窗口检查余额、材料、道具锁、材料栏和账号当日限购。");
            return true;
        }
        GoodsReplay(s,result.Row.Id,21,body,true);
        ApplyTicketRow(s,result.Row);
        var ack=new List<byte>{1};
        Wire.PutU32(ack,(uint)CharStore.GetGold(result.Row)); Wire.PutU32(ack,0); Wire.PutU32(ack,0);
        Wire.PutU32(ack,(uint)CharStore.GetCera(result.Row));
        ack.AddRange(Packets.UpdateItem14(result.Slot,result.Item,result.Count,
            CharStore.GetUnsealed(result.Row),CharStore.GetDurability(result.Row)).AsSpan(3).ToArray());
        ack.Add(0);
        await SendAsync(stream,s,1,21,ack.ToArray(),"terranium-buy21");
        await SendCraftChangesAsync(stream,s,before!);
        return true;
    }

    // HandleSellAsync has checked length, checksums and duplicate slots. Generic sale and
    // shortcut paths reject all stones, including mixed orders, even with another shop ID.
    private async Task<bool> TrySellTerraniumAsync(Stream stream,GameSession s,byte[] body,CharRow row,
        IReadOnlyList<(byte List,ushort Slot,uint Count)> items)
    {
        if(!CharStore.GetInventory(row).Any(i=>i.ItemId==TerraniumCN.Stone && items.Any(a=>a.Slot==i.Slot)))
            return false;
        if(!HasTerraniumWindow(s,BitConverter.ToUInt32(body),BitConverter.ToUInt32(body,4)) ||
           _store.SellTerranium(row,items) is not {} saved)
        {
            await SendAsync(stream,s,1,22,Packets.Fail(20),"terranium-rejected22");
            await ActivityFeedbackAsync(stream,s,"时空石未售出。请在交易窗口单独出售，检查道具锁和每日 80 个的账号额度。");
            return true;
        }
        GoodsReplay(s,row.Id,22,body,true);
        ApplyTicketRow(s,saved);
        var ack=new List<byte>{1};
        Wire.PutU32(ack,(uint)CharStore.GetGold(saved));
        Wire.PutU32(ack,(uint)items.Count);
        foreach(var (list,slot,count) in items)
        {
            ack.Add(list); Wire.PutU16(ack,slot); Wire.PutU32(ack,count);
        }
        await SendAsync(stream,s,1,22,ack.ToArray(),"terranium-sold22");
        await SendItemMain13Async(stream,s);
        return true;
    }
}

