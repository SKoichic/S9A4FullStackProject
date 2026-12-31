#nullable enable
using System;

namespace FreshRoot;

// 旧版 DungeonCounts（CharStore.DungeonCounts.cs）的 StateJson 字段 → s9_character_counters 映射表。
// counter_key 沿用状态字段名；period_key 为对应周期的 China 06:00 日期键：
//   日计数   → 当日键（CharStore.DungeonCountsDay）
//   周计数   → 周四重置键（CharStore.DungeonCountsWeek）
//   prey 周  → 周六重置键（CharStore.PreyWeek）
// 读回（BuildMySqlLegacyState）与提交点直写（CommitB6Direct）共用这张表。
internal sealed partial class StorageRuntime
{
	internal static readonly string[] DungeonDailyCounters =
	{
		"oculus_daily", "oculus_abyss_reward_daily", "fiend_daily", "ozma_daily", "prey_daily",
		"exile_daily", "blackcrow_daily", "blackcrow_final_daily", "blackcrow_daily_522",
		"blackcrow_daily_523", "blackcrow_daily_524", "blackcrow_daily_525", "sirocco_raid_daily",
		"cosmofiend_daily"
	};

	internal static readonly string[] DungeonWeeklyCounters =
	{
		"oculus_weekly", "oculus_reward_weekly", "fiend_weekly", "exile_weekly",
		"exile_boss_reward_weekly", "exile_card_weekly", "blackcrow_weekly", "blackcrow_reward_weekly"
	};

	internal static readonly string[] DungeonPreyWeekCounters =
	{
		"prey_weekly", "ozma_weekly", "sirocco_raid_weekly", "cosmofiend_weekly"
	};

	internal static string? DungeonCounterPeriodKey(string counterKey, DateTimeOffset now)
	{
		if (Array.IndexOf(DungeonDailyCounters, counterKey) >= 0) return CharStore.DungeonCountsDay(now);
		if (Array.IndexOf(DungeonWeeklyCounters, counterKey) >= 0) return CharStore.DungeonCountsWeek(now);
		if (Array.IndexOf(DungeonPreyWeekCounters, counterKey) >= 0) return CharStore.PreyWeek(now);
		return null;
	}
}
