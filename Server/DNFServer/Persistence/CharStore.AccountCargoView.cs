using System;using System.Linq;using System.Collections.Generic;using System.Data.Common;using System.Text.Json;using System.Text.Json.Nodes;using Npgsql;



namespace FreshRoot;

// 2026-12-31 自 CharStore.AccountCargo.cs 原样迁出（该文件已归档至 CharStoreArchive/）；
// 同日自 CharStore.AccountCargoItems.cs 并入金库快照读写与流转规划成员（AccountCargoSnapshot/
// AccountCargoVirtual/PlanAccountCargoMove/PlanAccountCargoGold/MoveAccountCargo*/CommitAccountCargo*）。
// MySQL 会话下这些成员只作为「直写命令成功后的视图缓存同步」被调用（提交钩子幂等）；
// local-file 模式下仍是唯一写入口。PostgresUp(Npgsql) 分支为遗留保留。




public sealed partial class CharStore {



 public int AccountCargoCapacity(string account){



  if(!PostgresUp){lock(_gate)return _file.AccountCargoCapacity.GetValueOrDefault(account);}



  using var c=new NpgsqlConnection(_cfg.ConnectionString);c.Open();using var q=new NpgsqlCommand("SELECT body FROM settings WHERE account_id=@a AND kind=10002",c);q.Parameters.AddWithValue("a",account);var bytes=q.ExecuteScalar() as byte[];return bytes==null?0:JsonDocument.Parse(bytes).RootElement.GetProperty("Capacity").GetInt32();



 }



 private static byte[] AccountCargoBody(byte[] existing,int capacity){var root=existing==null?new System.Text.Json.Nodes.JsonObject{["Gold"]=0,["Items"]=new System.Text.Json.Nodes.JsonArray()}:System.Text.Json.Nodes.JsonNode.Parse(existing).AsObject();root["Capacity"]=capacity;return System.Text.Encoding.UTF8.GetBytes(root.ToJsonString());}



 // Current PVF accountcargo.etc creation: level60, one slot, 100000 gold.



 public CharRow CreateAccountCargo(CharRow expected)=>ChangeAccountCargo(expected,0,1,100000,0);



 public CharRow UpgradeAccountCargo(CharRow expected){



 int capacity=expected==null?0:AccountCargoCapacity(expected.AccountId);



 return capacity switch {1=>ChangeAccountCargo(expected,1,8,2000000,0),16=>ChangeAccountCargo(expected,16,24,0,0,4000),24=>ChangeAccountCargo(expected,24,32,0,0,4000),_=>null};



 }



 public static readonly uint[] AccountCargoSales={100534,102045,102108,102316,102659,103665,103666,103667,103668,103669,103670,103671,104893,104894,104895,104896,104897,104898,104899,104900,104901,104902,104903,104904,104905,104906,104907};



 // MySQL 会话视图下账号金库（容量/金币/物品/属性）是账号级状态：



 // 变更后立刻写穿 account_cargo 账号文档，供崩溃恢复和随后的退出回彻使用。



 private void EnqueueAccountCargoDocument(string account){



  if(!_mySqlViewActive || _mySqlStateSink == null) return;



  _mySqlStateSink.EnqueueAccountDocument(account, StorageRuntime.AccountCargoDocumentKey, AccountCargoSnapshot(account).ToJsonString());



  // B3 直写：账号金库容量/仓库金币/物品/属性在提交返回前同步 s9_account_assets/s9_account_items。



  _mySqlStateSink.CommitAccountCargoDirect(account, MySqlViewAccountCargoSnapshot(account));



 }



 public CharRow BuyAccountCargo(CharRow expected,uint sale,long price){int index=Array.IndexOf(AccountCargoSales,sale);return index<0||price<=0?null:ChangeAccountCargo(expected,index==0?8:24+index*8,index==0?16:32+index*8,0,price);}



 internal CharRow ChangeAccountCargo(CharRow expected,int before,int after,long goldCost,long ceraCost,long materialCount=0){



  if(expected==null||expected.Level<60||GetGold(expected)<goldCost||GetCera(expected)<ceraCost)return null;



  var inventory=GetInventory(expected);



  if(materialCount>0)



  {



   int wallet=GetGold(expected);



   if(materialCount>int.MaxValue || !ConsumeQuestItems(expected,inventory,[3037,(int)materialCount],ref wallet))return null;



  }



  var next=expected with{StateJson=WithCera(WithGold(WithInventory(expected.StateJson,inventory),checked((int)(GetGold(expected)-goldCost))),checked((int)(GetCera(expected)-ceraCost)))};



  if(!PostgresUp)



  {



   lock(_gate)



   {



    string owner=expected.AccountId;



    bool existed=_file.AccountCargoCapacity.TryGetValue(owner,out var old);



    if(old!=before || GetGold(next)!=GetGold(expected)-goldCost || GetCera(next)!=GetCera(expected)-ceraCost ||



       !GetInventory(next).OrderBy(i=>i.Slot).SequenceEqual(inventory.OrderBy(i=>i.Slot))) return null;



    _file.AccountCargoCapacity[owner]=after;



    CharRow saved=null;



    try { saved=CommitCharacterState(expected,next.StateJson); if(saved!=null)EnqueueAccountCargoDocument(owner); return saved; }



    finally



    {



     if(saved==null)



     {



      if(existed)_file.AccountCargoCapacity[owner]=before;



      else _file.AccountCargoCapacity.Remove(owner);



     }



    }



   }



  }



  try{byte[] cargoBody=null;using var c=new NpgsqlConnection(_cfg.ConnectionString);c.Open();using var tx=c.BeginTransaction();



   using(var guard=new NpgsqlCommand("SELECT id FROM accounts WHERE id=@a FOR UPDATE",c,tx)){guard.Parameters.AddWithValue("a",expected.AccountId);if(guard.ExecuteScalar()==null){tx.Rollback();return null;}}



   using(var read=new NpgsqlCommand("SELECT body FROM settings WHERE account_id=@a AND kind=10002",c,tx)){read.Parameters.AddWithValue("a",expected.AccountId);var bytes=read.ExecuteScalar() as byte[];cargoBody=bytes;if((bytes==null?0:JsonDocument.Parse(bytes).RootElement.GetProperty("Capacity").GetInt32())!=before){tx.Rollback();return null;}}



   using(var update=new NpgsqlCommand("UPDATE characters SET state_json=@n,revision=revision+1 WHERE id=@id AND account_id=@a AND state_json=@old",c,tx)){update.Parameters.AddWithValue("n",next.StateJson);update.Parameters.AddWithValue("id",expected.Id);update.Parameters.AddWithValue("a",expected.AccountId);update.Parameters.AddWithValue("old",expected.StateJson);if(update.ExecuteNonQuery()!=1){tx.Rollback();return null;}}



   using(var save=new NpgsqlCommand("INSERT INTO settings(account_id,kind,body) VALUES(@a,10002,@b) ON CONFLICT(account_id,kind) DO UPDATE SET body=excluded.body",c,tx)){save.Parameters.AddWithValue("a",expected.AccountId);save.Parameters.AddWithValue("b",AccountCargoBody(cargoBody,after));save.ExecuteNonQuery();}tx.Commit();return next;



  }catch(Exception e){_log.Write("DIAG account-cargo creation rejected: "+e.Message);return null;}



 }



}

public sealed partial class CharStore {
 private static readonly string[] CargoAttributes={"unsealed","durability","equipment_craft","change_ability",AdventureExpiry};
 private static string CargoAttrKey(int slot)=>(131072+slot).ToString();
 private bool CommitAccountCargoSnapshot(CharRow expected,JsonObject before,JsonObject after){
  if(!PostgresUp){
   lock(_gate){
    var saved=_file.AccountCargoItems.GetValueOrDefault(expected.AccountId,"{}");
    if(!JsonNode.DeepEquals(JsonNode.Parse(saved),before))return false;
    _file.AccountCargoItems[expected.AccountId]=after.ToJsonString();
    SaveFile();EnqueueAccountCargoDocument(expected.AccountId);return true;
   }
  }
  try{using var c=new NpgsqlConnection(_cfg.ConnectionString);c.Open();using var tx=c.BeginTransaction();
   using(var guard=new NpgsqlCommand("SELECT id FROM accounts WHERE id=@a FOR UPDATE",c,tx)){guard.Parameters.AddWithValue("a",expected.AccountId);if(guard.ExecuteScalar()==null){tx.Rollback();return false;}}
   using(var read=new NpgsqlCommand("SELECT body FROM settings WHERE account_id=@a AND kind=10002 FOR UPDATE",c,tx)){read.Parameters.AddWithValue("a",expected.AccountId);if(read.ExecuteScalar() is not byte[] bytes||!JsonNode.DeepEquals(JsonNode.Parse(bytes),before)){tx.Rollback();return false;}}
   using(var save=new NpgsqlCommand("UPDATE settings SET body=@b WHERE account_id=@a AND kind=10002",c,tx)){save.Parameters.AddWithValue("b",System.Text.Encoding.UTF8.GetBytes(after.ToJsonString()));save.Parameters.AddWithValue("a",expected.AccountId);if(save.ExecuteNonQuery()!=1){tx.Rollback();return false;}}
   tx.Commit();return true;
  }catch(Exception e){_log.Write("DIAG account-cargo snapshot rejected "+e.Message);return false;}
 }
 public JsonObject AccountCargoSnapshot(string account){
  if(!PostgresUp){lock(_gate){var root=JsonNode.Parse(_file.AccountCargoItems.GetValueOrDefault(account,"{}"))!.AsObject();root["Capacity"]=_file.AccountCargoCapacity.GetValueOrDefault(account);root["Items"]??=new JsonArray();root["Gold"]??=0;return root;}}
  using var c=new NpgsqlConnection(_cfg.ConnectionString);c.Open();using var q=new NpgsqlCommand("SELECT body FROM settings WHERE account_id=@a AND kind=10002",c);q.Parameters.AddWithValue("a",account);return q.ExecuteScalar() is byte[] bytes?JsonNode.Parse(bytes)!.AsObject():new JsonObject{["Capacity"]=0,["Gold"]=0,["Items"]=new JsonArray()};
 }
 private static void ReplaceCargoAttributes(JsonObject target,JsonObject source){
  foreach(string key in CargoAttributes){
   var attrs=target[key] as JsonObject??new JsonObject();
   // Collect names before mutation. Allocate a list only for groups with cargo keys.
   List<string>? remove=null;
   foreach(var pair in attrs)
    if(int.TryParse(pair.Key,out int oldSlot)&&oldSlot>=131072&&oldSlot<196608)
     (remove??=new List<string>()).Add(pair.Key);
   if(remove!=null)foreach(string old in remove)attrs.Remove(old);
   if(source[key] is JsonObject saved)
    foreach(var pair in saved)
     if(int.TryParse(pair.Key,out int savedSlot)&&savedSlot>=131072&&savedSlot<196608)
      attrs[pair.Key]=pair.Value?.DeepClone();
   target[key]=attrs;
  }
 }
 public static CharRow AccountCargoVirtual(CharRow row,JsonObject snapshot){var state=JsonNode.Parse(row.StateJson)!.AsObject();state["personal_cargo_items"]=snapshot["Items"]?.DeepClone()??new JsonArray();CopySpiritCargoWeek(state,snapshot);CopyRaidCargoWeek(state,snapshot);CopyPcCargoDay(state,snapshot);CopySpecialWeek(state,snapshot);ReplaceCargoAttributes(state,snapshot["Attributes"] as JsonObject??new JsonObject());return row with{StateJson=state.ToJsonString()};}
 public (CharRow Row,int Slot) MoveAccountCargo(CharRow expected,bool deposit,int source,int target,uint count,long item){
  if(expected==null)return(null,0);var snapshot=AccountCargoSnapshot(expected.AccountId);int capacity=snapshot["Capacity"]?.GetValue<int>()??0;if(capacity<=0)return(null,0);
  if(deposit&&(!AccountCargoPolicy.Allows(item,GetUnsealed(expected).ContainsKey(source))||source<=1))return(null,0);
  if(deposit && SharedStone(item) && DatedJarStone(expected,source))return(null,0);
  if(deposit && GetCraftState(expected).GetValueOrDefault(source) is {} craft &&
     craft.Item==item && (craft.PurifiedSoul || craft.Inherited || craft.Fusion!=null || craft.BoundByWear))return(null,0);
  var virtualRow=AccountCargoVirtual(expected,snapshot);var plan=PlanPersonalCargo(virtualRow,deposit,source,target,count,item,capacity);if(plan.State==null)return(null,0);
  return FinishAccountCargoPlan(expected,snapshot,plan);
 }
 // C19 仓储物品存取：只规划不提交（C19 独立 MySQL 命令用）。与 MoveAccountCargo
 // 同一校验/规划（PlanPersonalCargo），返回（新角色状态 JSON, 新账号金库快照 JSON, 落点槽）。
 internal (string State,string Cargo,int Slot) PlanAccountCargoMove(CharRow expected,bool deposit,int source,int target,uint count,long item){
  if(expected==null)return(null,null,0);var snapshot=AccountCargoSnapshot(expected.AccountId);int capacity=snapshot["Capacity"]?.GetValue<int>()??0;if(capacity<=0)return(null,null,0);
  if(deposit&&(!AccountCargoPolicy.Allows(item,GetUnsealed(expected).ContainsKey(source))||source<=1))return(null,null,0);
  if(deposit && SharedStone(item) && DatedJarStone(expected,source))return(null,null,0);
  if(deposit && GetCraftState(expected).GetValueOrDefault(source) is {} craft &&
     craft.Item==item && (craft.PurifiedSoul || craft.Inherited || craft.Fusion!=null || craft.BoundByWear))return(null,null,0);
  var virtualRow=AccountCargoVirtual(expected,snapshot);var plan=PlanPersonalCargo(virtualRow,deposit,source,target,count,item,capacity);if(plan.State==null)return(null,null,0);
  var state=JsonNode.Parse(plan.State)!.AsObject();var next=(JsonObject)snapshot.DeepClone();next["Items"]=state["personal_cargo_items"]!.DeepClone();
  CopySpiritCargoWeek(next,state);CopyRaidCargoWeek(next,state);CopyPcCargoDay(next,state);CopySpecialWeek(next,state);
  var attributes=new JsonObject();
  foreach(string key in CargoAttributes){var selected=new JsonObject();if(state[key] is JsonObject all)foreach(var pair in all)if(int.TryParse(pair.Key,out int n)&&n>=131072&&n<196608)selected[pair.Key]=pair.Value?.DeepClone();attributes[key]=selected;}next["Attributes"]=attributes;
  var original=JsonNode.Parse(expected.StateJson)!.AsObject();if(original["personal_cargo_items"]==null)state.Remove("personal_cargo_items");else state["personal_cargo_items"]=original["personal_cargo_items"]!.DeepClone();CopySpiritCargoWeek(state,original);CopyRaidCargoWeek(state,original);CopyPcCargoDay(state,original);CopySpecialWeek(state,original);ReplaceCargoAttributes(state,original);
  return(state.ToJsonString(),next.ToJsonString(),plan.Slot);
 }
 // C307 存金币 / C308 取金币（110cn 协议索引：4B U32 金额，ACK=[1]+U32
 // 金额由客户端增减身上金币）。此前未实作，客户端送 307 无回复，
 // 金钱存不进账号仓库（2026-12-25 日志 unknown opcode=307）。
 public static (int Carried,long Cargo)? PlanAccountCargoGold(int carried,long cargo,int capacity,bool deposit,uint amount){
  if(capacity<=0||amount==0||amount>int.MaxValue)return null;
  if(deposit)return amount>carried||cargo+amount>int.MaxValue?null:(carried-(int)amount,cargo+amount);
  return amount>cargo||(long)carried+amount>int.MaxValue?null:(carried+(int)amount,cargo-amount);
 }
 public CharRow MoveAccountCargoGold(CharRow expected,bool deposit,uint amount){
  if(expected==null)return null;var snapshot=AccountCargoSnapshot(expected.AccountId);
  int capacity=snapshot["Capacity"]?.GetValue<int>()??0;
  long cargo=snapshot["Gold"]?.Deserialize<long>()??0;
  var plan=PlanAccountCargoGold(GetGold(expected),cargo,capacity,deposit,amount);
  if(plan==null)return null;
  var next=(JsonObject)snapshot.DeepClone();next["Gold"]=plan.Value.Cargo;
  return CommitAccountCargoItems(expected,WithGold(expected.StateJson,plan.Value.Carried),snapshot,next);
 }
 private (CharRow Row,int Slot) FinishAccountCargoPlan(CharRow expected,JsonObject snapshot,(string State,int Slot) plan){
  var state=JsonNode.Parse(plan.State)!.AsObject();var next=(JsonObject)snapshot.DeepClone();next["Items"]=state["personal_cargo_items"]!.DeepClone();
  CopySpiritCargoWeek(next,state);CopyRaidCargoWeek(next,state);CopyPcCargoDay(next,state);CopySpecialWeek(next,state);
  var attributes=new JsonObject();
  foreach(string key in CargoAttributes){var selected=new JsonObject();if(state[key] is JsonObject all)foreach(var pair in all)if(int.TryParse(pair.Key,out int n)&&n>=131072&&n<196608)selected[pair.Key]=pair.Value?.DeepClone();attributes[key]=selected;}next["Attributes"]=attributes;
  var original=JsonNode.Parse(expected.StateJson)!.AsObject();if(original["personal_cargo_items"]==null)state.Remove("personal_cargo_items");else state["personal_cargo_items"]=original["personal_cargo_items"]!.DeepClone();CopySpiritCargoWeek(state,original);CopyRaidCargoWeek(state,original);CopyPcCargoDay(state,original);CopySpecialWeek(state,original);ReplaceCargoAttributes(state,original);
  return(CommitAccountCargoItems(expected,state.ToJsonString(),snapshot,next),plan.Slot);
 }
 private CharRow CommitAccountCargoItems(CharRow expected,string state,JsonObject before,JsonObject after){
  if(!PostgresUp)
  {
   lock(_gate)
   {
    if(!JsonNode.DeepEquals(AccountCargoSnapshot(expected.AccountId),before))return null;
    bool existed=_file.AccountCargoItems.TryGetValue(expected.AccountId,out string old);
    CharRow saved=null;
    try
    {
     _file.AccountCargoItems[expected.AccountId]=after.ToJsonString();
     saved=CommitCharacterState(expected,state);
     if(saved!=null)EnqueueAccountCargoDocument(expected.AccountId);
     return saved;
    }
    finally
    {
     if(saved==null)
     {
      if(existed)_file.AccountCargoItems[expected.AccountId]=old;
      else _file.AccountCargoItems.Remove(expected.AccountId);
     }
    }
   }
  }
  try{using var c=new NpgsqlConnection(_cfg.ConnectionString);c.Open();using var tx=c.BeginTransaction();
   using(var guard=new NpgsqlCommand("SELECT id FROM accounts WHERE id=@a FOR UPDATE",c,tx)){guard.Parameters.AddWithValue("a",expected.AccountId);if(guard.ExecuteScalar()==null)return null;}
   using(var read=new NpgsqlCommand("SELECT body FROM settings WHERE account_id=@a AND kind=10002",c,tx)){read.Parameters.AddWithValue("a",expected.AccountId);if(read.ExecuteScalar() is not byte[] bytes||!JsonNode.DeepEquals(JsonNode.Parse(bytes),before))return null;}
   using(var update=new NpgsqlCommand("UPDATE characters SET state_json=@n,revision=revision+1 WHERE id=@id AND account_id=@a AND state_json=@old",c,tx)){update.Parameters.AddWithValue("n",state);update.Parameters.AddWithValue("id",expected.Id);update.Parameters.AddWithValue("a",expected.AccountId);update.Parameters.AddWithValue("old",expected.StateJson);if(update.ExecuteNonQuery()!=1)return null;}
   using(var save=new NpgsqlCommand("UPDATE settings SET body=@b WHERE account_id=@a AND kind=10002",c,tx)){save.Parameters.AddWithValue("b",System.Text.Encoding.UTF8.GetBytes(after.ToJsonString()));save.Parameters.AddWithValue("a",expected.AccountId);if(save.ExecuteNonQuery()!=1)return null;}tx.Commit();return expected with{StateJson=state};
  }catch(Exception e){_log.Write("DIAG account-cargo transfer rejected "+e.Message);return null;}
 }
}
