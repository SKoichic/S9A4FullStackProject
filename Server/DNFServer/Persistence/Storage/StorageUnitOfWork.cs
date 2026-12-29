using System;
using System.Data;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal enum MySqlUnitOfWorkState
{
	Active,
	Committed,
	RolledBack,
	UnknownOutcome
}

internal sealed class MySqlUnitOfWork : IAsyncDisposable
{
	private readonly MySqlConnection _connection;
	private MySqlTransaction _transaction;
	private bool _disposed;

	public MySqlUnitOfWorkState State { get; private set; }

	private MySqlUnitOfWork(MySqlConnection connection, MySqlTransaction transaction)
	{
		_connection = connection;
		_transaction = transaction;
		State = MySqlUnitOfWorkState.Active;
	}

	public static async Task<MySqlUnitOfWork> BeginAsync(
		MySqlConnectionFactory factory, MySqlWriterFence fence, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		if (fence == null)
			throw new ArgumentNullException(nameof(fence));
		MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		MySqlTransaction transaction = null;
		try
		{
			transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
			using var verify = new MySqlCommand(
				"SELECT (`owner_id` = @owner AND `fencing_token` = @token AND `lease_until_utc` > UTC_TIMESTAMP(6)) "
				+ "FROM `s9_writer_leases` WHERE `scope_key` = @scope FOR SHARE", connection, transaction);
			verify.Parameters.AddWithValue("@owner", fence.OwnerId);
			verify.Parameters.AddWithValue("@token", fence.FencingToken);
			verify.Parameters.AddWithValue("@scope", fence.ScopeKey);
			object scalar = await verify.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
			int valid = scalar == null || scalar == DBNull.Value
				? 0
				: Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
			if (valid != 1)
				throw new MySqlStaleWriterLeaseException(fence.ScopeKey);
			return new MySqlUnitOfWork(connection, transaction);
		}
		catch
		{
			if (transaction != null)
			{
				try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
				try { await transaction.DisposeAsync().ConfigureAwait(false); } catch { }
			}
			await connection.DisposeAsync().ConfigureAwait(false);
			throw;
		}
	}

	public MySqlCommand CreateCommand(string sql)
	{
		ThrowIfNotActive();
		return new MySqlCommand(sql, _connection, _transaction);
	}

	public async Task<int> ExecuteAsync(
		string sql, Action<MySqlParameterCollection> configureParameters = null, CancellationToken cancellationToken = default)
	{
		await using MySqlCommand command = CreateCommand(sql);
		configureParameters?.Invoke(command.Parameters);
		return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
	}

	public async Task<long> GetConnectionIdAsync(CancellationToken cancellationToken = default)
	{
		await using MySqlCommand command = CreateCommand("SELECT CONNECTION_ID()");
		object value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return Convert.ToInt64(value, CultureInfo.InvariantCulture);
	}

	public async Task CommitAsync(CancellationToken cancellationToken = default)
	{
		ThrowIfNotActive();
		try
		{
			await _transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
			State = MySqlUnitOfWorkState.Committed;
		}
		catch (MySqlException ex) when (ex.Number == 1213)
		{
			State = MySqlUnitOfWorkState.RolledBack;
			throw new MySqlCommitException(MySqlCommitFailureKind.DefiniteRollback, ex);
		}
		catch (Exception ex)
		{
			State = MySqlUnitOfWorkState.UnknownOutcome;
			throw new MySqlCommitException(MySqlCommitFailureKind.UnknownOutcome, ex);
		}
	}

	public async Task RollbackAsync(CancellationToken cancellationToken = default)
	{
		ThrowIfNotActive();
		try
		{
			await _transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
			State = MySqlUnitOfWorkState.RolledBack;
		}
		catch
		{
			State = MySqlUnitOfWorkState.UnknownOutcome;
			throw;
		}
	}

	public async ValueTask DisposeAsync()
	{
		if (_disposed)
			return;
		_disposed = true;
		if (State == MySqlUnitOfWorkState.Active)
		{
			try
			{
				await _transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
				State = MySqlUnitOfWorkState.RolledBack;
			}
			catch
			{
				State = MySqlUnitOfWorkState.UnknownOutcome;
			}
		}
		try { await _transaction.DisposeAsync().ConfigureAwait(false); } catch { }
		try { await _connection.DisposeAsync().ConfigureAwait(false); } catch { }
		_transaction = null;
	}

	private void ThrowIfNotActive()
	{
		if (_disposed || State != MySqlUnitOfWorkState.Active || _transaction == null)
			throw new InvalidOperationException("The MySQL unit of work is not active.");
	}
}
