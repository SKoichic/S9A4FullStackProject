using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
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
	long SelectedAtUnix,
	IReadOnlyList<string> LegacyRewardReceipts);

// Selection and exit are the MySQL replacements for op4 / op7 / op3 persistence.
// The write phase runs in one fenced unit of work; the readback snapshot is
// assembled from domain repositories after commit so a failed write never
// publishes a session.
internal sealed partial class StorageRuntime
{
	internal const string LastPublicTownDocumentKey = TownResume.Key;
	internal const int EntryQuestId = 3145;

	public async Task<MySqlSessionSnapshot> AcceptEntryQuestAsync(
		MySqlSessionSnapshot selected, CancellationToken cancellationToken = default)
	{
		await using var uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		var next = await MySqlB2Repository.AcceptQuestAsync(uow, selected.B2, EntryQuestId, cancellationToken)
			.ConfigureAwait(false);
		await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
		return selected with { B2 = next };
	}

	internal async Task<MySqlSessionSnapshot> SetTutorialFinishedAsync(
		MySqlSessionSnapshot selected, bool finished, CancellationToken cancellationToken = default)
	{
		await using var uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		MySqlCharacterStateData state = await MySqlB2Repository.SetTutorialFinishedAsync(
			uow, selected.Character.AccountId, selected.Character.CharacterId,
			selected.B2.State.Revision, finished, cancellationToken).ConfigureAwait(false);
		await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
		return selected with { B2 = selected.B2 with { State = state } };
	}

	public async Task<MySqlSessionSnapshot> AbandonEntryQuestAsync(
		MySqlSessionSnapshot selected, CancellationToken cancellationToken = default)
	{
		await using var uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		var next = await MySqlB2Repository.AbandonEntryQuestAsync(
			uow, selected.B2, EntryQuestId, cancellationToken).ConfigureAwait(false);
		next = await SetEntryProgressAsync(uow, next, false, cancellationToken).ConfigureAwait(false);
		await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
		return selected with { B2 = next };
	}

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

	// Compare against the state actually selected, not the latest revisions
	// re-read at disconnect. A room/instance is never a public resume point.
	public async Task<MySqlCharacterStateData> SaveCharacterExitAsync(
		MySqlCharacterB2Snapshot expected, uint townId, uint areaId, int x, int y,
		TownResume? confirmedPublicTown, CancellationToken cancellationToken = default)
	{
		string account = expected.Character.AccountId;
		int characterId = expected.Character.CharacterId;
		if (expected.State.CharacterId != characterId || x is < 0 or > short.MaxValue || y is < 0 or > short.MaxValue)
			throw new MySqlDomainException("position_invalid", "Invalid character exit position.");
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		MySqlCharacterStateData saved = await MySqlB2Repository.SavePositionAsync(
			uow, account, characterId, expected.State.Revision, townId, areaId, x, y, cancellationToken).ConfigureAwait(false);
		if (confirmedPublicTown is {} town)
		{
			if (!town.ValidPublicPoint(expected.Character.Level))
				throw new MySqlDomainException("public_town_invalid", "Not a valid public resume point.");
			expected.Documents.TryGetValue(LastPublicTownDocumentKey, out var previous);
			if (previous != null && previous.FormatVersion != 1)
				throw new MySqlDomainException("document_version_unsupported", "Unknown town document version.");
			JsonObject body = previous == null ? new JsonObject() : JsonNode.Parse(previous.BodyJson) as JsonObject
				?? throw new MySqlDomainException("document_invalid", "Invalid town document.");
			// Only replace known fields. Future extensions are not owned by the town view.
			var fields = JsonSerializer.SerializeToNode(town)!.AsObject();
			bool changed = false;
			foreach (var field in fields)
			{
				if (JsonNode.DeepEquals(body[field.Key], field.Value)) continue;
				body[field.Key] = field.Value?.DeepClone();
				changed = true;
			}
			if (changed)
				await MySqlB2Repository.SaveDocumentAsync(uow, account, characterId, LastPublicTownDocumentKey, 1,
					body.ToJsonString(), previous?.Revision ?? 0, cancellationToken).ConfigureAwait(false);
		}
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
		IReadOnlyList<string> legacyReceipts = await MySqlB6Repository.LoadLegacyRewardReceiptKeysAsync(
			Factory, account, characterId, cancellationToken).ConfigureAwait(false);
		return new MySqlSessionSnapshot(b2.Character, b2, b3, pets, mailbox, social, fatigue, duel, tutorial,
			adventure, counters, at.ToUnixTimeSeconds(), legacyReceipts);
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
}
