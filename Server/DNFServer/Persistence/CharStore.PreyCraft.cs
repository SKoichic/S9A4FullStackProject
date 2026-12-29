#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace FreshRoot;

internal static partial class PreyCraftCN
{
    private static int Grade(uint item)
    {
        int first=0,last=Grades.Length-1;
        while(first<=last)
        {
            int at=(first+last)/2;
            var entry=Grades[at];
            if(item<entry.First) last=at-1;
            else if(item>entry.Last) first=at+1;
            else return entry.Rank;
        }
        return -1;
    }

    // 04DF6A30 compares both scaled rates using a 10000 seed. Apply the
    // higher path to the base charge again, truncating after each float
    // multiplication. Only the gold addition is rounded down to 10000.
    private static int Scaled(int amount,float[] table,int steps)
    {
        for(int i=0;i<steps && i<table.Length;i++) amount=(int)(amount*table[i]);
        return amount;
    }

    internal static int Gold(int group,CharStore.CraftState final)
    {
        if(group==4) return 500000;
        if(group==0) return 1000000;
        var up=group==1 ? Reinforce1 : Reinforce2;
        var forge=group==1 ? Forge1 : Forge2;
        int a=final.Upgrade-10,b=final.Forge-5;
        int cost=Scaled(10000,up,a)>=Scaled(10000,forge,b)
            ? Scaled(800000,up,a) : Scaled(800000,forge,b);
        cost=cost/10000*10000;
        if(final.EnchantCard!=0)
        {
            int rank=Grade(final.EnchantCard);
            if(rank<0) return -1;
            cost+=Surcharge(group,true,rank);
        }
        if(final.Emblems!=null)
        {
            foreach(uint jewel in final.Emblems)
            {
                if(jewel is 0 or uint.MaxValue) continue;
                int rank=Grade(jewel);
                if(rank<0) return -1;
                cost+=Surcharge(group,false,rank);
            }
        }
        return cost;
    }

    internal static (int Item,int Count)[] Materials(int group,bool fusion) =>
        (group,fusion) switch
        {
            (1,false)=>[(10306750,80),(10158964,5),(10309021,2)],
            (2,false)=>[(10308559,150),(10158964,5),(10309021,2)],
            (3,false)=>[(10308559,180),(10158964,5),(10309021,2)],
            (4,false)=>[(10099775,5)],
            (1,true)=>[(10158964,10),(10309021,10)],
            (2,true)=>[(10158964,15)],
            (0,false)=>[(10099775,10)],
            _=>[]
        };
}

public sealed partial class CharStore
{
    internal sealed record PreyChange(CharRow Row,ushort Slot,uint Item);

    private static bool PreyCraftable(CraftState gear,uint item,int part) =>
        gear.Item==item && EquipmentMetadata.Level(item)==95 && EquipmentMetadata.Rarity(item)==4 &&
        EquipmentMetadata.WornSlot(item)==part && !PcRoomRental.IsRental(item) &&
        !PrivilegeRentals.Contains(item) && gear.GrowthUntil==0 && gear.PrivilegeLease==0 &&
        gear.Type is >=0 and <=4 && gear.Upgrade is >=0 and <=31 && !gear.PurifiedSoul &&
        gear.Fusion==null && gear.Forge<=8 && (part==11 || gear.Forge==0) &&
        (gear.EnchantCard!=0 || gear.EnchantStage==0) && gear.Emblems is not {Length:>2} &&
        gear.ChronicleFirst==0 && gear.ChronicleSecond==0 && gear.TitleEnchant==0;

    // Only C1556 has selectors. Each numeric dropdown contains the old
    // value, plus the threshold when exceeded. C1596 and C1636 always
    // retain the primary item's attributes, including its material/quality.
    private static CraftState? PreySelected(CraftState gear,int group,ushort op,byte[] body)
    {
        if(op!=1556) return gear;
        if(body[6]!=(gear.Type==0 ? 0 : 1) || body[9]>1 || body[14]>1) return null;
        if(group==4) return gear; // [inherit ability], no optional deletion.
        int level=body[7];
        byte forge=body[8];
        if(level!=gear.Upgrade && !(level==10 && gear.Upgrade>10) ||
            forge!=gear.Forge && !(forge==5 && gear.Forge>5)) return null;
        return gear with
        {
            Upgrade=level, Forge=forge,
            EnchantCard=body[9]!=0 ? gear.EnchantCard : 0u,
            EnchantStage=body[9]!=0 ? gear.EnchantStage : (byte)0,
            Emblems=body[14]!=0 ? gear.Emblems : null
        };
    }

    internal PreyChange? MakePreyEquipment(CharRow row,ushort op,byte[] body,int group,out string reason)
    {
        var started=DateTimeOffset.UtcNow;
        reason="请核对装备所在格、部位和锁定状态。";
        if(PostgresUp || op is not (1556 or 1596 or 1636) || body.Length!=(op==1556?15:12)) return null;
        ushort slot=BitConverter.ToUInt16(body,0);
        uint item=BitConverter.ToUInt32(body,2);
        ushort second=op==1556 ? ushort.MaxValue : BitConverter.ToUInt16(body,6);
        uint extra=op==1556 ? 0u : BitConverter.ToUInt32(body,8);
        int part=EquipmentMetadata.WornSlot(item);
        if(slot is <9 or >64 || part is <11 or 17 or >23 || slot==second) return null;
        uint output;
        if(op==1596)
        {
            if(group!=0 || part!=11 || !PreyCraftCN.WeaponImprint.TryGetValue(item,out output) ||
                output!=extra) return null;
        }
        else
        {
            if(!PreyCraftCN.Steps.TryGetValue(item,out var spec) || spec.Group!=group) return null;
            if(op==1556)
            {
                output=BitConverter.ToUInt32(body,10);
                if(!spec.Outputs.Contains(output)) return null;
            }
            else
            {
                if(spec.Consume==null || !spec.Consume.Contains(extra)) return null;
                output=spec.Fixed!=0 ? spec.Fixed : extra;
            }
        }
        if(output==item || EquipmentMetadata.WornSlot(output)!=part ||
            EquipmentMetadata.Rarity(output)!=4 || EquipmentMetadata.Level(output)!=95 ||
            !AllowedBagPosition(row,output,slot)) return null;

        var root=JsonNode.Parse(row.StateJson)!.AsObject();
        var inv=GetInventory(row);
        var craft=GetCraftState(row);
        var options=GetChangeAbility(row);
        var current=craft.GetValueOrDefault(slot) ?? new CraftState(item);
        if(inv.Select(v=>v.Slot).Distinct().Count()!=inv.Count ||
            !CraftBagRow(row,root,inv,slot,item) || !inv.Any(t=>t.Slot==slot && t.Count==1) ||
            options.ContainsKey(slot) || !PreyCraftable(current,item,part) ||
            PreySelected(current,group,op,body) is not {} selected) return null;
        if(op!=1556)
        {
            if(second is <9 or >64 || !CraftBagRow(row,root,inv,second,extra) ||
                !inv.Any(t=>t.Slot==second && t.Count==1) || options.ContainsKey(second) ||
                !PreyCraftable(craft.GetValueOrDefault(second) ?? new CraftState(extra),extra,part)) return null;
        }
        var switches=SkillSwitchCN.Read(row);
        if(switches==null || switches.Parts.Any(x=>x.List==0 && x.Slot==slot && x.Item!=item)) return null;
        if(op!=1556 && switches.Parts.Any(x=>x.List==0 && x.Slot==second))
        {
            reason="作为材料的装备已登记在换装栏，请先取消登记。";
            return null;
        }
        var final=selected with {Item=output};
        int fee=PreyCraftCN.Gold(group,final),balance=GetGold(row);
        var costs=PreyCraftCN.Materials(group,op==1636);
        reason="无法核对继承属性和费用。";
        if(fee<0 || costs.Length==0) return null;
        reason="请检查金币、材料数量和道具锁。";
        var lines=new List<(uint,int,long,long)>();
        if(balance<fee || costs.Any(c=>!PlanLandMaterial(row,c.Item,c.Count,lines))) return null;
        if(op!=1556) lines.Add((0u,second,extra,1));
        if(PrepareBagRemoval(row,lines,out var bag) is not {} plan) return null;

        // PrepareBagRemoval clears only the consumed gear and paid stacks.
        // Keep all unrelated fields and bind the new ID to the same slot.
        reason="装备信息已改变，请重新放入装备。";
        int at=bag.FindIndex(i=>i.Slot==slot && i.ItemId==item && i.Count==1);
        if(at<0) return null;
        bag[at]=(slot,output,1);
        if(craft.ContainsKey(slot))
        {
            if(plan["equipment_craft"]?[slot.ToString()] is not JsonObject obj) return null;
            obj[nameof(CraftState.Item)]=output;
            if(op==1556 && group!=4)
            {
                obj[nameof(CraftState.Upgrade)]=final.Upgrade;
                obj[nameof(CraftState.Forge)]=final.Forge;
                obj[nameof(CraftState.EnchantCard)]=final.EnchantCard;
                obj[nameof(CraftState.EnchantStage)]=final.EnchantStage;
                if(final.Emblems==null) obj.Remove(nameof(CraftState.Emblems));
            }
        }
        if(WriteDebitedInventory(row,plan,bag,started) is not {} staged) return null;
        string state=WithGold(staged,balance-fee);
        int max=RepairCatalog.MaxDurability((int)output);
        if(max>0 && GetDurability(row).TryGetValue(slot,out int old) && old>max)
            state=WithDurability(state,slot,max);
        if(switches.Parts.Any(x=>x.List==0 && x.Slot==slot))
        {
            var parts=switches.Parts.Select(x=>x.List==0 && x.Slot==slot ? x with {Item=output}:x).ToArray();
            state=SkillSwitchCN.Write(state,switches with {Parts=parts});
        }
        var check=row with {StateJson=state};
        var next=GetCraftState(check);
        var saved=next.GetValueOrDefault(slot) ?? new CraftState(output);
        if(GetGold(check)!=balance-fee ||
            !GetInventory(check).OrderBy(t=>t.Slot).SequenceEqual(bag.OrderBy(t=>t.Slot)) ||
            (op!=1556 && next.ContainsKey(second)) ||
            saved with {Emblems=null} != final with {Emblems=null} ||
            (saved.Emblems==null)!=(final.Emblems==null) ||
            !(saved.Emblems??[]).SequenceEqual(final.Emblems??[])) return null;
        return CommitCharacterState(row,state) is {} done ? new(done,slot,output) : null;
    }
}

public sealed partial class GameServer
{
    private bool AtPreyForge(GameSession s) => AtTerranium(s,100000270) ||
        s.Phase=="Town" && s.SpecialRunKind==0 && CurrentPlayer(s) &&
        s.Selected is {Level:>=95} row && s.Account==row.AccountId && s.Town==59 && s.Area==1 &&
        IsSpecialChannel(s,114) && Math.Abs((long)s.X-1030)<=180 && Math.Abs((long)s.Y-199)<=100;

    private async Task HandlePreyCraftAsync(Stream stream,GameSession s,ushort op,byte[] body)
    {
        var before=s.Selected;
        string reason="请在假面骑士或亚瑟处选择对应的装备操作。";
        CharStore.PreyChange? change=null;
        try
        {
            if(before!=null && op is 1556 or 1596 or 1636 && body.Length==(op==1556?15:12) &&
                !GoodsReplay(s,before.Id,op,body))
            {
                int group=op==1596 ? 0 : PreyCraftCN.Steps.GetValueOrDefault(BitConverter.ToUInt32(body,2))?.Group ?? -1;
                if(group==1 ? AtTerranium(s,618) || AtTerranium(s,624) : group is 0 or 2 or 3 or 4 && AtPreyForge(s))
                    change=_store.MakePreyEquipment(before,op,body,group,out reason);
            }
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            reason="无法核对装备和材料，请重新打开窗口。";
        }
        if(change==null || before==null)
        {
            await SendAsync(stream,s,1,op,Packets.Fail(20),"prey-craft-denied");
            return;
        }
        GoodsReplay(s,before.Id,op,body,true);
        ApplyTicketRow(s,change.Row);
        s.PendingChangeAbility=null;
        await PublishPurgatoryAsync(stream,s,before);
        var ack=new List<byte>{1};
        Wire.PutU16(ack,change.Slot);
        Wire.PutU32(ack,change.Item);
        if(op==1556) ack.Add(0);
        await SendAsync(stream,s,1,op,ack.ToArray(),"prey-craft-complete");
    }
}
