using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal static class MySqlB2B3Commands
{
	private const string LogPrefix = "[mysql-b2b3] ";

	public static async Task<int> MigrateAsync()
	{
		try
		{
			MySqlConnectionFactory factory = CreateFactoryFromEnvironment();
			IReadOnlyList<MySqlMigrationResult> results = await new MySqlMigrationRunner(factory).MigrateAsync()
				.ConfigureAwait(false);
			foreach (MySqlMigrationResult result in results)
			{
				Console.WriteLine(LogPrefix + "migration " + result.Version.ToString(CultureInfo.InvariantCulture)
					+ " '" + result.Name + "' applied=" + (result.Applied ? "true" : "false"));
			}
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
		string databaseName = "s9a4_b2b3_selftest_" + Guid.NewGuid().ToString("N").Substring(0, 12);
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
				("b2-creation-initialization-and-readback", () => TestB2CreationAsync(factory)),
				("b2-growth-level-projection-and-cas", () => TestB2GrowthAsync(factory)),
				("b2-position-tutorial-skills-quests-documents", () => TestB2StateAsync(factory)),
				("b2-rollback-ownership-and-disabled-account", () => TestB2RollbackAndGuardsAsync(factory)),
				("b3-creation-allowance-and-account-cargo-floor", () => TestB3CreationFloorAsync(factory)),
				("b3-wallet-conservation-and-limits", () => TestB3WalletsAsync(factory)),
				("b3-items-containers-materials-premium", () => TestB3ItemsAsync(factory)),
				("b3-character-delete-cleanup", () => TestB3DeleteCleanupAsync(factory)),
				("runtime-create-character-initializes-b2-b3", () => TestRuntimeCreateAsync(targetBuilder.ConnectionString))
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
			if (adminConnection != null && databaseName.StartsWith("s9a4_b2b3_selftest_", StringComparison.Ordinal))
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

	private static async Task TestB2CreationAsync(MySqlConnectionFactory factory)
	{
		await using MySqlWriterLease lease = await AcquireLeaseAsync(factory, "b2b3.creation");
		const string account = "b23-acc-create";
		await CreateAccountAsync(lease, account);
		MySqlCharacter character = await CreateCharacterFullAsync(lease, account, "HeroOne", 0, 0, 1);
		MySqlCharacterB2Snapshot b2 = await MySqlB2Repository.LoadCharacterStateAsync(factory, account, character.CharacterId);
		Assert(b2.Growth.Exp == 0 && b2.Growth.Revision == 1, "new character starts at exp 0 revision 1");
		Assert(b2.State.TownId == 38 && b2.State.AreaId == 0 && b2.State.PosX == 1677 && b2.State.PosY == 222
			&& !b2.State.TutorialFinished && b2.State.SpSpent == 0 && b2.State.Revision == 1,
			"new character state uses the baseline position/tutorial/tutorial revision");
		Assert(b2.Skills.Count == SkillBranches.Initial(1, 1, 0).Length && b2.Quests.Count == 0 && b2.Documents.Count == 0,
			"new character receives initial skills and empty quests/documents");
		MySqlCharacterAssetSnapshot b3 = await MySqlB3Repository.LoadCharacterAssetsAsync(factory, account, character.CharacterId);
		Assert(b3.Wallets.Count == 1 && b3.Wallets["gold"].Balance == 0 && b3.Wallets["gold"].Revision == 1,
			"new character starts with an empty gold wallet");
		Assert(b3.Containers.InventoryExpansionStage == 0 && b3.Containers.AvatarExpansionStage == 0
			&& b3.Containers.PersonalCargoExpansionStage == 0 && b3.Containers.Revision == 1,
			"new character containers use the staged baseline expansion stages");
		var expectedEquipment = CharStore.NewCharacterEquipment(0, 1);
		Assert(b3.Items.Count == expectedEquipment.Count && b3.Items.All(i => i.Container == "equipment"
			&& i.Quantity == 1 && i.Revision == 1)
			&& expectedEquipment.All(e => b3.Items.Any(i => i.SlotIndex == e.EquipSlot && i.ItemId == e.ItemId)),
			"new character receives creation equipment instances");
		MySqlAccountAssetSnapshot accountAssets = await MySqlB3Repository.LoadAccountAssetsAsync(factory, account);
		Assert(accountAssets.Assets.CargoCapacity == MySqlB3Repository.CreationAccountCargoCapacity
			&& accountAssets.Assets.CargoGold == 0,
			"new account cargo starts locked until the C305 gold purchase creates it");
		Assert(accountAssets.Wallets["cera"].Balance == 1_000_000, "new character grants the cera floor once");
	}

	private static async Task TestB2GrowthAsync(MySqlConnectionFactory factory)
	{
		await using MySqlWriterLease lease = await AcquireLeaseAsync(factory, "b2b3.growth");
		const string account = "b23-acc-growth";
		await CreateAccountAsync(lease, account);
		MySqlCharacter character = await CreateCharacterFullAsync(lease, account, "GrowBoy", 0, 0, 1);
		ulong level2 = CharStore.TotalExpForLevel(2);
		Assert(level2 > 0, "level 2 threshold is positive");
		MySqlCharacterGrowthResult up = await RunUowAsync(lease, uow =>
			MySqlB2Repository.AddExperienceAsync(uow, account, character.CharacterId, 1, level2));
		Assert(up.LevelChanged && up.Character.Level == 2 && up.Character.Revision == 2 && up.Growth.Revision == 2
			&& up.Growth.Exp == level2, "growth update projects level into the B1 character row");
		await ExpectCodeAsync(async () =>
			await RunUowAsync(lease, uow => MySqlB2Repository.AddExperienceAsync(uow, account, character.CharacterId, 1, 10)),
			"growth_revision_conflict");
		MySqlCharacterGrowthResult capped = await RunUowAsync(lease, uow =>
			MySqlB2Repository.AddExperienceAsync(uow, account, character.CharacterId, 2, ulong.MaxValue));
		Assert(capped.Character.Level == 100 && capped.Growth.Exp == CharStore.TotalExpForLevel(100)
			&& capped.Growth.Revision == 3 && capped.Character.Revision == 3,
			"experience clamps to the level cap and updates level once");
		MySqlCharacterGrowthResult noop = await RunUowAsync(lease, uow =>
			MySqlB2Repository.CorrectGrowthAsync(uow, account, character.CharacterId, 0));
		Assert(!noop.LevelChanged && noop.Growth.Revision == 3 && noop.Growth.Exp == capped.Growth.Exp,
			"growth correction never downgrades or bumps revision without a change");
	}

	private static async Task TestB2StateAsync(MySqlConnectionFactory factory)
	{
		await using MySqlWriterLease lease = await AcquireLeaseAsync(factory, "b2b3.state");
		const string account = "b23-acc-state";
		await CreateAccountAsync(lease, account);
		MySqlCharacter character = await CreateCharacterFullAsync(lease, account, "StateGal", 0, 0, 1);
		int id = character.CharacterId;
		MySqlCharacterStateData state = await RunUowAsync(lease, uow =>
			MySqlB2Repository.SavePositionAsync(uow, account, id, 1, 70, 0, 123, 456));
		Assert(state.Revision == 2 && state.TownId == 70 && state.PosX == 123 && state.PosY == 456,
			"position save bumps state revision");
		await ExpectCodeAsync(async () =>
			await RunUowAsync(lease, uow => MySqlB2Repository.SavePositionAsync(uow, account, id, 1, 1, 1, 1, 1)),
			"state_revision_conflict");
		state = await RunUowAsync(lease, uow => MySqlB2Repository.SetTutorialFinishedAsync(uow, account, id, 2, true));
		Assert(state.TutorialFinished && state.Revision == 3, "tutorial flag saves with state revision");
		MySqlCharacterStateData same = await RunUowAsync(lease, uow =>
			MySqlB2Repository.SetTutorialFinishedAsync(uow, account, id, 3, true));
		Assert(same.Revision == 3, "idempotent tutorial write does not bump revision");
		var skills = new List<MySqlCharacterSkill>
		{
			new("normal", 5, 2, 0),
			new("normal", 46, 1, 1),
			new("duel", 5, 1, 100)
		};
		state = await RunUowAsync(lease, uow => MySqlB2Repository.SetSkillsAsync(uow, account, id, 3, skills, 15));
		Assert(state.Revision == 4 && state.SpSpent == 15, "skills and SP are replaced atomically");
		await ExpectCodeAsync(async () =>
			await RunUowAsync(lease, uow => MySqlB2Repository.SetSkillsAsync(uow, account, id, 4,
				new[] { new MySqlCharacterSkill("normal", 5, 1, 0), new MySqlCharacterSkill("normal", 6, 1, 0) }, 0)),
			"skills_invalid");
		state = await RunUowAsync(lease, uow =>
			MySqlB2Repository.SetQuestsAsync(uow, account, id, 4, new[] { 3, 1, 2 }, new[] { 5, 4 }));
		Assert(state.Revision == 5, "quest lists save with state revision");
		await ExpectCodeAsync(async () =>
			await RunUowAsync(lease, uow => MySqlB2Repository.SetQuestsAsync(uow, account, id, 5, new[] { 1, 1 }, Array.Empty<int>())),
			"quests_invalid");
		MySqlCharacterDocument doc = await RunUowAsync(lease, uow => MySqlB2Repository.SaveDocumentAsync(uow, account, id,
			"last_public_town", 1, "{\"Town\":70,\"Area\":0,\"X\":123,\"Y\":456,\"Dir\":5,\"Future\":{\"a\":1}}", 0));
		Assert(doc.Revision == 1, "new document starts at revision 1");
		doc = await RunUowAsync(lease, uow => MySqlB2Repository.SaveDocumentAsync(uow, account, id,
			"last_public_town", 1, "{\"Town\":70,\"Area\":0,\"X\":124,\"Y\":457,\"Dir\":6,\"Future\":{\"a\":1}}", 1));
		Assert(doc.Revision == 2, "document update bumps its revision");
		await ExpectCodeAsync(async () =>
			await RunUowAsync(lease, uow => MySqlB2Repository.SaveDocumentAsync(uow, account, id,
				"last_public_town", 1, "{\"Town\":1}", 1)),
			"document_revision_conflict");
		await ExpectCodeAsync(async () =>
			await RunUowAsync(lease, uow => MySqlB2Repository.SaveDocumentAsync(uow, account, id,
				"bad_doc", 1, "[1,2]", 0)),
			"document_invalid");
		MySqlAccountDocument accountDoc = await RunUowAsync(lease, uow =>
			MySqlB2Repository.SaveAccountDocumentAsync(uow, account, "native_options", 1, "{\"Width\":1280}", 0));
		Assert(accountDoc.Revision == 1, "account-level options document saves independently");
		MySqlCharacterB2Snapshot snapshot = await MySqlB2Repository.LoadCharacterStateAsync(factory, account, id);
		Assert(snapshot.State.TownId == 70 && snapshot.State.TutorialFinished && snapshot.Skills.Count == 3
			&& snapshot.Skills.Any(s => s.SkillSet == "duel" && s.SkillId == 5)
			&& snapshot.Quests.Count(q => q.QuestState == "accepted") == 3
			&& snapshot.Quests.Where(q => q.QuestState == "accepted").Select(q => q.QuestId).SequenceEqual(new[] { 3, 1, 2 })
			&& snapshot.Quests.Count(q => q.QuestState == "completed") == 2
			&& snapshot.Documents["last_public_town"].Revision == 2
			&& snapshot.Documents["last_public_town"].BodyJson.Contains("Future", StringComparison.Ordinal),
			"B2 snapshot reads back state, skills, quests and unknown document keys");
		MySqlAccountDocument loadedAccountDoc = await MySqlB2Repository.LoadAccountDocumentAsync(factory, account, "native_options");
		Assert(loadedAccountDoc != null && loadedAccountDoc.Revision == 1
			&& loadedAccountDoc.BodyJson.Contains("1280", StringComparison.Ordinal), "account document reads back");
	}

	private static async Task TestB2RollbackAndGuardsAsync(MySqlConnectionFactory factory)
	{
		await using MySqlWriterLease lease = await AcquireLeaseAsync(factory, "b2b3.guards");
		const string account = "b23-acc-guard";
		const string other = "b23-acc-other";
		await CreateAccountAsync(lease, account);
		await CreateAccountAsync(lease, other);
		MySqlCharacter character = await CreateCharacterFullAsync(lease, account, "GuardMan", 0, 0, 1);
		await using (MySqlUnitOfWork uow = await lease.BeginUnitOfWorkAsync())
		{
			await MySqlB2Repository.SavePositionAsync(uow, account, character.CharacterId, 1, 9, 9, 9, 9).ConfigureAwait(false);
			await uow.RollbackAsync().ConfigureAwait(false);
		}
		MySqlCharacterB2Snapshot afterRollback = await MySqlB2Repository.LoadCharacterStateAsync(factory, account, character.CharacterId);
		Assert(afterRollback.State.TownId == 38 && afterRollback.State.Revision == 1, "rolled back position write is not visible");
		await ExpectCodeAsync(async () =>
			await MySqlB2Repository.LoadCharacterStateAsync(factory, other, character.CharacterId), "character_not_found");
		long beforeCount = await CountAsync(factory, "SELECT COUNT(*) FROM `s9_characters` WHERE `account_id` = @a", ("@a", account));
		await using (MySqlUnitOfWork uow = await lease.BeginUnitOfWorkAsync())
		{
			MySqlCharacter pending = await MySqlRosterRepository.CreateCharacterAsync(uow, account, "AtomicFail", 0, 1, 1)
				.ConfigureAwait(false);
			await MySqlB2Repository.InitializeCharacterAsync(uow, pending).ConfigureAwait(false);
			await MySqlB3Repository.InitializeCharacterAssetsAsync(uow, pending).ConfigureAwait(false);
			await ExpectAsync<MySqlException>(() => MySqlB2Repository.InitializeCharacterAsync(uow, pending))
				.ConfigureAwait(false);
			await uow.RollbackAsync().ConfigureAwait(false);
		}
		long afterCount = await CountAsync(factory, "SELECT COUNT(*) FROM `s9_characters` WHERE `account_id` = @a", ("@a", account));
		Assert(afterCount == beforeCount, "failed B2/B3 initialization rolls back the B1 character too");
		Assert(await CountAsync(factory, "SELECT COUNT(*) FROM `s9_character_growth` WHERE `character_id` NOT IN "
			+ "(SELECT `character_id` FROM `s9_characters`)") == 0, "no orphan B2 rows remain after rollback");
		await RunUowAsync(lease, async uow =>
		{
			await MySqlIdentityRepository.SetAccountStatusAsync(uow, account, false).ConfigureAwait(false);
			return true;
		});
		await ExpectCodeAsync(async () =>
			await RunUowAsync(lease, uow => MySqlB2Repository.SavePositionAsync(uow, account, character.CharacterId, 1, 1, 1, 1, 1)),
			"account_disabled");
	}

	private static async Task TestB3CreationFloorAsync(MySqlConnectionFactory factory)
	{
		await using MySqlWriterLease lease = await AcquireLeaseAsync(factory, "b2b3.floor");
		const string account = "b23-acc-floor";
		await CreateAccountAsync(lease, account);
		MySqlCharacter first = await CreateCharacterFullAsync(lease, account, "FloorOne", 0, 0, 1);
		MySqlAccountWallet cera = (await MySqlB3Repository.LoadAccountAssetsAsync(factory, account)).Wallets["cera"];
		Assert(cera.Balance == 1_000_000 && cera.Revision == 1, "first character grants cera 1,000,000");
		cera = await RunUowAsync(lease, uow =>
			MySqlB3Repository.AdjustAccountWalletAsync(uow, account, "cera", -100_000, cera.Revision));
		Assert(cera.Balance == 900_000, "cera can be spent");
		await ExecuteAsync(factory, "UPDATE `s9_account_assets` SET `cargo_capacity` = 100 WHERE `account_id` = @a",
			("@a", account));
		MySqlCharacter second = await CreateCharacterFullAsync(lease, account, "FloorTwo", 0, 1, 1);
		MySqlAccountAssetSnapshot assets = await MySqlB3Repository.LoadAccountAssetsAsync(factory, account);
		Assert(assets.Wallets["cera"].Balance == 1_000_000, "next character refills cera only up to the floor");
		Assert(assets.Assets.CargoCapacity == 100,
			"next character never raises an existing cargo capacity; upgrades go through the staged purchase");
		cera = await RunUowAsync(lease, uow =>
			MySqlB3Repository.AdjustAccountWalletAsync(uow, account, "cera", 1_000_000, assets.Wallets["cera"].Revision));
		Assert(cera.Balance == 2_000_000, "balance above the floor is preserved");
		await ExecuteAsync(factory, "UPDATE `s9_account_assets` SET `cargo_capacity` = 248 WHERE `account_id` = @a",
			("@a", account));
		MySqlCharacter third = await CreateCharacterFullAsync(lease, account, "FloorThree", 0, 2, 1);
		assets = await MySqlB3Repository.LoadAccountAssetsAsync(factory, account);
		Assert(assets.Wallets["cera"].Balance == 2_000_000, "high cera is not reduced on creation");
		Assert(assets.Assets.CargoCapacity == 248, "capacity above 240 is never downgraded");
		await RunUowAsync(lease, async uow =>
		{
			await MySqlRosterRepository.DeleteCharacterIdentityAsync(uow, account, first.CharacterId).ConfigureAwait(false);
			return true;
		});
		MySqlCharacter fourth = await CreateCharacterFullAsync(lease, account, "FloorFour", 0, 0, 1);
		assets = await MySqlB3Repository.LoadAccountAssetsAsync(factory, account);
		Assert(assets.Wallets["cera"].Balance == 2_000_000, "delete and recreate keeps the account wallet");
		Assert(assets.Assets.CargoCapacity == 248, "delete keeps account cargo capacity");
		_ = second; _ = third; _ = fourth;
	}

	private static async Task TestB3WalletsAsync(MySqlConnectionFactory factory)
	{
		await using MySqlWriterLease lease = await AcquireLeaseAsync(factory, "b2b3.wallets");
		const string account = "b23-acc-wallet";
		await CreateAccountAsync(lease, account);
		MySqlCharacter character = await CreateCharacterFullAsync(lease, account, "WalletWiz", 0, 0, 1);
		int id = character.CharacterId;
		MySqlCharacterWallet gold = await RunUowAsync(lease, uow =>
			MySqlB3Repository.AdjustGoldAsync(uow, account, id, 1_000, 1));
		Assert(gold.Balance == 1_000 && gold.Revision == 2, "gold credit bumps revision");
		gold = await RunUowAsync(lease, uow => MySqlB3Repository.AdjustGoldAsync(uow, account, id, -400, 2));
		Assert(gold.Balance == 600 && gold.Revision == 3, "gold debit conserves balance");
		await ExpectCodeAsync(async () =>
			await RunUowAsync(lease, uow => MySqlB3Repository.AdjustGoldAsync(uow, account, id, -601, 3)),
			"wallet_balance_out_of_range");
		await ExpectCodeAsync(async () =>
			await RunUowAsync(lease, uow => MySqlB3Repository.AdjustGoldAsync(uow, account, id, 1, 2)),
			"wallet_revision_conflict");
		long before = gold.Balance;
		await ExpectCodeAsync(async () =>
			await RunUowAsync(lease, uow => MySqlB3Repository.AdjustGoldAsync(uow, account, id, int.MaxValue, 3)),
			"wallet_balance_out_of_range");
		MySqlCharacterAssetSnapshot snapshot = await MySqlB3Repository.LoadCharacterAssetsAsync(factory, account, id);
		Assert(snapshot.Wallets["gold"].Balance == before, "failed wallet operations leave balance unchanged");
		MySqlAccountAssets cargoAssets = await RunUowAsync(lease, uow =>
			MySqlB3Repository.AdjustAccountCargoGoldAsync(uow, account, 5_000, 1));
		Assert(cargoAssets.CargoGold == 5_000 && cargoAssets.Revision == 2, "account cargo gold adjusts separately from character gold");
		await ExpectCodeAsync(async () =>
			await RunUowAsync(lease, uow => MySqlB3Repository.AdjustAccountWalletAsync(uow, account, "unknown_currency", 1, 1)),
			"currency_invalid");
	}

	private static async Task TestB3ItemsAsync(MySqlConnectionFactory factory)
	{
		await using MySqlWriterLease lease = await AcquireLeaseAsync(factory, "b2b3.items");
		const string account = "b23-acc-item";
		await CreateAccountAsync(lease, account);
		MySqlCharacter character = await CreateCharacterFullAsync(lease, account, "ItemGuy", 0, 0, 1);
		int id = character.CharacterId;
		MySqlItemInstance inventory = await AddCharacterItemAsync(lease, account, id, "inventory", 0, 12345, 2,
			"{\"durability\":100,\"unknown\":[1,2]}");
		Assert(inventory.Revision == 1 && inventory.OwnerType == "character", "character item is allocated an instance ID");
		await ExpectCodeAsync(async () =>
			await AddCharacterItemAsync(lease, account, id, "inventory", 0, 22222), "slot_occupied");
		await ExpectCodeAsync(async () =>
			await AddCharacterItemAsync(lease, account, id, "inventory", 256, 22222), "slot_out_of_range");
		await ExpectCodeAsync(async () =>
			await AddCharacterItemAsync(lease, account, id, "inventory", 1, 22222, 1, "[1]"), "item_attributes_invalid");
		await ExpectCodeAsync(async () =>
			await AddCharacterItemAsync(lease, account, id, "personal_cargo", 8, 22222), "slot_out_of_range");
		// Simulate the staged personal cargo upgrades: stage 16 -> 264 slots.
		await ExecuteAsync(factory,
			"UPDATE `s9_character_containers` SET `personal_cargo_expansion_stage` = 16 WHERE `character_id` = @c",
			("@c", id));
		MySqlItemInstance cargoLast = await AddCharacterItemAsync(lease, account, id, "personal_cargo", 263, 22222);
		Assert(cargoLast.SlotIndex == 263, "personal cargo capacity 264 accepts slot 263");
		await ExpectCodeAsync(async () =>
			await AddCharacterItemAsync(lease, account, id, "personal_cargo", 264, 22222), "slot_out_of_range");
		MySqlItemInstance moved = await RunUowAsync(lease, uow =>
			MySqlB3Repository.MoveCharacterItemAsync(uow, account, id, inventory.InstanceId, 1, "equipment", 20));
		Assert(moved.Container == "equipment" && moved.SlotIndex == 20 && moved.Revision == 2, "item move updates location and revision");
		await ExpectCodeAsync(async () =>
			await RunUowAsync(lease, uow => MySqlB3Repository.MoveCharacterItemAsync(uow, account, id, moved.InstanceId, 1,
				"inventory", 5)), "item_revision_conflict");
		await ExpectCodeAsync(async () =>
			await RunUowAsync(lease, uow => MySqlB3Repository.MoveCharacterItemAsync(uow, account, id, moved.InstanceId, 2,
				"equipment", 11)), "slot_occupied");
		await ExpectCodeAsync(async () =>
			await RunUowAsync(lease, uow => MySqlB3Repository.RemoveCharacterItemAsync(uow, account, id, moved.InstanceId, 1)),
			"item_revision_conflict");
		MySqlItemInstance removed = await RunUowAsync(lease, uow =>
			MySqlB3Repository.RemoveCharacterItemAsync(uow, account, id, moved.InstanceId, 2));
		Assert(removed.InstanceId == moved.InstanceId, "item removal returns the removed instance");
		MySqlCharacterAssetSnapshot afterRemove = await MySqlB3Repository.LoadCharacterAssetsAsync(factory, account, id);
		Assert(afterRemove.Items.All(i => i.InstanceId != moved.InstanceId), "removed item disappears from snapshot");
		// Simulate the C305 gold purchase that creates the account cargo (240 slots).
		await ExecuteAsync(factory,
			"UPDATE `s9_account_assets` SET `cargo_capacity` = 240 WHERE `account_id` = @a",
			("@a", account));
		MySqlItemInstance cargoItem = await AddAccountItemAsync(lease, account, 0, 55555, 3, "{\"seal\":true}");
		Assert(cargoItem.OwnerType == "account" && cargoItem.OwnerId == account, "account cargo uses the same instance space");
		await ExpectCodeAsync(async () =>
			await AddAccountItemAsync(lease, account, 0, 55555), "slot_occupied");
		await ExpectCodeAsync(async () =>
			await AddAccountItemAsync(lease, account, 240, 55555), "slot_out_of_range");
		MySqlAccountMaterial cube = await RunUowAsync(lease, uow =>
			MySqlB3Repository.AdjustAccountMaterialAsync(uow, account, "cube", 3037, 5));
		Assert(cube.Quantity == 5 && cube.Revision == 1, "material credit creates a row");
		cube = await RunUowAsync(lease, uow => MySqlB3Repository.AdjustAccountMaterialAsync(uow, account, "cube", 3037, -2));
		Assert(cube.Quantity == 3 && cube.Revision == 2, "material debit conserves quantity");
		await ExpectCodeAsync(async () =>
			await RunUowAsync(lease, uow => MySqlB3Repository.AdjustAccountMaterialAsync(uow, account, "cube", 3037, -10)),
			"material_insufficient");
		DateTime expires = new DateTime(2027, 1, 2, 3, 4, 5, DateTimeKind.Utc);
		MySqlPremiumContract premium = await RunUowAsync(lease, uow =>
			MySqlB3Repository.SetPremiumContractAsync(uow, account, 27, expires));
		Assert(premium.ExpiresAtUtc == expires && premium.Revision == 1, "premium contract expiry is stored as UTC");
		MySqlAccountSkin skin = await RunUowAsync(lease, uow =>
			MySqlB3Repository.SetAccountSkinAsync(uow, account, 100, null));
		Assert(skin.SkinId == 100 && skin.ExpiresAtUtc == null, "account skin ownership is stored");
		MySqlAccountAssetSnapshot accountSnapshot = await MySqlB3Repository.LoadAccountAssetsAsync(factory, account);
		Assert(accountSnapshot.CargoItems.Count == 1 && accountSnapshot.Materials.Count == 1
			&& accountSnapshot.Materials[0].Quantity == 3 && accountSnapshot.Skins.Count == 1
			&& accountSnapshot.Premiums.Count == 1 && accountSnapshot.Premiums[0].ExpiresAtUtc == expires,
			"account asset snapshot reads cargo, materials, skins and premiums");
		_ = inventory;
	}

	private static async Task TestB3DeleteCleanupAsync(MySqlConnectionFactory factory)
	{
		await using MySqlWriterLease lease = await AcquireLeaseAsync(factory, "b2b3.cleanup");
		const string account = "b23-acc-clean";
		await CreateAccountAsync(lease, account);
		MySqlCharacter character = await CreateCharacterFullAsync(lease, account, "CleanGuy", 0, 0, 1);
		int id = character.CharacterId;
		await AddCharacterItemAsync(lease, account, id, "inventory", 0, 9999);
		// Simulate the C305 gold purchase that creates the account cargo.
		await ExecuteAsync(factory,
			"UPDATE `s9_account_assets` SET `cargo_capacity` = 240 WHERE `account_id` = @a",
			("@a", account));
		await AddAccountItemAsync(lease, account, 0, 8888);
		await RunUowAsync(lease, async uow =>
		{
			Assert(await MySqlRosterRepository.DeleteCharacterIdentityAsync(uow, account, id).ConfigureAwait(false),
				"character delete succeeds");
			return true;
		});
		foreach (string table in new[] { "s9_character_growth", "s9_character_state", "s9_character_skills",
			"s9_character_quests", "s9_character_documents", "s9_character_wallets", "s9_character_containers",
			"s9_character_items" })
		{
			long count = await CountAsync(factory, "SELECT COUNT(*) FROM `" + table + "` WHERE `character_id` = @c", ("@c", id));
			Assert(count == 0, table + " rows are removed when the character is deleted");
		}
		MySqlAccountAssetSnapshot accountAssets = await MySqlB3Repository.LoadAccountAssetsAsync(factory, account);
		Assert(accountAssets.CargoItems.Count == 1 && accountAssets.Assets.CargoCapacity == 240
			&& accountAssets.Wallets["cera"].Balance == 1_000_000,
			"account-scoped assets survive character deletion");
	}

	private static async Task TestRuntimeCreateAsync(string connectionString)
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
				WriterScope = "b2b3.runtime.selftest",
				LeaseSeconds = 12
			}
		};
		const string account = "b23-acc-runtime";
		await using StorageRuntime runtime = await StorageRuntime.OpenAsync(cfg);
		Assert(await runtime.RegisterLocalAsync(account, "runtime-password"), "runtime registers the account");
		MySqlCharacter created = await runtime.CreateCharacterAsync(account, "RuntimeHero", 0, 0, 1);
		MySqlCharacterB2Snapshot b2 = await MySqlB2Repository.LoadCharacterStateAsync(runtime.Factory, account, created.CharacterId);
		MySqlCharacterAssetSnapshot b3 = await MySqlB3Repository.LoadCharacterAssetsAsync(runtime.Factory, account, created.CharacterId);
		Assert(b2.Growth.Exp == 0 && b2.Skills.Count > 0 && b3.Items.Count(i => i.Container == "equipment") > 0
			&& b3.Wallets["gold"].Balance == 0, "runtime create commits B1+B2+B3 initialization together");
		long before = await CountAsync(runtime.Factory, "SELECT COUNT(*) FROM `s9_characters` WHERE `account_id` = @a",
			("@a", account));
		await ExpectAsync<MySqlIdentityException>(() => runtime.CreateCharacterAsync(account, "RuntimeHero", 0, 1, 1))
			.ConfigureAwait(false);
		long after = await CountAsync(runtime.Factory, "SELECT COUNT(*) FROM `s9_characters` WHERE `account_id` = @a",
			("@a", account));
		Assert(after == before, "failed runtime create rolls back completely");
		long orphan = await CountAsync(runtime.Factory,
			"SELECT COUNT(*) FROM `s9_character_growth` g LEFT JOIN `s9_characters` c "
			+ "ON c.`character_id` = g.`character_id` WHERE c.`character_id` IS NULL");
		Assert(orphan == 0, "failed runtime create leaves no B2 rows");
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
		MySqlWriterLease lease, string account, string name, int job, int slot, int growType)
	{
		await using MySqlUnitOfWork uow = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false);
		MySqlCharacter character = await MySqlRosterRepository.CreateCharacterAsync(uow, account, name, job, slot, growType)
			.ConfigureAwait(false);
		await MySqlB2Repository.InitializeCharacterAsync(uow, character).ConfigureAwait(false);
		await MySqlB3Repository.InitializeCharacterAssetsAsync(uow, character).ConfigureAwait(false);
		await uow.CommitAsync().ConfigureAwait(false);
		return character;
	}

	private static async Task<MySqlItemInstance> AddCharacterItemAsync(
		MySqlWriterLease lease, string account, int characterId, string container, int slot, uint itemId,
		int quantity = 1, string attributesJson = null)
	{
		return await RunUowAsync(lease, uow => MySqlB3Repository.AddCharacterItemAsync(
			uow, account, characterId, container, slot, itemId, quantity, attributesJson)).ConfigureAwait(false);
	}

	private static async Task<MySqlItemInstance> AddAccountItemAsync(
		MySqlWriterLease lease, string account, int slot, uint itemId, int quantity = 1, string attributesJson = null)
	{
		return await RunUowAsync(lease, uow => MySqlB3Repository.AddAccountItemAsync(
			uow, account, "account_cargo", slot, itemId, quantity, attributesJson)).ConfigureAwait(false);
	}

	private static async Task<T> RunUowAsync<T>(MySqlWriterLease lease, Func<MySqlUnitOfWork, Task<T>> operation)
	{
		await using MySqlUnitOfWork uow = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false);
		T result = await operation(uow).ConfigureAwait(false);
		await uow.CommitAsync().ConfigureAwait(false);
		return result;
	}

	private static async Task<long> CountAsync(
		MySqlConnectionFactory factory, string sql, params (string Name, object Value)[] parameters)
	{
		await using MySqlConnection connection = await factory.OpenAsync().ConfigureAwait(false);
		await using var command = new MySqlCommand(sql, connection);
		foreach (var parameter in parameters)
			command.Parameters.AddWithValue(parameter.Name, parameter.Value);
		object value = await command.ExecuteScalarAsync().ConfigureAwait(false);
		return Convert.ToInt64(value, CultureInfo.InvariantCulture);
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

	private static async Task ExpectCodeAsync(Func<Task> action, string code)
	{
		await ExpectAsync<MySqlDomainException>(action, ex => ex.Code == code).ConfigureAwait(false);
	}

	private static void Assert(bool condition, string message)
	{
		if (!condition)
			throw new InvalidOperationException("Assertion failed: " + message);
	}

	private static async Task ExpectAsync<TException>(
		Func<Task> action, Func<TException, bool> predicate = null) where TException : Exception
	{
		try
		{
			await action().ConfigureAwait(false);
		}
		catch (TException ex) when (predicate == null || predicate(ex))
		{
			return;
		}
		throw new InvalidOperationException("Expected " + typeof(TException).Name + " was not observed.");
	}

	private static MySqlConnectionFactory CreateFactoryFromEnvironment()
	{
		string connectionString = Environment.GetEnvironmentVariable(MySqlConnectionFactory.ConnectionEnvironment);
		if (string.IsNullOrWhiteSpace(connectionString))
			throw new MySqlStorageException("Set " + MySqlConnectionFactory.ConnectionEnvironment
				+ " to an existing MySQL 8.4 database before using mysql-b2-b3 commands.");
		return MySqlConnectionFactory.Create(connectionString);
	}
}
