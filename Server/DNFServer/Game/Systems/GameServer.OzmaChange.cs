#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class CharStore
{
    // C874. A native transformation is a single exchange. The ticket decides
    // its output group. The client must also identify the original item.
    internal CharRow? ConvertOzmaPiece(CharRow before,int slot,uint item,int payment,out string reason)
    {
        var started=DateTimeOffset.UtcNow;
        reason="请核对装备和变换器的格子。";
        var inv=GetInventory(before);
        long ticket=inv.FirstOrDefault(i=>i.Slot==payment).ItemId;
        var pool=OzmaChange.Pool(ticket,item);
        if(PostgresUp || before.Level<1 || slot==payment || pool.Length==0 || !AllowedBagPosition(before,ticket,payment) ||
            !AllowedBagPosition(before,item,slot) || !inv.Contains((slot,item,1L)))return null;
        reason="请选择未登记、未融合的可变换装备，百变怪和限时装备不可转换。";
        var support=SkillSwitchCN.Read(before);
        if(support==null || support.Parts.Any(p=>p.List==0 && p.Slot==slot))return null;
        var old=GetCraftState(before).GetValueOrDefault(slot)??new CraftState(item);
        bool ozma=ticket is 10325816 or >=10325828 and <=10325832 or 10325843;
        if(ozma)
        {
            if(!CompoundSource(before,slot,item,imported:true))return null;
        }
        else
        {
            if(old.Item!=item || old.PurifiedSoul || old.PrivilegeLease!=0 || old.Inherited ||
                old.GrowthUntil!=0 || old.Fusion!=null || !string.IsNullOrEmpty(old.Myth) ||
                !string.IsNullOrEmpty(old.Gems) || GetChangeAbility(before).ContainsKey(slot) ||
                GetUnsealed(before).ContainsKey(slot) || PcRoomRental.IsRental(item) ||
                PrivilegeRentals.Contains(item) || ticket==490708136 && old.NoEpicExchange)return null;
            // Two cash variants explicitly clear player upgrades. The raid
            // set changers have no such rule. Never erase work on the latter.
            if(!OzmaChange.ResetWork(ticket) &&
               (old.Type!=0 || old.Value!=0 || old.Upgrade!=0 || old.Forge!=0 || old.EnchantCard!=0 ||
                old.EnchantStage!=0 || old.Emblems is {Length:>0} || old.Reinforce11!=0 || old.Reinforce12!=0))
                return null;
        }
        reason="装备或变换器已锁定，或物品已经发生变化。";
        var root=PrepareBagRemoval(before,[(0u,slot,item,1L),(0u,payment,ticket,1L)],out var bag);
        if(root==null)return null;
        uint output=OzmaChange.Draw(ticket,pool);
        string? opt=ozma ? EpicChoiceCN.OzmaOption(OzmaChange.Basic(output),true) : "";
        reason="无法保存变换结果，原装备和变换器已保留。";
        if(output==0 || opt==null || !AllowedBagPosition(before,output,slot))return null;
        bag.Add((slot,output,1L));
        string? state=WriteReceivedItems(before,root.ToJsonString(),bag);
        if(state==null || CrossedBagExpiry(before,started,bag) ||
           CrossedBagExpiry(before,started,[(payment,ticket,1L)]))return null;
        // WriteReceivedItems treats a matching id in the same slot as
        // unchanged. It can be a fresh roll of this very template.
        if(output==item && RepairCatalog.MaxDurability((int)output) is >0 and var maximum)
            state=WithDurability(state,slot,maximum);
        var marks=GetCraftState(before with {StateJson=state});
        var next=OzmaChange.ResetWork(ticket)
            ? new CraftState(output,NoDisassembly:old.NoDisassembly,NoEpicExchange:old.NoEpicExchange,BoundByWear:old.BoundByWear)
            : old with {Item=output,Emblems=null,Myth=opt};
        marks[slot]=next;
        state=WithCraftState(state,marks);
        var check=before with {StateJson=state};
        var after=GetInventory(check);
        if(!after.OrderBy(i=>i.Slot).SequenceEqual(bag.OrderBy(i=>i.Slot)) ||
            GetCraftState(check).GetValueOrDefault(slot)!=next ||
            inv.Where(i=>i.ItemId==ticket).Sum(i=>i.Count)-after.Where(i=>i.ItemId==ticket).Sum(i=>i.Count)!=1)
            return null;
        return CommitCharacterState(before,state);
    }

    // C1847, window 2144. The group is chosen, the result is not.
    // Each of the three ingredients is a separate equipment instance.
    internal CharRow? RecycleSiroco(CharRow before,ushort[] slots,int payment,ushort choice,out uint result)
    {
        result=0;
        const long ticket=EpicChoiceCN.Reincarnation;
        var started=DateTimeOffset.UtcNow;
        var pool=OzmaChange.SirocoSet(choice);
        if(PostgresUp || before.Level<1 || pool.Length!=3 || slots.Length!=3 ||
           slots.Distinct().Count()!=3 || slots.Any(n=>n==payment) ||
           !AllowedBagPosition(before,ticket,payment))return null;
        var inv=GetInventory(before);
        var support=SkillSwitchCN.Read(before);
        if(support==null || support.Parts.Any(p=>p.List==0 && slots.Any(n=>n==p.Slot)))return null;
        var states=GetCraftState(before);
        var abilities=GetChangeAbility(before);
        var seals=GetUnsealed(before);
        var take=new List<(uint,int,long,long)>{(0,payment,ticket,1)};
        foreach(int slot in slots)
        {
            var gear=inv.FirstOrDefault(i=>i.Slot==slot);
            if(gear.Count!=1 || !EpicChoiceCN.SirocoInput(gear.ItemId) ||
               !AllowedBagPosition(before,gear.ItemId,slot) ||
               abilities.ContainsKey(slot) || seals.ContainsKey(slot))return null;
            var mark=states.GetValueOrDefault(slot)??new CraftState(gear.ItemId);
            // The original box resets grade, upgrade, amplification and card.
            // Do not use a quest, fused, rented or registered copy as a source.
            if(mark.Item!=gear.ItemId || mark.PurifiedSoul || mark.NoDisassembly || mark.NoEpicExchange ||
               mark.Fusion!=null || mark.Inherited || mark.GrowthUntil!=0 || mark.PrivilegeLease!=0 ||
               mark.Emblems is {Length:>0} || !string.IsNullOrEmpty(mark.Gems) ||
               !string.IsNullOrEmpty(mark.Myth) || mark.Forge!=0)return null;
            take.Add((0,slot,gear.ItemId,1));
        }
        var root=PrepareBagRemoval(before,take,out var bag);
        if(root==null)return null;
        int target=slots[0];
        uint output=pool[RandomNumberGenerator.GetInt32(pool.Length)];
        if(!AllowedBagPosition(before,output,target))return null;
        bag.Add((target,output,1));
        string? state=WriteReceivedItems(before,root.ToJsonString(),bag);
        if(state==null || CrossedBagExpiry(before,started,inv))return null;
        // An input of the selected set can be drawn again. It is still a
        // new copy, including when it lands in the same physical slot.
        if(RepairCatalog.MaxDurability((int)output) is >0 and var maximum)
            state=WithDurability(state,target,maximum);
        int percent=RandomNumberGenerator.GetInt32(101);
        var fresh=new CraftState(output,Quality:percent==100?999999998u:999999893u+(uint)percent);
        var marks=GetCraftState(before with {StateJson=state});
        marks[target]=fresh;
        state=WithCraftState(state,marks);
        var staged=before with {StateJson=state};
        var after=GetInventory(staged);
        var savedMarks=GetCraftState(staged);
        if(!after.OrderBy(i=>i.Slot).SequenceEqual(bag.OrderBy(i=>i.Slot)) ||
           savedMarks.GetValueOrDefault(target)!=fresh || savedMarks.ContainsKey(slots[1]) ||
           savedMarks.ContainsKey(slots[2]) ||
           inv.Where(i=>i.ItemId==ticket).Sum(i=>i.Count)-after.Where(i=>i.ItemId==ticket).Sum(i=>i.Count)!=1 ||
           inv.Count(i=>EpicChoiceCN.SirocoInput(i.ItemId))-after.Count(i=>EpicChoiceCN.SirocoInput(i.ItemId))!=2)
            return null;
        var saved=CommitCharacterState(before,state);
        if(saved!=null)result=output;
        return saved;
    }

    // C1902. Three units can be taken from one or more real stacks. Repeated
    // slots are aggregated before applying the common lock and count checks.
    internal CharRow? ConvertOzmaPatterns(CharRow before,byte[] body,out ushort slot,out uint item)
    {
        slot=0;item=0;
        var started=DateTimeOffset.UtcNow;
        if(PostgresUp || body.Length!=12 || BitConverter.ToUInt32(body,6)!=0)return null;
        int payment=BitConverter.ToUInt16(body,10);
        const long ticket=490021213;
        if(!AllowedBagPosition(before,ticket,payment))return null;
        var inv=GetInventory(before);
        var take=new List<(uint,int,long,long)>{(0,payment,ticket,1)};
        var sources=new[]{BitConverter.ToUInt16(body,0),BitConverter.ToUInt16(body,2),BitConverter.ToUInt16(body,4)};
        foreach(var group in sources.GroupBy(n=>n))
        {
            long id=inv.FirstOrDefault(i=>i.Slot==group.Key).ItemId;
            if(id is not (490021205 or 490021206 or 490021207) ||
                !AllowedBagPosition(before,id,group.Key))return null;
            take.Add((0,group.Key,id,group.Count()));
        }
        var root=PrepareBagRemoval(before,take,out var bag);
        if(root==null)return null;
        uint target=(uint)RandomNumberGenerator.GetInt32(490021205,490021208);
        if(!PlaceInBag(before,bag,target,1,out var gain))return null;
        string? state=WriteReceivedItems(before,root.ToJsonString(),bag);
        if(state==null || CrossedBagExpiry(before,started,bag))return null;
        var check=GetInventory(before with {StateJson=state});
        foreach(long id in new long[]{ticket,490021205,490021206,490021207})
            if(inv.Where(i=>i.ItemId==id).Sum(i=>i.Count)-take.Where(i=>i.Item3==id).Sum(i=>i.Item4)+
                (target==id?1:0)!=check.Where(i=>i.ItemId==id).Sum(i=>i.Count))return null;
        slot=checked((ushort)gain.Slot);
        item=target;
        return CommitCharacterState(before,state);
    }
}

public sealed partial class GameServer
{
    private bool RaidConverterReady(GameSession s,long ticket,int slot) =>
        PortableEquipmentReady(s,ticket,slot) &&
        (ticket is 490021213 or EpicChoiceCN.Reincarnation or 490708136 or 490709184 || !DestinyCN.AtInn(s));

    // Opening the form is never a debit. C874/C1937/C1847/C1902 independently
    // recheck the current bag, the real payment slot and the selected item.
    private async Task<bool> TryOpenRaidConverterAsync(Stream stream,GameSession s,long ticket,ushort slot,byte[] body)
    {
        if(ticket is not (490021213 or EpicChoiceCN.Reincarnation) &&
           !OzmaChange.RandomTool(ticket) && !EpicChoiceCN.ChoiceTool(ticket))return false;
        if(!RaidConverterReady(s,ticket,slot))
        {
            await SendAsync(stream,s,1,44,Packets.Fail(20),"raid-change-unavailable44");
            return true;
        }
        await SendGrowthUseAckAsync(stream,s,slot,ticket,body);
        await SendGrowthSupplyAsync(stream,s,slot,ticket);
        return true;
    }

    private async Task HandleOzmaChangeAsync(Stream stream,GameSession s,byte[] body)
    {
        var before=s.Selected;
        CharRow? saved=null;
        string reason="请在普通城镇选择原装备和对应的变换器。";
        bool repeat=before!=null && GoodsReplay(s,before.Id,874,body);
        ushort slot=0;
        // 0x390E96, 0x395EC6. The fields are list, slot, original item, ticket slot.
        if(!repeat && body.Length==9 && body[0]==0 && before!=null && StandardEquipmentTown(s))
        {
            slot=BitConverter.ToUInt16(body,1);
            ushort payment=BitConverter.ToUInt16(body,7);
            long ticket=CharStore.GetInventory(before).FirstOrDefault(i=>i.Slot==payment).ItemId;
            if(OzmaChange.RandomTool(ticket) && RaidConverterReady(s,ticket,payment))
                saved=_store.ConvertOzmaPiece(before,slot,BitConverter.ToUInt32(body,3),payment,out reason);
        }
        if(saved==null || before==null)
        {
            await SendAsync(stream,s,1,874,Packets.Fail(22),"ozma-change-denied");
            if(repeat)return;
            if(before!=null)await ActivityFeedbackAsync(stream,s,reason);
            return;
        }
        GoodsReplay(s,saved.Id,874,body,true);
        ApplyTicketRow(s,saved);
        await SendCraftChangesAsync(stream,s,before);
        // No secondary choice window. The receiver obtains the new row by slot.
        await SendAsync(stream,s,1,874,[1,0,0,..BitConverter.GetBytes(slot)],"ozma-change");
    }

    // 00959F73..00959FF7. Three U16 slots, the real ticket slot and
    // combo-box value 1..5 follow a 13-byte prefix. Value 0 belongs to
    // the other native window (424) and must not spend this ticket.
    private async Task HandleEpicConverterAsync(Stream stream,GameSession s,byte[] body)
    {
        const ushort op=1847;
        var frame=body;
        if(body.Length==23)body=body[13..];
        var before=s.Selected;
        if(body.Length==10 && before!=null && !GoodsReplay(s,before.Id,op,frame))
        {
            ushort[] slots=[BitConverter.ToUInt16(body,0),BitConverter.ToUInt16(body,2),BitConverter.ToUInt16(body,4)];
            ushort payment=BitConverter.ToUInt16(body,6),choice=BitConverter.ToUInt16(body,8);
            if(RaidConverterReady(s,EpicChoiceCN.Reincarnation,payment) &&
               _store.RecycleSiroco(before,slots,payment,choice,out var item) is {} saved)
            {
                GoodsReplay(s,saved.Id,op,frame,true);
                ApplyTicketRow(s,saved);
                await SendCraftChangesAsync(stream,s,before,slots[0]);
                // 02FECC58..02FECD77. The client looks up the new row by slot.
                await SendAsync(stream,s,1,op,[1,..BitConverter.GetBytes(slots[0]),
                    ..BitConverter.GetBytes(item),..BitConverter.GetBytes(choice)],"siroco-set-converter");
                return;
            }
        }
        await SendAsync(stream,s,1,op,Packets.Fail(20),"siroco-set-denied");
    }

    private async Task HandleOzmaPatternsAsync(Stream stream,GameSession s,byte[] body)
    {
        // 009BDD0B sends a 25-byte block inside the outer frame. The three
        // u16 slots start at +13. The store still accepts exactly 12 bytes.
        var frame=body;
        if(body.Length==25)body=body[13..];
        var before=s.Selected;
        bool repeat=before!=null && GoodsReplay(s,before.Id,1902,frame);
        ushort slot=0;uint item=0;
        var saved=!repeat && before!=null && StandardEquipmentTown(s)
            ? _store.ConvertOzmaPatterns(before,body,out slot,out item) : null;
        if(saved==null || before==null)
        {
            await SendAsync(stream,s,1,1902,Packets.Fail(20),"ozma-pattern-denied");
            if(repeat)return;
            if(before!=null)await ActivityFeedbackAsync(stream,s,"请在普通频道城镇使用黑色大地纹样变换器，放入3个未锁定的纹样。");
            return;
        }
        GoodsReplay(s,saved.Id,1902,frame,true);
        ApplyTicketRow(s,saved);
        await SendCraftChangesAsync(stream,s,before);
        await SendAsync(stream,s,1,1902,[1,..BitConverter.GetBytes(slot),..BitConverter.GetBytes(item),3],"ozma-pattern");
    }
}
