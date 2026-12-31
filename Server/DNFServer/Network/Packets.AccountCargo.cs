using System;using System.Linq;using System.Collections.Generic;using System.Text.Json;using System.Text.Json.Nodes;

// 2026-12-31 自 CharStore.AccountCargoItems.cs 原样迁出（该文件已归档至 CharStoreArchive/）。
// C13 账号金库物品包（AccountCargoItems13）与租赁/打造属性投影（ExpiryProjection/ApplyCraftAttributes）。

namespace FreshRoot;
public static partial class Packets {
 // 租赁装备（网咖史诗/武器、优享主套/增益套）物品行 +56 客户端按
 // 「剩余秒数」读（对照 95JP 租赁投影：+0x38 为剩余秒，存档保留 Unix
 // 截止）；此前写 Unix 时间戳，客户端以 now+剩余换算溢出判过期，
 // 整套标红、属性与套装效果不适用（2026-12-25 鲜红血纹 2/3/5 件绿字
 // 未亮实证）。非租赁限时装（试用/成长型）维持 Unix 到期。
 internal static uint ExpiryProjection(long item,CharStore.CraftState state,long now)
 {
  bool rental=PcRoomRental.IsRental(item) || PrivilegeRentals.Contains(item) ||
      state.PrivilegeLease!=0;
  return rental
      ? (uint)Math.Clamp(state.GrowthUntil-now,0,int.MaxValue)
      : checked((uint)state.GrowthUntil);
 }
 internal static void ApplyCraftAttributes(byte[] copy,int at,int key,
     Dictionary<int,CharStore.CraftState> states,Dictionary<int,CharStore.ChangeAbilityState> abilities)
 {
  uint item=BitConverter.ToUInt32(copy,at+2);
  if(states.TryGetValue(key,out var state)&&state.Item==item)
  {
   if(TitleBeadsCN.Valid(item,state.TitleEnchant))
       BitConverter.GetBytes(state.TitleEnchant).CopyTo(copy,at+97);
   else if(ModCatalog.ShowCard(state.EnchantCard)){BitConverter.GetBytes(state.EnchantCard).CopyTo(copy,at+14);copy[at+18]=state.EnchantStage;}
   if(MedalDaphne.HasSockets(state.Gems))Convert.FromHexString(state.Gems).CopyTo(copy,at+101);
   if(state.Emblems!=null)
   {
    copy[at+60]=(byte)state.Emblems.Length;
    for(int e=0;e<state.Emblems.Length;e++)BitConverter.GetBytes(state.Emblems[e]).CopyTo(copy,at+61+4*e);
   }
   if(state.Quality>0)BitConverter.GetBytes(state.Quality).CopyTo(copy,at+6);
   if(state.Myth?.Length==10)Convert.FromHexString(state.Myth).CopyTo(copy,at+114);
   if(state.PurifiedSoul) copy[at+119]|=1;
   if(state.Fusion is {} fusion) AmalgamationCN.Write(copy,at+114,at+119,at+123,at+124,fusion);
   copy[at+10]=(byte)state.Upgrade;
   if(state.Forge>0)copy[at+87]=state.Forge;
   if(state.GrowthUntil>0)BitConverter.GetBytes(ExpiryProjection(item,state,DateTimeOffset.UtcNow.ToUnixTimeSeconds())).CopyTo(copy,at+56);
   copy[at+19]=(byte)(state.Type>=128?128:state.Type);
   BitConverter.GetBytes((ushort)(state.Type>=128?0:state.Value)).CopyTo(copy,at+20);
  }
  if(abilities.TryGetValue(key,out var ab)&&ab.Item==item)BitConverter.GetBytes(ab.Packed).CopyTo(copy,at+144);
 }
 public static byte[] AccountCargoItems13(CharRow owner,JsonObject snapshot){var row=CharStore.AccountCargoVirtual(owner,snapshot);var data=new List<byte>{12};Wire.PutU16(data,(ushort)(snapshot["Capacity"]?.GetValue<int>()??0));Wire.PutU32(data,(uint)(snapshot["Gold"]?.Deserialize<long>()??0));var items=CharStore.GetPersonalCargo(row);Wire.PutU16(data,(ushort)items.Count);
  if(items.Count==0){
   // Craft data can reject a malformed row even without any visible item.
   _=CharStore.GetCraftState(row);
   return data.ToArray();
  }
  var seals=CharStore.GetUnsealed(row).Where(p=>p.Key>=131072&&p.Key<196608).ToDictionary(p=>p.Key-131072,p=>p.Value);var dur=CharStore.GetDurability(row).Where(p=>p.Key>=131072&&p.Key<196608).ToDictionary(p=>p.Key-131072,p=>p.Value);var craft=CharStore.GetCraftState(row);
  var abilities=CharStore.GetChangeAbility(row);
  foreach(var item in items.OrderBy(i=>i.Slot)){
   var update=UpdateItem14(item.Slot,item.ItemId,item.Count,seals,dur);
   ApplyCraftAttributes(update,3,131072+item.Slot,craft,abilities);
   var core=update.AsSpan(3);
   data.AddRange(core);
  }
  return data.ToArray();
 }
}