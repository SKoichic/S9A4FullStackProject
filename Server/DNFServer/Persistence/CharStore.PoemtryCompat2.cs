using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace FreshRoot;

// 兼容层：poemtry 新功能模块调用的 CharStore 扩展入口。
// 只复用 S9A4 既有原语（背包/存档/疲劳/引导），不改变既有存档结构。
public sealed partial class CharStore
{
    // 点券写入的期望值校验版本（poemtry SetCera(account, charId, value, expected)）。
    public CharRow? SetCera(string account, int charId, int cera, int expected)
    {
        var row = FindCharacter(charId);
        if (row == null || row.AccountId != account || GetCera(row) != expected) return null;
        return SetCera(account, charId, cera);
    }

    internal CharRow? SaveBattlePassCapsule(CharRow expected, BattlePassState state, int slot)
        => SaveBattlePass(expected, state, Array.Empty<(int Item, int Count)>(), out _, slot, 0, true);

    private static Dictionary<int, (int Level, int Slot)> GetStoredSkills(CharRow row) =>
        StoredSkills(ReadState(row.StateJson).RootElement);

    // 技能可学习等级：拥有有效达人契约（type 27）时角色等级 +5，与 C29 学习校验一致。
    public int SkillLearningLevel(CharRow row, long nowUnix)
    {
        if (row == null) return 0;
        return row.Level + (PremiumExpirations(row.AccountId).TryGetValue(PremiumContracts.SkillMasterType, out long deadline) && deadline > nowUnix ? 5 : 0);
    }

    // 任务折扣已生效的二觉主动技能由服务器自动补足到当前可学习最高等级（含达人契约 +5）。
    public CharRow? RestoreAutomaticAwakening(CharRow expected, long nowUnix)
    {
        if (expected == null) return null;
        int learningLevel = SkillLearningLevel(expected, nowUnix);
        if (!AwakeningFreeSkills.Floors(expected, learningLevel).Any()) return expected;
        var stored = GetStoredSkills(expected);
        var skills = AwakeningFreeSkills.Apply(expected, new Dictionary<int, (int Level, int Slot)>(stored), learningLevel);
        if (skills.All(kv => stored.TryGetValue(kv.Key, out var old) && old.Level >= kv.Value.Level)) return expected;
        return CommitCharacterState(expected, WithSkillsAndSpSpent(expected.StateJson, skills, GetSpSpent(expected)));
    }

    // 账号仓库（共享）存入/取出单步提交（poemtry FinishCargoMove）；计划与提交均沿用 S9A4 既有实现。
    private (CharRow Row, int Slot) FinishCargoMove(CharRow expected, JsonObject snapshot, CharRow virtualRow,
        bool deposit, int source, int target, uint count, long item, int capacity)
    {
        var plan = PlanPersonalCargo(virtualRow, deposit, source, target, count, item, capacity);
        if (plan.State is null) return (null, 0);
        return FinishAccountCargoPlan(expected, snapshot, plan);
    }

    // 智慧引导入场：按 S9A4 PlanGuideCost 计费（期限石/通行证/凝视之光），再扣疲劳与药剂。
    internal CharRow? ChargeGuide(CharRow row, uint dungeon, bool jewels, bool solo, long nowUnix,
        out int effect, out bool boosted, out bool prionBoosted)
    {
        effect = 0; boosted = false; prionBoosted = false;
        if (row == null || dungeon is not (100000151 or 100002511 or 100002512)) return null;
        var state = GetSeason(row.AccountId);
        var now = DateTimeOffset.FromUnixTimeSeconds(nowUnix);
        int ring = state.ActiveRing(row.Id);
        if (jewels)
            effect = ring switch
            {
                14 when solo && dungeon == 100000151 => 14,
                18 when dungeon == 100002511 => 18,
                21 when solo && dungeon == 100002511 => 21,
                31 when solo && dungeon == 100002512 => 31,
                _ => 0
            };
        string planned = PlanGuideCost(row, dungeon, privilege: false, activities: null, ringStone: effect == 18);
        if (planned == null) return null;
        if (effect != 0) state.RingUses--;
        int fatigue = GetFatigue(row);
        if (fatigue < DungeonFatigue.Minimum(dungeon)) return null;
        string json = ChargeFatigueInState(planned, DungeonFatigue.Cost(dungeon), now).State;
        bool prionUsed = false, wisdomUsed = false;
        if (dungeon == 100002511 && solo)
        {
            var prionRoot = JsonNode.Parse(json)!.AsObject();
            if (ConsumePrionPotionEntry(prionRoot, nowUnix, out _, out _))
            {
                json = prionRoot.ToJsonString();
                prionUsed = true;
            }
        }
        if (dungeon == 100000151 && solo)
        {
            json = ApplyWisdomPotion(row, json, nowUnix, out bool consume);
            wisdomUsed = consume;
        }
        var saved = effect != 0 || dungeon == 100002512
            ? CommitSeasonState(row, state, row with { StateJson = json }, 0)
            : CommitCharacterState(row, json);
        boosted = wisdomUsed && saved != null;
        prionBoosted = prionUsed && saved != null;
        return saved;
    }

    // 好友/黑名单备注（C120 类）（poemtry BlockMemo）：写入 menu_contacts.Blocked[i].Group/Note。
    internal CharRow? BlockMemo(CharRow row, byte[] body)
    {
        int at = 0;
        if (!NativeSocialText.Read(body, ref at, 16, out string group) || string.IsNullOrWhiteSpace(group) ||
            !NativeSocialText.Read(body, ref at, 40, out string note) || at != body.Length || note.Contains('%')) return null;
        var contacts = Contacts(row);
        var matches = contacts.Blocked.Where(c => FindCharacter(c.Id) is {} p && GetAdventureGroup(p.AccountId) == group).ToArray();
        if (matches.Length != 1) return null;
        var target = matches[0];
        var root = JsonNode.Parse(row.StateJson)!;
        var block = root["menu_contacts"]!["Blocked"]![Array.IndexOf(contacts.Blocked, target)]!;
        block["Group"] = group;
        block["Note"] = note;
        return CommitCharacterState(row, root.ToJsonString());
    }

    // 永恒大陆喇叭消耗（poemtry SpendExpeditionHorn）。
    internal CharRow? SpendExpeditionHorn(CharRow row, int slot)
    {
        if (!AllowedBagPosition(row, AeternaCN.Horn, slot)) return null;
        var node = PrepareBagRemoval(row, [(0u, slot, AeternaCN.Horn, 1L)], out var bag);
        if (node == null || WriteReceivedItems(row, node.ToJsonString(), bag) is not {} state) return null;
        return CommitCharacterState(row, state);
    }

    // 永恒大陆补给消耗（poemtry PaySupply）。
    internal CharRow? PaySupply(CharRow row, int slot, long item)
    {
        if (!ExpeditionCurrent(row) || !AllowedBagPosition(row, item, slot)) return null;
        var root = PrepareBagRemoval(row, [(0u, slot, item, 1L)], out var bag);
        if (root == null || WriteReceivedItems(row, root.ToJsonString(), bag) is not {} state) return null;
        return CommitCharacterState(row, state);
    }

    // 土罐的袖珍罐窗口（C1956，poemtry OpenJarWindow）：一次开 1/10 个，按权重表产出。
    internal CharRow? OpenJarWindow(CharRow row, ushort slot, int count, out byte[] reply)
    {
        reply = new byte[176];
        if (count is not (1 or 10) || !AllowedBagPosition(row, DanjinJarCatalog.Jar, slot)) return null;
        var root = PrepareBagRemoval(row, [(0u, slot, DanjinJarCatalog.Jar, count)], out var bag);
        if (root == null) return null;
        reply[0] = 1;
        reply[1] = (byte)(count == 1 ? 0 : 1);
        for (int i = 0; i < count; i++)
        {
            var prize = DanjinJarCatalog.Roll(Random.Shared);
            if (!PlaceInBag(row, bag, prize.Item, checked((int)prize.Count), out _)) return null;
            int at = 6 + 17 * i;
            reply[at] = prize.Grade switch { "ss" => 4, "s" => 3, "a" => 2, _ => 1 };
            BitConverter.GetBytes(checked((uint)prize.Item)).CopyTo(reply, at + 5);
            BitConverter.GetBytes(checked((uint)prize.Count)).CopyTo(reply, at + 13);
        }
        var state = WriteReceivedItems(row, root.ToJsonString(), bag);
        return state == null ? null : CommitCharacterState(row, state);
    }

    // PVF [stack in account inventory] 1 的道具属于账号材料（op13 list=44）。
    private static readonly ConcurrentDictionary<long, bool> PvfAccountMaterialFlags = new();
    public static bool IsPvfAccountMaterial(long itemId)
    {
        if (itemId <= 0 || itemId > uint.MaxValue || !PvfResources.Available) return false;
        return PvfAccountMaterialFlags.GetOrAdd(itemId, static id =>
        {
            const string tag = "[stack in account inventory]";
            if (!PvfResources.TryReadByListId("list/stackable.lst", (uint)id, out _, out string script)) return false;
            int at = script.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return false;
            int p = at + tag.Length;
            while (p < script.Length && char.IsWhiteSpace(script[p])) p++;
            return p < script.Length && script[p] == '1' && (p + 1 >= script.Length || !char.IsDigit(script[p + 1]));
        });
    }

    // poemtry 新版 RecordEpicHuntKill 的 4 参调用形态：
    //   (row, dungeon, code, difficulty) 普通击杀（Trials 试炼敌人）
    //   (row, dungeon, code, objectQuest) PVF hunt kind 3 的对象计数（StoryQuestObjects）
    internal (CharRow? Row, bool Changed) RecordEpicHuntKill(CharRow? expected, uint dungeonId, uint monsterCode, int difficulty)
        => RecordEpicHuntKill(expected, dungeonId, monsterCode, difficulty, 0, false);

    internal (CharRow? Row, bool Changed) RecordEpicHuntKill(CharRow? expected, uint dungeonId, uint monsterCode, uint objectQuest)
        => RecordEpicHuntKill(expected, dungeonId, monsterCode, 0, 3, false, objectQuest);
}
