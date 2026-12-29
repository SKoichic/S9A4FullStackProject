#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace FreshRoot;

// 原表 [CLEAR REWARD ITEM] 的 trophy_shop 不是免费翻牌，也不进入 276 店的固定栏。
// 负号一为原表未追加。仅 10316048 发实体袖珍罐，其余按 [instantly open] 发子件。
internal static class AdditionalRaidTrophyCN
{
    // 普雷攻坚，原权重总和 9998。
    private static readonly (int Sku,int Weight)[] Prey =
    [
        (-1,8000),
        (10316259,333),
        (10316260,333),
        (10316261,333),
        (10316262,333),
        (10316263,333),
        (10316264,333),
    ];

    // 漩涡攻坚，原权重总和 9998。
    private static readonly (int Sku,int Weight)[] War =
    [
        (-1,8000),
        (10316253,333),
        (10316254,333),
        (10316255,333),
        (10316256,333),
        (10316257,333),
        (10316258,333),
    ];

    // 希洛克普通，原权重总和 10001。
    private static readonly (int Sku,int Weight)[] Sirocco =
    [
        (-1,7900),
        (10316048,100),
        (10316265,667),
        (10316266,667),
        (10316267,667),
    ];

    // 希洛克困难，原权重总和 10001。
    private static readonly (int Sku,int Weight)[] SiroccoHard =
    [
        (-1,6900),
        (10316048,100),
        (490018248,667),
        (490018249,667),
        (490018250,667),
        (490018474,400),
        (490018475,400),
        (490018476,200),
    ];

    // 奥兹玛攻坚，原权重总和 10001。
    private static readonly (int Sku,int Weight)[] Ozma =
    [
        (-1,7900),
        (10316048,100),
        (490021449,667),
        (490021450,667),
        (490021451,667),
    ];

    internal readonly record struct Offer(int Price,uint Item,int Count);
    internal static Offer? Find(int sku) => sku switch
    {
        10316048 => new(500,10316048,1),
        10316253 => new(100,10305821,45),
        10316254 => new(100,10305821,50),
        10316255 => new(100,10305821,55),
        10316256 => new(100,3330,450),
        10316257 => new(100,3330,500),
        10316258 => new(100,3330,550),
        10316259 => new(100,10305821,50),
        10316260 => new(100,10305821,60),
        10316261 => new(100,10305821,70),
        10316262 => new(100,3330,500),
        10316263 => new(100,3330,600),
        10316264 => new(100,3330,700),
        10316265 => new(100,10312874,60),
        10316266 => new(100,10312874,70),
        10316267 => new(100,10312874,80),
        490018248 => new(100,10312874,80),
        490018249 => new(100,10312874,90),
        490018250 => new(100,10312874,100),
        490018474 => new(300,490018252,6),
        490018475 => new(300,490018252,7),
        490018476 => new(300,490018252,8),
        490021449 => new(100,10312874,70),
        490021450 => new(100,10312874,85),
        490021451 => new(100,10312874,100),
        _ => null
    };

    internal static int? Draw(uint dungeon,long ticket)
    {
        var pool=(dungeon,ticket) switch
        {
            (5003,PreyRun.EntryCostItem) => Prey,
            (291100339 or 291100364,CosmoFiendWarRun.EntryCostItem) => War,
            (>=100000269 and <=100000271,SiroccoDungeons.EntryCostItem) => Sirocco,
            (>=100000367 and <=100000369,490018323) => SiroccoHard,
            (100000612,OzmaRun.EntryCostItem) => Ozma,
            _ => null
        };
        if (pool==null) return null;
        int roll=RandomNumberGenerator.GetInt32(pool.Sum(p=>p.Weight));
        foreach (var entry in pool)
        {
            if (roll<entry.Weight) return entry.Sku;
            roll-=entry.Weight;
        }
        throw new InvalidOperationException("Invalid trophy rewards");
    }
}

internal sealed partial class RaidAdmission
{
    // 同一攻坚队的成员分别抽。若写盘失败，当前攻坚再试仍沿用本次结果。
    // 调用点在 ReserveRaidCard 的存储锁内。
    private Dictionary<int,(string Key,int Sku)>? _additionalTrophies;

    internal int? AdditionalTrophy(CharRow row,uint dungeon,string key)
    {
        if (Paid==0 || !Allows(dungeon) || !Members.Contains((row.Id,row.AccountId))) return null;
        if (_additionalTrophies!=null && _additionalTrophies.TryGetValue(row.Id,out var prior))
            return prior.Key==key ? prior.Sku : null;
        if (AdditionalRaidTrophyCN.Draw(dungeon,Paid) is not int result) return null;
        (_additionalTrophies??=new())[row.Id]=(key,result);
        return result;
    }
}

public sealed partial class CharStore
{
    private const string TrophyListKey="raid_trophy_additional";

    // 同一个商品可以由两次不同的通关得到。用各自的留牌凭据区分，已购记为负商品号。
    // 周四六时统一换周，与攻坚入场的周六周期无关。
    private static JsonObject? AdditionalRows(JsonObject root,string week,bool create)
    {
        if (root[TrophyListKey] is {} prior)
        {
            if (prior is not JsonObject saved || saved["week"] is not JsonValue stamp ||
                !stamp.TryGetValue<string>(out var period) || saved["rows"] is not JsonObject rows)
                return null;
            if (period==week) return rows;
            if (string.CompareOrdinal(period,week)>0) return null;
        }
        if (!create) return null;
        var fresh=new JsonObject();
        root[TrophyListKey]=new JsonObject { ["week"]=week,["rows"]=fresh };
        return fresh;
    }

    private static void PlanAdditionalTrophy(GameSession s,CharRow row,JsonObject root,string key,DateTimeOffset now)
    {
        var pass=s.SpecialRunKind switch
        {
            8 => s.Ozma?.Admission,
            9 => s.Prey?.Admission,
            10 => s.Sirocco?.Admission,
            12 => s.CosmoFiend?.Admission,
            _ => null
        };
        if (pass==null) return;
        string week=DungeonCountsWeek(now);
        if (AdditionalRows(root,week,false)?.ContainsKey(key)==true ||
            pass.AdditionalTrophy(row,s.DungeonId,key) is not int result) return;
        if (AdditionalRows(root,week,true) is {} offers) offers[key]=result;
    }

    internal readonly record struct AdditionalEntry(string Key,int Sku);

    private static AdditionalEntry[] AvailableTrophies(JsonObject? rows)
    {
        if (rows==null) return [];
        var list=new List<AdditionalEntry>();
        foreach (var (key,node) in rows)
        {
            if (node is not JsonValue value || !value.TryGetValue<int>(out int sku) ||
                sku<=0 || AdditionalRaidTrophyCN.Find(sku)==null) continue;
            list.Add(new(key,sku));
            // 原窗内存下标为一字节，C1737 扩展成 U16。后续记录保留，前列购入后顺移。
            if (list.Count==byte.MaxValue+1) break;
        }
        return list.ToArray();
    }

    internal static AdditionalEntry[] AdditionalTrophies(CharRow row,string week)
    {
        if (!row.StateJson.Contains(TrophyListKey,StringComparison.Ordinal)) return [];
        return AvailableTrophies(AdditionalRows(JsonNode.Parse(row.StateJson)!.AsObject(),week,false));
    }

    internal CharRow? BuyAdditionalTrophy(CharRow row,string week,ushort index,AdditionalEntry shown,out string reason)
    {
        reason="";
        if (PostgresUp || index>byte.MaxValue || AdditionalRaidTrophyCN.Find(shown.Sku) is not {} offer)
            return null;
        lock (_gate)
        {
            var now=DateTimeOffset.UtcNow;
            if (week!=DungeonCountsWeek(now) || !_file.Characters.Contains(row)) return null;
            var root=JsonNode.Parse(row.StateJson)!.AsObject();
            if (AdditionalRows(root,week,false) is not {} rows) return null;
            var current=AvailableTrophies(rows);
            if (index>=current.Length || current[index]!=shown) return null;

            // 仅限通关的角色购买。不渝之咏从当前账号材料栏扣，不改两项周获取量。
            var account=AdventureData(row.AccountId);
            int balance=account.Materials.Undying;
            if (balance<offer.Price || balance>AccountSongCap)
            {
                reason=$"这件追加商品需要 {offer.Price} 个不渝之咏，请检查账号材料栏。";
                return null;
            }
            var bag=GetInventory(row);
            if (!PlaceInBag(row,bag,offer.Item,offer.Count,out var gain) || LockedInBag(row,gain.Slot))
            {
                reason="请检查背包空位和道具锁，未扣不渝之咏。";
                return null;
            }
            rows[shown.Key]=-shown.Sku;
            if (WriteReceivedItems(row,root.ToJsonString(),bag) is not {} state ||
                CrossedBagExpiry(row,now,bag) || DungeonCountsWeek(DateTimeOffset.UtcNow)!=week)
                return null;
            var planned=row with { StateJson=state };
            if (!GetInventory(planned).OrderBy(i=>i.Slot).SequenceEqual(bag.OrderBy(i=>i.Slot)) ||
                AdditionalTrophies(planned,week).Contains(shown)) return null;
            account=account with { Materials=account.Materials with { Undying=balance-offer.Price } };
            return CommitTeamAndCharacter(row,account,state,row.Level);
        }
    }
}

public sealed partial class GameServer
{
    private sealed record TrophyView(int Character,string Account,string Week,int Earned,CharStore.AdditionalEntry[] Entries);
    private readonly ConditionalWeakTable<GameSession,TrophyView> _additionalTrophyViews=new();

    private bool AdditionalTrophiesExpired(GameSession s,DateTimeOffset now) =>
        _additionalTrophyViews.TryGetValue(s,out var screen) &&
        screen.Character==s.Selected?.Id && screen.Account==s.Account &&
        screen.Week!=CharStore.DungeonCountsWeek(now);

    // CN100 N1787 在 021DCC70 整表替换。换角色即使无商品也发送零条，清除前一角色页面。
    private Task SendAdditionalTrophiesAsync(Stream stream,GameSession s)
    {
        if (s.Selected is not {} row || row.AccountId!=s.Account) return Task.CompletedTask;
        string week=CharStore.DungeonCountsWeek(DateTimeOffset.UtcNow);
        // 购买不会消耗周获取量。若在保存或发包期间跨周，一并刷新两项周计数。
        if (!_additionalTrophyViews.TryGetValue(s,out var shown) || shown.Character!=row.Id ||
            shown.Account!=row.AccountId || shown.Week!=week)
            return SendSongCountsAsync(stream,s);
        return PublishAdditionalTrophiesAsync(stream,s,row,week,shown.Earned);
    }

    private async Task PublishAdditionalTrophiesAsync(Stream stream,GameSession s,CharRow row,string week,int earned)
    {
        if (s.Selected?.Id!=row.Id || row.AccountId!=s.Account) return;
        var entries=CharStore.AdditionalTrophies(row,week);
        var list=new List<byte>(2+entries.Length*4);
        Wire.PutU16(list,(ushort)entries.Length);
        foreach (var entry in entries) Wire.PutU32(list,(uint)entry.Sku);
        await SendAsync(stream,s,0,1787,list.ToArray(),"raid-trophy-list1787");
        if (s.Selected?.Id==row.Id && s.Account==row.AccountId)
            _additionalTrophyViews.AddOrUpdate(s,new(row.Id,row.AccountId,week,earned,entries));
    }

    // 0447B89A 原请求仅带 U16 下标和 U32 商品号。021DC350 成功无附加字段。
    private async Task BuyAdditionalTrophyAsync(Stream stream,GameSession s,byte[] body)
    {
        string reason="";
        var before=s.Selected;
        bool live=before!=null && CurrentPlayer(s) && s.Phase=="Town";
        if (live && before!=null && body.Length==6 &&
            _additionalTrophyViews.TryGetValue(s,out var screen) &&
            screen.Character==before.Id && screen.Account==before.AccountId &&
            !GoodsReplay(s,before.Id,1737,body))
        {
            ushort index=BitConverter.ToUInt16(body,0);
            uint sku=BitConverter.ToUInt32(body,2);
            if (index<screen.Entries.Length && screen.Entries[index].Sku==sku &&
                _store.BuyAdditionalTrophy(before,screen.Week,index,screen.Entries[index],out reason) is {} saved)
            {
                GoodsReplay(s,before.Id,1737,body,true);
                ApplyTicketRow(s,saved);
                await SendCraftChangesAsync(stream,s,before);
                await SendAsync(stream,s,0,13,Packets.AradInventory(_store.AdventureMaterials(saved.AccountId)),
                    "raid-trophy-account44");
                await SendAdditionalTrophiesAsync(stream,s);
                await SendAsync(stream,s,1,1737,Packets.Ack(),"raid-trophy-bought1737");
                return;
            }
        }
        await SendAsync(stream,s,1,1737,Packets.Fail(3),"raid-trophy-refused1737");
        if (!live) return;
        await SendAdditionalTrophiesAsync(stream,s);
        if (reason.Length!=0) await ActivityFeedbackAsync(stream,s,reason);
    }
}
