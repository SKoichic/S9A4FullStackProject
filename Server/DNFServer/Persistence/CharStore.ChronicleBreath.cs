#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
namespace FreshRoot;

public sealed partial class GameServer
{
    // C370 的目标是背包格或人物穿戴格。最后一字节是原表选项，职业和转职取当前角色。
    private async Task HandleChronicleBreathAsync(Stream stream,GameSession s,byte[] body)
    {
        var before=s.Selected;
        string reason="";
        if (before!=null && body.Length==14 && StandardEquipmentTown(s) &&
            !GoodsReplay(s,before.Id,370,body))
        {
            ushort source=BitConverter.ToUInt16(body,0);
            uint material=BitConverter.ToUInt32(body,2);
            byte list=body[6];
            ushort target=BitConverter.ToUInt16(body,7);
            uint item=BitConverter.ToUInt32(body,9);
            if (ChronicleExchangeCN.Breath(material) && PortableEquipmentReady(s,material,source) &&
                _store.RefineChronicle(before,source,material,list,target,item,body[13],
                    out var remaining,out reason) is {} saved)
            {
                GoodsReplay(s,before.Id,370,body,true);
                ApplyTicketRow(s,saved);
                var ack=new List<byte>{1};
                Wire.PutU16(ack,source);
                Wire.PutU16(ack,remaining);
                ack.Add(1);
                ack.Add(list);
                Wire.PutU16(ack,target);
                ack.Add(0);
                await SendAsync(stream,s,1,370,ack.ToArray(),"chronicle-breath370");
                await SendCraftChangesAsync(stream,s,before);
                if (list==3)
                    await SendAsync(stream,s,0,14,Packets.WornPositions14(saved,[target]),"chronicle-worn14");
                if (SkillSwitchCN.Has(before))
                    await SendSwitchInventoryAsync(stream,s,"chronicle-switch1361");
                return;
            }
        }
        await SendAsync(stream,s,1,370,Packets.Fail(22),"chronicle-denied370");
        if (reason!="" && CurrentPlayer(s)) await ActivityFeedbackAsync(stream,s,reason);
    }
}

public sealed partial class CharStore
{
    internal CharRow? RefineChronicle(CharRow row,ushort source,uint material,byte list,ushort target,
        uint item,byte option,out ushort remaining,out string reason)
    {
        remaining=0;
        reason="";
        if (PostgresUp || list is not (0 or 3) || !ChronicleExchangeCN.Breath(material)) return null;
        lock (_gate)
        {
            var started=DateTimeOffset.UtcNow;
            if (!_file.Characters.Contains(row)) return null;
            int grow=GetGrowType(row)&15;
            int part=EquipmentMetadata.WornSlot(item);
            int actor=ActorSlotForEquipSlot(part);
            if (!SkillBranches.HasBranch(row.Job,grow) || part is <11 or 17 or >23) return null;
            ulong value=ChronicleBreathCN.Choice(item,row.Job,grow,actor,material,option);
            if (value==0)
            {
                reason="装备、职业或技能选项不符，已保留装备和气息。";
                return null;
            }
            var bag=GetInventory(row);
            var root=JsonNode.Parse(row.StateJson)!.AsObject();
            if (bag.Select(x=>x.Slot).Distinct().Count()!=bag.Count ||
                !CraftBagRow(row,root,bag,source,material)) return null;
            long quantity=bag.First(x=>x.Slot==source).Count;
            if (quantity is <1 or >1000) return null;
            int key=target;
            var equipment=GetEquipment(row);
            if (list==3)
            {
                // 精炼选项按 EQU 武器类型 12 查表。已穿副手光剑的实物、锁和打造在穿戴格 24。
                int worn=InternalSlotForActorSlot(target);
                bool offHand=part==11 && worn==OffHandSlot && CanUseOffHand(row,item);
                if (worn<0 || ActorSlotForEquipSlot(worn)!=target || worn!=part && !offHand) return null;
                key=65536+worn;
                if (LockedForCraft(root,key) || equipment.Count(x=>x.EquipSlot==worn)!=1 ||
                    !equipment.Any(x=>x.EquipSlot==worn && x.ItemId==item)) return null;
            }
            else if (target==source || !CraftBagRow(row,root,bag,target,item) ||
                !bag.Any(x=>x.Slot==target && x.Count==1)) return null;

            var old=GetCraftState(row).GetValueOrDefault(key) ?? new CraftState(item);
            if (old.Item!=item || old.GrowthUntil!=0 || old.PrivilegeLease!=0 || old.Fusion!=null ||
                old.ChronicleSecond!=0) return null;
            bool second=old.ChronicleFirst!=0;
            if (second)
            {
                if (!ChronicleBreathCN.Valid(item,old.ChronicleFirst) ||
                    ChronicleBreathCN.SameOption(old.ChronicleFirst,value)) return null;
                // 普通第二次的成功率是 11%，失败会销毁装备。未确认原版返还表前不抽取、不扣件。
                if (material is >=1254 and <=1256)
                {
                    reason="普通气息第二次精炼失败会损坏装备，返还数量尚未核实。已保留装备和气息，可改用神圣气息。";
                    return null;
                }
            }

            if (PrepareBagRemoval(row,[(0u,(int)source,(long)material,1L)],out var next) is not {} staged ||
                (staged["equipment_craft"]??=new JsonObject()) is not JsonObject states ||
                (states[key.ToString()]??=new JsonObject { [nameof(CraftState.Item)]=(long)item }) is not JsonObject entry)
                return null;
            entry[second ? nameof(CraftState.ChronicleSecond) : nameof(CraftState.ChronicleFirst)]=value;
            if (WriteDebitedInventory(row,staged,next,started) is not {} state) return null;
            var after=row with {StateJson=state};
            var expected=second ? old with {ChronicleSecond=value} : old with {ChronicleFirst=value};
            if (GetCraftState(after).GetValueOrDefault(key) is not {} check ||
                (check with {Emblems=null})!=(expected with {Emblems=null}) ||
                !(check.Emblems??[]).SequenceEqual(expected.Emblems??[]) ||
                !GetInventory(after).OrderBy(x=>x.Slot).SequenceEqual(next.OrderBy(x=>x.Slot)) ||
                next.Where(x=>x.Slot==source).Sum(x=>x.Count)!=quantity-1 ||
                !GetEquipment(after).SequenceEqual(equipment) || CrossedBagExpiry(row,started,next) ||
                CommitCharacterState(row,state) is not {} saved) return null;
            remaining=(ushort)(quantity-1);
            return saved;
        }
    }
}
