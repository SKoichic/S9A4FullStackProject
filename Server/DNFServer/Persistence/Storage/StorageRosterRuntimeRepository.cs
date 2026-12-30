using System;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal static partial class MySqlRosterRepository
{
	// Resolve the name and delete under one account lock. Looking up a character
	// in an earlier read transaction would let a concurrent rename retarget the
	// later delete to the wrong character ID.
	public static async Task<int?> DeleteCharacterByNameAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string name, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		name = MySqlIdentityRules.NormalizeCharacterName(name);
		MySqlAccount account = await LockAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		EnsureActive(account);
		int characterId;
		using (MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id` FROM `s9_characters` WHERE `account_id` = @account AND `name` = @name FOR UPDATE"))
		{
			command.Parameters.AddWithValue("@account", accountId);
			command.Parameters.AddWithValue("@name", name);
			object value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
			if (value == null || value == DBNull.Value)
				return null;
			characterId = Convert.ToInt32(value);
		}
		return await DeleteCharacterIdentityAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false)
			? characterId
			: null;
	}
}
