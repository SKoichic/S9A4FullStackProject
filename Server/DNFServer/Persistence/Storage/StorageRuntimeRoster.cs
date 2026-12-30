using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

// B1 runtime boundary. Each write opens its own fenced unit of work and keeps
// gameplay data out of the identity/roster schema until its owning batch lands.
internal sealed partial class StorageRuntime
{
	public async Task<bool> CheckAccountAccessAsync(string account, CancellationToken cancellationToken = default)
	{
		MySqlAccount found = await MySqlIdentityRepository.FindAccountAsync(Factory, account, cancellationToken)
			.ConfigureAwait(false);
		if (found == null || !string.Equals(found.Status, "active", StringComparison.Ordinal))
			return false;
		MySqlAccountBan ban = await MySqlIdentityRepository.GetActiveBanAsync(Factory, account, cancellationToken)
			.ConfigureAwait(false);
		return ban == null;
	}

	public async Task<MySqlRosterSnapshot> LoadRosterAsync(
		string account, CancellationToken cancellationToken = default)
	{
		MySqlRosterSnapshot snapshot = await MySqlRosterRepository.LoadRosterSnapshotAsync(
			Factory, account, cancellationToken).ConfigureAwait(false);
		if (snapshot.Order != null)
			return snapshot;
		// A fresh roster has no order row until its first reorder. The runtime
		// boundary exposes that state as revision zero with an empty order so
		// packet projections and optimistic writes never dereference null.
		var emptyOrder = new MySqlRosterOrder(
			0, DateTime.UnixEpoch, Array.Empty<int>(), new Dictionary<int, int>());
		return snapshot with { Order = emptyOrder };
	}

	public Task<bool> IsCharacterNameAvailableAsync(string name, CancellationToken cancellationToken = default)
		=> MySqlRosterRepository.IsCharacterNameAvailableAsync(Factory, name, cancellationToken);

	public async Task<MySqlCharacter> CreateCharacterAsync(
		string account, string name, int job, int slotIndex, int growType, CancellationToken cancellationToken = default)
	{
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		MySqlCharacter created = await MySqlRosterRepository.CreateCharacterAsync(
			uow, account, name, job, slotIndex, growType, cancellationToken).ConfigureAwait(false);
		// B2 and B3 initial rows belong to the same creation transaction as the B1 character row.
		await MySqlB2Repository.InitializeCharacterAsync(uow, created, cancellationToken).ConfigureAwait(false);
		await MySqlB3Repository.InitializeCharacterAssetsAsync(uow, created, cancellationToken).ConfigureAwait(false);
		await MySqlB6Repository.InitializeCharacterProgressAsync(uow, created, cancellationToken: cancellationToken)
			.ConfigureAwait(false);
		await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
		return created;
	}

	public async Task<int?> DeleteCharacterAsync(
		string account, string name, CancellationToken cancellationToken = default)
	{
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		int? deleted = await MySqlRosterRepository.DeleteCharacterByNameAsync(
			uow, account, name, cancellationToken).ConfigureAwait(false);
		if (deleted.HasValue)
			await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
		else
			await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
		return deleted;
	}

	public async Task<bool> SaveRosterOrderAsync(
		string account, ulong expectedRevision, IReadOnlyList<int> ordinary,
		IReadOnlyDictionary<int, int> favorites, CancellationToken cancellationToken = default)
	{
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await MySqlRosterRepository.SetRosterOrderAsync(
				uow, account, expectedRevision, ordinary, favorites, cancellationToken).ConfigureAwait(false);
			await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
			return true;
		}
		catch (MySqlIdentityException ex) when (ex.Code is "roster_revision_conflict"
			or "roster_order_conflict" or "roster_order_invalid")
		{
			await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
			return false;
		}
	}

	public async Task<(long Accounts, long Characters)> CountIdentityAsync(CancellationToken cancellationToken = default)
	{
		await using MySqlConnection connection = await Factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlCommand accounts = new("SELECT COUNT(*) FROM `s9_accounts`", connection);
		long accountCount = Convert.ToInt64(
			await accounts.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
		using MySqlCommand characters = new("SELECT COUNT(*) FROM `s9_characters`", connection);
		long characterCount = Convert.ToInt64(
			await characters.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
		return (accountCount, characterCount);
	}
}
