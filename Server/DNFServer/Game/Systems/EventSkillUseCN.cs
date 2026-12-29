using System;
using System.IO;
using System.Threading.Tasks;

namespace FreshRoot;

internal static partial class EventSkillUseCN
{
    internal static bool ConsumesCube(int job,int skill) =>
        ATInfighterSkills.CubeCost(job,skill)>0 ||
        ATParamedicSkills.CubeCost(job,skill)>0 ||
        job>=0 && job<CubeSkills.Length && Array.BinarySearch(CubeSkills[job],skill)>=0;

    // The male Striker binds Double Release, but Flame Legs is his
    // [fixed level skill] and the attack marked [awakening] 1.
    internal static bool FirstAwakeningCast(int job,byte grow,int skill)
    {
        int stage=grow>>4, branch=grow&15;
        if (stage<1 || stage>3 || skill<=0) return false;
        if (job==7 && branch==2) return skill==41;
        return AwakeningProfiles.Get(job,branch,stage)?.Selectable is [var first,..] && first==skill;
    }

    // These three [awakening] 2 skills have a distinct selectable command.
    // The free rank from quest 6413 grants the main skill, not that command.
    internal static int SecondAwakeningCommand(int job,byte grow,int skill) =>
        (job,grow&15,skill) switch
        {
            (1,3,59) => 114,
            (3,2,96) => 314,
            (4,1,238) => 300,
            _ => 0
        };

    internal static int AwakeningMission(int job,byte grow,int id)
    {
        int stage=grow>>4, branch=grow&15;
        if (stage<2 || id<=0) return 0;
        var profile=AwakeningProfiles.Get(job,branch,stage);
        if (profile?.Selectable is {Length:>=2} && profile.Selectable[1]>0 &&
            (profile.Selectable[1]==id || profile.Selectable[1]==SecondAwakeningCommand(job,grow,id)))
            return 13;
        // The Creator's two child actions are separate from the selector skills.
        if (job==10 && id==262) return 13;
        if (stage!=3 || AwakeningProfiles.Maximum(job,branch,stage,id) is not >0) return 0;
        // Battle Mage receives the form (397) on advancement. Only the
        // separate attack (398) is marked [awakening] 3.
        if (job==3 && branch==3 && id==397) return 0;
        var def=SkillBranches.Get(job,id,grow);
        if (def is not {RequiredLevel:100}) return 0;
        // Mortal Gospel has no [type] and Catastrophe is an affiliated skill.
        return def.Active || job==4 && id==299 || job==10 && id==411 ? 22 : 0;
    }
}

public sealed partial class CharStore
{
    internal CharRow RecordSkillTitles(CharRow row,bool awakening,int cubes)
    {
        var state=System.Text.Json.Nodes.JsonNode.Parse(row.StateJson)!.AsObject();
        bool changed=awakening && TitleBook.Advance(row,state,6597);
        if(cubes>0) changed|=TitleBook.Advance(row,state,6532,cubes);
        return changed ? CommitCharacterState(row,state.ToJsonString()) : null;
    }
}

public sealed partial class GameServer
{
    private async Task RecordEventSkillAsync(Stream stream,GameSession s,byte[] body)
    {
        // C38 38FEFE1. Consume the previous C18 receipt once, even if this
        // use is ineligible. Never issue a second inventory debit here.
        s.AwakeningTitleReport=null;
        var receipt=s.PaidSkillCubes;
        s.PaidSkillCubes=null;
        // 本版客户端 C38 实测为 15 字节（旧格式 11 字节），技能 ID 同在偏移 1；
        // 只认 11 会把全部技能使用事件丢掉，成长任务永远不计数。
        if (body.Length is not (11 or 15) || s.Phase!="Dungeon" || s.DungeonId==0 || s.PlayerDead ||
            s.SettlementStarted || s.Selected is not {} row || !CurrentPlayer(s)) return;
        int skill=BitConverter.ToUInt16(body,1);
        if (skill==0) return;
        await GrowthBoosterFactAsync(stream,s,cast:skill);
        if (s.SoulTournament is {Practice:true} drill)
        {
            drill.RecordDrillSkill(s,skill,Environment.TickCount64);
            return; // The practice ring does not credit pass or growth missions.
        }
        if (s.EmpireFight is { ActiveRole:1 } tag)
        {
            // 战斗成员 1 来自 N1382。选中角色仍是队长，不能据队长的同号技能
            // 记个人称号或成长任务。账号探险记沿用出战成员的已学技能与去重条件。
            if (!tag.Active(s) || !BattlePassOpen() || skill>=512 ||
                _store.FindCharacter(tag.Partner) is not {} member || member.AccountId!=tag.Account ||
                (ATInfighterSkills.Owns(member.Job,skill) && !ATInfighterSkills.CanCast(member,skill,_store)) ||
                (ATParamedicSkills.Owns(member.Job,skill) && !ATParamedicSkills.CanCast(member,skill,_store)) ||
                !EventSkillUseCN.ConsumesCube(member.Job,skill) ||
                !_store.DisplaySkills(member).TryGetValue(skill,out var actual) || actual.Level<=0) return;
            long stamp=Environment.TickCount64;
            if (s.PreviousEventSkill is {} last && last.Character==member.Id && last.Dungeon==s.DungeonId &&
                stamp-last.Tick<500 && last.Body.AsSpan().SequenceEqual(body)) return;
            s.PreviousEventSkill=(member.Id,s.DungeonId,stamp,(byte[])body.Clone());
            await BattlePassFactAsync(stream,s,15,1,3037);
            return;
        }
        if (ATInfighterSkills.Owns(row.Job,skill) && !ATInfighterSkills.CanCast(row,skill,_store)) return;
        if (ATParamedicSkills.Owns(row.Job,skill) && !ATParamedicSkills.CanCast(row,skill,_store)) return;

        bool cube=EventSkillUseCN.ConsumesCube(row.Job,skill) && BattlePassOpen();
        byte grow=CharStore.GetGrowType(row);
        int awakening=EventSkillUseCN.AwakeningMission(row.Job,grow,skill);
        // FIX-0011. The title also counts the first awakening below level 100.
        // Classify before considering the skill-switch mission (not an awakening).
        bool title=awakening!=0 || EventSkillUseCN.FirstAwakeningCast(row.Job,grow,skill);
        // 成长类任务练级期间就计数：二觉技能（13）在 Lv75 二觉后即可完成，
        // 不能再用 Lv100 门槛挡；三觉技能（22）本身是 Lv100 技能，维持门槛。
        int mission=awakening==13 || row.Level>=100 ? awakening : 0;
        if (mission==0 && SkillSwitchCN.Has(row) &&

            SkillSwitchCN.Read(row)?.Skill==skill && _store.ActiveSwitch(row).Skill==skill)
            mission=15;
        int paid=receipt is {} cost && cost.Character==row.Id && cost.Dungeon==s.DungeonId &&
            cost.Room==s.Room &&
            Environment.TickCount64-cost.At is >=0 and <5000 &&
            EventSkillUseCN.PaidCost(row.Job,skill,cost.Count) ? cost.Count : 0;
        if (!cube && mission==0 && !title && paid==0) return;
        if (ATInfighterSkills.Owns(row.Job,skill) && !ATInfighterSkills.CanCast(row,skill,_store)) return;
        if (ATParamedicSkills.Owns(row.Job,skill) && !ATParamedicSkills.CanCast(row,skill,_store)) return;
        var learned=CharStore.GetSkills(row);
        if (!learned.TryGetValue(skill,out var entry) || entry.Level<=0) return;
        // Growth asks for one successful use. For the cumulative title,
        // keep the original command when learned, including a standalone
        // Judgment. Only fall back to its main skill without that command.
        if (awakening==13 && EventSkillUseCN.SecondAwakeningCommand(row.Job,grow,skill) is >0 and var command &&
            learned.TryGetValue(command,out var followup) && followup.Level>0)
            title=false;
        if (!cube && mission==0 && !title && paid==0) return;
        long now=Environment.TickCount64;
        if (s.PreviousEventSkill is {} prior && prior.Character==row.Id && prior.Dungeon==s.DungeonId &&
            now-prior.Tick<500 && prior.Body.AsSpan().SequenceEqual(body))
        {
            // 重复施放通知不计次数。另一笔已配对的 3037 实扣只计入 6532，且不延长判重时间。
            if (paid==0) return;
            title=false;
            mission=0;
            cube=false;
        }
        else s.PreviousEventSkill=(row.Id,s.DungeonId,now,(byte[])body.Clone());
        if ((title || paid>0) && _store.RecordSkillTitles(row,title,paid) is {} saved)
        {
            // C409 may confirm a recorded cast. A cube-only change cannot authorize it.
            if (title && TitleBook.Remaining(saved,6597)<TitleBook.Remaining(row,6597))
                s.AwakeningTitleReport=(row.Id,s.DungeonId,s.DungeonEnteredAt);
            ApplyTicketRow(s,saved);
            if ((title && s.AcceptedQuests.Contains(6597u)) || (paid>0 && s.AcceptedQuests.Contains(6532u)))
                await SendAsync(stream,s,0,561,Packets.ActiveQuestList(s.AcceptedQuests,saved),"awakening-title561");
        }
        if (mission!=0) await RecordGrowthMissionActionAsync(stream,s,mission);
        if (cube) await BattlePassFactAsync(stream,s,15,1,3037);
    }
}
