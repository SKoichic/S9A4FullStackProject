#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    // 本版 C271，勇者 0、1、魔封和传承圣物书与 19、21、23、24 类都是单原件、单目标。动作 5 的额外选择字段不适用。
    private async Task HandleNativeConversionAsync(Stream stream,GameSession s,byte[] body)
    {
        var before=s.Selected;
        string reason="";
        if (before!=null && body.Length==19 && StandardEquipmentTown(s) &&
            BitConverter.ToUInt16(body,13)==ushort.MaxValue && BitConverter.ToUInt32(body,15)==ushort.MaxValue &&
            !GoodsReplay(s,before.Id,271,body))
        {
            int slot=BitConverter.ToUInt16(body,0);
            uint ticket=BitConverter.ToUInt32(body,2);
            int from=BitConverter.ToUInt16(body,6);
            uint item=BitConverter.ToUInt32(body,8);
            // body[12] 来自客户端装备实例。资格、属性和材料一律按本次服务器快照。
            if (NativeConversionCN.Ticket(ticket) && PortableEquipmentReady(s,ticket,slot) &&
                _store.ConvertNativeDrawing(before,slot,ticket,from,item,out var ack,out reason) is {} saved)
            {
                GoodsReplay(s,before.Id,271,body,true);
                ApplyTicketRow(s,saved);
                // 24 类在 0302A6F7 现场取目标格显示结果。只在成功时先更新装备。
                // 图纸和各项消耗由 A271 先减，N14 随后同步实存余量。
                int? sentGear=null;
                if (RebirthDrawingsCN.Ticket(ticket) && ack is [1,1,..])
                {
                    var gear=CharStore.GetInventory(saved).Single(x=>x.Slot==from);
                    await SendAsync(stream,s,0,14,Packets.UpdateItem14(from,gear.ItemId,gear.Count,
                        CharStore.GetUnsealed(saved),CharStore.GetDurability(saved)),"rebirth-item14");
                    sentGear=from;
                }
                await SendAsync(stream,s,1,271,ack,"native-convert271");
                await SendCraftChangesAsync(stream,s,before,sentGear:sentGear);
                if (SkillSwitchCN.Has(before)) await SendSwitchInventoryAsync(stream,s,"native-convert-switch1361");
                return;
            }
        }
        await SendAsync(stream,s,1,271,Packets.Fail(22),"native-convert-denied271");
        if (reason!="" && CurrentPlayer(s)) await ActivityFeedbackAsync(stream,s,reason);
    }
}

public sealed partial class CharStore
{
    private static CraftState? NativeConversionSource(CharRow row,int key,long item)
    {
        var donor=GetCraftState(row).GetValueOrDefault(key) ?? new CraftState(item);
        bool weapon=EquipmentMetadata.WornSlot(item)==11;
        if (!CanInherit(donor,item) || donor.Fusion!=null || donor.ChronicleFirst!=0 ||
            donor.ChronicleSecond!=0 || donor.Forge>(weapon ? 8 : 0) ||
            weapon && donor.Emblems!=null || donor.TitleEnchant!=0 ||
            donor.Value is <0 or >ushort.MaxValue || donor.Type==0 && donor.Value!=0 ||
            !string.IsNullOrEmpty(donor.Myth) || !string.IsNullOrEmpty(donor.Gems) ||
            donor.Emblems is {Length:0} || GetUnsealed(row).ContainsKey(key) ||
            GetChangeAbility(row).ContainsKey(key)) return null;
        return donor;
    }

    // 勇者两券未规定锻造和强化累积值如何转换，含这些额外状态时整件保留。
    private static bool ChronicleSource(CraftState donor) =>
        donor.Forge==0 && donor.Reinforce11==0 && donor.Reinforce12==0;

    // 三种老斗气转换书的原件已停止掉落。退换盒只能换书，不能退回塔尔玛的象征。
    // 只在直接购买原书时检查，不挪动、不解锁装备。实际制作仍要求指定背包格。
    private bool HasOldFightSource(CharRow row,uint ticket,System.Text.Json.Nodes.JsonObject? cargoSnapshot=null)
    {
        bool Fits(CharRow owner,long item,int key) =>
            NativeConversionCN.Target(ticket,item)>0 && NativeConversionSource(owner,key,item)!=null;
        // 这里只查库中已有原件。C19 的存入资格不适用于经专属跨界流程入库后的取出。
        bool InVault(CharRow owner,int size) =>
            GetPersonalCargo(owner).Any(x=>x.Count==1 && x.Slot>=0 && x.Slot<size &&
                Fits(owner,x.ItemId,131072+x.Slot));
        if (GetInventory(row).Any(x=>x.Count==1 && x.Slot is >=9 and <=64 &&
                AllowedBagPosition(row,x.ItemId,x.Slot) && Fits(row,x.ItemId,x.Slot)) ||
            GetEquipment(row).Any(x=>x.EquipSlot==EquipmentMetadata.WornSlot(x.ItemId) &&
                Fits(row,x.ItemId,65536+x.EquipSlot)) ||
            InVault(row,GetCargoCapacity(row))) return true;
        var vault=cargoSnapshot ?? AccountCargoSnapshot(row.AccountId);
        int size=vault["Capacity"]?.GetValue<int>() ?? 0;
        return size>0 && InVault(AccountCargoVirtual(row,vault),size);
    }

    internal CharRow? ConvertNativeDrawing(CharRow row,int slot,uint ticket,int from,uint item,
        out byte[] ack,out string reason)
    {
        ack=[];
        reason="请检查转换书、角色等级和背包中的指定装备，解除道具锁后再制作。";
        int output=NativeConversionCN.Target(ticket,item);
        if (PostgresUp || output<=0 || row.Level<NativeConversionCN.Level(ticket) || slot==from ||
            from is <9 or >64 || EquipmentMetadata.WornSlot(item)!=EquipmentMetadata.WornSlot(output)) return null;
        lock (_gate)
        {
            var started=DateTimeOffset.UtcNow;
            var bag=GetInventory(row);
            if (!_file.Characters.Contains(row) || bag.Select(x=>x.Slot).Distinct().Count()!=bag.Count ||
                !bag.Any(x=>x.Slot==slot && x.ItemId==ticket && x.Count>0) ||
                !bag.Any(x=>x.Slot==from && x.ItemId==item && x.Count==1) ||
                !AllowedBagPosition(row,ticket,slot) || !AllowedBagPosition(row,item,from) ||
                !AllowedBagPosition(row,output,from) || LockedInBag(row,slot) || LockedInBag(row,from)) return null;
            reason="该装备含无法保留的属性，或换装登记已变化。";
            var loadout=SkillSwitchCN.Read(row);
            bool chronicle=ChronicleExchangeCN.Book(ticket);
            bool sacred=SacredBooksCN.Ticket(ticket);
            bool rebirth=RebirthDrawingsCN.Ticket(ticket);
            if (rebirth && (EquipmentMetadata.Level(item)!=100 || EquipmentMetadata.Rarity(item)!=6 ||
                EquipmentMetadata.Level(output)!=100 || EquipmentMetadata.Rarity(output)!=4 ||
                RemodelCN.Group(output)!=1)) return null;
            var source=sacred ? SacredBookSource(row,from,item) : NativeConversionSource(row,from,item);
            if (source is not {} donor || chronicle && !ChronicleSource(donor) || loadout==null ||
                loadout.Parts.Any(p=>p.List==0 && p.Slot==from && p.Item!=item)) return null;
            var costs=new List<(uint Reason,int Slot,long TemplateId,long Count)>{(0u,slot,ticket,1L)};
            // 18 类保留打造。超出 STK 上限时不静默降级，保留原件与书。
            if (ticket==LegacyBookCN.Book && (donor.Upgrade>10 || donor.Forge>4))
            {
                reason="传承圣物转换最多保留强化或增幅 10 级、锻造 4 级，已保留原装备和转换书。";
                return null;
            }
            var materials=NativeConversionCN.Inputs(ticket,item);
            if ((chronicle || rebirth || ticket==LegacyBookCN.Book) && materials.Length==0 ||
                !WeavingMaterials(row,materials,costs,out reason)) return null;
            var response=new List<byte>{1,1,(byte)costs.Count};
            foreach (var line in costs)
            {
                if (line.Slot is <0 or >ushort.MaxValue || line.Count is <=0 or >uint.MaxValue) return null;
                response.Add(0);
                Wire.PutU16(response,(ushort)line.Slot);
                Wire.PutU32(response,(uint)line.Count);
            }
            reason="装备或背包位置已变化，请重新选择。";
            costs.Add((0u,from,item,1L));
            if (PrepareBagRemoval(row,costs,out var remaining) is not {} paid) return null;
            remaining.Add((from,output,1));
            if (WriteReceivedItems(row,paid.ToJsonString(),remaining) is not {} state) return null;
            // 原表保留强化、增幅和附魔。21 类保留徽章，19、23 类武器保留锻造，品级随新装备。
            // 魔封圣物转换清除原装备打造与魔封词条。新物按转换书说明绑定。
            // 勇者低级券清除打造，高级券只继承强化或增幅、净化异次元属性和附魔。
            // 两者都不复制孔、徽章或外观效果，不撤销原有的交易限制。
            // 24 类五张图均有 grade enchant 和 maintain socket stat。清除强化、增幅和累积值。
            // 没有 remodel random，不额外抽改造阶段。
            var target=rebirth ? new CraftState(output,Quality:donor.Quality,Emblems:donor.Emblems,
                EnchantCard:donor.EnchantCard,EnchantStage:donor.EnchantStage,
                Inherited:donor.Inherited,BoundByWear:donor.BoundByWear) :
                chronicle ? (ticket==1230
                ? new CraftState(output,Type:donor.Type,Value:donor.Value,Upgrade:donor.Upgrade,
                    EnchantCard:donor.EnchantCard,EnchantStage:donor.EnchantStage,
                    Inherited:donor.Inherited,BoundByWear:donor.BoundByWear)
                : new CraftState(output,Inherited:donor.Inherited,BoundByWear:donor.BoundByWear)) :
                sacred ? new CraftState(output,BoundByWear:true) :
                donor with {Item=output,Quality=0,BoundByWear=donor.BoundByWear ||
                    ticket is LegacyBookCN.Book or LutherWeaponsCN.Book or HopeWeaponCN.Book};
            var root=JsonNode.Parse(state)!.AsObject();
            if ((root["equipment_craft"]??=new JsonObject()) is not JsonObject craft ||
                craft.ContainsKey(from.ToString())) return null;
            craft[from.ToString()]=JsonSerializer.SerializeToNode(target);
            state=root.ToJsonString();
            if (loadout.Parts.Any(p=>p.List==0 && p.Slot==from))
            {
                var parts=loadout.Parts.Select(p=>p.List==0 && p.Slot==from ? p with {Item=output} : p).ToArray();
                state=SkillSwitchCN.Write(state,loadout with {Parts=parts});
            }
            var after=row with {StateJson=state};
            if ((chronicle || sacred || rebirth || ticket is LegacyBookCN.Book or LutherWeaponsCN.Book or HopeWeaponCN.Book) &&
                (GetUnsealed(after).ContainsKey(from) || GetChangeAbility(after).ContainsKey(from) ||
                loadout.Parts.Any(p=>p.List==0 && p.Slot==from &&
                    SwitchPart(after,p.Target,p.List,p.Slot)?.Item!=output))) return null;
            if (!GetCraftState(after).TryGetValue(from,out var check) ||
                (check with {Emblems=null})!=(target with {Emblems=null}) ||
                !(check.Emblems??[]).SequenceEqual(target.Emblems??[]) ||
                !GetInventory(after).OrderBy(x=>x.Slot).SequenceEqual(remaining.OrderBy(x=>x.Slot))) return null;
            if (rebirth)
            {
                // 先核同一快照的两种去向。失败仅扣图纸和三种耗材，原件、耐久与换装登记不动。
                var fees=costs.GetRange(0,costs.Count-1);
                if (PrepareBagRemoval(row,fees,out var failBag) is not {} spent ||
                    WriteReceivedItems(row,spent.ToJsonString(),failBag) is not {} failure) return null;
                var beforeData=JsonNode.Parse(row.StateJson)!.AsObject();
                var failData=JsonNode.Parse(failure)!.AsObject();
                string key=from.ToString();
                if (BagAttributeKeys.Any(k=>!JsonNode.DeepEquals(beforeData[k]?[key],failData[k]?[key])) ||
                    !JsonNode.DeepEquals(beforeData["skill_switch_cn"],failData["skill_switch_cn"]) ||
                    !GetInventory(row with {StateJson=failure}).OrderBy(x=>x.Slot)
                        .SequenceEqual(failBag.OrderBy(x=>x.Slot)) ||
                    CrossedBagExpiry(row,started,failBag) || CrossedBagExpiry(row,started,remaining)) return null;
                if (RandomNumberGenerator.GetInt32(RebirthDrawingsCN.Scale)>=RebirthDrawingsCN.SuccessRate)
                {
                    response[1]=0;
                    state=failure;
                    remaining=failBag;
                }
            }
            if (CrossedBagExpiry(row,started,remaining) || CommitCharacterState(row,state) is not {} saved) return null;
            ack=response.ToArray();
            return saved;
        }
    }
}
