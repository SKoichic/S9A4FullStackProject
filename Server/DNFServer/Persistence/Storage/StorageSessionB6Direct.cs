#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace FreshRoot;

// B6 直写：会话视图每次提交（CommitCharacterState）时，把 B6 拥有的字段在该
// 提交返回前同步写入 MySQL：疲劳 → s9_character_fatigue，决斗履历 →
// s9_character_duel_records，DungeonCounts 计数字段 → s9_character_counters
// （映射表见 StorageSessionCounters.cs），旧状态奖励回执 dungeon_reward_receipts
// 新增键 → s9_character_reward_receipts（选角回播，见 LoadLegacyRewardReceiptKeysAsync）。
// MySQL 在协议应答前即为新值，不再依赖退出回彻兜底（回彻仍保留为校验/补漏）。
// 账号指引标志（op143 scope=1）由协议处理器直接调用 SetAccountTutorialFlagAsync 提交。
internal sealed partial class StorageRuntime
{
	public void CommitB6Direct(string account, int characterId, string beforeStateJson, string afterStateJson)
	{
		if (string.IsNullOrEmpty(account) || characterId <= 0) return;
		JsonObject? before = TryParseStateJson(beforeStateJson);
		JsonObject? after = TryParseStateJson(afterStateJson);
		if (after == null) return;
		int? fatigue = Changed(before, after, "fatigue") ? ReadOptionalInt(after, "fatigue") : null;
		(int Grade, int WinPoint, int Wins, int Losses)? duel = null;
		if (Changed(before, after, "duel_grade") || Changed(before, after, "duel_win_point")
			|| Changed(before, after, "duel_wins") || Changed(before, after, "duel_losses"))
		{
			int? grade = ReadOptionalInt(after, "duel_grade");
			int? point = ReadOptionalInt(after, "duel_win_point");
			int? wins = ReadOptionalInt(after, "duel_wins");
			int? losses = ReadOptionalInt(after, "duel_losses");
			if (grade != null && point != null && wins != null && losses != null)
				duel = (grade.Value, point.Value, wins.Value, losses.Value);
		}
		var counters = DiffDungeonCounters(before, after, DateTimeOffset.UtcNow);
		var receipts = DiffLegacyRewardReceipts(before, after);
		if (fatigue == null && duel == null && counters.Count == 0 && receipts.Count == 0) return;
		try
		{
			CommitB6DirectAsync(account, characterId, fatigue, duel, counters, receipts).GetAwaiter().GetResult();
		}
		catch (Exception ex)
		{
			// 直写失败不阻断玩法提交：写穿泵与退出回彻仍会按最终视图补齐。
			LogSessionWriteFailure("b6-direct", account, characterId, ex);
		}
	}

	private async Task CommitB6DirectAsync(string account, int characterId,
		int? fatigue, (int Grade, int WinPoint, int Wins, int Losses)? duel,
		List<(string CounterKey, string PeriodKey, int Used)> counters,
		List<(string ReceiptKey, string PayloadJson)> receipts)
	{
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(CancellationToken.None).ConfigureAwait(false);
		await MySqlB2Repository.LockAccountRowAsync(uow, account, CancellationToken.None).ConfigureAwait(false);
		await MySqlB2Repository.LockCharacterRowAsync(uow, characterId, CancellationToken.None).ConfigureAwait(false);
		bool changed = false;
		if (fatigue is int target)
		{
			MySqlCharacterFatigue? row = await MySqlB6Repository
				.LockFatigueRowAsync(uow, characterId, CancellationToken.None).ConfigureAwait(false);
			if (row != null && target >= 0 && target <= row.FatigueLimit && target != row.Fatigue)
			{
				await MySqlB6Repository.SetFatigueAsync(uow, account, characterId, row.Revision, target,
					CancellationToken.None).ConfigureAwait(false);
				changed = true;
			}
		}
		if (duel is { } record)
		{
			MySqlCharacterDuelRecord? row = await MySqlB6Repository
				.LockDuelRowAsync(uow, characterId, CancellationToken.None).ConfigureAwait(false);
			if (row != null && record.Grade >= 0 && record.WinPoint >= 0 && record.Wins >= 0
				&& record.Losses >= 0 && (row.Grade != record.Grade || row.WinPoint != record.WinPoint
					|| row.Wins != record.Wins || row.Losses != record.Losses))
			{
				await MySqlB6Repository.SetDuelRecordAsync(uow, account, characterId, row.Revision,
					record.Grade, record.WinPoint, record.Wins, record.Losses, CancellationToken.None)
					.ConfigureAwait(false);
				changed = true;
			}
		}
		foreach ((string counterKey, string periodKey, int used) in counters)
		{
			await MySqlB6Repository.SetCounterAsync(uow, account, characterId, counterKey, periodKey, used,
				CancellationToken.None).ConfigureAwait(false);
			changed = true;
		}
		// 旧状态回执字段（dungeon_reward_receipts）新增键 → s9_character_reward_receipts，
		// 与疲劳/决斗/计数器同一个事务提交；已存在的键（重播/回放）幂等跳过。
		foreach ((string receiptKey, string payloadJson) in receipts)
		{
			if (await MySqlB6Repository.EnsureLegacyRewardReceiptAsync(uow, characterId, receiptKey, payloadJson,
				CancellationToken.None).ConfigureAwait(false))
				changed = true;
		}
		if (changed) await uow.CommitAsync(CancellationToken.None).ConfigureAwait(false);
		else await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
	}

	// 玩法奖励回执（翻牌/拾取/结算/故事卡等）在旧状态里只追加不删除：
	// 对比提交前后 dungeon_reward_receipts 的新增键，转成表键与载荷。
	private static List<(string ReceiptKey, string PayloadJson)> DiffLegacyRewardReceipts(
		JsonObject? before, JsonObject after)
	{
		var added = new List<(string, string)>();
		if (after["dungeon_reward_receipts"] is not JsonObject afterReceipts) return added;
		JsonObject? beforeReceipts = before?["dungeon_reward_receipts"] as JsonObject;
		foreach (var pair in afterReceipts)
		{
			if (string.IsNullOrEmpty(pair.Key)) continue;
			if (beforeReceipts != null && beforeReceipts.ContainsKey(pair.Key)) continue;
			added.Add((MySqlB6Repository.LegacyRewardReceiptKey(pair.Key),
				MySqlB6Repository.LegacyRewardReceiptPayload(pair.Key)));
		}
		return added;
	}

	private static List<(string CounterKey, string PeriodKey, int Used)> DiffDungeonCounters(
		JsonObject? before, JsonObject after, DateTimeOffset now)
	{
		var changes = new List<(string, string, int)>();
		void Consider(string key)
		{
			int oldValue = ReadOptionalInt(before, key) ?? 0;
			int newValue = ReadOptionalInt(after, key) ?? 0;
			if (oldValue == newValue) return;
			string? periodKey = DungeonCounterPeriodKey(key, now);
			if (periodKey == null) return;
			changes.Add((key, periodKey, Math.Clamp(newValue, 0, MySqlB6Repository.MaxCounterUse)));
		}
		foreach (string key in DungeonDailyCounters) Consider(key);
		foreach (string key in DungeonWeeklyCounters) Consider(key);
		foreach (string key in DungeonPreyWeekCounters) Consider(key);
		return changes;
	}

	// N715 accepts only canonical numeric C143 scope=1 keys. Other typed
	// account flags are used by their own features, not this packet.
	internal static byte[] ProjectAccountTutorialFlags(IReadOnlyDictionary<string, bool> flags) =>
		Enumerable.Range(0, 16).Where(i => flags.TryGetValue(i.ToString(CultureInfo.InvariantCulture), out bool value) && value)
			.Select(i => (byte)i).ToArray();

	// C143 commits before the selected account snapshot (and ACK) is updated.
	public async Task<bool> SetAccountTutorialFlagAsync(string account, string flagKey,
		CancellationToken cancellationToken = default)
	{
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		bool changed = await MySqlB6Repository.SetAccountTutorialFlagAsync(uow, account, flagKey, true,
			cancellationToken).ConfigureAwait(false);
		await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
		return changed;
	}

	private static JsonObject? TryParseStateJson(string? json)
	{
		if (string.IsNullOrEmpty(json)) return null;
		try { return JsonNode.Parse(json) as JsonObject; }
		catch { return null; }
	}

	private static bool Changed(JsonObject? before, JsonObject after, string key)
		=> !JsonNode.DeepEquals(before?[key], after[key]);

	private static int? ReadOptionalInt(JsonObject? root, string key)
		=> root?[key] is JsonValue value && value.TryGetValue<int>(out int parsed) ? parsed : null;
}
