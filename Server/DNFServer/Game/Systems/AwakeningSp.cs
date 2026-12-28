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
    internal static long Reprice(CharRow row)
    {
        long spent = CharStore.GetSpSpent(row);
        if (spent == 0) return 0;
        byte grow = CharStore.GetGrowType(row);
        var floors = SkillBranches.Initial(grow,row.Level,row.Job).ToDictionary(s=>s[0],s=>s[1]);
        long full = 0, reduced = 0;
        foreach (var (id,skill) in CharStore.GetSkills(row))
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
}
