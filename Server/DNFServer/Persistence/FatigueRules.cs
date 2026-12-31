using System;
using System.Globalization;
using System.Text.Json.Nodes;

namespace FreshRoot;

// 疲劳与游戏日纯规则（原 CharStore.DailyFatigue.cs 拆分而来）。
// 存储已由 MySQL B6 承担：选角 EnsureFatigueAsync 跨日补满，提交点 CommitB6Direct 直写
// s9_character_fatigue；这里只保留不落库的状态归一化/日期键计算，供既有调用方使用。
public static class FatigueRules
{
    // China time 06:00, independent of the server machine's timezone.
    public static string FatigueDay(DateTimeOffset now)
        => now.ToOffset(TimeSpan.FromHours(8)).AddHours(-6).ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    public static string NormalizeFatigueState(string state, DateTimeOffset now)
    {
        string today = FatigueDay(now);
        // Reuse only a no-change check for this exact snapshot and service day.
        // A changed or failed reset must go through the original commit path.
        if (CharStore.StateViews.TryGetValue(state, out var view) && view.CheckedDay == today) return state;
        var json = JsonNode.Parse(state)!.AsObject();
        string previous = json["fatigue_day"]?.GetValue<string>();
        if (previous != null && string.CompareOrdinal(previous, today) >= 0)
        {
            if (json["quest_daily_day"] != null && CharStore.ResetDailyQuests(json, today)) return json.ToJsonString();
            if (view != null) view.CheckedDay = today;
            return state;
        }
        CharStore.ResetDailyQuests(json, today);
        int limit = Math.Clamp(json["fatigue_limit"]?.GetValue<int>() ?? 156, 0, 65535);
        if (previous != null) { CharStore.ResetDiamond(json, limit); CharStore.ResetRoom(json, limit); }
        // Legacy states without a reset date keep their saved balance on migration.
        // Only a known older date authorizes a daily refill.
        if (previous != null || json["fatigue"] == null) json["fatigue"] = limit;
        json["fatigue_day"] = today;
        return json.ToJsonString();
    }
}
