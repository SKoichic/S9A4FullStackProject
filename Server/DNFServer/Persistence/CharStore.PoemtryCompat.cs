using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace FreshRoot;

// 适配 poemtry 新功能模块（智慧引导/大区共享奖励/无限疲劳活动开关/史诗操作/任务系列）的 CharStore 共同字段与辅助方法。
// 均为兼容层，不改变 S9A4 既有存档结构；无限疲劳/无限次数开关需由活动配置或 GM 开启，默认关闭时行为与原实现一致。
public sealed partial class CharStore
{
    public bool UnlimitedFatigue { get; internal set; }
    public void SetUnlimitedFatigue(bool enabled) => UnlimitedFatigue = enabled;
    public bool UnlimitedEntries { get; internal set; }

    // 统一疲劳扣减入口：无限疲劳活动开启时不扣减。
    internal int ApplyFatigueCost(int current, int amount) =>
        UnlimitedFatigue || amount <= 0 ? current : System.Math.Max(0, current - amount);

    // 时间引导石：永久 10312874 + 各活动 [期限] 变体（客户端入场条件按全部持有量合计，服务端必须一致）。
    private static readonly HashSet<long> WisdomStoneIds = new HashSet<long> {
        10312874,10314145,10314228,10315205,10315243,10315254,10315505,10315826,10315949,10317334,10318382,10318890,
        10319281,10319630,10320044,10320457,10320925,10320990,490014577,490014608,490014609,490014610,490014611,490014612,
        490014613,490014726,490014735,490014778,490016281,490016304,490016305,490016306,490016307,490016308,490016309,490016310,
        490016311,490016312,490016313,490016314,490016315,490016542,490016796,490016800,490016839,490017759,490018322,490018532,
        490018536,490018540,490018705,490018946,490018947,490018948,490018949,490018950,490018951,490018952,490018953,490018954,
        490018955,490018956,490019981,490020640,490020680,490020754,490021143,490021232,490021321,490021740,490021741,490021774,
        490022032,490022159,490022513,490022559,490022995,490023434,490023487,490023488,490023489,490023490,490023491,490023492,
        490023640,490023697,490023775,490024519,490024535,490024536,490024537,490024538,490024539,490024540,490024541,490024542,
        490024543,490024544,490024545,490025126,490025793,490705526,490705561,490705624,490705640,490705660,490706031,490706292,
        490706639,490706640,490707008,490708185,490709084,490709114,490709463,490709797,490710167,490710429
    };
    public static bool IsWisdomStone(long itemId) => WisdomStoneIds.Contains(itemId);

    // EpicLocked/EpicSpend 已由 poemtry CharStore.Epic.cs 原生提供。
    // 适配 poemtry CharStore.Gear.UpdateRegisteredGear：技能切换注册表指向原位变换后的新装备 ID。
    private static string UpdateRegisteredGear(CharRow row, string state, int slot, uint item)
    {
        var (skill, rows) = ProjectSkillSwitch(row);
        if (!rows.Any(x => x.List == 0 && x.Slot == slot)) return state;
        return WithSkillSwitch(state, skill, rows.Select(x => x.List == 0 && x.Slot == slot ? x with { Item = item } : x));
    }

    // 适配 poemtry 新版 RecordEpicHuntKill(…, fact, solo, objectQuest)：
    // 系列任务（quest-series.json / ClassQuestRules）走 QuestSeries 匹配；
    // 非系列 kill 回落 S9A4 既有实现；objectQuest（PVF 对象码计数）在 S9A4 无对应子系统，返回不变。
    internal (CharRow? Row, bool Changed) RecordEpicHuntKill(CharRow? expected, uint dungeonId, uint monsterCode,
        int difficulty, string fact, bool solo, uint objectQuest = 0)
    {
        if (expected == null) return (null, false);
        if (objectQuest == 0 && fact == "kill")
            return RecordEpicHuntKill(expected, dungeonId, monsterCode, difficulty, 0, false);
        if (objectQuest != 0) return (expected, false);
        var accepted = GetAcceptedQuests(expected);
        if (accepted.Contains(8736u) && fact is "raid" or "trial")
            accepted = accepted.Union(EpicQuests.RequiredSubs(8736)).ToList();
        var completed = GetCompletedQuests(expected).ToHashSet();
        JsonObject? root = null;
        JsonObject? huntsObj = null;
        bool changed = false;
        foreach (uint qid in accepted)
        {
            if (completed.Contains(qid)) continue;
            var def = EpicQuests.GetHunt(qid);
            if (def == null || !QuestCatalog.CharacterEligible(expected, qid)) continue;
            var rule = QuestSeries.Catalog.GetValueOrDefault(qid);
            if (rule == null || rule.Targets.Length == 0) continue;
            if (rule.Mode != fact && !(rule.Mode=="repeat" && fact=="clear")) continue;
            if (fact=="raid" && qid is 8743 or 8744 && !solo) continue;
            int[] counts = EpicQuests.GetHuntCounts(expected, qid);
            bool questChanged = false;
            for (int i = 0; i < def.Targets.Length && i < counts.Length && i < rule.Targets.Length; i++)
            {
                if (counts[i] >= def.Targets[i].Count) continue;
                if (QuestSeries.Match(rule, i, dungeonId, monsterCode, difficulty, 0))
                {
                    counts[i]++;
                    questChanged = true;
                }
            }
            if (questChanged)
            {
                root ??= JsonNode.Parse(expected.StateJson)!.AsObject();
                if (huntsObj == null)
                {
                    huntsObj = root["epic_hunt_counts"] as JsonObject;
                    if (huntsObj == null) root["epic_hunt_counts"] = huntsObj = new JsonObject();
                }
                huntsObj[qid.ToString()] = new JsonArray(counts.Select(c => (JsonNode)c).ToArray());
                changed = true;
            }
        }
        if (!changed || root == null) return (expected, false);
        return (CommitCharacterState(expected, root.ToJsonString()), true);
    }
}
