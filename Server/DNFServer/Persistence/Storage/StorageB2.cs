using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlCharacterGrowth(
	int CharacterId, ulong Exp, ulong Revision, DateTime UpdatedAtUtc);

internal sealed record MySqlCharacterStateData(
	int CharacterId, int SchemaVersion, ulong Revision, uint TownId, uint AreaId, int PosX, int PosY,
	bool TutorialFinished, uint SpSpent, DateTime UpdatedAtUtc);

internal sealed record MySqlCharacterSkill(
	string SkillSet, int SkillId, int Level, int SlotIndex);

internal sealed record MySqlCharacterQuest(
	string QuestState, int QuestId, int Position);

internal sealed record MySqlCharacterDocument(
	string DocKey, int FormatVersion, string BodyJson, ulong Revision, DateTime UpdatedAtUtc);

internal sealed record MySqlAccountDocument(
	string AccountId, string DocKey, int FormatVersion, string BodyJson, ulong Revision, DateTime UpdatedAtUtc);

internal sealed record MySqlCharacterGrowthResult(
	MySqlCharacter Character, MySqlCharacterGrowth Growth, bool LevelChanged);

internal sealed record MySqlCharacterB2Snapshot(
	MySqlCharacter Character, MySqlCharacterGrowth Growth, MySqlCharacterStateData State,
	IReadOnlyList<MySqlCharacterSkill> Skills, IReadOnlyList<MySqlCharacterQuest> Quests,
	IReadOnlyDictionary<string, MySqlCharacterDocument> Documents);

// B2 owns growth, position, tutorial, skills, quests and versioned personal documents.
// Writes always lock account -> character -> B2 rows in the caller's fenced UoW.
internal static class MySqlB2Repository
{
	internal const uint InitialTownId = 38;
	internal const uint InitialAreaId = 0;
	internal const int InitialPosX = 1677;
	internal const int InitialPosY = 222;
	internal const int MaxLevel = 100;
	internal const int MaxDocumentBytes = 1024 * 1024;
	internal const int MaxQuests = 5000;
	internal const int MaxSkills = 512;

	internal static int LevelForExp(ulong exp)
	{
		int level = 1;
		while (level < MaxLevel && CharStore.TotalExpForLevel(level + 1) <= exp)
			level++;
		return level;
	}

	public static async Task InitializeCharacterAsync(
		MySqlUnitOfWork unitOfWork, MySqlCharacter character, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (character == null)
			throw new ArgumentNullException(nameof(character));
		ValidateCharacter(character);
		ulong exp = CharStore.TotalExpForLevel(character.Level);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_character_growth` (`character_id`, `exp`, `revision`, `updated_at_utc`) "
			+ "VALUES (@character, @exp, 1, UTC_TIMESTAMP(6))", parameters =>
			{
				parameters.AddWithValue("@character", character.CharacterId);
				parameters.AddWithValue("@exp", exp);
			}, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_character_state` (`character_id`, `schema_version`, `revision`, `town_id`, `area_id`, "
			+ "`pos_x`, `pos_y`, `tutorial_finished`, `sp_spent`, `updated_at_utc`) "
			+ "VALUES (@character, 1, 1, @town, @area, @x, @y, 0, 0, UTC_TIMESTAMP(6))", parameters =>
			{
				parameters.AddWithValue("@character", character.CharacterId);
				parameters.AddWithValue("@town", InitialTownId);
				parameters.AddWithValue("@area", InitialAreaId);
				parameters.AddWithValue("@x", InitialPosX);
				parameters.AddWithValue("@y", InitialPosY);
			}, cancellationToken).ConfigureAwait(false);
		int[][] initialSkills = SkillBranches.Initial((byte)character.GrowType, character.Level, character.Job);
		var seenIds = new HashSet<int>();
		var seenSlots = new HashSet<int>();
		foreach (int[] row in initialSkills)
		{
			if (row == null || row.Length != 3 || row[0] <= 0 || row[1] <= 0 || row[2] < 0 || row[2] > 255)
				throw new InvalidDataException("Initial skill table produced an invalid row.");
			if (!seenIds.Add(row[0]) || !seenSlots.Add(row[2]))
				throw new InvalidDataException("Initial skill table contains duplicate skill IDs or slots.");
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_character_skills` (`character_id`, `skill_set`, `skill_id`, `level`, `slot_index`) "
				+ "VALUES (@character, 'normal', @skill, @level, @slot)", parameters =>
				{
					parameters.AddWithValue("@character", character.CharacterId);
					parameters.AddWithValue("@skill", row[0]);
					parameters.AddWithValue("@level", row[1]);
					parameters.AddWithValue("@slot", row[2]);
				}, cancellationToken).ConfigureAwait(false);
		}
	}

	public static async Task<MySqlCharacterB2Snapshot> LoadCharacterStateAsync(
		MySqlConnectionFactory factory, string accountId, int characterId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
		MySqlCharacter character = await ReadCharacterAsync(connection, transaction, accountId, characterId, false, cancellationToken)
			.ConfigureAwait(false);
		if (character == null)
			throw Error("character_not_found", "Character does not exist on this account.");
		MySqlCharacterGrowth growth = await ReadGrowthAsync(connection, transaction, characterId, false, cancellationToken)
			.ConfigureAwait(false);
		MySqlCharacterStateData state = await ReadStateAsync(connection, transaction, characterId, false, cancellationToken)
			.ConfigureAwait(false);
		if (growth == null || state == null)
			throw Error("character_state_incomplete", "Character gameplay state has not been initialized for B2.");
		IReadOnlyList<MySqlCharacterSkill> skills = await ReadSkillsAsync(connection, transaction, characterId, cancellationToken)
			.ConfigureAwait(false);
		IReadOnlyList<MySqlCharacterQuest> quests = await ReadQuestsAsync(connection, transaction, characterId, cancellationToken)
			.ConfigureAwait(false);
		IReadOnlyDictionary<string, MySqlCharacterDocument> documents =
			await ReadDocumentsAsync(connection, transaction, characterId, cancellationToken).ConfigureAwait(false);
		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return new MySqlCharacterB2Snapshot(character, growth, state, skills, quests, documents);
	}

	public static async Task<MySqlCharacterDocument> LoadDocumentAsync(
		MySqlConnectionFactory factory, string accountId, int characterId, string docKey,
		CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		docKey = MySqlStorageValidation.AsciiToken(docKey, nameof(docKey), 64);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		MySqlCharacter character = await ReadCharacterAsync(connection, null, accountId, characterId, false, cancellationToken)
			.ConfigureAwait(false);
		if (character == null)
			throw Error("character_not_found", "Character does not exist on this account.");
		using MySqlCommand command = new MySqlCommand(
			"SELECT `doc_key`, `format_version`, CAST(`body` AS CHAR), `revision`, `updated_at_utc` "
			+ "FROM `s9_character_documents` WHERE `character_id` = @character AND `doc_key` = @key", connection);
		command.Parameters.AddWithValue("@character", characterId);
		command.Parameters.AddWithValue("@key", docKey);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapDocument(reader);
	}

	public static async Task<MySqlAccountDocument> LoadAccountDocumentAsync(
		MySqlConnectionFactory factory, string accountId, string docKey, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		docKey = MySqlStorageValidation.AsciiToken(docKey, nameof(docKey), 64);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlCommand command = new MySqlCommand(
			"SELECT `doc_key`, `format_version`, CAST(`body` AS CHAR), `revision`, `updated_at_utc` "
			+ "FROM `s9_account_documents` WHERE `account_id` = @account AND `doc_key` = @key", connection);
		command.Parameters.AddWithValue("@account", accountId);
		command.Parameters.AddWithValue("@key", docKey);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlAccountDocument(accountId, reader.GetString(0), reader.GetInt32(1), reader.GetString(2),
			reader.GetUInt64(3), Utc(reader.GetDateTime(4)));
	}

	public static async Task<MySqlCharacterGrowthResult> AddExperienceAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, ulong expectedGrowthRevision,
		ulong delta, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlCharacter character = await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken)
			.ConfigureAwait(false);
		MySqlCharacterGrowth growth = await LockGrowthAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
		if (growth == null)
			throw Error("character_state_incomplete", "Character growth row does not exist.");
		if (growth.Revision != expectedGrowthRevision)
			throw Error("growth_revision_conflict", "Character growth revision does not match.");
		ulong cap = CharStore.TotalExpForLevel(MaxLevel);
		if (growth.Exp > cap)
			throw Error("growth_corrupt", "Stored experience exceeds the level cap.");
		ulong nextExp = delta >= cap - growth.Exp ? cap : growth.Exp + delta;
		int derived = LevelForExp(nextExp);
		int nextLevel = Math.Max(character.Level, derived);
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_growth` SET `exp` = @exp, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character", parameters =>
			{
				parameters.AddWithValue("@exp", nextExp);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
		bool levelChanged = nextLevel != character.Level;
		if (levelChanged)
		{
			await unitOfWork.ExecuteAsync(
				"UPDATE `s9_characters` SET `level` = @level, `revision` = `revision` + 1, "
				+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character AND `account_id` = @account",
				parameters =>
				{
					parameters.AddWithValue("@level", nextLevel);
					parameters.AddWithValue("@character", characterId);
					parameters.AddWithValue("@account", accountId);
				}, cancellationToken).ConfigureAwait(false);
		}
		MySqlCharacter updatedCharacter = await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken)
			.ConfigureAwait(false);
		MySqlCharacterGrowth updatedGrowth = await LockGrowthAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
		return new MySqlCharacterGrowthResult(updatedCharacter, updatedGrowth, levelChanged);
	}

	// Selection-time correction only raises experience/level; it never downgrades.
	public static async Task<MySqlCharacterGrowthResult> CorrectGrowthAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, ulong minimumExp,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlCharacter character = await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken)
			.ConfigureAwait(false);
		MySqlCharacterGrowth growth = await LockGrowthAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
		if (growth == null)
			throw Error("character_state_incomplete", "Character growth row does not exist.");
		ulong cap = CharStore.TotalExpForLevel(MaxLevel);
		ulong target = Math.Min(Math.Max(growth.Exp, minimumExp), cap);
		int desiredLevel = Math.Max(character.Level, LevelForExp(target));
		if (target == growth.Exp && desiredLevel == character.Level)
			return new MySqlCharacterGrowthResult(character, growth, false);
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_growth` SET `exp` = @exp, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character", parameters =>
			{
				parameters.AddWithValue("@exp", target);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
		bool levelChanged = desiredLevel != character.Level;
		if (levelChanged)
		{
			await unitOfWork.ExecuteAsync(
				"UPDATE `s9_characters` SET `level` = @level, `revision` = `revision` + 1, "
				+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character AND `account_id` = @account",
				parameters =>
				{
					parameters.AddWithValue("@level", desiredLevel);
					parameters.AddWithValue("@character", characterId);
					parameters.AddWithValue("@account", accountId);
				}, cancellationToken).ConfigureAwait(false);
		}
		MySqlCharacter updatedCharacter = await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken)
			.ConfigureAwait(false);
		MySqlCharacterGrowth updatedGrowth = await LockGrowthAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
		return new MySqlCharacterGrowthResult(updatedCharacter, updatedGrowth, levelChanged);
	}

	public static async Task<MySqlCharacterStateData> SavePositionAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, ulong expectedStateRevision,
		uint townId, uint areaId, int posX, int posY, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (townId > int.MaxValue || areaId > int.MaxValue || posX < 0 || posY < 0 || posX > 1_000_000 || posY > 1_000_000)
			throw Error("position_invalid", "Town, area or coordinates are outside the supported range.");
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterStateData state = await LockStateAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
		if (state == null)
			throw Error("character_state_incomplete", "Character state row does not exist.");
		if (state.Revision != expectedStateRevision)
			throw Error("state_revision_conflict", "Character state revision does not match.");
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_state` SET `town_id` = @town, `area_id` = @area, `pos_x` = @x, `pos_y` = @y, "
			+ "`revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character",
			parameters =>
			{
				parameters.AddWithValue("@town", townId);
				parameters.AddWithValue("@area", areaId);
				parameters.AddWithValue("@x", posX);
				parameters.AddWithValue("@y", posY);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
		return await LockStateAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlCharacterStateData> SetTutorialFinishedAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, ulong expectedStateRevision,
		bool finished, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterStateData state = await LockStateAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
		if (state == null)
			throw Error("character_state_incomplete", "Character state row does not exist.");
		if (state.Revision != expectedStateRevision)
			throw Error("state_revision_conflict", "Character state revision does not match.");
		if (state.TutorialFinished != finished)
		{
			await unitOfWork.ExecuteAsync(
				"UPDATE `s9_character_state` SET `tutorial_finished` = @finished, `revision` = `revision` + 1, "
				+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character", parameters =>
				{
					parameters.AddWithValue("@finished", finished ? 1 : 0);
					parameters.AddWithValue("@character", characterId);
				}, cancellationToken).ConfigureAwait(false);
		}
		return await LockStateAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlCharacterStateData> SetSkillsAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, ulong expectedStateRevision,
		IReadOnlyList<MySqlCharacterSkill> skills, uint spSpent, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (skills == null)
			throw new ArgumentNullException(nameof(skills));
		if (skills.Count > MaxSkills)
			throw Error("skills_invalid", "Too many character skills.");
		var seenIds = new HashSet<(string, int)>();
		var seenSlots = new HashSet<(string, int)>();
		foreach (MySqlCharacterSkill skill in skills)
		{
			if (skill == null || skill.SkillId <= 0 || skill.SkillId > int.MaxValue || skill.Level <= 0
				|| skill.Level > ushort.MaxValue || skill.SlotIndex < 0 || skill.SlotIndex > 255
				|| skill.SkillSet is not ("normal" or "duel"))
				throw Error("skills_invalid", "Character skill row is outside the supported range.");
			if (!seenIds.Add((skill.SkillSet, skill.SkillId)) || !seenSlots.Add((skill.SkillSet, skill.SlotIndex)))
				throw Error("skills_invalid", "Character skills contain a duplicate skill ID or slot.");
		}
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterStateData state = await LockStateAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
		if (state == null)
			throw Error("character_state_incomplete", "Character state row does not exist.");
		if (state.Revision != expectedStateRevision)
			throw Error("state_revision_conflict", "Character state revision does not match.");
		await unitOfWork.ExecuteAsync(
			"DELETE FROM `s9_character_skills` WHERE `character_id` = @character", parameters =>
				parameters.AddWithValue("@character", characterId), cancellationToken).ConfigureAwait(false);
		foreach (MySqlCharacterSkill skill in skills.OrderBy(s => s.SkillSet, StringComparer.Ordinal).ThenBy(s => s.SlotIndex))
		{
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_character_skills` (`character_id`, `skill_set`, `skill_id`, `level`, `slot_index`) "
				+ "VALUES (@character, @set, @skill, @level, @slot)", parameters =>
				{
					parameters.AddWithValue("@character", characterId);
					parameters.AddWithValue("@set", skill.SkillSet);
					parameters.AddWithValue("@skill", skill.SkillId);
					parameters.AddWithValue("@level", skill.Level);
					parameters.AddWithValue("@slot", skill.SlotIndex);
				}, cancellationToken).ConfigureAwait(false);
		}
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_state` SET `sp_spent` = @spent, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character", parameters =>
			{
				parameters.AddWithValue("@spent", spSpent);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
		return await LockStateAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
	}

	// Append only the confirmed acceptance. The legacy town view can also
	// contain uncommitted quest steps; never replace the durable list with it.
	internal static async Task<MySqlCharacterB2Snapshot> AcceptQuestAsync(
		MySqlUnitOfWork unitOfWork, MySqlCharacterB2Snapshot expected, int questId, CancellationToken cancellationToken)
	{
		int id = expected.Character.CharacterId;
		await LockActiveAccountAsync(unitOfWork, expected.Character.AccountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, expected.Character.AccountId, id, cancellationToken).ConfigureAwait(false);
		var state = await LockStateAsync(unitOfWork, id, cancellationToken).ConfigureAwait(false);
		if (state == null || state.Revision != expected.State.Revision)
			throw Error("state_revision_conflict", "Character state revision does not match.");
		if (questId <= 0 || expected.Quests.Any(q => q.QuestId == questId && q.QuestState == "completed"))
			throw Error("quests_invalid", "Cannot accept this quest.");
		var accepted = expected.Quests.Where(q => q.QuestState == "accepted").ToArray();
		if (accepted.Any(q => q.QuestId == questId)) return expected;
		int position = accepted.Select(q => q.Position).DefaultIfEmpty(-1).Max() + 1;
		if (position >= MaxQuests) throw Error("quests_invalid", "Quest list is full.");
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_character_quests` (`character_id`, `quest_state`, `quest_id`, `position`) "
			+ "VALUES (@id, 'accepted', @quest, @position)", parameters =>
			{
				parameters.AddWithValue("@id", id);
				parameters.AddWithValue("@quest", questId);
				parameters.AddWithValue("@position", position);
			}, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_state` SET `revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) "
			+ "WHERE `character_id` = @id", p => p.AddWithValue("@id", id), cancellationToken).ConfigureAwait(false);
		return expected with
		{
			State = await LockStateAsync(unitOfWork, id, cancellationToken).ConfigureAwait(false),
			Quests = expected.Quests.Append(new MySqlCharacterQuest("accepted", questId, position)).ToArray()
		};
	}

	internal static async Task<MySqlCharacterB2Snapshot> AbandonEntryQuestAsync(
		MySqlUnitOfWork unitOfWork, MySqlCharacterB2Snapshot expected, int questId, CancellationToken cancellationToken)
	{
		int id = expected.Character.CharacterId;
		if (questId != StorageRuntime.EntryQuestId)
			throw Error("quests_invalid", "Only the entry quest can be abandoned at this boundary.");
		await LockActiveAccountAsync(unitOfWork, expected.Character.AccountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, expected.Character.AccountId, id, cancellationToken).ConfigureAwait(false);
		var state = await LockStateAsync(unitOfWork, id, cancellationToken).ConfigureAwait(false);
		if (state == null || state.Revision != expected.State.Revision)
			throw Error("state_revision_conflict", "Character state revision does not match.");
		if (expected.Quests.Any(q => q.QuestId == questId && q.QuestState == "completed"))
			throw Error("quest_completed", "A completed quest cannot be abandoned.");
		if (!expected.Quests.Any(q => q.QuestId == questId && q.QuestState == "accepted"))
			throw Error("quest_not_active", "The quest is not accepted.");
		await unitOfWork.ExecuteAsync(
			"DELETE FROM `s9_character_quests` WHERE `character_id` = @id AND `quest_state` = 'accepted' "
			+ "AND `quest_id` = @quest", p =>
			{
				p.AddWithValue("@id", id);
				p.AddWithValue("@quest", questId);
			}, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_state` SET `revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) "
			+ "WHERE `character_id` = @id", p => p.AddWithValue("@id", id), cancellationToken).ConfigureAwait(false);
		return expected with
		{
			State = await LockStateAsync(unitOfWork, id, cancellationToken).ConfigureAwait(false),
			Quests = expected.Quests.Where(q => q.QuestId != questId || q.QuestState != "accepted").ToArray()
		};
	}

	internal static async Task<MySqlCharacterB2Snapshot> CompleteEntryQuestAsync(
		MySqlUnitOfWork uow, MySqlCharacterB2Snapshot expected, CancellationToken ct)
	{
		int id = expected.Character.CharacterId;
		const int quest = StorageRuntime.EntryQuestId;
		var state = await LockStateAsync(uow, id, ct).ConfigureAwait(false);
		if (state == null || state.Revision != expected.State.Revision)
			throw Error("state_revision_conflict", "Character state revision does not match.");
		if (expected.Quests.Any(q => q.QuestId == quest && q.QuestState == "completed"))
			throw Error("quest_completed", "The entry quest was already completed.");
		int position = expected.Quests.Where(q => q.QuestState == "completed")
			.Select(q => q.Position).DefaultIfEmpty(-1).Max() + 1;
		if (position >= MaxQuests) throw Error("quests_invalid", "Completed quest list is full.");
		int changed = await uow.ExecuteAsync("UPDATE `s9_character_quests` SET `quest_state` = 'completed', `position` = @pos "
			+ "WHERE `character_id` = @id AND `quest_id` = @quest AND `quest_state` = 'accepted'", p =>
			{
				p.AddWithValue("@id", id);
				p.AddWithValue("@quest", quest);
				p.AddWithValue("@pos", position);
			}, ct).ConfigureAwait(false);
		if (changed != 1) throw Error("quest_not_active", "The entry quest is not accepted.");
		await uow.ExecuteAsync("UPDATE `s9_character_state` SET `revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) "
			+ "WHERE `character_id` = @id", p => p.AddWithValue("@id", id), ct).ConfigureAwait(false);
		return expected with
		{
			State = await LockStateAsync(uow, id, ct).ConfigureAwait(false),
			Quests = expected.Quests.Where(q => q.QuestId != quest)
				.Append(new MySqlCharacterQuest("completed", quest, position)).ToArray()
		};
	}

	public static async Task<MySqlCharacterStateData> SetQuestsAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, ulong expectedStateRevision,
		IReadOnlyList<int> accepted, IReadOnlyList<int> completed, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (accepted == null)
			throw new ArgumentNullException(nameof(accepted));
		if (completed == null)
			throw new ArgumentNullException(nameof(completed));
		ValidateQuestList(accepted, nameof(accepted));
		ValidateQuestList(completed, nameof(completed));
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterStateData state = await LockStateAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
		if (state == null)
			throw Error("character_state_incomplete", "Character state row does not exist.");
		if (state.Revision != expectedStateRevision)
			throw Error("state_revision_conflict", "Character state revision does not match.");
		await unitOfWork.ExecuteAsync(
			"DELETE FROM `s9_character_quests` WHERE `character_id` = @character", parameters =>
				parameters.AddWithValue("@character", characterId), cancellationToken).ConfigureAwait(false);
		await InsertQuestsAsync(unitOfWork, characterId, "accepted", accepted, cancellationToken).ConfigureAwait(false);
		await InsertQuestsAsync(unitOfWork, characterId, "completed", completed, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_state` SET `revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) "
			+ "WHERE `character_id` = @character", parameters =>
				parameters.AddWithValue("@character", characterId), cancellationToken).ConfigureAwait(false);
		return await LockStateAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlCharacterDocument> SaveDocumentAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, string docKey, int formatVersion,
		string bodyJson, ulong expectedRevision, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		docKey = MySqlStorageValidation.AsciiToken(docKey, nameof(docKey), 64);
		ValidateDocument(formatVersion, bodyJson);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		ulong current = await LockDocumentRevisionAsync(unitOfWork, "s9_character_documents", "character_id", characterId,
			docKey, cancellationToken).ConfigureAwait(false);
		if (current != expectedRevision)
			throw Error("document_revision_conflict", "Character document revision does not match.");
		return await UpsertDocumentAsync(unitOfWork, "s9_character_documents", "character_id", characterId, docKey,
			formatVersion, bodyJson, current, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlAccountDocument> SaveAccountDocumentAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string docKey, int formatVersion, string bodyJson,
		ulong expectedRevision, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		docKey = MySqlStorageValidation.AsciiToken(docKey, nameof(docKey), 64);
		ValidateDocument(formatVersion, bodyJson);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		ulong current = await LockDocumentRevisionAsync(unitOfWork, "s9_account_documents", "account_id", accountId,
			docKey, cancellationToken).ConfigureAwait(false);
		if (current != expectedRevision)
			throw Error("document_revision_conflict", "Account document revision does not match.");
		return await UpsertAccountDocumentAsync(unitOfWork, accountId, docKey, formatVersion, bodyJson, current,
			cancellationToken).ConfigureAwait(false);
	}

	private static void ValidateDocument(int formatVersion, string bodyJson)
	{
		if (formatVersion < 1)
			throw Error("document_invalid", "Document format version must be positive.");
		if (string.IsNullOrWhiteSpace(bodyJson) || System.Text.Encoding.UTF8.GetByteCount(bodyJson) > MaxDocumentBytes)
			throw Error("document_invalid", "Document body is empty or too large.");
		try
		{
			using JsonDocument parsed = JsonDocument.Parse(bodyJson);
			if (parsed.RootElement.ValueKind != JsonValueKind.Object)
				throw Error("document_invalid", "Document body must be a JSON object.");
		}
		catch (JsonException)
		{
			throw Error("document_invalid", "Document body is not valid JSON.");
		}
	}

	private static async Task<ulong> LockDocumentRevisionAsync(
		MySqlUnitOfWork unitOfWork, string table, string ownerColumn, object owner, string docKey,
		CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `revision` FROM `" + table + "` WHERE `" + ownerColumn + "` = @owner AND `doc_key` = @key FOR UPDATE");
		command.Parameters.AddWithValue("@owner", owner);
		command.Parameters.AddWithValue("@key", docKey);
		object value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return value == null || value == DBNull.Value ? 0ul : Convert.ToUInt64(value, CultureInfo.InvariantCulture);
	}

	private static async Task<MySqlCharacterDocument> UpsertDocumentAsync(
		MySqlUnitOfWork unitOfWork, string table, string ownerColumn, int characterId, string docKey,
		int formatVersion, string bodyJson, ulong currentRevision, CancellationToken cancellationToken)
	{
		if (currentRevision == 0)
		{
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_character_documents` (`character_id`, `doc_key`, `format_version`, `body`, `revision`, "
				+ "`updated_at_utc`) VALUES (@owner, @key, @version, @body, 1, UTC_TIMESTAMP(6))", parameters =>
				{
					parameters.AddWithValue("@owner", characterId);
					parameters.AddWithValue("@key", docKey);
					parameters.AddWithValue("@version", formatVersion);
					parameters.AddWithValue("@body", bodyJson);
				}, cancellationToken).ConfigureAwait(false);
		}
		else
		{
			int updated = await unitOfWork.ExecuteAsync(
				"UPDATE `s9_character_documents` SET `format_version` = @version, `body` = @body, "
				+ "`revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) "
				+ "WHERE `character_id` = @owner AND `doc_key` = @key AND `revision` = @current", parameters =>
				{
					parameters.AddWithValue("@version", formatVersion);
					parameters.AddWithValue("@body", bodyJson);
					parameters.AddWithValue("@owner", characterId);
					parameters.AddWithValue("@key", docKey);
					parameters.AddWithValue("@current", currentRevision);
				}, cancellationToken).ConfigureAwait(false);
			if (updated != 1)
				throw Error("document_revision_conflict", "Character document changed concurrently.");
		}
		return new MySqlCharacterDocument(docKey, formatVersion, bodyJson, currentRevision + 1, DateTime.UtcNow);
	}

	private static async Task<MySqlAccountDocument> UpsertAccountDocumentAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string docKey, int formatVersion, string bodyJson,
		ulong currentRevision, CancellationToken cancellationToken)
	{
		if (currentRevision == 0)
		{
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_account_documents` (`account_id`, `doc_key`, `format_version`, `body`, `revision`, "
				+ "`updated_at_utc`) VALUES (@owner, @key, @version, @body, 1, UTC_TIMESTAMP(6))", parameters =>
				{
					parameters.AddWithValue("@owner", accountId);
					parameters.AddWithValue("@key", docKey);
					parameters.AddWithValue("@version", formatVersion);
					parameters.AddWithValue("@body", bodyJson);
				}, cancellationToken).ConfigureAwait(false);
		}
		else
		{
			int updated = await unitOfWork.ExecuteAsync(
				"UPDATE `s9_account_documents` SET `format_version` = @version, `body` = @body, "
				+ "`revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) "
				+ "WHERE `account_id` = @owner AND `doc_key` = @key AND `revision` = @current", parameters =>
				{
					parameters.AddWithValue("@version", formatVersion);
					parameters.AddWithValue("@body", bodyJson);
					parameters.AddWithValue("@owner", accountId);
					parameters.AddWithValue("@key", docKey);
					parameters.AddWithValue("@current", currentRevision);
				}, cancellationToken).ConfigureAwait(false);
			if (updated != 1)
				throw Error("document_revision_conflict", "Account document changed concurrently.");
		}
		return new MySqlAccountDocument(accountId, docKey, formatVersion, bodyJson, currentRevision + 1, DateTime.UtcNow);
	}

	// Write-through helpers. These lock the document row inside the caller's
	// UoW and always overwrite, so a debounced view write never races itself.
	public static async Task UpsertCharacterDocumentForcedAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, string docKey, int formatVersion,
		string bodyJson, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		docKey = MySqlStorageValidation.AsciiToken(docKey, nameof(docKey), 64);
		ValidateDocument(formatVersion, bodyJson);
		ulong current = await LockDocumentRevisionAsync(unitOfWork, "s9_character_documents", "character_id",
			characterId, docKey, cancellationToken).ConfigureAwait(false);
		await UpsertDocumentAsync(unitOfWork, "s9_character_documents", "character_id", characterId, docKey,
			formatVersion, bodyJson, current, cancellationToken).ConfigureAwait(false);
	}

	public static async Task UpsertAccountDocumentForcedAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string docKey, int formatVersion, string bodyJson,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		docKey = MySqlStorageValidation.AsciiToken(docKey, nameof(docKey), 64);
		ValidateDocument(formatVersion, bodyJson);
		ulong current = await LockDocumentRevisionAsync(unitOfWork, "s9_account_documents", "account_id",
			accountId, docKey, cancellationToken).ConfigureAwait(false);
		await UpsertAccountDocumentAsync(unitOfWork, accountId, docKey, formatVersion, bodyJson, current,
			cancellationToken).ConfigureAwait(false);
	}

	public static async Task DeleteCharacterDocumentAsync(
		MySqlUnitOfWork unitOfWork, int characterId, string docKey, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		docKey = MySqlStorageValidation.AsciiToken(docKey, nameof(docKey), 64);
		await unitOfWork.ExecuteAsync(
			"DELETE FROM `s9_character_documents` WHERE `character_id` = @owner AND `doc_key` = @key", parameters =>
			{
				parameters.AddWithValue("@owner", characterId);
				parameters.AddWithValue("@key", docKey);
			}, cancellationToken).ConfigureAwait(false);
	}

	// Exit reconcile: the legacy view can raise the level above the derived
	// one (dungeon clear rewards). Never downgrades.
	public static async Task<int> LockCharacterLevelAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken = default)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `level` FROM `s9_characters` WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		if (value == null || value == DBNull.Value)
			throw Error("character_not_found", "Character does not exist.");
		return Convert.ToInt32(value, CultureInfo.InvariantCulture);
	}

	public static async Task SetCharacterLevelAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, int level, CancellationToken cancellationToken = default)
	{
		if (level is < 1 or > MaxLevel)
			throw Error("level_invalid", "Character level is outside 1-100.");
		await LockAccountRowAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterRowAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_characters` SET `level` = @level, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character AND `account_id` = @account",
			parameters =>
			{
				parameters.AddWithValue("@level", level);
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@account", MySqlIdentityRules.AccountId(accountId));
			}, cancellationToken).ConfigureAwait(false);
	}

	// Session reconcile lock helpers. Each is idempotent: MySQL row locks are
	// re-entrant inside one transaction, so domain calls that also lock the
	// same rows stay safe.
	public static async Task LockAccountRowAsync(
		MySqlUnitOfWork unitOfWork, string accountId, CancellationToken cancellationToken = default)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id` FROM `s9_accounts` WHERE `account_id` = @account FOR UPDATE");
		command.Parameters.AddWithValue("@account", MySqlIdentityRules.AccountId(accountId));
		object? status = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		if (status == null || status == DBNull.Value)
			throw Error("account_not_found", "Account does not exist.");
	}

	public static async Task LockCharacterRowAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken = default)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id` FROM `s9_characters` WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		if (value == null || value == DBNull.Value)
			throw Error("character_not_found", "Character does not exist.");
	}

	public static async Task<ulong> LockCharacterDocumentRevisionAsync(
		MySqlUnitOfWork unitOfWork, int characterId, string docKey, CancellationToken cancellationToken = default)
		=> await LockDocumentRevisionAsync(unitOfWork, "s9_character_documents", "character_id", characterId,
			docKey, cancellationToken).ConfigureAwait(false);

	private static async Task InsertQuestsAsync(
		MySqlUnitOfWork unitOfWork, int characterId, string state, IReadOnlyList<int> ids,
		CancellationToken cancellationToken)
	{
		for (int position = 0; position < ids.Count; position++)
		{
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_character_quests` (`character_id`, `quest_state`, `quest_id`, `position`) "
				+ "VALUES (@character, @state, @quest, @position)", parameters =>
				{
					parameters.AddWithValue("@character", characterId);
					parameters.AddWithValue("@state", state);
					parameters.AddWithValue("@quest", ids[position]);
					parameters.AddWithValue("@position", position);
				}, cancellationToken).ConfigureAwait(false);
		}
	}

	private static void ValidateQuestList(IReadOnlyList<int> ids, string name)
	{
		if (ids.Count > MaxQuests)
			throw Error("quests_invalid", "Quest list is too large.");
		var seen = new HashSet<int>();
		foreach (int id in ids)
		{
			if (id <= 0 || !seen.Add(id))
				throw Error("quests_invalid", "Quest list contains an invalid or duplicate ID.");
		}
	}

	private static async Task<MySqlAccount> LockActiveAccountAsync(
		MySqlUnitOfWork unitOfWork, string accountId, CancellationToken cancellationToken)
	{
		accountId = MySqlIdentityRules.AccountId(accountId);
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id`, `created_at_utc`, `updated_at_utc`, `password_hash`, `status`, `revision` "
			+ "FROM `s9_accounts` WHERE `account_id` = @account FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			throw Error("account_not_found", "Account does not exist.");
		MySqlAccount account = new MySqlAccount(reader.GetString(0), Utc(reader.GetDateTime(1)),
			Utc(reader.GetDateTime(2)), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4),
			reader.GetUInt64(5));
		if (!string.Equals(account.Status, "active", StringComparison.Ordinal))
			throw Error("account_disabled", "Account is disabled.");
		return account;
	}

	private static async Task<MySqlCharacter> LockCharacterAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, CancellationToken cancellationToken)
	{
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `account_id`, `slot_index`, `name`, `job`, `grow_type`, `level`, "
			+ "`created_at_utc`, `updated_at_utc`, `revision` FROM `s9_characters` "
			+ "WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			throw Error("character_not_found", "Character does not exist.");
		MySqlCharacter character = MapCharacter(reader);
		if (!string.Equals(character.AccountId, accountId, StringComparison.Ordinal))
			throw Error("character_not_found", "Character does not belong to this account.");
		return character;
	}

	private static async Task<MySqlCharacter> ReadCharacterAsync(
		MySqlConnection connection, MySqlTransaction transaction, string accountId, int characterId, bool forUpdate,
		CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `character_id`, `account_id`, `slot_index`, `name`, `job`, `grow_type`, `level`, "
			+ "`created_at_utc`, `updated_at_utc`, `revision` FROM `s9_characters` "
			+ "WHERE `character_id` = @character AND `account_id` = @account" + (forUpdate ? " FOR UPDATE" : ""),
			connection, transaction);
		command.Parameters.AddWithValue("@character", characterId);
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapCharacter(reader);
	}

	internal static async Task<MySqlCharacterGrowth> LockGrowthAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `exp`, `revision`, `updated_at_utc` FROM `s9_character_growth` "
			+ "WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapGrowth(reader);
	}

	private static async Task<MySqlCharacterGrowth> ReadGrowthAsync(
		MySqlConnection connection, MySqlTransaction transaction, int characterId, bool forUpdate,
		CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `character_id`, `exp`, `revision`, `updated_at_utc` FROM `s9_character_growth` "
			+ "WHERE `character_id` = @character" + (forUpdate ? " FOR UPDATE" : ""), connection, transaction);
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapGrowth(reader);
	}

	internal static async Task<MySqlCharacterStateData> LockStateAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `schema_version`, `revision`, `town_id`, `area_id`, `pos_x`, `pos_y`, "
			+ "`tutorial_finished`, `sp_spent`, `updated_at_utc` FROM `s9_character_state` "
			+ "WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapState(reader);
	}

	private static async Task<MySqlCharacterStateData> ReadStateAsync(
		MySqlConnection connection, MySqlTransaction transaction, int characterId, bool forUpdate,
		CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `character_id`, `schema_version`, `revision`, `town_id`, `area_id`, `pos_x`, `pos_y`, "
			+ "`tutorial_finished`, `sp_spent`, `updated_at_utc` FROM `s9_character_state` "
			+ "WHERE `character_id` = @character" + (forUpdate ? " FOR UPDATE" : ""), connection, transaction);
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapState(reader);
	}

	private static async Task<IReadOnlyList<MySqlCharacterSkill>> ReadSkillsAsync(
		MySqlConnection connection, MySqlTransaction transaction, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `skill_set`, `skill_id`, `level`, `slot_index` FROM `s9_character_skills` "
			+ "WHERE `character_id` = @character ORDER BY `skill_set`, `slot_index`, `skill_id`", connection, transaction);
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		var result = new List<MySqlCharacterSkill>();
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			result.Add(new MySqlCharacterSkill(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)));
		return result;
	}

	private static async Task<IReadOnlyList<MySqlCharacterQuest>> ReadQuestsAsync(
		MySqlConnection connection, MySqlTransaction transaction, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `quest_state`, `quest_id`, `position` FROM `s9_character_quests` "
			+ "WHERE `character_id` = @character ORDER BY `quest_state`, `position`", connection, transaction);
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		var result = new List<MySqlCharacterQuest>();
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			result.Add(new MySqlCharacterQuest(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2)));
		return result;
	}

	private static async Task<IReadOnlyDictionary<string, MySqlCharacterDocument>> ReadDocumentsAsync(
		MySqlConnection connection, MySqlTransaction transaction, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `doc_key`, `format_version`, CAST(`body` AS CHAR), `revision`, `updated_at_utc` "
			+ "FROM `s9_character_documents` WHERE `character_id` = @character ORDER BY `doc_key`",
			connection, transaction);
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		var result = new Dictionary<string, MySqlCharacterDocument>(StringComparer.Ordinal);
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
		{
			MySqlCharacterDocument doc = MapDocument(reader);
			result.Add(doc.DocKey, doc);
		}
		return result;
	}

	private static MySqlCharacterGrowth MapGrowth(MySqlDataReader reader)
	{
		return new MySqlCharacterGrowth(reader.GetInt32(0), reader.GetUInt64(1), reader.GetUInt64(2),
			Utc(reader.GetDateTime(3)));
	}

	private static MySqlCharacterStateData MapState(MySqlDataReader reader)
	{
		return new MySqlCharacterStateData(reader.GetInt32(0), reader.GetInt32(1), reader.GetUInt64(2),
			reader.GetUInt32(3), reader.GetUInt32(4), reader.GetInt32(5), reader.GetInt32(6),
			Convert.ToBoolean(reader.GetValue(7), CultureInfo.InvariantCulture), reader.GetUInt32(8),
			Utc(reader.GetDateTime(9)));
	}

	private static MySqlCharacterDocument MapDocument(MySqlDataReader reader)
	{
		return new MySqlCharacterDocument(reader.GetString(0), reader.GetInt32(1), reader.GetString(2),
			reader.GetUInt64(3), Utc(reader.GetDateTime(4)));
	}

	private static MySqlCharacter MapCharacter(MySqlDataReader reader)
	{
		return new MySqlCharacter(reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3),
			reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), Utc(reader.GetDateTime(7)),
			Utc(reader.GetDateTime(8)), reader.GetUInt64(9));
	}

	private static void ValidateCharacter(MySqlCharacter character)
	{
		ValidateCharacterId(character.CharacterId);
		if (character.Level < 1 || character.Level > MaxLevel)
			throw Error("character_invalid", "Character level is outside 1-100.");
	}

	private static void ValidateCharacterId(int characterId)
	{
		if (characterId < 1 || characterId > MySqlIdentityRules.MaxCharacterId)
			throw new ArgumentOutOfRangeException(nameof(characterId), "characterId must be 1-65535.");
	}

	private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

	private static MySqlDomainException Error(string code, string message) => new MySqlDomainException(code, message);
}
