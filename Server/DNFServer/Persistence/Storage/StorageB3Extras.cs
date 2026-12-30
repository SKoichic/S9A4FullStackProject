using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlCharacterPet(
	ulong InstanceId, int CharacterId, int SlotIndex, uint PetId, int Level, ulong Exp,
	string AttributesJson, ulong Revision, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);

// B2/B3 remainder: account-cargo item transfers and pet instances.
internal static partial class MySqlB3Repository
{
	internal const string PetSequenceScope = "b3.pets";
	internal const string PetSequenceName = "instance";
	internal const int MaxPetSlotExclusive = 1024;

	public static async Task<MySqlItemInstance> TransferCharacterItemToAccountCargoAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, ulong instanceId, ulong expectedRevision,
		int accountSlot, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (instanceId == 0)
			throw new ArgumentOutOfRangeException(nameof(instanceId));
		if (accountSlot < 0)
			throw new ArgumentOutOfRangeException(nameof(accountSlot));
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlItemInstance item = await LockCharacterItemAsync(unitOfWork, characterId, instanceId, cancellationToken)
			.ConfigureAwait(false);
		if (item == null)
			throw Error("item_not_found", "Item instance does not belong to this character.");
		if (item.Revision != expectedRevision)
			throw Error("item_revision_conflict", "Item instance revision does not match.");
		if (item.Container != ContainerInventory)
			throw Error("container_invalid", "Only inventory items can be moved to account cargo.");
		MySqlAccountAssets assets = await LockAccountAssetsAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		if (assets == null)
			throw Error("account_assets_incomplete", "Account assets have not been initialized for B3.");
		if (accountSlot >= assets.CargoCapacity)
			throw Error("slot_out_of_range", "Account cargo slot is outside the capacity.");
		await EnsureAccountSlotFreeAsync(unitOfWork, accountId, ContainerAccountCargo, accountSlot, 0, cancellationToken)
			.ConfigureAwait(false);
		int deleted = await unitOfWork.ExecuteAsync(
			"DELETE FROM `s9_character_items` WHERE `instance_id` = @instance AND `character_id` = @character",
			parameters =>
			{
				parameters.AddWithValue("@instance", instanceId);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
		if (deleted != 1)
			throw new MySqlStorageException("Item transfer delete affected " + deleted + " rows.");
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_account_items` (`instance_id`, `account_id`, `container`, `slot_index`, `item_id`, "
			+ "`quantity`, `attributes`, `revision`, `created_at_utc`, `updated_at_utc`) VALUES (@instance, @account, "
			+ "@container, @slot, @item, @quantity, @attributes, @revision, @created, UTC_TIMESTAMP(6))", parameters =>
			{
				parameters.AddWithValue("@instance", instanceId);
				parameters.AddWithValue("@account", accountId);
				parameters.AddWithValue("@container", ContainerAccountCargo);
				parameters.AddWithValue("@slot", accountSlot);
				parameters.AddWithValue("@item", item.ItemId);
				parameters.AddWithValue("@quantity", item.Quantity);
				AddAttributesParameter(parameters, item.AttributesJson);
				parameters.AddWithValue("@revision", item.Revision + 1);
				parameters.AddWithValue("@created", item.CreatedAtUtc);
			}, cancellationToken).ConfigureAwait(false);
		MySqlItemInstance? moved = await LockAccountItemAsync(unitOfWork, accountId, instanceId, cancellationToken)
			.ConfigureAwait(false);
		return moved ?? throw new MySqlStorageException("Transferred account item disappeared inside its transaction.");
	}

	public static async Task<MySqlItemInstance> TransferAccountItemToCharacterAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, ulong instanceId, ulong expectedRevision,
		string container, int slotIndex, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (instanceId == 0)
			throw new ArgumentOutOfRangeException(nameof(instanceId));
		ValidateItemInput(container, slotIndex, 1, 1, null);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlItemInstance item = await LockAccountItemAsync(unitOfWork, accountId, instanceId, cancellationToken)
			.ConfigureAwait(false);
		if (item == null)
			throw Error("item_not_found", "Item instance does not belong to this account cargo.");
		if (item.Revision != expectedRevision)
			throw Error("item_revision_conflict", "Item instance revision does not match.");
		MySqlCharacterContainers containers = await LockContainersAsync(unitOfWork, characterId, cancellationToken)
			.ConfigureAwait(false);
		if (containers == null)
			throw Error("character_assets_incomplete", "Character containers have not been initialized for B3.");
		ValidateCharacterSlot(containers, container, slotIndex);
		await EnsureCharacterSlotFreeAsync(unitOfWork, characterId, container, slotIndex, 0, cancellationToken)
			.ConfigureAwait(false);
		int deleted = await unitOfWork.ExecuteAsync(
			"DELETE FROM `s9_account_items` WHERE `instance_id` = @instance AND `account_id` = @account", parameters =>
			{
				parameters.AddWithValue("@instance", instanceId);
				parameters.AddWithValue("@account", accountId);
			}, cancellationToken).ConfigureAwait(false);
		if (deleted != 1)
			throw new MySqlStorageException("Account item transfer delete affected " + deleted + " rows.");
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_character_items` (`instance_id`, `character_id`, `container`, `slot_index`, `item_id`, "
			+ "`quantity`, `attributes`, `revision`, `created_at_utc`, `updated_at_utc`) VALUES (@instance, @character, "
			+ "@container, @slot, @item, @quantity, @attributes, @revision, @created, UTC_TIMESTAMP(6))", parameters =>
			{
				parameters.AddWithValue("@instance", instanceId);
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@container", container);
				parameters.AddWithValue("@slot", slotIndex);
				parameters.AddWithValue("@item", item.ItemId);
				parameters.AddWithValue("@quantity", item.Quantity);
				AddAttributesParameter(parameters, item.AttributesJson);
				parameters.AddWithValue("@revision", item.Revision + 1);
				parameters.AddWithValue("@created", item.CreatedAtUtc);
			}, cancellationToken).ConfigureAwait(false);
		MySqlItemInstance? moved = await LockCharacterItemAsync(unitOfWork, characterId, instanceId, cancellationToken)
			.ConfigureAwait(false);
		return moved ?? throw new MySqlStorageException("Transferred character item disappeared inside its transaction.");
	}

	public static async Task<MySqlCharacterPet> AddCharacterPetAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, int slotIndex, uint petId, int level = 1,
		string attributesJson = null, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (petId == 0)
			throw new ArgumentOutOfRangeException(nameof(petId));
		if (slotIndex < 0 || slotIndex >= MaxPetSlotExclusive)
			throw Error("slot_out_of_range", "Pet slot is outside the supported range.");
		if (level < 1 || level > 200)
			throw new ArgumentOutOfRangeException(nameof(level));
		ValidateItemValues(petId, 1, attributesJson);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		using (MySqlCommand occupied = unitOfWork.CreateCommand(
			"SELECT `instance_id` FROM `s9_character_pets` WHERE `character_id` = @character AND `slot_index` = @slot FOR UPDATE"))
		{
			occupied.Parameters.AddWithValue("@character", characterId);
			occupied.Parameters.AddWithValue("@slot", slotIndex);
			object existing = await occupied.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
			if (existing != null && existing != DBNull.Value)
				throw Error("slot_occupied", "Pet slot is already occupied.");
		}
		long id = await MySqlSequences.AllocateOneAsync(unitOfWork, PetSequenceScope, PetSequenceName,
			long.MaxValue - 1, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_character_pets` (`instance_id`, `character_id`, `slot_index`, `pet_id`, `level`, `exp`, "
			+ "`attributes`, `revision`, `created_at_utc`, `updated_at_utc`) VALUES (@instance, @character, @slot, "
			+ "@pet, @level, 0, @attributes, 1, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))", parameters =>
			{
				parameters.AddWithValue("@instance", id);
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@slot", slotIndex);
				parameters.AddWithValue("@pet", petId);
				parameters.AddWithValue("@level", level);
				AddAttributesParameter(parameters, attributesJson);
			}, cancellationToken).ConfigureAwait(false);
		MySqlCharacterPet? created = await LockCharacterPetAsync(unitOfWork, characterId, (ulong)id, cancellationToken)
			.ConfigureAwait(false);
		return created ?? throw new MySqlStorageException("Inserted pet disappeared inside its transaction.");
	}

	public static async Task<MySqlCharacterPet> RemoveCharacterPetAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, ulong instanceId, ulong expectedRevision,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (instanceId == 0)
			throw new ArgumentOutOfRangeException(nameof(instanceId));
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterPet? pet = await LockCharacterPetAsync(unitOfWork, characterId, instanceId, cancellationToken)
			.ConfigureAwait(false);
		if (pet == null)
			throw Error("pet_not_found", "Pet instance does not belong to this character.");
		if (pet.Revision != expectedRevision)
			throw Error("pet_revision_conflict", "Pet instance revision does not match.");
		int deleted = await unitOfWork.ExecuteAsync(
			"DELETE FROM `s9_character_pets` WHERE `instance_id` = @instance AND `character_id` = @character",
			parameters =>
			{
				parameters.AddWithValue("@instance", instanceId);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
		if (deleted != 1)
			throw new MySqlStorageException("Pet delete affected " + deleted + " rows.");
		return pet;
	}

	public static async Task<IReadOnlyList<MySqlCharacterPet>> LoadCharacterPetsAsync(
		MySqlConnectionFactory factory, string accountId, int characterId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlTransaction transaction = connection.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
		MySqlCharacter? character = await ReadCharacterAsync(connection, transaction, accountId, characterId, cancellationToken)
			.ConfigureAwait(false);
		if (character == null)
			throw Error("character_not_found", "Character does not exist on this account.");
		var pets = new List<MySqlCharacterPet>();
		using (MySqlCommand command = new MySqlCommand(
			"SELECT `instance_id`, `character_id`, `slot_index`, `pet_id`, `level`, `exp`, CAST(`attributes` AS CHAR), "
			+ "`revision`, `created_at_utc`, `updated_at_utc` FROM `s9_character_pets` "
			+ "WHERE `character_id` = @character ORDER BY `slot_index`", connection, transaction))
		{
			command.Parameters.AddWithValue("@character", characterId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				pets.Add(MapPet(reader));
		}
		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return pets;
	}

	private static async Task<MySqlCharacterPet> LockCharacterPetAsync(
		MySqlUnitOfWork unitOfWork, int characterId, ulong instanceId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `instance_id`, `character_id`, `slot_index`, `pet_id`, `level`, `exp`, CAST(`attributes` AS CHAR), "
			+ "`revision`, `created_at_utc`, `updated_at_utc` FROM `s9_character_pets` "
			+ "WHERE `instance_id` = @instance AND `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@instance", instanceId);
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapPet(reader);
	}

	private static MySqlCharacterPet MapPet(MySqlDataReader reader)
	{
		return new MySqlCharacterPet(
			reader.GetUInt64(0),
			reader.GetInt32(1),
			Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture),
			reader.GetUInt32(3),
			Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
			reader.GetUInt64(5),
			reader.IsDBNull(6) ? null : reader.GetString(6),
			reader.GetUInt64(7),
			Utc(reader.GetDateTime(8)),
			Utc(reader.GetDateTime(9)));
	}
}
