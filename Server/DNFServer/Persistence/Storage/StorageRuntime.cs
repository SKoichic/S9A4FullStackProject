using System;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

// Explicit, process-scoped owner of the MySQL connection and writer lease.
// Authentication is migrated in B1; gameplay state remains in its own B2-B7
// batches and must never silently fall back to the old PostgreSQL branches.
internal sealed partial class StorageRuntime : IAsyncDisposable
{
	public const string LocalFileMode = "local-file";
	public const string MySqlMode = "mysql";

	private readonly CancellationTokenSource _lifetime = new();
	private Task _keepAlive = Task.CompletedTask;
	private int _disposed;

	public MySqlConnectionFactory Factory { get; }
	public MySqlWriterLease Lease { get; }
	public string Mode => MySqlMode;
	public bool IsLost => Lease.IsLost;

	private StorageRuntime(MySqlConnectionFactory factory, MySqlWriterLease lease)
	{
		Factory = factory;
		Lease = lease;
	}

	// Session write-through diagnostics. Null in read-only command contexts.
	internal FileLog? Log { get; private set; }

	public static bool IsMySql(AppConfig cfg)
	{
		string mode = (cfg.Storage.Mode ?? "").Trim().ToLowerInvariant();
		if (mode == LocalFileMode) return false;
		if (mode == MySqlMode) return true;
		throw new MySqlStorageException("Storage.Mode must be 'local-file' or 'mysql'.");
	}

	public static MySqlConnectionFactory CreateFactory(AppConfig cfg)
	{
		AppConfig.StorageConfig storage = cfg.Storage ?? throw new MySqlStorageException("Storage configuration is missing.");
		if (!string.Equals(storage.Mode?.Trim(), MySqlMode, StringComparison.OrdinalIgnoreCase))
			throw new MySqlStorageException("MySQL command requires Storage.Mode=mysql.");
		if (string.IsNullOrWhiteSpace(storage.Database) || string.IsNullOrWhiteSpace(storage.Username)
			|| string.IsNullOrWhiteSpace(storage.Host) || storage.Port < 1 || storage.Port > 65535)
			throw new MySqlStorageException("MySQL Storage.Host, Port, Database and Username must be configured explicitly.");
		MySqlConnectionStringBuilder builder = new()
		{
			Server = storage.Host.Trim(),
			Port = (uint)storage.Port,
			Database = storage.Database.Trim(),
			UserID = storage.Username.Trim(),
			Password = storage.Password ?? "",
			ConnectionTimeout = 3,
			DefaultCommandTimeout = 10,
			Pooling = true,
			UseAffectedRows = true
		};
		return MySqlConnectionFactory.Create(builder.ConnectionString);
	}

	public static async Task ValidateConfiguredAsync(AppConfig cfg, CancellationToken cancellationToken = default)
	{
		MySqlConnectionFactory factory = CreateFactory(cfg);
		await new MySqlSchemaValidator(factory).ValidateAsync(cancellationToken).ConfigureAwait(false);
	}

	public static async Task<StorageRuntime> OpenAsync(AppConfig cfg, FileLog? log = null, CancellationToken cancellationToken = default)
	{
		MySqlConnectionFactory factory = CreateFactory(cfg);
		await new MySqlSchemaValidator(factory).ValidateAsync(cancellationToken).ConfigureAwait(false);
		int seconds = cfg.Storage.LeaseSeconds;
		if (seconds < 5 || seconds > 300)
			throw new MySqlStorageException("Storage.LeaseSeconds must be between 5 and 300.");
		MySqlWriterLease lease = await MySqlWriterLease.AcquireAsync(factory,
			cfg.Storage.WriterScope, TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
		var runtime = new StorageRuntime(factory, lease);
		runtime.Log = log;
		runtime._keepAlive = runtime.KeepAliveAsync(seconds, log);
		log?.Write("storage mysql validated scope=" + lease.Fence.ScopeKey + " fencing=" + lease.Fence.FencingToken);
		return runtime;
	}

	private async Task KeepAliveAsync(int seconds, FileLog log)
	{
		TimeSpan delay = TimeSpan.FromSeconds(Math.Max(1, seconds / 3));
		try
		{
			while (!_lifetime.IsCancellationRequested)
			{
				await Task.Delay(delay, _lifetime.Token).ConfigureAwait(false);
				try
				{
					await Lease.RenewAsync(_lifetime.Token).ConfigureAwait(false);
				}
				catch (MySqlLeaseLostException)
				{
					log?.Write("storage mysql lease lost scope=" + Lease.Fence.ScopeKey);
					return;
				}
				catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
				{
					return;
				}
				catch (Exception ex)
				{
					// A transient renewal failure is retried. BeginUnitOfWorkAsync and
					// the database fencing token remain the write-time authority.
					log?.Write("DIAG storage lease renew pending " + ex.GetType().Name);
				}
			}
		}
		catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
		{
		}
	}

	public async Task<bool> RegisterLocalAsync(string account, string password, CancellationToken cancellationToken = default)
	{
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await MySqlIdentityRepository.CreateLocalAccountAsync(uow, account, password, cancellationToken: cancellationToken)
				.ConfigureAwait(false);
			await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
			return true;
		}
		catch (MySqlIdentityException ex) when (ex.Code == "account_exists")
		{
			await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
			return false;
		}
	}

	public Task<MySqlLoginDecision> LoginLocalAsync(string account, string password, CancellationToken cancellationToken = default)
		=> MySqlIdentityRepository.VerifyLocalLoginAsync(Factory, account, password, cancellationToken);

	// The single-player launcher sends a derived proof as its local password.
	// Only a first run may create that account; retries verify the same profile.
	public async Task<bool> VerifyLocalProfileAsync(string account, string proof, bool create, CancellationToken cancellationToken = default)
	{
		MySqlAccount found = await MySqlIdentityRepository.FindAccountAsync(Factory, account, cancellationToken).ConfigureAwait(false);
		if (found == null)
		{
			if (!create) return false;
			try
			{
				if (!await RegisterLocalAsync(account, proof, cancellationToken).ConfigureAwait(false)) return false;
			}
			catch (MySqlIdentityException ex) when (ex.Code == "account_exists")
			{
				// Another first-run request won the race; verify its password below.
			}
		}
		MySqlLoginDecision decision = await LoginLocalAsync(account, proof, cancellationToken).ConfigureAwait(false);
		return decision.Allowed;
	}

	public async Task<string> GetAdventureNameAsync(string account, CancellationToken cancellationToken = default)
	{
		MySqlAdventureGroup? group = await MySqlB6Repository.LoadAdventureGroupAsync(Factory, account, cancellationToken)
			.ConfigureAwait(false);
		return group?.Name ?? "";
	}

	public Task<bool> IsAdventureNameAvailableAsync(string account, string name, CancellationToken cancellationToken = default)
		=> MySqlB6Repository.IsAdventureNameAvailableAsync(Factory, account, name, cancellationToken);

	public async Task<bool> RegisterAdventureNameAsync(string account, string name, CancellationToken cancellationToken = default)
	{
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await MySqlB6Repository.RegisterAdventureNameAsync(uow, account, name, cancellationToken).ConfigureAwait(false);
			await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
			return true;
		}
		catch (MySqlDomainException ex) when (ex.Code is "adventure_name_invalid" or "adventure_name_taken")
		{
			await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
			return false;
		}
	}

	public Task<MySqlAccountAssetSnapshot> LoadAccountAssetsAsync(string account, CancellationToken cancellationToken = default)
		=> MySqlB3Repository.LoadAccountAssetsAsync(Factory, account, cancellationToken);

	public async ValueTask DisposeAsync()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
		_lifetime.Cancel();
		try { await _keepAlive.ConfigureAwait(false); } catch { }
		try
		{
			await Lease.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
		}
		catch
		{
			// Expiry is the fallback when the database is already unavailable.
		}
		_lifetime.Dispose();
	}
}
