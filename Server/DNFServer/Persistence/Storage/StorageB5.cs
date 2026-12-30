using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlGuild(
	uint GuildId, string NameKey, string Name, int LeaderCharacterId, string Notice, int JoinMode, uint Mark,
	int MemberCapacity, int CargoCapacity, long CargoGold, ulong Revision, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);

internal sealed record MySqlGuildMember(
	int CharacterId, uint GuildId, string Grade, ulong ContributionWeek, uint ContributionWeekKey,
	ulong ContributionTotal, ulong Revision, DateTime JoinedAtUtc);

internal sealed record MySqlGuildMemberView(
	int CharacterId, string Name, int Job, int GrowType, int Level, string Grade,
	ulong ContributionWeek, ulong ContributionTotal);

internal sealed record MySqlGuildApplication(
	int CharacterId, uint GuildId, string Message, long CreatedAtUnix, ulong Revision);

internal sealed record MySqlGuildSnapshot(
	MySqlGuild Guild, IReadOnlyList<MySqlGuildMemberView> Members, IReadOnlyList<MySqlGuildApplication> Applications);

internal sealed record MySqlMarriageRecord(
	long MarriageId, int ContextId, int FirstCharacterId, int SecondCharacterId, string FirstAccountId,
	string SecondAccountId, int State, int RingLevel, long? MarriedAtUnix, long CreatedAtUnix, long? EndedAtUnix,
	long? LastWeddingAtUnix, string AggregateJson, ulong Revision, DateTime UpdatedAtUtc);

internal sealed record MySqlBlock(
	string AccountId, string BlockedAccountId, string BlockedName, string GroupName, string Note, long CreatedAtUnix);

internal sealed record MySqlSocialSnapshot(
	int CharacterId, MySqlGuildSnapshot? Guild, IReadOnlyList<int> FriendCharacterIds,
	IReadOnlyList<MySqlBlock> Blocks, MySqlMarriageRecord? Marriage);

// B5 relations: guilds, friends, account block list and same-account marriage.
// Guild creation/donation settle B3 gold in the same transaction; all writes
// lock account -> character -> guild/member rows in a stable order.
internal static class MySqlB5Repository
{
	internal const string GuildSequenceScope = "b5.guild";
	internal const string GuildSequenceName = "guild_id";
	internal const string MarriageSequenceScope = "b5.marriage";
	internal const string MarriageSequenceName = "marriage_id";
	internal const long CreateGuildGoldCost = 300_000;
	internal const int MaxFriends = 50;
	internal const int MaxGuildApplicationMessage = 255;

	// The caller holds the character row. Joining a guild or binding a pair
	// needs that same lock. Check both projections, even if one is incomplete.
	internal static async Task CheckCharacterDeletionAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand("""
			SELECT EXISTS(SELECT 1 FROM s9_guild_members WHERE character_id = @id)
			    OR EXISTS(SELECT 1 FROM s9_guilds WHERE leader_character_id = @id),
			       EXISTS(SELECT 1 FROM s9_marriage_active_members WHERE character_id = @id)
			    OR EXISTS(SELECT 1 FROM s9_marriage_records WHERE state <> 0
			              AND (first_character_id = @id OR second_character_id = @id))
			""");
		command.Parameters.AddWithValue("@id", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			throw new MySqlStorageException("Cannot verify character relations.");
		if (reader.GetBoolean(0))
			throw new MySqlIdentityException("character_in_guild", "Leave the guild before deleting the character.");
		if (reader.GetBoolean(1))
			throw new MySqlIdentityException("character_marriage_active", "End the active relationship before deleting the character.");
	}

	public static async Task<MySqlGuildSnapshot> CreateGuildAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int leaderCharacterId, string name, string notice = "",
		long? nowUnix = null, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(leaderCharacterId);
		if (!CharStore.IsValidGuildName(name))
			throw Error("guild_name_invalid", "Guild name is invalid.");
		notice ??= "";
		if (notice.Length > 80 || notice.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
			throw Error("guild_notice_invalid", "Guild notice is invalid.");
		long now = nowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, leaderCharacterId, cancellationToken).ConfigureAwait(false);
		if (await FindMembershipAsync(unitOfWork, leaderCharacterId, cancellationToken).ConfigureAwait(false) != null)
			throw Error("guild_already_joined", "Character already belongs to a guild.");
		string nameKey = GuildNameKey(name);
		if (await GuildNameExistsAsync(unitOfWork, nameKey, cancellationToken).ConfigureAwait(false))
			throw Error("guild_name_taken", "Guild name is already in use.");
		MySqlCharacterWallet wallet = await LockCharacterWalletAsync(unitOfWork, leaderCharacterId,
			MySqlB3Repository.CurrencyGold, cancellationToken).ConfigureAwait(false);
		if (wallet == null || wallet.Balance < CreateGuildGoldCost)
			throw Error("gold_insufficient", "Creating a guild requires 300000 gold.");
		await MySqlB3Repository.AdjustGoldAsync(unitOfWork, accountId, leaderCharacterId, -CreateGuildGoldCost,
			wallet.Revision, cancellationToken).ConfigureAwait(false);
		long guildIdValue = await MySqlSequences.AllocateOneAsync(unitOfWork, GuildSequenceScope, GuildSequenceName,
			uint.MaxValue - 1, cancellationToken).ConfigureAwait(false);
		uint guildId = checked((uint)guildIdValue);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_guilds` (`guild_id`, `name_key`, `name`, `leader_character_id`, `notice`, `join_mode`, "
			+ "`mark`, `member_capacity`, `cargo_capacity`, `cargo_gold`, `revision`, `created_at_utc`, `updated_at_utc`) "
			+ "VALUES (@guild, @key, @name, @leader, @notice, 0, 1, 300, 8, 0, 1, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))",
			parameters =>
			{
				parameters.AddWithValue("@guild", guildId);
				parameters.AddWithValue("@key", nameKey);
				parameters.AddWithValue("@name", name);
				parameters.AddWithValue("@leader", leaderCharacterId);
				parameters.AddWithValue("@notice", notice);
			}, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_guild_cargo_state` (`guild_id`, `capacity`, `revision`, `updated_at_utc`) "
			+ "VALUES (@guild, 8, 1, UTC_TIMESTAMP(6))", parameters =>
				parameters.AddWithValue("@guild", guildId), cancellationToken).ConfigureAwait(false);
		await InsertMemberAsync(unitOfWork, leaderCharacterId, guildId, "master", now, cancellationToken).ConfigureAwait(false);
		return (await LoadGuildInUowAsync(unitOfWork, guildId, cancellationToken).ConfigureAwait(false))!;
	}

	public static async Task<MySqlGuildApplication> ApplyGuildAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, uint guildId, string message,
		long? nowUnix = null, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		message ??= "";
		if (message.Length > MaxGuildApplicationMessage || message.Any(char.IsControl))
			throw Error("guild_application_invalid", "Guild application message is invalid.");
		long now = nowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		if (await FindMembershipAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false) != null)
			throw Error("guild_already_joined", "Character already belongs to a guild.");
		if (await ReadGuildAsync(unitOfWork, guildId, true, cancellationToken).ConfigureAwait(false) == null)
			throw Error("guild_not_found", "Guild does not exist.");
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_guild_applications` (`character_id`, `guild_id`, `message`, `created_at_unix`, `revision`) "
			+ "VALUES (@character, @guild, @message, @created, 1) "
			+ "ON DUPLICATE KEY UPDATE `guild_id` = VALUES(`guild_id`), `message` = VALUES(`message`), "
			+ "`created_at_unix` = VALUES(`created_at_unix`), `revision` = `revision` + 1", parameters =>
			{
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@guild", guildId);
				parameters.AddWithValue("@message", message);
				parameters.AddWithValue("@created", now);
			}, cancellationToken).ConfigureAwait(false);
		return await ReadApplicationAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlStorageException("Guild application disappeared inside its transaction.");
	}

	public static async Task<MySqlGuildMember> ApproveApplicationAsync(
		MySqlUnitOfWork unitOfWork, string approverAccountId, int approverCharacterId, int applicantCharacterId,
		long? nowUnix = null, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		approverAccountId = MySqlIdentityRules.AccountId(approverAccountId);
		ValidateCharacterId(approverCharacterId);
		ValidateCharacterId(applicantCharacterId);
		if (approverCharacterId == applicantCharacterId)
			throw Error("guild_application_invalid", "Cannot approve your own application.");
		long now = nowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		await LockActiveAccountAsync(unitOfWork, approverAccountId, cancellationToken).ConfigureAwait(false);
		// Lock both characters in ID order before the application: a concurrent
		// delete holds its character while cascading to that same application.
		if (applicantCharacterId < approverCharacterId)
			await LockCharacterByIdAsync(unitOfWork, applicantCharacterId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, approverAccountId, approverCharacterId, cancellationToken).ConfigureAwait(false);
		if (applicantCharacterId > approverCharacterId)
			await LockCharacterByIdAsync(unitOfWork, applicantCharacterId, cancellationToken).ConfigureAwait(false);
		MySqlGuildMember approver = await FindMembershipAsync(unitOfWork, approverCharacterId, cancellationToken).ConfigureAwait(false)
			?? throw Error("guild_not_member", "Approver is not in a guild.");
		if (approver.Grade is not ("master" or "officer"))
			throw Error("guild_permission_denied", "Only master or officer can approve applications.");
		MySqlGuild? guild = await ReadGuildAsync(unitOfWork, approver.GuildId, true, cancellationToken).ConfigureAwait(false);
		if (guild == null)
			throw Error("guild_not_found", "Guild does not exist.");
		MySqlGuildApplication? application = await LockApplicationAsync(unitOfWork, applicantCharacterId, guild.GuildId,
			cancellationToken).ConfigureAwait(false);
		if (application == null)
			throw Error("guild_application_not_found", "Application does not exist for this guild.");
		if (await FindMembershipAsync(unitOfWork, applicantCharacterId, cancellationToken).ConfigureAwait(false) != null)
			throw Error("guild_already_joined", "Applicant already belongs to a guild.");
		long memberCount = await CountMembersAsync(unitOfWork, guild.GuildId, cancellationToken).ConfigureAwait(false);
		if (memberCount >= guild.MemberCapacity)
			throw Error("guild_full", "Guild member capacity is reached.");
		MySqlGuildMember member = await InsertMemberAsync(unitOfWork, applicantCharacterId, guild.GuildId, "member", now,
			cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"DELETE FROM `s9_guild_applications` WHERE `character_id` = @character AND `guild_id` = @guild", parameters =>
			{
				parameters.AddWithValue("@character", applicantCharacterId);
				parameters.AddWithValue("@guild", guild.GuildId);
			}, cancellationToken).ConfigureAwait(false);
		await BumpGuildRevisionAsync(unitOfWork, guild.GuildId, cancellationToken).ConfigureAwait(false);
		return member;
	}

	public static async Task LeaveGuildAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlGuildMember member = await FindMembershipAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false)
			?? throw Error("guild_not_member", "Character is not in a guild.");
		await ReadGuildAsync(unitOfWork, member.GuildId, true, cancellationToken).ConfigureAwait(false);
		long count = await CountMembersAsync(unitOfWork, member.GuildId, cancellationToken).ConfigureAwait(false);
		if (member.Grade == "master" && count > 1)
			throw Error("guild_master_must_transfer", "Guild master must transfer leadership before leaving.");
		if (count <= 1)
		{
			await unitOfWork.ExecuteAsync("DELETE FROM `s9_guilds` WHERE `guild_id` = @guild", parameters =>
				parameters.AddWithValue("@guild", member.GuildId), cancellationToken).ConfigureAwait(false);
			return;
		}
		await unitOfWork.ExecuteAsync("DELETE FROM `s9_guild_members` WHERE `character_id` = @character", parameters =>
			parameters.AddWithValue("@character", characterId), cancellationToken).ConfigureAwait(false);
		await BumpGuildRevisionAsync(unitOfWork, member.GuildId, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlGuildMember> SetGuildGradeAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int masterCharacterId, int targetCharacterId, string grade,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (grade is not ("officer" or "member"))
			throw Error("guild_grade_invalid", "Guild grade must be officer or member.");
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(masterCharacterId);
		ValidateCharacterId(targetCharacterId);
		if (masterCharacterId == targetCharacterId)
			throw Error("guild_grade_invalid", "Master grade cannot be changed directly.");
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, masterCharacterId, cancellationToken).ConfigureAwait(false);
		MySqlGuildMember master = await FindMembershipAsync(unitOfWork, masterCharacterId, cancellationToken).ConfigureAwait(false)
			?? throw Error("guild_not_member", "Character is not in a guild.");
		if (master.Grade != "master")
			throw Error("guild_permission_denied", "Only the guild master can change grades.");
		await ReadGuildAsync(unitOfWork, master.GuildId, true, cancellationToken).ConfigureAwait(false);
		MySqlGuildMember target = await FindMembershipAsync(unitOfWork, targetCharacterId, cancellationToken).ConfigureAwait(false)
			?? throw Error("guild_member_not_found", "Target is not in a guild.");
		if (target.GuildId != master.GuildId)
			throw Error("guild_member_not_found", "Target belongs to another guild.");
		if (target.Grade == "master")
			throw Error("guild_grade_invalid", "Master grade cannot be changed directly.");
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_guild_members` SET `grade` = @grade, `revision` = `revision` + 1 WHERE `character_id` = @character",
			parameters =>
			{
				parameters.AddWithValue("@grade", grade);
				parameters.AddWithValue("@character", targetCharacterId);
			}, cancellationToken).ConfigureAwait(false);
		return await FindMembershipAsync(unitOfWork, targetCharacterId, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlStorageException("Member disappeared inside its transaction.");
	}

	public static async Task<MySqlGuildMember> DonateGuildAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, long amount, uint weekKey,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (amount <= 0 || amount > int.MaxValue)
			throw new ArgumentOutOfRangeException(nameof(amount), "Donation must be positive and within int range.");
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlGuildMember member = await FindMembershipAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false)
			?? throw Error("guild_not_member", "Character is not in a guild.");
		await ReadGuildAsync(unitOfWork, member.GuildId, true, cancellationToken).ConfigureAwait(false);
		MySqlCharacterWallet wallet = await LockCharacterWalletAsync(unitOfWork, characterId,
			MySqlB3Repository.CurrencyGold, cancellationToken).ConfigureAwait(false);
		if (wallet == null || wallet.Balance < amount)
			throw Error("gold_insufficient", "Character does not have enough gold to donate.");
		await MySqlB3Repository.AdjustGoldAsync(unitOfWork, accountId, characterId, -amount, wallet.Revision,
			cancellationToken).ConfigureAwait(false);
		ulong week = member.ContributionWeekKey == weekKey ? member.ContributionWeek + (ulong)amount : (ulong)amount;
		ulong total = checked(member.ContributionTotal + (ulong)amount);
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_guild_members` SET `contribution_week` = @week, `contribution_week_key` = @weekKey, "
			+ "`contribution_total` = @total, `revision` = `revision` + 1 WHERE `character_id` = @character", parameters =>
			{
				parameters.AddWithValue("@week", week);
				parameters.AddWithValue("@weekKey", weekKey);
				parameters.AddWithValue("@total", total);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_guilds` SET `cargo_gold` = LEAST(2147483647, `cargo_gold` + @amount), "
			+ "`revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) WHERE `guild_id` = @guild", parameters =>
			{
				parameters.AddWithValue("@amount", amount);
				parameters.AddWithValue("@guild", member.GuildId);
			}, cancellationToken).ConfigureAwait(false);
		return await FindMembershipAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlStorageException("Member disappeared inside its transaction.");
	}

	public static async Task<MySqlGuildSnapshot?> LoadGuildAsync(
		MySqlConnectionFactory factory, string accountId, uint guildId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
		MySqlGuild? guild = await ReadGuildWithConnectionAsync(connection, transaction, guildId, cancellationToken)
			.ConfigureAwait(false);
		if (guild == null)
			return null;
		MySqlGuildSnapshot snapshot = await ReadGuildSnapshotWithConnectionAsync(connection, transaction, guild,
			cancellationToken).ConfigureAwait(false);
		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return snapshot;
	}

	public static async Task<bool> AddFriendAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, string targetName, long? nowUnix = null,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		if (string.IsNullOrWhiteSpace(targetName))
			throw Error("character_not_found", "Target character name is required.");
		long now = nowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacter? target = await FindCharacterByNameAsync(unitOfWork, targetName, cancellationToken).ConfigureAwait(false);
		if (target == null || target.CharacterId == characterId)
			throw Error("character_not_found", "Target character does not exist.");
		long count = await ScalarAsync(unitOfWork,
			"SELECT COUNT(*) FROM `s9_character_friends` WHERE `character_id` = @character", ("@character", characterId),
			cancellationToken).ConfigureAwait(false);
		if (count >= MaxFriends)
			throw Error("friend_list_full", "Friend list limit is reached.");
		await unitOfWork.ExecuteAsync(
			"INSERT IGNORE INTO `s9_character_friends` (`character_id`, `friend_character_id`, `created_at_unix`) "
			+ "VALUES (@character, @friend, @created)", parameters =>
			{
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@friend", target.CharacterId);
				parameters.AddWithValue("@created", now);
			}, cancellationToken).ConfigureAwait(false);
		return true;
	}

	public static async Task<bool> RemoveFriendAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, int friendCharacterId,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		ValidateCharacterId(friendCharacterId);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		int deleted = await unitOfWork.ExecuteAsync(
			"DELETE FROM `s9_character_friends` WHERE `character_id` = @character AND `friend_character_id` = @friend",
			parameters =>
			{
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@friend", friendCharacterId);
			}, cancellationToken).ConfigureAwait(false);
		return deleted == 1;
	}

	public static async Task<MySqlBlock> AddBlockAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string blockedAccountId, string blockedName,
		string groupName = "", string note = "", long? nowUnix = null, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		blockedAccountId = MySqlIdentityRules.AccountId(blockedAccountId);
		if (string.Equals(accountId, blockedAccountId, StringComparison.Ordinal))
			throw Error("block_self", "Cannot block yourself.");
		if (string.IsNullOrWhiteSpace(blockedName) || blockedName.Length > 64)
			throw Error("block_invalid", "Blocked name is invalid.");
		groupName ??= ""; note ??= "";
		if (groupName.Length > 32 || note.Length > 64 || groupName.Any(char.IsControl) || note.Any(char.IsControl))
			throw Error("block_invalid", "Block group or note is invalid.");
		long now = nowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_account_blocks` (`account_id`, `blocked_account_id`, `blocked_name`, `group_name`, "
			+ "`note`, `created_at_unix`) VALUES (@account, @blocked, @name, @group_name, @note, @created) "
			+ "ON DUPLICATE KEY UPDATE `blocked_name` = VALUES(`blocked_name`), `group_name` = VALUES(`group_name`), "
			+ "`note` = VALUES(`note`)", parameters =>
			{
				parameters.AddWithValue("@account", accountId);
				parameters.AddWithValue("@blocked", blockedAccountId);
				parameters.AddWithValue("@name", blockedName);
				parameters.AddWithValue("@group_name", groupName);
				parameters.AddWithValue("@note", note);
				parameters.AddWithValue("@created", now);
			}, cancellationToken).ConfigureAwait(false);
		return new MySqlBlock(accountId, blockedAccountId, blockedName, groupName, note, now);
	}

	public static async Task<bool> RemoveBlockAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string blockedAccountId, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		blockedAccountId = MySqlIdentityRules.AccountId(blockedAccountId);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		int deleted = await unitOfWork.ExecuteAsync(
			"DELETE FROM `s9_account_blocks` WHERE `account_id` = @account AND `blocked_account_id` = @blocked",
			parameters =>
			{
				parameters.AddWithValue("@account", accountId);
				parameters.AddWithValue("@blocked", blockedAccountId);
			}, cancellationToken).ConfigureAwait(false);
		return deleted == 1;
	}

	public static async Task<MySqlMarriageRecord> BindMarriageAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int firstCharacterId, int secondCharacterId, int ringLevel = 0,
		long? nowUnix = null, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(firstCharacterId);
		ValidateCharacterId(secondCharacterId);
		if (firstCharacterId == secondCharacterId)
			throw Error("marriage_pair_invalid", "Marriage requires two different characters.");
		if (ringLevel < 0 || ringLevel > 4)
			throw Error("marriage_ring_invalid", "Marriage ring level must be 0-4.");
		long now = nowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, firstCharacterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacter second = await LockCharacterByIdAsync(unitOfWork, secondCharacterId, cancellationToken).ConfigureAwait(false);
		if (!string.Equals(second.AccountId, accountId, StringComparison.Ordinal))
			throw Error("marriage_pair_invalid", "Marriage characters must share the same account.");
		MySqlCharacter first = await ReadCharacterMiniAsync(unitOfWork, firstCharacterId, cancellationToken).ConfigureAwait(false)
			?? throw Error("character_not_found", "Character does not exist.");
		if (first.Level < 30 || second.Level < 30)
			throw Error("marriage_level_required", "Both characters must reach level 30.");
		if (first.Job == second.Job)
			throw Error("marriage_pair_invalid", "Marriage characters must not share the same job group.");
		long? firstMarriage = await FindActiveMarriageIdAsync(unitOfWork, firstCharacterId, cancellationToken).ConfigureAwait(false);
		long? secondMarriage = await FindActiveMarriageIdAsync(unitOfWork, secondCharacterId, cancellationToken).ConfigureAwait(false);
		if (firstMarriage.HasValue || secondMarriage.HasValue)
			throw Error("marriage_already_paired", "Character is already in an active marriage.");
		long id = await MySqlSequences.AllocateOneAsync(unitOfWork, MarriageSequenceScope, MarriageSequenceName,
			long.MaxValue - 1, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_marriage_records` (`marriage_id`, `context_id`, `first_character_id`, `second_character_id`, "
			+ "`first_account_id`, `second_account_id`, `state`, `ring_level`, `married_at_unix`, `created_at_unix`, "
			+ "`ended_at_unix`, `last_wedding_at_unix`, `aggregate`, `revision`, `updated_at_utc`) VALUES (@id, 0, "
			+ "@first, @second, @firstAccount, @secondAccount, 1, @ring, NULL, @created, NULL, NULL, NULL, 1, "
			+ "UTC_TIMESTAMP(6))", parameters =>
			{
				parameters.AddWithValue("@id", id);
				parameters.AddWithValue("@first", firstCharacterId);
				parameters.AddWithValue("@second", secondCharacterId);
				parameters.AddWithValue("@firstAccount", accountId);
				parameters.AddWithValue("@secondAccount", accountId);
				parameters.AddWithValue("@ring", ringLevel);
				parameters.AddWithValue("@created", now);
			}, cancellationToken).ConfigureAwait(false);
		await InsertActiveMarriageMemberAsync(unitOfWork, firstCharacterId, id, cancellationToken).ConfigureAwait(false);
		await InsertActiveMarriageMemberAsync(unitOfWork, secondCharacterId, id, cancellationToken).ConfigureAwait(false);
		return await LockMarriageAsync(unitOfWork, id, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlStorageException("Marriage record disappeared inside its transaction.");
	}

	public static async Task<MySqlMarriageRecord> UpdateMarriageStateAsync(
		MySqlUnitOfWork unitOfWork, string accountId, long marriageId, ulong expectedRevision, int state,
		int ringLevel, long? marriedAtUnix, long? lastWeddingAtUnix, string aggregateJson = null,
		long? nowUnix = null, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		if (state is < 1 or > 4)
			throw Error("marriage_state_invalid", "Active marriage state must be 1-4.");
		if (ringLevel is < 0 or > 4)
			throw Error("marriage_ring_invalid", "Marriage ring level must be 0-4.");
		if (state == 4 && !lastWeddingAtUnix.HasValue)
			throw Error("marriage_state_invalid", "State 4 requires a wedding timestamp.");
		if (aggregateJson != null)
		{
			try
			{
				using JsonDocument parsed = JsonDocument.Parse(aggregateJson);
				if (parsed.RootElement.ValueKind != JsonValueKind.Object)
					throw Error("marriage_state_invalid", "Marriage aggregate must be a JSON object.");
			}
			catch (JsonException)
			{
				throw Error("marriage_state_invalid", "Marriage aggregate is not valid JSON.");
			}
		}
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlMarriageRecord record = await LockMarriageAsync(unitOfWork, marriageId, cancellationToken).ConfigureAwait(false)
			?? throw Error("marriage_not_found", "Marriage record does not exist.");
		if (!string.Equals(record.FirstAccountId, accountId, StringComparison.Ordinal)
			&& !string.Equals(record.SecondAccountId, accountId, StringComparison.Ordinal))
			throw Error("marriage_not_found", "Marriage record does not belong to this account.");
		if (record.State == 0 || record.Revision != expectedRevision)
			throw Error("marriage_revision_conflict", "Marriage record is ended or revision does not match.");
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_marriage_records` SET `state` = @state, `ring_level` = @ring, `married_at_unix` = @married, "
			+ "`last_wedding_at_unix` = @wedding, `aggregate` = COALESCE(@aggregate, `aggregate`), "
			+ "`revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) "
			+ "WHERE `marriage_id` = @id AND `revision` = @revision", parameters =>
			{
				parameters.AddWithValue("@state", state);
				parameters.AddWithValue("@ring", ringLevel);
				parameters.AddWithValue("@married", marriedAtUnix.HasValue ? (object)marriedAtUnix.Value : DBNull.Value);
				parameters.AddWithValue("@wedding", lastWeddingAtUnix.HasValue ? (object)lastWeddingAtUnix.Value : DBNull.Value);
				parameters.AddWithValue("@aggregate", aggregateJson == null ? DBNull.Value : (object)aggregateJson);
				parameters.AddWithValue("@id", marriageId);
				parameters.AddWithValue("@revision", expectedRevision);
			}, cancellationToken).ConfigureAwait(false);
		return await LockMarriageAsync(unitOfWork, marriageId, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlStorageException("Marriage record disappeared inside its transaction.");
	}

	public static async Task SeparateMarriageAsync(
		MySqlUnitOfWork unitOfWork, string accountId, long marriageId, ulong expectedRevision, long? nowUnix = null,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		long now = nowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlMarriageRecord record = await LockMarriageAsync(unitOfWork, marriageId, cancellationToken).ConfigureAwait(false)
			?? throw Error("marriage_not_found", "Marriage record does not exist.");
		if (!string.Equals(record.FirstAccountId, accountId, StringComparison.Ordinal)
			&& !string.Equals(record.SecondAccountId, accountId, StringComparison.Ordinal))
			throw Error("marriage_not_found", "Marriage record does not belong to this account.");
		if (record.Revision != expectedRevision)
			throw Error("marriage_revision_conflict", "Marriage revision does not match.");
		if (record.State == 0)
			return;
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_marriage_records` SET `state` = 0, `ended_at_unix` = @ended, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `marriage_id` = @id AND `revision` = @revision", parameters =>
			{
				parameters.AddWithValue("@ended", now);
				parameters.AddWithValue("@id", marriageId);
				parameters.AddWithValue("@revision", expectedRevision);
			}, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync("DELETE FROM `s9_marriage_active_members` WHERE `marriage_id` = @id", parameters =>
			parameters.AddWithValue("@id", marriageId), cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlSocialSnapshot> LoadSocialSnapshotAsync(
		MySqlConnectionFactory factory, string accountId, int characterId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
		using (MySqlCommand owner = new MySqlCommand(
			"SELECT `account_id` FROM `s9_characters` WHERE `character_id` = @character", connection, transaction))
		{
			owner.Parameters.AddWithValue("@character", characterId);
			object? found = await owner.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
			if (found == null || found == DBNull.Value || !string.Equals(Convert.ToString(found, CultureInfo.InvariantCulture),
				accountId, StringComparison.Ordinal))
				throw Error("character_not_found", "Character does not exist on this account.");
		}
		MySqlGuildSnapshot? guild = null;
		uint? guildId = null;
		using (MySqlCommand membership = new MySqlCommand(
			"SELECT `guild_id` FROM `s9_guild_members` WHERE `character_id` = @character", connection, transaction))
		{
			membership.Parameters.AddWithValue("@character", characterId);
			object? value = await membership.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
			if (value != null && value != DBNull.Value)
				guildId = Convert.ToUInt32(value, CultureInfo.InvariantCulture);
		}
		if (guildId.HasValue)
		{
			MySqlGuild? row = await ReadGuildWithConnectionAsync(connection, transaction, guildId.Value, cancellationToken)
				.ConfigureAwait(false);
			if (row != null)
				guild = await ReadGuildSnapshotWithConnectionAsync(connection, transaction, row, cancellationToken)
					.ConfigureAwait(false);
		}
		var friends = new List<int>();
		using (MySqlCommand command = new MySqlCommand(
			"SELECT `friend_character_id` FROM `s9_character_friends` WHERE `character_id` = @character "
			+ "ORDER BY `created_at_unix`, `friend_character_id`", connection, transaction))
		{
			command.Parameters.AddWithValue("@character", characterId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				friends.Add(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
		}
		var blocks = new List<MySqlBlock>();
		using (MySqlCommand command = new MySqlCommand(
			"SELECT `account_id`, `blocked_account_id`, `blocked_name`, `group_name`, `note`, `created_at_unix` "
			+ "FROM `s9_account_blocks` WHERE `account_id` = @account ORDER BY `created_at_unix`, `blocked_account_id`",
			connection, transaction))
		{
			command.Parameters.AddWithValue("@account", accountId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			{
				blocks.Add(new MySqlBlock(reader.GetString(0), reader.GetString(1), reader.GetString(2),
					reader.GetString(3), reader.GetString(4), reader.GetInt64(5)));
			}
		}
		MySqlMarriageRecord? marriage = null;
		long? marriageId = null;
		using (MySqlCommand command = new MySqlCommand(
			"SELECT `marriage_id` FROM `s9_marriage_active_members` WHERE `character_id` = @character",
			connection, transaction))
		{
			command.Parameters.AddWithValue("@character", characterId);
			object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
			if (value != null && value != DBNull.Value)
				marriageId = Convert.ToInt64(value, CultureInfo.InvariantCulture);
		}
		if (marriageId.HasValue)
			marriage = await ReadMarriageWithConnectionAsync(connection, transaction, marriageId.Value, cancellationToken)
				.ConfigureAwait(false);
		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return new MySqlSocialSnapshot(characterId, guild, friends, blocks, marriage);
	}

	public static async Task<MySqlMarriageRecord?> LoadMarriageAsync(
		MySqlConnectionFactory factory, int characterId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		ValidateCharacterId(characterId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
		MySqlMarriageRecord? record = null;
		using (MySqlCommand command = new MySqlCommand(
			"SELECT m.`marriage_id`, m.`context_id`, m.`first_character_id`, m.`second_character_id`, "
			+ "m.`first_account_id`, m.`second_account_id`, m.`state`, m.`ring_level`, m.`married_at_unix`, "
			+ "m.`created_at_unix`, m.`ended_at_unix`, m.`last_wedding_at_unix`, CAST(m.`aggregate` AS CHAR), "
			+ "m.`revision`, m.`updated_at_utc` FROM `s9_marriage_active_members` a "
			+ "JOIN `s9_marriage_records` m ON m.`marriage_id` = a.`marriage_id` WHERE a.`character_id` = @character",
			connection, transaction))
		{
			command.Parameters.AddWithValue("@character", characterId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				record = MapMarriage(reader);
		}
		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return record;
	}

	private static async Task<MySqlGuildMember> InsertMemberAsync(
		MySqlUnitOfWork unitOfWork, int characterId, uint guildId, string grade, long nowUnix,
		CancellationToken cancellationToken)
	{
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_guild_members` (`character_id`, `guild_id`, `grade`, `contribution_week`, "
			+ "`contribution_week_key`, `contribution_total`, `revision`, `joined_at_utc`) "
			+ "VALUES (@character, @guild, @grade, 0, 0, 0, 1, @joined)", parameters =>
			{
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@guild", guildId);
				parameters.AddWithValue("@grade", grade);
				parameters.AddWithValue("@joined", DateTimeOffset.FromUnixTimeSeconds(nowUnix).UtcDateTime);
			}, cancellationToken).ConfigureAwait(false);
		return await FindMembershipAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlStorageException("Inserted guild member disappeared inside its transaction.");
	}

	private static async Task<MySqlGuildMember?> FindMembershipAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `guild_id`, `grade`, `contribution_week`, `contribution_week_key`, "
			+ "`contribution_total`, `revision`, `joined_at_utc` FROM `s9_guild_members` "
			+ "WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapMember(reader);
	}

	private static async Task<MySqlGuild?> ReadGuildAsync(
		MySqlUnitOfWork unitOfWork, uint guildId, bool forUpdate, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `guild_id`, `name_key`, `name`, `leader_character_id`, `notice`, `join_mode`, `mark`, "
			+ "`member_capacity`, `cargo_capacity`, `cargo_gold`, `revision`, `created_at_utc`, `updated_at_utc` "
			+ "FROM `s9_guilds` WHERE `guild_id` = @guild" + (forUpdate ? " FOR UPDATE" : ""));
		command.Parameters.AddWithValue("@guild", guildId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapGuild(reader);
	}

	private static async Task<MySqlGuild?> ReadGuildWithConnectionAsync(
		MySqlConnection connection, MySqlTransaction transaction, uint guildId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `guild_id`, `name_key`, `name`, `leader_character_id`, `notice`, `join_mode`, `mark`, "
			+ "`member_capacity`, `cargo_capacity`, `cargo_gold`, `revision`, `created_at_utc`, `updated_at_utc` "
			+ "FROM `s9_guilds` WHERE `guild_id` = @guild", connection, transaction);
		command.Parameters.AddWithValue("@guild", guildId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapGuild(reader);
	}

	private static async Task<MySqlGuildSnapshot> ReadGuildSnapshotWithConnectionAsync(
		MySqlConnection connection, MySqlTransaction transaction, MySqlGuild guild, CancellationToken cancellationToken)
	{
		var members = new List<MySqlGuildMemberView>();
		using (MySqlCommand command = new MySqlCommand(
			"SELECT m.`character_id`, c.`name`, c.`job`, c.`grow_type`, c.`level`, m.`grade`, "
			+ "m.`contribution_week`, m.`contribution_total` FROM `s9_guild_members` m "
			+ "JOIN `s9_characters` c ON c.`character_id` = m.`character_id` WHERE m.`guild_id` = @guild "
			+ "ORDER BY FIELD(m.`grade`, 'master', 'officer', 'member'), m.`joined_at_utc`, m.`character_id`",
			connection, transaction))
		{
			command.Parameters.AddWithValue("@guild", guild.GuildId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			{
				members.Add(new MySqlGuildMemberView(
					Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture), reader.GetString(1),
					Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture),
					Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
					Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture), reader.GetString(5),
					reader.GetUInt64(6), reader.GetUInt64(7)));
			}
		}
		var applications = new List<MySqlGuildApplication>();
		using (MySqlCommand command = new MySqlCommand(
			"SELECT `character_id`, `guild_id`, `message`, `created_at_unix`, `revision` FROM `s9_guild_applications` "
			+ "WHERE `guild_id` = @guild ORDER BY `created_at_unix`, `character_id`", connection, transaction))
		{
			command.Parameters.AddWithValue("@guild", guild.GuildId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			{
				applications.Add(new MySqlGuildApplication(
					Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture), reader.GetUInt32(1),
					reader.GetString(2), reader.GetInt64(3), reader.GetUInt64(4)));
			}
		}
		return new MySqlGuildSnapshot(guild, members, applications);
	}

	private static async Task<MySqlGuildSnapshot?> LoadGuildInUowAsync(
		MySqlUnitOfWork unitOfWork, uint guildId, CancellationToken cancellationToken)
	{
		MySqlGuild? guild = await ReadGuildAsync(unitOfWork, guildId, false, cancellationToken).ConfigureAwait(false);
		if (guild == null)
			return null;
		var members = new List<MySqlGuildMemberView>();
		using (MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT m.`character_id`, c.`name`, c.`job`, c.`grow_type`, c.`level`, m.`grade`, "
			+ "m.`contribution_week`, m.`contribution_total` FROM `s9_guild_members` m "
			+ "JOIN `s9_characters` c ON c.`character_id` = m.`character_id` WHERE m.`guild_id` = @guild "
			+ "ORDER BY FIELD(m.`grade`, 'master', 'officer', 'member'), m.`joined_at_utc`, m.`character_id`"))
		{
			command.Parameters.AddWithValue("@guild", guildId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			{
				members.Add(new MySqlGuildMemberView(
					Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture), reader.GetString(1),
					Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture),
					Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
					Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture), reader.GetString(5),
					reader.GetUInt64(6), reader.GetUInt64(7)));
			}
		}
		var applications = new List<MySqlGuildApplication>();
		using (MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `guild_id`, `message`, `created_at_unix`, `revision` FROM `s9_guild_applications` "
			+ "WHERE `guild_id` = @guild ORDER BY `created_at_unix`, `character_id`"))
		{
			command.Parameters.AddWithValue("@guild", guildId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			{
				applications.Add(new MySqlGuildApplication(
					Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture), reader.GetUInt32(1),
					reader.GetString(2), reader.GetInt64(3), reader.GetUInt64(4)));
			}
		}
		return new MySqlGuildSnapshot(guild, members, applications);
	}

	private static async Task<MySqlGuildApplication> ReadApplicationAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `guild_id`, `message`, `created_at_unix`, `revision` "
			+ "FROM `s9_guild_applications` WHERE `character_id` = @character");
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlGuildApplication(
			Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture), reader.GetUInt32(1),
			reader.GetString(2), reader.GetInt64(3), reader.GetUInt64(4));
	}

	private static async Task<MySqlGuildApplication?> LockApplicationAsync(
		MySqlUnitOfWork unitOfWork, int characterId, uint guildId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `guild_id`, `message`, `created_at_unix`, `revision` "
			+ "FROM `s9_guild_applications` WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		MySqlGuildApplication application = new MySqlGuildApplication(
			Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture), reader.GetUInt32(1),
			reader.GetString(2), reader.GetInt64(3), reader.GetUInt64(4));
		return application.GuildId == guildId ? application : null;
	}

	private static async Task<bool> GuildNameExistsAsync(
		MySqlUnitOfWork unitOfWork, string nameKey, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `guild_id` FROM `s9_guilds` WHERE `name_key` = @key FOR UPDATE");
		command.Parameters.AddWithValue("@key", nameKey);
		object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return value != null && value != DBNull.Value;
	}

	private static async Task<long> CountMembersAsync(
		MySqlUnitOfWork unitOfWork, uint guildId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT COUNT(*) FROM `s9_guild_members` WHERE `guild_id` = @guild");
		command.Parameters.AddWithValue("@guild", guildId);
		return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
			CultureInfo.InvariantCulture);
	}

	private static async Task BumpGuildRevisionAsync(
		MySqlUnitOfWork unitOfWork, uint guildId, CancellationToken cancellationToken)
	{
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_guilds` SET `revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) "
			+ "WHERE `guild_id` = @guild", parameters => parameters.AddWithValue("@guild", guildId),
			cancellationToken).ConfigureAwait(false);
	}

	private static async Task<MySqlCharacter?> FindCharacterByNameAsync(
		MySqlUnitOfWork unitOfWork, string name, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `account_id`, `name`, `job`, `level` FROM `s9_characters` WHERE `name` = @name FOR UPDATE");
		command.Parameters.AddWithValue("@name", name);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlCharacter(reader.GetInt32(0), reader.GetString(1), 0, reader.GetString(2),
			reader.GetInt32(3), 0, 0, DateTime.UnixEpoch, DateTime.UnixEpoch, 0);
	}

	private static async Task<MySqlCharacter?> ReadCharacterMiniAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `account_id`, `slot_index`, `name`, `job`, `grow_type`, `level`, "
			+ "`created_at_utc`, `updated_at_utc`, `revision` FROM `s9_characters` WHERE `character_id` = @character");
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlCharacter(reader.GetInt32(0), reader.GetString(1),
			Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture), reader.GetString(3),
			Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
			Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture),
			Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture),
			DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc),
			DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc), reader.GetUInt64(9));
	}

	private static async Task<MySqlCharacter> LockCharacterByIdAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `account_id`, `slot_index`, `name`, `job`, `grow_type`, `level`, "
			+ "`created_at_utc`, `updated_at_utc`, `revision` FROM `s9_characters` "
			+ "WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			throw Error("character_not_found", "Character does not exist.");
		return new MySqlCharacter(reader.GetInt32(0), reader.GetString(1),
			Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture), reader.GetString(3),
			Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
			Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture),
			Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture),
			DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc),
			DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc), reader.GetUInt64(9));
	}

	private static async Task<long?> FindActiveMarriageIdAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `marriage_id` FROM `s9_marriage_active_members` WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return value == null || value == DBNull.Value ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
	}

	private static async Task InsertActiveMarriageMemberAsync(
		MySqlUnitOfWork unitOfWork, int characterId, long marriageId, CancellationToken cancellationToken)
	{
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_marriage_active_members` (`character_id`, `marriage_id`) VALUES (@character, @marriage)",
			parameters =>
			{
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@marriage", marriageId);
			}, cancellationToken).ConfigureAwait(false);
	}

	private static async Task<MySqlMarriageRecord?> LockMarriageAsync(
		MySqlUnitOfWork unitOfWork, long marriageId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `marriage_id`, `context_id`, `first_character_id`, `second_character_id`, `first_account_id`, "
			+ "`second_account_id`, `state`, `ring_level`, `married_at_unix`, `created_at_unix`, `ended_at_unix`, "
			+ "`last_wedding_at_unix`, CAST(`aggregate` AS CHAR), `revision`, `updated_at_utc` "
			+ "FROM `s9_marriage_records` WHERE `marriage_id` = @id FOR UPDATE");
		command.Parameters.AddWithValue("@id", marriageId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapMarriage(reader);
	}

	private static async Task<MySqlMarriageRecord?> ReadMarriageWithConnectionAsync(
		MySqlConnection connection, MySqlTransaction transaction, long marriageId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `marriage_id`, `context_id`, `first_character_id`, `second_character_id`, `first_account_id`, "
			+ "`second_account_id`, `state`, `ring_level`, `married_at_unix`, `created_at_unix`, `ended_at_unix`, "
			+ "`last_wedding_at_unix`, CAST(`aggregate` AS CHAR), `revision`, `updated_at_utc` "
			+ "FROM `s9_marriage_records` WHERE `marriage_id` = @id", connection, transaction);
		command.Parameters.AddWithValue("@id", marriageId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapMarriage(reader);
	}

	private static MySqlGuild MapGuild(MySqlDataReader reader)
	{
		return new MySqlGuild(reader.GetUInt32(0), reader.GetString(1), reader.GetString(2),
			Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture), reader.GetString(4),
			Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture), reader.GetUInt32(6),
			Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture),
			Convert.ToInt32(reader.GetValue(8), CultureInfo.InvariantCulture), reader.GetInt64(9),
			reader.GetUInt64(10), DateTime.SpecifyKind(reader.GetDateTime(11), DateTimeKind.Utc),
			DateTime.SpecifyKind(reader.GetDateTime(12), DateTimeKind.Utc));
	}

	private static MySqlGuildMember MapMember(MySqlDataReader reader)
	{
		return new MySqlGuildMember(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
			reader.GetUInt32(1), reader.GetString(2), reader.GetUInt64(3), reader.GetUInt32(4),
			reader.GetUInt64(5), reader.GetUInt64(6),
			DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc));
	}

	private static MySqlMarriageRecord MapMarriage(MySqlDataReader reader)
	{
		return new MySqlMarriageRecord(reader.GetInt64(0),
			Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture),
			Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture),
			Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture), reader.GetString(4), reader.GetString(5),
			Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture),
			Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture),
			reader.IsDBNull(8) ? null : reader.GetInt64(8), reader.GetInt64(9),
			reader.IsDBNull(10) ? null : reader.GetInt64(10), reader.IsDBNull(11) ? null : reader.GetInt64(11),
			reader.IsDBNull(12) ? null : reader.GetString(12), reader.GetUInt64(13),
			DateTime.SpecifyKind(reader.GetDateTime(14), DateTimeKind.Utc));
	}

	private static string GuildNameKey(string name)
	{
		// Case-insensitive uniqueness without relying on a specific table collation.
		return name.ToUpperInvariant();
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

	private static async Task<long> ScalarAsync(
		MySqlUnitOfWork unitOfWork, string sql, (string Name, object Value) parameter,
		CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(sql);
		command.Parameters.AddWithValue(parameter.Name, parameter.Value);
		object value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return Convert.ToInt64(value, CultureInfo.InvariantCulture);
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

	private static void ValidateCharacterId(int characterId)
	{
		if (characterId < 1 || characterId > MySqlIdentityRules.MaxCharacterId)
			throw new ArgumentOutOfRangeException(nameof(characterId), "characterId must be 1-65535.");
	}

	private static MySqlDomainException Error(string code, string message) => new MySqlDomainException(code, message);
}
