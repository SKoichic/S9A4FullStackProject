using System;using System.Linq;using System.Collections.Generic;using System.Text.Json.Nodes;
namespace FreshRoot;
// 同类物品分开不堆叠（2026-12-26 实证：背包典藏币 490985050 分 68+10
// 两叠、账号仓库一次性增幅器/+10 券多个变体 ID 图示相同分开显示）。
// 存入拖到空位时客户端送显式目标格，旧逻辑只在 target=65535 自动时
// 才找既有叠，显式空位一律另开一叠；发放路径偶尔也直接另开。
// 修法：存入/取出显式空位改并入既有同 ID 叠（PlanPersonalCargo），
// 进城时把背包/个人仓库/账号仓库既有同 ID 无属性叠合并，总量不变。
// 装备（category 9）、SeparateCopies 单件、带逐格属性（开封/耐久/
// 打造/异变/到期）的叠不合；共享石只合相同到期。
public sealed partial class CharStore {
 internal static List<(int Slot,long ItemId,long Count)> MergeStackRows(
     List<(int Slot,long ItemId,long Count)> items,
     Func<int,bool> attributed, Func<int,long,long> stoneEnd)
 {
  var result=new List<(int Slot,long ItemId,long Count)>();
  foreach(var group in items.GroupBy(i=>i.ItemId))
  {
   var rows=group.OrderBy(i=>i.Slot).ToList();
   bool stackable=rows.Count>1 && !SeparateCopies(group.Key) &&
       CategoryRange(group.Key).Start!=9;
   if(!stackable){result.AddRange(rows);continue;}
   // 带属性的叠原样保留，只合无属性的。
   result.AddRange(rows.Where(i=>attributed(i.Slot)));
   foreach(var part in rows.Where(i=>!attributed(i.Slot))
       .GroupBy(i=>SharedStone(group.Key)?stoneEnd(i.Slot,group.Key):0L))
   {
    long capacity=StackCapacity(group.Key);
    long remaining=part.Sum(i=>i.Count);
    foreach(var row in part.OrderBy(i=>i.Slot))
    {
     if(remaining<=0)break;
     long take=Math.Min(capacity,remaining);
     result.Add((row.Slot,group.Key,take));
     remaining-=take;
    }
   }
  }
  return result.OrderBy(i=>i.Slot).ToList();
 }
 private static bool SameRows(List<(int Slot,long ItemId,long Count)> a,
     List<(int Slot,long ItemId,long Count)> b)=>
  a.Count==b.Count && a.OrderBy(i=>i.Slot).SequenceEqual(b.OrderBy(i=>i.Slot));
 // 进城合并既有分开叠。无重复时不写存档、回原列。
 public CharRow NormalizeStacks(CharRow expected,System.Text.Json.Nodes.JsonObject cargoSnapshot=null)
 {
  if(expected==null)return null;
  var row=expected;
  var root=JsonNode.Parse(row.StateJson)!.AsObject();
  bool Attributed(int key)=>new[]{"unsealed","durability","equipment_craft",
      "change_ability",AdventureExpiry}.Any(name=>
      root[name] is JsonObject attrs && attrs.ContainsKey(key.ToString()));
  var bag=GetInventory(row);
  var mergedBag=MergeStackRows(bag,slot=>Attributed(slot),
      (slot,item)=>StoneEnd(root,slot));
  var cargo=GetPersonalCargo(row);
  var mergedCargo=MergeStackRows(cargo,slot=>Attributed(131072+slot),
      (slot,item)=>StoneEnd(root,131072+slot));
  if(!SameRows(bag,mergedBag)||!SameRows(cargo,mergedCargo))
  {
   var next=JsonNode.Parse(WithInventory(row.StateJson,mergedBag))!.AsObject();
   next["personal_cargo_items"]=new JsonArray(mergedCargo
       .Select(i=>(JsonNode)new JsonArray(i.Slot,i.ItemId,i.Count)).ToArray());
   var saved=CommitCharacterState(row,next.ToJsonString());
   if(saved!=null)row=saved;
  }
  // 账号仓库同样合并（属性键带 131072 偏移）。
  var snapshot=cargoSnapshot ?? AccountCargoSnapshot(row.AccountId);
  if(snapshot["Items"] is JsonArray items && items.Count>1)
  {
   var rows=items.Select(n=>(n![0]!.GetValue<int>(),n[1]!.GetValue<long>(),
       n[2]!.GetValue<long>())).ToList();
   var attrs=snapshot["Attributes"] as JsonObject;
   bool CargoAttributed(int slot)=>attrs!=null && CargoAttributes.Any(name=>
       attrs[name] is JsonObject o && o.ContainsKey((131072+slot).ToString()));
   var merged=MergeStackRows(rows,CargoAttributed,(slot,item)=>0L);
   if(!SameRows(rows,merged))
   {
    var next=(JsonObject)snapshot.DeepClone();
    next["Items"]=new JsonArray(merged
        .Select(i=>(JsonNode)new JsonArray(i.Slot,i.ItemId,i.Count)).ToArray());
    var saved=CommitAccountCargoItems(row,row.StateJson,snapshot,next);
    if(saved!=null)row=saved;
   }
  }
  return row;
 }
 internal static string StackMergeSelfTest()
 {
  var checks=new List<(string Name,bool Ok)>();
  void Check(string name,bool ok)=>checks.Add((name,ok));
  // 典藏币 68+10 合一叠，总量不变、保留首格。
  var coin=MergeStackRows(new(){(132,490985050,68),(133,490985050,10)},
      _=>false,(s,i)=>0);
  Check("coin-merge",coin.Count==1&&coin[0]==(132,490985050L,78L));
  // 带属性叠不合。
  var attr=MergeStackRows(new(){(10,3332,5),(11,3332,7)},
      slot=>slot==11,(s,i)=>0);
  Check("attributed-kept",attr.Count==2&&attr.Sum(i=>i.Count)==12);
  // 装备不合。
  var gear=MergeStackRows(new(){(9,100270604,1),(10,100270604,1)},
      _=>false,(s,i)=>0);
  Check("gear-kept",gear.Count==2);
  // 超堆叠上限分叠保留总量。
  long cap=StackCapacity(2749134);
  var over=MergeStackRows(new(){(20,2749134,cap),(21,2749134,cap)},
      _=>false,(s,i)=>0);
  Check("capacity-split",over.Count==2&&over.Sum(i=>i.Count)==cap*2&&
      over.All(i=>i.Count<=cap));
  int failed=checks.Count(c=>!c.Ok);
  return $"stack-merge-selftest {(failed==0?"PASS":"FAIL")} "+
      string.Join(" ",checks.Select(c=>$"{c.Name}={(c.Ok?1:0)}"));
 }
}
