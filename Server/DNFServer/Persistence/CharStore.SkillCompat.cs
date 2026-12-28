#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FreshRoot;

public sealed partial class CharStore
{
    // 技能展示表：poemtry 把「达人契约 +5 学习等级」下沉到技能表构造，
    // 让觉醒免费技能等级同步抬升。S9A4 原本由 DisplaySkills 只抬升主动觉醒，
    // 这里保留 S9A4 的固定等级逻辑，只补 poemtry 需要的两张表。
    internal static Dictionary<int, (int Level, int Slot)> SkillsForDisplay(CharRow row, bool skillMaster, bool inactive = false)
    {
        int learningLevel = row.Level + (skillMaster ? 5 : 0);
        if (!inactive) return AwakeningFreeSkills.Apply(row, GetStoredSkills(row), learningLevel);
        var skills = GetInactiveSkillTree(row);
        return skillMaster ? AwakeningFreeSkills.Apply(row, skills, learningLevel) : skills;
    }

    public static IReadOnlyList<SkillTreeSnapshot> GetSkillTreeSnapshots(CharRow row, bool skillMaster)
    {
        if (row == null) return Array.Empty<SkillTreeSnapshot>();
        var activeSkills = SkillsForDisplay(row, skillMaster);
        int activeIndex = GetActiveSkillTree(row);
        var active = new SkillTreeSnapshot(activeIndex, (int)Math.Max(0, AvailableSp(row)), AvailableTp(row), SkillRows(activeSkills));
        if (!IsSkillTreeExpanded(row)) return new[] { active };
        var inactiveSkills = SkillsForDisplay(row, skillMaster, inactive: true);
        int inactiveSp = (int)Math.Max(0, TotalSpForLevel(row.Level) - GetInactiveSpSpent(row));
        int inactiveTp = TpForSkills(row, inactiveSkills);
        var inactive = new SkillTreeSnapshot(activeIndex ^ 1, inactiveSp, inactiveTp, SkillRows(inactiveSkills));
        return activeIndex == 0 ? new[] { active, inactive } : new[] { inactive, active };
    }

    public static List<(int Skill, int Level)>? GetInactiveSkillTreeClient(CharRow? row, bool skillMaster)
    {
        if (row == null || !IsSkillTreeExpanded(row)) return null;
        return SkillsForDisplay(row, skillMaster, inactive: true).OrderBy(kv => kv.Key).Select(kv => (kv.Key, kv.Value.Level)).ToList();
    }

    // 达人契约（27）到期后回收超出原上限的技能并返还 SP（poemtry PremiumContracts.cs）。
    public CharRow? ExpireSkillMaster(CharRow expected, long nowUnix)
    {
        if (expected == null) return null;
        if (!PremiumExpirations(expected.AccountId).TryGetValue(PremiumContracts.SkillMasterType, out long deadline)
            || deadline <= 0 || deadline > nowUnix) return expected;
        byte grow = GetGrowType(expected);
        var skills = GetSkills(expected);
        var floors = new Dictionary<int, int>();
        foreach (var row in SkillBranches.Initial(grow, expected.Level, expected.Job))
            if (row.Length >= 2) floors[row[0]] = row[1];
        foreach (var floor in AwakeningFreeSkills.Floors(expected))
            floors[floor.Key] = Math.Max(floors.GetValueOrDefault(floor.Key), floor.Value);
        bool questDiscount = GetCompletedQuests(expected).Contains(SkillQuestDiscounts.QuestId);
        long spRefund = 0;
        bool changed = false;
        var touched = new HashSet<int>();
        bool repeat;
        do
        {
            repeat = false;
            foreach (int id in skills.Keys.ToArray())
            {
                if (!skills.TryGetValue(id, out var old)) continue;
                var def = SkillBranches.Get(expected.Job, id, grow);
                if (def == null) continue;
                int free = floors.GetValueOrDefault(id);
                int cap = SkillCatalog.Cap(def, expected.Level);
                int keep = Math.Min(old.Level, Math.Max(free, cap));
                for (int i = 0; i + 1 < def.Prereq.Length; i += 2)
                {
                    int pid = def.Prereq[i], need = def.Prereq[i + 1];
                    if (touched.Contains(pid) && (!skills.TryGetValue(pid, out var pre) || pre.Level < need))
                    { keep = Math.Min(keep, free); break; }
                }
                if (keep >= old.Level) continue;
                if (!def.UsesTp)
                    for (int rank = keep + 1; rank <= old.Level; rank++)
                        spRefund += SkillQuestDiscounts.Cost(expected.Job, id, def, rank, questDiscount);
                if (keep <= 0) skills.Remove(id);
                else skills[id] = (keep, old.Slot);
                touched.Add(id);
                changed = true;
                repeat = true;
            }
        } while (repeat);
        if (!changed) return expected;
        long spSpent = Math.Max(0L, GetSpSpent(expected) - spRefund);
        return CommitCharacterState(expected, WithSkillsAndSpSpent(expected.StateJson, skills, spSpent));
    }
}
