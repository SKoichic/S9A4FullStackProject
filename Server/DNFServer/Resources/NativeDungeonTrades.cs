#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace FreshRoot;

public sealed partial class GameServer
{
    // 仅 C21 当前普通城镇，沿用总入口拒绝、同帧防重和 N14 背包回读。
    // 本版两个战舰主图的特米横坐标相差一，其余商人各相位坐标相同。
    private CharStore.NpcBuyResult? BuyDungeonTrade(GameSession s,CharRow row,uint npc,uint shop,
        uint item,uint qty,NativeDungeonTrades.Price price,out string reason,
        System.Text.Json.Nodes.JsonObject? cargoSnapshot=null)
    {
        reason="";
        if (s.SpecialRunKind!=0 || s.SpecialRunPartyId!=0 || IsAnyRaidChannel(s)) return null;
        bool Near(int x,int y,int extra=0) =>
            Math.Abs((long)s.X-x)<=180 && Math.Abs((long)s.Y-y)<=100+extra;
        var done=QuestCatalog.EffectiveCompleted(row);
        // TWN 的 29108、29119、29123 和 29131 是 N342 本地通行位，不是存档中的任务。
        // 仅按本次城镇的实际通行资格查商人。副本准入和任务完成条件不共用此判断。
        bool Road(uint quest) => done.Contains(quest) ||
            QuestCatalog.HasRoad(AccelerationRoadStage(s,row),s.Town,s.Area,quest);
        bool anton=row.Level>=84 && Road(3757u);
        bool park=row.Level>=90 && done.Contains(4872u);
        bool market=row.Level>=90 && Road(5936u);
        bool at=(shop,npc,s.Town,s.Area) switch
        {
            (1204,334,18,3) => row.Level>=84 && Near(569,195),
            (107,332,20,1) => anton && (Near(1048,182) || Near(1048,180)),
            (109,336,20,2) => anton && Near(865,243),
            (100000317,100000440,20,1) => anton && (Near(1304,241,10) || Near(1305,241,10)),
            (121,348,22,3) => row.Level>=85 && Road(3779u) && Near(747,223),
            (244,353,22,4) => row.Level>=85 && Road(3779u) && Near(911,212,10),
            (245,473,31,1) => row.Level>=87 && Road(4840u) && Near(2644,183),
            (247,486,35,0) => park && Near(898,177),
            (266,487,35,0) => park && Near(729,167),
            (265,610,54,0 or 1) => market && Near(690,487,30),
            (267,605,54,0 or 1) => market && Near(1828,356,30),
            // 38/5 和 44/0 共用本版普通亡者峡谷。剧情 75/0 不摆亡者之箱。
            (100000365,100000778,38,5) => row.Level>=1 && Road(3280u) && Near(380,200),
            (100000365,100000778,44,0) => row.Level>=1 && Near(380,200),
            _ => false
        };
        return at ? _store.ExchangeDungeonTrade(row,item,qty,price,out reason,cargoSnapshot) : null;
    }
}

public sealed partial class CharStore
{
    internal NpcBuyResult? ExchangeDungeonTrade(CharRow row,uint item,uint qty,NativeDungeonTrades.Price price,out string reason,
        System.Text.Json.Nodes.JsonObject? cargoSnapshot=null)
    {
        reason="";
        if (PostgresUp || qty is 0 or >ushort.MaxValue || qty>StackCapacity(item) ||
            row.Job is <0 or >=16 || (price.Jobs & (1<<row.Job))==0 ||
            price.Gear && (qty!=1 || EquipmentMetadata.WornSlot(item)!=(item switch
            {
                100300734 => 21, 100312426 => 22, 100322295 => 23, _ => 11
            })) ||
            price.Gold<0 || (price.Material==0 ? price.Gold==0 || price.Count!=0 : price.Count<=0)) return null;
        lock (_gate)
        {
            if (!_file.Characters.Contains(row)) return null;
            if (JewelCraftCN.AntonOffer(item) && !JewelOfferReady(row,item,out reason)) return null;
            if (NativeConversionCN.OldFight(item) && !HasOldFightSource(row,item,cargoSnapshot))
            {
                reason="这本转换书需要旧版斗气装备。背包、穿戴、个人仓库和账号金库中没有可用原件，未扣材料。";
                return null;
            }
            var now=DateTimeOffset.UtcNow;
            long fee=(long)price.Gold*qty;
            if (fee>GetGold(row)) return null;
            // 材料、次要材料或尚未开启的原盒都只认真实、未锁的背包格。退换同样先交物。
            var take=new List<(uint,int,long,long)>();
            if (price.Material!=0 && !PlanLandMaterial(row,price.Material,(long)qty*price.Count,take) ||
                price.Extra!=0 && !PlanLandMaterial(row,price.Extra,(long)qty*price.ExtraCount,take)) return null;
            // 艾丽卡 5 套防具设计图礼盒只收金币，不传空扣料单。
            var bag=GetInventory(row);
            var root=take.Count==0 ? JsonNode.Parse(row.StateJson)?.AsObject() : PrepareBagRemoval(row,take,out bag);
            if (root==null) return null;

            AdventureAccount? account=null;
            if (item is 490012226 or 490012227)
            {
                // 选择礼盒与制作图各有独立的角色累计限购一次。
                string key=item==490012226 ? "harlem_weapon_choice_bought" : "harlem_weapon_paper_bought";
                if (qty!=1 || root.ContainsKey(key)) return null;
                root[key]=true;
            }
            if (item is 10309050 or 490012228)
            {
                // 灵魂之源礼盒与其他售点共享每日 10 盒。休亚宝珠盒每账号周四 06:00 重置 2 盒。
                string period=item==10309050 ? LimitPeriodKey("daily",now) : DungeonCountsWeek(now);
                account=AdventureData(row.AccountId);
                var counts=new Dictionary<long,ShopCounter>(account.PalacePurchases??new());
                int used=counts.TryGetValue(item,out var seen) && seen.Period==period ? seen.Used : 0;
                if (used<0 || used+qty>(item==10309050 ? 10 : 2)) return null;
                counts[item]=new(period,used+(int)qty);
                account=account with {PalacePurchases=counts};
            }
            if (!PlaceInBag(row,bag,item,qty,out var gain,gear:price.Gear) || LockedInBag(row,gain.Slot) ||
                WriteReceivedItems(row,root.ToJsonString(),bag) is not {} state ||
                CrossedBagExpiry(row,now,bag) || DungeonCountsDay(now)!=DungeonCountsDay(DateTimeOffset.UtcNow))
                return null;
            int gold=GetGold(row)-(int)fee;
            if (fee!=0) state=WithGold(state,gold);
            var plan=row with {StateJson=state};
            if (GetGold(plan)!=gold || !GetInventory(plan).OrderBy(x=>x.Slot).SequenceEqual(bag.OrderBy(x=>x.Slot)))
                return null;
            var saved=account==null ? CommitCharacterState(row,state) :
                CommitTeamAndCharacter(row,account,state,row.Level);
            return saved==null ? null : new(saved,gain.Slot,item,gain.Count);
        }
    }
}
