#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

// 调用者在独占锁内校验账号、角色唯一性和文件版本。本类不打开文件、不读取账号数据。
internal static class OfflineSaveRole
{
    internal sealed class Error(string message) : Exception(message) { }
    internal sealed record Field(string Key, string Label, long Value, long Min, long Max, bool Editable, string Hint);
    internal sealed record View(int Id, string Name, int Job, int Level, Field[] Fields);

    internal static View Read(JsonObject row) => Read(row, DateTimeOffset.UtcNow);
    internal static View Read(JsonObject row, DateTimeOffset now) =>
        Describe(row, ParseState(Text(row, "StateJson")), ServiceDay(now));

    internal static View Apply(JsonObject row, IReadOnlyDictionary<string, long> changes) =>
        Apply(row, changes, static () => DateTimeOffset.UtcNow);

    // 显式时间源供隔离边界用例使用。保存时按本次输入重新投影，禁止沿用页面上的限额。
    internal static View Apply(JsonObject row, IReadOnlyDictionary<string, long> changes,
        Func<DateTimeOffset> clock)
    {
        if (changes is null || changes.Count is < 1 or > 4)
            throw new Error("请只提交要修改的角色字段。");

        string day = ServiceDay(clock());
        var state = ParseState(Text(row, "StateJson"));
        var before = Describe(row, state, day);
        var requested = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (key, target) in changes)
        {
            var field = before.Fields.FirstOrDefault(f => f.Key == key)
                ?? throw new Error("包含未开放的角色字段。");
            if (!field.Editable) throw new Error($"{field.Label}暂不可改。{field.Hint}");
            if (target < field.Min || target > field.Max)
                throw new Error($"{field.Label}应在 {field.Min} 到 {field.Max} 之间。");
            if (!requested.TryAdd(field.Key, target)) throw new Error("同一字段不能重复提交。");
        }

        // StateJson 是独立解析的工作副本。只覆盖白名单数值，不重建技能、任务或物品。
        bool changed = false;
        foreach (var field in before.Fields)
        {
            if (!requested.TryGetValue(field.Key, out long target) || field.Value == target) continue;
            switch (field.Key)
            {
                case "gold": state["gold"] = (int)target; break;
                case "exp": state["exp"] = target; break;
                case "fatigue": state["fatigue"] = (int)target; break;
                case "sp":
                    long total = Number(state, "sp_spent") + target;
                    state["gm_sp"] = checked((int)(total - BaseSp(before.Level)));
                    break;
                default: throw new Error("包含未开放的角色字段。");
            }
            changed = true;
        }
        if (!changed) throw new Error("角色数值没有变化。");

        string next = state.ToJsonString();
        var after = Describe(row, ParseState(next), day);
        foreach (var field in before.Fields)
        {
            long expected = requested.GetValueOrDefault(field.Key, field.Value);
            if (after.Fields.Single(f => f.Key == field.Key).Value != expected)
                throw new Error("角色数值复核不一致，请重新读取。");
        }
        if (requested.ContainsKey("fatigue") && day != ServiceDay(clock()))
            throw new Error("已跨过早 6 点，请重新读取疲劳。");
        row["StateJson"] = next;
        return after;
    }

    private static JsonObject ParseState(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject state) throw new Error("角色状态必须是对象。");
            _ = state.Count; // 触发顶层键索引建立，重复键不得覆盖。
            return state;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new Error("角色状态格式错误或字段重复，无法编辑。");
        }
    }

    private static string Text(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
        ? text : throw new Error("角色资料缺失或格式不正确。");

    private static long Number(JsonObject obj, string key)
    {
        if (obj[key] is JsonValue v)
        {
            if (v.TryGetValue<long>(out var wide)) return wide;
            if (v.TryGetValue<int>(out var number)) return number;
        }
        throw new Error("角色数值缺失或不是有效整数。");
    }

    private static long Optional(JsonObject obj, string key, long fallback) =>
        obj.ContainsKey(key) ? Number(obj, key) : fallback;

    private static View Describe(JsonObject row, JsonObject state, string day)
    {
        long id = Number(row, "Id"), job = Number(row, "Job"), level = Number(row, "Level");
        if (id is < 1 or > 65535 || job is < 0 or > 15 || level is < 1 or > 100 ||
            Number(state, "job") != job || Number(state, "level") != level)
            throw new Error("角色编号、职业或等级无效，或角色列表与状态记录不一致。");

        int lv = (int)level;
        long gold = Number(state, "gold");
        if (gold is < 0 or > int.MaxValue) throw new Error("角色金币记录超出有效范围。");
        int cap = NativeWalletLimit(lv);
        var wallet = gold > cap
            ? Locked("gold", "角色金币", gold, $"原余额已超过本级上限 {cap}，保留原值，请在游戏内处理。")
            : new Field("gold", "角色金币", gold, 0, cap, true, "只改随身金币，账号金库和点券不变。");

        long exp = Number(state, "exp");
        if (exp < 0) throw new Error("累计经验记录无效。");
        long floor = lv == 1 ? 0 : ExpThresholds[lv - 2];
        var experience = lv == 100
            ? Locked("exp", "累计经验", Math.Max(exp, floor), "已满级，角色和冒险团经验保持不变。")
            : exp < floor || exp >= ExpThresholds[lv - 1]
                ? Locked("exp", "累计经验", Math.Max(exp, floor), "经验与当前等级区间不符，请先在游戏内核对。")
                : exp == ExpThresholds[lv - 1] - 1
                    ? Locked("exp", "累计经验", exp, "已达本级经验上限，无法继续增加。")
                    // 冒险团按所有角色的累计经验重算。下调即使不降角色等级，也可能降低团等级。
                    : new Field("exp", "累计经验", exp, exp, ExpThresholds[lv - 1] - 1, true,
                        "只可在本级内增加。经验会计入冒险团，可能提高冒险团等级和积分。");
        return new View((int)id, Text(row, "Name"), (int)job, lv,
            [wallet, experience, SkillPoints(state, lv, lv < 100 && exp >= ExpThresholds[lv - 1]), Fatigue(state, day)]);
    }

    private static Field Locked(string key, string label, long value, string hint) =>
        new(key, label, value, value, value, false, hint);

    // CharStore.GmPanelRole.PanelProfileWrite("sp")。绝对值反推加成，已用点数不参与退款。
    private static Field SkillPoints(JsonObject state, int level, bool pendingLevel)
    {
        long spent = Number(state, "sp_spent");
        long bonus = Optional(state, "gm_sp", 0);
        if (spent < 0 || bonus is < int.MinValue or > int.MaxValue)
            throw new Error("角色技能点记录无效。");
        long total = Math.Clamp(BaseSp(level) + bonus, 0L, 65535L);
        long free = Math.Max(0L, total - spent);
        const string label = "可用 SP";
        // 选角会按累计经验补级。此时用旧等级反推 gm_sp，补级后可用值就会偏离预览。
        if (pendingLevel)
            return Locked("sp", label, free, "经验已达到下一级，请先进入游戏完成升级，退出后再修改 SP。");
        if (spent > total || spent > 50000 || bonus > 50000 || state["skills"] is not JsonArray)
            return Locked("sp", label, free, "技能记录需在游戏内核对，已用点数保持不变。");

        // 已用值属于各自的技能页。离线不重算契约、转职或觉醒带来的退款。
        bool dual = state.ContainsKey("skill_style_other") || state.ContainsKey("skill_style");
        if (state["skill_style_other"] is JsonObject other &&
            other["sp_spent"] is JsonValue paid && paid.TryGetValue<long>(out var otherSpent) && otherSpent > total)
            return Locked("sp", label, free, "备用技能页已用 SP 超过当前总额，请先在游戏内核对两套技能。");

        // 上限约束本次写入的总额。升级只增加基础 SP，先前合法的 gm_sp 会原样保留。
        // 不截断现值。两页均已退清且结构可核对时，才允许主动收回正加成，最低为本级基础。
        long baseline = BaseSp(level);
        bool canReduceBoth = dual && spent == 0 && bonus > 0 && BothStylesClear(state, level);
        if (dual && !canReduceBoth && total >= 50000)
            return Locked("sp", label, free, "双方案总额已达上限。请在游戏内分别核对两页并退清已用 SP，退出后再读取。");
        if (total > 50000 && !ValidSkillRows(state["skills"]))
            return Locked("sp", label, free, "原总额超出可写范围，请先在游戏内核对技能记录。");
        long min = !dual ? 0 : canReduceBoth ? baseline : free;
        long max = 50000 - spent;
        string hint = total > 50000 ? "原总额超过 50000。留空保留原值，填写后只可调回允许范围。" : "";
        if (canReduceBoth)
            hint += $"两页均未消费 SP，可填 {baseline} 恢复本级基础额度。";
        else if (dual)
            hint += "双方案共用额度，只可增加。";
        return new("sp", label, free, min, max, min < max || (min == max && free != min),
            $"当前方案已用 {spent} 点。" + hint + "选角时的技能返还仍由游戏结算。");
    }

    private static bool BothStylesClear(JsonObject state, int level) =>
        state["skill_style"] is JsonValue page && page.TryGetValue<int>(out var index) && index is 0 or 1 &&
        state["skill_style_other"] is JsonObject other &&
        other["sp_spent"] is JsonValue used && used.TryGetValue<long>(out var spent) && spent == 0 &&
        other["level"] is JsonValue lv && lv.TryGetValue<int>(out var prior) && prior >= 1 && prior <= level &&
        other["job"] is JsonValue job && job.TryGetValue<int>(out var id) && id == Number(state, "job") &&
        other["grow"] is JsonValue g && g.TryGetValue<byte>(out var grow) &&
        state["grow_type"] is JsonValue active && active.TryGetValue<byte>(out var current) && current == grow &&
        ValidSkillRows(state["skills"]) && ValidSkillRows(other["skills"]);

    // 按 CharStore.StoredSkills 的三列格式。异常行或重复编号不能证明该页可以安全降额。
    private static bool ValidSkillRows(JsonNode? node)
    {
        if (node is not JsonArray rows || rows.Count > byte.MaxValue) return false;
        var ids = new HashSet<int>();
        foreach (var entry in rows)
        {
            if (entry is not JsonArray { Count: 3 } values ||
                values[0] is not JsonValue key || !key.TryGetValue<int>(out var id) || id <= 0 || !ids.Add(id) ||
                values[1] is not JsonValue value || !value.TryGetValue<int>(out var rank) || rank < 0 ||
                values[2] is not JsonValue place || !place.TryGetValue<int>(out var slot) || slot < 0)
                return false;
        }
        return true;
    }

    internal static string ServiceDay(DateTimeOffset now) => now.ToOffset(TimeSpan.FromHours(8))
        .AddHours(-6).ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    private static Field Fatigue(JsonObject state, string day)
    {
        long left = Number(state, "fatigue"), limit = Optional(state, "fatigue_limit", 156);
        const string label = "剩余疲劳";
        if (limit is < 0 or > 65535 || left < 0 || left > limit)
            return Locked("fatigue", label, left, "疲劳或上限记录异常，请在游戏内核对。");
        if (state["fatigue_day"] is not JsonValue stamp || !stamp.TryGetValue<string>(out var date) || date != day)
            return Locked("fatigue", label, left, "显示存档原值。请在当日选角完成刷新并退出后再修改。");
        if (state["quest_daily_day"] != null && (state["quest_daily_day"] is not JsonValue quests ||
            !quests.TryGetValue<string>(out var questDay) || questDay != day))
            return Locked("fatigue", label, left, "任务与疲劳的刷新日期不一致，请先在游戏内刷新。");

        // 仅有已结算的入场编号不代表仍有未退还的疲劳。缺少日期的扣费记录不猜作已过期。
        bool Pending(string prefix) =>
            (state[prefix + "fatigue"] != null || state[prefix + "prepaid"] != null) &&
            !Expired(state[prefix + "day"], day);
        if ((state["special_entry_kind"] != null && !Expired(state["special_entry_day"], day)) ||
            Pending("special_entry_") || Pending("exile_entry_") ||
            Pending("blackcrow_daily_entry_") || Pending("blackcrow_entry_") ||
            (state["ekern_entry"] != null && !Expired(state["ekern_day"], day)) ||
            ((state["sirocochallenge_open"] != null || state["sirocochallenge_cleared"] is JsonArray { Count: > 0 }) &&
             !Expired(state["sirocochallenge_day"], day)))
            return Locked("fatigue", label, left, "有副本入场或结算记录，请先在游戏内处理。");
        return new("fatigue", label, left, left, limit, left < limit,
            left == limit ? "当日疲劳已满。" : "只恢复当日疲劳，不调整上限、权益或刷新日期。");
    }

    private static bool Expired(JsonNode? node, string today) =>
        node is JsonValue value && value.TryGetValue<string>(out var stamp) &&
        DateOnly.TryParseExact(stamp, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
        string.CompareOrdinal(stamp, today) < 0;

    // 下列数值来自同版维护源码。详见本次留存的 AccountGoldTransferCN.cs 和 CharStore.cs。
    // etc/goldlimitbylevel.etc [gold limit from level]
    private static readonly int[] LowLevelWalletUnits=
        [0,10,20,30,50,70,100,120,150,180,220,270,310,380,440,510,600,690,780,890];
    private static int NativeWalletLimit(int level) => level switch
    {
        <0 => 0, <20 => LowLevelWalletUnits[level]*10_000,
        <25 => 30_000_000, <30 => 60_000_000, <35 => 100_000_000,
        <40 => 150_000_000, <45 => 200_000_000, <47 => 250_000_000,
        <55 => 300_000_000, <60 => 350_000_000, _=>400_000_000
    };

    private static long BaseSp(int level) => SpAwards.Take(level).Sum();

    private static readonly long[] ExpThresholds = new long[100]
    {
        1000L, 2035L, 3315L, 5260L, 8500L, 13875L, 22435L, 35440L, 54360L, 80875L,
        116875L, 164460L, 225940L, 303835L, 400875L, 520000L, 720648L, 952342L, 1218958L, 1524600L,
        1873600L, 2270518L, 2720142L, 3227488L, 3797800L, 4436550L, 5140590L, 5928910L, 6807990L, 7784550L,
        8865550L, 10058190L, 11369910L, 12808390L, 14381550L, 16097550L, 18104758L, 20283837L, 22644333L, 25196050L,
        27949050L, 30913653L, 34100437L, 37520238L, 41184150L, 46014775L, 51174583L, 56678202L, 62540578L, 68776975L,
        75402975L, 82434478L, 89887702L, 97779183L, 108015343L, 118830718L, 130246758L, 142285303L, 154968583L, 168319218L,
        182360218L, 197114983L, 212607303L, 228359324L, 244631516L, 261440391L, 278802719L, 296735528L, 315256104L, 335553482L,
        356459482L, 377991744L, 400168160L, 423006874L, 446526282L, 470745032L, 495682024L, 521356410L, 547457770L, 574575915L,
        602736915L, 631967170L, 662293410L, 693742695L, 821159015L, 1026701515L, 1236191595L, 1449722135L, 1732686583L, 2021310320L,
        2315706532L, 2615990668L, 2922280486L, 3320457250L, 3719032191L, 4118005308L, 4517376603L, 4917146074L, 5317313722L, 5717879547L
    };

    private static readonly long[] SpAwards = new long[100]
    {
        0L, 30L, 30L, 30L, 30L, 30L, 30L, 30L, 30L, 30L,
        60L, 60L, 60L, 60L, 60L, 60L, 60L, 60L, 60L, 60L,
        90L, 90L, 90L, 90L, 90L, 90L, 90L, 90L, 90L, 90L,
        120L, 120L, 120L, 120L, 120L, 120L, 120L, 120L, 120L, 120L,
        120L, 120L, 120L, 120L, 120L, 120L, 120L, 120L, 120L, 120L,
        150L, 150L, 150L, 150L, 150L, 150L, 150L, 150L, 150L, 150L,
        180L, 180L, 180L, 180L, 180L, 180L, 180L, 180L, 180L, 180L,
        210L, 210L, 210L, 210L, 210L, 210L, 210L, 210L, 210L, 210L,
        240L, 240L, 240L, 240L, 240L, 240L, 240L, 240L, 240L, 240L,
        270L, 270L, 270L, 270L, 270L, 270L, 270L, 270L, 270L, 270L
    };
}
