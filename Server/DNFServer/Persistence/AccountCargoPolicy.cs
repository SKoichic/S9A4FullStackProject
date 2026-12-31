using System;using System.IO;using System.Linq;using System.Collections.Generic;using System.Text.Json;using System.IO.Compression;

// 2026-12-31 自 CharStore.AccountCargoItems.cs 原样迁出（该文件已归档至 CharStoreArchive/）。
// 物品绑定策略：账号仓库可存性（Allows）与玩家交易可交易性（Tradable），纯规则、无存储访问。

namespace FreshRoot;
public static class AccountCargoPolicy {
 private static readonly Lazy<Dictionary<long,string>> Attach=new(()=>{using var f=typeof(AccountCargoPolicy).Assembly.GetManifestResourceStream("FreshRoot.account-cargo-policy.json.gz");using var z=new GZipStream(f,CompressionMode.Decompress);return JsonSerializer.Deserialize<Dictionary<long,string>>(z);});
 // [free]=自由交易（经典材料全属此类：无尽的永恒3332/印章3050-3053/
 // 诞生之芽10161610，2026-12-25 实证漏列此类导致紫材料/印章存不进
 // 账号仓库，与自动拾取无关、物品实例无绑定污染，修白名单即既有
 // 物品可直接存入，免迁移）。
 public static bool Allows(long item,bool unsealed){if(item==GiftCatalog.PureBloodAura||PrivilegeRentals.Contains(item))return false;var attach=Attach.Value.GetValueOrDefault(item) ?? ModCatalog.Data.Binding.GetValueOrDefault(item);return attach is "[free]" or "[trade]" or "[account]" || !unsealed&&attach is "[sealing]" or "[sealing trade]";}
 // Player trade: [free]/[trade] always, sealed gear while still
 // sealed; [account]/[character] bound and rentals never. Items
 // without a binding entry are ordinary tradable equipment/materials.
 public static bool Tradable(long item,bool unsealed){if(item==GiftCatalog.PureBloodAura||PrivilegeRentals.Contains(item))return false;var attach=Attach.Value.GetValueOrDefault(item) ?? ModCatalog.Data.Binding.GetValueOrDefault(item);return attach is null or "[free]" or "[trade]" || !unsealed&&attach is "[sealing]" or "[sealing trade]";}
 internal static string SelfTest(){
  var checks=new List<(string Name,bool Ok)>();
  void Check(string name,bool ok)=>checks.Add((name,ok));
  Check("free-endless-eternity",Allows(3332,false));
  Check("free-seals",new long[]{3050,3051,3052,3053,3176,3186}.All(i=>Allows(i,false)));
  Check("free-bud-of-birth",Allows(10161610,false));
  Check("free-purple-materials",new long[]{3187,3221,3303,3023,3307,10313659}.All(i=>Allows(i,false)));
  Check("account-still",Allows(490026346,false));
  Check("sealing-sealed",Allows(10020,false));
  Check("sealing-unsealed-rejected",!Allows(10020,true));
  Check("gold-deposit",CharStore.PlanAccountCargoGold(1000,500,248,true,400)==(600,900L));
  Check("gold-withdraw",CharStore.PlanAccountCargoGold(600,900,248,false,900)==(1500,0L));
  Check("gold-deposit-insufficient",CharStore.PlanAccountCargoGold(100,0,248,true,101)==null);
  Check("gold-withdraw-insufficient",CharStore.PlanAccountCargoGold(0,100,248,false,101)==null);
  Check("gold-zero-rejected",CharStore.PlanAccountCargoGold(100,100,248,true,0)==null);
  Check("gold-no-cargo-rejected",CharStore.PlanAccountCargoGold(100,100,0,true,1)==null);
  Check("gold-overflow-rejected",CharStore.PlanAccountCargoGold(int.MaxValue,1,248,false,1)==null);
  int failed=checks.Count(c=>!c.Ok);
  return $"account-cargo-selftest {(failed==0?"PASS":"FAIL")} "+string.Join(" ",checks.Select(c=>$"{c.Name}={(c.Ok?1:0)}"));
 }
}