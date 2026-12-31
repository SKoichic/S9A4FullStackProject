using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlLegacyCompletionResult(int Examined, int CharacterAssetsCompleted, int ProgressCompleted);

// Upgrade compatibility for characters created before B2/B3/B6 existed. A character
// is eligible only when the migration history proves it predates the missing batch
// and the entire batch is absent. Partial or post-upgrade holes are never minted.
internal static class MySqlLegacyBootstrap
{
	private sealed record Candidate(int CharacterId, string AccountId);

	public static async Task<MySqlLegacyCompletionResult> CompleteAsync(
		MySqlConnectionFactory factory, DateTime? nowUtc = null, CancellationToken cancellationToken = default,
		bool onlyIncomplete = false)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		await new MySqlSchemaValidator(factory).ValidateAsync(cancellationToken).ConfigureAwait(false);
		DateTime appliedB2, appliedB3, appliedB6;
		await using (MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false))
		{
			var applied = new Dictionary<int, DateTime>();
			using var command = new MySqlCommand(
				"SELECT `version`, `applied_at_utc` FROM `s9_schema_migrations` "
				+ "WHERE `version` IN (4, 5, 9)", connection);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				applied[reader.GetInt32(0)] = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
			if (!applied.TryGetValue(4, out appliedB2) || !applied.TryGetValue(5, out appliedB3)
				|| !applied.TryGetValue(9, out appliedB6))
				throw new MySqlDomainException("migration_pending", "Legacy completion requires migrations 1-9.");
		}
		var candidates = new List<Candidate>();
		await using (MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false))
		{
		using var command = new MySqlCommand(
			"SELECT c.`character_id`, c.`account_id` FROM `s9_characters` c " + (onlyIncomplete
				? "WHERE NOT EXISTS (SELECT 1 FROM `s9_character_growth` g WHERE g.character_id = c.character_id) "
				+ "OR NOT EXISTS (SELECT 1 FROM `s9_character_state` s WHERE s.character_id = c.character_id) "
				+ "OR NOT EXISTS (SELECT 1 FROM `s9_character_wallets` w WHERE w.character_id = c.character_id AND w.currency = 'gold') "
				+ "OR NOT EXISTS (SELECT 1 FROM `s9_character_containers` b WHERE b.character_id = c.character_id) "
				+ "OR NOT EXISTS (SELECT 1 FROM `s9_character_fatigue` f WHERE f.character_id = c.character_id) "
				+ "OR NOT EXISTS (SELECT 1 FROM `s9_character_duel_records` d WHERE d.character_id = c.character_id) "
				: "") + "ORDER BY c.`character_id`", connection);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			candidates.Add(new Candidate(reader.GetInt32(0), reader.GetString(1)));
	}
	if (candidates.Count == 0) return new MySqlLegacyCompletionResult(0, 0, 0);
		DateTime now = nowUtc ?? DateTime.UtcNow;
		int examined = 0, assetsCompleted = 0, progressCompleted = 0;
		await using MySqlWriterLease lease = await MySqlWriterLease.AcquireAsync(
			factory, "s9a4.legacy-bootstrap", TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
		foreach (Candidate candidate in candidates)
		{
			await lease.RenewAsync(cancellationToken).ConfigureAwait(false);
			await using MySqlUnitOfWork uow = await lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
			// Keep the repository lock order: account, then character. The
			// account is intentionally allowed to be disabled so a future
			// re-enable cannot encounter a still-uninitialized legacy character.
			using (MySqlCommand account = uow.CreateCommand(
				"SELECT `account_id` FROM `s9_accounts` WHERE `account_id` = @account FOR UPDATE"))
			{
				account.Parameters.AddWithValue("@account", candidate.AccountId);
				if (await account.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string found
					|| !string.Equals(found, candidate.AccountId, StringComparison.Ordinal))
					throw new MySqlDomainException("account_not_found", "Legacy character account is missing.");
			}
			MySqlCharacter? character = await LockCharacterAsync(uow, candidate.CharacterId, cancellationToken)
				.ConfigureAwait(false);
			if (character == null) continue;
			if (!string.Equals(character.AccountId, candidate.AccountId, StringComparison.Ordinal))
				throw new MySqlDomainException("character_owner_changed", "Character ownership changed during completion.");
			examined++;
			long[] counts = await CountBatchAsync(uow, character.CharacterId, character.AccountId, cancellationToken)
				.ConfigureAwait(false);
			bool b2 = counts[0] > 0 && counts[1] > 0;
			bool b2Absent = counts[0..5].All(n => n == 0);
			bool b3 = counts[5] > 0 && counts[6] > 0;
			bool b3Absent = counts[5..8].All(n => n == 0);
			bool b6 = counts[8] > 0 && counts[9] > 0;
			bool b6Absent = counts[8] == 0 && counts[9] == 0;
			if (b2 && b3 && b6) continue;
			if ((!b2 && !b2Absent) || (!b3 && !b3Absent) || (!b6 && !b6Absent))
			{
				await uow.RollbackAsync(cancellationToken).ConfigureAwait(false);
				throw Incomplete(character, "partial domain rows");
			}
			if (!(b2 && b3 && b6Absent) && !(b2Absent && b3Absent && b6Absent))
			{
				await uow.RollbackAsync(cancellationToken).ConfigureAwait(false);
				throw Incomplete(character, "inconsistent domain combination");
			}
			DateTime created = DateTime.SpecifyKind(character.CreatedAtUtc, DateTimeKind.Utc);
			if (b2Absent && created >= appliedB2 || b3Absent && created >= appliedB3
				|| b6Absent && created >= appliedB6)
			{
				await uow.RollbackAsync(cancellationToken).ConfigureAwait(false);
				throw new MySqlDomainException("legacy_initialization_not_eligible",
					"Character " + character.CharacterId + " is missing rows created after its migration batch.");
			}
			if (b2Absent)
			{
				bool accountAssets = counts[10] > 0, accountWallet = counts[11] > 0;
				if (accountAssets != accountWallet)
				{
					await uow.RollbackAsync(cancellationToken).ConfigureAwait(false);
					throw Incomplete(character, "account wallet/assets are only partly initialized");
				}
				await MySqlB2Repository.InitializeCharacterAsync(uow, character, cancellationToken).ConfigureAwait(false);
				await MySqlB3Repository.InitializeLegacyCharacterAssetsAsync(uow, character, cancellationToken).ConfigureAwait(false);
				assetsCompleted++;
			}
			if (b6Absent)
			{
				await MySqlB6Repository.InitializeCharacterProgressAsync(uow, character, now, cancellationToken)
					.ConfigureAwait(false);
				progressCompleted++;
			}
			await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
		}
		return new MySqlLegacyCompletionResult(examined, assetsCompleted, progressCompleted);
	}

	private static async Task<MySqlCharacter?> LockCharacterAsync(
		MySqlUnitOfWork uow, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = uow.CreateCommand(
			"SELECT `character_id`, `account_id`, `slot_index`, `name`, `job`, `grow_type`, `level`, "
			+ "`created_at_utc`, `updated_at_utc`, `revision` FROM `s9_characters` "
			+ "WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
		return new MySqlCharacter(reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2),
			reader.GetString(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6),
			DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc),
			DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc), reader.GetUInt64(9));
	}

	private static async Task<long[]> CountBatchAsync(
		MySqlUnitOfWork uow, int characterId, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = uow.CreateCommand(
			"SELECT "
			+ "(SELECT COUNT(*) FROM `s9_character_growth` WHERE `character_id` = @c), "
			+ "(SELECT COUNT(*) FROM `s9_character_state` WHERE `character_id` = @c), "
			+ "(SELECT COUNT(*) FROM `s9_character_skills` WHERE `character_id` = @c), "
			+ "(SELECT COUNT(*) FROM `s9_character_quests` WHERE `character_id` = @c), "
			+ "(SELECT COUNT(*) FROM `s9_character_documents` WHERE `character_id` = @c), "
			+ "(SELECT COUNT(*) FROM `s9_character_wallets` WHERE `character_id` = @c), "
			+ "(SELECT COUNT(*) FROM `s9_character_containers` WHERE `character_id` = @c), "
			+ "(SELECT COUNT(*) FROM `s9_character_items` WHERE `character_id` = @c), "
			+ "(SELECT COUNT(*) FROM `s9_character_fatigue` WHERE `character_id` = @c), "
			+ "(SELECT COUNT(*) FROM `s9_character_duel_records` WHERE `character_id` = @c), "
			+ "(SELECT COUNT(*) FROM `s9_account_assets` WHERE `account_id` = @a), "
			+ "(SELECT COUNT(*) FROM `s9_account_wallets` WHERE `account_id` = @a)");
		command.Parameters.AddWithValue("@c", characterId);
		command.Parameters.AddWithValue("@a", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			throw new MySqlStorageException("Legacy completion count query returned no row.");
		long[] counts = new long[12];
		for (int i = 0; i < counts.Length; i++) counts[i] = reader.GetInt64(i);
		return counts;
	}

	private static MySqlDomainException Incomplete(MySqlCharacter character, string reason) =>
		new("legacy_character_incomplete", "Character " + character.CharacterId
			+ " cannot be completed safely: " + reason + ".");
}
