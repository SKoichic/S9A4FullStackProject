using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer {
 private byte[] AccountCargo13(GameSession s)=>Packets.AccountCargoItems13(s.Selected,_store.AccountCargoSnapshot(s.Account));
 private async System.Threading.Tasks.Task CreateAccountCargoAsync(System.IO.Stream stream,GameSession s,byte[] body){
  if(s.MySqlSession!=null && _storageRuntime!=null)
  {
   // B3 直写：先在 MySQL 事务里扣金币并开启金库（容量 0→1），成功后同步视图缓存。
   bool opened=false;
   if(CurrentPlayer(s)&&s.Phase=="Town"&&body.Length==0&&s.Selected!=null&&s.Selected.AccountId==s.Account&&
      s.Selected.Level>=60&&CharStore.GetGold(s.Selected)>=100000)
   {
    try{ opened=await _storageRuntime.CreateAccountCargoAsync(s.Account!,s.Selected.Id); }
    catch(MySqlDomainException ex){ _log.Write("DIAG account-cargo-create-direct-failed code="+ex.Code); }
   }
   var directRow=opened?_store.ChangeAccountCargo(s.Selected,0,1,100000,0):null;
   if(directRow==null){await SendAsync(stream,s,1,305,Packets.Fail(20),"account-cargo-create-rejected305");return;}
   ApplyTicketRow(s,directRow);await SendAsync(stream,s,1,305,new byte[]{1},"account-cargo-created305");await SendItemMain13Async(stream,s);await SendAsync(stream,s,0,13,AccountCargo13(s),"account-cargo12");return;
  }
  var row=CurrentPlayer(s)&&s.Phase=="Town"&&body.Length==0?_store.CreateAccountCargo(s.Selected):null;
  if(row==null){await SendAsync(stream,s,1,305,Packets.Fail(20),"account-cargo-create-rejected305");return;}
  ApplyTicketRow(s,row);await SendAsync(stream,s,1,305,new byte[]{1},"account-cargo-created305");await SendItemMain13Async(stream,s);await SendAsync(stream,s,0,13,AccountCargo13(s),"account-cargo12");
 }
 private async System.Threading.Tasks.Task UpgradeAccountCargoAsync(System.IO.Stream stream,GameSession s,byte[] body){
  CharRow upgraded=null;
  if(s.MySqlSession!=null && _storageRuntime!=null)
  {
   // B3 直写：先在 MySQL 事务里扣除金币或 3037 材料并升级容量，成功后再同步视图缓存。
   bool ok=false;
   if(CurrentPlayer(s)&&s.Phase=="Town"&&body.Length==0&&s.Selected!=null&&s.Selected.AccountId==s.Account)
   {
    try{ ok=await _storageRuntime.UpgradeAccountCargoAsync(s.Account!,s.Selected.Id,s.Selected.StateJson); }
    catch(MySqlDomainException ex){ _log.Write("DIAG account-cargo-upgrade-direct-failed code="+ex.Code); }
   }
   if(ok) upgraded=_store.UpgradeAccountCargo(s.Selected);
  }
  else upgraded=CurrentPlayer(s)&&s.Phase=="Town"&&body.Length==0?_store.UpgradeAccountCargo(s.Selected):null;
  var row=upgraded;
  if(row==null){await SendAsync(stream,s,1,306,Packets.Fail(20),"account-cargo-upgrade-rejected306");return;}
  ApplyTicketRow(s,row);await SendAsync(stream,s,1,306,new byte[]{1},"account-cargo-upgraded306");await SendItemMain13Async(stream,s);await SendAsync(stream,s,0,13,AccountCargo13(s),"account-cargo12");
 }
 private async System.Threading.Tasks.Task<bool> BuyAccountCargoAsync(System.IO.Stream stream,GameSession s,uint sale,int count,CashShopCatalog.Offer offer){
  if(Array.IndexOf(CharStore.AccountCargoSales,sale)<0)return false;
  CharRow bought=null;
  if(s.MySqlSession!=null && _storageRuntime!=null)
  {
   // B3 直写：先在 MySQL 事务里扣点券并提升金库容量，成功后再同步视图缓存。
   bool ok=false;
   if(CurrentPlayer(s)&&s.Phase=="Town"&&count==1&&s.Selected!=null&&s.Selected.AccountId==s.Account)
   {
    try{ ok=await _storageRuntime.BuyAccountCargoAsync(s.Account!,s.Selected.Id,sale,offer.Cera); }
    catch(MySqlDomainException ex){ _log.Write("DIAG account-cargo-buy-direct-failed code="+ex.Code); }
   }
   if(ok) bought=_store.BuyAccountCargo(s.Selected,sale,offer.Cera);
  }
  else bought=CurrentPlayer(s)&&s.Phase=="Town"&&count==1?_store.BuyAccountCargo(s.Selected,sale,offer.Cera):null;
  var row=bought;
  if(row==null){await SendAsync(stream,s,1,64,Packets.CashShopRejected(20,sale),"account-cargo-cash-rejected");return true;}
  ApplyTicketRow(s,row);await SendAsync(stream,s,1,64,Packets.CashShopPurchased(sale,1,1),"account-cargo-cash-accepted");await SendAsync(stream,s,0,53,Packets.CeraWallet53(CharStore.GetCera(row)),"account-cargo-cera");await SendAsync(stream,s,0,13,AccountCargo13(s),"account-cargo12");return true;
 }

}
