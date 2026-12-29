using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlSequenceRange(long First, long Last, int Count);

internal static class MySqlSequences
{
	public const long DefaultMaxValue = long.MaxValue - 1;

	public static async Task<long> AllocateOneAsync(
		MySqlUnitOfWork unitOfWork, string scopeKey, string sequenceName,
		long maxValue = DefaultMaxValue, CancellationToken cancellationToken = default)
	{
		MySqlSequenceRange range = await AllocateRangeAsync(unitOfWork, scopeKey, sequenceName, 1, maxValue, cancellationToken)
			.ConfigureAwait(false);
		return range.First;
	}

	public static async Task<MySqlSequenceRange> AllocateRangeAsync(
		MySqlUnitOfWork unitOfWork, string scopeKey, string sequenceName, int count,
		long maxValue = DefaultMaxValue, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		scopeKey = MySqlStorageValidation.ScopeKey(scopeKey, nameof(scopeKey));
		sequenceName = MySqlStorageValidation.ScopeKey(sequenceName, nameof(sequenceName));
		if (count <= 0)
			throw new ArgumentOutOfRangeException(nameof(count));
		if (maxValue < 1 || maxValue > DefaultMaxValue)
			throw new ArgumentOutOfRangeException(nameof(maxValue), "maxValue must be between 1 and " + DefaultMaxValue + ".");

		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_sequences` (`scope_key`, `sequence_name`, `next_value`, `max_value`, `updated_at_utc`) "
			+ "VALUES (@scope, @name, 1, @max, UTC_TIMESTAMP(6)) "
			+ "ON DUPLICATE KEY UPDATE `sequence_name` = `sequence_name`", parameters =>
			{
				parameters.AddWithValue("@scope", scopeKey);
				parameters.AddWithValue("@name", sequenceName);
				parameters.AddWithValue("@max", maxValue);
			}, cancellationToken).ConfigureAwait(false);

		ulong next;
		ulong storedMaximum;
		using (MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `next_value`, `max_value` FROM `s9_sequences` "
			+ "WHERE `scope_key` = @scope AND `sequence_name` = @name FOR UPDATE"))
		{
			command.Parameters.AddWithValue("@scope", scopeKey);
			command.Parameters.AddWithValue("@name", sequenceName);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				throw new MySqlStorageException("Sequence row disappeared inside its transaction.");
			next = Convert.ToUInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
			storedMaximum = Convert.ToUInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
		}

		ulong apiMaximum = (ulong)DefaultMaxValue;
		ulong effectiveMaximum = storedMaximum < apiMaximum ? storedMaximum : apiMaximum;
		if (next > effectiveMaximum)
			throw new MySqlSequenceExhaustedException(scopeKey, sequenceName);
		ulong available = effectiveMaximum - next + 1;
		if ((ulong)count > available)
			throw new MySqlSequenceExhaustedException(scopeKey, sequenceName);
		long first = checked((long)next);
		long last = first + count - 1;
		long following = last + 1;
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_sequences` SET `next_value` = @next, `updated_at_utc` = UTC_TIMESTAMP(6) "
			+ "WHERE `scope_key` = @scope AND `sequence_name` = @name", parameters =>
			{
				parameters.AddWithValue("@next", following);
				parameters.AddWithValue("@scope", scopeKey);
				parameters.AddWithValue("@name", sequenceName);
			}, cancellationToken).ConfigureAwait(false);
		return new MySqlSequenceRange(first, last, count);
	}
}
