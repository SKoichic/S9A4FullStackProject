using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal static class MySqlB0Commands
{
	private const string LogPrefix = "[mysql-b0] ";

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

	public static async Task<int> CompleteLegacyCommandAsync()
	{
		try
		{
			MySqlConnectionFactory factory = CreateFactoryFromEnvironment();
			await CompleteLegacyAndReportAsync(factory).ConfigureAwait(false);
			return 0;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine(LogPrefix + "legacy-complete FAIL " + ex.Message);
			return 1;
		}
	}

	internal static async Task CompleteLegacyAndReportAsync(MySqlConnectionFactory factory)
	{
		MySqlLegacyCompletionResult result = await MySqlLegacyBootstrap.CompleteAsync(factory).ConfigureAwait(false);
		Console.WriteLine(LogPrefix + "legacy examined=" + result.Examined
			+ " character-assets=" + result.CharacterAssetsCompleted + " progress=" + result.ProgressCompleted);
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
		string databaseName = "s9a4_b0_selftest_" + Guid.NewGuid().ToString("N").Substring(0, 12);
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
			var tests = new (string Name, Func<Task> Run)[]
			{
				("migrate-validate-idempotent", () => TestMigrationAsync(factory)),
				("writer-lease-fencing", () => TestLeaseAsync(factory)),
				("transaction-rollback", () => TestTransactionRollbackAsync(factory)),
				("commit-unknown-outcome", () => TestCommitUnknownOutcomeAsync(factory)),
				("object-revision-cas", () => TestRevisionCasAsync(factory)),
				("idempotent-receipts", () => TestIdempotencyAsync(factory)),
				("outbox-lifecycle", () => TestOutboxAsync(factory)),
				("jobs-lifecycle", () => TestJobsAsync(factory)),
				("schema-drift-and-missing-table", () => TestSchemaFailuresAsync(factory)),
				("legacy-upgrade-backfill-and-floor", () => TestLegacyUpgradeAsync(adminConnection))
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
			if (ex.InnerException != null)
				Console.Error.WriteLine(LogPrefix + "cause " + ex.InnerException.GetType().Name + ": " + ex.InnerException.Message);
		}
		finally
		{
			if (adminConnection != null && databaseName.StartsWith("s9a4_b0_selftest_", StringComparison.Ordinal))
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

	private static MySqlConnectionFactory CreateFactoryFromEnvironment()
	{
		string connectionString = Environment.GetEnvironmentVariable(MySqlConnectionFactory.ConnectionEnvironment);
		if (string.IsNullOrWhiteSpace(connectionString))
			throw new MySqlStorageException("Set " + MySqlConnectionFactory.ConnectionEnvironment
				+ " to an existing MySQL 8.4 database before using mysql-b0 commands.");
		return MySqlConnectionFactory.Create(connectionString);
	}

	private static async Task TestMigrationAsync(MySqlConnectionFactory factory)
	{
		var runner = new MySqlMigrationRunner(factory);
		IReadOnlyList<MySqlMigrationResult> first = await runner.MigrateAsync().ConfigureAwait(false);
		Assert(first.Count == 9 && first[0].Applied && first[0].Version == 1
			&& first[1].Applied && first[1].Version == 2
			&& first[2].Applied && first[2].Version == 3
			&& first[3].Applied && first[3].Version == 4
			&& first[4].Applied && first[4].Version == 5, "initial migrations apply in order");
		var validator = new MySqlSchemaValidator(factory);
		await validator.ValidateAsync().ConfigureAwait(false);
		IReadOnlyList<MySqlMigrationResult> second = await runner.MigrateAsync().ConfigureAwait(false);
		Assert(second.Count == 9 && !second[0].Applied && !second[1].Applied && !second[2].Applied
			&& !second[3].Applied && !second[4].Applied, "repeated migration is a no-op");
		await validator.ValidateAsync().ConfigureAwait(false);
		object historyCount = await ScalarAsync(factory,
			"SELECT COUNT(*) FROM `s9_schema_migrations` WHERE `version` BETWEEN 1 AND 9").ConfigureAwait(false);
		Assert(Convert.ToInt64(historyCount, CultureInfo.InvariantCulture) == 9, "nine migration history rows");
	}

	private static async Task TestLeaseAsync(MySqlConnectionFactory factory)
	{
		const string scope = "selftestlease";
		await using var first = await MySqlWriterLease.AcquireAsync(factory, scope, TimeSpan.FromSeconds(4))
			.ConfigureAwait(false);
		Assert(first.Fence.FencingToken == 1, "first lease token is 1");
		await ExpectAsync<MySqlLeaseHeldException>(() =>
			MySqlWriterLease.AcquireAsync(factory, scope, TimeSpan.FromSeconds(4))).ConfigureAwait(false);
		await first.ReleaseAsync().ConfigureAwait(false);

		await using var second = await MySqlWriterLease.AcquireAsync(factory, scope, TimeSpan.FromMilliseconds(250))
			.ConfigureAwait(false);
		Assert(second.Fence.FencingToken == 2, "released lease takes next token");
		await Task.Delay(450).ConfigureAwait(false);
		await using var third = await MySqlWriterLease.AcquireAsync(factory, scope, TimeSpan.FromSeconds(4))
			.ConfigureAwait(false);
		Assert(third.Fence.FencingToken == 3 && second.IsLost == false, "expired lease is taken over with next token");
		await ExpectAsync<MySqlStaleWriterLeaseException>(async () =>
		{
			await using var stale = await second.BeginUnitOfWorkAsync().ConfigureAwait(false);
		}).ConfigureAwait(false);
		await ExpectAsync<MySqlLeaseLostException>(() => second.RenewAsync()).ConfigureAwait(false);
		await using (var unitOfWork = await third.BeginUnitOfWorkAsync().ConfigureAwait(false))
		{
			await MySqlSequences.AllocateOneAsync(unitOfWork, scope, "lease-ok").ConfigureAwait(false);
			await unitOfWork.CommitAsync().ConfigureAwait(false);
		}
	}

	private static async Task TestTransactionRollbackAsync(MySqlConnectionFactory factory)
	{
		const string scope = "selftestlease";
		await using var lease = await MySqlWriterLease.AcquireAsync(factory, scope, TimeSpan.FromSeconds(4))
			.ConfigureAwait(false);
		await using (var unitOfWork = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false))
		{
			long value = await MySqlSequences.AllocateOneAsync(unitOfWork, scope, "tx-seq").ConfigureAwait(false);
			Assert(value == 1, "sequence starts at 1");
			await unitOfWork.RollbackAsync().ConfigureAwait(false);
		}
		await using (var unitOfWork = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false))
		{
			long value = await MySqlSequences.AllocateOneAsync(unitOfWork, scope, "tx-seq").ConfigureAwait(false);
			Assert(value == 1, "rolled back sequence value is not consumed");
			await unitOfWork.CommitAsync().ConfigureAwait(false);
		}
		await using (var unitOfWork = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false))
		{
			MySqlSequenceRange range = await MySqlSequences.AllocateRangeAsync(unitOfWork, scope, "tx-seq", 3)
				.ConfigureAwait(false);
			Assert(range.First == 2 && range.Last == 4 && range.Count == 3, "range follows committed value");
			await unitOfWork.CommitAsync().ConfigureAwait(false);
		}
		await using (var unitOfWork = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false))
		{
			long value = await MySqlSequences.AllocateOneAsync(unitOfWork, scope, "tx-seq").ConfigureAwait(false);
			Assert(value == 5, "range advanced sequence by its count");
			await unitOfWork.RollbackAsync().ConfigureAwait(false);
		}
		await using (var unitOfWork = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false))
		{
			MySqlSequenceRange range = await MySqlSequences.AllocateRangeAsync(unitOfWork, scope, "bounded-seq", 2, 2)
				.ConfigureAwait(false);
			Assert(range.First == 1 && range.Last == 2, "bounded sequence returns its last range");
			await unitOfWork.CommitAsync().ConfigureAwait(false);
		}
		await ExpectAsync<MySqlSequenceExhaustedException>(async () =>
		{
			await using var unitOfWork = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false);
			await MySqlSequences.AllocateOneAsync(unitOfWork, scope, "bounded-seq", 2).ConfigureAwait(false);
		}).ConfigureAwait(false);
	}

	private static async Task TestCommitUnknownOutcomeAsync(MySqlConnectionFactory factory)
	{
		const string scope = "selftestunknown";
		await using var lease = await MySqlWriterLease.AcquireAsync(factory, scope, TimeSpan.FromSeconds(4))
			.ConfigureAwait(false);
		await using var unitOfWork = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false);
		await MySqlSequences.AllocateOneAsync(unitOfWork, scope, "unknown-seq").ConfigureAwait(false);
		long connectionId = await unitOfWork.GetConnectionIdAsync().ConfigureAwait(false);
		await using (MySqlConnection killer = await factory.OpenAsync().ConfigureAwait(false))
		{
			using var kill = new MySqlCommand("KILL " + connectionId.ToString(CultureInfo.InvariantCulture), killer);
			await kill.ExecuteNonQueryAsync().ConfigureAwait(false);
		}
		await ExpectAsync<MySqlCommitException>(() => unitOfWork.CommitAsync(),
			ex => ex.Kind == MySqlCommitFailureKind.UnknownOutcome && ex.InnerException != null).ConfigureAwait(false);
		Assert(unitOfWork.State == MySqlUnitOfWorkState.UnknownOutcome,
			"a lost connection during COMMIT is classified as unknown outcome");
		object count = await ScalarAsync(factory,
			"SELECT COUNT(*) FROM `s9_sequences` WHERE `scope_key` = @scope AND `sequence_name` = @name",
			("@scope", scope), ("@name", "unknown-seq")).ConfigureAwait(false);
		Assert(Convert.ToInt64(count, CultureInfo.InvariantCulture) == 0,
			"the killed connection left no committed sequence row");
	}

	private static async Task TestRevisionCasAsync(MySqlConnectionFactory factory)
	{
		const string scope = "selftestcas";
		const string kind = "selftest.aggregate";
		const string key = "aggregate-1";
		await using var lease = await MySqlWriterLease.AcquireAsync(factory, scope, TimeSpan.FromSeconds(6))
			.ConfigureAwait(false);
		Assert(await MySqlObjectRevisions.GetAsync(factory, kind, key).ConfigureAwait(false) == 0,
			"an aggregate has revision 0 before creation");
		await using (var unitOfWork = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false))
		{
			Assert(await MySqlObjectRevisions.CompareAndSwapAsync(unitOfWork, kind, key, 0).ConfigureAwait(false),
				"revision 0 creates the aggregate once");
			Assert(!await MySqlObjectRevisions.CompareAndSwapAsync(unitOfWork, kind, key, 0).ConfigureAwait(false),
				"revision 0 cannot create the same aggregate twice");
			await unitOfWork.CommitAsync().ConfigureAwait(false);
		}
		Assert(await MySqlObjectRevisions.GetAsync(factory, kind, key).ConfigureAwait(false) == 1,
			"committed creation publishes revision 1");

		await using (var current = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false))
		{
			Assert(await MySqlObjectRevisions.CompareAndSwapAsync(current, kind, key, 1).ConfigureAwait(false),
				"current revision advances the aggregate");
			var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			Task<bool> stale = Task.Run(async () =>
			{
				await using var staleUnitOfWork = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false);
				started.TrySetResult(true);
				bool swapped = await MySqlObjectRevisions.CompareAndSwapAsync(
					staleUnitOfWork, kind, key, 1).ConfigureAwait(false);
				if (swapped)
					await staleUnitOfWork.CommitAsync().ConfigureAwait(false);
				return swapped;
			});
			await started.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
			await Task.Delay(200).ConfigureAwait(false);
			await current.CommitAsync().ConfigureAwait(false);
			Assert(!await stale.ConfigureAwait(false),
				"a concurrent writer with the old revision cannot overwrite the committed revision");
		}
		Assert(await MySqlObjectRevisions.GetAsync(factory, kind, key).ConfigureAwait(false) == 2,
			"stale compare-and-swap leaves revision 2 unchanged");
	}

	private static async Task TestIdempotencyAsync(MySqlConnectionFactory factory)
	{
		const string scope = "selftestidem";
		const string hashA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
		const string hashB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
		const string hashC = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
		await using var lease = await MySqlWriterLease.AcquireAsync(factory, scope, TimeSpan.FromSeconds(8))
			.ConfigureAwait(false);
		var executor = new MySqlIdempotentExecutor();
		int calls = 0;

		async Task<long> ExecuteIdemAsync(string operation, string hash, string sequence, int delayMs = 0)
		{
			return await executor.ExecuteAsync<long>(lease, scope, operation, hash,
				async unitOfWork =>
				{
					Interlocked.Increment(ref calls);
					long value = await MySqlSequences.AllocateOneAsync(unitOfWork, scope, sequence).ConfigureAwait(false);
					if (delayMs > 0)
						await Task.Delay(delayMs).ConfigureAwait(false);
					return (value, value.ToString(CultureInfo.InvariantCulture));
				},
				json => long.Parse(json, CultureInfo.InvariantCulture)).ConfigureAwait(false);
		}

		long first = await ExecuteIdemAsync("op-1", hashA, "idem-seq").ConfigureAwait(false);
		Assert(first == 1 && calls == 1, "first idempotent call runs work");
		long replay = await ExecuteIdemAsync("op-1", hashA, "idem-seq").ConfigureAwait(false);
		Assert(replay == 1 && calls == 1, "replay returns stored result without work");
		await ExpectAsync<MySqlIdempotencyConflictException>(() =>
			ExecuteIdemAsync("op-1", hashB, "idem-seq")).ConfigureAwait(false);
		Assert(calls == 1, "fingerprint conflict does not run work");

		await ExpectAsync<InvalidOperationException>(() =>
			executor.ExecuteAsync<long>(lease, scope, "op-fail", hashA,
				async unitOfWork =>
				{
					Interlocked.Increment(ref calls);
					long value = await MySqlSequences.AllocateOneAsync(unitOfWork, scope, "idem-fail-seq")
						.ConfigureAwait(false);
					if (value >= 1)
						throw new InvalidOperationException("injected idempotent failure");
					return (value, value.ToString(CultureInfo.InvariantCulture));
				},
				json => long.Parse(json, CultureInfo.InvariantCulture))).ConfigureAwait(false);
		long recovered = await ExecuteIdemAsync("op-fail", hashA, "idem-fail-seq").ConfigureAwait(false);
		Assert(recovered == 1, "failed work and sequence allocation roll back together");

		calls = 0;
		Task<long> concurrentA = ExecuteIdemAsync("op-concurrent", hashC, "idem-concurrent-seq", 150);
		Task<long> concurrentB = ExecuteIdemAsync("op-concurrent", hashC, "idem-concurrent-seq", 150);
		long[] results = await Task.WhenAll(concurrentA, concurrentB).ConfigureAwait(false);
		Assert(results[0] == 1 && results[1] == 1, "concurrent identical calls return the same result");
		object nextValue = await ScalarAsync(factory,
			"SELECT `next_value` FROM `s9_sequences` WHERE `scope_key` = @scope AND `sequence_name` = @name",
			("@scope", scope), ("@name", "idem-concurrent-seq")).ConfigureAwait(false);
		Assert(Convert.ToInt64(nextValue, CultureInfo.InvariantCulture) == 2,
			"concurrent identical calls consume one sequence value and one receipt");
	}

	private static async Task TestOutboxAsync(MySqlConnectionFactory factory)
	{
		const string scope = "selftestoutbox";
		await using var lease = await MySqlWriterLease.AcquireAsync(factory, scope, TimeSpan.FromSeconds(12))
			.ConfigureAwait(false);

		async Task<MySqlOutboxEnqueueResult> EnqueueAsync(string dedupe, string payload, int delaySeconds = 0)
		{
			await using var unitOfWork = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false);
			MySqlOutboxEnqueueResult result = await MySqlOutbox.EnqueueAsync(
				unitOfWork, scope, "selftest.outbox", payload, dedupe, delaySeconds).ConfigureAwait(false);
			await unitOfWork.CommitAsync().ConfigureAwait(false);
			return result;
		}

		MySqlOutboxEnqueueResult immediate = await EnqueueAsync("outbox-1", "{\"n\":1}").ConfigureAwait(false);
		Assert(immediate.Inserted, "first outbox enqueue inserts");
		MySqlOutboxEnqueueResult duplicate = await EnqueueAsync("outbox-1", "{\"n\":2}").ConfigureAwait(false);
		Assert(!duplicate.Inserted && duplicate.MessageId == immediate.MessageId,
			"outbox dedupe returns the original message");
		MySqlOutboxEnqueueResult delayed = await EnqueueAsync("outbox-delay", "{\"delayed\":true}", 1)
			.ConfigureAwait(false);
		Assert(delayed.Inserted, "delayed outbox enqueue inserts");
		object count = await ScalarAsync(factory,
			"SELECT COUNT(*) FROM `s9_outbox_messages` WHERE `origin_scope` = @scope",
			("@scope", scope)).ConfigureAwait(false);
		Assert(Convert.ToInt64(count, CultureInfo.InvariantCulture) == 2, "outbox dedupe keeps one row per key");

		IReadOnlyList<MySqlOutboxDelivery> claimed = await MySqlOutbox.ClaimAsync(
			factory, "outbox-a", 20, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
		Assert(claimed.Count == 1 && claimed[0].MessageId == immediate.MessageId && claimed[0].AttemptCount == 1,
			"outbox claims only the available message");
		MySqlOutboxDelivery firstDelivery = claimed[0];
		Assert(await MySqlOutbox.AckAsync(factory, firstDelivery).ConfigureAwait(false), "outbox ack succeeds");
		Assert(!await MySqlOutbox.AckAsync(factory, firstDelivery).ConfigureAwait(false), "outbox second ack is false");

		await Task.Delay(1150).ConfigureAwait(false);
		claimed = await MySqlOutbox.ClaimAsync(factory, "outbox-b", 20, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
		Assert(claimed.Count == 1 && claimed[0].MessageId == delayed.MessageId,
			"delayed outbox message becomes available");
		Assert(await MySqlOutbox.AckAsync(factory, claimed[0]).ConfigureAwait(false), "delayed outbox ack succeeds");

		MySqlOutboxEnqueueResult retry = await EnqueueAsync("outbox-retry", "{\"retry\":true}").ConfigureAwait(false);
		claimed = await MySqlOutbox.ClaimAsync(factory, "outbox-retry-a", 20, TimeSpan.FromSeconds(2))
			.ConfigureAwait(false);
		Assert(claimed.Count == 1 && claimed[0].MessageId == retry.MessageId, "retry message first claim");
		MySqlOutboxDelivery failed = claimed[0];
		Assert(await MySqlOutbox.FailAsync(factory, failed, "temporary outbox failure", 0).ConfigureAwait(false),
			"outbox failure releases lease");
		claimed = await MySqlOutbox.ClaimAsync(factory, "outbox-retry-b", 20, TimeSpan.FromSeconds(2))
			.ConfigureAwait(false);
		Assert(claimed.Count == 1 && claimed[0].MessageId == retry.MessageId && claimed[0].AttemptCount == 2
			&& claimed[0].LeaseToken > failed.LeaseToken, "outbox retry increments attempt and token");
		MySqlOutboxDelivery retried = claimed[0];
		Assert(!await MySqlOutbox.AckAsync(factory, failed).ConfigureAwait(false), "old outbox lease cannot ack");
		Assert(await MySqlOutbox.AckAsync(factory, retried).ConfigureAwait(false), "new outbox lease acks");

		MySqlOutboxEnqueueResult expiring = await EnqueueAsync("outbox-expiry", "{\"expiry\":true}").ConfigureAwait(false);
		claimed = await MySqlOutbox.ClaimAsync(factory, "outbox-exp-1", 20, TimeSpan.FromMilliseconds(250))
			.ConfigureAwait(false);
		Assert(claimed.Count == 1 && claimed[0].MessageId == expiring.MessageId, "expiring message first claim");
		MySqlOutboxDelivery expired = claimed[0];
		await Task.Delay(450).ConfigureAwait(false);
		claimed = await MySqlOutbox.ClaimAsync(factory, "outbox-exp-2", 20, TimeSpan.FromSeconds(2))
			.ConfigureAwait(false);
		Assert(claimed.Count == 1 && claimed[0].MessageId == expiring.MessageId && claimed[0].AttemptCount == 2
			&& claimed[0].LeaseToken > expired.LeaseToken, "outbox expired lease is reclaimed");
		Assert(!await MySqlOutbox.AckAsync(factory, expired).ConfigureAwait(false), "expired outbox lease cannot ack");
		Assert(await MySqlOutbox.AckAsync(factory, claimed[0]).ConfigureAwait(false), "reclaimed outbox lease acks");

		await using (var invalid = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false))
		{
			await ExpectMySqlErrorAsync(() =>
				MySqlOutbox.EnqueueAsync(invalid, scope, "selftest.outbox", "not-json", "outbox-invalid"),
				3819).ConfigureAwait(false);
			await invalid.RollbackAsync().ConfigureAwait(false);
		}
	}

	private static async Task TestJobsAsync(MySqlConnectionFactory factory)
	{
		const string scope = "selftestjobs";
		await using var lease = await MySqlWriterLease.AcquireAsync(factory, scope, TimeSpan.FromSeconds(12))
			.ConfigureAwait(false);

		async Task<MySqlJobEnqueueResult> EnqueueJobAsync(
			string dedupe, string payload, int delaySeconds = 0, int maxAttempts = 2)
		{
			await using var unitOfWork = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false);
			MySqlJobEnqueueResult result = await MySqlJobs.EnqueueAsync(
				unitOfWork, "selftest.job", payload, dedupe, delaySeconds, maxAttempts).ConfigureAwait(false);
			await unitOfWork.CommitAsync().ConfigureAwait(false);
			return result;
		}

		MySqlJobEnqueueResult job1 = await EnqueueJobAsync("job-1", "{\"job\":1}").ConfigureAwait(false);
		Assert(job1.Inserted, "first job enqueue inserts");
		MySqlJobEnqueueResult duplicate = await EnqueueJobAsync("job-1", "{\"job\":99}").ConfigureAwait(false);
		Assert(!duplicate.Inserted && duplicate.JobId == job1.JobId, "job dedupe returns original job");
		MySqlJobEnqueueResult delayed = await EnqueueJobAsync("job-delay", "{\"delayed\":true}", 60, 1)
			.ConfigureAwait(false);

		IReadOnlyList<MySqlJobDelivery> claimed = await MySqlJobs.ClaimAsync(
			factory, "job-w1", 20, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
		Assert(claimed.Count == 1 && claimed[0].JobId == job1.JobId && claimed[0].AttemptCount == 1,
			"jobs claim only the available job");
		MySqlJobDelivery first = claimed[0];
		Assert(await MySqlJobs.FailAsync(factory, first, "transient", 0).ConfigureAwait(false), "job fail requeues");
		Assert(await StringScalarAsync(factory,
			"SELECT `status` FROM `s9_jobs` WHERE `job_id` = @id", ("@id", job1.JobId)).ConfigureAwait(false)
			== "pending", "retryable job returns to pending");

		claimed = await MySqlJobs.ClaimAsync(factory, "job-w2", 20, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
		Assert(claimed.Count == 1 && claimed[0].JobId == job1.JobId && claimed[0].AttemptCount == 2
			&& claimed[0].LeaseToken > first.LeaseToken, "job retry increments attempt and token");
		MySqlJobDelivery second = claimed[0];
		Assert(!await MySqlJobs.CompleteAsync(factory, first, "{\"stale\":true}").ConfigureAwait(false),
			"old job lease cannot complete");
		Assert(await MySqlJobs.FailAsync(factory, second, "permanent", 0).ConfigureAwait(false),
			"job failure at max attempts is recorded");
		Assert(await StringScalarAsync(factory,
			"SELECT `status` FROM `s9_jobs` WHERE `job_id` = @id", ("@id", job1.JobId)).ConfigureAwait(false)
			== "failed", "exhausted job is failed");
		Assert(await StringScalarAsync(factory,
			"SELECT `last_error` FROM `s9_jobs` WHERE `job_id` = @id", ("@id", job1.JobId)).ConfigureAwait(false)
			== "permanent", "failed job stores its error");
		claimed = await MySqlJobs.ClaimAsync(factory, "job-w3", 20, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
		Assert(claimed.Count == 0, "failed and delayed jobs are not claimable");

		MySqlJobEnqueueResult job2 = await EnqueueJobAsync("job-2", "{\"job\":2}").ConfigureAwait(false);
		claimed = await MySqlJobs.ClaimAsync(factory, "job-w4", 20, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
		Assert(claimed.Count == 1 && claimed[0].JobId == job2.JobId, "second job claims");
		MySqlJobDelivery success = claimed[0];
		Assert(await MySqlJobs.CompleteAsync(factory, success, "{\"ok\":true}").ConfigureAwait(false),
			"job completion succeeds");
		Assert(!await MySqlJobs.CompleteAsync(factory, success, "{\"ok\":false}").ConfigureAwait(false),
			"completed job cannot complete twice");
		Assert(!await MySqlJobs.FailAsync(factory, success, "late").ConfigureAwait(false),
			"completed job cannot fail");
		Assert(await StringScalarAsync(factory,
			"SELECT `status` FROM `s9_jobs` WHERE `job_id` = @id", ("@id", job2.JobId)).ConfigureAwait(false)
			== "succeeded", "job is succeeded");
		Assert(await StringScalarAsync(factory,
			"SELECT `result_json` FROM `s9_jobs` WHERE `job_id` = @id", ("@id", job2.JobId)).ConfigureAwait(false)
			== "{\"ok\":true}", "succeeded job stores its result");

		MySqlJobEnqueueResult job3 = await EnqueueJobAsync("job-exp-2", "{\"job\":3}").ConfigureAwait(false);
		claimed = await MySqlJobs.ClaimAsync(factory, "job-exp-a", 20, TimeSpan.FromMilliseconds(250))
			.ConfigureAwait(false);
		Assert(claimed.Count == 1 && claimed[0].JobId == job3.JobId, "expiring job first claim");
		MySqlJobDelivery job3First = claimed[0];
		await Task.Delay(450).ConfigureAwait(false);
		claimed = await MySqlJobs.ClaimAsync(factory, "job-exp-b", 20, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
		Assert(claimed.Count == 1 && claimed[0].JobId == job3.JobId && claimed[0].AttemptCount == 2
			&& claimed[0].LeaseToken > job3First.LeaseToken, "expired job lease is reclaimed");
		Assert(!await MySqlJobs.CompleteAsync(factory, job3First, null).ConfigureAwait(false),
			"expired job lease cannot complete");
		Assert(await MySqlJobs.CompleteAsync(factory, claimed[0], null).ConfigureAwait(false),
			"reclaimed job lease completes");

		MySqlJobEnqueueResult job4 = await EnqueueJobAsync("job-exp-1", "{\"job\":4}", 0, 1).ConfigureAwait(false);
		claimed = await MySqlJobs.ClaimAsync(factory, "job-exp-c", 20, TimeSpan.FromMilliseconds(250))
			.ConfigureAwait(false);
		Assert(claimed.Count == 1 && claimed[0].JobId == job4.JobId, "single-attempt job first claim");
		MySqlJobDelivery job4First = claimed[0];
		await Task.Delay(450).ConfigureAwait(false);
		claimed = await MySqlJobs.ClaimAsync(factory, "job-exp-d", 20, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
		Assert(claimed.Count == 0, "exhausted expired job is not reclaimed");
		Assert(await StringScalarAsync(factory,
			"SELECT `status` FROM `s9_jobs` WHERE `job_id` = @id", ("@id", job4.JobId)).ConfigureAwait(false)
			== "failed", "exhausted expired job is failed");
		Assert(await StringScalarAsync(factory,
			"SELECT `last_error` FROM `s9_jobs` WHERE `job_id` = @id", ("@id", job4.JobId)).ConfigureAwait(false)
			== "lease_expired", "expired job stores a lease error");
		Assert(!await MySqlJobs.CompleteAsync(factory, job4First, null).ConfigureAwait(false),
			"failed job lease cannot complete");
		Assert(delayed.Inserted, "delayed job was inserted");
		Assert(await StringScalarAsync(factory,
			"SELECT `status` FROM `s9_jobs` WHERE `job_id` = @id", ("@id", delayed.JobId)).ConfigureAwait(false)
			== "pending", "delayed job remains pending");
	}

	private static async Task TestSchemaFailuresAsync(MySqlConnectionFactory factory)
	{
		MySqlMigration drift = MySqlMigrationCatalog.Create(1, "b0_foundation", "SELECT 1");
		await ExpectAsync<MySqlMigrationException>(() =>
			new MySqlMigrationRunner(factory, new[] { drift }).MigrateAsync(),
			ex => ex.Code == "migration_checksum_drift").ConfigureAwait(false);
		await ExpectAsync<MySqlSchemaValidationException>(() =>
			new MySqlSchemaValidator(factory, new[] { drift }).ValidateAsync(),
			ex => ex.Code == "migration_checksum_drift").ConfigureAwait(false);
		async Task DdlAsync(string sql)
		{
			await using MySqlConnection connection = await factory.OpenAsync().ConfigureAwait(false);
			await using var command = new MySqlCommand(sql, connection);
			await command.ExecuteNonQueryAsync().ConfigureAwait(false);
		}
		async Task ExpectDriftAsync(string sql, string code)
		{
			await DdlAsync(sql).ConfigureAwait(false);
			await ExpectAsync<MySqlSchemaValidationException>(
				() => new MySqlSchemaValidator(factory).ValidateAsync(), ex => ex.Code == code).ConfigureAwait(false);
		}
		await ExpectDriftAsync("ALTER TABLE `s9_characters` MODIFY `level` INT UNSIGNED NOT NULL DEFAULT 1",
			"column_drift").ConfigureAwait(false);
		await DdlAsync("ALTER TABLE `s9_characters` MODIFY `level` SMALLINT UNSIGNED NOT NULL DEFAULT 1")
			.ConfigureAwait(false);
		await ExpectDriftAsync("ALTER TABLE `s9_former_character_names` DROP INDEX `ix_s9_former_character_names_lookup`",
			"index_drift").ConfigureAwait(false);
		await DdlAsync("ALTER TABLE `s9_former_character_names` ADD INDEX `ix_s9_former_character_names_lookup` "
			+ "(`name_key`, `created_at_utc`)").ConfigureAwait(false);
		await ExpectDriftAsync("ALTER TABLE `s9_character_names` DROP FOREIGN KEY `fk_s9_character_names_character`",
			"foreign_key_drift").ConfigureAwait(false);
		await DdlAsync("ALTER TABLE `s9_character_names` ADD CONSTRAINT `fk_s9_character_names_character` "
			+ "FOREIGN KEY (`character_id`) REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE")
			.ConfigureAwait(false);
		await ExpectDriftAsync("ALTER TABLE `s9_characters` DROP CHECK `ck_s9_characters_level`",
			"check_missing").ConfigureAwait(false);
		await DdlAsync("ALTER TABLE `s9_characters` ADD CONSTRAINT `ck_s9_characters_level` CHECK (`level` >= 1)")
			.ConfigureAwait(false);
		await ExpectDriftAsync("ALTER TABLE `s9_characters` ADD COLUMN `wrong_extra` INT NULL",
			"unexpected_column").ConfigureAwait(false);
		await DdlAsync("ALTER TABLE `s9_characters` DROP COLUMN `wrong_extra`").ConfigureAwait(false);
		await new MySqlSchemaValidator(factory).ValidateAsync().ConfigureAwait(false);
		// A future table must not be certified just because CREATE TABLE IF NOT EXISTS
		// succeeded. Remove its ledger row, damage it, and verify the runner refuses it.
		await DdlAsync("DELETE FROM `s9_schema_migrations` WHERE `version` = 9").ConfigureAwait(false);
		await DdlAsync("ALTER TABLE `s9_character_reward_receipts` ADD COLUMN `wrong_extra` INT NULL")
			.ConfigureAwait(false);
		await ExpectAsync<MySqlSchemaValidationException>(
			() => new MySqlMigrationRunner(factory).MigrateAsync(), ex => ex.Code == "unexpected_column")
			.ConfigureAwait(false);
		Assert(Convert.ToInt64(await ScalarAsync(factory,
			"SELECT COUNT(*) FROM `s9_schema_migrations` WHERE `version` = 9").ConfigureAwait(false),
			CultureInfo.InvariantCulture) == 0, "failed schema verification must not record migration 9");
		await DdlAsync("ALTER TABLE `s9_character_reward_receipts` DROP COLUMN `wrong_extra`").ConfigureAwait(false);
		IReadOnlyList<MySqlMigrationResult> repaired = await new MySqlMigrationRunner(factory).MigrateAsync()
			.ConfigureAwait(false);
		Assert(repaired.Count == 9 && repaired[8].Applied && repaired[8].Version == 9,
			"correcting the pre-existing future table allows the pending migration to apply");
		await new MySqlSchemaValidator(factory).ValidateAsync().ConfigureAwait(false);
		await using (MySqlConnection connection = await factory.OpenAsync().ConfigureAwait(false))
		{
			await using var drop = new MySqlCommand("DROP TABLE `s9_jobs`", connection);
			await drop.ExecuteNonQueryAsync().ConfigureAwait(false);
		}
		await ExpectAsync<MySqlSchemaValidationException>(() =>
			new MySqlSchemaValidator(factory).ValidateAsync(),
			ex => ex.Code == "table_missing").ConfigureAwait(false);
		await DdlAsync("DELETE FROM `s9_schema_migrations` WHERE `version` = 4").ConfigureAwait(false);
		await ExpectAsync<MySqlMigrationException>(() => new MySqlMigrationRunner(factory).MigrateAsync(),
			ex => ex.Code == "migration_history_gap").ConfigureAwait(false);
		await ExpectAsync<MySqlSchemaValidationException>(() => new MySqlSchemaValidator(factory).ValidateAsync(),
			ex => ex.Code == "migration_pending").ConfigureAwait(false);
	}

	private static async Task TestLegacyUpgradeAsync(string adminConnection)
	{
		string databaseName = "s9a4_upgrade_selftest_" + Guid.NewGuid().ToString("N").Substring(0, 12);
		IReadOnlyList<MySqlMigration> all = MySqlMigrationCatalog.LoadDefault();
		try
		{
			await using (var connection = new MySqlConnection(adminConnection))
			{
				await connection.OpenAsync().ConfigureAwait(false);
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
			await new MySqlMigrationRunner(factory, all.Take(3)).MigrateAsync().ConfigureAwait(false);
			await new MySqlSchemaValidator(factory, all.Take(3)).ValidateAsync().ConfigureAwait(false);
			await using MySqlWriterLease lease = await MySqlWriterLease.AcquireAsync(
				factory, "b0.legacy.upgrade", TimeSpan.FromSeconds(60)).ConfigureAwait(false);
			await RunLegacyUowAsync(lease, async uow =>
			{
				await MySqlIdentityRepository.CreateLocalAccountAsync(uow, "legacy-first", "password-123", 2)
					.ConfigureAwait(false);
				await MySqlIdentityRepository.CreateLocalAccountAsync(uow, "legacy-mid", "password-123", 2)
					.ConfigureAwait(false);
			}).ConfigureAwait(false);
			MySqlCharacter first = await RunLegacyUowAsync(lease, uow =>
				MySqlRosterRepository.CreateCharacterAsync(uow, "legacy-first", "LegacyFirst", 1, 0))
				.ConfigureAwait(false);
			await new MySqlMigrationRunner(factory, all.Take(6)).MigrateAsync().ConfigureAwait(false);
			await new MySqlSchemaValidator(factory, all.Take(6)).ValidateAsync().ConfigureAwait(false);
			MySqlCharacter middle = await RunLegacyUowAsync(lease, async uow =>
			{
				MySqlCharacter created = await MySqlRosterRepository.CreateCharacterAsync(
					uow, "legacy-mid", "LegacyMid", 1, 0).ConfigureAwait(false);
				await MySqlB2Repository.InitializeCharacterAsync(uow, created).ConfigureAwait(false);
				await MySqlB3Repository.InitializeCharacterAssetsAsync(uow, created).ConfigureAwait(false);
				return created;
			}).ConfigureAwait(false);
			await new MySqlMigrationRunner(factory).MigrateAsync().ConfigureAwait(false);
			await new MySqlSchemaValidator(factory).ValidateAsync().ConfigureAwait(false);
			MySqlCharacter modern = await RunLegacyUowAsync(lease, async uow =>
			{
				MySqlCharacter created = await MySqlRosterRepository.CreateCharacterAsync(
					uow, "legacy-first", "Modern", 1, 1).ConfigureAwait(false);
				await MySqlB2Repository.InitializeCharacterAsync(uow, created).ConfigureAwait(false);
				await MySqlB3Repository.InitializeCharacterAssetsAsync(uow, created).ConfigureAwait(false);
				await MySqlB6Repository.InitializeCharacterProgressAsync(uow, created).ConfigureAwait(false);
				return created;
			}).ConfigureAwait(false);
			MySqlAccountWallet spent = await RunLegacyUowAsync(lease, uow =>
				MySqlB3Repository.AdjustAccountWalletAsync(
					uow, "legacy-first", MySqlB3Repository.CurrencyCera, -900_000, 1)).ConfigureAwait(false);
			Assert(spent.Balance == 100_000 && spent.Revision == 2, "legacy fixture spent the account cera allowance");
			MySqlCharacterB2Snapshot modernBefore = await MySqlB2Repository.LoadCharacterStateAsync(
				factory, "legacy-first", modern.CharacterId).ConfigureAwait(false);
			MySqlCharacterAssetSnapshot modernAssetsBefore = await MySqlB3Repository.LoadCharacterAssetsAsync(
				factory, "legacy-first", modern.CharacterId).ConfigureAwait(false);
			MySqlCharacterFatigue modernFatigueBefore = await MySqlB6Repository.LoadFatigueAsync(
				factory, "legacy-first", modern.CharacterId).ConfigureAwait(false);
			MySqlCharacterDuelRecord modernDuelBefore = await MySqlB6Repository.LoadDuelRecordAsync(
				factory, "legacy-first", modern.CharacterId).ConfigureAwait(false);
			DateTime completionNow = DateTime.UtcNow;
			MySqlLegacyCompletionResult completed = await MySqlLegacyBootstrap.CompleteAsync(
				factory, completionNow).ConfigureAwait(false);
			Assert(completed.Examined == 3 && completed.CharacterAssetsCompleted == 1
				&& completed.ProgressCompleted == 2, "only certified pre-migration batches are completed");
			MySqlCharacterB2Snapshot firstState = await MySqlB2Repository.LoadCharacterStateAsync(
				factory, "legacy-first", first.CharacterId).ConfigureAwait(false);
			MySqlCharacterAssetSnapshot firstAssets = await MySqlB3Repository.LoadCharacterAssetsAsync(
				factory, "legacy-first", first.CharacterId).ConfigureAwait(false);
			MySqlCharacterFatigue firstFatigue = await MySqlB6Repository.LoadFatigueAsync(
				factory, "legacy-first", first.CharacterId).ConfigureAwait(false);
			MySqlCharacterDuelRecord firstDuel = await MySqlB6Repository.LoadDuelRecordAsync(
				factory, "legacy-first", first.CharacterId).ConfigureAwait(false);
			string gameDay = FatigueRules.FatigueDay(new DateTimeOffset(
				DateTime.SpecifyKind(completionNow, DateTimeKind.Utc)));
			Assert(firstState.Skills.Count == SkillBranches.Initial(0, 1, 1).Length
				&& firstState.State.TownId == 38 && firstState.State.AreaId == 0
				&& firstState.Growth.Exp == CharStore.TotalExpForLevel(1), "legacy B1 character gains its B2 baseline");
			Assert(firstAssets.Items.Count == CharStore.NewCharacterEquipment(1, 0).Count()
				&& firstAssets.Wallets["gold"].Balance == 0, "legacy B1 character gains its B3 baseline");
			Assert(firstFatigue.Fatigue == 156 && firstFatigue.DayKey == gameDay && firstDuel.Grade == 20
				&& firstDuel.WinPoint == 5000 && firstDuel.Wins == 100 && firstDuel.Losses == 0,
				"legacy B1 character gains both B6 progress rows");
			MySqlAccountAssetSnapshot account = await MySqlB3Repository.LoadAccountAssetsAsync(
				factory, "legacy-first").ConfigureAwait(false);
			Assert(account.Wallets["cera"].Balance == 100_000 && account.Wallets["cera"].Revision == 2
				&& account.Assets.CargoCapacity == MySqlB3Repository.CreationAccountCargoCapacity
				&& account.Assets.Revision == 1,
				"legacy completion keeps the staged account cargo default and never raises the revision");
			MySqlCharacterAssetSnapshot middleAssets = await MySqlB3Repository.LoadCharacterAssetsAsync(
				factory, "legacy-mid", middle.CharacterId).ConfigureAwait(false);
			MySqlCharacterFatigue middleFatigue = await MySqlB6Repository.LoadFatigueAsync(
				factory, "legacy-mid", middle.CharacterId).ConfigureAwait(false);
			Assert(middleAssets.Items.Count == CharStore.NewCharacterEquipment(1, 0).Count()
				&& middleAssets.Containers.Revision == 1 && middleFatigue.Fatigue == 156
				&& middleFatigue.DayKey == gameDay, "legacy B2/B3 character completes only B6");
			MySqlCharacterB2Snapshot modernAfter = await MySqlB2Repository.LoadCharacterStateAsync(
				factory, "legacy-first", modern.CharacterId).ConfigureAwait(false);
			MySqlCharacterAssetSnapshot modernAssetsAfter = await MySqlB3Repository.LoadCharacterAssetsAsync(
				factory, "legacy-first", modern.CharacterId).ConfigureAwait(false);
			MySqlCharacterFatigue modernFatigueAfter = await MySqlB6Repository.LoadFatigueAsync(
				factory, "legacy-first", modern.CharacterId).ConfigureAwait(false);
			MySqlCharacterDuelRecord modernDuelAfter = await MySqlB6Repository.LoadDuelRecordAsync(
				factory, "legacy-first", modern.CharacterId).ConfigureAwait(false);
			Assert(modernAfter.Growth == modernBefore.Growth && modernAfter.State == modernBefore.State
				&& modernAssetsAfter.Containers == modernAssetsBefore.Containers
				&& modernAssetsAfter.Wallets["gold"] == modernAssetsBefore.Wallets["gold"]
				&& modernFatigueAfter == modernFatigueBefore && modernDuelAfter == modernDuelBefore,
				"modern characters and their revisions remain untouched");
			MySqlLegacyCompletionResult replay = await MySqlLegacyBootstrap.CompleteAsync(
				factory, completionNow).ConfigureAwait(false);
			Assert(replay.Examined == 3 && replay.CharacterAssetsCompleted == 0 && replay.ProgressCompleted == 0,
				"legacy completion is idempotent");
			MySqlCharacter hole = await RunLegacyUowAsync(lease, uow =>
				MySqlRosterRepository.CreateCharacterAsync(uow, "legacy-mid", "NewGap", 1, 1))
				.ConfigureAwait(false);
			await ExpectAsync<MySqlDomainException>(() => MySqlLegacyBootstrap.CompleteAsync(factory, completionNow),
				ex => ex.Code == "legacy_initialization_not_eligible").ConfigureAwait(false);
			await ExpectAsync<MySqlDomainException>(() => MySqlB2Repository.LoadCharacterStateAsync(
				factory, "legacy-mid", hole.CharacterId), ex => ex.Code == "character_state_incomplete")
				.ConfigureAwait(false);
		}
		finally
		{
			if (databaseName.StartsWith("s9a4_upgrade_selftest_", StringComparison.Ordinal))
			{
				await using var connection = new MySqlConnection(adminConnection);
				await connection.OpenAsync().ConfigureAwait(false);
				await using var drop = new MySqlCommand(
					"DROP DATABASE IF EXISTS `" + databaseName + "`", connection);
				await drop.ExecuteNonQueryAsync().ConfigureAwait(false);
			}
		}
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

	private static async Task RunLegacyUowAsync(
		MySqlWriterLease lease, Func<MySqlUnitOfWork, Task> operation)
	{
		await using MySqlUnitOfWork uow = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false);
		await operation(uow).ConfigureAwait(false);
		await uow.CommitAsync().ConfigureAwait(false);
	}

	private static async Task<T> RunLegacyUowAsync<T>(
		MySqlWriterLease lease, Func<MySqlUnitOfWork, Task<T>> operation)
	{
		await using MySqlUnitOfWork uow = await lease.BeginUnitOfWorkAsync().ConfigureAwait(false);
		T result = await operation(uow).ConfigureAwait(false);
		await uow.CommitAsync().ConfigureAwait(false);
		return result;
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

	private static async Task ExpectMySqlErrorAsync(Func<Task> action, int number)
	{
		try
		{
			await action().ConfigureAwait(false);
		}
		catch (MySqlException ex) when (ex.Number == number)
		{
			return;
		}
		throw new InvalidOperationException("Expected MySqlException " + number + " was not observed.");
	}
}
