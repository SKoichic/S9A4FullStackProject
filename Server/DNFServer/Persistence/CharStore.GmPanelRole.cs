#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
namespace FreshRoot;

internal static partial class ExpertJobs
{
    internal static int PanelLimit(int level)=>level<Limits[0]?0:RankLimit(level);
    internal static int PanelExp(int rank)=>rank==1?0:Exp[rank-2];
}

public sealed partial class CharStore
{
    private static int PanelBonus(CharRow row,string field)
    {
        if(!row.StateJson.Contains("\""+field+"\"",StringComparison.Ordinal))return 0;
        using var doc=JsonDocument.Parse(row.StateJson);
        return doc.RootElement.TryGetProperty(field,out var x)&&x.TryGetInt32(out int n)?n:0;
    }
    internal static long PanelSp(CharRow? row,int level)=>Math.Clamp(TotalSpForLevel(level)+(row==null?0:PanelBonus(row,"gm_sp")),0,65535);

    private static IEnumerable<int> PanelCareers(CharRow row)
    {
        for(int branch=0;branch<=5;branch++)
        {
            if(row.Job is 9 or 10 ? branch!=0 : branch==0 || !SkillBranches.HasBranch(row.Job,branch))continue;
            yield return branch;
            for(int stage=1;stage<=3;stage++)
            {
                var p=AwakeningProfiles.Get(row.Job,branch,stage);
                if(p==null||row.Level<p.MinLevel)break;
                yield return (stage<<4)|branch;
            }
        }
    }

    // GM 加成由两页共用，已用点数按页独立。只读 N19 使用的备用页投影，不切换或改写技能。
    private sealed record PanelStyles(int Current,long OtherSpent,int OtherTp,bool Unavailable);
    private PanelStyles PanelSkillStyles(CharRow row)
    {
        using var doc=JsonDocument.Parse(row.StateJson);
        var root=doc.RootElement;
        if(!root.TryGetProperty(OtherStyleKey,out var other)&&!root.TryGetProperty(StyleKey,out _))
            return new(0,0,0,false);
        int index=StyleIndex(row);
        var unavailable=new PanelStyles(index<=1?index+1:0,0,0,true);
        if(index>1)return unavailable;
        try
        {
            // 原读法会跳过无效技能行，不能据此把原页当作零消费。
            if(!other.TryGetProperty("level",out var level)||!level.TryGetInt32(out var lv)||lv is <1 or >100||
                !other.TryGetProperty("job",out var job)||!job.TryGetInt32(out _)||
                !other.TryGetProperty("grow",out var grow)||!grow.TryGetByte(out _)||
                !other.TryGetProperty("sp_spent",out var sp)||!sp.TryGetInt64(out var spent)||spent<0||
                other.GetProperty("skills").GetArrayLength()!=StoredSkills(other).Count||
                OtherStyle(row) is not {} alt)return unavailable;
            return new(index+1,GetSpSpent(alt),AvailableTp(alt),false);
        }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or InvalidDataException or OverflowException or FormatException or ArgumentException)
        {
            return unavailable;
        }
    }

    private object PanelProfile(CharRow row)=>new{
        styles=PanelSkillStyles(row),
        exp=GetExp(row),max=TotalExpForLevel(100),career=(int)GetGrowType(row),careers=PanelCareers(row).ToArray(),
        extras=GetEquipSlotStat(row)&19,sp=AvailableSp(row),spent=GetSpSpent(row),baseSp=TotalSpForLevel(row.Level),
        tp=AvailableTp(row),tpBonus=PanelBonus(row,"gm_tp"),fatigue=GetFatigue(row),limit=GetFatigueLimit(row),
        expert=ExpertJobs.Current(row),rank=ExpertJobs.State(row)?["level"]?.GetValue<int>()??0,
        maxRank=ExpertJobs.PanelLimit(row.Level),contracts=PremiumExpirations(row.AccountId),
        stones=GetTalismanItems(row).Select(t=>new{t.Item,t.Slot}).ToArray()
    };

    private object PanelProfileWrite(CharRow row,JsonElement edit)
    {
        var root=JsonNode.Parse(row.StateJson)!.AsObject();
        switch(edit.ActionName())
        {
            case "exp":
                ulong exp=edit.GetProperty("exp").GetUInt64();
                if(exp>TotalExpForLevel(100))throw new InvalidDataException("经验超过满级起点。");
                return PanelSave(row,WithExpAndLevel(row.StateJson,exp,LevelForTotalExp(exp)),"累计经验");
            case "extras":
                return PanelSave(row,WithEquipSlotStat(row.StateJson,GetEquipSlotStat(row)|19),"特殊三槽");
            case "energy":
                return PanelSave(row,WithFatigue(row.StateJson,GetFatigueLimit(row)),"疲劳");
            case "sp":
                int free=edit.Number("value",0,50000);
                if(GetSpSpent(row)>50000-free)throw new InvalidDataException("已用与剩余 SP 合计不能超过 50000。");
                long total=GetSpSpent(row)+free;
                var spStyles=PanelSkillStyles(row);
                if(spStyles.Unavailable&&total<PanelSp(row,row.Level))
                    throw new InvalidDataException("无法核对备用技能页，不能降低 SP 总额。");
                if(total<spStyles.OtherSpent)
                    throw new InvalidDataException($"备用技能页已用 {spStyles.OtherSpent} SP，请先切换并退还点数。");
                root["gm_sp"]=checked((int)(total-TotalSpForLevel(row.Level)));
                return PanelSave(row,root.ToJsonString(),"技能点");
            case "tp":
                int bonus=edit.Number("value",0,200);
                int priorBonus=PanelBonus(row,"gm_tp");
                if(row.Level<50||AvailableTp(row)+bonus<priorBonus)
                    throw new InvalidDataException("50 级开放 TP，降低加成前请先退还已消耗点数。");
                if(bonus<priorBonus)
                {
                    var tpStyles=PanelSkillStyles(row);
                    if(tpStyles.Unavailable)throw new InvalidDataException("无法核对备用技能页，不能降低 TP 加成。");
                    if(tpStyles.Current!=0&&tpStyles.OtherTp+bonus<priorBonus)
                        throw new InvalidDataException("备用技能页已消耗这些 TP，请先切换并退还点数。");
                }
                root["gm_tp"]=bonus;
                return PanelSave(row,root.ToJsonString(),"TP 加成");
            case "career":
            case "reset":
            {
                bool reset=edit.ActionName()=="reset";
                byte career=reset?GetGrowType(row):(byte)edit.Number("value",0,53);
                if(!reset&&(!PanelCareers(row).Contains(career)||career==GetGrowType(row)||PendingGrowthJobMail(row)))
                    throw new InvalidDataException("转职未改变、觉醒条件未满足或有尚未发放的转职奖励。");
                var next=CareerSkills(row,career)??throw new InvalidDataException("技能栏存在无法转换的记录，未修改。");
                root["grow_type"]=career;
                WriteSkills(root,next,0);
                root.Remove("duel_skills");root.Remove("duel_sp_spent"); // 换职业后 PK 套下次进决斗按新职业复制
                var after=row with{StateJson=root.ToJsonString()};
                if(!reset&&(GetEquipment(row).Any(eq=>eq.ItemId>0&&eq.EquipSlot is 11 or OffHandSlot&&!CanPutOn(after,eq.ItemId,eq.EquipSlot))||
                   GetWornTalismans(row).Any(t=>RuneBook.Find(t.Item)?.CanWear(after)!=true)||
                   GetTalismanItems(row).Any(t=>t.Slot is >=320 and <=328&&RuneBook.Find(t.Item)?.CanWear(after)!=true)||
                   GetAcceptedQuests(row).Any(q=>QuestCatalog.CharacterEligible(row,q)&&!QuestCatalog.CharacterEligible(after,q))))
                   throw new InvalidDataException("请先处理与新职业冲突的武器、护石、符文或已接任务。");
                return PanelSave(row,after.StateJson,reset?"技能重置":"职业与觉醒");
            }
            case "expert":
            {
                int id=edit.Number("job",0,4);
                int old=ExpertJobs.Current(row);
                if(id==0&&old==0)throw new InvalidDataException("尚未学习副职业。");
                int level=id==0?0:edit.Number("rank",1,ExpertJobs.PanelLimit(row.Level));
                if(id!=old)
                {
                    var skills=GetSkills(row);
                    foreach(var path in ExpertJobs.Paths)
                    {
                        skills.Remove(path.Skill);
                        foreach(var q in path.Quests)(root["npc_quest_ready"] as JsonObject)?.Remove(q.ToString());
                    }
                    int count=root["expert_job"]?["giveups"]?.GetValue<int>()??0;
                    root["expert_job"]=new JsonObject{["id"]=0,["giveups"]=count};
                    var done=GetCompletedQuests(row); done.RemoveAll(q=>ExpertJobs.Route(q)!=null);
                    var active=GetAcceptedQuests(row);active.RemoveAll(q=>ExpertJobs.Route(q)!=null);
                    if(id>0)
                    {
                        var job=ExpertJobs.Paths.Single(p=>p.Id==id);
                        ExpertJobs.Grant(root,job);
                        ExpertJobs.LearnSkill(row,job,skills);
                        done.Add(job.Quests[0]);
                    }
                    WriteSkills(root,skills,GetSpSpent(row));
                    root=JsonNode.Parse(WithAcceptedQuests(WithCompletedQuests(root.ToJsonString(),done),active))!.AsObject();
                }
                if(id!=0)
                {
                    var job=root["expert_job"]!.AsObject();
                    job["exp"]=ExpertJobs.PanelExp(level);job["level"]=level;
                    if(id is 1 or 3)job["machine_level"]=level;
                    // 同步等级自动配方。保留同职业已学配方和剩余耐久，城镇的 N205 无需等到重新选角。
                    ExpertJobs.RefreshRank(root,row.Level);
                }
                return PanelSave(row,root.ToJsonString(),"副职业");
            }
            case "contract":
            {
                byte key=(byte)edit.Number("type",1,255);
                int days=edit.Number("days",1,3650);
                if(!PremiumContracts.Rules.Values.Any(v=>v.Type==key))throw new InvalidDataException("本版未启用这种契约。");
                var data=PremiumExpirations(row.AccountId);
                long until=checked(Math.Max(DateTimeOffset.UtcNow.ToUnixTimeSeconds(),data.GetValueOrDefault(key))+days*86400L);
                if(until>DateTimeOffset.UtcNow.AddYears(30).ToUnixTimeSeconds())throw new InvalidDataException("累计期限过长。");
                data[key]=until;
                var next=_file.StageRoster();
                next.PremiumExpirations=new(_file.PremiumExpirations){[row.AccountId]=data};
                SaveFile(next);
                return new{message=$"账号契约 #{key} 已续期 {days} 天。"};
            }
            default:throw new InvalidDataException("未知角色操作。");
        }
    }
}
