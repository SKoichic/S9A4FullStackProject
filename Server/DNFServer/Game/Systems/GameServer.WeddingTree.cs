using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class CharStore
{
    // decoration/coupletree.etc. The second and third seeds are not consecutive.
    private sealed record WeddingCrop(uint Kind,uint Expires,int Growth,string Day,int Watered);

    private static bool TryWeddingCrop(JsonObject a,JsonObject b,DateTimeOffset now,out WeddingCrop crop)
    {
        crop=null;
        if (a.ContainsKey("wedding_tree")!=b.ContainsKey("wedding_tree")) return false;
        if (!a.ContainsKey("wedding_tree")) return true;
        if (!JsonNode.DeepEquals(a["wedding_tree"],b["wedding_tree"]) ||
            a["wedding_tree"] is not JsonArray data || data.Count!=5 ||
            data[0] is not JsonValue kind || !kind.TryGetValue<uint>(out uint tree) || tree is <1 or >3 ||
            data[1] is not JsonValue end || !end.TryGetValue<uint>(out uint expires) || expires==0 ||
            data[2] is not JsonValue value || !value.TryGetValue<int>(out int growth) || growth is <0 or >30 ||
            growth%10!=0 || data[3] is not JsonValue day || !day.TryGetValue<string>(out string stamp) ||
            stamp==null || stamp.Length!=8 || !stamp.All(char.IsAsciiDigit) ||
            data[4] is not JsonValue water || !water.TryGetValue<int>(out int used) || used is <0 or >2)
            return false;
        string today=FatigueRules.FatigueDay(now);
        if (string.CompareOrdinal(stamp,today)>0) return false;
        crop=new(tree,expires,growth,today,stamp==today?used:0);
        return true;
    }

    internal byte[] WeddingTreeInfo(CharRow row,DateTimeOffset now)
    {
        if (!WeddingMarried(row) || WeddingPartner(row) is not {} partner ||
            !TryWeddingCrop(JsonNode.Parse(row.StateJson)!.AsObject(),
                JsonNode.Parse(partner.StateJson)!.AsObject(),now,out var crop) || crop==null)
            return new byte[13];
        var data=new List<byte>(13);
        Wire.PutU32(data,crop.Kind);
        Wire.PutU32(data,crop.Expires);
        Wire.PutU32(data,(uint)crop.Growth);
        data.Add((byte)crop.Watered);
        return data.ToArray();
    }

    internal AuctionEdit[] PlanWeddingTree(CharRow row,ushort op,int slot,uint item,DateTimeOffset now,
        out string reason)
    {
        reason="请确认双方婚姻和爱情树状态，未扣物品。";
        if (PostgresUp || !WeddingMarried(row) || WeddingPartner(row) is not {} partner) return null;
        var a=JsonNode.Parse(row.StateJson)!.AsObject();
        var b=JsonNode.Parse(partner.StateJson)!.AsObject();
        if (!TryWeddingCrop(a,b,now,out var tree)) return null;
        if (op==1042)
        {
            reason="请先空出花圃，再选择爱情树种子。";
            uint kind=item switch {10002766=>1u,10002768=>2u,10002767=>3u,_=>0u};
            if (kind==0 || tree!=null) return null;
            tree=new(kind,checked((uint)now.AddDays(30).ToUnixTimeSeconds()),0,FatigueRules.FatigueDay(now),0);
        }
        else
        {
            reason="花圃中没有爱情树。";
            if (tree==null) return null;
            reason="爱情树已过期，请先清理花圃。";
            if (op!=1045 && now.ToUnixTimeSeconds()>=tree.Expires) return null;
            if (op==1043)
            {
                reason="爱情树已成熟，请先收获。";
                if (tree.Growth>=30) return null;
                reason="爱情树今天已经浇水两次。";
                if (tree.Watered>=2) return null;
                reason="请选用爱情树专用的水壶。";
                int added=item switch {10002765=>10,10002905=>20,_=>0};
                if (added==0) return null;
                tree=tree with {Growth=Math.Min(30,tree.Growth+added),Watered=tree.Watered+1};
            }
            else if (op is 1044 or 1045)
            {
                reason="爱情树还没成熟，请先浇水。";
                if (op==1044 && tree.Growth<30) return null;
                tree=null; // C1045 explicitly clears the crop, without harvesting.
            }
            else return null;
        }
        string next;
        if (tree!=null)
        {
            var inv=GetInventory(row);
            reason="请核对种子或水壶所在格和锁定状态，未扣物品。";
            if (inv.Count(i=>i.Slot==slot)!=1 || !AllowedBagPosition(row,item,slot) ||
                LockedForCraft(a,slot) || !ConsumeCraft(inv,slot,item,1) ||
                (!inv.Any(i=>i.Slot==slot) && !ClearBagPosition(a,row,slot,false))) return null;
            a["wedding_tree"]=new JsonArray(tree.Kind,tree.Expires,tree.Growth,tree.Day,tree.Watered);
            b["wedding_tree"]=a["wedding_tree"]!.DeepClone();
            if (WriteReceivedItems(row,a.ToJsonString(),inv) is not {} state) return null;
            next=DropMissingSwitchItems(row,state);
        }
        else
        {
            a.Remove("wedding_tree");
            b.Remove("wedding_tree");
            next=a.ToJsonString();
        }
        reason="爱情树状态发生变化，请重新打开花圃。";
        return [new(row,row with {StateJson=next}),new(partner,partner with {StateJson=b.ToJsonString()})];
    }

    internal bool SaveWeddingTree(AuctionEdit[] edits) =>
        SaveMiangParty([edits[0].Before,edits[1].Before],[edits[0].After,edits[1].After]);
}

public sealed partial class GameServer
{
    private bool AtWeddingTree(GameSession s) =>
        WeddingAccess(s) && s.Town==WeddingCN.Home && s.Area==0 && s.PartyId==0 &&
        Math.Abs((long)s.X-799)<=150 && Math.Abs((long)s.Y-295)<=100;

    private static (uint Item,uint Count) WeddingFruit()
    {
        // [reward] for all three tree indices totals 100000.
        int roll=RandomNumberGenerator.GetInt32(100000);
        return roll switch
        {
            <40000 => (10002609u,2u),
            <80000 => (10002901u,2u),
            <90000 => (10002758u,1u),
            <95000 => (10002609u,3u),
            <99000 => (10002901u,5u),
            _ => (10002609u,5u)
        };
    }

    private async Task WeddingTreeAsync(Stream stream,GameSession s,ushort op,byte[] body)
    {
        async Task Deny(string why)
        {
            // The native tree callback reads a signed status even for a refused action.
            // A nonzero result releases the action and must not play the success callback.
            await SendAsync(stream,s,1,op,new byte[]{1,255,255,255,255},"wedding-tree-denied");
            if (CurrentPlayer(s)) await ActivityFeedbackAsync(stream,s,why);
        }
        bool spend=op is 1042 or 1043;
        if (body.Length!=(spend?19:0) || s.Selected is not {} row || !AtWeddingTree(s))
        {
            await Deny("请在自己的婚房中走到爱情树花圃旁操作。");
            return;
        }
        var key=spend?body.AsSpan(13,6).ToArray():Array.Empty<byte>();
        int slot=spend?BitConverter.ToUInt16(key,0):-1;
        uint item=spend?BitConverter.ToUInt32(key,2):0u;
        if (GoodsReplay(s,row.Id,op,key))
        {
            await Deny("这次花圃操作已经完成，请勿重复操作。");
            return;
        }

        string reason="爱情树状态已变化，请重新打开花圃。";
        CharRow saved=null;
        uint reward=0,count=0;
        if (op==1044)
        {
            var state=await EnsureAuctionStateAsync();
            await _auctionLock.WaitAsync();
            try
            {
                if (s.Selected==row && AtWeddingTree(s) &&
                    _store.PlanWeddingTree(row,op,slot,item,DateTimeOffset.UtcNow,out reason) is {} edits)
                {
                    // One shared crop. Queue a copy for each actual partner with the same
                    // durable change key as the two character edits that clear the crop.
                    var change=BeginAuctionChange(state);
                    (reward,count)=WeddingFruit();
                    foreach (var edit in edits)
                        QueueAuctionMail(change.Added,edit.Before.Id,edit.Before.AccountId,"云清",
                            "爱情树收获礼物","你们的爱情树已经成熟，请收下这份礼物。",0,0,[(reward,count)]);
                    if (change.Added.Mails.Count==2 && change.Added.Mails.All(m=>m.ExpiresAt>m.CreatedAt) &&
                        CommitAuctionChange(state,change,edits)) saved=edits[0].After;
                    else reason="收获和奖励邮件未能一起保存，请重新打开花圃。";
                }
            }
            finally { _auctionLock.Release(); }
        }
        else if (_store.PlanWeddingTree(row,op,slot,item,DateTimeOffset.UtcNow,out reason) is {} plan &&
            _store.SaveWeddingTree(plan)) saved=plan[0].After;

        if (saved==null)
        {
            await Deny(reason);
            if (s.Selected==row && AtWeddingTree(s))
                await SendAsync(stream,s,0,1003,_store.WeddingTreeInfo(row,DateTimeOffset.UtcNow),"wedding-tree-sync");
            return;
        }
        GoodsReplay(s,row.Id,op,key,true);
        ApplyTicketRow(s,saved);
        await SendAsync(stream,s,1,op,new byte[]{1,0,0,0,0},"wedding-tree-ok");
        if (spend) await SendCraftChangesAsync(stream,s,row);
        await SendAsync(stream,s,0,1003,_store.WeddingTreeInfo(saved,DateTimeOffset.UtcNow),"wedding-tree1003");
        if (op==1044)
        {
            var prize=new List<byte>();
            Wire.PutU16(prize,1);
            Wire.PutU32(prize,reward);
            Wire.PutU32(prize,count);
            await SendAsync(stream,s,0,1005,prize.ToArray(),"wedding-harvest1005");
            await AlarmMailboxAsync(saved.Id);
            await ActivityFeedbackAsync(stream,s,"爱情树收获成功，双方可分别登录收取奖励邮件。");
        }
    }
}
