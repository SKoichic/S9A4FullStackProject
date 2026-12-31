#nullable enable
using System;
using System.Text.Json.Nodes;

namespace FreshRoot;

public sealed partial class CharStore
{
    // poemtry 的组队希望采用「Plan + SaveHopeGroup」两步提交：先算出新行不落盘，
    // 由 GameServer.Third 统一以 CommitPartyStates 原子写入。S9A4 旧的
    // EnterHope/ChargeHopeArea 仍保留给单人或旧入口使用。
    internal static byte[] HopeEntryCounts(CharRow row,DateTimeOffset now,bool unlimited)
    {
        var used=unlimited ? (Daily:0,Weekly:0) : HopeSpent(row,now);
        var packet=new byte[6];
        BitConverter.GetBytes(HopeDungeon).CopyTo(packet,0);
        packet[4]=(byte)Math.Clamp(HopeDailyLimit-used.Daily,0,HopeDailyLimit);
        packet[5]=(byte)Math.Clamp(HopeWeekLimit-used.Weekly,0,HopeWeekLimit);
        return packet;
    }

    internal CharRow? PlanHopeEntry(CharRow row,Guid ticket,int maze,DateTimeOffset now)
    {
        if(!HopeUnlocked(row) || ticket==Guid.Empty || maze is <0 or >4) return null;
        var root=JsonNode.Parse(FatigueRules.NormalizeFatigueState(row.StateJson,now))!.AsObject();
        var used=HopeUsage(root,now);
        if(root.ContainsKey(HopeQueue) || (!UnlimitedEntries && (used.Daily>=HopeDailyLimit || used.Weekly>=HopeWeekLimit)) ||
            ReadCount(root,"fatigue")<HopeCost || root[HopeStamp]?.GetValue<string>()==ticket.ToString("N"))return null;
        if(!UnlimitedEntries)WriteHopeUsage(root,used.Daily+1,used.Weekly+1,now);
        root[HopeStamp]=ticket.ToString("N");
        root["hope_maze"]=maze;
        root["hope_area_paid"]=0;
        root.Remove("hope_settled");
        return row with {StateJson=root.ToJsonString()};
    }

    internal CharRow? PlanHopeArea(CharRow row,Guid ticket,int maze,int area,DateTimeOffset now)
    {
        if(!HopePaid(row,ticket,maze) || area is <0 or >8)return null;
        var root=JsonNode.Parse(FatigueRules.NormalizeFatigueState(row.StateJson,now))!.AsObject();
        if(root.ContainsKey("hope_settled"))return null;
        int mask=ReadCount(root,"hope_area_paid");
        if((mask & (1<<area))!=0)return row;
        int stage=area switch {0=>0,1 or 2=>1,3 or 4 or 5=>2,_=>3};
        if(System.Numerics.BitOperations.PopCount((uint)mask)!=stage)return null;
        root["hope_area_paid"]=mask | (1<<area);
        int fatigue=ReadCount(root,"fatigue");
        if(fatigue<HopeCost)return null;
        root["fatigue"]=fatigue-HopeCost;
        return row with {StateJson=root.ToJsonString()};
    }
}
