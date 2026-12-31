using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlMigration(int Version, string Name, string Sql, string Checksum);

internal sealed record MySqlMigrationResult(int Version, string Name, bool Applied, long ExecutionMilliseconds);

internal static class MySqlMigrationCatalog
{
	private const string ResourcePrefix = "FreshRoot.MySqlMigrations.";

	public static IReadOnlyList<MySqlMigration> LoadDefault()
	{
		Assembly assembly = typeof(MySqlMigrationCatalog).Assembly;
		return new[]
		{
			Load(assembly, 1, "b0_foundation", "0001_b0_foundation.sql"),
			Load(assembly, 2, "b0_object_revisions", "0002_b0_object_revisions.sql"),
			Load(assembly, 3, "b1_identity_roster", "0003_b1_identity_roster.sql"),
			Load(assembly, 4, "b2_character_state", "0004_b2_character_state.sql"),
			Load(assembly, 5, "b3_wallet_assets", "0005_b3_wallet_assets.sql"),
			Load(assembly, 6, "b2b3_remaining", "0006_b2b3_remaining.sql"),
			Load(assembly, 7, "b4_mail", "0007_b4_mail.sql"),
			Load(assembly, 8, "b5_relations", "0008_b5_relations.sql"),
			Load(assembly, 9, "b6_progress_rewards", "0009_b6_progress_rewards.sql")
		};
	}

	public static MySqlMigration Create(int version, string name, string sql)
	{
		if (version < 1)
			throw new ArgumentOutOfRangeException(nameof(version));
		name = MySqlStorageValidation.AsciiToken(name, nameof(name), 128);
		if (string.IsNullOrWhiteSpace(sql))
			throw new ArgumentException("Migration SQL is required.", nameof(sql));
		string normalized = Normalize(sql);
		string checksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
		return new MySqlMigration(version, name, normalized, checksum);
	}

	internal static IReadOnlyList<MySqlMigration> ValidateAndSort(IEnumerable<MySqlMigration> migrations)
	{
		var result = new List<MySqlMigration>();
		var versions = new HashSet<int>();
		var names = new HashSet<string>(StringComparer.Ordinal);
		foreach (MySqlMigration migration in migrations.OrderBy(m => m.Version))
		{
			if (migration == null)
				throw new ArgumentException("Migration catalog contains a null entry.", nameof(migrations));
			if (migration.Version < 1 || string.IsNullOrWhiteSpace(migration.Sql))
				throw new ArgumentException("Migration version and SQL are required.", nameof(migrations));
			MySqlStorageValidation.AsciiToken(migration.Name, nameof(migration.Name), 128);
			if (migration.Checksum == null || migration.Checksum.Length != 64
				|| migration.Checksum.Any(c => !char.IsAsciiHexDigit(c)))
				throw new ArgumentException("Migration checksum must be SHA-256 hex.", nameof(migrations));
			if (!versions.Add(migration.Version))
				throw new ArgumentException("Duplicate migration version " + migration.Version + ".", nameof(migrations));
			if (migration.Version != result.Count + 1)
				throw new ArgumentException("Migration versions must be contiguous starting at 1.", nameof(migrations));
			if (!names.Add(migration.Name))
				throw new ArgumentException("Duplicate migration name '" + migration.Name + "'.", nameof(migrations));
			result.Add(migration);
		}
		return result;
	}

	private static MySqlMigration Load(Assembly assembly, int version, string name, string fileName)
	{
		string resourceName = ResourcePrefix + fileName;
		using Stream stream = assembly.GetManifestResourceStream(resourceName)
			?? throw new InvalidOperationException("Missing embedded MySQL migration resource: " + resourceName);
		using var reader = new StreamReader(stream, new UTF8Encoding(false, true), true);
		return Create(version, name, reader.ReadToEnd());
	}

	private static string Normalize(string sql)
	{
		return sql.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('\uFEFF');
	}
}

internal sealed class MySqlMigrationRunner
{
	private const string HistoryTableDdl = """
		CREATE TABLE IF NOT EXISTS `s9_schema_migrations` (
		  `version` INT UNSIGNED NOT NULL,
		  `name` VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
		  `checksum` CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
		  `applied_at_utc` DATETIME(6) NOT NULL,
		  `execution_ms` INT UNSIGNED NOT NULL,
		  PRIMARY KEY (`version`),
		  UNIQUE KEY `uq_s9_schema_migrations_name` (`name`)
		) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci
		""";

	internal sealed record AppliedMigration(int Version, string Name, string Checksum);

	private readonly MySqlConnectionFactory _factory;
	private readonly IReadOnlyList<MySqlMigration> _migrations;

	public MySqlMigrationRunner(MySqlConnectionFactory factory, IEnumerable<MySqlMigration> migrations = null)
	{
		_factory = factory ?? throw new ArgumentNullException(nameof(factory));
		_migrations = MySqlMigrationCatalog.ValidateAndSort(migrations ?? MySqlMigrationCatalog.LoadDefault());
		if (_migrations.Count == 0)
			throw new ArgumentException("At least one migration is required.", nameof(migrations));
	}

	public async Task<IReadOnlyList<MySqlMigrationResult>> MigrateAsync(CancellationToken cancellationToken = default)
	{
		string lockName = CreateLockName(_factory.DatabaseName);
		await using MySqlConnection connection = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		await MySqlServerVersion.RequireAsync(connection, cancellationToken).ConfigureAwait(false);
		bool lockHeld = await AcquireLockAsync(connection, lockName, cancellationToken).ConfigureAwait(false);
		if (!lockHeld)
			throw new MySqlMigrationException("migration_lock_timeout", "Another migration holds the migration lock.");
		try
		{
			await EnsureHistoryTableAsync(connection, cancellationToken).ConfigureAwait(false);
			Dictionary<int, AppliedMigration> applied = await ReadAppliedAsync(connection, cancellationToken).ConfigureAwait(false);
			CheckAppliedAgainstCatalog(applied);
			await MySqlSchemaContract.VerifyAsync(connection, _migrations.Take(applied.Count), cancellationToken);
			var results = new List<MySqlMigrationResult>();
			foreach (MySqlMigration migration in _migrations)
			{
				if (applied.ContainsKey(migration.Version))
				{
					results.Add(new MySqlMigrationResult(migration.Version, migration.Name, false, 0));
					continue;
				}
				var stopwatch = Stopwatch.StartNew();
				try
				{
					using (var applyCommand = new MySqlCommand(migration.Sql, connection))
						await applyCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
					// IF NOT EXISTS also accepts an unrelated or partially restored table.
					// Do not certify such a schema in the history ledger.
					await MySqlSchemaContract.VerifyAsync(connection, new[] { migration }, cancellationToken);
					stopwatch.Stop();
					using var recordCommand = new MySqlCommand(
						"INSERT INTO `s9_schema_migrations` (`version`, `name`, `checksum`, `applied_at_utc`, `execution_ms`) "
						+ "VALUES (@version, @name, @checksum, UTC_TIMESTAMP(6), @executionMs)", connection);
					recordCommand.Parameters.AddWithValue("@version", migration.Version);
					recordCommand.Parameters.AddWithValue("@name", migration.Name);
					recordCommand.Parameters.AddWithValue("@checksum", migration.Checksum);
					recordCommand.Parameters.AddWithValue("@executionMs",
						Math.Min(stopwatch.ElapsedMilliseconds, (long)uint.MaxValue));
					int recorded = await recordCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
					if (recorded != 1)
						throw new MySqlMigrationException("migration_record_failed", "Migration history insert affected " + recorded + " rows.");
				}
				catch (Exception ex) when (ex is not OperationCanceledException and not MySqlMigrationException and not MySqlSchemaValidationException)
				{
					throw new MySqlMigrationException("migration_execution_failed",
						"Migration " + migration.Version + " ('" + migration.Name + "') failed: " + ex.Message, ex);
				}
				results.Add(new MySqlMigrationResult(migration.Version, migration.Name, true, stopwatch.ElapsedMilliseconds));
			}
			return results;
		}
		finally
		{
			await ReleaseLockAsync(connection, lockName).ConfigureAwait(false);
		}
	}

	internal static string CreateLockName(string databaseName)
	{
		byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(databaseName));
		return "s9a4_migrate_" + Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
	}

	private static async Task<bool> AcquireLockAsync(MySqlConnection connection, string lockName, CancellationToken cancellationToken)
	{
		using var command = new MySqlCommand("SELECT GET_LOCK(@lockName, 15)", connection);
		command.Parameters.AddWithValue("@lockName", lockName);
		object value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return value != null && value != DBNull.Value && Convert.ToInt32(value, CultureInfo.InvariantCulture) == 1;
	}

	private static async Task ReleaseLockAsync(MySqlConnection connection, string lockName)
	{
		try
		{
			using var command = new MySqlCommand("SELECT RELEASE_LOCK(@lockName)", connection);
			command.Parameters.AddWithValue("@lockName", lockName);
			await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
		}
		catch
		{
			// Closing the session also releases a named lock. Preserve the original migration failure.
		}
	}

	private static async Task EnsureHistoryTableAsync(MySqlConnection connection, CancellationToken cancellationToken)
	{
		using var command = new MySqlCommand(HistoryTableDdl, connection);
		await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
	}

	internal static async Task<Dictionary<int, AppliedMigration>> ReadAppliedAsync(
		MySqlConnection connection, CancellationToken cancellationToken)
	{
		var applied = new Dictionary<int, AppliedMigration>();
		using var command = new MySqlCommand(
			"SELECT `version`, `name`, `checksum` FROM `s9_schema_migrations` ORDER BY `version`", connection);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
		{
			applied.Add(reader.GetInt32(0), new AppliedMigration(reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
		}
		return applied;
	}

	private void CheckAppliedAgainstCatalog(Dictionary<int, AppliedMigration> applied)
	{
		var catalog = _migrations.ToDictionary(m => m.Version);
		int next = 1;
		foreach (AppliedMigration existing in applied.Values.OrderBy(a => a.Version))
		{
			if (!catalog.TryGetValue(existing.Version, out MySqlMigration expected))
				throw new MySqlMigrationException("migration_newer_unknown",
					"Database has migration " + existing.Version + " ('" + existing.Name + "') which this binary does not know.");
			if (existing.Version != next++)
				throw new MySqlMigrationException("migration_history_gap", "Missing migration history before version " + existing.Version + ".");
			if (!string.Equals(existing.Name, expected.Name, StringComparison.Ordinal)
				|| !string.Equals(existing.Checksum, expected.Checksum, StringComparison.OrdinalIgnoreCase))
				throw new MySqlMigrationException("migration_checksum_drift",
					"Applied migration " + existing.Version + " ('" + existing.Name + "') differs from this binary.");
		}
	}
}

internal sealed class MySqlSchemaValidator
{
	internal static readonly string[] RequiredB0Tables =
	{
		"s9_schema_migrations",
		"s9_writer_leases",
		"s9_sequences",
		"s9_receipts",
		"s9_outbox_messages",
		"s9_jobs",
		"s9_object_revisions"
	};

	internal static readonly string[] RequiredB1Tables =
	{
		"s9_accounts",
		"s9_cloud_identities",
		"s9_account_bans",
		"s9_account_roster",
		"s9_characters",
		"s9_character_names",
		"s9_former_character_names",
		"s9_roster_orders",
		"s9_roster_order_items"
	};

	internal static readonly string[] RequiredB2Tables =
	{
		"s9_character_growth",
		"s9_character_state",
		"s9_character_skills",
		"s9_character_quests",
		"s9_character_documents",
		"s9_account_documents"
	};

	internal static readonly string[] RequiredB3Tables =
	{
		"s9_account_wallets",
		"s9_character_wallets",
		"s9_character_containers",
		"s9_account_assets",
		"s9_character_items",
		"s9_account_items",
		"s9_account_materials",
		"s9_account_skins",
		"s9_premium_contracts",
		"s9_character_pets"
	};

	internal static readonly string[] RequiredB4Tables =
	{
		"s9_character_mails",
		"s9_mail_attachments"
	};

	internal static readonly string[] RequiredB5Tables =
	{
		"s9_guilds",
		"s9_guild_members",
		"s9_guild_applications",
		"s9_guild_cargo_state",
		"s9_character_friends",
		"s9_account_blocks",
		"s9_marriage_records",
		"s9_marriage_active_members"
	};

	internal static readonly string[] RequiredB6Tables =
	{
		"s9_character_fatigue",
		"s9_character_duel_records",
		"s9_account_tutorial_flags",
		"s9_adventure_groups",
		"s9_character_counters",
		"s9_character_reward_receipts"
	};

	internal static readonly string[] RequiredTables = RequiredB0Tables.Concat(RequiredB1Tables)
		.Concat(RequiredB2Tables).Concat(RequiredB3Tables).Concat(RequiredB4Tables)
		.Concat(RequiredB5Tables).Concat(RequiredB6Tables).ToArray();

	private readonly MySqlConnectionFactory _factory;
	private readonly IReadOnlyList<MySqlMigration> _migrations;
	private readonly string[] _requiredTables;

	public MySqlSchemaValidator(MySqlConnectionFactory factory, IEnumerable<MySqlMigration> migrations = null)
	{
		_factory = factory ?? throw new ArgumentNullException(nameof(factory));
		_migrations = MySqlMigrationCatalog.ValidateAndSort(migrations ?? MySqlMigrationCatalog.LoadDefault());
		_requiredTables = migrations == null ? RequiredTables : null;
	}

	public async Task ValidateAsync(CancellationToken cancellationToken = default)
	{
		await using MySqlConnection connection = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		await MySqlServerVersion.RequireAsync(connection, cancellationToken).ConfigureAwait(false);
		if (!await TableExistsAsync(connection, "s9_schema_migrations", cancellationToken).ConfigureAwait(false))
			throw new MySqlSchemaValidationException("schema_not_migrated", "The B0 schema history table does not exist.");
		Dictionary<int, MySqlMigrationRunner.AppliedMigration> applied =
			await MySqlMigrationRunner.ReadAppliedAsync(connection, cancellationToken).ConfigureAwait(false);
		var expected = _migrations.ToDictionary(m => m.Version);
		foreach (var existing in applied.Values)
		{
			if (!expected.TryGetValue(existing.Version, out MySqlMigration migration))
				throw new MySqlSchemaValidationException("migration_newer_unknown",
					"Database has migration " + existing.Version + " ('" + existing.Name + "') which this binary does not know.");
			if (!string.Equals(existing.Name, migration.Name, StringComparison.Ordinal)
				|| !string.Equals(existing.Checksum, migration.Checksum, StringComparison.OrdinalIgnoreCase))
				throw new MySqlSchemaValidationException("migration_checksum_drift",
					"Applied migration " + existing.Version + " ('" + existing.Name + "') differs from this binary.");
		}
		foreach (MySqlMigration migration in _migrations)
		{
			if (!applied.ContainsKey(migration.Version))
				throw new MySqlSchemaValidationException("migration_pending",
					"Migration " + migration.Version + " ('" + migration.Name + "') has not been applied.");
		}
		await MySqlSchemaContract.VerifyAsync(connection, _migrations, cancellationToken, _requiredTables);
	}

	private async Task<bool> TableExistsAsync(MySqlConnection connection, string table, CancellationToken cancellationToken)
	{
		using var command = new MySqlCommand(
			"SELECT COUNT(*) FROM `information_schema`.`TABLES` WHERE `TABLE_SCHEMA` = @schema AND `TABLE_NAME` = @table",
			connection);
		command.Parameters.AddWithValue("@schema", _factory.DatabaseName);
		command.Parameters.AddWithValue("@table", table);
		object count = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return Convert.ToInt64(count, CultureInfo.InvariantCulture) > 0;
	}
}
