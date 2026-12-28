#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FreshRoot;

// N1620 carries both jobs and both grow types for the recorded run, not
// necessarily the two characters currently selected in the lobby.
internal sealed record EmpireArenaScore(int Captain,int Partner,byte FirstJob,byte SecondJob,
    byte FirstGrow,byte SecondGrow,uint Milliseconds);

internal sealed partial class ChallengeLedger
{
    public Dictionary<int,EmpireArenaScore> EmpireTimes {get;set;}=new();

    // tagtournament.etc: 30000 is the minimum clear time for hard mode.
    // The service week is Thursday 06:00, also printed on tagtournament.img 48.
    internal bool RecordEmpireTime(int day,int today,uint ms,CharRow captain,CharRow partner)
    {
        if(ms<30000 || day<=0 || day>today || captain.Id==partner.Id ||
           captain.AccountId!=partner.AccountId || captain.Level<EmpireArenaCN.Level ||
           partner.Level<EmpireArenaCN.Level || (uint)captain.Job>=16 || (uint)partner.Job>=16)
            return false;
        int week=TournamentWeek(day), now=TournamentWeek(today);
        if(week<now-1 || EmpireTimes.Keys.Any(w=>w>now) ||
           (EmpireTimes.TryGetValue(week,out var best) && best!=null && best.Milliseconds<=ms))
            return false;
        foreach(int previous in EmpireTimes.Keys.Where(w=>w<now-1).ToArray()) EmpireTimes.Remove(previous);
        EmpireTimes[week]=new(captain.Id,partner.Id,(byte)captain.Job,(byte)partner.Job,
            CharStore.GetGrowType(captain),CharStore.GetGrowType(partner),ms);
        Dirty=true;
        return true;
    }

    internal EmpireArenaScore? EmpireBest(int day) => EmpireTimes.GetValueOrDefault(TournamentWeek(day));
}

public sealed partial class CharStore
{
    internal byte[] EmpireTimeView(CharRow row)
    {
        lock(_gate)
        {
            var result=new byte[13];
            result[4]=result[5]=16;
            if(PostgresUp || !_file.Characters.Contains(row)) return result;
            var ledger=ChallengeLedger.Read(AdventureData(row.AccountId).ChallengeState);
            var best=ledger.EmpireBest(AdventureServiceDay());
            if(best is { Milliseconds: >=30000, FirstJob:<16, SecondJob:<16 } && best.Captain!=best.Partner)
            {
                BitConverter.GetBytes(best.Milliseconds).CopyTo(result,0);
                result[4]=best.FirstJob;
                result[5]=best.SecondJob;
                result[6]=best.FirstGrow;
                result[7]=best.SecondGrow;
            }
            // No fabricated rank, rollover award or implied entitlement.
            // A solo server has no 20,000th finisher to supply a benchmark.
            // Show the table's 240 s as the local reference. Keep claims separate.
            BitConverter.GetBytes(240000u).CopyTo(result,8);
            return result;
        }
    }
}

public sealed partial class GameServer
{
    // N1620 advertises no claim while the native rank rule is unresolved.
    // A stale window must get a rejection and a fresh view, never a timeout.
    private async System.Threading.Tasks.Task ClaimEmpireTimeAsync(System.IO.Stream stream,GameSession s,byte[] body)
    {
        await SendAsync(stream,s,1,1610,Packets.Fail(20),"dtt-no-week-prize1610");
        if(!CurrentPlayer(s) || !EmpireArenaChannel(s)) return;
        await EmpireStatusAsync(stream,s);
        await ActivityFeedbackAsync(stream,s,"帝国竞技场 · 本周暂没有可领取的挑战奖励。");
    }
}
