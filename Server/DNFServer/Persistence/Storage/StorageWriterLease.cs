using System;
using System.Data;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlWriterFence(string ScopeKey, string OwnerId, ulong FencingToken);

internal sealed class MySqlWriterLease : IAsyncDisposable
{
	private readonly MySqlConnectionFactory _factory;
	private readonly long _ttlMicroseconds;
	private readonly SemaphoreSlim _gate = new(1, 1);
	private volatile bool _released;
	private volatile bool _lost;

	public MySqlWriterFence Fence { get; }

	public bool IsLost => _lost;

	private MySqlWriterLease(MySqlConnectionFactory factory, MySqlWriterFence fence, long ttlMicroseconds)
	{
		_factory = factory;
		Fence = fence;
		_ttlMicroseconds = ttlMicroseconds;
	}

	public static async Task<MySqlWriterLease> AcquireAsync(
		MySqlConnectionFactory factory, string scopeKey, TimeSpan ttl, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		scopeKey = MySqlStorageValidation.ScopeKey(scopeKey, nameof(scopeKey));
		long ttlMicroseconds = MySqlStorageValidation.Microseconds(ttl, nameof(ttl));
		string ownerId = Guid.NewGuid().ToString("N");
		for (int attempt = 0; attempt < 4; attempt++)
		{
			await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
			using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
			bool committed = false;
			bool exists = false;
			try
			{
				ulong token = 1;
				using (var select = new MySqlCommand(
					"SELECT `fencing_token`, (`lease_until_utc` > UTC_TIMESTAMP(6)) AS `is_valid` "
					+ "FROM `s9_writer_leases` WHERE `scope_key` = @scope FOR UPDATE", connection, transaction))
				{
					select.Parameters.AddWithValue("@scope", scopeKey);
					using MySqlDataReader reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
					if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
					{
						exists = true;
						int valid = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
						if (valid != 0)
							throw new MySqlLeaseHeldException(scopeKey);
						ulong previous = Convert.ToUInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
						if (previous == ulong.MaxValue)
							throw new MySqlStorageException("Writer lease fencing token overflow.");
						token = previous + 1;
					}
				}
				using (var write = new MySqlCommand(exists
					? "UPDATE `s9_writer_leases` SET `owner_id` = @owner, `fencing_token` = @token, "
						+ "`lease_until_utc` = TIMESTAMPADD(MICROSECOND, @ttl, UTC_TIMESTAMP(6)), "
						+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `scope_key` = @scope"
					: "INSERT INTO `s9_writer_leases` (`scope_key`, `owner_id`, `fencing_token`, `lease_until_utc`, `updated_at_utc`) "
						+ "VALUES (@scope, @owner, @token, TIMESTAMPADD(MICROSECOND, @ttl, UTC_TIMESTAMP(6)), UTC_TIMESTAMP(6))",
					connection, transaction))
				{
					write.Parameters.AddWithValue("@scope", scopeKey);
					write.Parameters.AddWithValue("@owner", ownerId);
					write.Parameters.AddWithValue("@token", token);
					write.Parameters.AddWithValue("@ttl", ttlMicroseconds);
					int affected = await write.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
					if (affected != 1)
						throw new MySqlStorageException("Writer lease acquisition affected " + affected + " rows.");
				}
				await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
				committed = true;
				return new MySqlWriterLease(factory, new MySqlWriterFence(scopeKey, ownerId, token), ttlMicroseconds);
			}
			catch (MySqlException ex) when (ex.Number == 1062 && !exists)
			{
				try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
				if (attempt == 3)
					throw new MySqlStorageException("Could not acquire writer lease because of concurrent creation.", ex);
			}
			catch
			{
				if (!committed)
				{
					try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
				}
				throw;
			}
		}
		throw new MySqlStorageException("Unable to acquire writer lease.");
	}

	public async Task<MySqlUnitOfWork> BeginUnitOfWorkAsync(CancellationToken cancellationToken = default)
	{
		if (_released || _lost)
			throw new MySqlLeaseLostException(Fence.ScopeKey);
		return await MySqlUnitOfWork.BeginAsync(_factory, Fence, cancellationToken).ConfigureAwait(false);
	}

	public async Task RenewAsync(CancellationToken cancellationToken = default)
	{
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (_released || _lost)
				throw new MySqlLeaseLostException(Fence.ScopeKey);
			await using MySqlConnection connection = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
			using var command = new MySqlCommand(
				"UPDATE `s9_writer_leases` SET `lease_until_utc` = TIMESTAMPADD(MICROSECOND, @ttl, UTC_TIMESTAMP(6)), "
				+ "`updated_at_utc` = UTC_TIMESTAMP(6) "
				+ "WHERE `scope_key` = @scope AND `owner_id` = @owner AND `fencing_token` = @token "
				+ "AND `lease_until_utc` > UTC_TIMESTAMP(6)", connection);
			command.Parameters.AddWithValue("@scope", Fence.ScopeKey);
			command.Parameters.AddWithValue("@owner", Fence.OwnerId);
			command.Parameters.AddWithValue("@token", Fence.FencingToken);
			command.Parameters.AddWithValue("@ttl", _ttlMicroseconds);
			int affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
			if (affected != 1)
			{
				_lost = true;
				throw new MySqlLeaseLostException(Fence.ScopeKey);
			}
		}
		finally
		{
			_gate.Release();
		}
	}

	public async Task ReleaseAsync(CancellationToken cancellationToken = default)
	{
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (_released)
				return;
			await using MySqlConnection connection = await _factory.OpenAsync(cancellationToken).ConfigureAwait(false);
			using var command = new MySqlCommand(
				"UPDATE `s9_writer_leases` SET `lease_until_utc` = UTC_TIMESTAMP(6), `updated_at_utc` = UTC_TIMESTAMP(6) "
				+ "WHERE `scope_key` = @scope AND `owner_id` = @owner AND `fencing_token` = @token", connection);
			command.Parameters.AddWithValue("@scope", Fence.ScopeKey);
			command.Parameters.AddWithValue("@owner", Fence.OwnerId);
			command.Parameters.AddWithValue("@token", Fence.FencingToken);
			await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
			_released = true;
		}
		finally
		{
			_gate.Release();
		}
	}

	public async ValueTask DisposeAsync()
	{
		try
		{
			await ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
		}
		catch
		{
			// Shutdown is best effort; an unreleased lease expires by its database deadline.
		}
	}
}
