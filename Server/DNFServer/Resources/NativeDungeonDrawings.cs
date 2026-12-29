#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class CharStore
{
    internal const string LukeSkillPrefix="艾丽卡设计图礼盒需要";

    internal static void CheckLukePaperBox(CharRow row,int slot,long box,long paper)
    {
        if (NativeDungeonDrawings.Luke(paper) is not {} spec || spec.Box!=box)
            throw new InvalidDataException("请从原装设计图礼盒中选择一个部位。");
        if (spec.Profession!="" && !WeavingReady(row,slot,box,spec.Profession,90,8,out _,out _))
            throw new InvalidDataException($"{LukeSkillPrefix}{WeavingName(spec.Profession)}制作熟练度达到 8 级。原盒已保留，可在艾丽卡处退换。");
    }

    // 两张原图都只消耗五种材料，无前身装备，也没有同批其他图的制作熟练度字段。
    private AssemblyReceipt? AssembleAntonSpecial(CharRow row,int slot,long paper,out string reason)
    {
        reason="请检查安徒恩设计图、角色等级和道具锁。";
        if (PostgresUp || row.Level<84 || paper is not (10094566 or 10094567) ||
            !AllowedBagPosition(row,paper,slot) || LockedInBag(row,slot)) return null;
        int output=paper==10094566 ? 100343174 : 100352104;
        if (EquipmentMetadata.WornSlot(output)!=(paper==10094566 ? 18 : 19) ||
            EquipmentMetadata.Level(output)!=85 || EquipmentMetadata.Rarity(output)!=6) return null;
        return AssembleFixedDrawing(row,slot,paper,output,paper==10094566 ? "浓雾之息" : "一粒尘埃",
            "anton-drawing25",[
                (10093972,250,"纯净的魔能结晶"),(10093971,175,"魔能石"),(3299,249,"虚空魔石"),
                (3167,1299,"上级元素结晶"),(10000224,14,"小铁柱的火炉使用券")],out reason);
    }

    // 安徒恩与矿山的固定材料图纸共用扣件与原生回执，各自按原表校验等级和成品。
    private AssemblyReceipt? AssembleFixedDrawing(CharRow row,int slot,long paper,int output,
        string label,string trace,(int Item,int Count,string Name)[] needs,out string reason)
    {
        reason="请检查所选设计图的栏位和道具锁。";
        lock (_gate)
        {
            var started=DateTimeOffset.UtcNow;
            var bag=GetInventory(row);
            if (!_file.Characters.Contains(row) || bag.Select(x=>x.Slot).Distinct().Count()!=bag.Count ||
                !bag.Any(x=>x.Slot==slot && x.ItemId==paper && x.Count>0)) return null;
            var costs=new List<(uint Reason,int Slot,long TemplateId,long Count)>{(0u,slot,paper,1L)};
            foreach (var (item,count,name) in needs)
            {
                if (PlanLandMaterial(row,item,count,costs)) continue;
                reason=$"需要未锁定的{name} ×{count}。";
                return null;
            }
            reason="请为成品留出一个未锁定的装备栏空位。";
            if (costs.Count>byte.MaxValue || PrepareBagRemoval(row,costs,out var remaining) is not {} paid ||
                !PlaceInBag(row,remaining,output,1,out var gear,gear:true) || !gear.IsNew) return null;
            reason="图纸、材料或装备栏已变化，请重新选择。";
            if (WriteReceivedItems(row,paid.ToJsonString(),remaining) is not {} state) return null;
            var after=row with {StateJson=state};
            if (GetUnsealed(after).ContainsKey(gear.Slot) || GetCraftState(after).ContainsKey(gear.Slot) ||
                GetChangeAbility(after).ContainsKey(gear.Slot) ||
                !GetInventory(after).OrderBy(x=>x.Slot).SequenceEqual(remaining.OrderBy(x=>x.Slot)) ||
                CrossedBagExpiry(row,started,remaining) ||
                SaveWeaving(row,after,costs,gear.Slot,output,"") is not {} receipt) return null;
            return receipt with {Name=label,Trace=trace};
        }
    }

    // C25 只给图纸格。两件同号装备无法判定玩家选中了哪件，保留双方。
    private AssemblyReceipt? AssembleNativePaper(CharRow row,int slot,long paper,
        NativeDungeonDrawings.Drawing spec,out string reason,bool terra=false,JewelCraftCN.Upgrade? jewel=null)
    {
        reason="请检查角色等级、设计图所在位置和道具锁。";
        // 泰拉复苏与代号希望的武器图都无盒号。泰拉复苏仍须 90 级。
        bool hope=!terra && spec.Box==0 && spec.Part==11;
        int requiredLevel=jewel?.Minimum ?? (hope ? 1 : 90);
        if (PostgresUp || row.Level<requiredLevel || !AllowedBagPosition(row,paper,slot) || LockedInBag(row,slot) ||
            spec.Profession!="" && !WeavingReady(row,slot,paper,spec.Profession,requiredLevel,jewel?.Rank ?? 8,out _,out reason)) return null;
        lock (_gate)
        {
            var started=DateTimeOffset.UtcNow;
            var bag=GetInventory(row);
            if (!_file.Characters.Contains(row) || bag.Select(x=>x.Slot).Distinct().Count()!=bag.Count ||
                EquipmentMetadata.WornSlot(spec.Input)!=spec.Part ||
                EquipmentMetadata.WornSlot(spec.Output)!=spec.Part) return null;
            var matches=bag.Where(x=>x.ItemId==spec.Input).ToArray();
            reason=matches.Length>1 ? "请在背包中只保留一件要升级的同名装备。" :
                "请把图纸指定的装备放入背包并解除道具锁。";
            if (matches.Length!=1 || matches[0].Count!=1) return null;
            int from=matches[0].Slot;
            if (from is <9 or >64 || !AllowedBagPosition(row,spec.Input,from) || LockedInBag(row,from)) return null;

            reason="源装备含本图纸无法保留的属性，或换装登记已变化。";
            var donor=GetCraftState(row).GetValueOrDefault(from) ?? new CraftState(spec.Input);
            if (!CanInherit(donor,spec.Input) || donor.Fusion!=null || donor.Forge>(hope || terra ? 8 : 0) || donor.TitleEnchant!=0 ||
                donor.Value is <0 or >ushort.MaxValue || donor.Type==0 && donor.Value!=0 ||
                !string.IsNullOrEmpty(donor.Myth) || !string.IsNullOrEmpty(donor.Gems) ||
                !spec.Sockets && donor.Emblems is {Length:>0} || donor.Emblems is {Length:0} ||
                GetUnsealed(row).ContainsKey(from) || GetChangeAbility(row).ContainsKey(from)) return null;
            var loadout=SkillSwitchCN.Read(row);
            if (loadout==null || loadout.Parts.Any(p=>p.List==0 && p.Slot==from && p.Item!=spec.Input)) return null;
            var costs=new List<(uint,int,long,long)>{(0u,slot,paper,1),(0u,from,spec.Input,1)};
            if (!WeavingMaterials(row,spec.Materials,costs,out reason) ||
                PrepareBagRemoval(row,costs,out var remaining) is not {} paid) return null;
            reason="制作材料、装备或登记位置已变化，请重新打开图纸。";
            remaining.Add((from,spec.Output,1));
            if (WriteReceivedItems(row,paid.ToJsonString(),remaining) is not {} state) return null;
            var target=donor with {Item=spec.Output,Quality=0};
            var root=JsonNode.Parse(state)!.AsObject();
            if ((root["equipment_craft"]??=new JsonObject()) is not JsonObject craft ||
                craft.ContainsKey(from.ToString())) return null;
            craft[from.ToString()]=JsonSerializer.SerializeToNode(target);
            state=root.ToJsonString();
            if (loadout.Parts.Any(p=>p.List==0 && p.Slot==from))
            {
                var parts=loadout.Parts.Select(p=>p.List==0 && p.Slot==from ? p with {Item=spec.Output} : p).ToArray();
                state=SkillSwitchCN.Write(state,loadout with {Parts=parts});
            }
            var after=row with {StateJson=state};
            if (!GetCraftState(after).TryGetValue(from,out var saved) ||
                (saved with {Emblems=null})!=(target with {Emblems=null}) ||
                !(saved.Emblems??[]).SequenceEqual(target.Emblems??[]) ||
                !GetInventory(after).OrderBy(x=>x.Slot).SequenceEqual(remaining.OrderBy(x=>x.Slot)) ||
                CrossedBagExpiry(row,started,remaining)) return null;
            if (SaveWeaving(row,after,costs,from,spec.Output,"") is not {} receipt) return null;
            if (jewel!=null) return receipt with {Name="首饰设计图",Trace="jewel-weaving25"};
            if (terra) return receipt with {Name="泰拉复苏设计图",Trace="terra-weaving25"};
            return hope ? receipt with {Name="深渊之鳞武器设计图",Trace="hope-weaving25"}
                        : receipt with {Name="卢克设计图",Trace="luke-weaving25"};
        }
    }
}

public sealed partial class GameServer
{
    // C507 动作 136 与融合精髓相同，哈林图纸的目标仅限专属 37 件誓约之缚武器。
    private async Task<bool> UseHarlemWeaponDrawingAsync(Stream stream,GameSession s,byte[] body,CharRow row,ushort slot)
    {
        CharRow? saved=null;
        if (s.Phase=="Town" && s.SpecialRunKind==0 && row.Level>=95 && body[2]==0 &&
            BitConverter.ToUInt32(body,3)==0 && BitConverter.ToUInt32(body,11)==0 &&
            !GoodsReplay(s,row.Id,507,body))
            saved=_store.UpgradeExpeditionGear(row,slot,NativeDungeonDrawings.HarlemPaper,BitConverter.ToInt32(body,15),out _);
        if (saved!=null)
        {
            GoodsReplay(s,row.Id,507,body,true);
            ApplyTicketRow(s,saved);
        }
        await SendNativeActionResultAsync(stream,s,slot,body[2],136,saved!=null);
        if (saved!=null)
        {
            await SendCraftChangesAsync(stream,s,row);
            if (SkillSwitchCN.Has(row)) await SendSwitchInventoryAsync(stream,s,"harlem-weapon-switch1361");
        }
        return true;
    }
}
