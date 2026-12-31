using System;using System.Linq;using System.Collections.Generic;using System.Text.Json.Nodes;
namespace FreshRoot;
public sealed partial class CharStore {
 public static List<(int Slot,long ItemId,long Count)> GetPersonalCargo(CharRow row)=>
  ReadPersonalCargo(JsonNode.Parse(row.StateJson)!.AsObject());
 private static List<(int Slot,long ItemId,long Count)> ReadPersonalCargo(JsonObject root){
  var rows=root["personal_cargo_items"] as JsonArray;

  bool expired=OldSpiritCargo(root), raidExpired=OldRaidCargo(root), pcExpired=OldPcCargo(root), specialExpired=OldSpecialCargo(root);
  bool mondayExpired=OldMondayCargo(root);
  bool monthlyExpired=OldMonthlyCargo(root);
  if(rows==null)return new();
  var result=new List<(int Slot,long ItemId,long Count)>(rows.Count);
  foreach(var n in rows){
   long item=n![1]!.GetValue<long>();
   if(expired && item==SpiritStone)continue;
   if((VoucherDays(item)!=0 || SharedStone(item)) &&
      VoucherExpired(root,131072+n[0]!.GetValue<int>(),item,DateTimeOffset.UtcNow.ToUnixTimeSeconds()))continue;
   if((pcExpired && DailyShopItem(item)) || (specialExpired && SpecialWeekly(item)) ||
      (mondayExpired && MondayCashItem(item)) || (monthlyExpired && MonthlyCashItem(item)) ||
      (raidExpired && RaidWeeklyItem(item)))continue;
   result.Add((n[0]!.GetValue<int>(),item,n[2]!.GetValue<long>()));
  }
  return result;
 }
 public (CharRow Row,int Slot) MovePersonalCargo(CharRow expected,bool deposit,int sourceSlot,int targetSlot,uint count,long expectedItem){var plan=PlanPersonalCargo(expected,deposit,sourceSlot,targetSlot,count,expectedItem);return(plan.State==null?null:CommitCharacterState(expected,plan.State),plan.Slot);}
 // C2S op19 same-list cargo drag mirrors the bag rearrange wire format: the
 // first slot is the drop target (item code 0 if empty), the second is the
 // carried slot (its item code arrives in the destination instance field).
 // Swap the two cargo slots and move all per-slot metadata with them.
 public (CharRow Row,int Slot) MovePersonalCargoWithin(CharRow expected,int targetSlot,int sourceSlot,uint targetCode,uint sourceCode,uint count){var plan=PlanPersonalCargoWithin(expected,targetSlot,sourceSlot,targetCode,sourceCode,count);return(plan.State==null?null:CommitCharacterState(expected,plan.State),plan.Slot);}
 private (string State,int Slot) PlanPersonalCargoWithin(CharRow expected,int targetSlot,int sourceSlot,uint targetCode,uint sourceCode,uint count){
  if(expected==null||targetSlot==sourceSlot||targetSlot<0||sourceSlot<0)return(null,0);
  int capacity=GetCargoCapacity(expected);
  if(targetSlot>=capacity||sourceSlot>=capacity)return(null,0);
  var items=GetPersonalCargo(expected);
  if(items.Count>capacity||items.Select(i=>i.Slot).Distinct().Count()!=items.Count)return(null,0);
  static long Code(uint code)=>code==uint.MaxValue?0L:code;
  var source=items.SingleOrDefault(i=>i.Slot==sourceSlot);
  var target=items.SingleOrDefault(i=>i.Slot==targetSlot);
  if(source.ItemId<=0||Code(targetCode)!=target.ItemId||Code(sourceCode)!=source.ItemId)return(null,0);
  // The native storage drag sends count 0 for a whole-stack move/swap. Accept
  // an explicit full-stack count as well, but never split a cargo stack here.
  if(count!=0&&count!=(uint)source.Count)return(null,0);
  var root=JsonNode.Parse(expected.StateJson)!.AsObject();
  if(LockedForCraft(root,131072+sourceSlot)||LockedForCraft(root,131072+targetSlot))return(null,0);
  items.Remove(source);
  if(target.ItemId>0)items.Remove(target);
  items.Add((targetSlot,source.ItemId,source.Count));
  if(target.ItemId>0)items.Add((sourceSlot,target.ItemId,target.Count));
  items.Sort((a,b)=>a.Slot.CompareTo(b.Slot));
  root["personal_cargo_items"]=new JsonArray(items.Select(i=>(JsonNode)new JsonArray(i.Slot,i.ItemId,i.Count)).ToArray());
  int fromKey=131072+sourceSlot,toKey=131072+targetSlot;
  foreach(string name in new[]{"unsealed","durability","equipment_craft","change_ability"})
  {
   if(root[name] is not JsonObject attrs)continue;
   var from=attrs[fromKey.ToString()]?.DeepClone();
   var to=attrs[toKey.ToString()]?.DeepClone();
   attrs.Remove(fromKey.ToString());attrs.Remove(toKey.ToString());
   if(from!=null)attrs[toKey.ToString()]=from;
   if(to!=null)attrs[fromKey.ToString()]=to;
  }
  SetSpiritWeek(root,SpiritCargoWeek,items.Any(i=>i.ItemId==SpiritStone));
  SetRaidWeek(root,RaidCargoWeek,items.Any(i=>RaidWeeklyItem(i.ItemId)));
  SetPcDay(root,PcCargoDay,items.Any(i=>DailyShopItem(i.ItemId)));
  SetSpiritWeek(root,SpecialCargoWeek,items.Any(i=>SpecialWeekly(i.ItemId)));
  SetMondayWeek(root,MondayCargoWeek,items.Any(i=>MondayCashItem(i.ItemId)));
  SetMonthlyStamp(root,MonthCargoKey,items.Any(i=>MonthlyCashItem(i.ItemId)));
  var mapping=new Dictionary<int,int>{{fromKey,toKey},{toKey,fromKey}};
  string state=MoveAdventureTimes(expected,root.ToJsonString(),mapping);
  return(state,targetSlot);
 }
 // WithInventory refreshes the whole bag's stamps. A transfer also stamps
 // every surviving cargo row, including goods unrelated to the selected slot.
 private static bool CrossedInventoryReset(DateTimeOffset started,DateTimeOffset ended,
  List<(int Slot,long ItemId,long Count)> bag,List<(int Slot,long ItemId,long Count)> cargo=null){
  if(FatigueRules.FatigueDay(started)==FatigueRules.FatigueDay(ended))return false;
  bool month=CashShopMonth(started)!=CashShopMonth(ended);
  bool monday=ShopWeek(started)!=ShopWeek(ended);
  bool thursday=DungeonCountsWeek(started)!=DungeonCountsWeek(ended);
  bool saturday=RaidTicketWeek(started)!=RaidTicketWeek(ended);
  bool Affected(long id)=>DailyShopItem(id) || (month && MonthlyCashItem(id)) ||
   (monday && MondayCashItem(id)) || (thursday && (id==SpiritStone || SpecialWeekly(id))) ||
   (saturday && RaidWeeklyItem(id));
  foreach(var entry in bag)if(Affected(entry.ItemId))return true;
  if(cargo!=null)foreach(var entry in cargo)if(Affected(entry.ItemId))return true;
  return false;
 }
 private (string State,int Slot) PlanPersonalCargo(CharRow expected,bool deposit,int sourceSlot,int targetSlot,uint count,long expectedItem,int capacity=-1,DateTimeOffset? beganAt=null){

  if(expected==null||count==0||count>StackCapacity(expectedItem))return(null,0);
  var transferStarted=beganAt ?? DateTimeOffset.UtcNow;
  var bag=GetInventory(expected);
  // Reuse this read-only snapshot for all lock and stone checks in this plan.
  var original=JsonNode.Parse(expected.StateJson)!.AsObject();
  var cargo=ReadPersonalCargo(original);
  var source=deposit?bag:cargo;
  var target=deposit?cargo:bag;
  int sourceIndex=FindUniqueBagSlot(source,sourceSlot);
  if(sourceIndex<0)return(null,0);
  var positions=new Dictionary<int,int>(target.Count);
  for(int i=0;i<target.Count;++i)
   if(!positions.TryAdd(target[i].Slot,i))return(null,0);
  var item=source[sourceIndex];
  if(deposit && GetCraftState(expected).GetValueOrDefault(sourceSlot) is { GrowthUntil: > 0 } temporary &&
     temporary.Item == item.ItemId) return(null,0);
  if(item.ItemId<=0||item.ItemId!=expectedItem||item.Count<count||
     deposit&&(sourceSlot<3||sourceSlot is >=177 and <=232||LockedForCraft(original,sourceSlot)))return(null,0);
  var category=CategoryRange(item.ItemId).Start;
  if(deposit&&category==177)return(null,0);
  bool gear=category==9;
  bool single=SeparateCopies(item.ItemId);
  if(single&&(count!=1||item.Count!=1))return(null,0);
  int cargoEnd=(capacity<0?(int)GetCargoCapacity(expected):capacity)-1;
  if(!deposit&&(sourceSlot<0||sourceSlot>cargoEnd))return(null,0);
  var range=deposit?(Start:0,End:cargoEnd):BagRange(expected,item.ItemId);
  bool Allowed(int slot)=>deposit?slot>=0&&slot<=cargoEnd:
      // Old collection drops could be misfiled as potions and put in storage.
      // Allow withdrawal only into a valid unlocked slot of their own tab.
      slot>=3&&(slot is not (>=177 and <=232)||QuestCollectionDrops.IsQuestItem(item.ItemId))&&
      AllowedBagPosition(expected,item.ItemId,slot)&&!LockedForCraft(original,slot);
  var dates=SharedStone(item.ItemId) ? original : null;
  bool CanStackAt(int slot)=>dates==null ||
   StoneEnd(dates,deposit?sourceSlot:131072+sourceSlot)==StoneEnd(dates,deposit?131072+slot:slot);
  // 从金库取出时客户端可能按自身材料/消耗品判断给出目标槽，超出 CategoryRange 时自动落到可叠加槽或该栏第一个空槽。
  if(targetSlot==ushort.MaxValue || (!deposit && (targetSlot<range.Start || targetSlot>range.End)))
  {
   var stack=single?default:target.FirstOrDefault(i=>i.ItemId==item.ItemId&&i.Count<=StackCapacity(item.ItemId)-count&&Allowed(i.Slot)&&CanStackAt(i.Slot));
   if(stack.ItemId>0)targetSlot=stack.Slot;
   else
   {
    targetSlot=Enumerable.Range(range.Start,range.End-range.Start+1).FirstOrDefault(pos=>!positions.ContainsKey(pos)&&Allowed(pos),-1);
    if(targetSlot<0&&!deposit&&range.Start==65)
      targetSlot=Enumerable.Range(3,6).FirstOrDefault(pos=>!positions.ContainsKey(pos)&&Allowed(pos),-1);
   }
  }
  // 显式拖到空位也并入既有同 ID 叠，不另开一叠（2026-12-26
  // 仓库同类分开实证）；装备/单件维持原位。
  if(!single&&targetSlot!=ushort.MaxValue&&
     !target.Any(i=>i.Slot==targetSlot))
  {
   var stack=target.FirstOrDefault(i=>i.ItemId==item.ItemId&&
       i.Count<=StackCapacity(item.ItemId)-count&&Allowed(i.Slot)&&CanStackAt(i.Slot));
   if(stack.ItemId>0)targetSlot=stack.Slot;
  }
  if(!Allowed(targetSlot))return(null,0);
  var other=positions.TryGetValue(targetSlot,out int targetIndex)?target[targetIndex]:default;
  if(other.ItemId>0&&(other.ItemId!=item.ItemId||single)||other.Count>StackCapacity(item.ItemId)-count)return(null,0);
  source.RemoveAt(sourceIndex);
  if(item.Count>count)source.Add((sourceSlot,item.ItemId,item.Count-count));
  if(other.ItemId>0)target.RemoveAt(targetIndex);
  target.Add((targetSlot,item.ItemId,other.Count+count));
  // Every accepted transfer changes the bag. Its writer returns the original
  // string on failure, in which case cargo must not be committed on its own.
  var written=WithInventory(expected.StateJson,bag);
  if(ReferenceEquals(written,expected.StateJson))return(null,0);
  var root=JsonNode.Parse(written)!.AsObject();
  root["personal_cargo_items"]=new JsonArray(cargo.OrderBy(i=>i.Slot).Select(i=>(JsonNode)new JsonArray(i.Slot,i.ItemId,i.Count)).ToArray());
  SetSpiritWeek(root,SpiritCargoWeek,cargo.Any(i=>i.ItemId==SpiritStone));
  SetRaidWeek(root,RaidCargoWeek,cargo.Any(i=>RaidWeeklyItem(i.ItemId)));
  SetPcDay(root,PcCargoDay,cargo.Any(i=>DailyShopItem(i.ItemId)));
  SetSpiritWeek(root,SpecialCargoWeek,cargo.Any(i=>SpecialWeekly(i.ItemId)));
  SetMondayWeek(root,MondayCargoWeek,cargo.Any(i=>MondayCashItem(i.ItemId)));
  SetMonthlyStamp(root,MonthCargoKey,cargo.Any(i=>MonthlyCashItem(i.ItemId)));
  int from=deposit?sourceSlot:131072+sourceSlot,to=deposit?131072+targetSlot:targetSlot;
  if(gear&&!MoveSortedAttributes(expected,root,new Dictionary<int,int>{[from]=to}))return(null,0);
  string state=root.ToJsonString();
  if(SharedStone(item.ItemId))
  {
   state=MoveStoneCount(expected,state,from,to,item.Count>count,other.ItemId>0,item.ItemId);
   if(state==null)return(null,0);
  }
  else if(AdventureRules.Product(item.ItemId)!=null || VoucherDays(item.ItemId)>0)
   state=MoveAdventureTimes(expected,state,new Dictionary<int,int>{[from]=to});
  // Both deposits and withdrawals stamp both containers. Discard a plan
  // straddling a 06:00 reset rather than carrying dated goods into a new cycle.
  if(CrossedInventoryReset(transferStarted,DateTimeOffset.UtcNow,bag,cargo) ||
     CrossedBagExpiry(expected,transferStarted,bag))return(null,0);
  return(state,targetSlot);
 }
}
public static partial class Packets {
 public static byte[] PersonalCargo13(CharRow row)
 {
  var items=CharStore.GetPersonalCargo(row);
  // N13 金库为 5 字节头、每项 153 字节及一个零尾字节，不再逐项生成 N14 再跳过包头。
  byte[] data=new byte[checked(5 + items.Count * 153 + 1)];
  data[0]=2;
  System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(1,2),CharStore.GetCargoCapacity(row));
  System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(3,2),(ushort)items.Count);
  // No item rows consume seals or durability. Keep the personal cargo trailer.
  if(items.Count==0)return data;
  var seals=CharStore.GetUnsealed(row).Where(p=>p.Key>=131072&&p.Key<196608).ToDictionary(p=>p.Key-131072,p=>p.Value);var dur=CharStore.GetDurability(row).Where(p=>p.Key>=131072&&p.Key<196608).ToDictionary(p=>p.Key-131072,p=>p.Value);
  int offset=5;
  foreach(var item in items.OrderBy(i=>i.Slot))
  {
   FillInventoryRow153(data.AsSpan(offset,153),item.Slot,item.ItemId,item.Count,seals,dur);
   offset+=153;
  }
  return data;
 }
}
