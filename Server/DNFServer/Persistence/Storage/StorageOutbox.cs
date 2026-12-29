using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlOutboxEnqueueResult(string MessageId, bool Inserted);

internal sealed record MySqlOutboxDelivery(
	string MessageId,
	string OriginScope,
	string Topic,
	string PayloadJson,
	string LeaseOwner,
	ulong LeaseToken,
	int AttemptCount);

internal static class MySqlOutbox
{
	public static async Task<MySqlOutboxEnqueueResult> EnqueueAsync(
		MySqlUnitOfWork unitOfWork, string originScope, string topic, string payloadJson,
		string dedupeKey = null, int delaySeconds = 0, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		originScope = MySqlStorageValidation.ScopeKey(originScope, nameof(originScope));
		topic = MySqlStorageValidation.Utf8Key(topic, nameof(topic), 128);
		dedupeKey = MySqlStorageValidation.OptionalUtf8Key(dedupeKey, nameof(dedupeKey), 191);
		if (payloadJson == null)
			throw new ArgumentNullException(nameof(payloadJson));
		long delayMicroseconds = MySqlStorageValidation.SecondsAsMicroseconds(delaySeconds, nameof(delaySeconds));
		string messageId = Guid.NewGuid().ToString("N");
		int affected = await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_outbox_messages` (`message_id`, `origin_scope`, `topic`, `dedupe_key`, "
			+ "`payload_json`, `created_at_utc`, `available_at_utc`) "
			+ "VALUES (@id, @scope, @topic, @dedupe, @payload, UTC_TIMESTAMP(6), "
			+ "TIMESTAMPADD(MICROSECOND, @delay, UTC_TIMESTAMP(6))) "
			+ "ON DUPLICATE KEY UPDATE `message_id` = `message_id`", parameters =>
			{
				parameters.AddWithValue("@id", messageId);
				parameters.AddWithValue("@scope", originScope);
				parameters.AddWithValue("@topic", topic);
				parameters.AddWithValue("@dedupe", (object)dedupeKey ?? DBNull.Value);
				parameters.AddWithValue("@payload", payloadJson);
				parameters.AddWithValue("@delay", delayMicroseconds);
			}, cancellationToken).ConfigureAwait(false);
		if (affected > 0)
			return new MySqlOutboxEnqueueResult(messageId, true);

		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `message_id` FROM `s9_outbox_messages` "
			+ "WHERE `message_id` = @id OR (`origin_scope` = @scope AND `dedupe_key` = @dedupe) LIMIT 1");
		command.Parameters.AddWithValue("@id", messageId);
		command.Parameters.AddWithValue("@scope", originScope);
		command.Parameters.AddWithValue("@dedupe", (object)dedupeKey ?? DBNull.Value);
		object existingId = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		if (existingId == null || existingId == DBNull.Value)
			throw new MySqlStorageException("Outbox deduplication did not return an existing message.");
		return new MySqlOutboxEnqueueResult(Convert.ToString(existingId, CultureInfo.InvariantCulture), false);
	}

	public static async Task<IReadOnlyList<MySqlOutboxDelivery>> ClaimAsync(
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
			var candidates = new List<(string MessageId, string OriginScope, string Topic, string PayloadJson,
				int AttemptCount, ulong LeaseToken)>();
			using (var select = new MySqlCommand(
				"SELECT `message_id`, `origin_scope`, `topic`, `payload_json`, `attempt_count`, `lease_token` "
				+ "FROM `s9_outbox_messages` WHERE `delivered_at_utc` IS NULL "
				+ "AND `available_at_utc` <= UTC_TIMESTAMP(6) "
				+ "AND (`lease_until_utc` IS NULL OR `lease_until_utc` <= UTC_TIMESTAMP(6)) "
				+ "ORDER BY `available_at_utc`, `created_at_utc`, `message_id` LIMIT " + batchSize
				+ " FOR UPDATE SKIP LOCKED", connection, transaction))
			{
				using MySqlDataReader reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
				while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				{
					candidates.Add((
						reader.GetString(0),
						reader.GetString(1),
						reader.GetString(2),
						reader.GetString(3),
						Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
						Convert.ToUInt64(reader.GetValue(5), CultureInfo.InvariantCulture)));
				}
			}
			var deliveries = new List<MySqlOutboxDelivery>(candidates.Count);
			foreach (var candidate in candidates)
			{
				ulong token = candidate.LeaseToken + 1;
				int attempt = candidate.AttemptCount + 1;
				using var update = new MySqlCommand(
					"UPDATE `s9_outbox_messages` SET `lease_owner` = @owner, `lease_token` = @token, "
					+ "`lease_until_utc` = TIMESTAMPADD(MICROSECOND, @ttl, UTC_TIMESTAMP(6)), "
					+ "`attempt_count` = @attempt WHERE `message_id` = @id "
					+ "AND `delivered_at_utc` IS NULL AND `lease_token` = @oldToken", connection, transaction);
				update.Parameters.AddWithValue("@owner", leaseOwner);
				update.Parameters.AddWithValue("@token", token);
				update.Parameters.AddWithValue("@ttl", ttlMicroseconds);
				update.Parameters.AddWithValue("@attempt", attempt);
				update.Parameters.AddWithValue("@id", candidate.MessageId);
				update.Parameters.AddWithValue("@oldToken", candidate.LeaseToken);
				int affected = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
				if (affected != 1)
					throw new MySqlStorageException("Outbox claim update affected " + affected + " rows.");
				deliveries.Add(new MySqlOutboxDelivery(
					candidate.MessageId, candidate.OriginScope, candidate.Topic, candidate.PayloadJson,
					leaseOwner, token, attempt));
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

	public static async Task<bool> AckAsync(
		MySqlConnectionFactory factory, MySqlOutboxDelivery delivery, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		if (delivery == null)
			throw new ArgumentNullException(nameof(delivery));
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using var command = new MySqlCommand(
			"UPDATE `s9_outbox_messages` SET `delivered_at_utc` = UTC_TIMESTAMP(6), "
			+ "`lease_owner` = NULL, `lease_until_utc` = NULL, `last_error` = NULL "
			+ "WHERE `message_id` = @id AND `delivered_at_utc` IS NULL "
			+ "AND `lease_owner` = @owner AND `lease_token` = @token", connection);
		command.Parameters.AddWithValue("@id", delivery.MessageId);
		command.Parameters.AddWithValue("@owner", delivery.LeaseOwner);
		command.Parameters.AddWithValue("@token", delivery.LeaseToken);
		return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
	}

	public static async Task<bool> FailAsync(
		MySqlConnectionFactory factory, MySqlOutboxDelivery delivery, string error,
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
			"UPDATE `s9_outbox_messages` SET `available_at_utc` = TIMESTAMPADD(MICROSECOND, @delay, UTC_TIMESTAMP(6)), "
			+ "`lease_owner` = NULL, `lease_until_utc` = NULL, `last_error` = @error "
			+ "WHERE `message_id` = @id AND `delivered_at_utc` IS NULL "
			+ "AND `lease_owner` = @owner AND `lease_token` = @token", connection);
		command.Parameters.AddWithValue("@delay", delayMicroseconds);
		command.Parameters.AddWithValue("@error", safeError);
		command.Parameters.AddWithValue("@id", delivery.MessageId);
		command.Parameters.AddWithValue("@owner", delivery.LeaseOwner);
		command.Parameters.AddWithValue("@token", delivery.LeaseToken);
		return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
	}
}
