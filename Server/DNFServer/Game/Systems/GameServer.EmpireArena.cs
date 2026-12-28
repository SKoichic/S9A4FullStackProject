#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;

namespace FreshRoot;

internal static class EmpireArenaCN
{
    internal const int Channel=39, Level=90;
    internal const uint Town=48, Npc=604, Shop=260;
    internal static bool Dungeon(uint id) => id is 320 or 336;
    internal static bool Goods(uint id) => ArenaShopCN.AdditionalOffer(id)!=null || id is 10304535 or 10304575 or 10307676 or 10307678;
}

public sealed partial class GameServer
{
    // Client 0330A92F -> 0236F1B0(0) and 0237899B -> 02B47FF0(Type 39).
    // A real channel switch uses C3. C36 alone cannot switch game endpoints.
    private bool EmpireArenaChannel(GameSession s) => LoginChannelType(s)==EmpireArenaCN.Channel;

    private string? EmpireArenaAreaDenial(GameSession s,uint town,uint area)
    {
        if(town!=EmpireArenaCN.Town)
            return EmpireArenaChannel(s) ? "请通过频道选择离开帝国竞技场。" : null;
        if(area!=0) return "帝国竞技场没有这个区域。";
        if(s.Selected is not { Level: >= EmpireArenaCN.Level }) return "进入帝国竞技场需要达到90级。";
        return EmpireArenaChannel(s) ? null : "请从艾尔文防线的贝雅特丽齐处切换到帝国竞技场频道。";
    }

    private bool InEmpireArena(GameSession s) => CurrentPlayer(s) && s.Phase=="Town" &&
        s.Town==EmpireArenaCN.Town && EmpireArenaAreaDenial(s,s.Town,s.Area)==null &&
        s.SpecialRunKind==0 && s.SpecialRunPartyId==0;

    private async Task DenyEmpireArenaBattleAsync(Stream stream,GameSession s,ushort op)
    {
        // C1453 error 18 continues to C15 on the client. Do not use it for a rejection.
        await SendAsync(stream,s,1,op,Packets.Fail(20),"dtt-battle-unavailable");
        if(CurrentPlayer(s)) await ActivityFeedbackAsync(stream,s,
            "请在帝国竞技场频道选好两名角色，由队员1确认当日模式，再从入口挑战。");
    }

    private bool EmpireArenaPair(GameSession s,int first,int second,out int captain,out int partner)
    {
        captain=partner=0;
        if(!InEmpireArena(s) || s.Account==null || first==second || first<0 || second<0 ||
           first>byte.MaxValue || second>byte.MaxValue || first>=s.Roster.Count || second>=s.Roster.Count)
            return false;
        var live=_store.ListCharacters(s.Account);
        bool Eligible(int slot) =>
            slot<live.Count && live[slot].Id==s.Roster[slot].Id && live[slot].AccountId==s.Account &&
            live[slot].Level>=EmpireArenaCN.Level &&
            !BladeSongRestrictions.IsRestricted(live[slot],BladeSongEventEnded());
        if(!Eligible(first) || !Eligible(second) || live[first].Id==live[second].Id) return false;
        captain=live[first].Id;
        partner=live[second].Id;
        return true;
    }

    private async Task HandleEmpireArenaAsync(Stream stream,GameSession s,ushort op,byte[] body)
    {
        // 02373580 writes two (realm, roster index) pairs. The realm byte is
        // echoed as a client label only. Both lookups use the authenticated account.
        if(op==1452 && body.Length==4 && body[0]==body[2] &&
           EmpireArenaPair(s,body[1],body[3],out int first,out int second))
        {
            if (s.EmpireArenaTeam is not {} prior || prior.Captain!=first || prior.Partner!=second ||
                prior.Realm!=body[0]) s.EmpireReady=null;
            s.EmpireArenaTeam=(first,second,body[0]);
            await SendAsync(stream,s,1,op,new byte[]{1,body[0],body[1],body[2],body[3]},"dtt-team1452");
            return;
        }
        if(op==1453)
        {
            await PurchaseEmpireArenaAsync(stream,s,body);
            return;
        }
        await SendAsync(stream,s,1,op,Packets.Fail(20),"dtt-team-rejected1452");
        if(CurrentPlayer(s)) await ActivityFeedbackAsync(stream,s,
            "请在帝国竞技场频道选择账号内两名不同的90级及以上角色。");
    }

    private async Task RestoreEmpireArenaTeamAsync(Stream stream,GameSession s)
    {
        // 023638AC may select the captain through C7 and C4. N1381 is only
        // sent after that C4, never on C1452 itself (the reader can re-send C1452).
        s.EmpireReady=null;
        await EmpireStatusAsync(stream,s);
        if(s.EmpireArenaTeam is not {} saved || s.Selected?.Id!=saved.Captain) return;
        int a=s.Roster.FindIndex(c=>c.Id==saved.Captain);
        int b=s.Roster.FindIndex(c=>c.Id==saved.Partner);
        if(!EmpireArenaPair(s,a,b,out int captain,out int partner) ||
           captain!=saved.Captain || partner!=saved.Partner)
        {
            s.EmpireArenaTeam=null;
            return;
        }
        await SendAsync(stream,s,0,1381,new byte[]{saved.Realm,(byte)a,saved.Realm,(byte)b},"dtt-team1381");
    }
}
