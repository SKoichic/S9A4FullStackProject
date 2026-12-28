using System;
using System.Collections.Generic;

namespace FreshRoot;

// Keep the purchased/granted rank in storage. [fixed level skill] produces
// the current effective rank without making temporary contract levels permanent.
internal static partial class FixedSkillLevels
{
    internal const int BasicAttack = 174;

    internal static int Awakening(int job, byte grow)
    {
        int branch = grow & 15;
        return (grow >> 4) is >= 1 and <= 3 && job >= 0 && job < FirstAwakening.Length &&
            branch < FirstAwakening[job].Length ? FirstAwakening[job][branch] : 0;
    }

    internal static int Second(int job, byte grow) =>
        (grow & 15)==5 && (grow >> 4) is 2 or 3 && ModCareers.Available(job,5)
            ? job switch { 5=>437,14=>313,_=>0 } : 0;

    internal static int Rank(int skill, int learned, int awakening, int level, bool contract)
    {
        if (learned <= 0) return 0;
        level = Math.Clamp(level,1,100);
        if (skill == BasicAttack) return level;
        if (awakening == 0 || skill != awakening || level < 50) return learned;
        return 1 + (level + (contract ? 5 : 0) - 50)/5;
    }
}

public sealed partial class CharStore
{
    internal Dictionary<int,(int Level,int Slot)> DisplaySkills(CharRow row)
    {
        var skills = GetSkills(row);
        byte grow=GetGrowType(row);
        int awakening = FixedSkillLevels.Awakening(row.Job,grow);
        if (skills.TryGetValue(FixedSkillLevels.BasicAttack,out var basic))
            skills[FixedSkillLevels.BasicAttack] =
                (FixedSkillLevels.Rank(FixedSkillLevels.BasicAttack,basic.Level,awakening,row.Level,false),basic.Slot);
        int second = FixedSkillLevels.Second(row.Job,grow);
        if (awakening>0 && skills.ContainsKey(awakening) ||
            second>0 && row.Level>=85 && skills.ContainsKey(second))
        {
            bool contract = PremiumExpirations(row.AccountId).GetValueOrDefault((byte)27) >
                DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (awakening>0 && skills.TryGetValue(awakening,out var first))
                skills[awakening]=(FixedSkillLevels.Rank(awakening,first.Level,awakening,row.Level,contract),first.Slot);
            if (second>0 && row.Level>=85 && skills.TryGetValue(second,out var ultimate) && ultimate.Level>0)
                skills[second]=(1+(Math.Min(100,row.Level)+(contract?5:0)-85)/5,ultimate.Slot);
        }
        return skills;
    }
}
