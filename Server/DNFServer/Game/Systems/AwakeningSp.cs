using System;
using System.Linq;
using System.Collections.Generic;
namespace FreshRoot;

internal static partial class AwakeningSp
{
    // The new scroll quest explicitly cascades 6413. Neither level nor
    // awakening stage alone is proof of the skill discount.
    internal static bool Enabled(CharRow row) =>
        CharStore.GetCompletedQuests(row).Any(id => id is 6413 or CharStore.EnlightenmentQuest);

    internal static int Cost(bool enabled, int job, int id, SkillCatalog.Def def, int rank)
    {
        int price = SkillCatalog.Cost(def,rank);
        return enabled && !def.UsesTp ? Math.Max(0,price - Reduction(job,id,rank)) : price;
    }

    // 二觉主动的 [sp discount quest] 全额抵销每一级 SP 后，客户端把技能
    // 锁成「该技能无法变更」，不再接受手动加点；原版由服务端直接供给
    // 当前等级上限的免费等级（110cn LocalAutomaticAwakening 同规则）。
    // 只认原本要花 SP 且折扣后每级皆为 0 的技能：一觉固定等级（原价 0）
    // 与部分折扣的被动不在此列。分支上限由 SkillBranches.Get 的觉醒
    // 上限表把关，外分支上限为 0。每个真分支恰有一个此类技能。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int,byte,int,bool),Dictionary<int,int>> AutoCache=new();
    internal static Dictionary<int,int> AutoRanks(int job, byte grow, int level, bool contract=false) =>
        AutoCache.GetOrAdd((job,grow,level,contract),key =>
        {
            var result=new Dictionary<int,int>();
            if((key.Item2>>4)<2)return result;
            int effective=key.Item3+(key.Item4?5:0);
            foreach(int id in SkillBranches.Ids(key.Item1))
            {
                var def=SkillBranches.Get(key.Item1,id,key.Item2);
                if(def==null||def.UsesTp)continue;
                int cap=SkillCatalog.Cap(def,effective);
                if(cap<=0)continue;
                bool full=true;
                for(int rank=1;rank<=cap;rank++)
                    if(SkillCatalog.Cost(def,rank)<=0||Cost(true,key.Item1,id,def,rank)!=0){full=false;break;}
                if(full)result[id]=cap;
            }
            return result;
        });

    // [check skill on clear] and [sp discount quest] have 63 full
    // discounts for a level-85 skill, plus partial reductions for passives.
    // For three branches the selectable button is a dependent command.
    // The discounted skill is its prerequisite, never the command itself.
    internal static int FreeSkill(int job,byte grow)
    {
        if ((grow>>4) is not (2 or 3)) return 0;
        var choices=AwakeningProfiles.Get(job,grow&15,2)?.Selectable;
        if (choices is not { Length:>=2 }) return 0;
        int id=(job,choices[1]) switch { (1,114)=>59,(3,314)=>96,(4,300)=>238,_=>choices[1] };
        return Reduction(job,id,1)>0 ? id : 0;
    }

    // Only the quest owner's current branch may use the full waiver. Do
    // not spend SP, fill unrelated ranks, overwrite a shortcut, or store a
    // temporary contract level. A missing prerequisite stays a real gate.
    internal static void GrantFreeSkill(int job,byte grow,int level,bool discount,
        Dictionary<int,(int Level,int Slot)> skills)
    {
        if (!discount || level<100) return;
        int id=FreeSkill(job,grow);
        if (id==0 || SkillBranches.Get(job,id,grow) is not {UsesTp:false,RequiredLevel:85} def)
            return;
        int cap=SkillCatalog.Cap(def,Math.Min(level,100));
        bool known=skills.TryGetValue(id,out var old);
        if (cap<1 || old.Level>=cap || !known && skills.Count>=byte.MaxValue) return;
        for(int rank=1;rank<=cap;rank++)
            if(SkillCatalog.Cost(def,rank)<=0 || Cost(true,job,id,def,rank)!=0) return;
        for (int k=0;k<def.Prereq.Length;k+=2)
            if (k+1>=def.Prereq.Length || skills.GetValueOrDefault(def.Prereq[k]).Level<def.Prereq[k+1])
                return;
        int slot=known ? old.Slot : SkillCatalog.FreeListSlot(skills.Values.Select(s=>s.Slot).ToHashSet());
        if (slot is >=0 and <255) skills[id]=(cap,slot);
    }


    // Reprice only when the recorded balance matches all paid ranks at full
    // price. A discounted, partial or unrecognized ledger cannot be credited twice.
    internal static long Reprice(CharRow row,bool duel=false)
    {
        long spent = CharStore.GetSpSpent(row,duel);
        if (spent == 0) return 0;
        byte grow = CharStore.GetGrowType(row);
        var floors = SkillBranches.Initial(grow,row.Level,row.Job).ToDictionary(s=>s[0],s=>s[1]);
        long full = 0, reduced = 0;
        foreach (var (id,skill) in CharStore.GetSkillsFor(row,duel))
        {
            if (ExpertJobs.IsSkill(id)) continue;
            var def = SkillBranches.Get(row.Job,id,grow);
            if (def == null || skill.Level > byte.MaxValue) return spent;
            if (def.UsesTp) continue;
            for (int rank = floors.GetValueOrDefault(id)+1; rank<=skill.Level; rank++)
            {
                full += SkillCatalog.Cost(def,rank);
                reduced += Cost(true,row.Job,id,def,rank);
            }
        }
        return full == spent ? reduced : spent;
    }

    // 全职业审计断言：63 个真分支各恰有一个全额折扣二觉主动，
    // Lv100 自动 Lv4、契约显示 Lv5；一觉阶段与 Lv85 前不自动给。
    internal static string SelfTest()
    {
        void Check(bool ok,string name)
        { if(!ok)throw new InvalidOperationException("awakening-selftest FAIL "+name); }
        int branches=0;
        for(int job=0;job<=15;job++)for(int branch=0;branch<=5;branch++)
        {
            foreach(int stage in new[]{2,3})
            {
                var auto=AutoRanks(job,(byte)((stage<<4)|branch),100);
                Check(auto.Count<=1,$"job{job}br{branch}stage{stage}count");
                if(auto.Count==1)
                {
                    Check(auto.Values.Single()==4,$"job{job}br{branch}rank");
                    Check(AutoRanks(job,(byte)((stage<<4)|branch),100,true)
                        .Values.Single()==5,$"job{job}br{branch}contract");
                    if(stage==2)branches++;
                }
            }
            Check(AutoRanks(job,(byte)(16|branch),100).Count==0,$"job{job}br{branch}stage1");
            Check(AutoRanks(job,(byte)(32|branch),84).Count==0,$"job{job}br{branch}lv84");
        }
        Check(branches==63,"branches="+branches);
        Check(AutoRanks(0,33,100).TryGetValue(245,out int sword)&&sword==4,"swordman245");
        Check(AutoRanks(0,34,100).ContainsKey(242)&&!AutoRanks(0,34,100).ContainsKey(245),"foreign");
        Check(AutoRanks(0,33,85)[245]==1,"lv85rank1");
        var skills=new Dictionary<int,(int Level,int Slot)>{{245,(2,7)}};
        CharStore.ApplyAutomaticAwakening(skills,0,33,100);
        Check(skills[245]==(4,7),"raise-preserve-slot");
        skills[245]=(5,7);
        CharStore.ApplyAutomaticAwakening(skills,0,33,100);
        Check(skills[245]==(5,7),"never-lower");
        var empty=new Dictionary<int,(int Level,int Slot)>();
        CharStore.ApplyAutomaticAwakening(empty,0,33,100);
        Check(empty[245].Level==4&&empty[245].Slot<14,"grant-missing");
        string state="{\"grow_type\":33,\"completed_quests\":[6413],"
            +"\"skills\":[[245,2,7]],\"sp_spent\":300,"
            +"\"duel_skills\":[[245,2,7]],\"duel_sp_spent\":300}";
        var row=new CharRow(1,"selftest",0,"awakening-selftest",100,0,state);
        Check(Enabled(row)&&Reprice(row)==0&&Reprice(row,true)==0,"reprice-both-pages");
        return $"awakening-selftest PASS branches={branches} swordman245=4 contract=5";
    }
}
