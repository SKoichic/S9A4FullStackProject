using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlJobEnqueueResult(string JobId, bool Inserted);

internal sealed record MySqlJobDelivery(
	string JobId,
	string JobType,
	string PayloadJson,
	string LeaseOwner,
	ulong LeaseToken,
	int AttemptCount,
	int MaxAttempts);

internal static class MySqlJobs
{
	public static async Task<MySqlJobEnqueueResult> EnqueueAsync(
		MySqlUnitOfWork unitOfWork, string jobType, string payloadJson,
		string dedupeKey = null, int delaySeconds = 0, int maxAttempts = 3,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		jobType = MySqlStorageValidation.Utf8Key(jobType, nameof(jobType), 128);
		dedupeKey = MySqlStorageValidation.OptionalUtf8Key(dedupeKey, nameof(dedupeKey), 191);
		if (payloadJson == null)
			throw new ArgumentNullException(nameof(payloadJson));
		long delayMicroseconds = MySqlStorageValidation.SecondsAsMicroseconds(delaySeconds, nameof(delaySeconds));
		if (maxAttempts < 1 || maxAttempts > 1000)
			throw new ArgumentOutOfRangeException(nameof(maxAttempts), "maxAttempts must be 1-1000.");
		string jobId = Guid.NewGuid().ToString("N");
		int affected = await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_jobs` (`job_id`, `job_type`, `dedupe_key`, `payload_json`, `status`, "
			+ "`created_at_utc`, `updated_at_utc`, `available_at_utc`, `max_attempts`) "
			+ "VALUES (@id, @type, @dedupe, @payload, 'pending', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), "
			+ "TIMESTAMPADD(MICROSECOND, @delay, UTC_TIMESTAMP(6)), @maxAttempts) "
			+ "ON DUPLICATE KEY UPDATE `job_id` = `job_id`", parameters =>
			{
				parameters.AddWithValue("@id", jobId);
				parameters.AddWithValue("@type", jobType);
				parameters.AddWithValue("@dedupe", (object)dedupeKey ?? DBNull.Value);
				parameters.AddWithValue("@payload", payloadJson);
				parameters.AddWithValue("@delay", delayMicroseconds);
				parameters.AddWithValue("@maxAttempts", maxAttempts);
			}, cancellationToken).ConfigureAwait(false);
		if (affected > 0)
			return new MySqlJobEnqueueResult(jobId, true);

		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `job_id` FROM `s9_jobs` "
			+ "WHERE `job_id` = @id OR (`job_type` = @type AND `dedupe_key` = @dedupe) LIMIT 1");
		command.Parameters.AddWithValue("@id", jobId);
		command.Parameters.AddWithValue("@type", jobType);
		command.Parameters.AddWithValue("@dedupe", (object)dedupeKey ?? DBNull.Value);
		object existingId = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		if (existingId == null || existingId == DBNull.Value)
			throw new MySqlStorageException("Job deduplication did not return an existing job.");
		return new MySqlJobEnqueueResult(Convert.ToString(existingId, CultureInfo.InvariantCulture), false);
	}

	public static async Task<IReadOnlyList<MySqlJobDelivery>> ClaimAsync(
		MySqlConnectionFactory factory, string leaseOwner, int batchSize, TimeSpan leaseTtl,
		CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		leaseOwner = MySqlStorageValidation.AsciiToken(leaseOwner, nameof(leaseOwner), 32);
		if (batchSize < 1 || batchSize > 100)
			throw new ArgumentOutOfRangeException(nameof(batchSize), "batchSize must be 1-100.");
		long ttlMicroseconds = MySqlStorageValidation.Microseconds(leaseTtl, nameof(leaseTtl));
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
		try
		{
			using (var expire = new MySqlCommand(
				"UPDATE `s9_jobs` SET `status` = 'failed', `last_error` = COALESCE(`last_error`, 'lease_expired'), "
				+ "`lease_owner` = NULL, `lease_until_utc` = NULL, `updated_at_utc` = UTC_TIMESTAMP(6) "
				+ "WHERE `status` = 'running' AND `lease_until_utc` IS NOT NULL "
				+ "AND `lease_until_utc` <= UTC_TIMESTAMP(6) AND `attempt_count` >= `max_attempts`",
				connection, transaction))
			{
				await expire.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
			}

			var candidates = new List<(string JobId, string JobType, string PayloadJson,
				int AttemptCount, int MaxAttempts, ulong LeaseToken)>();
			using (var select = new MySqlCommand(
				"SELECT `job_id`, `job_type`, `payload_json`, `attempt_count`, `max_attempts`, `lease_token` "
				+ "FROM `s9_jobs` WHERE `status` IN ('pending', 'running') "
				+ "AND `available_at_utc` <= UTC_TIMESTAMP(6) AND `attempt_count` < `max_attempts` "
				+ "AND (`status` = 'pending' OR `lease_until_utc` IS NULL OR `lease_until_utc` <= UTC_TIMESTAMP(6)) "
				+ "ORDER BY `available_at_utc`, `created_at_utc`, `job_id` LIMIT " + batchSize
				+ " FOR UPDATE SKIP LOCKED", connection, transaction))
			{
				using MySqlDataReader reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
				while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				{
					candidates.Add((
						reader.GetString(0),
						reader.GetString(1),
						reader.GetString(2),
						Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
						Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
						Convert.ToUInt64(reader.GetValue(5), CultureInfo.InvariantCulture)));
				}
			}
			var deliveries = new List<MySqlJobDelivery>(candidates.Count);
			foreach (var candidate in candidates)
			{
				ulong token = candidate.LeaseToken + 1;
				int attempt = candidate.AttemptCount + 1;
				using var update = new MySqlCommand(
					"UPDATE `s9_jobs` SET `status` = 'running', `lease_owner` = @owner, `lease_token` = @token, "
					+ "`lease_until_utc` = TIMESTAMPADD(MICROSECOND, @ttl, UTC_TIMESTAMP(6)), "
					+ "`attempt_count` = @attempt, `updated_at_utc` = UTC_TIMESTAMP(6) "
					+ "WHERE `job_id` = @id AND `status` IN ('pending', 'running') AND `lease_token` = @oldToken",
					connection, transaction);
				update.Parameters.AddWithValue("@owner", leaseOwner);
				update.Parameters.AddWithValue("@token", token);
				update.Parameters.AddWithValue("@ttl", ttlMicroseconds);
				update.Parameters.AddWithValue("@attempt", attempt);
				update.Parameters.AddWithValue("@id", candidate.JobId);
				update.Parameters.AddWithValue("@oldToken", candidate.LeaseToken);
				int affected = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
				if (affected != 1)
					throw new MySqlStorageException("Job claim update affected " + affected + " rows.");
				deliveries.Add(new MySqlJobDelivery(
					candidate.JobId, candidate.JobType, candidate.PayloadJson,
					leaseOwner, token, attempt, candidate.MaxAttempts));
			}
			await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
			return deliveries;
		}
		catch
		{
			try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
			throw;
		}
	}

	public static async Task<bool> CompleteAsync(
		MySqlConnectionFactory factory, MySqlJobDelivery delivery, string resultJson = null,
		CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		if (delivery == null)
			throw new ArgumentNullException(nameof(delivery));
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using var command = new MySqlCommand(
			"UPDATE `s9_jobs` SET `status` = 'succeeded', `result_json` = @result, `last_error` = NULL, "
			+ "`lease_owner` = NULL, `lease_until_utc` = NULL, `updated_at_utc` = UTC_TIMESTAMP(6) "
			+ "WHERE `job_id` = @id AND `status` = 'running' "
			+ "AND `lease_owner` = @owner AND `lease_token` = @token", connection);
		command.Parameters.AddWithValue("@result", (object)resultJson ?? DBNull.Value);
		command.Parameters.AddWithValue("@id", delivery.JobId);
		command.Parameters.AddWithValue("@owner", delivery.LeaseOwner);
		command.Parameters.AddWithValue("@token", delivery.LeaseToken);
		return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
	}

	public static async Task<bool> FailAsync(
		MySqlConnectionFactory factory, MySqlJobDelivery delivery, string error,
		int retryDelaySeconds = 0, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		if (delivery == null)
			throw new ArgumentNullException(nameof(delivery));
		long delayMicroseconds = MySqlStorageValidation.SecondsAsMicroseconds(retryDelaySeconds, nameof(retryDelaySeconds));
		string safeError = MySqlStorageValidation.Truncate(error, 512);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using var command = new MySqlCommand(
			"UPDATE `s9_jobs` SET `last_error` = @error, `result_json` = NULL, "
			+ "`status` = IF(`attempt_count` >= `max_attempts`, 'failed', 'pending'), "
			+ "`available_at_utc` = IF(`attempt_count` >= `max_attempts`, `available_at_utc`, "
			+ "TIMESTAMPADD(MICROSECOND, @delay, UTC_TIMESTAMP(6))), "
			+ "`lease_owner` = NULL, `lease_until_utc` = NULL, `updated_at_utc` = UTC_TIMESTAMP(6) "
			+ "WHERE `job_id` = @id AND `status` = 'running' "
			+ "AND `lease_owner` = @owner AND `lease_token` = @token", connection);
		command.Parameters.AddWithValue("@error", safeError);
		command.Parameters.AddWithValue("@delay", delayMicroseconds);
		command.Parameters.AddWithValue("@id", delivery.JobId);
		command.Parameters.AddWithValue("@owner", delivery.LeaseOwner);
		command.Parameters.AddWithValue("@token", delivery.LeaseToken);
		return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
	}
}
