using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal static class MySqlB4B5B6Commands
{
	private const string LogPrefix = "[mysql-b4b6] ";

	public static async Task<int> MigrateAsync()
	{
		try
		{
			MySqlConnectionFactory factory = CreateFactoryFromEnvironment();
			IReadOnlyList<MySqlMigrationResult> results = await new MySqlMigrationRunner(factory).MigrateAsync()
				.ConfigureAwait(false);
			foreach (MySqlMigrationResult result in results)
				Console.WriteLine(LogPrefix + "migration " + result.Version.ToString(CultureInfo.InvariantCulture)
					+ " '" + result.Name + "' applied=" + (result.Applied ? "true" : "false"));
			await new MySqlSchemaValidator(factory).ValidateAsync().ConfigureAwait(false);
			Console.WriteLine(LogPrefix + "migrate PASS");
			return 0;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine(LogPrefix + "migrate FAIL " + ex.Message);
			return 1;
		}
	}

	public static async Task<int> ValidateAsync()
	{
		try
		{
			MySqlConnectionFactory factory = CreateFactoryFromEnvironment();
			await new MySqlSchemaValidator(factory).ValidateAsync().ConfigureAwait(false);
			Console.WriteLine(LogPrefix + "validate PASS");
			return 0;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine(LogPrefix + "validate FAIL " + ex.Message);
			return 1;
		}
	}

	public static async Task<int> SelfTestAsync()
	{
		string adminConnectionString = Environment.GetEnvironmentVariable(MySqlConnectionFactory.TestConnectionEnvironment);
		if (string.IsNullOrWhiteSpace(adminConnectionString))
		{
			Console.Error.WriteLine(LogPrefix + "selftest FAIL " + MySqlConnectionFactory.TestConnectionEnvironment
				+ " is required; no production connection is used.");
			return 1;
		}
		string adminConnection = null;
		string databaseName = "s9a4_b4b6_selftest_" + Guid.NewGuid().ToString("N").Substring(0, 12);
		int exitCode = 1;
		try
		{
			MySqlConnectionStringBuilder adminBuilder = MySqlConnectionFactory.CreateAdminBuilder(adminConnectionString);
			adminBuilder.Pooling = false;
			adminConnection = adminBuilder.ConnectionString;
			await using (var connection = new MySqlConnection(adminConnection))
			{
				await connection.OpenAsync().ConfigureAwait(false);
				await MySqlServerVersion.RequireAsync(connection).ConfigureAwait(false);
				await using var create = new MySqlCommand(
					"CREATE DATABASE `" + databaseName + "` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci", connection);
				await create.ExecuteNonQueryAsync().ConfigureAwait(false);
			}
			var targetBuilder = new MySqlConnectionStringBuilder(adminConnection) { Database = databaseName, Pooling = false };
			MySqlConnectionFactory factory = MySqlConnectionFactory.Create(targetBuilder.ConnectionString);
			IReadOnlyList<MySqlMigrationResult> migrations = await new MySqlMigrationRunner(factory).MigrateAsync()
				.ConfigureAwait(false);
			Assert(migrations.Count == 9 && migrations.All(m => m.Applied), "fresh database applies migrations 1-9 in order");
			await new MySqlSchemaValidator(factory).ValidateAsync().ConfigureAwait(false);
			IReadOnlyList<MySqlMigrationResult> replay = await new MySqlMigrationRunner(factory).MigrateAsync()
				.ConfigureAwait(false);
			Assert(replay.Count == 9 && replay.All(m => !m.Applied), "migration replay is a no-op");
			var tests = new (string Name, Func<Task> Run)[]
			{
				("b2b3-remainder-pets-and-cargo-transfer", () => TestB2B3RemainderAsync(factory)),
				("b4-mail-idempotent-delivery-and-claim", () => TestMailAsync(factory)),
				("b5-guild-friends-blocks-marriage", () => TestRelationsAsync(factory)),
				("b6-fatigue-tutorial-adventure-counters-rewards", () => TestProgressAsync(factory)),
				("select-exit-restart-readback-and-level100-mail", () => TestSelectFlowAsync(targetBuilder.ConnectionString)),
				("exit-state-and-public-town-cas", () => TestExitConflictsAsync(targetBuilder.ConnectionString)),
				("session-write-through-reconcile-and-reselect", () => TestSessionWriteThroughAsync(targetBuilder.ConnectionString)),
				("town-entry-burst-and-exit-view-cleanup", () => TestTownEntryBurstAsync(targetBuilder.ConnectionString))
			};
			foreach (var test in tests)
			{
				await test.Run().ConfigureAwait(false);
				Console.WriteLine(LogPrefix + "PASS " + test.Name);
			}
			Console.WriteLine(LogPrefix + "selftest PASS " + tests.Length.ToString(CultureInfo.InvariantCulture) + " checks");
			exitCode = 0;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine(LogPrefix + "selftest FAIL " + ex.GetType().Name + ": " + ex.Message);
			if (!string.IsNullOrEmpty(ex.StackTrace))
				Console.Error.WriteLine(ex.StackTrace);
			if (ex.InnerException != null)
				Console.Error.WriteLine(LogPrefix + "cause " + ex.InnerException.GetType().Name + ": " + ex.InnerException.Message);
		}
		finally
		{
			if (adminConnection != null && databaseName.StartsWith("s9a4_b4b6_selftest_", StringComparison.Ordinal))
			{
				try
				{
					await using var connection = new MySqlConnection(adminConnection);
					await connection.OpenAsync().ConfigureAwait(false);
					await using var drop = new MySqlCommand("DROP DATABASE IF EXISTS `" + databaseName + "`", connection);
					await drop.ExecuteNonQueryAsync().ConfigureAwait(false);
				}
				catch (Exception cleanupError)
				{
					Console.Error.WriteLine(LogPrefix + "cleanup WARN " + cleanupError.Message);
					if (exitCode == 0)
						exitCode = 1;
				}
			}
		}
		return exitCode;
	}

	private static async Task TestB2B3RemainderAsync(MySqlConnectionFactory factory)
	{
		await using MySqlWriterLease lease = await AcquireLeaseAsync(factory, "b4b6.remainder");
		const string account = "b46-acc-rem";
		await CreateAccountAsync(lease, account);
		MySqlCharacter character = await CreateCharacterFullAsync(lease, account, "Remaining", 0, 0, 1);
		int id = character.CharacterId;
		MySqlItemInstance added = await RunUowAsync(lease, uow => MySqlB3Repository.AddCharacterItemAsync(
			uow, account, id, "inventory", 2, 12345, 3, "{\"seal\":true}"));
		// Simulate the C305 gold purchase that creates the account cargo.
		await ExecuteAsync(factory,
			"UPDATE `s9_account_assets` SET `cargo_capacity` = 240 WHERE `account_id` = @a",
			("@a", account));
		MySqlItemInstance cargo = await RunUowAsync(lease, uow => MySqlB3Repository.TransferCharacterItemToAccountCargoAsync(
			uow, account, id, added.InstanceId, 1, 0));
		Assert(cargo.OwnerType == "account" && cargo.Container == "account_cargo" && cargo.SlotIndex == 0
			&& cargo.Revision == 2 && cargo.Quantity == 3 && cargo.AttributesJson != null && cargo.AttributesJson.Contains("seal"),
			"character inventory item moves into account cargo preserving instance, quantity and attributes");
		MySqlCharacterAssetSnapshot afterMove = await MySqlB3Repository.LoadCharacterAssetsAsync(factory, account, id);
		Assert(afterMove.Items.All(i => i.InstanceId != added.InstanceId), "transferred item leaves the character container");
		MySqlItemInstance back = await RunUowAsync(lease, uow => MySqlB3Repository.TransferAccountItemToCharacterAsync(
			uow, account, id, added.InstanceId, 2, "equipment", 20));
		Assert(back.OwnerType == "character" && back.Container == "equipment" && back.SlotIndex == 20 && back.Revision == 3,
			"account cargo item moves back to a character container");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow =>
			MySqlB3Repository.TransferAccountItemToCharacterAsync(uow, account, id, added.InstanceId, 3, "inventory", 1)),
			"item_not_found");
		MySqlCharacterPet pet = await RunUowAsync(lease, uow => MySqlB3Repository.AddCharacterPetAsync(
			uow, account, id, 0, 1001, 5, "{\"color\":1}"));
		Assert(pet.PetId == 1001 && pet.Level == 5 && pet.SlotIndex == 0 && pet.Revision == 1,
			"pet instance allocates a global instance ID and stores attributes");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow => MySqlB3Repository.AddCharacterPetAsync(
			uow, account, id, 0, 1002)), "slot_occupied");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow =>
			MySqlB3Repository.RemoveCharacterPetAsync(uow, account, id, pet.InstanceId, 2)), "pet_revision_conflict");
		MySqlCharacterPet removed = await RunUowAsync(lease, uow => MySqlB3Repository.RemoveCharacterPetAsync(
			uow, account, id, pet.InstanceId, 1));
		Assert(removed.InstanceId == pet.InstanceId, "pet removal returns the removed instance");
		IReadOnlyList<MySqlCharacterPet> pets = await MySqlB3Repository.LoadCharacterPetsAsync(factory, account, id);
		Assert(pets.Count == 0, "removed pet disappears from the character pet list");
	}

	private static async Task TestMailAsync(MySqlConnectionFactory factory)
	{
		await using MySqlWriterLease lease = await AcquireLeaseAsync(factory, "b4b6.mail");
		const string account = "b46-acc-mail";
		await CreateAccountAsync(lease, account);
		MySqlCharacter character = await CreateCharacterFullAsync(lease, account, "MailHero", 0, 0, 1);
		int id = character.CharacterId;
		long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60;
		var draft = new MySqlMailDraft(null, "赛丽亚", "补给", "test mail", null,
			new[] { new MySqlMailAttachmentDraft("item", 777, 2), new MySqlMailAttachmentDraft("gold", 0, 500),
				new MySqlMailAttachmentDraft("cera", 0, 300) });
		await ExpectCodeAsync(() => RunUowAsync(lease, uow => MySqlMailRepository.SendMailAsync(
			uow, account, id, "bad-sender", draft with { SenderCharacterId = 65536 }, now)), "mail_invalid");
		await ExpectCodeAsync(() => RunUowAsync(lease, uow => MySqlMailRepository.SendMailAsync(
			uow, account, id, "bad-time", draft, -1)), "mail_expiry_invalid");
		MySqlMailDelivery first = await RunUowAsync(lease, uow => MySqlMailRepository.SendMailAsync(
			uow, account, id, "mail-1", draft, now));
		Assert(first.Created && first.Mail.Attachments.Count == 3 && !first.Mail.IsRead && !first.Mail.IsDeleted,
			"mail delivery creates inbox row and itemized attachments");
		await ExpectCodeAsync(() => RunUowAsync(lease, uow => MySqlMailRepository.ClaimAttachmentAsync(
			uow, account, id, first.Mail.MailId, 0, "bad-claim-time", -1)), "mail_time_invalid");
		MySqlMailDelivery replay = await RunUowAsync(lease, uow => MySqlMailRepository.SendMailAsync(
			uow, account, id, "mail-1", draft, now));
		Assert(!replay.Created && replay.Mail.MailId == first.Mail.MailId, "replayed delivery key returns the original mail");
		var conflicting = new MySqlMailDraft(null, "赛丽亚", "不同", "different", null, Array.Empty<MySqlMailAttachmentDraft>());
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow => MySqlMailRepository.SendMailAsync(
			uow, account, id, "mail-1", conflicting, now)), "mail_delivery_conflict");
		MySqlMailboxSnapshot inbox = await MySqlMailRepository.LoadMailboxAsync(factory, account, id, now);
		Assert(inbox.Mails.Count == 1 && inbox.UnreadCount == 1, "mailbox lists delivered mail as unread");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow => MySqlMailRepository.SetMailFlagsAsync(
			uow, account, id, first.Mail.MailId, 1, null, null, true)), "mail_unclaimed_attachments");
		MySqlMail claimedItem = await RunUowAsync(lease, uow => MySqlMailRepository.ClaimAttachmentAsync(
			uow, account, id, first.Mail.MailId, 0, "claim-1", now));
		Assert(claimedItem.Attachments[0].Claimed && claimedItem.Revision == 2, "item attachment claim marks attachment and bumps mail");
		await ExpectCodeAsync(() => RunUowAsync(lease, uow => MySqlRosterRepository.DeleteCharacterByNameAsync(
			uow, account, character.Name)), "character_mail_pending");
		MySqlCharacterAssetSnapshot assets = await MySqlB3Repository.LoadCharacterAssetsAsync(factory, account, id);
		Assert(assets.Items.Count(i => i.ItemId == 777 && i.Quantity == 2) == 1, "item attachment is delivered into inventory once");
		MySqlMail claimedReplay = await RunUowAsync(lease, uow => MySqlMailRepository.ClaimAttachmentAsync(
			uow, account, id, first.Mail.MailId, 0, "claim-1", now));
		Assert(claimedReplay.Attachments[0].Claimed, "claim replay returns the claimed mail");
		MySqlCharacterAssetSnapshot assetsAfterReplay = await MySqlB3Repository.LoadCharacterAssetsAsync(factory, account, id);
		Assert(assetsAfterReplay.Items.Count(i => i.ItemId == 777) == 1, "claim replay does not duplicate items");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow => MySqlMailRepository.ClaimAttachmentAsync(
			uow, account, id, first.Mail.MailId, 0, "claim-2", now)), "attachment_already_claimed");
		await RunUowAsync(lease, uow => MySqlMailRepository.ClaimAttachmentAsync(
			uow, account, id, first.Mail.MailId, 1, "claim-gold", now));
		await RunUowAsync(lease, uow => MySqlMailRepository.ClaimAttachmentAsync(
			uow, account, id, first.Mail.MailId, 2, "claim-cera", now));
		MySqlCharacterAssetSnapshot afterGold = await MySqlB3Repository.LoadCharacterAssetsAsync(factory, account, id);
		Assert(afterGold.Wallets["gold"].Balance == 500, "gold attachment credits the character wallet");
		MySqlAccountAssetSnapshot accountAssets = await MySqlB3Repository.LoadAccountAssetsAsync(factory, account);
		Assert(accountAssets.Wallets["cera"].Balance == 1_000_300, "cera attachment credits the account wallet");
		MySqlMail flagged = await RunUowAsync(lease, uow => MySqlMailRepository.SetMailFlagsAsync(
			uow, account, id, first.Mail.MailId, 4, isRead: true, isSaved: true, isDeleted: null));
		Assert(flagged.IsRead && flagged.IsSaved && !flagged.IsDeleted, "mail read/save flags update with revision CAS");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow => MySqlMailRepository.SetMailFlagsAsync(
			uow, account, id, first.Mail.MailId, 4, null, null, true)), "mail_revision_conflict");
		MySqlMail deleted = await RunUowAsync(lease, uow => MySqlMailRepository.SetMailFlagsAsync(
			uow, account, id, first.Mail.MailId, 5, null, null, true));
		Assert(deleted.IsDeleted && deleted.Revision == 6, "mail without unclaimed attachments can be deleted");
		MySqlMailboxSnapshot afterDelete = await MySqlMailRepository.LoadMailboxAsync(factory, account, id, now);
		Assert(afterDelete.Mails.Count == 0 && afterDelete.UnreadCount == 0, "deleted mail leaves the default mailbox view");
		var expiring = new MySqlMailDraft(null, "赛丽亚", "限时", "expires", now + 10,
			new[] { new MySqlMailAttachmentDraft("gold", 0, 1) });
		MySqlMailDelivery exp = await RunUowAsync(lease, uow => MySqlMailRepository.SendMailAsync(
			uow, account, id, "mail-expire", expiring, now));
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow => MySqlMailRepository.ClaimAttachmentAsync(
			uow, account, id, exp.Mail.MailId, 0, "claim-expired", now + 20)), "mail_expired");
		Assert(await RunUowAsync(lease, uow => MySqlRosterRepository.DeleteCharacterIdentityAsync(uow, account, id)),
			"expired attachments cannot permanently block character deletion");
	}

	private static async Task TestRelationsAsync(MySqlConnectionFactory factory)
	{
		await using MySqlWriterLease lease = await AcquireLeaseAsync(factory, "b4b6.relations");
		const string account = "b46-acc-rel";
		await CreateAccountAsync(lease, account);
		MySqlCharacter first = await CreateCharacterFullAsync(lease, account, "GuildMaster", 0, 0, 1);
		MySqlCharacter second = await CreateCharacterFullAsync(lease, account, "GuildMember", 1, 1, 1);
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow => MySqlB5Repository.CreateGuildAsync(
			uow, account, first.CharacterId, "Dawn")), "gold_insufficient");
		await AddGoldAsync(lease, account, first.CharacterId, 400_000, 1);
		MySqlGuildSnapshot guild = await RunUowAsync(lease, uow => MySqlB5Repository.CreateGuildAsync(
			uow, account, first.CharacterId, "Dawn", "welcome"));
		Assert(guild.Guild.Name == "Dawn" && guild.Guild.LeaderCharacterId == first.CharacterId
			&& guild.Members.Count == 1 && guild.Members[0].Grade == "master", "guild creation charges gold and seals master");
		MySqlCharacterAssetSnapshot firstAssets = await MySqlB3Repository.LoadCharacterAssetsAsync(factory, account, first.CharacterId);
		Assert(firstAssets.Wallets["gold"].Balance == 100_000, "guild creation deducts 300000 gold");
		await AddGoldAsync(lease, account, second.CharacterId, 10_000, 1);
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow => MySqlB5Repository.CreateGuildAsync(
			uow, account, second.CharacterId, "dawn")), "guild_name_taken");
		MySqlGuildApplication app = await RunUowAsync(lease, uow => MySqlB5Repository.ApplyGuildAsync(
			uow, account, second.CharacterId, guild.Guild.GuildId, "please", 1000));
		Assert(app.GuildId == guild.Guild.GuildId && app.Message == "please", "guild application is stored");
		MySqlGuildMember joined = await RunUowAsync(lease, uow => MySqlB5Repository.ApproveApplicationAsync(
			uow, account, first.CharacterId, second.CharacterId, 1001));
		Assert(joined.Grade == "member" && joined.GuildId == guild.Guild.GuildId, "approval writes membership");
		await ExpectCodeAsync(() => RunUowAsync(lease, uow => MySqlRosterRepository.DeleteCharacterByNameAsync(
			uow, account, first.Name)), "character_in_guild");
		await ExpectCodeAsync(() => RunUowAsync(lease, uow => MySqlRosterRepository.DeleteCharacterIdentityAsync(
			uow, account, second.CharacterId)), "character_in_guild");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow => MySqlB5Repository.ApplyGuildAsync(
			uow, account, second.CharacterId, guild.Guild.GuildId, "again", 1002)), "guild_already_joined");
		MySqlGuildMember officer = await RunUowAsync(lease, uow => MySqlB5Repository.SetGuildGradeAsync(
			uow, account, first.CharacterId, second.CharacterId, "officer"));
		Assert(officer.Grade == "officer" && officer.Revision == 2, "master promotes member to officer");
		MySqlGuildMember donated = await RunUowAsync(lease, uow => MySqlB5Repository.DonateGuildAsync(
			uow, account, second.CharacterId, 4000, 202650));
		Assert(donated.ContributionWeek == 4000 && donated.ContributionTotal == 4000,
			"guild donation moves gold into contribution");
		MySqlGuildSnapshot afterDonate = await MySqlB5Repository.LoadGuildAsync(factory, account, guild.Guild.GuildId);
		Assert(afterDonate != null && afterDonate.Guild.CargoGold == 4000 && afterDonate.Members.Count == 2,
			"guild snapshot projects member roster and cargo gold");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, async uow =>
		{
			await MySqlB5Repository.LeaveGuildAsync(uow, account, first.CharacterId);
			return true;
		}), "guild_master_must_transfer");
		await RunUowAsync(lease, async uow => { await MySqlB5Repository.LeaveGuildAsync(uow, account, second.CharacterId); return true; });
		await RunUowAsync(lease, async uow => { await MySqlB5Repository.LeaveGuildAsync(uow, account, first.CharacterId); return true; });
		MySqlGuildSnapshot gone = await MySqlB5Repository.LoadGuildAsync(factory, account, guild.Guild.GuildId);
		Assert(gone == null, "last master leaving disbands the guild");
		await RunUowAsync(lease, uow => MySqlB5Repository.AddFriendAsync(uow, account, first.CharacterId, "GuildMember", 2000));
		await RunUowAsync(lease, uow => MySqlB5Repository.AddBlockAsync(uow, account, "other-account", "BlockedOne", "gd", "note", 2001));
		MySqlSocialSnapshot social = await MySqlB5Repository.LoadSocialSnapshotAsync(factory, account, first.CharacterId);
		Assert(social.FriendCharacterIds.Count == 1 && social.FriendCharacterIds[0] == second.CharacterId
			&& social.Blocks.Count == 1 && social.Blocks[0].BlockedName == "BlockedOne" && social.Marriage == null,
			"social snapshot reads friends, blocks and no marriage");
		Assert(await RunUowAsync(lease, uow => MySqlB5Repository.RemoveFriendAsync(
			uow, account, first.CharacterId, second.CharacterId)), "friend removal succeeds");
		Assert(await RunUowAsync(lease, uow => MySqlB5Repository.RemoveBlockAsync(
			uow, account, "other-account")), "block removal succeeds");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow => MySqlB5Repository.BindMarriageAsync(
			uow, account, first.CharacterId, second.CharacterId, 0)), "marriage_level_required");
		ulong to31 = CharStore.TotalExpForLevel(31);
		await RunUowAsync(lease, uow => MySqlB2Repository.AddExperienceAsync(uow, account, first.CharacterId, 1, to31));
		await RunUowAsync(lease, uow => MySqlB2Repository.AddExperienceAsync(uow, account, second.CharacterId, 1, to31));
		MySqlCharacter sameJob = await CreateCharacterFullAsync(lease, account, "Partner", 0, 2, 1);
		await RunUowAsync(lease, uow => MySqlB2Repository.AddExperienceAsync(uow, account, sameJob.CharacterId, 1, to31));
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow => MySqlB5Repository.BindMarriageAsync(
			uow, account, first.CharacterId, sameJob.CharacterId, 0)), "marriage_pair_invalid");
		MySqlMarriageRecord bond = await RunUowAsync(lease, uow => MySqlB5Repository.BindMarriageAsync(
			uow, account, first.CharacterId, second.CharacterId, 0, 3000));
		Assert(bond.State == 1 && bond.RingLevel == 0, "marriage binds different-job level 30 characters on one account");
		await ExpectCodeAsync(() => RunUowAsync(lease, uow => MySqlRosterRepository.DeleteCharacterIdentityAsync(
			uow, account, first.CharacterId)), "character_marriage_active");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow => MySqlB5Repository.BindMarriageAsync(
			uow, account, first.CharacterId, second.CharacterId, 0)), "marriage_already_paired");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow => MySqlB5Repository.UpdateMarriageStateAsync(
			uow, account, bond.MarriageId, 1, 4, 1, 3001, null, null, 3001)), "marriage_state_invalid");
		MySqlMarriageRecord married = await RunUowAsync(lease, uow => MySqlB5Repository.UpdateMarriageStateAsync(
			uow, account, bond.MarriageId, 1, 2, 1, 3001, null, null, 3001));
		Assert(married.State == 2 && married.MarriedAtUnix == 3001 && married.Revision == 2,
			"marriage state/ring update uses revision CAS");
		await ExpectCodeAsync(() => RunUowAsync(lease, uow => MySqlRosterRepository.DeleteCharacterByNameAsync(
			uow, account, second.Name)), "character_marriage_active");
		await RunUowAsync(lease, async uow => { await MySqlB5Repository.SeparateMarriageAsync(uow, account, bond.MarriageId, 2, 3002); return true; });
		Assert(await MySqlB5Repository.LoadMarriageAsync(factory, first.CharacterId) == null,
			"separation clears active marriage membership");
		MySqlSocialSnapshot afterSeparate = await MySqlB5Repository.LoadSocialSnapshotAsync(factory, account, first.CharacterId);
		Assert(afterSeparate.Marriage == null, "separated character has no active marriage in snapshot");
		Assert(await RunUowAsync(lease, uow => MySqlRosterRepository.DeleteCharacterByNameAsync(uow, account, first.Name))
			== first.CharacterId, "former members can be deleted after leaving and separating");
	}

	private static async Task TestProgressAsync(MySqlConnectionFactory factory)
	{
		await using MySqlWriterLease lease = await AcquireLeaseAsync(factory, "b4b6.progress");
		const string account = "b46-acc-prog";
		await CreateAccountAsync(lease, account);
		DateTimeOffset day1 = new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.FromHours(8));
		MySqlCharacter character = await CreateCharacterFullAsync(lease, account, "ProgressHero", 0, 0, 1, day1.UtcDateTime);
		int id = character.CharacterId;
		DateTimeOffset day1Early = new DateTimeOffset(2026, 12, 31, 5, 59, 0, TimeSpan.FromHours(8));
		DateTimeOffset day2 = new DateTimeOffset(2026, 12, 31, 6, 1, 0, TimeSpan.FromHours(8));
		MySqlCharacterFatigue initial = await RunUowAsync(lease, uow =>
			MySqlB6Repository.EnsureFatigueAsync(uow, account, id, day1));
		Assert(initial.Fatigue == 156 && initial.FatigueLimit == 156 && initial.DayKey == "20261230" && initial.Revision == 1,
			"new character fatigue starts at 156 for the UTC+8 06:00 game day");
		MySqlCharacterFatigue reduced = await RunUowAsync(lease, uow =>
			MySqlB6Repository.AdjustFatigueAsync(uow, account, id, -56, 1));
		Assert(reduced.Fatigue == 100 && reduced.Revision == 2, "fatigue consumption is CAS guarded");
		MySqlCharacterFatigue sameDay = await RunUowAsync(lease, uow =>
			MySqlB6Repository.EnsureFatigueAsync(uow, account, id, day1Early));
		Assert(sameDay.DayKey == "20261230" && sameDay.Fatigue == 100 && sameDay.Revision == 2,
			"05:59 UTC+8 remains in the same game day");
		MySqlCharacterFatigue nextDay = await RunUowAsync(lease, uow =>
			MySqlB6Repository.EnsureFatigueAsync(uow, account, id, day2));
		Assert(nextDay.DayKey == "20261231" && nextDay.Fatigue == 156 && nextDay.Revision == 3,
			"06:00 UTC+8 rollover refills fatigue once");
		MySqlCharacterFatigue rollback = await RunUowAsync(lease, uow =>
			MySqlB6Repository.EnsureFatigueAsync(uow, account, id, day1));
		Assert(rollback.DayKey == "20261231" && rollback.Fatigue == 156 && rollback.Revision == 3,
			"clock rollback does not undo the newer fatigue day");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow =>
			MySqlB6Repository.AdjustFatigueAsync(uow, account, id, -157, 3)), "fatigue_out_of_range");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow =>
			MySqlB6Repository.AdjustFatigueAsync(uow, account, id, -1, 2)), "fatigue_revision_conflict");
		await RunUowAsync(lease, uow => MySqlB6Repository.SetAccountTutorialFlagAsync(uow, account, "tutorial_basic", true));
		await RunUowAsync(lease, uow => MySqlB6Repository.SetAccountTutorialFlagAsync(uow, account, "tutorial_basic", true));
		IReadOnlyDictionary<string, bool> flags = await MySqlB6Repository.LoadAccountTutorialFlagsAsync(factory, account);
		Assert(flags.Count == 1 && flags["tutorial_basic"], "account tutorial flags are idempotent");
		MySqlAdventureGroup adventure = await RunUowAsync(lease, uow =>
			MySqlB6Repository.RecordAdventureLoginDayAsync(uow, account, day1));
		Assert(adventure.LoginDays == 1 && adventure.LastLoginDay == "20261230" && adventure.Revision == 1,
			"adventure login day increments once per UTC+8 day");
		adventure = await RunUowAsync(lease, uow => MySqlB6Repository.RecordAdventureLoginDayAsync(uow, account, day1));
		Assert(adventure.LoginDays == 1 && adventure.Revision == 1, "same-day adventure login does not double count");
		adventure = await RunUowAsync(lease, uow => MySqlB6Repository.RecordAdventureLoginDayAsync(uow, account, day2));
		Assert(adventure.LoginDays == 2 && adventure.Revision == 2, "next-day adventure login increments login days");
		adventure = await RunUowAsync(lease, uow => MySqlB6Repository.RegisterAdventureNameAsync(uow, account, "AdventureOne"));
		Assert(adventure.Name == "AdventureOne" && adventure.NameKey == "ADVENTUREONE" && adventure.Revision == 3,
			"adventure name registration stores normalized key");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow =>
			MySqlB6Repository.RegisterAdventureNameAsync(uow, account, "12345678901234567")), "adventure_name_invalid");
		MySqlCharacterCounter counter = await RunUowAsync(lease, uow =>
			MySqlB6Repository.AdjustCounterAsync(uow, account, id, "daily-entry", "20261230", 1, 3));
		Assert(counter.Used == 1 && counter.Revision == 1, "counter insert starts at requested delta");
		counter = await RunUowAsync(lease, uow =>
			MySqlB6Repository.AdjustCounterAsync(uow, account, id, "daily-entry", "20261230", 2, 3));
		Assert(counter.Used == 3 && counter.Revision == 2, "counter updates within maximum");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow =>
			MySqlB6Repository.AdjustCounterAsync(uow, account, id, "daily-entry", "20261230", 1, 3)), "counter_out_of_range");
		MySqlRewardGrantResult reward = await RunUowAsync(lease, uow => MySqlB6Repository.GrantRewardAsync(
			uow, account, id, "reward-1", "{\"id\":1}", new[] { new MySqlRewardItem(111, 2) }, 100, 50));
		Assert(reward.Granted && reward.AddedItems == 1, "reward grant adds items and currency with a receipt");
		MySqlRewardGrantResult rewardReplay = await RunUowAsync(lease, uow => MySqlB6Repository.GrantRewardAsync(
			uow, account, id, "reward-1", "{\"id\":1}", new[] { new MySqlRewardItem(111, 2) }, 100, 50));
		Assert(!rewardReplay.Granted && rewardReplay.AddedItems == 0, "same reward receipt returns original result once");
		await ExpectCodeAsync(async () => await RunUowAsync(lease, uow => MySqlB6Repository.GrantRewardAsync(
			uow, account, id, "reward-1", "{\"id\":2}", Array.Empty<MySqlRewardItem>())), "reward_receipt_conflict");
		foreach (var changed in new[] { (Item: new MySqlRewardItem(111, 2), Gold: 101, Cera: 50),
			(Item: new MySqlRewardItem(111, 3), Gold: 100, Cera: 50),
			(Item: new MySqlRewardItem(111, 2, "{\"flag\":true}"), Gold: 100, Cera: 50),
			(Item: new MySqlRewardItem(111, 2), Gold: 100, Cera: 51) })
			await ExpectCodeAsync(() => RunUowAsync(lease, uow => MySqlB6Repository.GrantRewardAsync(
				uow, account, id, "reward-1", "{\"id\":1}", new[] { changed.Item }, changed.Gold, changed.Cera)),
				"reward_receipt_conflict");
		MySqlCharacterAssetSnapshot assets = await MySqlB3Repository.LoadCharacterAssetsAsync(factory, account, id);
		MySqlAccountAssetSnapshot accountAssets = await MySqlB3Repository.LoadAccountAssetsAsync(factory, account);
		Assert(assets.Wallets["gold"].Balance == 100 && accountAssets.Wallets["cera"].Balance == 1_000_050
			&& assets.Items.Count(i => i.ItemId == 111 && i.Quantity == 2) == 1,
			"reward grant lands items, gold and cera once");
		MySqlCharacter questChar = await CreateCharacterFullAsync(lease, account, "QuestHero", 0, 1, 1);
		await RunUowAsync(lease, uow => MySqlB2Repository.SetQuestsAsync(
			uow, account, questChar.CharacterId, 1, Array.Empty<int>(), new[] { 6404 }));
		MySqlRewardGrantResult? guide = await RunUowAsync(lease, uow =>
			MySqlB6Repository.GrantGuideQuestRewardAsync(uow, account, questChar.CharacterId));
		Assert(guide != null && guide.Granted && guide.AddedItems == 1, "completed quest 6404 pays item 490014161 x2 once");
		MySqlRewardGrantResult? guideReplay = await RunUowAsync(lease, uow =>
			MySqlB6Repository.GrantGuideQuestRewardAsync(uow, account, questChar.CharacterId));
		Assert(guideReplay != null && !guideReplay.Granted && guideReplay.AddedItems == 0,
			"guide quest reward replay does not grant again");
		MySqlCharacterAssetSnapshot guideAssets = await MySqlB3Repository.LoadCharacterAssetsAsync(factory, account, questChar.CharacterId);
		Assert(guideAssets.Items.Count(i => i.ItemId == 490014161 && i.Quantity == 2) == 1,
			"guide quest reward item exists once with quantity 2");
		// B6 reward receipts: legacy dungeon_reward_receipts keys mirror into
		// s9_character_reward_receipts under a namespaced key; over-long or
		// non-ASCII legacy keys fall back to a SHA-256 key but keep the original
		// key in payload_json for selection replay.
		const string legacyKey = "pickup:638000000000000000:3";
		string longLegacyKey = "blade-song-badge:400001401:" + new string('x', 90);
		const string nonAsciiLegacyKey = "pickup:638000000000000000:\u4e2d\u6587";
		Assert(MySqlB6Repository.LegacyRewardReceiptKey(legacyKey) == "dungeon-reward:" + legacyKey,
			"short ASCII legacy receipt keys keep their readable form");
		string hashedLong = MySqlB6Repository.LegacyRewardReceiptKey(longLegacyKey);
		string hashedNonAscii = MySqlB6Repository.LegacyRewardReceiptKey(nonAsciiLegacyKey);
		Assert(hashedLong.StartsWith("dungeon-reward:sha256:", StringComparison.Ordinal) && hashedLong.Length <= 96
			&& hashedNonAscii.StartsWith("dungeon-reward:sha256:", StringComparison.Ordinal) && hashedNonAscii.Length <= 96,
			"over-long or non-ASCII legacy keys use a bounded hashed receipt key");
		foreach (string legacy in new[] { legacyKey, longLegacyKey, nonAsciiLegacyKey })
		{
			string receiptKey = MySqlB6Repository.LegacyRewardReceiptKey(legacy);
			string payload = MySqlB6Repository.LegacyRewardReceiptPayload(legacy);
			Assert(await RunUowAsync(lease, uow => MySqlB6Repository.EnsureLegacyRewardReceiptAsync(
				uow, id, receiptKey, payload)).ConfigureAwait(false), "legacy reward receipt writes once");
			Assert(!await RunUowAsync(lease, uow => MySqlB6Repository.EnsureLegacyRewardReceiptAsync(
				uow, id, receiptKey, payload)).ConfigureAwait(false), "legacy reward receipt replay is idempotent");
		}
		IReadOnlyList<string> legacyReceipts = await MySqlB6Repository
			.LoadLegacyRewardReceiptKeysAsync(factory, account, id).ConfigureAwait(false);
		Assert(legacyReceipts.Count == 3 && legacyReceipts.Contains(legacyKey)
			&& legacyReceipts.Contains(longLegacyKey) && legacyReceipts.Contains(nonAsciiLegacyKey),
			"select replay returns every legacy reward key including hashed ones");
		string[] queried = Enumerable.Range(0, 129).Select(i => $"missing:{i}").Concat(
			[legacyKey, legacyKey, longLegacyKey, nonAsciiLegacyKey, "reward-1", legacyKey.ToUpperInvariant()]).ToArray();
		var matched = await MySqlB6Repository.ReadGameplayRewardReceiptsAsync(factory, account, id, queried);
		Assert(matched.SetEquals([legacyKey, longLegacyKey, nonAsciiLegacyKey]),
			"typed lookup handles multi-batch, duplicate, missing, hashed and case-mismatched keys without a view");
		Assert((await MySqlB6Repository.ReadGameplayRewardReceiptsAsync(factory, account, questChar.CharacterId, queried)).Count == 0,
			"different character on the same account cannot read the receipt");
		await ExpectCodeAsync(() => MySqlB6Repository.ReadGameplayRewardReceiptsAsync(factory, "wrong-receipt-owner", id, queried),
			"character_not_found");
	}

	private static async Task TestSelectFlowAsync(string connectionString)
	{
		string account = "b46-acc-flow-" + Guid.NewGuid().ToString("N").Substring(0, 8);
		string other = "b46-acc-other-" + Guid.NewGuid().ToString("N").Substring(0, 8);
		DateTimeOffset day2;
		int characterId;
		int otherCharacterId;
		await using (StorageRuntime runtime = await OpenRuntimeAsync(connectionString, "b4b6.flow"))
		{
			Assert(await runtime.RegisterLocalAsync(account, "flow-password"), "flow account registers");
			MySqlCharacter created = await runtime.CreateCharacterAsync(account, "FlowHero", 0, 0, 1);
			characterId = created.CharacterId;
			string createdDay = (await MySqlB6Repository.LoadFatigueAsync(runtime.Factory, account, characterId)).DayKey;
			DateTimeOffset day1 = new(DateTime.ParseExact(createdDay, "yyyyMMdd", CultureInfo.InvariantCulture).AddHours(12),
				TimeSpan.FromHours(8));
			day2 = day1.AddDays(1);
			await using (MySqlUnitOfWork uow = await runtime.Lease.BeginUnitOfWorkAsync())
			{
				await MySqlB2Repository.SetQuestsAsync(uow, account, characterId, 1, Array.Empty<int>(), new[] { 6404 });
				await uow.CommitAsync();
			}
			var initial = await MySqlB2Repository.LoadCharacterStateAsync(runtime.Factory, account, characterId);
			MySqlCharacterStateData moved = await runtime.SaveCharacterExitAsync(initial, 70, 0, 123, 456, null);
			Assert(moved.TownId == 70 && moved.AreaId == 0 && moved.PosX == 123 && moved.PosY == 456
				&& moved.Revision == 3, "exit stores B2 state position");
			MySqlSessionSnapshot snapshot = await runtime.SelectCharacterAsync(account, characterId, day1);
			Assert(snapshot.Character.CharacterId == characterId && snapshot.B2.State.TownId == 70
				&& snapshot.B2.State.PosX == 123 && snapshot.B2.State.PosY == 456,
				"select readback returns persisted position from B2");
			Assert(snapshot.Fatigue.Fatigue == 156 && snapshot.Fatigue.DayKey == createdDay,
				"select readback includes B6 fatigue day balance");
			Assert(snapshot.Duel.Grade == MySqlB6Repository.InitialDuelGrade
				&& snapshot.Duel.WinPoint == MySqlB6Repository.InitialDuelWinPoint
				&& snapshot.Duel.Wins == MySqlB6Repository.InitialDuelWins, "select readback includes duel record");
			Assert(snapshot.AdventureGroup.LoginDays == 1 && snapshot.AdventureGroup.LastLoginDay == createdDay,
				"select records account adventure login day once");
			Assert(snapshot.B3.Items.Count(i => i.ItemId == 490014161 && i.Quantity == 2) == 1,
				"select pays completed guide quest 6404 once");
			Assert(snapshot.Mailbox.Mails.Count == 0, "fresh character has no mail before level 100");
			await using (MySqlUnitOfWork uow = await runtime.Lease.BeginUnitOfWorkAsync())
			{
				MySqlCharacterDuelRecord duel = await MySqlB6Repository.UpdateDuelRecordAsync(uow, account, characterId, 1,
					wins: 101);
				Assert(duel.Wins == 101 && duel.Revision == 2, "duel record update is CAS guarded");
				await MySqlB6Repository.AdjustCounterAsync(uow, account, characterId, "daily-entry", "20261230", 1, 5);
				await uow.CommitAsync();
			}
			MySqlCharacterStateData exited = await runtime.SaveCharacterExitAsync(snapshot.B2, 71, 1, 200, 300, null);
			Assert(exited.Revision == 4 && exited.TownId == 71, "second exit persists the updated town position");
			MySqlCharacter maxChar = await runtime.CreateCharacterAsync(account, "MaxHero", 0, 1, 1);
			await using (MySqlUnitOfWork uow = await runtime.Lease.BeginUnitOfWorkAsync())
			{
				await MySqlB2Repository.AddExperienceAsync(uow, account, maxChar.CharacterId, 1,
					CharStore.TotalExpForLevel(100));
				await uow.CommitAsync();
			}
			Assert(await runtime.RegisterLocalAsync(other, "other-password"), "other account registers");
			otherCharacterId = (await runtime.CreateCharacterAsync(other, "OtherHero", 0, 0, 1)).CharacterId;
			await ExpectCodeAsync(async () => await runtime.SelectCharacterAsync(account, otherCharacterId, day1),
				"character_not_found");
		}
		// Restart: a new StorageRuntime on the same database reads committed state back.
		await using (StorageRuntime restarted = await OpenRuntimeAsync(connectionString, "b4b6.flow"))
		{
			MySqlSessionSnapshot restored = await restarted.SelectCharacterAsync(account, characterId, day2);
			Assert(restored.B2.State.TownId == 71 && restored.B2.State.AreaId == 1
				&& restored.B2.State.PosX == 200 && restored.B2.State.PosY == 300,
				"restart readback preserves exit position");
			Assert(restored.Fatigue.Fatigue == 156 && restored.Fatigue.DayKey == FatigueRules.FatigueDay(day2)
				&& restored.Fatigue.Revision == 2, "restart select rolls fatigue to the new day once");
			Assert(restored.Duel.Wins == 101 && restored.Duel.Revision == 2, "restart readback preserves duel record");
			Assert(restored.AdventureGroup.LoginDays == 2 && restored.AdventureGroup.LastLoginDay == FatigueRules.FatigueDay(day2),
				"restart select increments adventure login day once per day");
			Assert(restored.B3.Items.Count(i => i.ItemId == 490014161 && i.Quantity == 2) == 1,
				"restart select does not pay the guide quest reward again");
			Assert(restored.Counters.Any(c => c.CounterKey == "daily-entry" && c.PeriodKey == "20261230" && c.Used == 1),
				"restart readback preserves daily counters");
			MySqlCharacterStateData exit = await restarted.SaveCharacterExitAsync(restored.B2, 38, 1, 450, 234, null);
			Assert(exit.TownId == 38 && exit.Revision == 5, "new runtime can exit the restored character");
			MySqlCharacter maxCharacter = (await restarted.LoadRosterAsync(account)).Characters.Single(c => c.Name == "MaxHero");
			MySqlSessionSnapshot maxSnapshot = await restarted.SelectCharacterAsync(account, maxCharacter.CharacterId, day2);
			Assert(maxSnapshot.Mailbox.Mails.Count == 1 && maxSnapshot.Mailbox.Mails[0].MailKey == MySqlB6Repository.Level100MailKey
				&& maxSnapshot.Mailbox.Mails[0].Attachments.Count >= 5,
				"select delivers the level 100 mail once");
			MySqlSessionSnapshot maxAgain = await restarted.SelectCharacterAsync(account, maxCharacter.CharacterId, day2);
			Assert(maxAgain.Mailbox.Mails.Count == 1, "second select does not duplicate the level 100 mail");
		}
	}

	private static async Task TestExitConflictsAsync(string connectionString)
	{
		const string account = "b46-exit-cas";
		await using StorageRuntime runtime = await OpenRuntimeAsync(connectionString, "b4b6.exit-cas");
		Assert(await runtime.RegisterLocalAsync(account, "exit-password"), "exit account created");
		int id = (await runtime.CreateCharacterAsync(account, "ExitHero", 0, 0, 1)).CharacterId;
		await RunUowAsync(runtime.Lease, uow => MySqlB2Repository.AddExperienceAsync(uow, account, id, 1,
			CharStore.TotalExpForLevel(50)));
		var selected = (await runtime.SelectCharacterAsync(account, id)).B2;
		var street = new TownResume(17, 1, 1320, 190, 5);
		await ExpectCodeAsync(() => runtime.SaveCharacterExitAsync(selected, 38, 1, 450, 234,
			new TownResume(38, 1, 450, 234, 5)), "public_town_invalid");
		await RunUowAsync(runtime.Lease, uow => MySqlB2Repository.SaveDocumentAsync(uow, account, id, TownResume.Key,
			1, "{\"Future\":{\"v\":7}}", 0));
		await ExpectCodeAsync(() => runtime.SaveCharacterExitAsync(selected, 17, 1, 1320, 190, street),
			"document_revision_conflict");
		var fresh = (await runtime.SelectCharacterAsync(account, id)).B2;
		Assert(fresh.State == selected.State, "failed document CAS rolls the position back");
		await runtime.SaveCharacterExitAsync(fresh, 17, 1, 1320, 190, street);
		await ExpectCodeAsync(() => runtime.SaveCharacterExitAsync(fresh, 38, 1, 450, 234, null), "state_revision_conflict");
		var saved = (await runtime.SelectCharacterAsync(account, id)).B2;
		Assert(saved.State.TownId == 17 && saved.Documents[TownResume.Key].Revision == 2,
			"late exit does not overwrite newer state");
		await runtime.SaveCharacterExitAsync(saved, 38, 1, 450, 234, null);
		var room = (await runtime.SelectCharacterAsync(account, id)).B2;
		var doc = room.Documents[TownResume.Key];
		using var json = System.Text.Json.JsonDocument.Parse(doc.BodyJson);
		Assert(room.State.TownId == 38 && doc.Revision == 2 && json.RootElement.GetProperty("Town").GetInt32() == 17
			&& json.RootElement.GetProperty("Future").GetProperty("v").GetInt32() == 7,
			"room exit preserves the street and unknown document fields");
	}

	// Covers the session write-through lifecycle end to end: the live legacy
	// view commits a session state (level/exp/gold/items/expansions/fatigue/duel),
	// the write-through persists a session_state document (crash recovery), the
	// exit reconcile mirrors every domain into the structured rows and deletes
	// the document, and a fresh runtime re-select reads the reconciled values
	// back from MySQL so a re-select can never roll progress back.
	private static async Task TestSessionWriteThroughAsync(string connectionString)
	{
		const string account = "b46-session-view";
		const int boughtItemId = 490014161;
		const int boughtItemCount = 25;
		await using StorageRuntime runtime = await OpenRuntimeAsync(connectionString, "b4b6.session-view");
		Assert(await runtime.RegisterLocalAsync(account, "session-password"), "session account registers");
		MySqlCharacter created = await runtime.CreateCharacterAsync(account, "SessionHero", 0, 0, 1);
		int id = created.CharacterId;
		Assert(MySqlB3Repository.CreationPersonalCargoStage == 0 && MySqlB3Repository.CreationAccountCargoCapacity == 0,
			"cargo creation defaults follow the staged expansion rules");
		var freshAssets = await MySqlB3Repository.LoadAccountAssetsAsync(runtime.Factory, account);
		Assert(freshAssets.Assets.CargoCapacity == 0, "account cargo starts locked until the gold purchase creates it");
		var snapshot = await runtime.SelectCharacterAsync(account, id);
		Assert(snapshot.B3.Containers.PersonalCargoExpansionStage == 0,
			"personal cargo starts at stage 0 (8 slots) instead of fully open");

		// Simulate the live session view after gameplay: level ups, quest exp,
		// dungeon fatigue, a purchased inventory expansion and a picked item.
		ulong finalExp = CharStore.TotalExpForLevel(18);
		var root = System.Text.Json.Nodes.JsonNode.Parse(CharStore.NewState(0, 1, 1))!.AsObject();
		root["exp"] = finalExp;
		root["gold"] = 25000;
		root["fatigue"] = 100;
		root["sp_spent"] = 120;
		root["inventory_expansion_stage"] = 2;
		root["personal_cargo_expansion_stage"] = 3;
		root["duel_wins"] = 7;
		root["inventory"] = new System.Text.Json.Nodes.JsonArray(
			new System.Text.Json.Nodes.JsonArray(10, boughtItemId, boughtItemCount));
		string finalStateJson = root.ToJsonString();
		var final = new CharRow(id, account, 0, "SessionHero", 18, 0, finalStateJson);

		// Write-through: the enqueue + flush path persists the session_state
		// document that a crash recovers from.
		runtime.TrackSessionAccount(id, account);
		runtime.EnqueueSessionState(account, id, finalStateJson, 18);
		await runtime.FlushSessionWritesAsync(account, id).ConfigureAwait(false);
		string? crashState = await runtime.LoadSessionStateAsync(account, id).ConfigureAwait(false);
		Assert(crashState != null
			&& crashState.Contains(finalExp.ToString(System.Globalization.CultureInfo.InvariantCulture))
			&& crashState.Contains("\"gold\":25000"),
			"write-through persists a session_state document for crash recovery");

		// Account cargo (B3) changes live in the view's account snapshot. They
		// write through an account document and reconcile into s9_account_* at exit.
		const int cargoItemId = 3332;
		string cargoDoc = "{\"Capacity\":24,\"Gold\":150000,\"Items\":[[0," + cargoItemId
			+ ",3]],\"Attributes\":{\"unsealed\":{\"131072\":true}}}";
		runtime.EnqueueAccountDocument(account, StorageRuntime.AccountCargoDocumentKey, cargoDoc);
		await runtime.FlushSessionWritesAsync(account, id).ConfigureAwait(false);
		(string? _, string? _, string? _, string? cargoJson) = await runtime
			.LoadAccountSessionDocsAsync(account).ConfigureAwait(false);
		Assert(cargoJson != null
			&& System.Text.Json.Nodes.JsonNode.Parse(cargoJson)?["Gold"]?.GetValue<long>() == 150000,
			"write-through persists the account cargo document for crash recovery");
		var cargoExit = new StorageRuntime.MySqlAccountCargoExit(24, 150000,
			new[] { new MySqlContainerRow(0, cargoItemId, 3) },
			new Dictionary<int, string> { [0] = "{\"unsealed\":true}" });
		runtime.CommitAccountCargoDirect(account, cargoExit);
		var directCargoAssets = await MySqlB3Repository.LoadAccountAssetsAsync(runtime.Factory, account)
			.ConfigureAwait(false);
		Assert(directCargoAssets.Assets.CargoCapacity == 24 && directCargoAssets.Assets.CargoGold == 150000
			&& directCargoAssets.CargoItems.Any(i => i.SlotIndex == 0 && i.ItemId == cargoItemId && i.Quantity == 3),
			"B3 direct write commits account cargo capacity, gold and items before exit");

		// B3 cera direct write: the account point wallet follows committed view changes.
		var ceraState = System.Text.Json.Nodes.JsonNode.Parse(finalStateJson)!.AsObject();
		ceraState["cera"] = 777;
		runtime.CommitB3Direct(account, id, finalStateJson, ceraState.ToJsonString());
		var ceraAssets = await MySqlB3Repository.LoadAccountAssetsAsync(runtime.Factory, account).ConfigureAwait(false);
		Assert(ceraAssets.Wallets.TryGetValue(MySqlB3Repository.CurrencyCera, out var directCera)
			&& directCera.Balance == 777, "B3 direct write commits the account cera wallet before exit");

		// B6 direct write: fatigue and the duel record reach their MySQL rows at
		// commit time, before exit, and the tutorial flag commits on its own.
		runtime.CommitB6Direct(account, id, CharStore.NewState(0, 1, 1), finalStateJson);
		MySqlCharacterFatigue directFatigue = await MySqlB6Repository
			.LoadFatigueAsync(runtime.Factory, account, id).ConfigureAwait(false);
		MySqlCharacterDuelRecord directDuel = await MySqlB6Repository
			.LoadDuelRecordAsync(runtime.Factory, account, id).ConfigureAwait(false);
		Assert(directFatigue.Fatigue == 100, "B6 direct write commits fatigue before exit");
		Assert(directDuel.Wins == 7, "B6 direct write commits the duel record before exit");

		// B3 direct write: gold, inventory items and expansion stages reach their
		// MySQL rows at commit time, before exit reconcile runs.
		runtime.CommitB3Direct(account, id, CharStore.NewState(0, 1, 1), finalStateJson);
		var directAssets = await MySqlB3Repository.LoadCharacterAssetsAsync(runtime.Factory, account, id)
			.ConfigureAwait(false);
		Assert(directAssets.Wallets.TryGetValue(MySqlB3Repository.CurrencyGold, out var directGold)
			&& directGold.Balance == 25000, "B3 direct write commits the character gold before exit");
		Assert(directAssets.Containers.InventoryExpansionStage == 2
			&& directAssets.Containers.PersonalCargoExpansionStage == 3,
			"B3 direct write commits the bag and cargo expansion stages before exit");
		Assert(directAssets.Items.Any(i => i.Container == MySqlB3Repository.ContainerInventory
			&& i.ItemId == boughtItemId && i.Quantity == boughtItemCount),
			"B3 direct write commits inventory items before exit");
		Assert(await runtime.SetAccountTutorialFlagAsync(account, "3").ConfigureAwait(false),
			"tutorial flag direct write applies the flag");
		var directFlags = await MySqlB6Repository
			.LoadAccountTutorialFlagsAsync(runtime.Factory, account).ConfigureAwait(false);
		Assert(directFlags.TryGetValue("3", out bool directFlag3) && directFlag3,
			"tutorial flag direct write commits s9_account_tutorial_flags");

		// B6 counter map: DungeonCounts state fields map onto s9_character_counters
		// rows keyed by counter_key with their day / week / prey-week period key.
		var counterState = System.Text.Json.Nodes.JsonNode.Parse(finalStateJson)!.AsObject();
		counterState["oculus_daily"] = 2;
		counterState["fiend_weekly"] = 1;
		counterState["prey_weekly"] = 3;
		string counterStateJson = counterState.ToJsonString();
		runtime.CommitB6Direct(account, id, finalStateJson, counterStateJson);
		DateTimeOffset counterNow = DateTimeOffset.UtcNow;
		var counters = await MySqlB6Repository.LoadCountersAsync(runtime.Factory, account, id).ConfigureAwait(false);
		Assert(counters.Any(c => c.CounterKey == "oculus_daily"
			&& c.PeriodKey == CharStore.DungeonCountsDay(counterNow) && c.Used == 2),
			"B6 counter map writes dungeon daily counters with the day period key");
		Assert(counters.Any(c => c.CounterKey == "fiend_weekly"
			&& c.PeriodKey == CharStore.DungeonCountsWeek(counterNow) && c.Used == 1),
			"B6 counter map writes dungeon weekly counters with the Thursday week key");
		Assert(counters.Any(c => c.CounterKey == "prey_weekly"
			&& c.PeriodKey == CharStore.PreyWeek(counterNow) && c.Used == 3),
			"B6 counter map writes raid weekly counters with the Saturday prey-week key");

		// B6 reward receipts: newly added dungeon_reward_receipts keys commit to
		// s9_character_reward_receipts at the commit point; replaying the same
		// diff stays idempotent and a fresh select replays the keys.
		const string legacyReceipt = "pickup:638000000000000000:10";
		string longReceipt = "blade-song-badge:400001401:" + new string('y', 90);
		var receiptState = System.Text.Json.Nodes.JsonNode.Parse(counterStateJson)!.AsObject();
		receiptState["dungeon_reward_receipts"] = new System.Text.Json.Nodes.JsonObject
		{
			[legacyReceipt] = true,
			[longReceipt] = true
		};
		string receiptStateJson = receiptState.ToJsonString();
		runtime.CommitB6Direct(account, id, counterStateJson, receiptStateJson);
		runtime.CommitB6Direct(account, id, counterStateJson, receiptStateJson);
		IReadOnlyList<string> storedReceipts = await MySqlB6Repository
			.LoadLegacyRewardReceiptKeysAsync(runtime.Factory, account, id).ConfigureAwait(false);
		Assert(storedReceipts.Count == 2 && storedReceipts.Contains(legacyReceipt) && storedReceipts.Contains(longReceipt),
			"B6 direct write stores legacy dungeon reward receipts");

		// B3 account materials: shared cube/soul balances map onto s9_account_materials.
		var cubeBalances = new long[CharStore.AccountCubesCubeCount];
		cubeBalances[0] = 120;
		cubeBalances[10] = 7;
		runtime.CommitAccountMaterialsDirect(account, cubeBalances);
		var materialAssets = await MySqlB3Repository.LoadAccountAssetsAsync(runtime.Factory, account)
			.ConfigureAwait(false);
		Assert(materialAssets.Materials.Any(m => m.MaterialKind == "cube" && m.MaterialId == 3033 && m.Quantity == 120),
			"account materials direct write stores cube balances in s9_account_materials");
		Assert(materialAssets.Materials.Any(m => m.MaterialKind == "soul" && m.MaterialId == 10099775 && m.Quantity == 7),
			"account materials direct write maps soul balances to the soul kind");

		// Exit reconcile: the final view is authoritative, structured domains
		// absorb it and the temporary session_state document is cleaned up.
		await runtime.ReconcileSessionExitAsync(snapshot, final, null, cargoExit).ConfigureAwait(false);
		Assert(await runtime.LoadSessionStateAsync(account, id).ConfigureAwait(false) == null,
			"exit reconcile deletes the temporary session_state document");

		// Re-select from a fresh runtime: MySQL is authoritative, no rollbacks.
		await using (StorageRuntime restarted = await OpenRuntimeAsync(connectionString, "b4b6.session-view-2"))
		{
			var restored = await restarted.SelectCharacterAsync(account, id).ConfigureAwait(false);
			Assert(restored.Character.Level == 18, "re-select keeps the session level");
			Assert(restored.B2.Growth.Exp == finalExp, "re-select keeps the session experience");
			Assert(restored.B3.Containers.InventoryExpansionStage == 2
				&& restored.B3.Containers.PersonalCargoExpansionStage == 3,
				"re-select keeps the purchased bag and cargo expansions");
			Assert(restored.B3.Items.Any(i => i.Container == MySqlB3Repository.ContainerInventory
				&& i.ItemId == boughtItemId && i.Quantity == boughtItemCount),
				"re-select keeps items gathered during the session; items="
				+ string.Join(",", restored.B3.Items.Select(i => i.Container + ":" + i.SlotIndex + ":" + i.ItemId + "x" + i.Quantity)));
			Assert(restored.B3.Wallets.TryGetValue(MySqlB3Repository.CurrencyGold, out var gold)
				&& gold.Balance == 25000, "re-select keeps the session gold");
			Assert(restored.B2.State.SpSpent == 120, "re-select keeps the spent SP");
			Assert(restored.Fatigue.Fatigue == 100, "re-select keeps the dungeon fatigue");
			Assert(restored.Duel.Wins == 7, "re-select keeps the duel progress");
			var restoredAssets = await MySqlB3Repository.LoadAccountAssetsAsync(restarted.Factory, account)
				.ConfigureAwait(false);
			Assert(restoredAssets.Assets.CargoCapacity == 24 && restoredAssets.Assets.CargoGold == 150000,
				"re-select keeps the account cargo capacity and gold");
			Assert(restoredAssets.CargoItems.Any(i => i.SlotIndex == 0 && i.ItemId == cargoItemId
				&& i.Quantity == 3 && i.AttributesJson != null && i.AttributesJson.Contains("unsealed")),
				"re-select keeps the account cargo items and attributes");
			Assert(restored.AccountTutorialFlags.TryGetValue("3", out bool restoredFlag3) && restoredFlag3,
				"re-select keeps the directly committed tutorial flag");
			Assert(restored.Counters.Any(c => c.CounterKey == "oculus_daily" && c.Used == 2)
				&& restored.Counters.Any(c => c.CounterKey == "prey_weekly" && c.Used == 3),
				"re-select keeps the mapped dungeon counters");
			Assert(restored.LegacyRewardReceipts.Count == 2 && restored.LegacyRewardReceipts.Contains(legacyReceipt)
				&& restored.LegacyRewardReceipts.Contains(longReceipt),
				"re-select replays legacy dungeon reward receipts from MySQL");
			string? mergedReceiptState = CharStore.MergeMySqlRewardReceiptStateJson(finalStateJson,
				restored.LegacyRewardReceipts);
			Assert(mergedReceiptState != null
				&& System.Text.Json.Nodes.JsonNode.Parse(mergedReceiptState)?["dungeon_reward_receipts"]?[legacyReceipt]?.GetValue<bool>() == true
				&& System.Text.Json.Nodes.JsonNode.Parse(mergedReceiptState)?["dungeon_reward_receipts"]?[longReceipt]?.GetValue<bool>() == true,
				"select merges replayed receipts into the legacy dungeon_reward_receipts view field");
			Assert(CharStore.MergeMySqlRewardReceiptStateJson(mergedReceiptState!, restored.LegacyRewardReceipts) == null,
				"merging replayed receipts is a no-op once present");
			var restoredMaterialAssets = await MySqlB3Repository.LoadAccountAssetsAsync(restarted.Factory, account)
				.ConfigureAwait(false);
			Assert(restoredMaterialAssets.Materials.Any(m => m.MaterialKind == "soul"
				&& m.MaterialId == 10099775 && m.Quantity == 7),
				"re-select keeps the account materials rows");
			await TestGroundMaterialAsync(restarted, account, id, finalStateJson);

			// B3 account cargo creation (C305) direct command.
			const string cargoAccount = "b46-cargo-direct";
			Assert(await restarted.RegisterLocalAsync(cargoAccount, "session-password"),
				"cargo account registers");
			MySqlCharacter cargoHero = await restarted.CreateCharacterAsync(cargoAccount, "CargoHero", 0, 0, 1);
			Assert(!await restarted.CreateAccountCargoAsync(cargoAccount, cargoHero.CharacterId),
				"account cargo creation requires level 60");
			await using (MySqlUnitOfWork levelUow = await restarted.Lease.BeginUnitOfWorkAsync())
			{
				await MySqlB2Repository.SetCharacterLevelAsync(levelUow, cargoAccount, cargoHero.CharacterId, 60);
				await MySqlB3Repository.AdjustGoldAsync(levelUow, cargoAccount, cargoHero.CharacterId, 150_000, 1);
				await levelUow.CommitAsync();
			}
			Assert(await restarted.CreateAccountCargoAsync(cargoAccount, cargoHero.CharacterId),
				"account cargo creation commits for a level 60 character with 100000 gold");
			var cargoAccountAssets = await MySqlB3Repository.LoadAccountAssetsAsync(restarted.Factory, cargoAccount)
				.ConfigureAwait(false);
			Assert(cargoAccountAssets.Assets.CargoCapacity == 1,
				"account cargo creation opens capacity 1");
			var cargoHeroAssets = await MySqlB3Repository
				.LoadCharacterAssetsAsync(restarted.Factory, cargoAccount, cargoHero.CharacterId).ConfigureAwait(false);
			Assert(cargoHeroAssets.Wallets[MySqlB3Repository.CurrencyGold].Balance == 50_000,
				"account cargo creation deducts 100000 gold");
			Assert(!await restarted.CreateAccountCargoAsync(cargoAccount, cargoHero.CharacterId),
				"account cargo creation is rejected once already open");

			// C306 upgrade: 1→8 costs 2,000,000 gold.
			var heroWalletNow = await MySqlB3Repository
				.LoadCharacterAssetsAsync(restarted.Factory, cargoAccount, cargoHero.CharacterId).ConfigureAwait(false);
			await using (MySqlUnitOfWork upgradeGoldUow = await restarted.Lease.BeginUnitOfWorkAsync())
			{
				await MySqlB3Repository.AdjustGoldAsync(upgradeGoldUow, cargoAccount, cargoHero.CharacterId, 2_000_000,
					heroWalletNow.Wallets[MySqlB3Repository.CurrencyGold].Revision);
				await upgradeGoldUow.CommitAsync();
			}
			Assert(await restarted.UpgradeAccountCargoAsync(cargoAccount, cargoHero.CharacterId, ""),
				"account cargo upgrade 1→8 commits with 2,000,000 gold");
			var afterUpgrade = await MySqlB3Repository.LoadAccountAssetsAsync(restarted.Factory, cargoAccount)
				.ConfigureAwait(false);
			Assert(afterUpgrade.Assets.CargoCapacity == 8, "account cargo upgrade sets capacity 8");
			var heroAfterUpgrade = await MySqlB3Repository
				.LoadCharacterAssetsAsync(restarted.Factory, cargoAccount, cargoHero.CharacterId).ConfigureAwait(false);
			Assert(heroAfterUpgrade.Wallets[MySqlB3Repository.CurrencyGold].Balance == 50_000,
				"account cargo upgrade deducts 2,000,000 gold");

			// C64 cash purchase: 8→16 costs cera.
			long ceraBefore = afterUpgrade.Wallets[MySqlB3Repository.CurrencyCera].Balance;
			Assert(await restarted.BuyAccountCargoAsync(cargoAccount, cargoHero.CharacterId, 100534, 100_000),
				"account cargo cash purchase 8→16 commits");
			var afterBuy = await MySqlB3Repository.LoadAccountAssetsAsync(restarted.Factory, cargoAccount)
				.ConfigureAwait(false);
			Assert(afterBuy.Assets.CargoCapacity == 16, "account cargo cash purchase sets capacity 16");
			Assert(afterBuy.Wallets[MySqlB3Repository.CurrencyCera].Balance == ceraBefore - 100_000,
				"account cargo cash purchase deducts cera");

			// C306 material branch: 16→24 consumes 4000 × item 3037 from the bag.
			await using (MySqlUnitOfWork materialUow = await restarted.Lease.BeginUnitOfWorkAsync())
			{
				await MySqlB3Repository.AddCharacterItemAsync(materialUow, cargoAccount, cargoHero.CharacterId,
					MySqlB3Repository.ContainerInventory, 5, 3037, 4100);
				await materialUow.CommitAsync();
			}
			Assert(await restarted.UpgradeAccountCargoAsync(cargoAccount, cargoHero.CharacterId, ""),
				"account cargo upgrade 16→24 consumes 4000 cube 3037");
			var heroAfterMaterial = await MySqlB3Repository
				.LoadCharacterAssetsAsync(restarted.Factory, cargoAccount, cargoHero.CharacterId).ConfigureAwait(false);
			Assert(heroAfterMaterial.Items.Any(i => i.Container == MySqlB3Repository.ContainerInventory
				&& i.ItemId == 3037 && i.Quantity == 100), "account cargo upgrade leaves the remaining 3037 stack");
			var afterMaterial = await MySqlB3Repository.LoadAccountAssetsAsync(restarted.Factory, cargoAccount)
				.ConfigureAwait(false);
			Assert(afterMaterial.Assets.CargoCapacity == 24, "account cargo upgrade sets capacity 24");

			// C307/C308 gold deposit & withdraw through the direct command.
			Assert(await restarted.MoveAccountCargoGoldAsync(cargoAccount, cargoHero.CharacterId, true, 20_000),
				"account cargo gold deposit commits");
			var afterDeposit = await MySqlB3Repository.LoadAccountAssetsAsync(restarted.Factory, cargoAccount)
				.ConfigureAwait(false);
			Assert(afterDeposit.Assets.CargoGold == 20_000, "account cargo gold deposit stores 20000 in cargo");
			var heroAfterDeposit = await MySqlB3Repository
				.LoadCharacterAssetsAsync(restarted.Factory, cargoAccount, cargoHero.CharacterId).ConfigureAwait(false);
			Assert(heroAfterDeposit.Wallets[MySqlB3Repository.CurrencyGold].Balance == 30_000,
				"account cargo gold deposit deducts from the character wallet");
			Assert(await restarted.MoveAccountCargoGoldAsync(cargoAccount, cargoHero.CharacterId, false, 15_000),
				"account cargo gold withdraw commits");
			var afterWithdraw = await MySqlB3Repository.LoadAccountAssetsAsync(restarted.Factory, cargoAccount)
				.ConfigureAwait(false);
			Assert(afterWithdraw.Assets.CargoGold == 5_000, "account cargo gold withdraw leaves 5000 in cargo");
			var heroAfterWithdraw = await MySqlB3Repository
				.LoadCharacterAssetsAsync(restarted.Factory, cargoAccount, cargoHero.CharacterId).ConfigureAwait(false);
			Assert(heroAfterWithdraw.Wallets[MySqlB3Repository.CurrencyGold].Balance == 45_000,
				"account cargo gold withdraw credits the character wallet");
			Assert(!await restarted.MoveAccountCargoGoldAsync(cargoAccount, cargoHero.CharacterId, false, 6_000),
				"account cargo gold withdraw rejects more than the cargo balance");

			// C19 direct command: the legacy plan output is applied transactionally
			// to the bag container and the account cargo snapshot.
			var c19State = System.Text.Json.Nodes.JsonNode.Parse(CharStore.NewState(0, 60, 1))!.AsObject();
			c19State["inventory"] = new System.Text.Json.Nodes.JsonArray(
				new System.Text.Json.Nodes.JsonArray(5, 3037, 40));
			string c19PlannedCargo = "{\"Capacity\":24,\"Gold\":5000,\"Items\":[[0,3037,60]],\"Attributes\":{}}";
			Assert(await restarted.MoveAccountCargoAsync(cargoAccount, cargoHero.CharacterId,
					c19State.ToJsonString(), c19PlannedCargo), "C19 direct command commits the bag and account cargo plan");
			var heroAfterC19 = await MySqlB3Repository
				.LoadCharacterAssetsAsync(restarted.Factory, cargoAccount, cargoHero.CharacterId).ConfigureAwait(false);
			Assert(heroAfterC19.Items.Any(i => i.Container == MySqlB3Repository.ContainerInventory
				&& i.ItemId == 3037 && i.Quantity == 40), "C19 direct command updates the bag stack");
			var cargoAfterC19 = await MySqlB3Repository.LoadAccountAssetsAsync(restarted.Factory, cargoAccount)
				.ConfigureAwait(false);
			Assert(cargoAfterC19.CargoItems.Any(i => i.SlotIndex == 0 && i.ItemId == 3037 && i.Quantity == 60),
				"C19 direct command stores the deposited cargo item");
			// Reader migration primitive: the MySQL snapshot matches AccountCargoSnapshot's shape.
			var mySqlCargoSnapshot = await restarted.LoadAccountCargoSnapshotAsync(cargoAccount).ConfigureAwait(false);
			Assert(mySqlCargoSnapshot["Capacity"]?.GetValue<int>() == 24
				&& mySqlCargoSnapshot["Gold"]?.GetValue<long>() == 5000
				&& mySqlCargoSnapshot["Items"] is System.Text.Json.Nodes.JsonArray snapItems
				&& snapItems.Any(n => n is System.Text.Json.Nodes.JsonArray row && row.Count == 3
					&& row[1]?.ToString() == "3037" && row[2]?.ToString() == "60"),
				"LoadAccountCargoSnapshotAsync builds the legacy snapshot shape from MySQL");
		}
	}

	private static async Task<StorageRuntime> OpenRuntimeAsync(string connectionString, string scope)
	{
		var builder = new MySqlConnectionStringBuilder(connectionString);
		var cfg = new AppConfig
		{
			Storage = new AppConfig.StorageConfig
			{
				Mode = StorageRuntime.MySqlMode,
				Host = builder.Server,
				Port = checked((int)builder.Port),
				Database = builder.Database,
				Username = builder.UserID,
				Password = builder.Password,
				WriterScope = scope,
				LeaseSeconds = 15
			}
		};
		// Attach a per-process DIAG log so swallowed per-domain reconcile
		// failures surface in the test working directory.
		FileLog log = new(Directory.GetCurrentDirectory());
		return await StorageRuntime.OpenAsync(cfg, log);
	}

	private static async Task<MySqlWriterLease> AcquireLeaseAsync(MySqlConnectionFactory factory, string scope)
	{
		return await MySqlWriterLease.AcquireAsync(factory, scope, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
	}

	private static async Task CreateAccountAsync(MySqlWriterLease lease, string account)
	{
		await RunUowAsync(lease, uow => MySqlIdentityRepository.CreateLocalAccountAsync(uow, account, "password-123"))
			.ConfigureAwait(false);
	}

	private static async Task<MySqlCharacter> CreateCharacterFullAsync(
		MySqlWriterLease lease, string account, string name, int job, int slot, int growType, DateTime? nowUtc = null)
	{
		await using MySqlUnitOfWork uow = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false);
		MySqlCharacter character = await MySqlRosterRepository.CreateCharacterAsync(uow, account, name, job, slot, growType)
			.ConfigureAwait(false);
		await MySqlB2Repository.InitializeCharacterAsync(uow, character).ConfigureAwait(false);
		await MySqlB3Repository.InitializeCharacterAssetsAsync(uow, character).ConfigureAwait(false);
		await MySqlB6Repository.InitializeCharacterProgressAsync(uow, character, nowUtc).ConfigureAwait(false);
		await uow.CommitAsync().ConfigureAwait(false);
		return character;
	}

	private static async Task AddGoldAsync(
		MySqlWriterLease lease, string account, int characterId, long amount, ulong expectedRevision)
	{
		await RunUowAsync(lease, uow => MySqlB3Repository.AdjustGoldAsync(uow, account, characterId, amount,
			expectedRevision)).ConfigureAwait(false);
	}

	private static async Task<T> RunUowAsync<T>(MySqlWriterLease lease, Func<MySqlUnitOfWork, Task<T>> operation)
	{
		await using MySqlUnitOfWork uow = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false);
		T result = await operation(uow).ConfigureAwait(false);
		await uow.CommitAsync().ConfigureAwait(false);
		return result;
	}

	private static async Task TestGroundMaterialAsync(StorageRuntime runtime, string account, int id, string staleJson)
	{
		const uint material = StorageRuntime.NativePickupMaterial;
		var entered = DateTimeOffset.UtcNow;
		string Key(uint drop) => FormattableString.Invariant($"pickup:{entered.UtcTicks}:{drop}");
		Task<MySqlItemInstance?> Pickup(uint drop, (int Slot, long Before)? plan) =>
			runtime.ReceiveGroundMaterialAsync(account, id, entered, drop, material, 1, plan);
		var initial = await runtime.LoadSessionSnapshotAsync(account, id);
		var slots = initial.B3.Items.Where(i => i.Container == MySqlB3Repository.ContainerInventory)
			.Select(i => i.SlotIndex).ToHashSet();
		int slot = Enumerable.Range(121, 32).First(i => !slots.Contains(i));
		var legacyView = new CharRow(id, account, 0, string.Empty, initial.Character.Level, initial.Character.Job, staleJson);
		Assert(CharStore.BagRange(legacyView, material).Start == 121, "verified material uses the native material tab");
		await ExpectCodeAsync(() => Pickup(1, null), "inventory_full");
		await ExpectCodeAsync(() => Pickup(1, (slot, 2)), "ground_material_stale");
		Assert((await MySqlB6Repository.ReadGameplayRewardReceiptsAsync(runtime.Factory, account, id, [Key(1)])).Count == 0,
			"failed credit rolls back the staged receipt");
		var granted = await Pickup(1, (slot, 0));
		Assert(granted is { Quantity: 1 } && await Pickup(1, null) == null, "new stack and replay");
		await ExpectCodeAsync(() => Pickup(2, (slot, 0)), "slot_occupied");
		var stacked = await Pickup(2, (slot, 1));
		Assert(stacked is { Quantity: 2 } && stacked.InstanceId == granted!.InstanceId && await Pickup(2, null) == null,
			"late slot conflict rolls back; retry stacks once without replacing the instance");
		await RunUowAsync(runtime.Lease, uow => MySqlB6Repository.EnsureLegacyRewardReceiptAsync(uow, id,
			MySqlB6Repository.LegacyRewardReceiptKey(Key(3)), MySqlB6Repository.LegacyRewardReceiptPayload(Key(3))));
		Assert(await Pickup(3, (slot, 2)) == null, "pre-upgrade receipt blocks a native replay");
		var restored = await runtime.LoadSessionSnapshotAsync(account, id);
		Assert(restored.B3.Items.Single(i => i.InstanceId == granted!.InstanceId).Quantity == 2 &&
			!restored.LegacyRewardReceipts.Contains(Key(1)) && !restored.LegacyRewardReceipts.Contains(Key(2)) &&
			(await MySqlB6Repository.ReadGameplayRewardReceiptsAsync(runtime.Factory, account, id, [Key(1), Key(2), Key(3)]))
			.SetEquals([Key(1), Key(2), Key(3)]) &&
			CharStore.GetInventory(CharStore.RestoreNativeGroundMaterial(legacyView, restored.B3.Items))
			.Contains((slot, (long)material, 2L)), "fresh read restores typed material and receipts without replaying native keys into JSON");
	}

	private static async Task ExpectCodeAsync(Func<Task> action, string code)
	{
		try
		{
			await action().ConfigureAwait(false);
		}
		catch (MySqlDomainException ex) when (ex.Code == code)
		{
			return;
		}
		catch (Exception ex)
		{
			throw new InvalidOperationException("Expected domain code '" + code + "' but observed "
				+ ex.GetType().Name + ": " + ex.Message, ex);
		}
		throw new InvalidOperationException("Expected domain code '" + code + "' was not observed.");
	}

	private static async Task ExecuteAsync(
		MySqlConnectionFactory factory, string sql, params (string Name, object Value)[] parameters)
	{
		await using MySqlConnection connection = await factory.OpenAsync().ConfigureAwait(false);
		await using var command = new MySqlCommand(sql, connection);
		foreach (var parameter in parameters)
			command.Parameters.AddWithValue(parameter.Name, parameter.Value);
		await command.ExecuteNonQueryAsync().ConfigureAwait(false);
	}

	private static void Assert(bool condition, string message)
	{
		if (!condition)
			throw new InvalidOperationException("Assertion failed: " + message);
	}

	private static async Task TestTownEntryBurstAsync(string connectionString)
	{
		var builder = new MySqlConnectionStringBuilder(connectionString);
		var cfg = new AppConfig
		{
			PublicAddress = "127.0.0.1",
			Storage = new AppConfig.StorageConfig
			{
				Mode = StorageRuntime.MySqlMode,
				Host = builder.Server,
				Port = checked((int)builder.Port),
				Database = builder.Database,
				Username = builder.UserID,
				Password = builder.Password,
				WriterScope = "b4b6.town",
				LeaseSeconds = 30
			}
		};
		string root = Path.Combine(Path.GetTempPath(), "s9a4-town-selftest");
		var log = new FileLog(root);
		await using StorageRuntime runtime = await StorageRuntime.OpenAsync(cfg, log).ConfigureAwait(false);
		string account = "acct-town-" + Guid.NewGuid().ToString("N").Substring(0, 8);
		Assert(await runtime.RegisterLocalAsync(account, "password-123"), "town selftest account is created");
		MySqlCharacter character = await runtime.CreateCharacterAsync(account, "TownHero", 0, 0, 0)
			.ConfigureAwait(false);
		var store = new CharStore(cfg, log, root, legacyStateEnabled: false);
		var game = new GameServer(cfg, store, log, new AuthPending(), null, null, runtime);
		var session = new GameSession { Account = account, Authed = true, Peer = 1, GamePort = 0 };
		using var stream = new MemoryStream();
		string summary = await game.MySqlTownEntrySelfTestAsync(stream, session, runtime, account,
			character.CharacterId).ConfigureAwait(false);
		MySqlSessionSnapshot saved = await runtime.LoadSessionSnapshotAsync(account, character.CharacterId)
			.ConfigureAwait(false);
		Assert(saved.B2.State.TownId == 38 && saved.B2.State.AreaId == 1 && saved.B2.State.PosX == 450
			&& saved.B2.State.PosY == 234, "town entry exit saved the Seria room position");
		Assert(!saved.B2.Documents.ContainsKey(StorageRuntime.LastPublicTownDocumentKey),
			"the login room must not create a public town document");
		Assert(saved.B2.Quests.Count(q => q.QuestState == "completed" && q.QuestId == 3145) == 1,
			"entry quest hand-in survives roster return and view cleanup");
		Console.WriteLine(LogPrefix + "town-entry " + summary);
	}

	private static MySqlConnectionFactory CreateFactoryFromEnvironment()
	{
		string connectionString = Environment.GetEnvironmentVariable(MySqlConnectionFactory.ConnectionEnvironment);
		if (string.IsNullOrWhiteSpace(connectionString))
			throw new MySqlStorageException("Set " + MySqlConnectionFactory.ConnectionEnvironment
				+ " to an existing MySQL 8.4 database before using mysql-b4-b6 commands.");
		return MySqlConnectionFactory.Create(connectionString);
	}
}
