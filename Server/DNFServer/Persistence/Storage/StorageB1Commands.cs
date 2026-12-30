using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal static class MySqlB1Commands
{
	private const string LogPrefix = "[mysql-b1] ";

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
		string databaseName = "s9a4_b1_selftest_" + Guid.NewGuid().ToString("N").Substring(0, 12);
		int exitCode = 1;
		try
		{
			MySqlConnectionStringBuilder adminBuilder =
				MySqlConnectionFactory.CreateAdminBuilder(adminConnectionString);
			adminBuilder.Pooling = false;
			adminConnection = adminBuilder.ConnectionString;
			await using (var connection = new MySqlConnection(adminConnection))
			{
				await connection.OpenAsync().ConfigureAwait(false);
				await MySqlServerVersion.RequireAsync(connection).ConfigureAwait(false);
				await using var create = new MySqlCommand(
					"CREATE DATABASE `" + databaseName
					+ "` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci", connection);
				await create.ExecuteNonQueryAsync().ConfigureAwait(false);
			}

			var targetBuilder = new MySqlConnectionStringBuilder(adminConnection)
			{
				Database = databaseName,
				Pooling = false
			};
			MySqlConnectionFactory factory = MySqlConnectionFactory.Create(targetBuilder.ConnectionString);
			IReadOnlyList<MySqlMigrationResult> migrations =
				await new MySqlMigrationRunner(factory).MigrateAsync().ConfigureAwait(false);
			Assert(migrations.Count == 9 && migrations.All(m => m.Applied),
				"fresh database applies migrations 1-5 in order");
			await new MySqlSchemaValidator(factory).ValidateAsync().ConfigureAwait(false);
			IReadOnlyList<MySqlMigrationResult> replay =
				await new MySqlMigrationRunner(factory).MigrateAsync().ConfigureAwait(false);
			Assert(replay.Count == 9 && replay.All(m => !m.Applied), "migration replay is a no-op");

			var tests = new (string Name, Func<Task> Run)[]
			{
				("identity-rules-and-password-format", () => TestIdentityRulesAsync(factory)),
				("local-account-authentication", () => TestLocalAccountAsync(factory)),
				("cloud-provision-and-link", () => TestCloudIdentityAsync(factory)),
				("ban-lifecycle-and-expiry", () => TestBansAsync(factory)),
				("roster-capacity-cas", () => TestRosterCapacityAsync(factory)),
				("character-create-constraints", () => TestCreateCharacterAsync(factory)),
				("character-rename-reservation", () => TestRenameCharacterAsync(factory)),
				("roster-order-display-and-delete", () => TestRosterOrderAsync(factory)),
				("concurrent-name-and-order-cas", () => TestConcurrencyAsync(factory)),
				("explicit-runtime-lease-and-auth", () => TestStorageRuntimeAsync(targetBuilder.ConnectionString)),
				("runtime-roster-and-legacy-isolation", () => TestRuntimeRosterAndIsolationAsync(targetBuilder.ConnectionString))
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
			if (adminConnection != null && databaseName.StartsWith("s9a4_b1_selftest_", StringComparison.Ordinal))
			{
				try
				{
					await using var connection = new MySqlConnection(adminConnection);
					await connection.OpenAsync().ConfigureAwait(false);
					await using var drop = new MySqlCommand(
						"DROP DATABASE IF EXISTS `" + databaseName + "`", connection);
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

	private static async Task TestIdentityRulesAsync(MySqlConnectionFactory factory)
	{
		Assert(MySqlIdentityRules.CharacterNameKey("Alice") == MySqlIdentityRules.CharacterNameKey("aLiCe"),
			"ASCII name key is case-insensitive");
		Assert(MySqlIdentityRules.TryNormalizeCharacterName("十二字节测试", out _, out _),
			"six CJK characters are 12 GB18030 bytes");
		Assert(!MySqlIdentityRules.TryNormalizeCharacterName("十二字节测试一", out _, out _),
			"seven CJK characters exceed 12 GB18030 bytes");
		Assert(!MySqlIdentityRules.TryNormalizeCharacterName("1234567890123", out _, out _),
			"13 ASCII characters exceed 12 bytes");
		Assert(!MySqlIdentityRules.TryNormalizeCharacterName(" ", out _, out _)
			&& !MySqlIdentityRules.TryNormalizeCharacterName("bad\tname", out _, out _),
			"blank and control names are rejected");
		Assert(MySqlIdentityRules.TryNormalizeCharacterName("123456789012", out _, out _),
			"12 ASCII characters are accepted");

		string hash = MySqlIdentityRules.HashPassword("correct horse");
		Assert(hash.StartsWith("pbkdf2-sha256$100000$", StringComparison.Ordinal)
			&& hash.Split('$').Length == 4, "hash uses the legacy PBKDF2 envelope");
		Assert(MySqlIdentityRules.VerifyPassword("correct horse", hash), "correct password verifies");
		Assert(!MySqlIdentityRules.VerifyPassword("wrong", hash), "wrong password is rejected");
		Assert(!MySqlIdentityRules.VerifyPassword("correct horse", "not-a-hash")
			&& !MySqlIdentityRules.VerifyPassword("correct horse", "pbkdf2-sha256$1$bad$bad"),
			"malformed stored hash is rejected without throwing");

		Expect<ArgumentException>(() => MySqlIdentityRules.AccountId("bad account"));
		Expect<ArgumentOutOfRangeException>(() => MySqlIdentityRules.BaseSlots(0));
		Expect<ArgumentOutOfRangeException>(() => MySqlIdentityRules.BaseSlots(51));
		Expect<ArgumentOutOfRangeException>(() => MySqlIdentityRules.ExtraSlots(50, 51));
		Expect<ArgumentOutOfRangeException>(() => MySqlIdentityRules.ExtraSlots(2, 99));
		Expect<ArgumentOutOfRangeException>(() => MySqlIdentityRules.ExtraSlots(2, 69));
		Assert(MySqlIdentityRules.ExtraSlots(2, 68) == 68, "extra slots are capped at 68");
		Expect<ArgumentException>(() => MySqlIdentityRules.Provider("Google"));
		Expect<ArgumentException>(() => MySqlIdentityRules.Subject("bad\nsubject"));
		Expect<ArgumentException>(() => MySqlIdentityRules.Password(new string('x', 1025)));
		await Task.CompletedTask.ConfigureAwait(false);
	}

	private static async Task TestLocalAccountAsync(MySqlConnectionFactory factory)
	{
		const string accountId = "acct-local";
		await using MySqlWriterLease lease = await MySqlWriterLease.AcquireAsync(factory, "b1.auth", TimeSpan.FromSeconds(40))
			.ConfigureAwait(false);
		MySqlAccount account = await RunUowAsync(lease, uow =>
			MySqlIdentityRepository.CreateLocalAccountAsync(uow, accountId, "password-123")).ConfigureAwait(false);
		Assert(account.Status == "active" && account.Revision == 1 && account.PasswordHash != null
			&& !account.PasswordHash.Contains("password-123", StringComparison.Ordinal),
			"local account stores only a password hash");
		MySqlRosterSnapshot initial = await MySqlRosterRepository.LoadRosterSnapshotAsync(factory, accountId)
			.ConfigureAwait(false);
		Assert(initial.Roster.BaseSlots == 50 && initial.Roster.ExtraSlots == 0
			&& initial.Roster.Revision == 1 && initial.Characters.Count == 0,
			"new local account receives an empty 50-slot roster");
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlIdentityRepository.CreateLocalAccountAsync(uow, accountId, "another-password")),
			ex => ex.Code == "account_exists").ConfigureAwait(false);

		MySqlLoginDecision login = await MySqlIdentityRepository.VerifyLocalLoginAsync(
			factory, accountId, "password-123").ConfigureAwait(false);
		Assert(login.Allowed && login.Code == "ok" && login.Account.AccountId == accountId,
			"local password login succeeds");
		MySqlLoginDecision wrong = await MySqlIdentityRepository.VerifyLocalLoginAsync(
			factory, accountId, "wrong-password").ConfigureAwait(false);
		Assert(!wrong.Allowed && wrong.Code == "invalid_credentials", "wrong password is rejected");

		await RunUowAsync(lease, async uow =>
		{
			await MySqlIdentityRepository.SetLocalPasswordAsync(uow, accountId, "next-password").ConfigureAwait(false);
			return true;
		}).ConfigureAwait(false);
		Assert(!(await MySqlIdentityRepository.VerifyLocalLoginAsync(factory, accountId, "password-123")
			.ConfigureAwait(false)).Allowed, "old password stops working after password change");
		Assert((await MySqlIdentityRepository.VerifyLocalLoginAsync(factory, accountId, "next-password")
			.ConfigureAwait(false)).Allowed, "new password works after password change");

		await RunUowAsync(lease, async uow =>
		{
			await MySqlIdentityRepository.SetAccountStatusAsync(uow, accountId, false).ConfigureAwait(false);
			return true;
		}).ConfigureAwait(false);
		MySqlLoginDecision disabled = await MySqlIdentityRepository.VerifyLocalLoginAsync(
			factory, accountId, "next-password").ConfigureAwait(false);
		Assert(!disabled.Allowed && disabled.Code == "account_disabled", "disabled account cannot log in");
		await RunUowAsync(lease, async uow =>
		{
			await MySqlIdentityRepository.SetAccountStatusAsync(uow, accountId, true).ConfigureAwait(false);
			return true;
		}).ConfigureAwait(false);
		Assert((await MySqlIdentityRepository.VerifyLocalLoginAsync(factory, accountId, "next-password")
			.ConfigureAwait(false)).Allowed, "re-enabled account can log in");
	}

	private static async Task TestCloudIdentityAsync(MySqlConnectionFactory factory)
	{
		const string provider = "google";
		const string subject = "cloud-subject-001";
		await using MySqlWriterLease lease = await MySqlWriterLease.AcquireAsync(factory, "b1.cloud", TimeSpan.FromSeconds(40))
			.ConfigureAwait(false);
		MySqlLoginDecision before = await MySqlIdentityRepository.VerifyCloudLoginAsync(factory, provider, subject)
			.ConfigureAwait(false);
		Assert(!before.Allowed && before.Code == "cloud_not_linked", "unknown cloud subject is rejected");

		MySqlCloudAccountProvisionResult provisioned = await RunUowAsync(lease, uow =>
			MySqlIdentityRepository.ProvisionCloudAccountAsync(uow, provider, subject, "acct-cloud"))
			.ConfigureAwait(false);
		Assert(provisioned.Created && provisioned.Account.PasswordHash == null
			&& provisioned.Identity.AccountId == "acct-cloud", "cloud provisioning creates an account without a password");
		MySqlCloudAccountProvisionResult replay = await RunUowAsync(lease, uow =>
			MySqlIdentityRepository.ProvisionCloudAccountAsync(uow, provider, subject, "acct-cloud"))
			.ConfigureAwait(false);
		Assert(!replay.Created && replay.Account.Revision == 1 && replay.Identity.Revision == 1,
			"cloud provisioning is idempotent for the same mapping");
		Assert(await MySqlRosterRepository.LoadRosterSnapshotAsync(factory, "acct-cloud").ConfigureAwait(false)
			!= null, "cloud-provisioned account receives a roster");
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlIdentityRepository.CreateLocalAccountAsync(uow, "acct-cloud", "password-123")),
			ex => ex.Code == "account_exists").ConfigureAwait(false);
		await RunUowAsync(lease, async uow =>
		{
			await MySqlIdentityRepository.CreateLocalAccountAsync(uow, "acct-link", "password-123").ConfigureAwait(false);
			return true;
		}).ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlIdentityRepository.ProvisionCloudAccountAsync(uow, provider, "cloud-subject-existing", "acct-link")),
			ex => ex.Code == "account_unlinked").ConfigureAwait(false);

		MySqlCloudIdentity linked = await RunUowAsync(lease, uow =>
			MySqlIdentityRepository.LinkCloudIdentityAsync(uow, "acct-link", provider, "subject-linear"))
			.ConfigureAwait(false);
		Assert(linked.AccountId == "acct-link", "cloud identity links to an existing local account");
		MySqlCloudIdentity linkedAgain = await RunUowAsync(lease, uow =>
			MySqlIdentityRepository.LinkCloudIdentityAsync(uow, "acct-link", provider, "subject-linear"))
			.ConfigureAwait(false);
		Assert(linkedAgain.Revision == linked.Revision, "cloud link is idempotent");
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlIdentityRepository.LinkCloudIdentityAsync(uow, "acct-cloud", provider, "subject-linear")),
			ex => ex.Code == "cloud_identity_in_use").ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlIdentityRepository.ProvisionCloudAccountAsync(uow, provider, "subject-linear", "acct-other-cloud")),
			ex => ex.Code == "cloud_identity_in_use").ConfigureAwait(false);
		MySqlLoginDecision cloudLogin = await MySqlIdentityRepository.VerifyCloudLoginAsync(
			factory, provider, "subject-linear").ConfigureAwait(false);
		Assert(cloudLogin.Allowed && cloudLogin.Identity.Subject == "subject-linear",
			"linked cloud identity can log in");
		MySqlLoginDecision cloudNoPassword = await MySqlIdentityRepository.VerifyLocalLoginAsync(
			factory, "acct-cloud", "password-123").ConfigureAwait(false);
		Assert(!cloudNoPassword.Allowed && cloudNoPassword.Code == "invalid_credentials",
			"cloud-only account has no local password");
	}

	private static async Task TestBansAsync(MySqlConnectionFactory factory)
	{
		const string accountId = "acct-ban";
		await using MySqlWriterLease lease = await MySqlWriterLease.AcquireAsync(factory, "b1.ban", TimeSpan.FromSeconds(40))
			.ConfigureAwait(false);
		await RunUowAsync(lease, async uow =>
		{
			await MySqlIdentityRepository.CreateLocalAccountAsync(uow, accountId, "password-123").ConfigureAwait(false);
			return true;
		}).ConfigureAwait(false);
		MySqlAccountBan first = await RunUowAsync(lease, uow =>
			MySqlIdentityRepository.BanAccountAsync(uow, accountId, "temporary ban", "b1-selftest",
				TimeSpan.FromHours(1))).ConfigureAwait(false);
		Assert(first.BanId > 0 && first.ExpiresAtUtc.HasValue && first.RevokedAtUtc == null,
			"temporary ban stores an expiry");
		MySqlLoginDecision banned = await MySqlIdentityRepository.VerifyLocalLoginAsync(
			factory, accountId, "password-123").ConfigureAwait(false);
		Assert(!banned.Allowed && banned.Code == "account_banned" && banned.ActiveBan.BanId == first.BanId,
			"active temporary ban rejects login");

		MySqlAccountBan permanent = await RunUowAsync(lease, uow =>
			MySqlIdentityRepository.BanAccountAsync(uow, accountId, "permanent ban", "b1-selftest"))
			.ConfigureAwait(false);
		Assert(!permanent.ExpiresAtUtc.HasValue, "permanent ban has no expiry");
		MySqlAccountBan active = await MySqlIdentityRepository.GetActiveBanAsync(factory, accountId)
			.ConfigureAwait(false);
		Assert(active.BanId == permanent.BanId, "active ban query returns the latest ban");
		await RunUowAsync(lease, async uow =>
		{
			Assert(await MySqlIdentityRepository.RevokeBanAsync(uow, accountId, permanent.BanId).ConfigureAwait(false),
				"permanent ban revoke succeeds");
			Assert(!await MySqlIdentityRepository.RevokeBanAsync(uow, accountId, permanent.BanId).ConfigureAwait(false),
				"second revoke is false");
			return true;
		}).ConfigureAwait(false);
		active = await MySqlIdentityRepository.GetActiveBanAsync(factory, accountId).ConfigureAwait(false);
		Assert(active.BanId == first.BanId, "next active ban is exposed after revoking the newest");

		await RunUowAsync(lease, async uow =>
		{
			Assert(await MySqlIdentityRepository.RevokeBanAsync(uow, accountId, first.BanId).ConfigureAwait(false),
				"temporary ban revoke succeeds");
			return true;
		}).ConfigureAwait(false);
		Assert((await MySqlIdentityRepository.VerifyLocalLoginAsync(factory, accountId, "password-123")
			.ConfigureAwait(false)).Allowed, "login is restored after all bans are revoked");

		MySqlAccountBan expiring = await RunUowAsync(lease, uow =>
			MySqlIdentityRepository.BanAccountAsync(uow, accountId, "expires quickly", "b1-selftest",
				TimeSpan.FromMilliseconds(100))).ConfigureAwait(false);
		await Task.Delay(300).ConfigureAwait(false);
		Assert(await MySqlIdentityRepository.GetActiveBanAsync(factory, accountId).ConfigureAwait(false) == null,
			"expired ban is no longer active");
		Assert((await MySqlIdentityRepository.VerifyLocalLoginAsync(factory, accountId, "password-123")
			.ConfigureAwait(false)).Allowed, "expired ban does not reject login");
		Assert(await MySqlIdentityRepository.FindBanAsync(factory, expiring.BanId).ConfigureAwait(false) != null,
			"expired ban remains in audit history");
		await ExpectAsync<ArgumentException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlIdentityRepository.BanAccountAsync(uow, accountId, "bad", "bad source with spaces"))).ConfigureAwait(false);
	}

	private static async Task TestRosterCapacityAsync(MySqlConnectionFactory factory)
	{
		const string accountId = "acct-roster";
		await using MySqlWriterLease lease = await MySqlWriterLease.AcquireAsync(factory, "b1.roster", TimeSpan.FromSeconds(40))
			.ConfigureAwait(false);
		await RunUowAsync(lease, async uow =>
		{
			await MySqlIdentityRepository.CreateLocalAccountAsync(uow, accountId, "password-123").ConfigureAwait(false);
			await MySqlIdentityRepository.CreateLocalAccountAsync(uow, "acct-roster-small", "password-123", 2)
				.ConfigureAwait(false);
			return true;
		}).ConfigureAwait(false);
		MySqlAccountRoster expanded = await RunUowAsync(lease, uow =>
			MySqlRosterRepository.SetRosterExtraSlotsAsync(uow, accountId, 10, 1)).ConfigureAwait(false);
		Assert(expanded.ExtraSlots == 10 && expanded.Capacity == 60 && expanded.Revision == 2,
			"extra slots use roster revision CAS");
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.SetRosterExtraSlotsAsync(uow, accountId, 11, 1)),
			ex => ex.Code == "roster_revision_conflict").ConfigureAwait(false);
		MySqlAccountRoster maximum = await RunUowAsync(lease, uow =>
			MySqlRosterRepository.SetRosterExtraSlotsAsync(uow, accountId, 50, 2)).ConfigureAwait(false);
		Assert(maximum.Capacity == 100 && maximum.Revision == 3, "base 50 plus extra 50 reaches 100 slots");
		await ExpectAsync<ArgumentOutOfRangeException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.SetRosterExtraSlotsAsync(uow, accountId, 51, 3))).ConfigureAwait(false);
		MySqlAccountRoster small = await RunUowAsync(lease, uow =>
			MySqlRosterRepository.SetRosterExtraSlotsAsync(uow, "acct-roster-small", 68, 1)).ConfigureAwait(false);
		Assert(small.Capacity == 70, "base 2 plus extra 68 reaches the extra-slot cap");
		await ExpectAsync<ArgumentOutOfRangeException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.SetRosterExtraSlotsAsync(uow, "acct-roster-small", 69, 2))).ConfigureAwait(false);
		MySqlAccountRoster unchanged = (await MySqlRosterRepository.LoadRosterSnapshotAsync(factory, "acct-roster-small")
			.ConfigureAwait(false)).Roster;
		Assert(unchanged.Revision == 2 && unchanged.Capacity == 70, "rejected slot change rolls back");
	}

	private static async Task TestCreateCharacterAsync(MySqlConnectionFactory factory)
	{
		const string accountId = "acct-char";
		await using MySqlWriterLease lease = await MySqlWriterLease.AcquireAsync(factory, "b1.char", TimeSpan.FromSeconds(40))
			.ConfigureAwait(false);
		await RunUowAsync(lease, async uow =>
		{
			await MySqlIdentityRepository.CreateLocalAccountAsync(uow, accountId, "password-123", 2).ConfigureAwait(false);
			await MySqlIdentityRepository.CreateLocalAccountAsync(uow, "acct-char-other", "password-123", 1)
				.ConfigureAwait(false);
			return true;
		}).ConfigureAwait(false);
		MySqlCharacter alice = await RunUowAsync(lease, uow =>
			MySqlRosterRepository.CreateCharacterAsync(uow, accountId, "Alice", 1, 0)).ConfigureAwait(false);
		Assert(alice.CharacterId == 1 && alice.Level == 1 && alice.Revision == 1 && alice.SlotIndex == 0,
			"first character gets ID 1 and level 1");
		Assert(!await MySqlRosterRepository.IsCharacterNameAvailableAsync(factory, "aLiCe").ConfigureAwait(false),
			"name lookup is case-insensitive");
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.CreateCharacterAsync(uow, "acct-char-other", "ALICE", 1, 0)),
			ex => ex.Code == "name_taken").ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.CreateCharacterAsync(uow, accountId, "Other", 1, 0)),
			ex => ex.Code == "slot_occupied").ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.CreateCharacterAsync(uow, accountId, "Other", 1, 2)),
			ex => ex.Code == "slot_unavailable").ConfigureAwait(false);
		await RunUowAsync(lease, uow =>
			MySqlRosterRepository.SetRosterExtraSlotsAsync(uow, accountId, 1, 1)).ConfigureAwait(false);
		MySqlCharacter bob = await RunUowAsync(lease, uow =>
			MySqlRosterRepository.CreateCharacterAsync(uow, accountId, "Bob", 1, 2)).ConfigureAwait(false);
		Assert(bob.CharacterId == 2, "character IDs are allocated from the shared transaction sequence");
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.CreateCharacterAsync(uow, accountId, "BranchLocked", 5, 1, 5)),
			ex => ex.Code == "career_unavailable").ConfigureAwait(false);
		MySqlCharacter jobs = await RunUowAsync(lease, uow =>
			MySqlRosterRepository.CreateCharacterAsync(uow, accountId, "Jobs", 5, 1, 0)).ConfigureAwait(false);
		Assert(jobs.Job == 5, "other career branches remain available");
		await ExpectAsync<ArgumentOutOfRangeException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.CreateCharacterAsync(uow, accountId, "BadGrow", 1, 1, 256))).ConfigureAwait(false);
		await ExpectAsync<ArgumentOutOfRangeException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.CreateCharacterAsync(uow, accountId, "BadJob", 65536, 1))).ConfigureAwait(false);
		await ExpectAsync<ArgumentException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.CreateCharacterAsync(uow, accountId, "1234567890123", 1, 1))).ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.CreateCharacterAsync(uow, accountId, "Bob2", 1, 1)),
			ex => ex.Code == "slot_occupied").ConfigureAwait(false);
		MySqlCharacter other = await RunUowAsync(lease, uow =>
			MySqlRosterRepository.CreateCharacterAsync(uow, "acct-char-other", "Other", 2, 0)).ConfigureAwait(false);
		Assert(other.CharacterId == 4, "sequence allocation is shared across accounts");
	}

	private static async Task TestRenameCharacterAsync(MySqlConnectionFactory factory)
	{
		const string accountA = "acct-ren-a";
		const string accountB = "acct-ren-b";
		await using MySqlWriterLease lease = await MySqlWriterLease.AcquireAsync(factory, "b1.rename", TimeSpan.FromSeconds(40))
			.ConfigureAwait(false);
		MySqlCharacter alice = null;
		MySqlCharacter bob = null;
		MySqlCharacter carol = null;
		await RunUowAsync(lease, async uow =>
		{
			await MySqlIdentityRepository.CreateLocalAccountAsync(uow, accountA, "password-123", 2).ConfigureAwait(false);
			await MySqlIdentityRepository.CreateLocalAccountAsync(uow, accountB, "password-123", 2).ConfigureAwait(false);
			alice = await MySqlRosterRepository.CreateCharacterAsync(uow, accountA, "ResAlice", 1, 0).ConfigureAwait(false);
			bob = await MySqlRosterRepository.CreateCharacterAsync(uow, accountA, "ResBob", 1, 1).ConfigureAwait(false);
			carol = await MySqlRosterRepository.CreateCharacterAsync(uow, accountB, "ResCarol", 1, 0).ConfigureAwait(false);
			return true;
		}).ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.RenameCharacterIdentityAsync(uow, accountA, alice.CharacterId, "ResAlice", "ResAlicia", false)),
			ex => ex.Code == "rename_not_eligible").ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.RenameCharacterIdentityAsync(uow, accountA, alice.CharacterId, "WrongOld", "ResAlicia", true)),
			ex => ex.Code == "name_mismatch").ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.RenameCharacterIdentityAsync(uow, accountA, alice.CharacterId, "ResAlice", "ResCarol", true)),
			ex => ex.Code == "name_taken").ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.RenameCharacterIdentityAsync(uow, accountA, alice.CharacterId, "ResAlice", "ResAlice", true)),
			ex => ex.Code == "name_taken").ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.RenameCharacterIdentityAsync(uow, accountB, alice.CharacterId, "ResAlice", "ResAlicia", true)),
			ex => ex.Code == "character_not_found").ConfigureAwait(false);

		MySqlCharacter renamed = await RunUowAsync(lease, uow =>
			MySqlRosterRepository.RenameCharacterIdentityAsync(uow, accountA, alice.CharacterId, "ResAlice", "ResAlicia", true))
			.ConfigureAwait(false);
		Assert(renamed.Name == "ResAlicia" && renamed.Revision == alice.Revision + 1 && renamed.AccountId == accountA,
			"rename updates the character identity and revision (got name=" + renamed.Name
			+ ", revision=" + renamed.Revision.ToString(CultureInfo.InvariantCulture)
			+ ", previous=" + alice.Revision.ToString(CultureInfo.InvariantCulture)
			+ ", account=" + renamed.AccountId + ")");
		IReadOnlyList<MySqlFormerCharacterName> history = await MySqlRosterRepository.GetFormerNamesAsync(
			factory, alice.CharacterId).ConfigureAwait(false);
		Assert(history.Count == 1 && history[0].FormerName == "ResAlice" && history[0].AccountId == accountA,
			"rename appends the former name");
		double days = (history[0].ExpiresAtUtc - history[0].ReservedAtUtc).TotalDays;
		Assert(days > 179.99 && days < 180.01, "former name reservation is 180 days");
		Assert(await StringScalarAsync(factory,
			"SELECT `state` FROM `s9_character_names` WHERE `name_key` = @key",
			("@key", MySqlIdentityRules.CharacterNameKey("ResAlice"))).ConfigureAwait(false) == "reserved",
			"former name is reserved in the single name authority");
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.CreateCharacterAsync(uow, accountB, "resalice", 1, 1)),
			ex => ex.Code == "name_taken").ConfigureAwait(false);

		string oldKey = MySqlIdentityRules.CharacterNameKey("ResAlice");
		await ExecuteAsync(factory,
			"UPDATE `s9_character_names` SET `expires_at_utc` = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND "
			+ "WHERE `name_key` = @key", ("@key", oldKey)).ConfigureAwait(false);
		Assert(await MySqlRosterRepository.IsCharacterNameAvailableAsync(factory, "RESALICE").ConfigureAwait(false),
			"expired reserved name becomes available");
		MySqlCharacter reclaimed = await RunUowAsync(lease, uow =>
			MySqlRosterRepository.CreateCharacterAsync(uow, accountB, "ResAlice", 1, 1)).ConfigureAwait(false);
		Assert(reclaimed.CharacterId != alice.CharacterId && reclaimed.Name == "ResAlice",
			"expired reservation is reclaimed by a new character");
		Assert(await MySqlRosterRepository.FindCharacterAsync(factory, reclaimed.CharacterId).ConfigureAwait(false)
			!= null, "reclaimed character is readable");
		Assert(Convert.ToInt64(await ScalarAsync(factory,
			"SELECT COUNT(*) FROM `s9_former_character_names` WHERE `character_id` = @id",
			("@id", alice.CharacterId)).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1,
			"reclaim keeps former-name history");
		Assert(await RunUowAsync(lease, uow =>
			MySqlRosterRepository.DeleteCharacterIdentityAsync(uow, accountA, alice.CharacterId)).ConfigureAwait(false),
			"renamed character can be deleted");
		Assert(await MySqlRosterRepository.FindCharacterAsync(factory, alice.CharacterId).ConfigureAwait(false) == null,
			"deleted character is gone");
		Assert(await MySqlRosterRepository.IsCharacterNameAvailableAsync(factory, "ResAlicia").ConfigureAwait(false),
			"active name is freed when the character is deleted");
		Assert((await MySqlRosterRepository.GetFormerNamesAsync(factory, alice.CharacterId).ConfigureAwait(false)).Count == 1,
			"former-name history survives character deletion");
		Assert(!await RunUowAsync(lease, uow =>
			MySqlRosterRepository.DeleteCharacterIdentityAsync(uow, accountA, alice.CharacterId)).ConfigureAwait(false),
			"deleting a missing character returns false");
		Assert((await MySqlRosterRepository.FindCharacterAsync(factory, carol.CharacterId).ConfigureAwait(false)) != null,
			"other accounts' characters are untouched");
	}

	private static async Task TestRosterOrderAsync(MySqlConnectionFactory factory)
	{
		const string accountId = "acct-order";
		await using MySqlWriterLease lease = await MySqlWriterLease.AcquireAsync(factory, "b1.order", TimeSpan.FromSeconds(50))
			.ConfigureAwait(false);
		MySqlCharacter alpha = null;
		MySqlCharacter bravo = null;
		MySqlCharacter charlie = null;
		await RunUowAsync(lease, async uow =>
		{
			await MySqlIdentityRepository.CreateLocalAccountAsync(uow, accountId, "password-123", 3).ConfigureAwait(false);
			alpha = await MySqlRosterRepository.CreateCharacterAsync(uow, accountId, "Alpha", 1, 0).ConfigureAwait(false);
			bravo = await MySqlRosterRepository.CreateCharacterAsync(uow, accountId, "Bravo", 1, 1).ConfigureAwait(false);
			charlie = await MySqlRosterRepository.CreateCharacterAsync(uow, accountId, "Charlie", 1, 2).ConfigureAwait(false);
			return true;
		}).ConfigureAwait(false);
		await RunUowAsync(lease, async uow =>
		{
			await MySqlIdentityRepository.SetAccountStatusAsync(uow, accountId, false).ConfigureAwait(false);
			return true;
		}).ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.DeleteCharacterIdentityAsync(uow, accountId, charlie.CharacterId)),
			ex => ex.Code == "account_disabled").ConfigureAwait(false);
		await RunUowAsync(lease, async uow =>
		{
			await MySqlIdentityRepository.SetAccountStatusAsync(uow, accountId, true).ConfigureAwait(false);
			return true;
		}).ConfigureAwait(false);
		MySqlRosterSnapshot initial = await MySqlRosterRepository.LoadRosterSnapshotAsync(factory, accountId)
			.ConfigureAwait(false);
		Assert(initial.Order == null && initial.DisplayCharacters.Select(c => c.CharacterId)
			.SequenceEqual(new[] { alpha.CharacterId, bravo.CharacterId, charlie.CharacterId }),
			"missing order falls back to slot order");
		MySqlRosterOrder saved = await RunUowAsync(lease, uow =>
			MySqlRosterRepository.SetRosterOrderAsync(uow, accountId, 0,
				new[] { charlie.CharacterId, alpha.CharacterId },
				new Dictionary<int, int> { [1] = bravo.CharacterId })).ConfigureAwait(false);
		Assert(saved.Revision == 1 && saved.UpdatedAtUtc.Kind == DateTimeKind.Utc,
			"first order save starts at revision 1");
		MySqlRosterSnapshot ordered = await MySqlRosterRepository.LoadRosterSnapshotAsync(factory, accountId)
			.ConfigureAwait(false);
		Assert(ordered.Order.Ordinary.SequenceEqual(new[] { charlie.CharacterId, alpha.CharacterId })
			&& ordered.Order.Favorites[1] == bravo.CharacterId, "order round-trips ordinary and favorite namespaces");
		Assert(ordered.DisplayCharacters.Select(c => c.CharacterId)
			.SequenceEqual(new[] { charlie.CharacterId, alpha.CharacterId, bravo.CharacterId }),
			"display lists ordinary ranks before favorites");

		await RunUowAsync(lease, uow =>
			MySqlRosterRepository.SetRosterExtraSlotsAsync(uow, accountId, 1, initial.Roster.Revision)).ConfigureAwait(false);
		MySqlCharacter delta = await RunUowAsync(lease, uow =>
			MySqlRosterRepository.CreateCharacterAsync(uow, accountId, "Delta", 1, 3)).ConfigureAwait(false);
		MySqlRosterSnapshot withNew = await MySqlRosterRepository.LoadRosterSnapshotAsync(factory, accountId)
			.ConfigureAwait(false);
		Assert(withNew.DisplayCharacters.Select(c => c.CharacterId)
			.SequenceEqual(new[] { charlie.CharacterId, alpha.CharacterId, delta.CharacterId, bravo.CharacterId }),
			"unsaved new character renders between ordinary ranks and favorites");
		MySqlRosterOrder full = await RunUowAsync(lease, uow =>
			MySqlRosterRepository.SetRosterOrderAsync(uow, accountId, 1,
				new[] { delta.CharacterId, charlie.CharacterId, alpha.CharacterId, bravo.CharacterId },
				new Dictionary<int, int>())).ConfigureAwait(false);
		Assert(full.Revision == 2, "existing order save advances revision to 2");
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.SetRosterOrderAsync(uow, accountId, 1,
					new[] { delta.CharacterId, charlie.CharacterId, alpha.CharacterId, bravo.CharacterId },
					new Dictionary<int, int>())),
			ex => ex.Code == "roster_order_conflict").ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.SetRosterOrderAsync(uow, accountId, 2,
					new[] { delta.CharacterId, charlie.CharacterId, alpha.CharacterId },
					new Dictionary<int, int>())),
			ex => ex.Code == "roster_order_invalid").ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.SetRosterOrderAsync(uow, accountId, 2,
					new[] { delta.CharacterId, charlie.CharacterId, alpha.CharacterId, bravo.CharacterId, delta.CharacterId },
					new Dictionary<int, int>())),
			ex => ex.Code == "roster_order_invalid").ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.SetRosterOrderAsync(uow, accountId, 2,
					new[] { delta.CharacterId, charlie.CharacterId, alpha.CharacterId },
					new Dictionary<int, int> { [1] = bravo.CharacterId, [2] = bravo.CharacterId })),
			ex => ex.Code == "roster_order_invalid").ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.SetRosterOrderAsync(uow, accountId, 2,
					new[] { delta.CharacterId, charlie.CharacterId, alpha.CharacterId, bravo.CharacterId },
					new Dictionary<int, int> { [1] = bravo.CharacterId })),
			ex => ex.Code == "roster_order_invalid").ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.SetRosterOrderAsync(uow, accountId, 2,
					new[] { delta.CharacterId, charlie.CharacterId, alpha.CharacterId },
					new Dictionary<int, int> { [5] = bravo.CharacterId })),
			ex => ex.Code == "roster_order_invalid").ConfigureAwait(false);
		await ExpectAsync<MySqlIdentityException>(async () =>
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.SetRosterOrderAsync(uow, accountId, 2,
					new[] { delta.CharacterId, charlie.CharacterId, alpha.CharacterId },
					new Dictionary<int, int> { [0] = bravo.CharacterId })),
			ex => ex.Code == "roster_order_invalid").ConfigureAwait(false);
		MySqlRosterOrder favorites = await RunUowAsync(lease, uow =>
			MySqlRosterRepository.SetRosterOrderAsync(uow, accountId, 2,
				new[] { delta.CharacterId, charlie.CharacterId, alpha.CharacterId },
				new Dictionary<int, int> { [2] = bravo.CharacterId })).ConfigureAwait(false);
		Assert(favorites.Revision == 3 && favorites.Favorites[2] == bravo.CharacterId,
			"valid favorite layout saves at revision 3");

		Assert(await RunUowAsync(lease, uow =>
			MySqlRosterRepository.DeleteCharacterIdentityAsync(uow, accountId, charlie.CharacterId)).ConfigureAwait(false),
			"ordered character can be deleted");
		MySqlRosterSnapshot afterDelete = await MySqlRosterRepository.LoadRosterSnapshotAsync(factory, accountId)
			.ConfigureAwait(false);
		Assert(afterDelete.Order.Revision == 4
			&& afterDelete.Order.Ordinary.SequenceEqual(new[] { delta.CharacterId, alpha.CharacterId })
			&& afterDelete.Order.Favorites[2] == bravo.CharacterId,
			"character deletion removes its order item and advances the order revision");
		Assert(afterDelete.DisplayCharacters.Select(c => c.CharacterId)
			.SequenceEqual(new[] { delta.CharacterId, alpha.CharacterId, bravo.CharacterId }),
			"display order remains valid after deletion");
		Assert(await MySqlRosterRepository.IsCharacterNameAvailableAsync(factory, "Charlie").ConfigureAwait(false),
			"delete frees the character name");
	}

	private static async Task TestConcurrencyAsync(MySqlConnectionFactory factory)
	{
		await using MySqlWriterLease lease = await MySqlWriterLease.AcquireAsync(factory, "b1.concurrent", TimeSpan.FromSeconds(60))
			.ConfigureAwait(false);
		await RunUowAsync(lease, async uow =>
		{
			await MySqlIdentityRepository.CreateLocalAccountAsync(uow, "acct-con-a", "password-123", 1).ConfigureAwait(false);
			await MySqlIdentityRepository.CreateLocalAccountAsync(uow, "acct-con-b", "password-123", 1).ConfigureAwait(false);
			await MySqlIdentityRepository.CreateLocalAccountAsync(uow, "acct-con-c", "password-123", 2).ConfigureAwait(false);
			await MySqlIdentityRepository.CreateLocalAccountAsync(uow, "acct-con-d", "password-123", 2).ConfigureAwait(false);
			return true;
		}).ConfigureAwait(false);

		async Task<bool> TrySameNameAsync(string accountId)
		{
			try
			{
				await RunUowAsync(lease, uow =>
					MySqlRosterRepository.CreateCharacterAsync(uow, accountId, "SameName", 1, 0)).ConfigureAwait(false);
				return true;
			}
			catch (MySqlIdentityException ex) when (ex.Code == "name_taken")
			{
				return false;
			}
			catch (MySqlException ex) when (ex.Number is 1062 or 1213)
			{
				return false;
			}
		}
		bool[] sameName = await Task.WhenAll(
			Task.Run(() => TrySameNameAsync("acct-con-a")),
			Task.Run(() => TrySameNameAsync("acct-con-b"))).ConfigureAwait(false);
		Assert(sameName.Count(success => success) == 1,
			"concurrent same-name creation allows exactly one winner");
		Assert(Convert.ToInt64(await ScalarAsync(factory,
			"SELECT COUNT(*) FROM `s9_characters` WHERE `name` = 'SameName'").ConfigureAwait(false),
			CultureInfo.InvariantCulture) == 1,
			"concurrent name creation leaves one global name owner");

		async Task<bool> TryCreateAsync(string accountId, string name, int slot)
		{
			await RunUowAsync(lease, uow =>
				MySqlRosterRepository.CreateCharacterAsync(uow, accountId, name, 1, slot)).ConfigureAwait(false);
			return true;
		}
		bool[] sameAccount = await Task.WhenAll(
			Task.Run(() => TryCreateAsync("acct-con-c", "ConcOne", 0)),
			Task.Run(() => TryCreateAsync("acct-con-c", "ConcTwo", 1))).ConfigureAwait(false);
		Assert(sameAccount.All(success => success),
			"same-account concurrent creations serialize and both commit");

		MySqlCharacter x = null;
		MySqlCharacter y = null;
		await RunUowAsync(lease, async uow =>
		{
			x = await MySqlRosterRepository.CreateCharacterAsync(uow, "acct-con-d", "OrderX", 1, 0).ConfigureAwait(false);
			y = await MySqlRosterRepository.CreateCharacterAsync(uow, "acct-con-d", "OrderY", 1, 1).ConfigureAwait(false);
			return true;
		}).ConfigureAwait(false);
		var orderA = new[] { y.CharacterId, x.CharacterId };
		var orderB = new[] { x.CharacterId, y.CharacterId };
		async Task<bool> TryOrderAsync(int[] order)
		{
			try
			{
				await RunUowAsync(lease, uow =>
					MySqlRosterRepository.SetRosterOrderAsync(uow, "acct-con-d", 0, order,
						new Dictionary<int, int>())).ConfigureAwait(false);
				return true;
			}
			catch (MySqlIdentityException ex) when (ex.Code == "roster_order_conflict")
			{
				return false;
			}
		}
		bool[] orderResults = await Task.WhenAll(
			Task.Run(() => TryOrderAsync(orderA)),
			Task.Run(() => TryOrderAsync(orderB))).ConfigureAwait(false);
		Assert(orderResults.Count(success => success) == 1,
			"concurrent order saves with the same revision have one winner");
		MySqlRosterSnapshot final = await MySqlRosterRepository.LoadRosterSnapshotAsync(factory, "acct-con-d")
			.ConfigureAwait(false);
		Assert(final.Order.Revision == 1 && final.Order.Ordinary.Count == 2,
			"winning order is committed once");
	}

	private static async Task TestStorageRuntimeAsync(string connectionString)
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
				WriterScope = "b1.runtime.selftest",
				LeaseSeconds = 12
			}
		};
		const string account = "acct-runtime-auth";
		const string solo = "solo0123456789abcdef";
		const string proof = "0123456789ABCDEF0123456789ABCDEF";
		await using (StorageRuntime runtime = await StorageRuntime.OpenAsync(cfg))
		{
			Assert(runtime.Mode == StorageRuntime.MySqlMode, "explicit storage runtime selects MySQL");
			await ExpectAsync<MySqlLeaseHeldException>(() => StorageRuntime.OpenAsync(cfg),
				ex => ex.Message.Contains("lease", StringComparison.OrdinalIgnoreCase));
			Assert(await runtime.RegisterLocalAsync(account, "runtime-password"), "runtime registers a local account");
			Assert(!await runtime.RegisterLocalAsync(account, "other-password"), "runtime reports duplicate account");
			Assert((await runtime.LoginLocalAsync(account, "runtime-password")).Allowed, "runtime authenticates the account");
			Assert(!(await runtime.LoginLocalAsync(account, "wrong-password")).Allowed, "runtime rejects wrong password");
			Assert(await runtime.VerifyLocalProfileAsync(solo, proof, create: true), "runtime creates a first-run solo profile");
			Assert(await runtime.VerifyLocalProfileAsync(solo, proof, create: false), "runtime verifies an existing solo profile");
			Assert(!await runtime.VerifyLocalProfileAsync(solo, new string('A', 32), create: false),
				"runtime rejects a wrong solo proof");
		}
		await using StorageRuntime reopened = await StorageRuntime.OpenAsync(cfg);
		Assert(reopened.Lease.Fence.FencingToken > 1, "graceful dispose releases the writer lease");
	}

	private static async Task TestRuntimeRosterAndIsolationAsync(string connectionString)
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
				WriterScope = "b1.runtime.roster.selftest",
				LeaseSeconds = 12
			}
		};
		const string account = "acct-runtime-roster";
		await using StorageRuntime runtime = await StorageRuntime.OpenAsync(cfg);
		Assert(await runtime.RegisterLocalAsync(account, "runtime-password"), "runtime roster fixture account exists");
		Assert(await runtime.CheckAccountAccessAsync(account), "runtime access check accepts an active account");
		await using (MySqlUnitOfWork disable = await runtime.Lease.BeginUnitOfWorkAsync().ConfigureAwait(false))
		{
			await MySqlIdentityRepository.SetAccountStatusAsync(disable, account, false).ConfigureAwait(false);
			await disable.CommitAsync().ConfigureAwait(false);
		}
		Assert(!await runtime.CheckAccountAccessAsync(account), "runtime access check rejects a disabled account");
		await using (MySqlUnitOfWork enable = await runtime.Lease.BeginUnitOfWorkAsync().ConfigureAwait(false))
		{
			await MySqlIdentityRepository.SetAccountStatusAsync(enable, account, true).ConfigureAwait(false);
			await enable.CommitAsync().ConfigureAwait(false);
		}
		Assert(await runtime.IsCharacterNameAvailableAsync("RunRosterOne"), "runtime exposes name availability");
		MySqlCharacter created = await runtime.CreateCharacterAsync(account, "RunRosterOne", 0, 0, 0)
			.ConfigureAwait(false);
		Assert(created.CharacterId > 0 && !await runtime.IsCharacterNameAvailableAsync("RunRosterOne"),
			"runtime creates a roster entry through its fenced unit of work");
		MySqlRosterSnapshot snapshot = await runtime.LoadRosterAsync(account).ConfigureAwait(false);
		Assert(snapshot.DisplayCharacters.Any(c => c.CharacterId == created.CharacterId),
			"runtime loads the committed roster");
		Assert(await runtime.SaveRosterOrderAsync(account, snapshot.Order.Revision,
			new[] { created.CharacterId }, new Dictionary<int, int>()), "runtime saves roster ordering by revision");
		Assert(await runtime.SaveRosterOrderAsync(account, snapshot.Order.Revision - 1,
			new[] { created.CharacterId }, new Dictionary<int, int>()) == false,
			"runtime rejects a stale roster revision");
		Assert(await runtime.DeleteCharacterAsync(account, created.Name) == created.CharacterId,
			"runtime deletes the owned roster entry");
		var (accounts, characters) = await runtime.CountIdentityAsync().ConfigureAwait(false);
		Assert(accounts > 0 && characters > 0, "runtime reports identity counts");

		string root = Path.Combine(Path.GetTempPath(), "s9a4_b1_dormant_" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		try
		{
			var log = new FileLog(root);
			var dormant = new CharStore(cfg, log, root, legacyStateEnabled: false);
			Assert(!File.Exists(Path.Combine(root, "state", "store.json")),
				"MySQL mode does not create legacy state/store.json");
			bool activityBlocked = false;
			try { _ = dormant.ActivitySwitches; }
			catch (InvalidOperationException) { activityBlocked = true; }
			Assert(activityBlocked, "legacy activity switches fail closed in MySQL mode");
			var game = new GameServer(cfg, dormant, log);
			var gm = new GmApplication(dormant, game, log, root, runtime);
			using JsonDocument empty = JsonDocument.Parse("{}");
			string status = JsonSerializer.Serialize(await gm.Dispatch("status", empty.RootElement).ConfigureAwait(false));
			Assert(status.Contains("\"backend\":\"mysql\"", StringComparison.Ordinal)
				&& status.Contains("\"legacyStorageEnabled\":false", StringComparison.Ordinal),
				"GM status reports MySQL storage and disabled legacy storage");
			bool gmBlocked = false;
			try { await gm.Dispatch("characters", empty.RootElement).ConfigureAwait(false); }
			catch (InvalidDataException) { gmBlocked = true; }
			Assert(gmBlocked, "GM gameplay operations fail closed in MySQL B1");
			Assert(!File.Exists(Path.Combine(root, "state", "store.json")),
				"GM status and rejection do not create legacy state/store.json");
		}
		finally
		{
			try { Directory.Delete(root, recursive: true); } catch { }
		}
	}

	private static MySqlConnectionFactory CreateFactoryFromEnvironment()
	{
		string connectionString = Environment.GetEnvironmentVariable(MySqlConnectionFactory.ConnectionEnvironment);
		if (string.IsNullOrWhiteSpace(connectionString))
			throw new MySqlStorageException("Set " + MySqlConnectionFactory.ConnectionEnvironment
				+ " to an existing MySQL 8.4 database before using mysql-b1 commands.");
		return MySqlConnectionFactory.Create(connectionString);
	}

	private static async Task<T> RunUowAsync<T>(
		MySqlWriterLease lease, Func<MySqlUnitOfWork, Task<T>> operation)
	{
		await using MySqlUnitOfWork unitOfWork = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false);
		T result = await operation(unitOfWork).ConfigureAwait(false);
		await unitOfWork.CommitAsync().ConfigureAwait(false);
		return result;
	}

	private static async Task<object> ScalarAsync(
		MySqlConnectionFactory factory, string sql, params (string Name, object Value)[] parameters)
	{
		await using MySqlConnection connection = await factory.OpenAsync().ConfigureAwait(false);
		await using var command = new MySqlCommand(sql, connection);
		foreach (var parameter in parameters)
			command.Parameters.AddWithValue(parameter.Name, parameter.Value);
		return await command.ExecuteScalarAsync().ConfigureAwait(false);
	}

	private static async Task<string> StringScalarAsync(
		MySqlConnectionFactory factory, string sql, params (string Name, object Value)[] parameters)
	{
		object value = await ScalarAsync(factory, sql, parameters).ConfigureAwait(false);
		return value == null || value == DBNull.Value ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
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

	private static void Expect<TException>(Action action) where TException : Exception
	{
		try
		{
			action();
		}
		catch (TException)
		{
			return;
		}
		throw new InvalidOperationException("Expected " + typeof(TException).Name + " was not observed.");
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
}
