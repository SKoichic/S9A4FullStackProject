#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Bag = System.Collections.Generic.List<(int Slot,long ItemId,long Count)>;

namespace FreshRoot;

internal static partial class EpicProductionCN
{
    internal const int MaxPoints=1380000, Weekly=7, Carbon=10163135;
    internal const string Key="epic_production";
    internal sealed record Machine(string Week="", int Used=0, int Target=0, int Charge=0,
        int SinceBig=0, int SpecialMade=0);
    internal sealed record Change(CharRow Row,byte[] Ack);
    internal readonly record struct Input(int Item,int Slot,int Count);

    internal static Machine? Read(CharRow row, DateTimeOffset now)
    {
        var week=CharStore.DungeonCountsWeek(now);
        var n=JsonNode.Parse(row.StateJson)?[Key];
        if(n==null)return new(week);
        Machine? state;
        try {state=n.Deserialize<Machine>();}
        catch(JsonException){return null;}
        if(state==null || state.Week==null || state.Used is <0 or >Weekly ||
           state.Charge is <0 or >=MaxPoints || state.SinceBig is <0 or >10 ||
           state.SpecialMade is <0 or >=int.MaxValue ||
           (state.Target==0 ? state.Charge!=0 : !Selectable(row.Job,state.Target))) return null;
        return string.CompareOrdinal(week,state.Week)>0 ? state with{Week=week,Used=0} : state;
    }

    // Client N1346 consumes a dword and 28 bytes. It compares +1D with
    // the weekly cap; this field is the number already processed.
    internal static byte[] Snapshot(CharRow row,Machine m)
    {
        var b=new byte[32];
        BitConverter.GetBytes(row.Id).CopyTo(b,0);
        BitConverter.GetBytes(m.Target==0?-1:m.Target).CopyTo(b,8);
        BitConverter.GetBytes(m.Charge).CopyTo(b,12);
        b[17]=(byte)m.Used;
        BitConverter.GetBytes(m.SpecialMade).CopyTo(b,20);
        return b;
    }

    internal static bool Pending(CharRow row,uint q) =>
        q is 10024 or 10026 && row.Level>=(q==10024 ? 55 : 85) &&
        CharStore.GetAcceptedQuests(row).Contains(q) && !CharStore.GetCompletedQuests(row).Contains(q)
        && QuestCatalog.RequirementsMet(row,q);
    internal static uint Remaining(CharRow row,uint q) =>
        Pending(row,q) && JsonNode.Parse(row.StateJson)?["quest_clear_counts"]?[q.ToString()]?.GetValue<int>()==1 ? 0u : 1u;

    internal static Input[]? Decode(ushort op,byte[] b)
    {
        if(op is 1409 or 1413)return b.Length==4 ? Array.Empty<Input>() : null;
        int off=op is 1410 or 1412 ? 4 : 0, width=op==1412 ? 12 : 8;
        if(op is not (1410 or 1411 or 1412) || b.Length<off+2)return null;
        int n=BitConverter.ToUInt16(b,off);
        off+=2;
        if(n<1 || n>(op==1412 ? 64 : op==1410 ? 2 : 3) || b.Length!=off+width*n)return null;
        var list=new Input[n];
        var slots=new HashSet<int>();
        for(int i=0;i<n;i++,off+=width)
        {
            int item=BitConverter.ToInt32(b,off),slot=BitConverter.ToInt32(b,off+4);
            int count=op==1412 ? BitConverter.ToInt32(b,off+8) : 1;
            if(item<=0 || count<=0 || !slots.Add(slot))return null;
            list[i]=new(item,slot,count);
        }
        return list;
    }

    // epicproductionability.etc groups 1 and 2 are sent as positions 0 and 1.
    // Only the 37 production weapons declare this two-option custom ability.
    internal static bool HasSlots(long item) =>
        item is >0 and <=int.MaxValue && Choices.Any(job=>Array.IndexOf(job,(int)item)>=0);
    internal static bool Option(int group,byte id) => group switch
    {
        0 => id is >=1 and <=4,
        1 => id is >=11 and <=22,
        _ => false
    };

    internal static bool Resealable(int item) =>
        EquipmentMetadata.WornSlot(item)==11 && EquipmentMetadata.Level(item) is >=70 and <=85 &&
        EquipmentMetadata.Rarity(item)==3 &&
        AccountCargoPolicy.Allows(item,false) && !AccountCargoPolicy.Allows(item,true);

    // The compulsory soul is added automatically by the machine, not
    // taken from an arbitrary slot chosen by the client.
    internal static int Produce(int level,int liquid,Input[] rows,Random rng,out int soul)
    {
        soul=0;
        switch(liquid)
        {
            case 10163130:
                long total=0;
                int smallest=int.MaxValue;
                foreach(var input in rows)
                {
                    int weight=Points(input.Item);
                    if(weight<=0 || input.Count>750)return 0;
                    total+=(long)weight*input.Count;
                    smallest=Math.Min(smallest,weight);
                }
                return total>=75000 && total-smallest<75000 ? 1 : 0;
            case 10163131 when level>=75:
                return rows.All(x=>x.Item is 3137 or 3141 or 3146 or 3150 or 3155 or 3160 &&
                        x.Count<=50) && rows.Sum(x=>x.Count)==50 ? 1 : 0;
            case 10163132 when level>=85 && rows is [{Item:var id, Count:1}] && Resealable(id):
                soul=10099774;
                return rng.Next(1000000)<300000 ? 4 : 3;
            case 10163133 when level>=86 && rows is [{Item:var special, Count:1}] && Special(special):
                return 1;
            case 10163134 when level>=86 && rows is [{Item:10163136, Count:1}]:
                soul=10099775;
                return 1;
            default:return 0;
        }
    }

    // 10022 发 800 个杂物。10023 制作一份时按所选材料的实际分值收料。
    internal static Input[]? OrdinaryQuestBatch(Input[] offered)
    {
        const int need=75000;
        long total=0;
        foreach(var part in offered)
        {
            int points=Points(part.Item);
            if(points<=0 || part.Count<=0)return null;
            total+=(long)points*part.Count;
            if(total>=2L*need)return null;
        }
        if(total<need)return null;

        // 先用任务杂物，差额优先由所选低分材料补足。
        var paid=new List<Input>();
        int remaining=need;
        foreach(var part in offered.OrderBy(i=>i.Item==10302667 ? 0 : 1).ThenBy(i=>Points(i.Item)))
        {
            int points=Points(part.Item);
            int count=Math.Min(part.Count,(remaining+points-1)/points);
            paid.Add(part with {Count=count});
            remaining-=points*count;
            if(remaining<=0)break;
        }
        // 最后一件材料可能跨过门槛，优先保留多出的整件杂物。
        int excess=-remaining;
        for(int i=0;i<paid.Count && excess>0;i++)
        {
            var part=paid[i];
            int points=Points(part.Item);
            int refund=Math.Min(part.Count,excess/points);
            paid[i]=part with {Count=part.Count-refund};
            excess-=refund*points;
        }
        return paid.Where(i=>i.Count>0).ToArray();
    }

    internal static int Gain(int level,int tries,Input[] rows)
    {
        var groups=new HashSet<int>();
        int points=0;
        foreach(var input in rows)
        {
            var (group,amount)=input.Item switch
            {
                10163130=>(2,1000),
                10163131 when level>=75=>(1,2000),
                10163132 when level>=85=>(0,7000),
                // [affect try count] lists the repeated-use penalty in points.
                10163133 when level>=86=>(0,10000-1000*Math.Min(5,Math.Max(0,tries-1)/20)),
                10163134 when level>=86=>(0,20000),
                _=>(-1,0)
            };
            if(amount==0 || !groups.Add(group))return 0;
            points+=amount;
        }
        return points;
    }
}

public sealed partial class CharStore
{
    internal EpicProductionCN.Change? EpicMachine(CharRow row,ushort op,byte[] body,DateTimeOffset now,Random rng)
    {
        if(row.Level<55 || EpicProductionCN.Decode(op,body) is not {} input ||
            EpicProductionCN.Read(row,now) is not {} m)return null;
        var root=JsonNode.Parse(row.StateJson)!.AsObject();
        Bag inv=GetInventory(row);
        if(inv.Select(i=>i.Slot).Distinct().Count()!=inv.Count)return null;
        var changed=new HashSet<int>();
        bool Spend(int slot,int id,int count)
        {
            if(!changed.Add(slot) || !CraftBagRow(row,root,inv,slot,id) ||
               !ConsumeCraft(inv,slot,id,count))return false;
            return inv.Any(x=>x.Slot==slot) || ClearBagPosition(root,row,slot,false);
        }
        bool Automatic(int item,int count=1)
        {
            var match=inv.Where(i=>i.ItemId==item && i.Count>=count && !LockedForCraft(root,i.Slot) &&
                AllowedBagPosition(row,item,i.Slot)).OrderBy(i=>i.Slot).FirstOrDefault();
            return match.ItemId==item && Spend(match.Slot,item,count);
        }
        // The bag slot, binding and options belong to this copy of the weapon.
        CraftState? Weapon(int slot,long id)
        {
            if(slot is <9 or >64 || EquipmentMetadata.WornSlot(id)!=11 ||
               !CraftBagRow(row,root,inv,slot,id) || !inv.Any(i=>i.Slot==slot && i.Count==1) ||
               PcRoomRental.IsRental(id) || PrivilegeRentals.Contains(id))return null;
            var gear=GetCraftState(row).GetValueOrDefault(slot) ?? new CraftState(id);
            return gear.Item==id && gear.Fusion==null && gear.PrivilegeLease==0 && gear.GrowthUntil==0
                ? gear : null;
        }
        int output=0,qty=0;
        string? expectedOptions=null;
        var ack=new List<byte>{1};
        switch(op)
        {
            case 1409:
                int target=BitConverter.ToInt32(body);
                if(m.Target!=0 || !EpicProductionCN.Selectable(row.Job,target))return null;
                m=m with{Target=target};
                Wire.PutU32(ack,(uint)target);
                Wire.PutU32(ack,0);
                break;
            case 1410:
                int replacement=BitConverter.ToInt32(body);
                if(m.Target==0 || m.Target==replacement || !EpicProductionCN.Selectable(row.Job,replacement))return null;
                // The client supplies one special item or both ordinary payment slots.
                // The cost of each row is fixed in epicproduction.etc.
                if(input is [{Item:10163199}])
                {
                    if(!Spend(input[0].Slot,10163199,1))return null;
                }
                else
                {
                    if(input.Length!=2 || !input.Any(i=>i.Item==10158124) ||
                       !input.Any(i=>i.Item==EpicProductionCN.Carbon))return null;
                    foreach(var part in input)
                        if(!Spend(part.Slot,part.Item,part.Item==10158124 ? 30 : 100))return null;
                }
                // A1410 replaces only the target (+14), retaining charge and counters.
                m=m with{Target=replacement};
                Wire.PutU32(ack,(uint)replacement);
                break;
            case 1412:
                output=BitConverter.ToInt32(body);
                if(output is 10163132 or 10163133)
                {
                    if(input is not [{Slot:var source,Item:var item,Count:1}] ||
                       Weapon(source,item) is not {} gear)return null;
                    // Only the upper catalyst requires [is seal] 1.
                    if(output==10163132 && (gear.BoundByWear || gear.Inherited ||
                       GetUnsealed(row).ContainsKey(source)))return null;
                }
                if(output==10163130 && input.Any(i=>i.Item==10302667) &&
                   GetAcceptedQuests(row).Contains(10023u) && !GetCompletedQuests(row).Contains(10023u) &&
                   QuestCatalog.RequirementsMet(row,10023))
                {
                    // 连不需要实扣的余料，也必须逐格通过原有位置、锁和库存检查。
                    foreach(var part in input)
                        if(!CraftBagRow(row,root,inv,part.Slot,part.Item) ||
                           !inv.Any(i=>i.Slot==part.Slot && i.ItemId==part.Item && i.Count>=part.Count))
                            return null;
                    if(EpicProductionCN.OrdinaryQuestBatch(input) is not {} batch)return null;
                    input=batch;
                }
                qty=EpicProductionCN.Produce(row.Level,output,input,rng,out int soul);
                if(qty<=0 || (soul>0&&!Automatic(soul)))return null;
                foreach(var part in input)
                {
                    if(!Spend(part.Slot,part.Item,part.Count))return null;
                }
                if(output==10163133)m=m with{SpecialMade=m.SpecialMade+1};
                Wire.PutU32(ack,(uint)qty);
                ack.Add((byte)(output==10163133 ? 1 : 0));
                Wire.PutU32(ack,(uint)(output==10163133 ? m.SpecialMade : 0));
                break;
            case 1411:
                if(m.Target==0 || m.Used>=EpicProductionCN.Weekly)return null;
                int gain=EpicProductionCN.Gain(row.Level,m.SpecialMade,input);
                if(gain<=0 || !Automatic(EpicProductionCN.Carbon))return null;
                foreach(var part in input)
                    if(!Spend(part.Slot,part.Item,1))return null;
                int run=m.SinceBig+1;
                bool big=run>=10 || run>=6&&rng.Next(1000000)<80000;
                int charge=Math.Min(EpicProductionCN.MaxPoints,m.Charge+gain*(big?2:1));
                m=m with{Used=m.Used+1,SinceBig=big?0:run,Charge=charge};
                if(charge==EpicProductionCN.MaxPoints)
                {
                    output=m.Target;qty=1;
                    m=m with{Target=0,Charge=0,SinceBig=0};
                }
                foreach(uint q in GetAcceptedQuests(row))
                {
                    if(!EpicProductionCN.Pending(row,q))continue;
                    var counts=root["quest_clear_counts"]??=new JsonObject();
                    counts[q.ToString()]=1;
                }
                Wire.PutU32(ack,(uint)charge);
                ack.Add((byte)m.Used);
                ack.Add((byte)(big?1:0));
                break;
            case 1413:
                int position=BitConverter.ToUInt16(body),group=body[2];
                byte choice=body[3];
                long weapon=inv.FirstOrDefault(i=>i.Slot==position).ItemId;
                if(!EpicProductionCN.HasSlots(weapon) || !EpicProductionCN.Option(group,choice) ||
                    Weapon(position,weapon) is not {} piece || piece.Myth==null ||
                    piece.Myth.Length is not (0 or 10) || !piece.Myth.All(Uri.IsHexDigit))return null;
                var slots=piece.Myth.Length==0 ? new byte[5] : Convert.FromHexString(piece.Myth);
                if(slots[group]==choice || slots[0]!=0 && !EpicProductionCN.Option(0,slots[0]) ||
                   slots[1]!=0 && !EpicProductionCN.Option(1,slots[1]) ||
                   slots[2]!=0 || slots[3]!=0 || slots[4]!=0)return null;
                int stone=choice switch
                {
                    1 or >=11 and <=13 => 3168,
                    2 or >=14 and <=16 => 3169,
                    3 or >=17 and <=19 => 3172,
                    _ => 3173
                };
                int cost=group==0 ? 50 : 100;
                if(!Automatic(stone,cost) || !Automatic(EpicProductionCN.Carbon,cost) ||
                   !Automatic(10099774,group==0 ? 20 : 50))return null;
                // C1413 sends each group separately. Change just its native byte.
                slots[group]=choice;
                expectedOptions=Convert.ToHexString(slots);
                if((root["equipment_craft"]??=new JsonObject()) is not JsonObject crafts ||
                   (crafts[position.ToString()]??=new JsonObject { [nameof(CraftState.Item)]=weapon }) is not JsonObject record)
                    return null;
                record[nameof(CraftState.Myth)]=expectedOptions;
                break;
            default:return null;
        }
        if(op!=1413)root[EpicProductionCN.Key]=JsonSerializer.SerializeToNode(m);
        string state;
        if(output>0)
        {
            state=root.ToJsonString();
            if(!AddQuestItems(row,inv,[(output,qty)],ref state))return null;
        }
        else if(op==1409)state=root.ToJsonString();
        else if(WriteDebitedInventory(row,root,inv,now) is {} debited)state=debited;
        else return null;
        var planned=row with {StateJson=state};
        if(CrossedBagExpiry(row,now,inv) || EpicProductionCN.Read(planned,now)!=m ||
           !GetInventory(planned).OrderBy(i=>i.Slot).SequenceEqual(inv.OrderBy(i=>i.Slot)))return null;
        if(op==1413 && GetCraftState(planned).GetValueOrDefault(BitConverter.ToUInt16(body))?.Myth!=expectedOptions)return null;
        var next=CommitCharacterState(row,state);
        return next==null ? null : new(next,ack.ToArray());
    }
}

public sealed partial class GameServer
{
    private async Task EpicMachineInfoAsync(Stream stream,GameSession s)
    {
        if(s.Selected is {Level:>=55} row && row.StateJson.Contains("\"epic_production\"",StringComparison.Ordinal)
           && EpicProductionCN.Read(row,DateTimeOffset.UtcNow) is {} m)
            await SendAsync(stream,s,0,1346,EpicProductionCN.Snapshot(row,m),"production-state1346");
    }

    private async Task EpicMachineAsync(Stream stream,GameSession s,ushort op,byte[] body)
    {
        var old=s.Selected;
        if(old==null || !CurrentPlayer(s) || s.Phase!="Town" ||
           GoodsReplay(s,old.Id,op,body) ||
           EpicProductionCN.Decode(op,body) is not {} rows || rows.Any(x=>!SupplySlotAvailable(s,x.Slot)) ||
           _store.EpicMachine(old,op,body,DateTimeOffset.UtcNow,Random.Shared) is not {} result)
        {
            await SendAsync(stream,s,1,op,Packets.Fail(3),"production-denied");
            if(op==1412 && body.Length>=4 && CurrentPlayer(s) && s.Phase=="Town")
            {
                if(BitConverter.ToInt32(body)==10163130 && s.AcceptedQuests.Contains(10023))
                    await ActivityFeedbackAsync(stream,s,"凯丽 · 普通催化剂需要75000点材料。只用凯丽的杂物时请选750个。请检查材料是否锁定，背包是否有空位。");
                else if(BitConverter.ToInt32(body)==10163132 && s.AcceptedQuests.Contains(10025))
                    await ActivityFeedbackAsync(stream,s,"凯丽 · 上级催化剂需要一把70～85级封装神器武器和1个神器灵魂。请检查物品是否锁定，背包是否有空位。");
            }
            return;
        }
        GoodsReplay(s,old.Id,op,body,true);
        ApplyTicketRow(s,result.Row);
        await SendCraftChangesAsync(stream,s,old);
        await SendAsync(stream,s,1,op,result.Ack,"production-ok");
        if(op==1411 && BitConverter.ToInt32(result.Ack,1)==EpicProductionCN.MaxPoints)
            await EpicMachineInfoAsync(stream,s);
        if(op is 1411 or 1412 && s.AcceptedQuests.Any(q=>q is >=10023 and <=10026))
            await SendAsync(stream,s,0,561,Packets.ActiveQuestList(QuestCatalog.EffectiveAccepted(s.Selected,s.AcceptedQuests),s.Selected),"production-quests561");
    }
}
