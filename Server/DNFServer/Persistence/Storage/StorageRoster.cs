using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlAccountRoster(
	string AccountId, int BaseSlots, int ExtraSlots, int Capacity, ulong Revision, DateTime UpdatedAtUtc);

internal sealed record MySqlCharacter(
	int CharacterId, string AccountId, int SlotIndex, string Name, int Job, int GrowType, int Level,
	DateTime CreatedAtUtc, DateTime UpdatedAtUtc, ulong Revision);

internal sealed record MySqlFormerCharacterName(
	ulong HistoryId, string NameKey, string FormerName, int CharacterId, string AccountId,
	DateTime ReservedAtUtc, DateTime ExpiresAtUtc, DateTime CreatedAtUtc);

internal sealed record MySqlRosterOrder(
	ulong Revision, DateTime UpdatedAtUtc, IReadOnlyList<int> Ordinary, IReadOnlyDictionary<int, int> Favorites);

internal sealed record MySqlRosterSnapshot(
	MySqlAccount Account, MySqlAccountRoster Roster, IReadOnlyList<MySqlCharacter> Characters,
	MySqlRosterOrder Order, IReadOnlyList<MySqlCharacter> DisplayCharacters);

internal static partial class MySqlRosterRepository
{
	private const string CharacterSelect =
		"SELECT `character_id`, `account_id`, `slot_index`, `name`, `job`, `grow_type`, `level`, "
		+ "`created_at_utc`, `updated_at_utc`, `revision` FROM `s9_characters`";
	private const string RegistrySelect =
		"SELECT `name_key`, `display_name`, `state`, `character_id`, `expires_at_utc`, `updated_at_utc`, "
		+ "(`state` = 'active' OR `expires_at_utc` > UTC_TIMESTAMP(6)) AS `held` FROM `s9_character_names`";

	private sealed record NameRegistryEntry(
		string NameKey, string DisplayName, string State, int? CharacterId, DateTime? ExpiresAtUtc,
		DateTime UpdatedAtUtc, bool Held);

	public static async Task<MySqlRosterSnapshot> LoadRosterSnapshotAsync(
		MySqlConnectionFactory factory, string accountId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
		MySqlAccount account = await ReadAccountAsync(connection, transaction, accountId, cancellationToken).ConfigureAwait(false);
		if (account == null)
			throw RosterError("account_not_found", "Account does not exist.");
		MySqlAccountRoster roster = await ReadRosterAsync(connection, transaction, accountId, cancellationToken).ConfigureAwait(false);
		if (roster == null)
			throw RosterError("roster_not_found", "Account roster does not exist.");
		IReadOnlyList<MySqlCharacter> characters = await ReadCharactersAsync(
			connection, transaction, accountId, cancellationToken).ConfigureAwait(false);
		MySqlRosterOrder order = await ReadOrderAsync(connection, transaction, accountId, cancellationToken).ConfigureAwait(false);
		IReadOnlyList<MySqlCharacter> display = BuildDisplayRoster(characters, order);
		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return new MySqlRosterSnapshot(account, roster, characters, order, display);
	}

	public static async Task<MySqlCharacter> FindCharacterAsync(
		MySqlConnectionFactory factory, int characterId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		ValidateCharacterId(characterId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlCommand command = new MySqlCommand(CharacterSelect + " WHERE `character_id` = @id", connection);
		command.Parameters.AddWithValue("@id", characterId);
		return await ReadCharacterAsync(command, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<IReadOnlyList<MySqlFormerCharacterName>> GetFormerNamesAsync(
		MySqlConnectionFactory factory, int characterId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		ValidateCharacterId(characterId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlCommand command = new MySqlCommand(
			"SELECT `history_id`, `name_key`, `former_name`, `character_id`, `account_id`, "
			+ "`reserved_at_utc`, `expires_at_utc`, `created_at_utc` FROM `s9_former_character_names` "
			+ "WHERE `character_id` = @id ORDER BY `history_id`", connection);
		command.Parameters.AddWithValue("@id", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		var result = new List<MySqlFormerCharacterName>();
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
		{
			result.Add(new MySqlFormerCharacterName(
				reader.GetUInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4),
				Utc(reader.GetDateTime(5)), Utc(reader.GetDateTime(6)), Utc(reader.GetDateTime(7))));
		}
		return result;
	}

	public static async Task<bool> IsCharacterNameAvailableAsync(
		MySqlConnectionFactory factory, string name, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		if (!MySqlIdentityRules.TryNormalizeCharacterName(name, out _, out string key))
			return false;
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlCommand command = new MySqlCommand(
			"SELECT COUNT(*) FROM `s9_character_names` WHERE `name_key` = @key "
			+ "AND (`state` = 'active' OR `expires_at_utc` > UTC_TIMESTAMP(6))", connection);
		command.Parameters.AddWithValue("@key", key);
		long count = Convert.ToInt64(
			await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
		return count == 0;
	}

	public static async Task<MySqlAccountRoster> SetRosterExtraSlotsAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int extraSlots, ulong expectedRevision,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		MySqlAccount account = await LockAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		EnsureActive(account);
		MySqlAccountRoster roster = await LoadRosterForUpdateAsync(
			unitOfWork, accountId, cancellationToken).ConfigureAwait(false)
			?? throw RosterError("roster_not_found", "Account roster does not exist.");
		if (roster.Revision != expectedRevision)
			throw RosterError("roster_revision_conflict", "Account roster revision does not match.");
		MySqlIdentityRules.ExtraSlots(roster.BaseSlots, extraSlots);
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_account_roster` SET `extra_slots` = @extra, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `account_id` = @account", parameters =>
			{
				parameters.AddWithValue("@extra", extraSlots);
				parameters.AddWithValue("@account", accountId);
			}, cancellationToken).ConfigureAwait(false);
		return await LoadRosterForUpdateAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false)
			?? throw new InvalidOperationException("Updated roster disappeared in the transaction.");
	}

	public static async Task<MySqlCharacter> CreateCharacterAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string name, int job, int slotIndex, int growType = 0,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		name = MySqlIdentityRules.NormalizeCharacterName(name);
		string nameKey = MySqlIdentityRules.ComputeNameKey(name);
		if (job < 0 || job > ushort.MaxValue)
			throw new ArgumentOutOfRangeException(nameof(job), "job must be 0-65535.");
		if (growType < 0 || growType > byte.MaxValue)
			throw new ArgumentOutOfRangeException(nameof(growType), "growType must be 0-255.");
		if (!ModCareers.Available(job, growType & 15))
			throw RosterError("career_unavailable", "Career branch is not available in this build.");
		if (slotIndex < 0 || slotIndex > 99)
			throw new ArgumentOutOfRangeException(nameof(slotIndex), "slotIndex must be 0-99.");

		MySqlAccount account = await LockAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		EnsureActive(account);
		MySqlAccountRoster roster = await LoadRosterForUpdateAsync(
			unitOfWork, accountId, cancellationToken).ConfigureAwait(false)
			?? throw RosterError("roster_not_found", "Account roster does not exist.");
		if (slotIndex >= roster.Capacity)
			throw RosterError("slot_unavailable", "Character slot is outside the account capacity.");
		using (MySqlCommand occupied = unitOfWork.CreateCommand(
			"SELECT 1 FROM `s9_characters` WHERE `account_id` = @account AND `slot_index` = @slot FOR UPDATE"))
		{
			occupied.Parameters.AddWithValue("@account", accountId);
			occupied.Parameters.AddWithValue("@slot", slotIndex);
			if (await occupied.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) != null)
				throw RosterError("slot_occupied", "Character slot is already occupied.");
		}
		NameRegistryEntry existing = await LoadRegistryForUpdateAsync(unitOfWork, nameKey, cancellationToken).ConfigureAwait(false);
		if (existing != null && existing.Held)
			throw RosterError("name_taken", "Character name is already held.");

		long allocated;
		try
		{
			allocated = await MySqlSequences.AllocateOneAsync(
				unitOfWork, MySqlIdentityRules.CharacterSequenceScope, MySqlIdentityRules.CharacterSequenceName,
				MySqlIdentityRules.MaxCharacterId, cancellationToken).ConfigureAwait(false);
		}
		catch (MySqlSequenceExhaustedException ex)
		{
			throw new MySqlIdentityException("character_id_exhausted", "Character ID space is exhausted.", ex);
		}
		int characterId = checked((int)allocated);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_characters` (`character_id`, `account_id`, `slot_index`, `name`, `job`, `grow_type`, "
			+ "`level`, `created_at_utc`, `updated_at_utc`, `revision`) VALUES (@id, @account, @slot, @name, @job, "
			+ "@grow, 1, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), 1)", parameters =>
			{
				parameters.AddWithValue("@id", characterId);
				parameters.AddWithValue("@account", accountId);
				parameters.AddWithValue("@slot", slotIndex);
				parameters.AddWithValue("@name", name);
				parameters.AddWithValue("@job", job);
				parameters.AddWithValue("@grow", growType);
			}, cancellationToken).ConfigureAwait(false);
		await ClaimNewNameAsync(unitOfWork, nameKey, name, characterId, existing != null, cancellationToken)
			.ConfigureAwait(false);
		return await LoadCharacterForUpdateAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false)
			?? throw new InvalidOperationException("Created character disappeared in the transaction.");
	}

	public static async Task<MySqlCharacter> RenameCharacterIdentityAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, string expectedOldName, string newName,
		bool eligible, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		expectedOldName = MySqlIdentityRules.NormalizeCharacterName(expectedOldName);
		newName = MySqlIdentityRules.NormalizeCharacterName(newName);
		if (!eligible)
			throw RosterError("rename_not_eligible", "Caller did not prove the character's rename eligibility.");
		string newKey = MySqlIdentityRules.ComputeNameKey(newName);

		MySqlAccount account = await LockAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		EnsureActive(account);
		MySqlCharacter character = await LoadCharacterForUpdateAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
		if (character == null || !string.Equals(character.AccountId, accountId, StringComparison.Ordinal))
			throw RosterError("character_not_found", "Character does not exist on this account.");
		if (!string.Equals(character.Name, expectedOldName, StringComparison.Ordinal))
			throw RosterError("name_mismatch", "Expected old name does not match the stored character name.");
		using (MySqlCommand oldCommand = unitOfWork.CreateCommand(
			RegistrySelect + " WHERE `character_id` = @character FOR UPDATE"))
		{
			oldCommand.Parameters.AddWithValue("@character", characterId);
			NameRegistryEntry oldEntry = await ReadRegistryAsync(oldCommand, cancellationToken).ConfigureAwait(false);
			if (oldEntry == null || oldEntry.State != "active" || !oldEntry.Held)
				throw RosterError("name_registry_invalid", "Active character name registry row is missing or invalid.");
			if (string.Equals(oldEntry.NameKey, newKey, StringComparison.Ordinal))
				throw RosterError("name_taken", "Character name is already held.");
			string oldKey = oldEntry.NameKey;
			NameRegistryEntry newEntry = await LoadRegistryForUpdateAsync(unitOfWork, newKey, cancellationToken)
				.ConfigureAwait(false);
			if (newEntry != null && newEntry.Held)
				throw RosterError("name_taken", "Character name is already held.");

			int released = await unitOfWork.ExecuteAsync(
				"UPDATE `s9_character_names` SET `state` = 'reserved', `character_id` = NULL, "
				+ "`expires_at_utc` = TIMESTAMPADD(DAY, " + MySqlIdentityRules.FormerNameRetentionDays.ToString(CultureInfo.InvariantCulture)
				+ ", UTC_TIMESTAMP(6)), `updated_at_utc` = UTC_TIMESTAMP(6) "
				+ "WHERE `name_key` = @old AND `character_id` = @character AND `state` = 'active'", parameters =>
				{
					parameters.AddWithValue("@old", oldKey);
					parameters.AddWithValue("@character", characterId);
				}, cancellationToken).ConfigureAwait(false);
			if (released != 1)
				throw RosterError("name_registry_invalid", "Could not reserve the former character name.");
			DateTime reservedUntil = await ScalarDateTimeAsync(
				unitOfWork, "SELECT `expires_at_utc` FROM `s9_character_names` WHERE `name_key` = @old",
				("@old", oldKey), cancellationToken).ConfigureAwait(false);
			await ClaimNewNameAsync(unitOfWork, newKey, newName, characterId, newEntry != null, cancellationToken)
				.ConfigureAwait(false);
			await unitOfWork.ExecuteAsync(
				"UPDATE `s9_characters` SET `name` = @name, `updated_at_utc` = UTC_TIMESTAMP(6), "
				+ "`revision` = `revision` + 1 WHERE `character_id` = @character AND `account_id` = @account", parameters =>
				{
					parameters.AddWithValue("@name", newName);
					parameters.AddWithValue("@character", characterId);
					parameters.AddWithValue("@account", accountId);
				}, cancellationToken).ConfigureAwait(false);
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_former_character_names` (`name_key`, `former_name`, `character_id`, `account_id`, "
				+ "`reserved_at_utc`, `expires_at_utc`, `created_at_utc`) "
				+ "VALUES (@key, @oldName, @character, @account, UTC_TIMESTAMP(6), @expires, UTC_TIMESTAMP(6))", parameters =>
				{
					parameters.AddWithValue("@key", oldKey);
					parameters.AddWithValue("@oldName", character.Name);
					parameters.AddWithValue("@character", characterId);
					parameters.AddWithValue("@account", accountId);
					parameters.AddWithValue("@expires", reservedUntil);
				}, cancellationToken).ConfigureAwait(false);
		}
		return await LoadCharacterForUpdateAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false)
			?? throw new InvalidOperationException("Renamed character disappeared in the transaction.");
	}

	public static async Task<bool> DeleteCharacterIdentityAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		MySqlAccount account = await LockAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		EnsureActive(account);
		MySqlCharacter character = await LoadCharacterForUpdateAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
		if (character == null || !string.Equals(character.AccountId, accountId, StringComparison.Ordinal))
			return false;
		// Both delete entry points hold account -> character here, before changing
		// either the roster revision or any of the cascading children.
		await MySqlB5Repository.CheckCharacterDeletionAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
		if (await MySqlMailRepository.HasClaimableAttachmentsAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false))
			throw RosterError("character_mail_pending", "Claim outstanding attachments before deleting the character.");
		await unitOfWork.ExecuteAsync(
			"DELETE FROM `s9_roster_order_items` WHERE `character_id` = @character", parameters =>
				parameters.AddWithValue("@character", characterId), cancellationToken).ConfigureAwait(false);
		int orderRows = await unitOfWork.ExecuteAsync(
			"UPDATE `s9_roster_orders` SET `revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) "
			+ "WHERE `account_id` = @account", parameters =>
				parameters.AddWithValue("@account", accountId), cancellationToken).ConfigureAwait(false);
		if (orderRows > 1)
			throw new MySqlStorageException("Roster order revision update affected " + orderRows + " rows.");
		int deleted = await unitOfWork.ExecuteAsync(
			"DELETE FROM `s9_characters` WHERE `character_id` = @character AND `account_id` = @account", parameters =>
			{
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@account", accountId);
			}, cancellationToken).ConfigureAwait(false);
		if (deleted != 1)
			throw new MySqlStorageException("Character delete affected " + deleted + " rows.");
		return true;
	}

	public static async Task<MySqlRosterOrder> SetRosterOrderAsync(
		MySqlUnitOfWork unitOfWork, string accountId, ulong expectedRevision,
		IReadOnlyList<int> ordinary, IReadOnlyDictionary<int, int> favorites,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		if (ordinary == null)
			throw new ArgumentNullException(nameof(ordinary));
		if (favorites == null)
			throw new ArgumentNullException(nameof(favorites));
		MySqlAccount account = await LockAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		EnsureActive(account);
		MySqlAccountRoster roster = await LoadRosterForUpdateAsync(
			unitOfWork, accountId, cancellationToken).ConfigureAwait(false)
			?? throw RosterError("roster_not_found", "Account roster does not exist.");
		IReadOnlyList<MySqlCharacter> characters = await ReadCharactersForUpdateAsync(
			unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		var liveIds = characters.Select(c => c.CharacterId).ToHashSet();
		if (ordinary.Any(id => id <= 0) || ordinary.Distinct().Count() != ordinary.Count)
			throw RosterError("roster_order_invalid", "Ordinary order contains invalid or duplicate character IDs.");
		if (favorites.Any(p => p.Key < 1 || p.Key > roster.Capacity || p.Value <= 0)
			|| favorites.Values.Distinct().Count() != favorites.Count)
			throw RosterError("roster_order_invalid", "Favorite order contains an invalid slot or duplicate character ID.");
		var savedIds = new HashSet<int>(ordinary);
		foreach (int id in favorites.Values)
		{
			if (!savedIds.Add(id))
				throw RosterError("roster_order_invalid", "A character appears in both order namespaces.");
		}
		if (!savedIds.SetEquals(liveIds))
			throw RosterError("roster_order_invalid", "Roster order must include every live character exactly once.");

		ulong currentRevision = await LoadOrderRevisionForUpdateAsync(
			unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		if (currentRevision != expectedRevision)
			throw RosterError("roster_order_conflict", "Roster order revision does not match.");
		if (currentRevision == 0)
		{
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_roster_orders` (`account_id`, `revision`, `updated_at_utc`) "
				+ "VALUES (@account, 1, UTC_TIMESTAMP(6))", parameters =>
					parameters.AddWithValue("@account", accountId), cancellationToken).ConfigureAwait(false);
		}
		else
		{
			int updated = await unitOfWork.ExecuteAsync(
				"UPDATE `s9_roster_orders` SET `revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) "
				+ "WHERE `account_id` = @account", parameters =>
					parameters.AddWithValue("@account", accountId), cancellationToken).ConfigureAwait(false);
			if (updated != 1)
				throw RosterError("roster_order_conflict", "Roster order changed concurrently.");
		}
		await unitOfWork.ExecuteAsync(
			"DELETE FROM `s9_roster_order_items` WHERE `account_id` = @account", parameters =>
				parameters.AddWithValue("@account", accountId), cancellationToken).ConfigureAwait(false);
		for (int index = 0; index < ordinary.Count; index++)
		{
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_roster_order_items` (`account_id`, `list_type`, `position`, `character_id`) "
				+ "VALUES (@account, 'ordinary', @position, @character)", parameters =>
				{
					parameters.AddWithValue("@account", accountId);
					parameters.AddWithValue("@position", index);
					parameters.AddWithValue("@character", ordinary[index]);
				}, cancellationToken).ConfigureAwait(false);
		}
		foreach (var favorite in favorites.OrderBy(p => p.Key))
		{
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_roster_order_items` (`account_id`, `list_type`, `position`, `character_id`) "
				+ "VALUES (@account, 'favorite', @position, @character)", parameters =>
				{
					parameters.AddWithValue("@account", accountId);
					parameters.AddWithValue("@position", favorite.Key);
					parameters.AddWithValue("@character", favorite.Value);
				}, cancellationToken).ConfigureAwait(false);
		}
		DateTime updatedAt = await ScalarDateTimeAsync(
			unitOfWork, "SELECT `updated_at_utc` FROM `s9_roster_orders` WHERE `account_id` = @account",
			("@account", accountId), cancellationToken).ConfigureAwait(false);
		return new MySqlRosterOrder(
			checked(expectedRevision + 1), updatedAt, ordinary.ToArray(),
			favorites.OrderBy(p => p.Key).ToDictionary(p => p.Key, p => p.Value));
	}

	private static async Task<MySqlAccount> LockAccountAsync(
		MySqlUnitOfWork unitOfWork, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id`, `created_at_utc`, `updated_at_utc`, `password_hash`, `status`, `revision` "
			+ "FROM `s9_accounts` WHERE `account_id` = @account FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			throw RosterError("account_not_found", "Account does not exist.");
		return new MySqlAccount(
			reader.GetString(0), Utc(reader.GetDateTime(1)), Utc(reader.GetDateTime(2)),
			reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetUInt64(5));
	}

	private static void EnsureActive(MySqlAccount account)
	{
		if (!string.Equals(account.Status, "active", StringComparison.Ordinal))
			throw RosterError("account_disabled", "Account is disabled.");
	}

	private static async Task<MySqlAccountRoster> LoadRosterForUpdateAsync(
		MySqlUnitOfWork unitOfWork, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id`, `base_slots`, `extra_slots`, `revision`, `updated_at_utc` "
			+ "FROM `s9_account_roster` WHERE `account_id` = @account FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		int baseSlots = reader.GetInt32(1);
		int extraSlots = reader.GetInt32(2);
		return new MySqlAccountRoster(
			reader.GetString(0), baseSlots, extraSlots, baseSlots + extraSlots, reader.GetUInt64(3),
			Utc(reader.GetDateTime(4)));
	}

	private static async Task<MySqlCharacter> LoadCharacterForUpdateAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(CharacterSelect + " WHERE `character_id` = @id FOR UPDATE");
		command.Parameters.AddWithValue("@id", characterId);
		return await ReadCharacterAsync(command, cancellationToken).ConfigureAwait(false);
	}

	private static async Task<IReadOnlyList<MySqlCharacter>> ReadCharactersForUpdateAsync(
		MySqlUnitOfWork unitOfWork, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			CharacterSelect + " WHERE `account_id` = @account ORDER BY `slot_index`, `character_id` FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		var result = new List<MySqlCharacter>();
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			result.Add(MapCharacter(reader));
		return result;
	}

	private static async Task<NameRegistryEntry> LoadRegistryForUpdateAsync(
		MySqlUnitOfWork unitOfWork, string nameKey, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(RegistrySelect + " WHERE `name_key` = @key FOR UPDATE");
		command.Parameters.AddWithValue("@key", nameKey);
		return await ReadRegistryAsync(command, cancellationToken).ConfigureAwait(false);
	}

	private static async Task<NameRegistryEntry> ReadRegistryAsync(
		MySqlCommand command, CancellationToken cancellationToken)
	{
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new NameRegistryEntry(
			reader.GetString(0), reader.GetString(1), reader.GetString(2),
			reader.IsDBNull(3) ? null : reader.GetInt32(3),
			reader.IsDBNull(4) ? null : Utc(reader.GetDateTime(4)), Utc(reader.GetDateTime(5)),
			Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture) != 0);
	}

	private static async Task ClaimNewNameAsync(
		MySqlUnitOfWork unitOfWork, string nameKey, string displayName, int characterId,
		bool replacingExpired, CancellationToken cancellationToken)
	{
		if (replacingExpired)
		{
			int updated = await unitOfWork.ExecuteAsync(
				"UPDATE `s9_character_names` SET `display_name` = @name, `state` = 'active', "
				+ "`character_id` = @character, `expires_at_utc` = NULL, `updated_at_utc` = UTC_TIMESTAMP(6) "
				+ "WHERE `name_key` = @key AND `state` = 'reserved' AND `expires_at_utc` <= UTC_TIMESTAMP(6)", parameters =>
				{
					parameters.AddWithValue("@name", displayName);
					parameters.AddWithValue("@character", characterId);
					parameters.AddWithValue("@key", nameKey);
				}, cancellationToken).ConfigureAwait(false);
			if (updated != 1)
				throw RosterError("name_taken", "Expired name reservation was claimed concurrently.");
			return;
		}
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_character_names` (`name_key`, `display_name`, `state`, `character_id`, "
			+ "`expires_at_utc`, `updated_at_utc`) VALUES (@key, @name, 'active', @character, NULL, UTC_TIMESTAMP(6))",
			parameters =>
			{
				parameters.AddWithValue("@key", nameKey);
				parameters.AddWithValue("@name", displayName);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
	}

	private static async Task<ulong> LoadOrderRevisionForUpdateAsync(
		MySqlUnitOfWork unitOfWork, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `revision` FROM `s9_roster_orders` WHERE `account_id` = @account FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		object value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return value == null || value == DBNull.Value
			? 0
			: Convert.ToUInt64(value, CultureInfo.InvariantCulture);
	}

	private static async Task<MySqlAccount> ReadAccountAsync(
		MySqlConnection connection, MySqlTransaction transaction, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `account_id`, `created_at_utc`, `updated_at_utc`, `password_hash`, `status`, `revision` "
			+ "FROM `s9_accounts` WHERE `account_id` = @account", connection, transaction);
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlAccount(
			reader.GetString(0), Utc(reader.GetDateTime(1)), Utc(reader.GetDateTime(2)),
			reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetUInt64(5));
	}

	private static async Task<MySqlAccountRoster> ReadRosterAsync(
		MySqlConnection connection, MySqlTransaction transaction, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `account_id`, `base_slots`, `extra_slots`, `revision`, `updated_at_utc` "
			+ "FROM `s9_account_roster` WHERE `account_id` = @account", connection, transaction);
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		int baseSlots = reader.GetInt32(1);
		int extraSlots = reader.GetInt32(2);
		return new MySqlAccountRoster(
			reader.GetString(0), baseSlots, extraSlots, baseSlots + extraSlots, reader.GetUInt64(3),
			Utc(reader.GetDateTime(4)));
	}

	private static async Task<IReadOnlyList<MySqlCharacter>> ReadCharactersAsync(
		MySqlConnection connection, MySqlTransaction transaction, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			CharacterSelect + " WHERE `account_id` = @account ORDER BY `slot_index`, `character_id`", connection, transaction);
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		var result = new List<MySqlCharacter>();
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			result.Add(MapCharacter(reader));
		return result;
	}

	private static async Task<MySqlCharacter> ReadCharacterAsync(MySqlCommand command, CancellationToken cancellationToken)
	{
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapCharacter(reader);
	}

	private static MySqlCharacter MapCharacter(MySqlDataReader reader)
	{
		return new MySqlCharacter(
			reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), reader.GetInt32(4),
			reader.GetInt32(5), reader.GetInt32(6), Utc(reader.GetDateTime(7)), Utc(reader.GetDateTime(8)),
			reader.GetUInt64(9));
	}

	private static async Task<MySqlRosterOrder> ReadOrderAsync(
		MySqlConnection connection, MySqlTransaction transaction, string accountId, CancellationToken cancellationToken)
	{
		ulong revision;
		DateTime updatedAt;
		using (MySqlCommand header = new MySqlCommand(
			"SELECT `revision`, `updated_at_utc` FROM `s9_roster_orders` WHERE `account_id` = @account",
			connection, transaction))
		{
			header.Parameters.AddWithValue("@account", accountId);
			using MySqlDataReader reader = await header.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				return null;
			revision = reader.GetUInt64(0);
			updatedAt = Utc(reader.GetDateTime(1));
		}
		using var items = new MySqlCommand(
			"SELECT `list_type`, `position`, `character_id` FROM `s9_roster_order_items` "
			+ "WHERE `account_id` = @account ORDER BY `list_type`, `position`", connection, transaction);
		items.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader itemReader = await items.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		var ordinary = new List<(int Position, int CharacterId)>();
		var favorites = new Dictionary<int, int>();
		while (await itemReader.ReadAsync(cancellationToken).ConfigureAwait(false))
		{
			string type = itemReader.GetString(0);
			int position = itemReader.GetInt32(1);
			int characterId = itemReader.GetInt32(2);
			if (type == "ordinary")
				ordinary.Add((position, characterId));
			else
				favorites[position] = characterId;
		}
		ordinary.Sort((a, b) => a.Position.CompareTo(b.Position));
		return new MySqlRosterOrder(
			revision, updatedAt, ordinary.Select(p => p.CharacterId).ToArray(), favorites);
	}

	private static IReadOnlyList<MySqlCharacter> BuildDisplayRoster(
		IReadOnlyList<MySqlCharacter> characters, MySqlRosterOrder order)
	{
		if (order == null)
			return characters.OrderBy(c => c.SlotIndex).ThenBy(c => c.CharacterId).ToList();
		var ranks = new Dictionary<int, int>();
		for (int index = 0; index < order.Ordinary.Count; index++)
			ranks[order.Ordinary[index]] = index;
		var favorites = order.Favorites.Values.ToHashSet();
		return characters
			.OrderBy(c => favorites.Contains(c.CharacterId)
				? int.MaxValue
				: ranks.TryGetValue(c.CharacterId, out int rank) ? rank : int.MaxValue - 1)
			.ThenBy(c => c.SlotIndex)
			.ThenBy(c => c.CharacterId)
			.ToList();
	}

	private static async Task<DateTime> ScalarDateTimeAsync(
		MySqlUnitOfWork unitOfWork, string sql, (string Name, object Value) parameter, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(sql);
		command.Parameters.AddWithValue(parameter.Name, parameter.Value);
		object value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return Utc(Convert.ToDateTime(value, CultureInfo.InvariantCulture));
	}

	private static void ValidateCharacterId(int characterId)
	{
		if (characterId < 1 || characterId > MySqlIdentityRules.MaxCharacterId)
			throw new ArgumentOutOfRangeException(nameof(characterId), "characterId must be 1-65535.");
	}

	private static DateTime Utc(DateTime value)
	{
		return DateTime.SpecifyKind(value, DateTimeKind.Utc);
	}

	private static MySqlIdentityException RosterError(string code, string message)
	{
		return new MySqlIdentityException(code, message);
	}
}
