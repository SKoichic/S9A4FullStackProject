using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlSessionSnapshot(
	MySqlCharacter Character,
	MySqlCharacterB2Snapshot B2,
	MySqlCharacterAssetSnapshot B3,
	IReadOnlyList<MySqlCharacterPet> Pets,
	MySqlMailboxSnapshot Mailbox,
	MySqlSocialSnapshot Social,
	MySqlCharacterFatigue Fatigue,
	MySqlCharacterDuelRecord Duel,
	IReadOnlyDictionary<string, bool> AccountTutorialFlags,
	MySqlAdventureGroup AdventureGroup,
	IReadOnlyList<MySqlCharacterCounter> Counters,
	long SelectedAtUnix);

// Selection and exit are the MySQL replacements for op4 / op7 / op3 persistence.
// The write phase runs in one fenced unit of work; the readback snapshot is
// assembled from domain repositories after commit so a failed write never
// publishes a session.
internal sealed partial class StorageRuntime
{
	internal const string LastPublicTownDocumentKey = "last_public_town";

	public async Task<MySqlSessionSnapshot> SelectCharacterAsync(
		string account, int characterId, DateTimeOffset? now = null, CancellationToken cancellationToken = default)
	{
		DateTimeOffset at = now ?? DateTimeOffset.UtcNow;
		await using (MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false))
		{
			MySqlCharacter character = await LockSelectableCharacterAsync(uow, account, characterId, cancellationToken)
				.ConfigureAwait(false);
			MySqlCharacterGrowthResult growth = await MySqlB2Repository.CorrectGrowthAsync(
				uow, account, characterId, 0, cancellationToken).ConfigureAwait(false);
			if (growth.LevelChanged)
				character = growth.Character;
			await MySqlB6Repository.EnsureFatigueAsync(uow, account, characterId, at, cancellationToken).ConfigureAwait(false);
			await MySqlB6Repository.RecordAdventureLoginDayAsync(uow, account, at, cancellationToken).ConfigureAwait(false);
			try
			{
				await MySqlB6Repository.GrantGuideQuestRewardAsync(uow, account, characterId, cancellationToken)
					.ConfigureAwait(false);
			}
			catch (MySqlDomainException ex) when (ex.Code == "inventory_full")
			{
				// A full inventory keeps the guide reward pending; it never blocks selection.
			}
			if (character.Level >= 100)
			{
				await MySqlB6Repository.EnsureLevel100MailAsync(uow, account, character, cancellationToken)
					.ConfigureAwait(false);
			}
			await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
		}
		return await LoadSessionSnapshotAsync(account, characterId, at, cancellationToken).ConfigureAwait(false);
	}

	public async Task<MySqlCharacterStateData> SaveCharacterExitAsync(
		string account, int characterId, uint townId, uint areaId, int x, int y, byte dir,
		DateTimeOffset? now = null, CancellationToken cancellationToken = default, string? lastPublicTownJson = null)
	{
		if (characterId < 1 || characterId > MySqlIdentityRules.MaxCharacterId)
			throw new ArgumentOutOfRangeException(nameof(characterId));
		if (townId > int.MaxValue || areaId > int.MaxValue)
			throw new ArgumentOutOfRangeException(nameof(townId));
		if (x < short.MinValue || x > short.MaxValue || y < short.MinValue || y > short.MaxValue)
			throw new ArgumentOutOfRangeException(nameof(x));
		_ = now;
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		ulong stateRevision = await LockCharacterStateRevisionAsync(uow, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterStateData saved = await MySqlB2Repository.SavePositionAsync(
			uow, account, characterId, stateRevision, townId, areaId, x, y, cancellationToken).ConfigureAwait(false);
		ulong documentRevision = await LockDocumentRevisionAsync(uow, characterId, LastPublicTownDocumentKey, cancellationToken)
			.ConfigureAwait(false);
		string body = lastPublicTownJson;
		if (body == null)
		{
			body = "{\"Town\":" + townId.ToString(CultureInfo.InvariantCulture)
				+ ",\"Area\":" + areaId.ToString(CultureInfo.InvariantCulture)
				+ ",\"X\":" + x.ToString(CultureInfo.InvariantCulture)
				+ ",\"Y\":" + y.ToString(CultureInfo.InvariantCulture)
				+ ",\"Dir\":" + dir.ToString(CultureInfo.InvariantCulture) + "}";
		}
		else
		{
			try
			{
				using JsonDocument parsed = JsonDocument.Parse(body);
				if (parsed.RootElement.ValueKind != JsonValueKind.Object)
					throw new FormatException("last_public_town must be a JSON object.");
				int bytes = Encoding.UTF8.GetByteCount(body);
				if (bytes == 0 || bytes > MySqlB2Repository.MaxDocumentBytes)
					throw new FormatException("last_public_town document is too large.");
			}
			catch (JsonException ex)
			{
				throw new MySqlDomainException("document_invalid", "last_public_town is not valid JSON.", ex);
			}
		}
		await MySqlB2Repository.SaveDocumentAsync(uow, account, characterId, LastPublicTownDocumentKey, 1, body,
			documentRevision, cancellationToken).ConfigureAwait(false);
		await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
		return saved;
	}

	public async Task<MySqlSessionSnapshot> LoadSessionSnapshotAsync(
		string account, int characterId, DateTimeOffset? now = null, CancellationToken cancellationToken = default)
	{
		DateTimeOffset at = now ?? DateTimeOffset.UtcNow;
		MySqlCharacterB2Snapshot b2 = await MySqlB2Repository.LoadCharacterStateAsync(
			Factory, account, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterAssetSnapshot b3 = await MySqlB3Repository.LoadCharacterAssetsAsync(
			Factory, account, characterId, cancellationToken).ConfigureAwait(false);
		IReadOnlyList<MySqlCharacterPet> pets = await MySqlB3Repository.LoadCharacterPetsAsync(
			Factory, account, characterId, cancellationToken).ConfigureAwait(false);
		MySqlMailboxSnapshot mailbox = await MySqlMailRepository.LoadMailboxAsync(
			Factory, account, characterId, at.ToUnixTimeSeconds(), false, cancellationToken).ConfigureAwait(false);
		MySqlSocialSnapshot social = await MySqlB5Repository.LoadSocialSnapshotAsync(
			Factory, account, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterFatigue fatigue = await MySqlB6Repository.LoadFatigueAsync(
			Factory, account, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterDuelRecord duel = await MySqlB6Repository.LoadDuelRecordAsync(
			Factory, account, characterId, cancellationToken).ConfigureAwait(false);
		IReadOnlyDictionary<string, bool> tutorial = await MySqlB6Repository.LoadAccountTutorialFlagsAsync(
			Factory, account, cancellationToken).ConfigureAwait(false);
		MySqlAdventureGroup adventure = await MySqlB6Repository.LoadAdventureGroupAsync(
			Factory, account, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlDomainException("adventure_group_missing", "Adventure group has not been initialized.");
		IReadOnlyList<MySqlCharacterCounter> counters = await MySqlB6Repository.LoadCountersAsync(
			Factory, account, characterId, cancellationToken).ConfigureAwait(false);
		return new MySqlSessionSnapshot(b2.Character, b2, b3, pets, mailbox, social, fatigue, duel, tutorial,
			adventure, counters, at.ToUnixTimeSeconds());
	}

	private static async Task<MySqlCharacter> LockSelectableCharacterAsync(
		MySqlUnitOfWork unitOfWork, string account, int characterId, CancellationToken cancellationToken)
	{
		account = MySqlIdentityRules.AccountId(account);
		using (MySqlCommand accountCommand = unitOfWork.CreateCommand(
			"SELECT `status` FROM `s9_accounts` WHERE `account_id` = @account FOR UPDATE"))
		{
			accountCommand.Parameters.AddWithValue("@account", account);
			object? status = await accountCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
			if (status == null || status == DBNull.Value)
				throw new MySqlDomainException("account_not_found", "Account does not exist.");
			if (!string.Equals(Convert.ToString(status, CultureInfo.InvariantCulture), "active", StringComparison.Ordinal))
				throw new MySqlDomainException("account_disabled", "Account is disabled.");
		}
		using (MySqlCommand banCommand = unitOfWork.CreateCommand(
			"SELECT COUNT(*) FROM `s9_account_bans` WHERE `account_id` = @account "
			+ "AND `revoked_at_utc` IS NULL AND `starts_at_utc` <= UTC_TIMESTAMP(6) "
			+ "AND (`expires_at_utc` IS NULL OR `expires_at_utc` > UTC_TIMESTAMP(6))"))
		{
			banCommand.Parameters.AddWithValue("@account", account);
			long banned = Convert.ToInt64(await banCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
				CultureInfo.InvariantCulture);
			if (banned > 0)
				throw new MySqlDomainException("account_banned", "Account is banned.");
		}
		MySqlCharacter character;
		using (MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `account_id`, `slot_index`, `name`, `job`, `grow_type`, `level`, "
			+ "`created_at_utc`, `updated_at_utc`, `revision` FROM `s9_characters` "
			+ "WHERE `character_id` = @character FOR UPDATE"))
		{
			command.Parameters.AddWithValue("@character", characterId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				throw new MySqlDomainException("character_not_found", "Character does not exist.");
			character = new MySqlCharacter(
				reader.GetInt32(0), reader.GetString(1),
				Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture), reader.GetString(3),
				Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
				Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture),
				Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture),
				DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc),
				DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc), reader.GetUInt64(9));
		}
		if (!string.Equals(character.AccountId, account, StringComparison.Ordinal))
			throw new MySqlDomainException("character_not_found", "Character does not belong to this account.");
		var row = new CharRow(character.CharacterId, character.AccountId, character.SlotIndex, character.Name,
			character.Level, character.Job,
			"{\"grow_type\":" + character.GrowType.ToString(CultureInfo.InvariantCulture) + "}");
		if (!ModCareers.CanEnter(row))
			throw new MySqlDomainException("character_career_unavailable", "Character career cannot enter the game.");
		return character;
	}

	private static async Task<ulong> LockCharacterStateRevisionAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `revision` FROM `s9_character_state` WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		if (value == null || value == DBNull.Value)
			throw new MySqlDomainException("character_state_incomplete", "Character state has not been initialized for B2.");
		return Convert.ToUInt64(value, CultureInfo.InvariantCulture);
	}

	private static async Task<ulong> LockDocumentRevisionAsync(
		MySqlUnitOfWork unitOfWork, int characterId, string docKey, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `revision` FROM `s9_character_documents` WHERE `character_id` = @character AND `doc_key` = @key FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		command.Parameters.AddWithValue("@key", docKey);
		object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return value == null || value == DBNull.Value ? 0UL : Convert.ToUInt64(value, CultureInfo.InvariantCulture);
	}
}
