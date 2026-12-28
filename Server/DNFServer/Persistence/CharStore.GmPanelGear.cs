#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
namespace FreshRoot;

internal static partial class AmalgamationCN
{
    // 沿用名望计算中的单向配对表，不按套装名或件数猜测羁绊。
    internal static uint PanelPartner(uint item,IEnumerable<uint> worn)
        => worn.FirstOrDefault(other=>Partner(item,other));
}

public sealed partial class CharStore
{
    private static int[][] PanelRolls(long id)
    {
        if(!EquipmentAdjustments.Data.Value.Myth.TryGetValue(id,out var rolls)||rolls.Length is <1 or >5||rolls.Any(x=>x.Length==0))return [];
        return rolls.Select(x=>x.Distinct().Order().Select(b=>(int)b).ToArray()).ToArray();
    }
    private static int[] PanelBytes(string? value)=>string.IsNullOrEmpty(value)?[]:
        value.Length==10&&value.All(Uri.IsHexDigit)?Convert.FromHexString(value).Select(v=>(int)v).ToArray():[];
    private static bool PanelOzma(long id)=>EpicChoiceCN.OzmaOption(OzmaChange.Basic((uint)id),true)!=null;
    private static bool PanelEchoHost(CharRow row,int slot,long id,CraftState gear)=>
        (gear.Myth is "" or "0000000000" or null)&&AmalgamationCN.Match(id,10316033)&&FusionCandidate(row,slot,id,gear);
    private static bool PanelFusion(long id,FusionPart f)=>AmalgamationCN.Valid(f)&&AmalgamationCN.Match(id,f.Item);
    private static PurgatoryOptions.Rule? PanelAbilityRule(long id,int slot,ChangeAbilityState? prior,JsonNode? raw)
    {
        if(RemodelCN.DefaultLight(id)!=0||PurgatoryOptions.Find(id) is not {} rule)return null;
        if(raw==null)return prior==null?rule:null;
        if(raw is not JsonObject map)return null;
        if(!map.TryGetPropertyValue(slot.ToString(),out var entry))return prior==null?rule:null;
        return entry is JsonArray {Count:2}&&prior!=null&&prior.Item==id&&rule.Valid(prior.Packed)?rule:null;
    }
    private static object PanelGear(CharRow row)
    {
        var states=GetCraftState(row);
        var marks=GetChangeAbility(row);
        var raw=JsonNode.Parse(row.StateJson)?["change_ability"];
        // 与 GrowthFame / AmalgamationCN.Fame 相同。锁定装备仍穿在身上，不能按可编辑清单计件。
        var worn=GetEquipment(row).Where(e=>e.EquipSlot is >=11 and <=23&&e.ItemId>0).DistinctBy(e=>e.EquipSlot)
            .Where(e=>states.TryGetValue(65536+e.EquipSlot,out var c)&&c.Item==e.ItemId&&c.Fusion is {} f&&PanelFusion(e.ItemId,f))
            .ToDictionary(e=>65536+e.EquipSlot,e=>states[65536+e.EquipSlot].Fusion!.Item);
        int sirocco=worn.Values.Count(material=>AmalgamationCN.Group(material)==2);
        var list=JsonSerializer.SerializeToElement(GmGear(row,true)).EnumerateArray()
            .Where(x=>!PcRoomRental.IsRental(x.GetProperty("item").GetInt64())&&!PrivilegeRentals.Contains(x.GetProperty("item").GetInt64()));
        return new{sirocco,gear=list.Select(entry=>{
            long id=entry.GetProperty("item").GetInt64();
            int slot=entry.GetProperty("slot").GetInt32();
            var gear=states.GetValueOrDefault(slot)??new CraftState(id);
            var prior=marks.GetValueOrDefault(slot);
            var rule=PanelAbilityRule(id,slot,prior,raw);
            bool light=RemodelCN.DefaultLight(id)!=0;
            bool remodel=RemodelCN.CanRemodel(id);
            bool linked=gear.Fusion is {} f&&PanelFusion(id,f);
            int link=linked?AmalgamationCN.Group(gear.Fusion!.Item):0;
            bool active=worn.ContainsKey(slot);
            bool ozma=gear.Fusion==null&&PanelOzma(id);
            bool canLink=PanelEchoHost(row,slot,id,gear);
            string echoHint=!canLink&&gear.Fusion==null&&AmalgamationCN.Match(id,10316033)
                ? (gear.Myth is "" or "0000000000" or null ? "添加残香前，请先穿戴绑定或解封该武器。" : "已有自定义词条占用残香位置。")
                : "";
            return new{slot,item=id,level=gear.Upgrade,attribute=gear.Type,forge=gear.Forge,weapon=WornSlotForEquipment(id)==11,
                canEnhance=entry.GetProperty("canEnhance").GetBoolean(),maxLevel=entry.GetProperty("maxLevel").GetInt32(),
                remodel,myth=gear.Fusion==null&&!ozma?PanelRolls(id):[],values=PanelBytes(gear.Myth),
                ability=rule!=null?(prior?.Packed??0u):0u,family=rule?.Type.ToString(),
                light,lightValues=light&&prior!=null&&prior.Item==id&&RemodelCN.ValidLight(prior.Packed)
                    ?prior.Bytes().Take(3).Select(b=>(int)b).ToArray():[],

                choices=rule==null?[]:Enumerable.Range(1,255).Where(n=>rule.Valid((uint)n)).Select(n=>new{id=n,best=(int)rule.Master((uint)n)}).ToArray(),
                ozma,link,material=gear.Fusion?.Item,options=linked?PanelBytes(gear.Fusion!.Options):[],active,
                partner=active&&link==2?AmalgamationCN.PanelPartner(gear.Fusion!.Item,worn.Values):0u,
                canLink,echoHint};
        }).ToArray()};
    }

    // 快照只记录目标格。只改实际变化的字段，保留其余格与融合材料的原有数据。
    private static string PanelGearState(string state,int slot,CraftState before,CraftState gear)
    {
        var root=JsonNode.Parse(state)!.AsObject();
        var records=(root["equipment_craft"]??=new JsonObject()).AsObject();
        var current=(records[slot.ToString()]??=JsonSerializer.SerializeToNode(before)!).AsObject();
        if(before.Upgrade!=gear.Upgrade)current["Upgrade"]=gear.Upgrade;
        if(before.Type!=gear.Type)current["Type"]=gear.Type;
        if(before.Value!=gear.Value)current["Value"]=gear.Value;
        if(before.Forge!=gear.Forge)current["Forge"]=gear.Forge;
        if(before.Myth!=gear.Myth)current["Myth"]=gear.Myth;
        if(gear.Fusion is {} f&&before.Fusion!=f)
        {
            if(before.Fusion==null)current["Fusion"]=JsonSerializer.SerializeToNode(f);
            else
            {
                var link=current["Fusion"]!.AsObject();
                link["Options"]=f.Options;
                if(f.Source is {} source)
                {
                    if(before.Fusion.Source==null)link["Source"]=JsonSerializer.SerializeToNode(source);
                    else link["Source"]!["Myth"]=source.Myth;
                }
            }
        }
        return root.ToJsonString();
    }

    private object PanelGearWrite(CharRow row,JsonElement edit)
    {
        int slot=edit.Number("slot",0,65536+OffHandSlot);
        uint item=(uint)edit.Number("item",1,int.MaxValue);
        // 与背包删除、黑鸦遴选一样，位置冲突时不能按其中一件覆盖共用的打造键。
        int matches=slot>=65536?GetEquipment(row).Count(x=>x.EquipSlot==slot-65536):
            GetInventory(row).Count(x=>x.Slot==slot);
        var target=JsonSerializer.SerializeToElement(GmGear(row,true)).EnumerateArray()
            .FirstOrDefault(e=>e.GetProperty("slot").GetInt32()==slot&&e.GetProperty("item").GetUInt32()==item);
        if(matches!=1||target.ValueKind!=JsonValueKind.Object
            ||PcRoomRental.IsRental(item)||PrivilegeRentals.Contains(item))
            throw new InvalidDataException("该装备已锁定、租赁中或位置已变化。");
        var before=GetCraftState(row).GetValueOrDefault(slot)??new CraftState(item);
        var gear=before;
        var state=row.StateJson;
        switch(edit.ActionName())
        {
            case "enhance":
                if(!target.GetProperty("canEnhance").GetBoolean())
                    throw new InvalidDataException("该装备当前不能调整打造或改造阶段。");
                bool remodel=RemodelCN.CanRemodel(item);
                int level=edit.Number("level",0,target.GetProperty("maxLevel").GetInt32());
                int type=edit.Number("type",0,remodel?0:4);
                bool canForge=!remodel&&WornSlotForEquipment(item)==11;
                var forge=(byte)edit.Number("forge",0,canForge?8:0);
                gear=gear with{Upgrade=level,Type=type,Value=type==gear.Type?gear.Value:0,Forge=canForge?forge:gear.Forge};
                break;
            case "ability":
                var prior=GetChangeAbility(row).GetValueOrDefault(slot);
                var rule=PanelAbilityRule(item,slot,prior,JsonNode.Parse(state)?["change_ability"]);
                uint option=(uint)edit.Number("value",0,255);
                if(rule==null||option!=0&&!rule.Valid(option))
                    throw new InvalidDataException("不适用的黑鸦遴选编号。");
                if((prior?.Packed??0)==option)
                    throw new InvalidDataException("黑鸦遴选没有变化。");
                state=WithChangeAbility(state,slot,item,option);
                return PanelSave(row,state,"黑鸦遴选",slot);
            case "myth":
                var pool=PanelRolls(item);
                var rolls=edit.GetProperty("rolls").EnumerateArray().Select(v=>v.GetInt32()).ToArray();
                if(gear.Fusion!=null||PanelOzma(item)||pool.Length==0||pool.Length!=rolls.Length||rolls.Where((n,i)=>!pool[i].Contains(n)).Any())
                    throw new InvalidDataException("神话词条与本版装备表不符。");
                byte[] data=new byte[5];
                for(int i=0;i<rolls.Length;i++)data[i]=(byte)rolls[i];
                gear=gear with{Myth=Convert.ToHexString(data)};
                break;
            case "echo":
            {
                uint material=(uint)edit.Number("material",1,int.MaxValue);
                if(AmalgamationCN.Group(material) is not (1 or 3)||!AmalgamationCN.Match(item,material)||
                   (gear.Fusion is {} old ? old.Item!=material||!PanelFusion(item,old) : !PanelEchoHost(row,slot,item,gear)))
                    throw new InvalidDataException("请检查武器、绑定与词条状态，已有融合须保留有效原材料。");
                string hex=edit.Number("first",1,18).ToString("X2")+edit.Number("second",1,18).ToString("X2")+"000000";
                var fusion=gear.Fusion is {} originalLink ? originalLink with{Options=hex} : new FusionPart(material,null,null,null,hex);
                if(!AmalgamationCN.Valid(fusion))throw new InvalidDataException("残香属性不符。");
                gear=gear with{Fusion=fusion};
                break;
            }
            case "ozma":
            {
                string hex=edit.Number("tier",1,3).ToString("X2")+"00000000";
                if(gear.Fusion is {} f&&AmalgamationCN.Group(f.Item)==4&&PanelFusion(item,f))
                {
                    if(f.Options==hex)throw new InvalidDataException("奥兹玛词条没有变化。");
                    var original=f.Source??new CraftState(f.Item);
                    gear=gear with{Fusion=f with{Options=hex,Source=original with{Myth=hex}}};
                }
                else if(gear.Fusion==null&&PanelOzma(item))gear=gear with{Myth=hex};
                else throw new InvalidDataException("请选择奥兹玛装备或已融合部位。");
                break;
            }
            default:throw new InvalidDataException("未知装备操作。");
        }
        if(gear==before)throw new InvalidDataException("装备词条没有变化。");
        return PanelSave(row,PanelGearState(state,slot,before,gear),"装备词条",slot);
    }
}
