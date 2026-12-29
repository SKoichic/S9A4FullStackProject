#nullable enable
using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace FreshRoot;

// FIX-0005. All eight [teleport potion] items must wait for their own
// destination packet. A cancelled map click is never an ordinary C44 use.
internal static class TravelPotionsCN
{
    internal const uint Alchemy=2600014, Seria=2680784, AccountInn=490701707;

    internal static bool IsTravelItem(long item) => item is
        Alchemy or Seria or AccountInn or 2680443 or 2680728 or 2749064 or 10151895 or 10151934;

    // 2680443, 2680728 and 2749064 have explicit past dates in their descriptions.
    // Neither 10151xxx item has a usable CN label. Keep them reserved.
    internal static bool Allows(long item,int level) => item switch
    {
        Seria => level>=8,
        Alchemy or AccountInn => level>=60,
        _ => false
    };

    internal static bool InnTarget(long item,uint town) =>
        town is 1 or 2 or 3 or 4 or 5 or 6 or 9 or 11 or 14 or 18 or 20 or 21 or 22 or 30 or 31 ||
        town==17 && item!=AccountInn;
}

internal sealed partial record TownResume
{
    // C237 0352FFB5 carries map coordinates. 034B8707 carries an NPC
    // anchor plus 30 in Y; no NPC id is sent. The old 0226F583 destination
    // list uses 32767 for both coordinates and zero for the area.
    internal TownResume? PotionLanding(CharRow row,int stage,bool map,out string reason)
    {
        reason="请在城镇地图上选择可到达的地点。";
        if(PublicAuraRegion(Town,Area)==null)return null;
        if(map)return PrivilegeLanding(row,out reason);
        foreach(var point in AuraNpcPoints)
        {
            if(point.Town!=Town || point.Area!=Area || point.X!=X || point.WireY!=Y)continue;
            var landing=PublicAuraLanding(row,stage,out reason,point.Npc,false);
            if(landing!=null && landing.PrivilegeLanding(row,out reason)==landing)return landing;
        }
        return null;
    }

    // 传送药剂旅馆出口按 1.3 的固定城镇门口坐标，不依赖上一条赛丽亚出口记录。
    private static TownResume? InnStreet(uint town) => town switch
    {
        6 => new(town,0,886,204,5),
        9 => new(town,0,215,210,5),
        11 => new(town,0,2012,220,5),
        14 => new(town,0,321,212,5),
        17 => new(town,1,1320,190,5),
        20 => new(town,1,830,213,5),
        22 => new(town,1,929,220,5),
        30 => new(town,1,750,253,5),
        31 => new(town,1,1841,219,5),
        39 => new(town,0,582,177,5),
        40 => new(town,0,470,180,5),
        41 => new(town,1,200,110,5),
        42 => new(town,0,143,214,5),
        43 => new(town,0,1177,482,5),
        46 => new(town,0,573,87,5),
        54 => new(town,1,1050,494,5),
        60 => new(town,1,1275,168,5),
        70 => new(town,1,1320,190,5),
        80 => new(town,0,1242,220,5),
        92 => new(town,0,811,180,5),
        _ => null
    };

    internal static TownResume? PotionInnExit(CharRow row,int stage,uint town)
    {
        var door=InnStreet(town);
        if(door==null || door.SeriaExit(row,stage)!=door || door.PrivilegeLanding(row,out _)!=door)
            return null;
        return door;
    }
}

public sealed partial class CharStore
{
    internal CharRow? SpendTravelPotion(CharRow row,ushort slot,uint item,TownResume destination,int stage)
    {
        var started=DateTimeOffset.UtcNow;
        if(!TravelPotionsCN.Allows(item,row.Level) || !AllowedBagPosition(row,item,slot) ||
           destination.PrivilegeLanding(row,out _)!=destination)return null;
        var root=PrepareBagRemoval(row,[(0u,slot,item,1L)],out var inventory);
        if(root==null)return null;
        // A public return point and the spent stack belong to the same save.
        // The four transient towns never replace the character's return point.
        if(destination.Allowed(row,stage))
            root[TownResume.Key]=JsonSerializer.SerializeToNode(destination);
        var next=WriteDebitedInventory(row,root,inventory,started);
        return next==null ? null : CommitCharacterState(row,next);
    }
}

public sealed partial class GameServer
{
    private async Task TravelByPotionAsync(Stream stream,GameSession s,byte[] body)
    {
        async Task Deny(string? text=null)
        {
            await SendAsync(stream,s,1,237,Packets.Fail(20),"town-potion-denied237");
            if(text!=null && CurrentPlayer(s))await ActivityFeedbackAsync(stream,s,text+" 药剂已保留。");
        }

        bool map=body.Length==17;
        if(body.Length is not (16 or 17) || body[6]!=0 || map && body[16]!=1 ||
           !CurrentPlayer(s) || s.Selected is not {} row || s.Phase!="Town" ||
           !s.BackpackInitSent || s.ChannelEntryAreaPending || s.PendingStoryWalk!=null ||
           s.SpecialRunPartyId!=0 || s.SpecialRunKind!=0 || IsAnyRaidChannel(s) ||
           !CharStore.IsTutorialFinished(row) || GoodsReplay(s,row.Id,237,body))
        {
            await Deny();return;
        }
        ushort slot=BitConverter.ToUInt16(body,0);
        uint item=BitConverter.ToUInt32(body,2),town=BitConverter.ToUInt32(body,7);
        byte area=body[11];
        int x=BitConverter.ToUInt16(body,12),y=BitConverter.ToUInt16(body,14);
        if(!TravelPotionsCN.Allows(item,row.Level) || !CanUseTownResume(s,town) ||
           EmpireArenaAreaDenial(s,town,area)!=null ||
           !CharStore.GetInventory(row).Exists(p=>p.Slot==slot && p.ItemId==item && p.Count>0))
        {
            await Deny();return;
        }
        int timer=checked(-(int)item);
        if(s.PotionReadyAt.TryGetValue(timer,out long until) && until>Environment.TickCount64)
        {
            await Deny("瞬间移动药剂还在冷却中。");return;
        }
        int stage=AccelerationRoadStage(s,row);
        bool list=!map && area==0 && x==short.MaxValue && y==short.MaxValue;
        string reason="请先满足目的地的等级、任务和通行条件。";
        var request=new TownResume(town,area,x,y,5);
        var point=list ? null : request.PotionLanding(row,stage,map,out reason);
        if(!list && point==null)
        {
            await Deny(reason);return;
        }
        bool inn=list || item!=TravelPotionsCN.Alchemy;
        var target=inn ? TravelPotionsCN.InnTarget(item,town) ? TownResume.PotionInnExit(row,stage,town) : null : point;
        var landing=inn ? new TownResume(38,1,450,234,5) : point;
        if(target==null || landing==null || inn && !CanUseTownResume(s,38))
        {
            await Deny("该地区没有可用的旅馆出口。");return;
        }
        if(s.Town==landing.Town && s.Area==landing.Area &&
           (inn ? SeriaDestination(s).Town==target.Town : s.X==landing.X && s.Y==landing.Y))
        {
            await Deny("已到达所选地点。");return;
        }
        var saved=_store.SpendTravelPotion(row,slot,item,target,stage);
        if(saved==null)
        {
            await Deny("请检查背包位置或道具锁。");return;
        }
        GoodsReplay(s,row.Id,237,body,true);
        ApplyTicketRow(s,saved);
        s.PotionReadyAt[timer]=Environment.TickCount64+10_000;
        s.SeriaWarpTown=0;s.SeriaDoorSentUntil=0;s.SeriaOverlapUntil=0;
        s.Town=landing.Town;s.Area=landing.Area;s.X=landing.X;s.Y=landing.Y;s.Dir=landing.Dir;
        s.InLoginRoom=s.Town==38 && s.Area==1;
        // 030288F0 checks the original slot and item before executing its
        // native cooldown. Refresh the consumed stack only after that ACK.
        await SendAsync(stream,s,1,237,[1,..body.AsSpan(0,6)],"town-potion237");
        await SendQuestInventoryChangesAsync(stream,s,row,saved);
        await SendTownAreaAsync(stream,s);
    }
}
