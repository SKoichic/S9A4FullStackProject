using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

/// <summary>
/// Fresh-instance B0 gate. It uses only the dedicated admin test connection, creates a random
/// empty schema, migrates it, validates T0/G0 plus a small infrastructure transaction, and drops
/// the schema. It never reads a legacy save and never connects to the production database.
/// </summary>
internal static class MySqlB0DryRun
{
	private const string LogPrefix = "[mysql-b0-dryrun] ";
	private const string DatabasePrefix = "s9a4_b0_dryrun_";

	public static async Task<int> RunAsync(string[] args)
	{
		string reportPath = null;
		for (int index = 0; index < args.Length; index++)
		{
			if (args[index] == "--report" && index + 1 < args.Length)
				reportPath = Path.GetFullPath(args[index + 1]);
		}
		var steps = new List<(string Name, bool Passed)>();
		var report = new JsonObject
		{
			["schemaVersion"] = 1,
			["mode"] = "fresh-empty-schema",
			["legacyImport"] = false,
			["productionConnectionUsed"] = false,
			["steps"] = new JsonArray()
		};
		string adminConnection = null;
		string databaseName = DatabasePrefix + Guid.NewGuid().ToString("N").Substring(0, 12);
		int exitCode = 1;
		try
		{
			string testConnectionString = Environment.GetEnvironmentVariable(MySqlConnectionFactory.TestConnectionEnvironment);
			if (string.IsNullOrWhiteSpace(testConnectionString))
				throw new MySqlStorageException("Set " + MySqlConnectionFactory.TestConnectionEnvironment
					+ " to a dedicated MySQL admin connection for the fresh-schema dry-run.");
			var adminBuilder = MySqlConnectionFactory.CreateAdminBuilder(testConnectionString);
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
			steps.Add(("empty-database-created", true));
			report["steps"]!.AsArray().Add(Step("empty-database-created", true));

			var targetBuilder = new MySqlConnectionStringBuilder(adminConnection)
			{
				Database = databaseName,
				Pooling = false
			};
			MySqlConnectionFactory factory = MySqlConnectionFactory.Create(targetBuilder.ConnectionString);
			long tablesBefore = await CountTablesAsync(factory).ConfigureAwait(false);
			if (tablesBefore != 0)
				throw new InvalidOperationException("Fresh-schema dry-run target was not empty.");
			steps.Add(("fresh-schema-empty", true));
			report["steps"]!.AsArray().Add(Step("fresh-schema-empty", true));

			IReadOnlyList<MySqlMigrationResult> migrations = await new MySqlMigrationRunner(factory).MigrateAsync()
				.ConfigureAwait(false);
			await new MySqlSchemaValidator(factory).ValidateAsync().ConfigureAwait(false);
			IReadOnlyList<MySqlMigrationResult> replay = await new MySqlMigrationRunner(factory).MigrateAsync()
				.ConfigureAwait(false);
			if (migrations.Count == 0 || migrations.Any(item => !item.Applied) || replay.Any(item => item.Applied))
				throw new InvalidOperationException("Fresh migration/replay semantics are invalid.");
			steps.Add(("migrate-validate-replay", true));
			report["steps"]!.AsArray().Add(Step("migrate-validate-replay", true));
			report["migrationVersions"] = new JsonArray(migrations.Select(item => (JsonNode)item.Version).ToArray());

			(int typed, int dynamicKeys, int gateEntries) = MySqlT0Catalog.ValidateEmbedded();
			if (typed < 100 || dynamicKeys < 100 || gateEntries == 0)
				throw new InvalidOperationException("T0/G0 catalog is unexpectedly incomplete.");
			report["catalog"] = new JsonObject
			{
				["typedLeafCount"] = typed,
				["dynamicKeyCount"] = dynamicKeys,
				["g0EntryCount"] = gateEntries,
				["checkedInAndEmbedded"] = true
			};
			steps.Add(("t0-g0-embedded-gate", true));
			report["steps"]!.AsArray().Add(Step("t0-g0-embedded-gate", true));

			await TestInfrastructureTransactionAsync(factory, databaseName).ConfigureAwait(false);
			steps.Add(("infrastructure-transaction-smoke", true));
			report["steps"]!.AsArray().Add(Step("infrastructure-transaction-smoke", true));
			steps.Add(("no-legacy-import", true));
			report["steps"]!.AsArray().Add(Step("no-legacy-import", true));
			report["passed"] = true;
			exitCode = 0;
			Console.WriteLine(LogPrefix + "PASS fresh database, migrations, T0=" + typed
				+ " dynamicKeys=" + dynamicKeys + " G0=" + gateEntries + ", transaction smoke; legacyImport=false");
		}
		catch (Exception ex)
		{
			report["passed"] = false;
			report["errorType"] = ex.GetType().Name;
			report["error"] = ex.Message;
			Console.Error.WriteLine(LogPrefix + "FAIL " + ex.GetType().Name + ": " + ex.Message);
		}
		finally
		{
			if (adminConnection != null && databaseName.StartsWith(DatabasePrefix, StringComparison.Ordinal))
			{
				try
				{
					await using var connection = new MySqlConnection(adminConnection);
					await connection.OpenAsync().ConfigureAwait(false);
					await using var drop = new MySqlCommand("DROP DATABASE IF EXISTS `" + databaseName + "`", connection);
					await drop.ExecuteNonQueryAsync().ConfigureAwait(false);
					steps.Add(("temporary-schema-removed", true));
					report["steps"]!.AsArray().Add(Step("temporary-schema-removed", true));
				}
				catch (Exception cleanupError)
				{
					Console.Error.WriteLine(LogPrefix + "cleanup FAIL " + cleanupError.GetType().Name + ": " + cleanupError.Message);
					report["cleanupError"] = cleanupError.Message;
					exitCode = 1;
				}
			}
		}
		if (!string.IsNullOrWhiteSpace(reportPath))
		{
			Directory.CreateDirectory(Path.GetDirectoryName(reportPath) ?? ".");
			await File.WriteAllTextAsync(reportPath,
				report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine,
				new UTF8Encoding(false)).ConfigureAwait(false);
			Console.WriteLine(LogPrefix + "report written");
		}
		return exitCode;
	}

	private static async Task TestInfrastructureTransactionAsync(MySqlConnectionFactory factory, string scope)
	{
		await using MySqlWriterLease lease = await MySqlWriterLease.AcquireAsync(factory, scope, TimeSpan.FromSeconds(15))
			.ConfigureAwait(false);
		string operationKey = "dryrun-operation";
		string requestHash = new string('a', 64);
		await using (MySqlUnitOfWork unit = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false))
		{
			long value = await MySqlSequences.AllocateOneAsync(unit, scope, "dryrun-sequence").ConfigureAwait(false);
			if (value != 1)
				throw new InvalidOperationException("Fresh dry-run sequence did not start at 1.");
			if (!await MySqlObjectRevisions.CompareAndSwapAsync(unit, "dryrun-object", scope, 0).ConfigureAwait(false))
				throw new InvalidOperationException("Fresh dry-run CAS insert failed.");
			await MySqlReceiptStore.InsertAsync(unit, scope, operationKey, requestHash, "{\"dryRun\":true}").ConfigureAwait(false);
			MySqlOutboxEnqueueResult enqueued = await MySqlOutbox.EnqueueAsync(
				unit, scope, "b0.dryrun", "{\"dryRun\":true}", "dryrun-dedupe").ConfigureAwait(false);
			if (!enqueued.Inserted)
				throw new InvalidOperationException("Fresh dry-run outbox insert was not new.");
			await unit.CommitAsync().ConfigureAwait(false);
		}
		if (await MySqlObjectRevisions.GetAsync(factory, "dryrun-object", scope).ConfigureAwait(false) != 1)
			throw new InvalidOperationException("Dry-run revision was not visible after commit.");
		await using (MySqlUnitOfWork check = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false))
		{
			MySqlStoredReceipt receipt = await MySqlReceiptStore.FindAsync(check, scope, operationKey).ConfigureAwait(false);
			if (receipt == null || receipt.RequestHash != requestHash)
				throw new InvalidOperationException("Dry-run receipt was not visible after commit.");
		}
		IReadOnlyList<MySqlOutboxDelivery> deliveries = await MySqlOutbox.ClaimAsync(
			factory, "dryrunworker", 10, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
		if (deliveries.Count != 1 || deliveries[0].Topic != "b0.dryrun")
			throw new InvalidOperationException("Dry-run outbox claim returned an unexpected batch.");
		if (!await MySqlOutbox.AckAsync(factory, deliveries[0]).ConfigureAwait(false))
			throw new InvalidOperationException("Dry-run outbox ack failed.");
	}

	private static async Task<long> CountTablesAsync(MySqlConnectionFactory factory)
	{
		await using MySqlConnection connection = await factory.OpenAsync().ConfigureAwait(false);
		await using var command = new MySqlCommand(
			"SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = @schema AND table_type = 'BASE TABLE'",
			connection);
		command.Parameters.AddWithValue("@schema", factory.DatabaseName);
		object value = await command.ExecuteScalarAsync().ConfigureAwait(false);
		return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
	}

	private static JsonObject Step(string name, bool passed) =>
		new JsonObject { ["name"] = name, ["passed"] = passed };
}
