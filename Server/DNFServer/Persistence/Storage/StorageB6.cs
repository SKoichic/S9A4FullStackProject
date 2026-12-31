using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlCharacterFatigue(
	int CharacterId, string DayKey, int Fatigue, int FatigueLimit, ulong Revision, DateTime UpdatedAtUtc);

internal sealed record MySqlCharacterDuelRecord(
	int CharacterId, int Grade, int WinPoint, int Wins, int Losses, ulong Revision, DateTime UpdatedAtUtc);

internal sealed record MySqlAdventureGroup(
	string AccountId, string Name, string NameKey, int Level, ulong Exp, int LoginDays,
	string LastLoginDay, ulong Revision, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);

internal sealed record MySqlCharacterCounter(
	int CharacterId, string CounterKey, string PeriodKey, int Used, ulong Revision, DateTime UpdatedAtUtc);

internal sealed record MySqlRewardItem(uint ItemId, int Quantity, string AttributesJson = null);

internal sealed record MySqlRewardGrantResult(
	bool Granted, string ReceiptKey, string PayloadJson, int AddedItems);

// B6 selection-time progress: fatigue day balance, duel record, account tutorial
// flags, adventure login days, daily/weekly counters and idempotent rewards.
internal static partial class MySqlB6Repository
{
	internal const int InitialFatigue = 156;
	internal const int InitialFatigueLimit = 156;
	internal const int InitialDuelGrade = 20;
	internal const int InitialDuelWinPoint = 5000;
	internal const int InitialDuelWins = 100;
	internal const int InitialDuelLosses = 0;
	internal const int MaxDuelGrade = 34;
	internal const int MaxCounterUse = 1_000_000;
	internal const uint GuideQuest6404RewardItem = 490014161u;
	internal const int GuideQuest6404RewardQuantity = 2;
	internal const string Level100MailKey = "level100-highest";

	public static async Task InitializeCharacterProgressAsync(
		MySqlUnitOfWork unitOfWork, MySqlCharacter character, DateTime? nowUtc = null,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (character == null)
			throw new ArgumentNullException(nameof(character));
		DateTime now = nowUtc ?? DateTime.UtcNow;
		string dayKey = FatigueRules.FatigueDay(new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)));
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_character_fatigue` (`character_id`, `day_key`, `fatigue`, `fatigue_limit`, `revision`, "
			+ "`updated_at_utc`) VALUES (@character, @day, @fatigue, @limit, 1, UTC_TIMESTAMP(6))", parameters =>
			{
				parameters.AddWithValue("@character", character.CharacterId);
				parameters.AddWithValue("@day", dayKey);
				parameters.AddWithValue("@fatigue", InitialFatigue);
				parameters.AddWithValue("@limit", InitialFatigueLimit);
			}, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_character_duel_records` (`character_id`, `duel_grade`, `duel_win_point`, `duel_wins`, "
			+ "`duel_losses`, `revision`, `updated_at_utc`) VALUES (@character, @grade, @point, @wins, @losses, 1, "
			+ "UTC_TIMESTAMP(6))", parameters =>
			{
				parameters.AddWithValue("@character", character.CharacterId);
				parameters.AddWithValue("@grade", InitialDuelGrade);
				parameters.AddWithValue("@point", InitialDuelWinPoint);
				parameters.AddWithValue("@wins", InitialDuelWins);
				parameters.AddWithValue("@losses", InitialDuelLosses);
			}, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlCharacterFatigue> EnsureFatigueAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, DateTimeOffset now,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterFatigue fatigue = await LockFatigueAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false)
			?? throw Error("character_progress_incomplete", "Character fatigue has not been initialized.");
		string today = FatigueRules.FatigueDay(now);
		if (string.CompareOrdinal(fatigue.DayKey, today) >= 0)
			return fatigue;
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_fatigue` SET `day_key` = @day, `fatigue` = `fatigue_limit`, "
			+ "`revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character",
			parameters =>
			{
				parameters.AddWithValue("@day", today);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
		return await LockFatigueAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlStorageException("Fatigue row disappeared inside its transaction.");
	}

	public static async Task<MySqlCharacterFatigue> AdjustFatigueAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, int delta, ulong expectedRevision,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (delta == 0)
			throw new ArgumentOutOfRangeException(nameof(delta), "Fatigue delta must be non-zero.");
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterFatigue fatigue = await LockFatigueAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false)
			?? throw Error("character_progress_incomplete", "Character fatigue has not been initialized.");
		if (fatigue.Revision != expectedRevision)
			throw Error("fatigue_revision_conflict", "Fatigue revision does not match.");
		int next = fatigue.Fatigue + delta;
		if (next < 0 || next > fatigue.FatigueLimit)
			throw Error("fatigue_out_of_range", "Fatigue balance is outside 0-limit.");
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_fatigue` SET `fatigue` = @fatigue, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character", parameters =>
			{
				parameters.AddWithValue("@fatigue", next);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
		return await LockFatigueAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlStorageException("Fatigue row disappeared inside its transaction.");
	}

	public static async Task<MySqlCharacterFatigue> LoadFatigueAsync(
		MySqlConnectionFactory factory, string accountId, int characterId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
		await RequireCharacterAsync(connection, transaction, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterFatigue fatigue;
		using (MySqlCommand command = new MySqlCommand(
			"SELECT `character_id`, `day_key`, `fatigue`, `fatigue_limit`, `revision`, `updated_at_utc` "
			+ "FROM `s9_character_fatigue` WHERE `character_id` = @character", connection, transaction))
		{
			command.Parameters.AddWithValue("@character", characterId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				throw Error("character_progress_incomplete", "Character fatigue has not been initialized.");
			fatigue = MapFatigue(reader);
		}
		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return fatigue;
	}

	public static async Task<MySqlCharacterDuelRecord> UpdateDuelRecordAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, ulong expectedRevision,
		int? grade = null, int? winPoint = null, int? wins = null, int? losses = null,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterDuelRecord record = await LockDuelRecordAsync(unitOfWork, characterId, cancellationToken)
			.ConfigureAwait(false) ?? throw Error("character_progress_incomplete", "Duel record has not been initialized.");
		if (record.Revision != expectedRevision)
			throw Error("duel_revision_conflict", "Duel record revision does not match.");
		int nextGrade = grade ?? record.Grade;
		int nextPoint = winPoint ?? record.WinPoint;
		int nextWins = wins ?? record.Wins;
		int nextLosses = losses ?? record.Losses;
		if (nextGrade < 0 || nextGrade > MaxDuelGrade || nextPoint < 0 || nextWins < 0 || nextLosses < 0)
			throw Error("duel_record_invalid", "Duel record values are out of range.");
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_duel_records` SET `duel_grade` = @grade, `duel_win_point` = @point, "
			+ "`duel_wins` = @wins, `duel_losses` = @losses, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character", parameters =>
			{
				parameters.AddWithValue("@grade", nextGrade);
				parameters.AddWithValue("@point", nextPoint);
				parameters.AddWithValue("@wins", nextWins);
				parameters.AddWithValue("@losses", nextLosses);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
		return await LockDuelRecordAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlStorageException("Duel record disappeared inside its transaction.");
	}

	public static async Task<MySqlCharacterDuelRecord> LoadDuelRecordAsync(
		MySqlConnectionFactory factory, string accountId, int characterId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
		await RequireCharacterAsync(connection, transaction, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterDuelRecord record;
		using (MySqlCommand command = new MySqlCommand(
			"SELECT `character_id`, `duel_grade`, `duel_win_point`, `duel_wins`, `duel_losses`, `revision`, "
			+ "`updated_at_utc` FROM `s9_character_duel_records` WHERE `character_id` = @character",
			connection, transaction))
		{
			command.Parameters.AddWithValue("@character", characterId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				throw Error("character_progress_incomplete", "Duel record has not been initialized.");
			record = MapDuel(reader);
		}
		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return record;
	}

	public static async Task<bool> SetAccountTutorialFlagAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string flagKey, bool enabled,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		flagKey = MySqlStorageValidation.AsciiToken(flagKey, nameof(flagKey), 64);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_account_tutorial_flags` (`account_id`, `flag_key`, `enabled`, `revision`, "
			+ "`updated_at_utc`) VALUES (@account, @flag, @enabled, 1, UTC_TIMESTAMP(6)) "
			+ "ON DUPLICATE KEY UPDATE `enabled` = IF(`enabled` = VALUES(`enabled`), `enabled`, VALUES(`enabled`)), "
			+ "`revision` = `revision` + IF(`enabled` = VALUES(`enabled`), 0, 1), "
			+ "`updated_at_utc` = IF(`enabled` = VALUES(`enabled`), `updated_at_utc`, UTC_TIMESTAMP(6))", parameters =>
			{
				parameters.AddWithValue("@account", accountId);
				parameters.AddWithValue("@flag", flagKey);
				parameters.AddWithValue("@enabled", enabled ? 1 : 0);
			}, cancellationToken).ConfigureAwait(false);
		return enabled;
	}

	public static async Task<IReadOnlyDictionary<string, bool>> LoadAccountTutorialFlagsAsync(
		MySqlConnectionFactory factory, string accountId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
		var flags = new Dictionary<string, bool>(StringComparer.Ordinal);
		using (MySqlCommand command = new MySqlCommand(
			"SELECT `flag_key`, `enabled` FROM `s9_account_tutorial_flags` WHERE `account_id` = @account "
			+ "ORDER BY `flag_key`", connection, transaction))
		{
			command.Parameters.AddWithValue("@account", accountId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				flags[reader.GetString(0)] = reader.GetBoolean(1);
		}
		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return flags;
	}

	public static async Task<MySqlAdventureGroup> RecordAdventureLoginDayAsync(
		MySqlUnitOfWork unitOfWork, string accountId, DateTimeOffset now,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlAdventureGroup? group = await LockAdventureAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		string today = now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
		if (group == null)
		{
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_adventure_groups` (`account_id`, `name`, `name_key`, `level`, `exp`, `login_days`, "
				+ "`last_login_day`, `revision`, `created_at_utc`, `updated_at_utc`) VALUES (@account, NULL, NULL, 1, 0, "
				+ "1, @day, 1, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))", parameters =>
				{
					parameters.AddWithValue("@account", accountId);
					parameters.AddWithValue("@day", today);
				}, cancellationToken).ConfigureAwait(false);
			return await LockAdventureAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false)
				?? throw new MySqlStorageException("Adventure group disappeared inside its transaction.");
		}
		if (string.Equals(group.LastLoginDay ?? "", today, StringComparison.Ordinal))
			return group;
		if (string.CompareOrdinal(group.LastLoginDay ?? "", today) > 0)
			return group;
		int days = checked(group.LoginDays + 1);
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_adventure_groups` SET `login_days` = @days, `last_login_day` = @day, "
			+ "`revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) WHERE `account_id` = @account",
			parameters =>
			{
				parameters.AddWithValue("@days", days);
				parameters.AddWithValue("@day", today);
				parameters.AddWithValue("@account", accountId);
			}, cancellationToken).ConfigureAwait(false);
		return await LockAdventureAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlStorageException("Adventure group disappeared inside its transaction.");
	}

	internal static string AdventureNameKey(string name)
	{
		if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || name.Any(char.IsControl))
			throw Error("adventure_name_invalid", "Adventure name is invalid.");
		int bytes;
		try
		{
			Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
			bytes = Encoding.GetEncoding(54936).GetByteCount(name);
		}
		catch (ArgumentException)
		{
			throw Error("adventure_name_invalid", "Adventure name cannot be encoded.");
		}
		if (bytes < 1 || bytes > 16)
			throw Error("adventure_name_invalid", "Adventure name must be 1-16 bytes.");
		return name.ToUpperInvariant();
	}

	public static async Task<bool> IsAdventureNameAvailableAsync(
		MySqlConnectionFactory factory, string accountId, string name, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		string key;
		try
		{
			key = AdventureNameKey(name);
		}
		catch (MySqlDomainException)
		{
			return false;
		}
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlCommand command = new MySqlCommand(
			"SELECT `account_id`, `name_key` FROM `s9_adventure_groups` WHERE `name_key` = @key OR `account_id` = @account",
			connection);
		command.Parameters.AddWithValue("@key", key);
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
		{
			string owner = reader.GetString(0);
			string? existingKey = reader.IsDBNull(1) ? null : reader.GetString(1);
			if (!string.Equals(owner, accountId, StringComparison.Ordinal))
				return false;
			if (string.Equals(existingKey, key, StringComparison.Ordinal))
				return true;
		}
		return true;
	}

	public static async Task<MySqlAdventureGroup> RegisterAdventureNameAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string name, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		string key = AdventureNameKey(name);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlAdventureGroup? group = await LockAdventureAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		using (MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id` FROM `s9_adventure_groups` WHERE `name_key` = @key AND `account_id` <> @account FOR UPDATE"))
		{
			command.Parameters.AddWithValue("@key", key);
			command.Parameters.AddWithValue("@account", accountId);
			object? existing = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
			if (existing != null && existing != DBNull.Value)
				throw Error("adventure_name_taken", "Adventure name is already in use.");
		}
		if (group == null)
		{
			// The roster popup registers a name before any character is selected,
			// so a fresh account may not have its adventure row yet.
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_adventure_groups` (`account_id`, `name`, `name_key`, `level`, `exp`, `login_days`, "
				+ "`last_login_day`, `revision`, `created_at_utc`, `updated_at_utc`) VALUES (@account, @name, @key, 1, 0, 0, "
				+ "NULL, 1, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))", parameters =>
				{
					parameters.AddWithValue("@account", accountId);
					parameters.AddWithValue("@name", name);
					parameters.AddWithValue("@key", key);
				}, cancellationToken).ConfigureAwait(false);
			return await LockAdventureAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false)
				?? throw new MySqlStorageException("Adventure group disappeared inside its transaction.");
		}
		if (string.Equals(group.NameKey, key, StringComparison.Ordinal))
			return group;
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_adventure_groups` SET `name` = @name, `name_key` = @key, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `account_id` = @account", parameters =>
			{
				parameters.AddWithValue("@name", name);
				parameters.AddWithValue("@key", key);
				parameters.AddWithValue("@account", accountId);
			}, cancellationToken).ConfigureAwait(false);
		return await LockAdventureAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlStorageException("Adventure group disappeared inside its transaction.");
	}

	public static async Task<MySqlAdventureGroup?> LoadAdventureGroupAsync(
		MySqlConnectionFactory factory, string accountId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlCommand command = new MySqlCommand(
			"SELECT `account_id`, `name`, `name_key`, `level`, `exp`, `login_days`, `last_login_day`, `revision`, "
			+ "`created_at_utc`, `updated_at_utc` FROM `s9_adventure_groups` WHERE `account_id` = @account",
			connection);
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapAdventure(reader);
	}

	public static async Task<MySqlCharacterCounter> AdjustCounterAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, string counterKey, string periodKey,
		int delta, int maxUsed, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		counterKey = MySqlStorageValidation.AsciiToken(counterKey, nameof(counterKey), 64);
		periodKey = MySqlStorageValidation.AsciiToken(periodKey, nameof(periodKey), 32);
		if (delta == 0)
			throw new ArgumentOutOfRangeException(nameof(delta), "Counter delta must be non-zero.");
		if (maxUsed < 0 || maxUsed > MaxCounterUse)
			throw new ArgumentOutOfRangeException(nameof(maxUsed), "Counter maximum is out of range.");
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterCounter? current = await LockCounterAsync(unitOfWork, characterId, counterKey, periodKey,
			cancellationToken).ConfigureAwait(false);
		int used = current?.Used ?? 0;
		int next = used + delta;
		if (next < 0 || next > maxUsed)
			throw Error("counter_out_of_range", "Counter value is outside 0-" + maxUsed + ".");
		if (current == null)
		{
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_character_counters` (`character_id`, `counter_key`, `period_key`, `used`, `revision`, "
				+ "`updated_at_utc`) VALUES (@character, @key, @period, @used, 1, UTC_TIMESTAMP(6))", parameters =>
				{
					parameters.AddWithValue("@character", characterId);
					parameters.AddWithValue("@key", counterKey);
					parameters.AddWithValue("@period", periodKey);
					parameters.AddWithValue("@used", next);
				}, cancellationToken).ConfigureAwait(false);
		}
		else
		{
			await unitOfWork.ExecuteAsync(
				"UPDATE `s9_character_counters` SET `used` = @used, `revision` = `revision` + 1, "
				+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character AND `counter_key` = @key "
				+ "AND `period_key` = @period", parameters =>
				{
					parameters.AddWithValue("@used", next);
					parameters.AddWithValue("@character", characterId);
					parameters.AddWithValue("@key", counterKey);
					parameters.AddWithValue("@period", periodKey);
				}, cancellationToken).ConfigureAwait(false);
		}
		return await LockCounterAsync(unitOfWork, characterId, counterKey, periodKey, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlStorageException("Counter row disappeared inside its transaction.");
	}

	// 绝对写入口：把旧版状态里的计数字段直接映射为一条 (counter_key, period_key, used) 行。
	// 同一 counter_key 只保留当前周期的一行，旧周期行在同事务内清理（避免按日累积）。
	internal static async Task SetCounterAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, string counterKey, string periodKey,
		int used, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		counterKey = MySqlStorageValidation.AsciiToken(counterKey, nameof(counterKey), 64);
		periodKey = MySqlStorageValidation.AsciiToken(periodKey, nameof(periodKey), 32);
		if (used < 0 || used > MaxCounterUse)
			throw new ArgumentOutOfRangeException(nameof(used), "Counter value is out of range.");
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterCounter? current = await LockCounterAsync(unitOfWork, characterId, counterKey, periodKey,
			cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"DELETE FROM `s9_character_counters` WHERE `character_id` = @character AND `counter_key` = @key "
			+ "AND `period_key` <> @period", parameters =>
			{
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@key", counterKey);
				parameters.AddWithValue("@period", periodKey);
			}, cancellationToken).ConfigureAwait(false);
		if (current == null)
		{
			if (used == 0) return;
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_character_counters` (`character_id`, `counter_key`, `period_key`, `used`, `revision`, "
				+ "`updated_at_utc`) VALUES (@character, @key, @period, @used, 1, UTC_TIMESTAMP(6))", parameters =>
				{
					parameters.AddWithValue("@used", used);
					parameters.AddWithValue("@character", characterId);
					parameters.AddWithValue("@key", counterKey);
					parameters.AddWithValue("@period", periodKey);
				}, cancellationToken).ConfigureAwait(false);
		}
		else if (current.Used != used)
		{
			await unitOfWork.ExecuteAsync(
				"UPDATE `s9_character_counters` SET `used` = @used, `revision` = `revision` + 1, "
				+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character AND `counter_key` = @key "
				+ "AND `period_key` = @period", parameters =>
				{
					parameters.AddWithValue("@used", used);
					parameters.AddWithValue("@character", characterId);
					parameters.AddWithValue("@key", counterKey);
					parameters.AddWithValue("@period", periodKey);
				}, cancellationToken).ConfigureAwait(false);
		}
	}

	public static async Task<IReadOnlyList<MySqlCharacterCounter>> LoadCountersAsync(
		MySqlConnectionFactory factory, string accountId, int characterId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
		await RequireCharacterAsync(connection, transaction, accountId, characterId, cancellationToken).ConfigureAwait(false);
		var rows = new List<MySqlCharacterCounter>();
		using (MySqlCommand command = new MySqlCommand(
			"SELECT `character_id`, `counter_key`, `period_key`, `used`, `revision`, `updated_at_utc` "
			+ "FROM `s9_character_counters` WHERE `character_id` = @character "
			+ "ORDER BY `counter_key`, `period_key`", connection, transaction))
		{
			command.Parameters.AddWithValue("@character", characterId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				rows.Add(MapCounter(reader));
		}
		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return rows;
	}

	public static async Task<MySqlRewardGrantResult> GrantRewardAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, string receiptKey, string payloadJson,
		IReadOnlyList<MySqlRewardItem> items = null, long gold = 0, long cera = 0,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		receiptKey = MySqlStorageValidation.AsciiToken(receiptKey, nameof(receiptKey), 96);
		if (string.IsNullOrWhiteSpace(payloadJson) || Encoding.UTF8.GetByteCount(payloadJson) > 64 * 1024)
			throw Error("reward_payload_invalid", "Reward payload is missing or too large.");
		try
		{
			using JsonDocument parsed = JsonDocument.Parse(payloadJson);
			if (parsed.RootElement.ValueKind != JsonValueKind.Object)
				throw Error("reward_payload_invalid", "Reward payload must be a JSON object.");
		}
		catch (JsonException)
		{
			throw Error("reward_payload_invalid", "Reward payload is not valid JSON.");
		}
		items ??= Array.Empty<MySqlRewardItem>();
		if (items.Count > MySqlB4MailConstantsAccessor.MaxAttachments)
			throw Error("reward_payload_invalid", "Reward has too many item entries.");
		if (gold < 0 || cera < 0)
			throw Error("reward_payload_invalid", "Reward currency cannot be negative.");
		foreach (MySqlRewardItem item in items)
		{
			if (item == null || item.ItemId == 0 || item.Quantity < 1)
				throw Error("reward_payload_invalid", "Reward item entry is invalid.");
			if (item.AttributesJson != null)
			{
				if (Encoding.UTF8.GetByteCount(item.AttributesJson) > MySqlB3Repository.MaxAttributesBytes)
					throw Error("reward_payload_invalid", "Reward item attributes are too large.");
				try
				{
					using JsonDocument parsed = JsonDocument.Parse(item.AttributesJson);
					if (parsed.RootElement.ValueKind != JsonValueKind.Object)
						throw Error("reward_payload_invalid", "Reward item attributes must be a JSON object.");
				}
				catch (JsonException)
				{
					throw Error("reward_payload_invalid", "Reward item attributes are not valid JSON.");
				}
			}
		}
		string payloadHash = SHA256Hex(JsonSerializer.Serialize(new { Version = 2, Payload = payloadJson, Gold = gold, Cera = cera, Items = items }));
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		(string? ExistingHash, string? ExistingPayload) = await ReadRewardReceiptAsync(unitOfWork, characterId,
			receiptKey, cancellationToken).ConfigureAwait(false);
		if (ExistingHash != null)
		{
			// 6404 is the only pre-v2 runtime issuer. Its former hash omitted
			// assets, but its original caller always granted this exact award.
			bool legacyGuide = receiptKey == "guide-quest-6404" && payloadJson == "{\"quest\":6404}"
				&& gold == 0 && cera == 0 && items.Count == 1
				&& items[0] == new MySqlRewardItem(GuideQuest6404RewardItem, GuideQuest6404RewardQuantity)
				&& ExistingHash == SHA256Hex(payloadJson);
			if (ExistingHash != payloadHash && !legacyGuide)
				throw Error("reward_receipt_conflict", "Reward receipt key was already used with a different grant.");
			return new MySqlRewardGrantResult(false, receiptKey, ExistingPayload ?? payloadJson, 0);
		}
		var freeSlots = new Queue<int>(await FindFreeInventorySlotsAsync(unitOfWork, characterId, items.Count, cancellationToken)
			.ConfigureAwait(false));
		if (freeSlots.Count < items.Count)
			throw Error("inventory_full", "Character inventory cannot hold all reward items.");
		if (gold > 0)
		{
			MySqlCharacterWallet wallet = await LockCharacterWalletAsync(unitOfWork, characterId,
				MySqlB3Repository.CurrencyGold, cancellationToken).ConfigureAwait(false);
			if (wallet == null)
				throw Error("wallet_not_found", "Character gold wallet does not exist.");
			await MySqlB3Repository.AdjustGoldAsync(unitOfWork, accountId, characterId, gold, wallet.Revision,
				cancellationToken).ConfigureAwait(false);
		}
		if (cera > 0)
		{
			MySqlAccountWallet wallet = await LockAccountWalletAsync(unitOfWork, accountId,
				MySqlB3Repository.CurrencyCera, cancellationToken).ConfigureAwait(false);
			if (wallet == null)
				throw Error("wallet_not_found", "Account cera wallet does not exist.");
			await MySqlB3Repository.AdjustAccountWalletAsync(unitOfWork, accountId, MySqlB3Repository.CurrencyCera,
				cera, wallet.Revision, cancellationToken).ConfigureAwait(false);
		}
		foreach (MySqlRewardItem item in items)
		{
			int slot = freeSlots.Dequeue();
			await MySqlB3Repository.AddCharacterItemAsync(unitOfWork, accountId, characterId,
				MySqlB3Repository.ContainerInventory, slot, item.ItemId, item.Quantity, item.AttributesJson,
				cancellationToken).ConfigureAwait(false);
		}
		await InsertRewardReceiptAsync(unitOfWork, characterId, receiptKey, payloadJson, payloadHash, cancellationToken)
			.ConfigureAwait(false);
		return new MySqlRewardGrantResult(true, receiptKey, payloadJson, items.Count);
	}

	internal static Task RecordEntryHandInAsync(MySqlUnitOfWork uow, int characterId, string payloadJson, CancellationToken ct) =>
		InsertRewardReceiptAsync(uow, characterId, "entry-quest-3145", payloadJson, SHA256Hex(payloadJson), ct);

	// 旧状态字段 dungeon_reward_receipts 的回执镜像：玩法奖励（翻牌/拾取/结算等）仍在
	// 状态 JSON 里记回执键，提交点把新增键直写进同一张 s9_character_reward_receipts 表，
	// 隔一个会话（选角重建视图）由 LoadLegacyRewardReceiptKeysAsync 回播到旧字段。
	// 表键加 "dungeon-reward:" 前缀与 GrantRewardAsync 的奖励键隔离；超过 80 字符或
	// 含非可打印 ASCII 的旧键改用 SHA-256 摘要键，原始键保存在 payload_json.key。
	internal const string LegacyRewardReceiptPrefix = "dungeon-reward:";
	internal const string LegacyRewardReceiptKind = "dungeon_reward_receipts";
	private const int LegacyRewardReceiptRawMaxLength = 80;

	internal static string LegacyRewardReceiptKey(string legacyKey)
	{
		if (string.IsNullOrEmpty(legacyKey))
			throw new ArgumentException("legacyKey must not be empty.", nameof(legacyKey));
		bool plain = legacyKey.Length <= LegacyRewardReceiptRawMaxLength
			&& legacyKey.All(c => c >= '!' && c <= '~');
		return plain ? LegacyRewardReceiptPrefix + legacyKey
			: LegacyRewardReceiptPrefix + "sha256:" + SHA256Hex(legacyKey);
	}

	internal static string LegacyRewardReceiptPayload(string legacyKey) =>
		"{\"legacy\":\"" + LegacyRewardReceiptKind + "\",\"key\":" + JsonSerializer.Serialize(legacyKey) + "}";

	// 提交点直写入口：同一旧状态回执重复提交（写穿重播/崩溃恢复重放）只写一次。
	internal static async Task<bool> EnsureLegacyRewardReceiptAsync(
		MySqlUnitOfWork unitOfWork, int characterId, string receiptKey, string payloadJson,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		ValidateCharacterId(characterId);
		receiptKey = MySqlStorageValidation.AsciiToken(receiptKey, nameof(receiptKey), 96);
		if (string.IsNullOrWhiteSpace(payloadJson) || Encoding.UTF8.GetByteCount(payloadJson) > 64 * 1024)
			throw Error("reward_payload_invalid", "Reward payload is missing or too large.");
		(string? existingHash, _) = await ReadRewardReceiptAsync(unitOfWork, characterId, receiptKey, cancellationToken)
			.ConfigureAwait(false);
		if (existingHash != null) return false;
		await InsertRewardReceiptAsync(unitOfWork, characterId, receiptKey, payloadJson, SHA256Hex(payloadJson),
			cancellationToken).ConfigureAwait(false);
		return true;
	}

	// 选角回播：只读 dungeon-reward: 前缀的回执行（主键索引范围扫描），返回原始旧键。
	public static async Task<IReadOnlyList<string>> LoadLegacyRewardReceiptKeysAsync(
		MySqlConnectionFactory factory, string accountId, int characterId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
		await RequireCharacterAsync(connection, transaction, accountId, characterId, cancellationToken).ConfigureAwait(false);
		var keys = new List<string>();
		using (MySqlCommand command = new MySqlCommand(
			"SELECT CAST(`payload_json` AS CHAR) FROM `s9_character_reward_receipts` "
			+ "WHERE `character_id` = @character AND `receipt_key` LIKE 'dungeon-reward:%' "
			+ "ORDER BY `granted_at_utc`, `receipt_key`", connection, transaction))
		{
			command.Parameters.AddWithValue("@character", characterId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			{
				string? legacyKey = ReadLegacyRewardReceiptKey(reader.GetString(0));
				if (legacyKey != null) keys.Add(legacyKey);
			}
		}
		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return keys;
	}

	// Query only the requested receipt keys. Use the original payload key to
	// preserve ordinal identity even for hashed keys or a collating SQL match.
	internal static async Task<HashSet<string>> ReadGameplayRewardReceiptsAsync(MySqlConnectionFactory factory,
		string accountId, int characterId, IEnumerable<string> keys, CancellationToken ct = default)
	{
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		var requested = keys.ToHashSet(StringComparer.Ordinal);
		var result = new HashSet<string>(StringComparer.Ordinal);
		if (requested.Count == 0) return result;
		await using var connection = await factory.OpenAsync(ct).ConfigureAwait(false);
		using var transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
		await RequireCharacterAsync(connection, transaction, accountId, characterId, ct).ConfigureAwait(false);
		foreach (var batch in requested.Select(LegacyRewardReceiptKey).Distinct(StringComparer.Ordinal).Chunk(128))
		{
			string[] parameters = Enumerable.Range(0, batch.Length).Select(i => $"@key{i}").ToArray();
			using var command = new MySqlCommand(
				"SELECT `receipt_key`, CAST(`payload_json` AS CHAR) FROM `s9_character_reward_receipts` "
				+ "WHERE `character_id` = @character AND `receipt_key` IN (" + string.Join(",", parameters) + ")",
				connection, transaction);
			command.Parameters.AddWithValue("@character", characterId);
			for (int i = 0; i < batch.Length; i++) command.Parameters.AddWithValue(parameters[i], batch[i]);
			using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
			while (await reader.ReadAsync(ct).ConfigureAwait(false))
				if (ReadGameplayRewardReceiptKey(reader.GetString(1)) is { } key && requested.Contains(key)
					&& string.Equals(reader.GetString(0), LegacyRewardReceiptKey(key), StringComparison.Ordinal))
					result.Add(key);
		}
		await transaction.CommitAsync(ct).ConfigureAwait(false);
		return result;
	}

	private static string? ReadGameplayRewardReceiptKey(string payloadJson)
	{
		if (ReadLegacyRewardReceiptKey(payloadJson) is { } legacy) return legacy;
		using var document = JsonDocument.Parse(payloadJson);
		var root = document.RootElement;
		return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("kind", out var kind) &&
			kind.ValueKind == JsonValueKind.String && kind.GetString() == "ground-material-v1" &&
			root.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String ? key.GetString() : null;
	}

	private static string? ReadLegacyRewardReceiptKey(string payloadJson)
	{
		try
		{
			using JsonDocument document = JsonDocument.Parse(payloadJson);
			if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
			if (!document.RootElement.TryGetProperty("legacy", out JsonElement legacy)
				|| legacy.ValueKind != JsonValueKind.String
				|| !string.Equals(legacy.GetString(), LegacyRewardReceiptKind, StringComparison.Ordinal)) return null;
			return document.RootElement.TryGetProperty("key", out JsonElement key)
				&& key.ValueKind == JsonValueKind.String ? key.GetString() : null;
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private static Task<int> InsertRewardReceiptAsync(MySqlUnitOfWork unitOfWork, int characterId, string receiptKey,
		string payloadJson, string payloadHash, CancellationToken cancellationToken) => unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_character_reward_receipts` (`character_id`, `receipt_key`, `payload_hash`, "
			+ "`payload_json`, `granted_at_utc`) VALUES (@character, @key, @hash, @payload, UTC_TIMESTAMP(6))",
			parameters =>
			{
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@key", receiptKey);
				parameters.AddWithValue("@hash", payloadHash);
				parameters.AddWithValue("@payload", payloadJson);
			}, cancellationToken);

	// Guide quest 6404: completed quest + no receipt -> item 490014161 x2.
	// A full inventory keeps the quest unclaimed (no receipt written).
	public static async Task<MySqlRewardGrantResult?> GrantGuideQuestRewardAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		bool completed;
		using (MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT COUNT(*) FROM `s9_character_quests` WHERE `character_id` = @character "
			+ "AND `quest_state` = 'completed' AND `quest_id` = 6404"))
		{
			command.Parameters.AddWithValue("@character", characterId);
			completed = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
				CultureInfo.InvariantCulture) > 0;
		}
		if (!completed)
			return null;
		return await GrantRewardAsync(unitOfWork, accountId, characterId, "guide-quest-6404",
			"{\"quest\":6404}", new[] { new MySqlRewardItem(GuideQuest6404RewardItem, GuideQuest6404RewardQuantity) },
			0, 0, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlMailDelivery> EnsureLevel100MailAsync(
		MySqlUnitOfWork unitOfWork, string accountId, MySqlCharacter character, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (character == null)
			throw new ArgumentNullException(nameof(character));
		if (character.Level < 100)
			throw Error("level100_required", "Level 100 mail is only for level 100 characters.");
		var row = new CharRow(character.CharacterId, character.AccountId, character.SlotIndex, character.Name,
			character.Level, character.Job, "{\"grow_type\":" + character.GrowType.ToString(CultureInfo.InvariantCulture) + "}");
		List<(uint ItemId, long Count)> items = CharStore.Level100HighestMailItems(row);
		if (items.Count == 0)
			throw Error("level100_mail_empty", "Level 100 mail resolved no attachments.");
		var attachments = items.Select(item => new MySqlMailAttachmentDraft(MySqlMailRepository.KindItem, item.ItemId,
			checked((int)Math.Min(item.Count, int.MaxValue)))).ToArray();
		var draft = new MySqlMailDraft(null, "赛丽亚", "满级奖励", "达到 Lv.100 的冒险家专属礼物。", null, attachments);
		return await MySqlMailRepository.SendMailAsync(unitOfWork, accountId, character.CharacterId,
			Level100MailKey, draft, cancellationToken: cancellationToken).ConfigureAwait(false);
	}

	private static async Task<(string? Hash, string? Payload)> ReadRewardReceiptAsync(
		MySqlUnitOfWork unitOfWork, int characterId, string receiptKey, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `payload_hash`, CAST(`payload_json` AS CHAR) FROM `s9_character_reward_receipts` "
			+ "WHERE `character_id` = @character AND `receipt_key` = @key FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		command.Parameters.AddWithValue("@key", receiptKey);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return (null, null);
		return (reader.GetString(0), reader.GetString(1));
	}

	private static async Task<List<int>> FindFreeInventorySlotsAsync(
		MySqlUnitOfWork unitOfWork, int characterId, int needed, CancellationToken cancellationToken)
	{
		var used = new HashSet<int>();
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `slot_index` FROM `s9_character_items` WHERE `character_id` = @character "
			+ "AND `container` = 'inventory' FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			used.Add(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
		var free = new List<int>();
		for (int slot = 0; slot < MySqlB3Repository.InventoryCapacity && free.Count < needed; slot++)
			if (!used.Contains(slot))
				free.Add(slot);
		return free;
	}

	private static async Task<MySqlCharacterFatigue?> LockFatigueAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `day_key`, `fatigue`, `fatigue_limit`, `revision`, `updated_at_utc` "
			+ "FROM `s9_character_fatigue` WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapFatigue(reader);
	}

	private static async Task<MySqlCharacterDuelRecord?> LockDuelRecordAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `duel_grade`, `duel_win_point`, `duel_wins`, `duel_losses`, `revision`, "
			+ "`updated_at_utc` FROM `s9_character_duel_records` WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapDuel(reader);
	}

	private static async Task<MySqlAdventureGroup?> LockAdventureAsync(
		MySqlUnitOfWork unitOfWork, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id`, `name`, `name_key`, `level`, `exp`, `login_days`, `last_login_day`, `revision`, "
			+ "`created_at_utc`, `updated_at_utc` FROM `s9_adventure_groups` WHERE `account_id` = @account FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapAdventure(reader);
	}

	private static async Task<MySqlCharacterCounter?> LockCounterAsync(
		MySqlUnitOfWork unitOfWork, int characterId, string counterKey, string periodKey,
		CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `counter_key`, `period_key`, `used`, `revision`, `updated_at_utc` "
			+ "FROM `s9_character_counters` WHERE `character_id` = @character AND `counter_key` = @key "
			+ "AND `period_key` = @period FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		command.Parameters.AddWithValue("@key", counterKey);
		command.Parameters.AddWithValue("@period", periodKey);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapCounter(reader);
	}

	private static async Task<MySqlCharacterWallet> LockCharacterWalletAsync(
		MySqlUnitOfWork unitOfWork, int characterId, string currency, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `currency`, `balance`, `revision`, `updated_at_utc` "
			+ "FROM `s9_character_wallets` WHERE `character_id` = @character AND `currency` = @currency FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		command.Parameters.AddWithValue("@currency", currency);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlCharacterWallet(reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2),
			reader.GetUInt64(3), DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc));
	}

	private static async Task<MySqlAccountWallet> LockAccountWalletAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string currency, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id`, `currency`, `balance`, `revision`, `updated_at_utc` FROM `s9_account_wallets` "
			+ "WHERE `account_id` = @account AND `currency` = @currency FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		command.Parameters.AddWithValue("@currency", currency);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlAccountWallet(reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
			reader.GetUInt64(3), DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc));
	}

	private static async Task RequireCharacterAsync(
		MySqlConnection connection, MySqlTransaction transaction, string accountId, int characterId,
		CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `account_id` FROM `s9_characters` WHERE `character_id` = @character", connection, transaction);
		command.Parameters.AddWithValue("@character", characterId);
		object? owner = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		if (owner == null || owner == DBNull.Value || !string.Equals(Convert.ToString(owner, CultureInfo.InvariantCulture),
			accountId, StringComparison.Ordinal))
			throw Error("character_not_found", "Character does not exist on this account.");
	}

	private static async Task LockActiveAccountAsync(
		MySqlUnitOfWork unitOfWork, string accountId, CancellationToken cancellationToken)
	{
		accountId = MySqlIdentityRules.AccountId(accountId);
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `status` FROM `s9_accounts` WHERE `account_id` = @account FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		object? status = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		if (status == null || status == DBNull.Value)
			throw Error("account_not_found", "Account does not exist.");
		if (!string.Equals(Convert.ToString(status, CultureInfo.InvariantCulture), "active", StringComparison.Ordinal))
			throw Error("account_disabled", "Account is disabled.");
	}

	private static async Task LockCharacterAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id` FROM `s9_characters` WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		object? owner = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		if (owner == null || owner == DBNull.Value || !string.Equals(Convert.ToString(owner, CultureInfo.InvariantCulture),
			accountId, StringComparison.Ordinal))
			throw Error("character_not_found", "Character does not exist on this account.");
	}

	// Exit-reconcile helpers: lock the current rows so the absolute-set calls
	// below always use live revisions inside the caller's UoW.
	internal static async Task<MySqlCharacterFatigue?> LockFatigueRowAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken = default)
		=> await LockFatigueAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);

	internal static async Task<MySqlCharacterDuelRecord?> LockDuelRowAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken = default)
		=> await LockDuelRecordAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);

	internal static async Task SetFatigueAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, ulong expectedRevision, int fatigue,
		CancellationToken cancellationToken = default)
	{
		accountId = MySqlIdentityRules.AccountId(accountId);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterFatigue row = await LockFatigueAsync(unitOfWork, characterId, cancellationToken)
			.ConfigureAwait(false) ?? throw Error("character_progress_incomplete", "Character fatigue is missing.");
		if (row.Revision != expectedRevision)
			throw Error("fatigue_revision_conflict", "Fatigue revision does not match.");
		if (fatigue < 0 || fatigue > row.FatigueLimit)
			throw Error("fatigue_out_of_range", "Fatigue balance is outside 0-limit.");
		if (fatigue == row.Fatigue) return;
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_fatigue` SET `fatigue` = @fatigue, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character", parameters =>
			{
				parameters.AddWithValue("@fatigue", fatigue);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
	}

	internal static async Task SetDuelRecordAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, ulong expectedRevision,
		int grade, int winPoint, int wins, int losses, CancellationToken cancellationToken = default)
	{
		accountId = MySqlIdentityRules.AccountId(accountId);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterDuelRecord row = await LockDuelRecordAsync(unitOfWork, characterId, cancellationToken)
			.ConfigureAwait(false) ?? throw Error("character_progress_incomplete", "Duel record is missing.");
		if (row.Revision != expectedRevision)
			throw Error("duel_revision_conflict", "Duel revision does not match.");
		if (grade < 0 || grade > MaxDuelGrade || winPoint < 0 || wins < 0 || losses < 0)
			throw Error("duel_record_invalid", "Duel record values are out of range.");
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_duel_records` SET `duel_grade` = @grade, `duel_win_point` = @point, "
			+ "`duel_wins` = @wins, `duel_losses` = @losses, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character", parameters =>
			{
				parameters.AddWithValue("@grade", grade);
				parameters.AddWithValue("@point", winPoint);
				parameters.AddWithValue("@wins", wins);
				parameters.AddWithValue("@losses", losses);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
	}

	private static MySqlCharacterFatigue MapFatigue(MySqlDataReader reader) =>
		new(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture), reader.GetString(1),
			Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture),
			Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture), reader.GetUInt64(4),
			DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc));

	private static MySqlCharacterDuelRecord MapDuel(MySqlDataReader reader) =>
		new(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
			Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture),
			Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture),
			Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
			Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture), reader.GetUInt64(5),
			DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc));

	private static MySqlAdventureGroup MapAdventure(MySqlDataReader reader) =>
		new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
			reader.IsDBNull(2) ? null : reader.GetString(2),
			Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture), reader.GetUInt64(4),
			Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture),
			reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetUInt64(7),
			DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc),
			DateTime.SpecifyKind(reader.GetDateTime(9), DateTimeKind.Utc));

	private static MySqlCharacterCounter MapCounter(MySqlDataReader reader) =>
		new(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture), reader.GetString(1),
			reader.GetString(2), Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
			reader.GetUInt64(4), DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc));

	private static string SHA256Hex(string value) =>
		Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

	private static void ValidateCharacterId(int characterId)
	{
		if (characterId < 1 || characterId > MySqlIdentityRules.MaxCharacterId)
			throw new ArgumentOutOfRangeException(nameof(characterId), "characterId must be 1-65535.");
	}

	private static MySqlDomainException Error(string code, string message) => new MySqlDomainException(code, message);
}

internal static class MySqlB4MailConstantsAccessor
{
	internal const int MaxAttachments = 32;
}
