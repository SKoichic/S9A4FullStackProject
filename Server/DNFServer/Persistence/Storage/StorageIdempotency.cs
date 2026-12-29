using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlStoredReceipt(string RequestHash, string ResultJson);

internal static class MySqlReceiptStore
{
	public static async Task<MySqlStoredReceipt> FindAsync(
		MySqlUnitOfWork unitOfWork, string scopeKey, string operationKey, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		scopeKey = MySqlStorageValidation.ScopeKey(scopeKey, nameof(scopeKey));
		operationKey = MySqlStorageValidation.Utf8Key(operationKey, nameof(operationKey), 191);
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `request_hash`, `result_json` FROM `s9_receipts` "
			+ "WHERE `scope_key` = @scope AND `operation_key` = @operation");
		command.Parameters.AddWithValue("@scope", scopeKey);
		command.Parameters.AddWithValue("@operation", operationKey);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlStoredReceipt(reader.GetString(0), reader.GetString(1));
	}

	public static async Task InsertAsync(
		MySqlUnitOfWork unitOfWork, string scopeKey, string operationKey, string requestHash,
		string resultJson, TimeSpan? retention = null, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		scopeKey = MySqlStorageValidation.ScopeKey(scopeKey, nameof(scopeKey));
		operationKey = MySqlStorageValidation.Utf8Key(operationKey, nameof(operationKey), 191);
		requestHash = MySqlStorageValidation.RequestHash(requestHash);
		if (resultJson == null)
			throw new ArgumentNullException(nameof(resultJson));
		object expiresMicroseconds = retention.HasValue
			? (object)MySqlStorageValidation.Microseconds(retention.Value, nameof(retention))
			: DBNull.Value;
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_receipts` (`scope_key`, `operation_key`, `request_hash`, `result_json`, "
			+ "`created_at_utc`, `expires_at_utc`) "
			+ "VALUES (@scope, @operation, @hash, @result, UTC_TIMESTAMP(6), "
			+ "TIMESTAMPADD(MICROSECOND, @expires, UTC_TIMESTAMP(6)))", parameters =>
			{
				parameters.AddWithValue("@scope", scopeKey);
				parameters.AddWithValue("@operation", operationKey);
				parameters.AddWithValue("@hash", requestHash);
				parameters.AddWithValue("@result", resultJson);
				parameters.AddWithValue("@expires", expiresMicroseconds);
			}, cancellationToken).ConfigureAwait(false);
	}
}

internal sealed class MySqlIdempotentExecutor
{
	public async Task<T> ExecuteAsync<T>(
		MySqlWriterLease lease, string scopeKey, string operationKey, string requestHash,
		Func<MySqlUnitOfWork, Task<(T Value, string ResultJson)>> work,
		Func<string, T> readResult, TimeSpan? receiptRetention = null,
		CancellationToken cancellationToken = default)
	{
		if (lease == null)
			throw new ArgumentNullException(nameof(lease));
		if (work == null)
			throw new ArgumentNullException(nameof(work));
		if (readResult == null)
			throw new ArgumentNullException(nameof(readResult));
		scopeKey = MySqlStorageValidation.ScopeKey(scopeKey, nameof(scopeKey));
		operationKey = MySqlStorageValidation.Utf8Key(operationKey, nameof(operationKey), 191);
		requestHash = MySqlStorageValidation.RequestHash(requestHash);
		if (receiptRetention.HasValue)
			MySqlStorageValidation.Microseconds(receiptRetention.Value, nameof(receiptRetention));

		for (int attempt = 0; attempt < 2; attempt++)
		{
			await using MySqlUnitOfWork unitOfWork = await lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
			MySqlStoredReceipt existing = await MySqlReceiptStore.FindAsync(unitOfWork, scopeKey, operationKey, cancellationToken)
				.ConfigureAwait(false);
			if (existing != null)
			{
				if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
					throw new MySqlIdempotencyConflictException(operationKey);
				return readResult(existing.ResultJson);
			}

			(T Value, string ResultJson) result = await work(unitOfWork).ConfigureAwait(false);
			if (result.ResultJson == null)
				throw new InvalidOperationException("Idempotent work must return a JSON result.");
			try
			{
				await MySqlReceiptStore.InsertAsync(unitOfWork, scopeKey, operationKey, requestHash,
					result.ResultJson, receiptRetention, cancellationToken).ConfigureAwait(false);
			}
			catch (MySqlException ex) when (ex.Number == 1062)
			{
				if (attempt == 1)
					throw new MySqlIdempotencyConcurrencyException(operationKey);
				continue;
			}
			await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
			return result.Value;
		}
		throw new MySqlIdempotencyConcurrencyException(operationKey);
	}
}
