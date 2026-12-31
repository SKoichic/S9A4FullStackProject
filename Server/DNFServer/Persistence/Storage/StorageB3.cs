using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlAccountWallet(
	string AccountId, string Currency, long Balance, ulong Revision, DateTime UpdatedAtUtc);

internal sealed record MySqlCharacterWallet(
	int CharacterId, string Currency, long Balance, ulong Revision, DateTime UpdatedAtUtc);

internal sealed record MySqlCharacterContainers(
	int CharacterId, int InventoryExpansionStage, int AvatarExpansionStage, int PersonalCargoExpansionStage,
	ulong Revision, DateTime UpdatedAtUtc);

internal sealed record MySqlAccountAssets(
	string AccountId, int CargoCapacity, long CargoGold, ulong Revision, DateTime UpdatedAtUtc);

// One legacy container row projected for the exit reconcile sync.
internal sealed record MySqlContainerRow(int Slot, uint ItemId, int Quantity);

internal sealed record MySqlItemInstance(
	ulong InstanceId, string OwnerType, string OwnerId, string Container, int SlotIndex, uint ItemId,
	int Quantity, string AttributesJson, ulong Revision, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);

internal sealed record MySqlAccountMaterial(
	string AccountId, string MaterialKind, uint MaterialId, long Quantity, ulong Revision, DateTime UpdatedAtUtc);

internal sealed record MySqlAccountSkin(
	string AccountId, uint SkinId, DateTime? ExpiresAtUtc, ulong Revision, DateTime UpdatedAtUtc);

internal sealed record MySqlPremiumContract(
	string AccountId, int ContractType, DateTime? ExpiresAtUtc, ulong Revision, DateTime UpdatedAtUtc);

internal sealed record MySqlCharacterAssetSnapshot(
	MySqlCharacter Character, IReadOnlyDictionary<string, MySqlCharacterWallet> Wallets,
	MySqlCharacterContainers Containers, IReadOnlyList<MySqlItemInstance> Items);

internal sealed record MySqlAccountAssetSnapshot(
	MySqlAccountAssets Assets, IReadOnlyDictionary<string, MySqlAccountWallet> Wallets,
	IReadOnlyList<MySqlItemInstance> CargoItems, IReadOnlyList<MySqlAccountMaterial> Materials,
	IReadOnlyList<MySqlAccountSkin> Skins, IReadOnlyList<MySqlPremiumContract> Premiums);

// B3 owns wallets, containers, item instances, account materials, skins and premium contracts.
// Every mutation is made inside the caller's fenced UoW after locking account/character rows.
internal static partial class MySqlB3Repository
{
	internal const string ItemSequenceScope = "b3.items";
	internal const string ItemSequenceName = "instance";
	internal const string CurrencyCera = "cera";
	internal const string CurrencyHappyToken = "happy_token";
	internal const string CurrencyGold = "gold";
	internal const string ContainerEquipment = "equipment";
	internal const string ContainerInventory = "inventory";
	internal const string ContainerAvatar = "avatar";
	internal const string ContainerPersonalCargo = "personal_cargo";
	internal const string ContainerAccountCargo = "account_cargo";
	internal const long CreationCeraFloor = 1_000_000;
	internal const int CreationAccountCargoCapacity = 0;
	// 个人金库初始 8 格（阶段 0）；账号金库初始未开启（容量 0，需 C305 花费 10 万金创建）。
	internal const int CreationPersonalCargoStage = 0;
	internal const int EquipmentCapacity = 32;
	internal const int InventoryCapacity = 256;
	internal const int AvatarCapacity = 256;
	internal const int MaxQuantity = int.MaxValue;
	internal const int MaxAttributesBytes = 64 * 1024;

	internal static int PersonalCargoCapacity(int expansionStage) => 8 + expansionStage * 16;

	public static async Task InitializeCharacterAssetsAsync(
		MySqlUnitOfWork unitOfWork, MySqlCharacter character, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (character == null)
			throw new ArgumentNullException(nameof(character));
		await LockActiveAccountAsync(unitOfWork, character.AccountId, cancellationToken).ConfigureAwait(false);
		await InitializeCharacterAssetRowsAsync(unitOfWork, character, true, cancellationToken).ConfigureAwait(false);
	}

	// A certified legacy completion must not mint a second creation allowance
	// for an account that already has wallets or equipment. The caller has
	// already locked the account/character and verified the missing batch.
	internal static async Task InitializeLegacyCharacterAssetsAsync(
		MySqlUnitOfWork unitOfWork, MySqlCharacter character, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (character == null)
			throw new ArgumentNullException(nameof(character));
		await InitializeCharacterAssetRowsAsync(unitOfWork, character, false, cancellationToken).ConfigureAwait(false);
	}

	private static async Task InitializeCharacterAssetRowsAsync(
		MySqlUnitOfWork unitOfWork, MySqlCharacter character, bool grantCreationAllowance,
		CancellationToken cancellationToken)
	{
		// Account assets and the cera floor are account-scoped and survive character deletion.
		MySqlAccountAssets assets = await LockAccountAssetsAsync(unitOfWork, character.AccountId, cancellationToken)
			.ConfigureAwait(false);
		if (assets == null)
		{
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_account_assets` (`account_id`, `cargo_capacity`, `cargo_gold`, `revision`, "
				+ "`updated_at_utc`) VALUES (@account, @capacity, 0, 1, UTC_TIMESTAMP(6))", parameters =>
				{
					parameters.AddWithValue("@account", character.AccountId);
					parameters.AddWithValue("@capacity", CreationAccountCargoCapacity);
				}, cancellationToken).ConfigureAwait(false);
		}
		else if (grantCreationAllowance && assets.CargoCapacity < CreationAccountCargoCapacity)
		{
			await unitOfWork.ExecuteAsync(
				"UPDATE `s9_account_assets` SET `cargo_capacity` = @capacity, `revision` = `revision` + 1, "
				+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `account_id` = @account", parameters =>
				{
					parameters.AddWithValue("@capacity", CreationAccountCargoCapacity);
					parameters.AddWithValue("@account", character.AccountId);
				}, cancellationToken).ConfigureAwait(false);
		}
		MySqlAccountWallet cera = await LockAccountWalletAsync(unitOfWork, character.AccountId, CurrencyCera, cancellationToken)
			.ConfigureAwait(false);
		if (cera == null)
		{
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_account_wallets` (`account_id`, `currency`, `balance`, `revision`, `updated_at_utc`) "
				+ "VALUES (@account, @currency, @balance, 1, UTC_TIMESTAMP(6))", parameters =>
				{
					parameters.AddWithValue("@account", character.AccountId);
					parameters.AddWithValue("@currency", CurrencyCera);
					parameters.AddWithValue("@balance", CreationCeraFloor);
				}, cancellationToken).ConfigureAwait(false);
		}
		else if (grantCreationAllowance && cera.Balance < CreationCeraFloor)
		{
			await unitOfWork.ExecuteAsync(
				"UPDATE `s9_account_wallets` SET `balance` = @balance, `revision` = `revision` + 1, "
				+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `account_id` = @account AND `currency` = @currency",
				parameters =>
				{
					parameters.AddWithValue("@balance", CreationCeraFloor);
					parameters.AddWithValue("@account", character.AccountId);
					parameters.AddWithValue("@currency", CurrencyCera);
				}, cancellationToken).ConfigureAwait(false);
		}
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_character_wallets` (`character_id`, `currency`, `balance`, `revision`, `updated_at_utc`) "
			+ "VALUES (@character, @currency, 0, 1, UTC_TIMESTAMP(6))", parameters =>
			{
				parameters.AddWithValue("@character", character.CharacterId);
				parameters.AddWithValue("@currency", CurrencyGold);
			}, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_character_containers` (`character_id`, `inventory_expansion_stage`, "
			+ "`avatar_expansion_stage`, `personal_cargo_expansion_stage`, `revision`, `updated_at_utc`) "
			+ "VALUES (@character, 0, 0, @cargo, 1, UTC_TIMESTAMP(6))", parameters =>
			{
				parameters.AddWithValue("@character", character.CharacterId);
				parameters.AddWithValue("@cargo", CreationPersonalCargoStage);
			}, cancellationToken).ConfigureAwait(false);
		foreach (var equipment in CharStore.NewCharacterEquipment(character.Job, (byte)character.GrowType))
		{
			if (equipment.EquipSlot < 0 || equipment.EquipSlot >= EquipmentCapacity || equipment.ItemId == 0)
				throw new InvalidDataException("Creation equipment is outside the supported container range.");
			await InsertCharacterItemAsync(unitOfWork, character.CharacterId, ContainerEquipment, equipment.EquipSlot,
				equipment.ItemId, 1, null, cancellationToken).ConfigureAwait(false);
		}
	}

	public static async Task<MySqlCharacterAssetSnapshot> LoadCharacterAssetsAsync(
		MySqlConnectionFactory factory, string accountId, int characterId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
		MySqlCharacter character = await ReadCharacterAsync(connection, transaction, accountId, characterId, cancellationToken)
			.ConfigureAwait(false);
		if (character == null)
			throw Error("character_not_found", "Character does not exist on this account.");
		MySqlCharacterContainers containers;
		using (MySqlCommand command = new MySqlCommand(
			"SELECT `character_id`, `inventory_expansion_stage`, `avatar_expansion_stage`, "
			+ "`personal_cargo_expansion_stage`, `revision`, `updated_at_utc` FROM `s9_character_containers` "
			+ "WHERE `character_id` = @character", connection, transaction))
		{
			command.Parameters.AddWithValue("@character", characterId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				throw Error("character_assets_incomplete", "Character containers have not been initialized for B3.");
			containers = MapContainers(reader);
		}
		IReadOnlyDictionary<string, MySqlCharacterWallet> wallets =
			await ReadCharacterWalletsAsync(connection, transaction, characterId, cancellationToken).ConfigureAwait(false);
		if (!wallets.ContainsKey(CurrencyGold))
			throw Error("character_assets_incomplete", "Character wallet has not been initialized for B3.");
		IReadOnlyList<MySqlItemInstance> items =
			await ReadCharacterItemsAsync(connection, transaction, characterId, cancellationToken).ConfigureAwait(false);
		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return new MySqlCharacterAssetSnapshot(character, wallets, containers, items);
	}

	public static async Task<MySqlAccountAssetSnapshot> LoadAccountAssetsAsync(
		MySqlConnectionFactory factory, string accountId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
		MySqlAccountAssets assetsRow;
		using (MySqlCommand assets = new MySqlCommand(
			"SELECT `account_id`, `cargo_capacity`, `cargo_gold`, `revision`, `updated_at_utc` "
			+ "FROM `s9_account_assets` WHERE `account_id` = @account", connection, transaction))
		{
			assets.Parameters.AddWithValue("@account", accountId);
			using MySqlDataReader reader = await assets.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				throw Error("account_assets_incomplete", "Account assets have not been initialized for B3.");
			assetsRow = MapAccountAssets(reader);
		}
		IReadOnlyDictionary<string, MySqlAccountWallet> wallets =
			await ReadAccountWalletsAsync(connection, transaction, accountId, cancellationToken).ConfigureAwait(false);
		IReadOnlyList<MySqlItemInstance> cargo =
			await ReadAccountItemsAsync(connection, transaction, accountId, cancellationToken).ConfigureAwait(false);
		IReadOnlyList<MySqlAccountMaterial> materials =
			await ReadAccountMaterialsAsync(connection, transaction, accountId, cancellationToken).ConfigureAwait(false);
		IReadOnlyList<MySqlAccountSkin> skins =
			await ReadAccountSkinsAsync(connection, transaction, accountId, cancellationToken).ConfigureAwait(false);
		IReadOnlyList<MySqlPremiumContract> premiums =
			await ReadPremiumContractsAsync(connection, transaction, accountId, cancellationToken).ConfigureAwait(false);
		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return new MySqlAccountAssetSnapshot(assetsRow, wallets, cargo, materials, skins, premiums);
	}

	public static async Task<MySqlAccountWallet> AdjustAccountWalletAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string currency, long delta, ulong expectedRevision,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateAccountCurrency(currency);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlAccountWallet wallet = await LockAccountWalletAsync(unitOfWork, accountId, currency, cancellationToken)
			.ConfigureAwait(false);
		if (wallet == null)
			throw Error("wallet_not_found", "Account wallet does not exist.");
		if (wallet.Revision != expectedRevision)
			throw Error("wallet_revision_conflict", "Account wallet revision does not match.");
		long next = checked(wallet.Balance + delta);
		if (next < 0 || next > int.MaxValue)
			throw Error("wallet_balance_out_of_range", "Account wallet balance is outside 0-2147483647.");
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_account_wallets` SET `balance` = @balance, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `account_id` = @account AND `currency` = @currency",
			parameters =>
			{
				parameters.AddWithValue("@balance", next);
				parameters.AddWithValue("@account", accountId);
				parameters.AddWithValue("@currency", currency);
			}, cancellationToken).ConfigureAwait(false);
		return await LockAccountWalletAsync(unitOfWork, accountId, currency, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlCharacterWallet> AdjustGoldAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, long delta, ulong expectedRevision,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterWallet wallet = await LockCharacterWalletAsync(unitOfWork, characterId, CurrencyGold, cancellationToken)
			.ConfigureAwait(false);
		if (wallet == null)
			throw Error("wallet_not_found", "Character wallet does not exist.");
		if (wallet.Revision != expectedRevision)
			throw Error("wallet_revision_conflict", "Character wallet revision does not match.");
		long next = checked(wallet.Balance + delta);
		if (next < 0 || next > int.MaxValue)
			throw Error("wallet_balance_out_of_range", "Character gold balance is outside 0-2147483647.");
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_wallets` SET `balance` = @balance, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character AND `currency` = @currency",
			parameters =>
			{
				parameters.AddWithValue("@balance", next);
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@currency", CurrencyGold);
			}, cancellationToken).ConfigureAwait(false);
		return await LockCharacterWalletAsync(unitOfWork, characterId, CurrencyGold, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlAccountAssets> AdjustAccountCargoGoldAsync(
		MySqlUnitOfWork unitOfWork, string accountId, long delta, ulong expectedRevision,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlAccountAssets assets = await LockAccountAssetsAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		if (assets == null)
			throw Error("account_assets_incomplete", "Account assets have not been initialized for B3.");
		if (assets.Revision != expectedRevision)
			throw Error("assets_revision_conflict", "Account assets revision does not match.");
		long next = checked(assets.CargoGold + delta);
		if (next < 0 || next > int.MaxValue)
			throw Error("wallet_balance_out_of_range", "Account cargo gold is outside 0-2147483647.");
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_account_assets` SET `cargo_gold` = @gold, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `account_id` = @account", parameters =>
			{
				parameters.AddWithValue("@gold", next);
				parameters.AddWithValue("@account", accountId);
			}, cancellationToken).ConfigureAwait(false);
		return await LockAccountAssetsAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlCharacterContainers> SetContainerStagesAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, ulong expectedRevision,
		int inventoryStage, int avatarStage, int personalCargoStage, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (inventoryStage is < 0 or > 64 || avatarStage is < 0 or > 64 || personalCargoStage is < 0 or > 64)
			throw Error("container_stage_invalid", "Container expansion stage must be 0-64.");
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterContainers containers = await LockContainersAsync(unitOfWork, characterId, cancellationToken)
			.ConfigureAwait(false);
		if (containers == null)
			throw Error("character_assets_incomplete", "Character containers have not been initialized for B3.");
		if (containers.Revision != expectedRevision)
			throw Error("container_revision_conflict", "Character containers revision does not match.");
		int personalCapacity = PersonalCargoCapacity(personalCargoStage);
		using (MySqlCommand occupied = unitOfWork.CreateCommand(
			"SELECT COALESCE(MAX(`slot_index`), -1) FROM `s9_character_items` "
			+ "WHERE `character_id` = @character AND `container` = @container"))
		{
			occupied.Parameters.AddWithValue("@character", characterId);
			occupied.Parameters.AddWithValue("@container", ContainerPersonalCargo);
			long max = Convert.ToInt64(await occupied.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
				CultureInfo.InvariantCulture);
			if (max >= personalCapacity)
				throw Error("container_occupied", "Personal cargo still contains an item beyond the new capacity.");
		}
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_containers` SET `inventory_expansion_stage` = @inventory, "
			+ "`avatar_expansion_stage` = @avatar, `personal_cargo_expansion_stage` = @cargo, "
			+ "`revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) WHERE `character_id` = @character",
			parameters =>
			{
				parameters.AddWithValue("@inventory", inventoryStage);
				parameters.AddWithValue("@avatar", avatarStage);
				parameters.AddWithValue("@cargo", personalCargoStage);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
		return await LockContainersAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlItemInstance> AddCharacterItemAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, string container, int slotIndex,
		uint itemId, int quantity = 1, string attributesJson = null, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		ValidateItemInput(container, slotIndex, itemId, quantity, attributesJson);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlCharacterContainers containers = await LockContainersAsync(unitOfWork, characterId, cancellationToken)
			.ConfigureAwait(false);
		if (containers == null)
			throw Error("character_assets_incomplete", "Character containers have not been initialized for B3.");
		ValidateCharacterSlot(containers, container, slotIndex);
		await EnsureCharacterSlotFreeAsync(unitOfWork, characterId, container, slotIndex, 0, cancellationToken)
			.ConfigureAwait(false);
		return await InsertCharacterItemAsync(unitOfWork, characterId, container, slotIndex, itemId, quantity,
			attributesJson, cancellationToken).ConfigureAwait(false);
	}

	internal static async Task<MySqlItemInstance> AdjustInventoryQuantityAsync(
		MySqlUnitOfWork uow, string accountId, int characterId, ulong instanceId, ulong expectedRevision,
		int delta, CancellationToken ct = default)
	{
		await LockActiveAccountAsync(uow, accountId, ct).ConfigureAwait(false);
		await LockCharacterAsync(uow, accountId, characterId, ct).ConfigureAwait(false);
		var item = await LockCharacterItemAsync(uow, characterId, instanceId, ct).ConfigureAwait(false);
		if (item == null || item.Container != ContainerInventory)
			throw Error("item_not_found", "Inventory item does not belong to this character.");
		if (item.Revision != expectedRevision)
			throw Error("item_revision_conflict", "Item instance revision does not match.");
		long quantity = (long)item.Quantity + delta;
		if (quantity is < 1 or > MaxQuantity)
			throw Error("item_quantity_invalid", "Inventory quantity is outside the supported range.");
		if (delta == 0) return item;
		await uow.ExecuteAsync("UPDATE `s9_character_items` SET `quantity` = @qty, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `instance_id` = @instance AND `character_id` = @character", p =>
			{
				p.AddWithValue("@qty", quantity);
				p.AddWithValue("@instance", instanceId);
				p.AddWithValue("@character", characterId);
			}, ct).ConfigureAwait(false);
		return await LockCharacterItemAsync(uow, characterId, instanceId, ct).ConfigureAwait(false);
	}

	public static async Task<MySqlItemInstance> MoveCharacterItemAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, ulong instanceId, ulong expectedRevision,
		string targetContainer, int targetSlot, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (instanceId == 0)
			throw new ArgumentOutOfRangeException(nameof(instanceId));
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlItemInstance item = await LockCharacterItemAsync(unitOfWork, characterId, instanceId, cancellationToken)
			.ConfigureAwait(false);
		if (item == null)
			throw Error("item_not_found", "Item instance does not belong to this character.");
		if (item.Revision != expectedRevision)
			throw Error("item_revision_conflict", "Item instance revision does not match.");
		ValidateContainer(targetContainer);
		MySqlCharacterContainers containers = await LockContainersAsync(unitOfWork, characterId, cancellationToken)
			.ConfigureAwait(false);
		ValidateCharacterSlot(containers, targetContainer, targetSlot);
		if (item.Container == targetContainer && item.SlotIndex == targetSlot)
			return item;
		await EnsureCharacterSlotFreeAsync(unitOfWork, characterId, targetContainer, targetSlot, instanceId, cancellationToken)
			.ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_items` SET `container` = @container, `slot_index` = @slot, "
			+ "`revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) "
			+ "WHERE `instance_id` = @instance AND `character_id` = @character", parameters =>
			{
				parameters.AddWithValue("@container", targetContainer);
				parameters.AddWithValue("@slot", targetSlot);
				parameters.AddWithValue("@instance", instanceId);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
		return await LockCharacterItemAsync(unitOfWork, characterId, instanceId, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlItemInstance> RemoveCharacterItemAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, ulong instanceId, ulong expectedRevision,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (instanceId == 0)
			throw new ArgumentOutOfRangeException(nameof(instanceId));
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlItemInstance item = await LockCharacterItemAsync(unitOfWork, characterId, instanceId, cancellationToken)
			.ConfigureAwait(false);
		if (item == null)
			throw Error("item_not_found", "Item instance does not belong to this character.");
		if (item.Revision != expectedRevision)
			throw Error("item_revision_conflict", "Item instance revision does not match.");
		int deleted = await unitOfWork.ExecuteAsync(
			"DELETE FROM `s9_character_items` WHERE `instance_id` = @instance AND `character_id` = @character",
			parameters =>
			{
				parameters.AddWithValue("@instance", instanceId);
				parameters.AddWithValue("@character", characterId);
			}, cancellationToken).ConfigureAwait(false);
		if (deleted != 1)
			throw new MySqlStorageException("Item delete affected " + deleted + " rows.");
		return item;
	}

	public static async Task<MySqlItemInstance> AddAccountItemAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string container, int slotIndex, uint itemId,
		int quantity = 1, string attributesJson = null, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (!string.Equals(container, ContainerAccountCargo, StringComparison.Ordinal))
			throw Error("container_invalid", "Only account cargo is available for account items.");
		if (slotIndex < 0)
			throw new ArgumentOutOfRangeException(nameof(slotIndex));
		ValidateItemValues(itemId, quantity, attributesJson);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlAccountAssets assets = await LockAccountAssetsAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		if (assets == null)
			throw Error("account_assets_incomplete", "Account assets have not been initialized for B3.");
		if (slotIndex < 0 || slotIndex >= assets.CargoCapacity)
			throw Error("slot_out_of_range", "Account cargo slot is outside the capacity.");
		await EnsureAccountSlotFreeAsync(unitOfWork, accountId, container, slotIndex, 0, cancellationToken)
			.ConfigureAwait(false);
		ulong instanceId = await AllocateInstanceIdAsync(unitOfWork, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_account_items` (`instance_id`, `account_id`, `container`, `slot_index`, `item_id`, "
			+ "`quantity`, `attributes`, `revision`, `created_at_utc`, `updated_at_utc`) VALUES (@instance, "
			+ "@account, @container, @slot, @item, @quantity, @attributes, 1, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))",
			parameters =>
			{
				parameters.AddWithValue("@instance", instanceId);
				parameters.AddWithValue("@account", accountId);
				parameters.AddWithValue("@container", container);
				parameters.AddWithValue("@slot", slotIndex);
				parameters.AddWithValue("@item", itemId);
				parameters.AddWithValue("@quantity", quantity);
				AddAttributesParameter(parameters, attributesJson);
			}, cancellationToken).ConfigureAwait(false);
		return await LockAccountItemAsync(unitOfWork, accountId, instanceId, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlAccountMaterial> AdjustAccountMaterialAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string materialKind, uint materialId, long delta,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (materialKind is not ("cube" or "soul" or "fixed"))
			throw Error("material_kind_invalid", "Account material kind is not supported.");
		if (materialId == 0)
			throw new ArgumentOutOfRangeException(nameof(materialId));
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlAccountMaterial material = await LockAccountMaterialAsync(unitOfWork, accountId, materialKind, materialId,
			cancellationToken).ConfigureAwait(false);
		long current = material?.Quantity ?? 0;
		if (material == null && delta < 0)
			throw Error("material_insufficient", "Account material does not exist.");
		long next;
		try { next = checked(current + delta); }
		catch (OverflowException) { throw Error("material_balance_out_of_range", "Account material overflowed."); }
		if (next < 0)
			throw Error("material_insufficient", "Account material balance cannot become negative.");
		if (material == null)
		{
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_account_materials` (`account_id`, `material_kind`, `material_id`, `quantity`, "
				+ "`revision`, `updated_at_utc`) VALUES (@account, @kind, @material, @quantity, 1, UTC_TIMESTAMP(6))",
				parameters =>
				{
					parameters.AddWithValue("@account", accountId);
					parameters.AddWithValue("@kind", materialKind);
					parameters.AddWithValue("@material", materialId);
					parameters.AddWithValue("@quantity", next);
				}, cancellationToken).ConfigureAwait(false);
		}
		else
		{
			await unitOfWork.ExecuteAsync(
				"UPDATE `s9_account_materials` SET `quantity` = @quantity, `revision` = `revision` + 1, "
				+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `account_id` = @account AND `material_kind` = @kind "
				+ "AND `material_id` = @material", parameters =>
				{
					parameters.AddWithValue("@quantity", next);
					parameters.AddWithValue("@account", accountId);
					parameters.AddWithValue("@kind", materialKind);
					parameters.AddWithValue("@material", materialId);
				}, cancellationToken).ConfigureAwait(false);
		}
		return await LockAccountMaterialAsync(unitOfWork, accountId, materialKind, materialId, cancellationToken)
			.ConfigureAwait(false);
	}

	// 绝对写入口：把账号级材料（小晶块/灵魂，AccountCubes 镜像）按当前余额落到
	// s9_account_materials。0 余额不建行，已有行改为 0 时保留行并更新修订。
	internal static async Task SetAccountMaterialAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string materialKind, uint materialId, long quantity,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		if (materialKind is not ("cube" or "soul" or "fixed"))
			throw Error("material_kind_invalid", "Account material kind is not supported.");
		if (materialId == 0)
			throw new ArgumentOutOfRangeException(nameof(materialId));
		if (quantity < 0)
			throw new ArgumentOutOfRangeException(nameof(quantity));
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlAccountMaterial material = await LockAccountMaterialAsync(unitOfWork, accountId, materialKind, materialId,
			cancellationToken).ConfigureAwait(false);
		if (material == null)
		{
			if (quantity == 0) return;
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_account_materials` (`account_id`, `material_kind`, `material_id`, `quantity`, "
				+ "`revision`, `updated_at_utc`) VALUES (@account, @kind, @material, @quantity, 1, UTC_TIMESTAMP(6))",
				parameters =>
				{
					parameters.AddWithValue("@account", accountId);
					parameters.AddWithValue("@kind", materialKind);
					parameters.AddWithValue("@material", materialId);
					parameters.AddWithValue("@quantity", quantity);
				}, cancellationToken).ConfigureAwait(false);
		}
		else if (material.Quantity != quantity)
		{
			await unitOfWork.ExecuteAsync(
				"UPDATE `s9_account_materials` SET `quantity` = @quantity, `revision` = `revision` + 1, "
				+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `account_id` = @account AND `material_kind` = @kind "
				+ "AND `material_id` = @material", parameters =>
				{
					parameters.AddWithValue("@quantity", quantity);
					parameters.AddWithValue("@account", accountId);
					parameters.AddWithValue("@kind", materialKind);
					parameters.AddWithValue("@material", materialId);
				}, cancellationToken).ConfigureAwait(false);
		}
	}

	// 只改账号金库容量（保留仓库金币与物品），供金库升级/商城购买容量等直写命令使用。
	internal static async Task SetAccountCargoCapacityAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int capacity, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (capacity < 0 || capacity > 65535)
			throw Error("account_cargo_invalid", "Account cargo capacity is out of range.");
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlAccountAssets assets = await LockAccountAssetsAsync(unitOfWork, accountId, cancellationToken)
			.ConfigureAwait(false);
		if (assets.CargoCapacity == capacity) return;
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_account_assets` SET `cargo_capacity` = @capacity, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `account_id` = @account", parameters =>
			{
				parameters.AddWithValue("@capacity", capacity);
				parameters.AddWithValue("@account", accountId);
			}, cancellationToken).ConfigureAwait(false);
	}

	// 只改账号金库金币（C307/C308 存取金币直写命令用），保留容量与仓库物品。
	internal static async Task SetAccountCargoGoldAsync(
		MySqlUnitOfWork unitOfWork, string accountId, long gold, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (gold < 0) throw Error("account_cargo_invalid", "Account cargo gold cannot be negative.");
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlAccountAssets assets = await LockAccountAssetsAsync(unitOfWork, accountId, cancellationToken)
			.ConfigureAwait(false);
		if (assets.CargoGold == gold) return;
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_account_assets` SET `cargo_gold` = @gold, `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `account_id` = @account", parameters =>
			{
				parameters.AddWithValue("@gold", gold);
				parameters.AddWithValue("@account", accountId);
			}, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlPremiumContract> SetPremiumContractAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int contractType, DateTime? expiresAtUtc,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (contractType is < 1 or > short.MaxValue)
			throw new ArgumentOutOfRangeException(nameof(contractType));
		DateTime? expires = expiresAtUtc.HasValue ? DateTime.SpecifyKind(expiresAtUtc.Value, DateTimeKind.Utc) : null;
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlPremiumContract existing = await LockPremiumAsync(unitOfWork, accountId, contractType, cancellationToken)
			.ConfigureAwait(false);
		if (existing == null)
		{
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_premium_contracts` (`account_id`, `contract_type`, `expires_at_utc`, `revision`, "
				+ "`updated_at_utc`) VALUES (@account, @type, @expires, 1, UTC_TIMESTAMP(6))", parameters =>
				{
					parameters.AddWithValue("@account", accountId);
					parameters.AddWithValue("@type", contractType);
					parameters.AddWithValue("@expires", expires.HasValue ? (object)expires.Value : DBNull.Value);
				}, cancellationToken).ConfigureAwait(false);
		}
		else
		{
			await unitOfWork.ExecuteAsync(
				"UPDATE `s9_premium_contracts` SET `expires_at_utc` = @expires, `revision` = `revision` + 1, "
				+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `account_id` = @account AND `contract_type` = @type",
				parameters =>
				{
					parameters.AddWithValue("@expires", expires.HasValue ? (object)expires.Value : DBNull.Value);
					parameters.AddWithValue("@account", accountId);
					parameters.AddWithValue("@type", contractType);
				}, cancellationToken).ConfigureAwait(false);
		}
		return await LockPremiumAsync(unitOfWork, accountId, contractType, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlAccountSkin> SetAccountSkinAsync(
		MySqlUnitOfWork unitOfWork, string accountId, uint skinId, DateTime? expiresAtUtc,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (skinId == 0)
			throw new ArgumentOutOfRangeException(nameof(skinId));
		DateTime? expires = expiresAtUtc.HasValue ? DateTime.SpecifyKind(expiresAtUtc.Value, DateTimeKind.Utc) : null;
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlAccountSkin existing = await LockSkinAsync(unitOfWork, accountId, skinId, cancellationToken).ConfigureAwait(false);
		if (existing == null)
		{
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_account_skins` (`account_id`, `skin_id`, `expires_at_utc`, `revision`, "
				+ "`updated_at_utc`) VALUES (@account, @skin, @expires, 1, UTC_TIMESTAMP(6))", parameters =>
				{
					parameters.AddWithValue("@account", accountId);
					parameters.AddWithValue("@skin", skinId);
					parameters.AddWithValue("@expires", expires.HasValue ? (object)expires.Value : DBNull.Value);
				}, cancellationToken).ConfigureAwait(false);
		}
		else
		{
			await unitOfWork.ExecuteAsync(
				"UPDATE `s9_account_skins` SET `expires_at_utc` = @expires, `revision` = `revision` + 1, "
				+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `account_id` = @account AND `skin_id` = @skin",
				parameters =>
				{
					parameters.AddWithValue("@expires", expires.HasValue ? (object)expires.Value : DBNull.Value);
					parameters.AddWithValue("@account", accountId);
					parameters.AddWithValue("@skin", skinId);
				}, cancellationToken).ConfigureAwait(false);
		}
		return await LockSkinAsync(unitOfWork, accountId, skinId, cancellationToken).ConfigureAwait(false);
	}

	private static async Task<MySqlItemInstance> InsertCharacterItemAsync(
		MySqlUnitOfWork unitOfWork, int characterId, string container, int slotIndex, uint itemId, int quantity,
		string attributesJson, CancellationToken cancellationToken)
	{
		ulong instanceId = await AllocateInstanceIdAsync(unitOfWork, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_character_items` (`instance_id`, `character_id`, `container`, `slot_index`, `item_id`, "
			+ "`quantity`, `attributes`, `revision`, `created_at_utc`, `updated_at_utc`) VALUES (@instance, "
			+ "@character, @container, @slot, @item, @quantity, @attributes, 1, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))",
			parameters =>
			{
				parameters.AddWithValue("@instance", instanceId);
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@container", container);
				parameters.AddWithValue("@slot", slotIndex);
				parameters.AddWithValue("@item", itemId);
				parameters.AddWithValue("@quantity", quantity);
				AddAttributesParameter(parameters, attributesJson);
			}, cancellationToken).ConfigureAwait(false);
		return await LockCharacterItemAsync(unitOfWork, characterId, instanceId, cancellationToken).ConfigureAwait(false);
	}

	private static async Task<ulong> AllocateInstanceIdAsync(MySqlUnitOfWork unitOfWork, CancellationToken cancellationToken)
	{
		long id = await MySqlSequences.AllocateOneAsync(unitOfWork, ItemSequenceScope, ItemSequenceName,
			long.MaxValue - 1, cancellationToken).ConfigureAwait(false);
		return checked((ulong)id);
	}

	private static void ValidateItemInput(string container, int slotIndex, uint itemId, int quantity, string attributesJson)
	{
		ValidateContainer(container);
		if (slotIndex < 0)
			throw new ArgumentOutOfRangeException(nameof(slotIndex));
		ValidateItemValues(itemId, quantity, attributesJson);
	}

	private static void ValidateItemValues(uint itemId, int quantity, string attributesJson)
	{
		if (itemId == 0)
			throw new ArgumentOutOfRangeException(nameof(itemId), "itemId must be positive.");
		if (quantity < 1 || quantity > MaxQuantity)
			throw new ArgumentOutOfRangeException(nameof(quantity));
		if (attributesJson != null)
		{
			if (System.Text.Encoding.UTF8.GetByteCount(attributesJson) > MaxAttributesBytes)
				throw Error("item_attributes_invalid", "Item attributes are too large.");
			try
			{
				using JsonDocument parsed = JsonDocument.Parse(attributesJson);
				if (parsed.RootElement.ValueKind != JsonValueKind.Object)
					throw Error("item_attributes_invalid", "Item attributes must be a JSON object.");
			}
			catch (JsonException)
			{
				throw Error("item_attributes_invalid", "Item attributes are not valid JSON.");
			}
		}
	}

	private static void ValidateContainer(string container)
	{
		if (container is not (ContainerEquipment or ContainerInventory or ContainerAvatar or ContainerPersonalCargo))
			throw Error("container_invalid", "Character item container is not supported.");
	}

	private static void ValidateCharacterSlot(MySqlCharacterContainers containers, string container, int slotIndex)
	{
		int capacity = container switch
		{
			ContainerEquipment => EquipmentCapacity,
			ContainerInventory => InventoryCapacity,
			ContainerAvatar => AvatarCapacity,
			ContainerPersonalCargo => PersonalCargoCapacity(containers.PersonalCargoExpansionStage),
			_ => 0
		};
		if (slotIndex < 0 || slotIndex >= capacity)
			throw Error("slot_out_of_range", "Character item slot is outside the container capacity.");
	}

	private static void ValidateAccountCurrency(string currency)
	{
		if (currency is not (CurrencyCera or CurrencyHappyToken))
			throw Error("currency_invalid", "Account currency is not supported.");
	}

	private static void ValidateCharacterId(int characterId)
	{
		if (characterId < 1 || characterId > MySqlIdentityRules.MaxCharacterId)
			throw new ArgumentOutOfRangeException(nameof(characterId), "characterId must be 1-65535.");
	}

	private static void AddAttributesParameter(MySqlParameterCollection parameters, string attributesJson)
	{
		parameters.AddWithValue("@attributes", attributesJson == null ? DBNull.Value : (object)attributesJson);
	}

	private static async Task EnsureCharacterSlotFreeAsync(
		MySqlUnitOfWork unitOfWork, int characterId, string container, int slot, ulong ignoreInstance,
		CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `instance_id` FROM `s9_character_items` WHERE `character_id` = @character "
			+ "AND `container` = @container AND `slot_index` = @slot FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		command.Parameters.AddWithValue("@container", container);
		command.Parameters.AddWithValue("@slot", slot);
		object value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		if (value != null && value != DBNull.Value && Convert.ToUInt64(value, CultureInfo.InvariantCulture) != ignoreInstance)
			throw Error("slot_occupied", "Character item slot is already occupied.");
	}

	private static async Task EnsureAccountSlotFreeAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string container, int slot, ulong ignoreInstance,
		CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `instance_id` FROM `s9_account_items` WHERE `account_id` = @account "
			+ "AND `container` = @container AND `slot_index` = @slot FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		command.Parameters.AddWithValue("@container", container);
		command.Parameters.AddWithValue("@slot", slot);
		object value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		if (value != null && value != DBNull.Value && Convert.ToUInt64(value, CultureInfo.InvariantCulture) != ignoreInstance)
			throw Error("slot_occupied", "Account item slot is already occupied.");
	}

	internal static async Task<MySqlCharacterWallet> LockCharacterWalletAsync(
		MySqlUnitOfWork unitOfWork, int characterId, string currency, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `currency`, `balance`, `revision`, `updated_at_utc` "
			+ "FROM `s9_character_wallets` WHERE `character_id` = @character AND `currency` = @currency FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		command.Parameters.AddWithValue("@currency", currency);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlCharacterWallet(reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2),
			reader.GetUInt64(3), Utc(reader.GetDateTime(4)));
	}

	internal static async Task<MySqlAccountWallet> LockAccountWalletAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string currency, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id`, `currency`, `balance`, `revision`, `updated_at_utc` FROM `s9_account_wallets` "
			+ "WHERE `account_id` = @account AND `currency` = @currency FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		command.Parameters.AddWithValue("@currency", currency);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlAccountWallet(reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
			reader.GetUInt64(3), Utc(reader.GetDateTime(4)));
	}

	internal static async Task<MySqlCharacterContainers> LockContainersAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `inventory_expansion_stage`, `avatar_expansion_stage`, "
			+ "`personal_cargo_expansion_stage`, `revision`, `updated_at_utc` FROM `s9_character_containers` "
			+ "WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapContainers(reader);
	}

	private static async Task<MySqlAccountAssets> LockAccountAssetsAsync(
		MySqlUnitOfWork unitOfWork, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id`, `cargo_capacity`, `cargo_gold`, `revision`, `updated_at_utc` "
			+ "FROM `s9_account_assets` WHERE `account_id` = @account FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapAccountAssets(reader);
	}

	private static async Task<MySqlItemInstance> LockCharacterItemAsync(
		MySqlUnitOfWork unitOfWork, int characterId, ulong instanceId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `instance_id`, 'character', CAST(`character_id` AS CHAR), `container`, `slot_index`, `item_id`, `quantity`, "
			+ "CAST(`attributes` AS CHAR), `revision`, `created_at_utc`, `updated_at_utc` FROM `s9_character_items` "
			+ "WHERE `instance_id` = @instance AND `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@instance", instanceId);
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapItem(reader);
	}

	private static async Task<MySqlItemInstance> LockAccountItemAsync(
		MySqlUnitOfWork unitOfWork, string accountId, ulong instanceId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `instance_id`, 'account', `account_id`, `container`, `slot_index`, `item_id`, `quantity`, "
			+ "CAST(`attributes` AS CHAR), `revision`, `created_at_utc`, `updated_at_utc` FROM `s9_account_items` "
			+ "WHERE `instance_id` = @instance AND `account_id` = @account FOR UPDATE");
		command.Parameters.AddWithValue("@instance", instanceId);
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapItem(reader);
	}

	private static async Task<MySqlAccountMaterial> LockAccountMaterialAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string kind, uint materialId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id`, `material_kind`, `material_id`, `quantity`, `revision`, `updated_at_utc` "
			+ "FROM `s9_account_materials` WHERE `account_id` = @account AND `material_kind` = @kind "
			+ "AND `material_id` = @material FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		command.Parameters.AddWithValue("@kind", kind);
		command.Parameters.AddWithValue("@material", materialId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlAccountMaterial(reader.GetString(0), reader.GetString(1), reader.GetUInt32(2),
			reader.GetInt64(3), reader.GetUInt64(4), Utc(reader.GetDateTime(5)));
	}

	private static async Task<MySqlPremiumContract> LockPremiumAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int contractType, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id`, `contract_type`, `expires_at_utc`, `revision`, `updated_at_utc` "
			+ "FROM `s9_premium_contracts` WHERE `account_id` = @account AND `contract_type` = @type FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		command.Parameters.AddWithValue("@type", contractType);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlPremiumContract(reader.GetString(0), reader.GetInt32(1),
			reader.IsDBNull(2) ? null : Utc(reader.GetDateTime(2)), reader.GetUInt64(3), Utc(reader.GetDateTime(4)));
	}

	private static async Task<MySqlAccountSkin> LockSkinAsync(
		MySqlUnitOfWork unitOfWork, string accountId, uint skinId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id`, `skin_id`, `expires_at_utc`, `revision`, `updated_at_utc` FROM `s9_account_skins` "
			+ "WHERE `account_id` = @account AND `skin_id` = @skin FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		command.Parameters.AddWithValue("@skin", skinId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlAccountSkin(reader.GetString(0), reader.GetUInt32(1),
			reader.IsDBNull(2) ? null : Utc(reader.GetDateTime(2)), reader.GetUInt64(3), Utc(reader.GetDateTime(4)));
	}

	private static async Task<MySqlAccount> LockActiveAccountAsync(
		MySqlUnitOfWork unitOfWork, string accountId, CancellationToken cancellationToken)
	{
		accountId = MySqlIdentityRules.AccountId(accountId);
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id`, `created_at_utc`, `updated_at_utc`, `password_hash`, `status`, `revision` "
			+ "FROM `s9_accounts` WHERE `account_id` = @account FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			throw Error("account_not_found", "Account does not exist.");
		MySqlAccount account = new MySqlAccount(reader.GetString(0), Utc(reader.GetDateTime(1)),
			Utc(reader.GetDateTime(2)), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4),
			reader.GetUInt64(5));
		if (!string.Equals(account.Status, "active", StringComparison.Ordinal))
			throw Error("account_disabled", "Account is disabled.");
		return account;
	}

	private static async Task<MySqlCharacter> LockCharacterAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, CancellationToken cancellationToken)
	{
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `account_id`, `slot_index`, `name`, `job`, `grow_type`, `level`, "
			+ "`created_at_utc`, `updated_at_utc`, `revision` FROM `s9_characters` "
			+ "WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			throw Error("character_not_found", "Character does not exist.");
		MySqlCharacter character = MapCharacter(reader);
		if (!string.Equals(character.AccountId, accountId, StringComparison.Ordinal))
			throw Error("character_not_found", "Character does not belong to this account.");
		return character;
	}

	private static async Task<MySqlCharacter> ReadCharacterAsync(
		MySqlConnection connection, MySqlTransaction transaction, string accountId, int characterId,
		CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `character_id`, `account_id`, `slot_index`, `name`, `job`, `grow_type`, `level`, "
			+ "`created_at_utc`, `updated_at_utc`, `revision` FROM `s9_characters` "
			+ "WHERE `character_id` = @character AND `account_id` = @account", connection, transaction);
		command.Parameters.AddWithValue("@character", characterId);
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return MapCharacter(reader);
	}

	private static async Task<IReadOnlyDictionary<string, MySqlCharacterWallet>> ReadCharacterWalletsAsync(
		MySqlConnection connection, MySqlTransaction transaction, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `character_id`, `currency`, `balance`, `revision`, `updated_at_utc` FROM `s9_character_wallets` "
			+ "WHERE `character_id` = @character", connection, transaction);
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		var result = new Dictionary<string, MySqlCharacterWallet>(StringComparer.Ordinal);
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
		{
			MySqlCharacterWallet wallet = new MySqlCharacterWallet(reader.GetInt32(0), reader.GetString(1),
				reader.GetInt64(2), reader.GetUInt64(3), Utc(reader.GetDateTime(4)));
			result.Add(wallet.Currency, wallet);
		}
		return result;
	}

	private static async Task<IReadOnlyDictionary<string, MySqlAccountWallet>> ReadAccountWalletsAsync(
		MySqlConnection connection, MySqlTransaction transaction, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `account_id`, `currency`, `balance`, `revision`, `updated_at_utc` FROM `s9_account_wallets` "
			+ "WHERE `account_id` = @account", connection, transaction);
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		var result = new Dictionary<string, MySqlAccountWallet>(StringComparer.Ordinal);
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
		{
			MySqlAccountWallet wallet = new MySqlAccountWallet(reader.GetString(0), reader.GetString(1),
				reader.GetInt64(2), reader.GetUInt64(3), Utc(reader.GetDateTime(4)));
			result.Add(wallet.Currency, wallet);
		}
		return result;
	}

	private static async Task<IReadOnlyList<MySqlItemInstance>> ReadCharacterItemsAsync(
		MySqlConnection connection, MySqlTransaction transaction, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `instance_id`, 'character', CAST(`character_id` AS CHAR), `container`, `slot_index`, `item_id`, `quantity`, "
			+ "CAST(`attributes` AS CHAR), `revision`, `created_at_utc`, `updated_at_utc` FROM `s9_character_items` "
			+ "WHERE `character_id` = @character ORDER BY `container`, `slot_index`, `instance_id`",
			connection, transaction);
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		var result = new List<MySqlItemInstance>();
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			result.Add(MapItem(reader));
		return result;
	}

	private static async Task<IReadOnlyList<MySqlItemInstance>> ReadAccountItemsAsync(
		MySqlConnection connection, MySqlTransaction transaction, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `instance_id`, 'account', `account_id`, `container`, `slot_index`, `item_id`, `quantity`, "
			+ "CAST(`attributes` AS CHAR), `revision`, `created_at_utc`, `updated_at_utc` FROM `s9_account_items` "
			+ "WHERE `account_id` = @account ORDER BY `container`, `slot_index`, `instance_id`",
			connection, transaction);
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		var result = new List<MySqlItemInstance>();
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			result.Add(MapItem(reader));
		return result;
	}

	private static async Task<IReadOnlyList<MySqlAccountMaterial>> ReadAccountMaterialsAsync(
		MySqlConnection connection, MySqlTransaction transaction, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `account_id`, `material_kind`, `material_id`, `quantity`, `revision`, `updated_at_utc` "
			+ "FROM `s9_account_materials` WHERE `account_id` = @account ORDER BY `material_kind`, `material_id`",
			connection, transaction);
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		var result = new List<MySqlAccountMaterial>();
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			result.Add(new MySqlAccountMaterial(reader.GetString(0), reader.GetString(1), reader.GetUInt32(2),
				reader.GetInt64(3), reader.GetUInt64(4), Utc(reader.GetDateTime(5))));
		return result;
	}

	private static async Task<IReadOnlyList<MySqlAccountSkin>> ReadAccountSkinsAsync(
		MySqlConnection connection, MySqlTransaction transaction, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `account_id`, `skin_id`, `expires_at_utc`, `revision`, `updated_at_utc` FROM `s9_account_skins` "
			+ "WHERE `account_id` = @account ORDER BY `skin_id`", connection, transaction);
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		var result = new List<MySqlAccountSkin>();
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			result.Add(new MySqlAccountSkin(reader.GetString(0), reader.GetUInt32(1),
				reader.IsDBNull(2) ? null : Utc(reader.GetDateTime(2)), reader.GetUInt64(3), Utc(reader.GetDateTime(4))));
		return result;
	}

	private static async Task<IReadOnlyList<MySqlPremiumContract>> ReadPremiumContractsAsync(
		MySqlConnection connection, MySqlTransaction transaction, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `account_id`, `contract_type`, `expires_at_utc`, `revision`, `updated_at_utc` "
			+ "FROM `s9_premium_contracts` WHERE `account_id` = @account ORDER BY `contract_type`",
			connection, transaction);
		command.Parameters.AddWithValue("@account", accountId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		var result = new List<MySqlPremiumContract>();
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			result.Add(new MySqlPremiumContract(reader.GetString(0), reader.GetInt32(1),
				reader.IsDBNull(2) ? null : Utc(reader.GetDateTime(2)), reader.GetUInt64(3), Utc(reader.GetDateTime(4))));
		return result;
	}

	private static MySqlCharacterContainers MapContainers(MySqlDataReader reader)
	{
		return new MySqlCharacterContainers(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2),
			reader.GetInt32(3), reader.GetUInt64(4), Utc(reader.GetDateTime(5)));
	}

	private static MySqlAccountAssets MapAccountAssets(MySqlDataReader reader)
	{
		return new MySqlAccountAssets(reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2),
			reader.GetUInt64(3), Utc(reader.GetDateTime(4)));
	}

	private static MySqlItemInstance MapItem(MySqlDataReader reader)
	{
		return new MySqlItemInstance(reader.GetUInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
			reader.GetInt32(4), reader.GetUInt32(5), reader.GetInt32(6),
			reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetUInt64(8), Utc(reader.GetDateTime(9)),
			Utc(reader.GetDateTime(10)));
	}

	private static MySqlCharacter MapCharacter(MySqlDataReader reader)
	{
		return new MySqlCharacter(reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3),
			reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), Utc(reader.GetDateTime(7)),
			Utc(reader.GetDateTime(8)), reader.GetUInt64(9));
	}

	// Exit-reconcile sync. The legacy session view is authoritative for the
	// containers it touched: matched (slot, item) rows keep their instance id
	// and attributes, quantity deltas are applied, stray rows are removed and
	// missing entries are inserted with fresh instance ids.
	public static async Task SyncCharacterContainerAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, string container,
		IReadOnlyList<MySqlContainerRow> target, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (container != ContainerEquipment && container != ContainerInventory && container != ContainerAvatar
			&& container != ContainerPersonalCargo)
			throw Error("container_invalid", "Character sync container is unknown.");
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		var rows = new List<(ulong InstanceId, int Slot, uint ItemId, int Quantity)>();
		using (MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `instance_id`, `slot_index`, `item_id`, `quantity` FROM `s9_character_items` "
			+ "WHERE `character_id` = @character AND `container` = @container ORDER BY `slot_index` FOR UPDATE"))
		{
			command.Parameters.AddWithValue("@character", characterId);
			command.Parameters.AddWithValue("@container", container);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				rows.Add((reader.GetUInt64(0), reader.GetInt32(1), reader.GetUInt32(2), reader.GetInt32(3)));
		}
		var matched = new HashSet<int>();
		foreach (MySqlContainerRow entry in target)
		{
			ValidateItemValues(entry.ItemId, Math.Max(1, entry.Quantity), null);
			var existing = rows.Find(row => row.Slot == entry.Slot && row.ItemId == entry.ItemId);
			if (existing.InstanceId != 0)
			{
				matched.Add(entry.Slot);
				if (existing.Quantity != entry.Quantity)
					await unitOfWork.ExecuteAsync(
						"UPDATE `s9_character_items` SET `quantity` = @quantity, `revision` = `revision` + 1, "
						+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `instance_id` = @instance", parameters =>
						{
							parameters.AddWithValue("@quantity", entry.Quantity);
							parameters.AddWithValue("@instance", existing.InstanceId);
						}, cancellationToken).ConfigureAwait(false);
			}
		}
		foreach (var row in rows)
		{
			if (matched.Contains(row.Slot)) continue;
			await unitOfWork.ExecuteAsync(
				"DELETE FROM `s9_character_items` WHERE `instance_id` = @instance", parameters =>
					parameters.AddWithValue("@instance", row.InstanceId), cancellationToken).ConfigureAwait(false);
		}
		foreach (MySqlContainerRow entry in target)
		{
			if (matched.Contains(entry.Slot)) continue;
			ulong instanceId = await AllocateInstanceIdAsync(unitOfWork, cancellationToken).ConfigureAwait(false);
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_character_items` (`instance_id`, `character_id`, `container`, `slot_index`, "
				+ "`item_id`, `quantity`, `attributes`, `revision`, `created_at_utc`, `updated_at_utc`) "
				+ "VALUES (@instance, @character, @container, @slot, @item, @quantity, NULL, 1, "
				+ "UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))", parameters =>
				{
					parameters.AddWithValue("@instance", instanceId);
					parameters.AddWithValue("@character", characterId);
					parameters.AddWithValue("@container", container);
					parameters.AddWithValue("@slot", entry.Slot);
					parameters.AddWithValue("@item", entry.ItemId);
					parameters.AddWithValue("@quantity", Math.Max(1, entry.Quantity));
				}, cancellationToken).ConfigureAwait(false);
		}
	}

	// Account cargo sync mirrors the legacy account-cargo snapshot document:
	// capacity, gold and the item rows (with their attribute map) together.
	public static async Task SyncAccountCargoAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int capacity, long gold,
		IReadOnlyList<MySqlContainerRow> target, IReadOnlyDictionary<int, string> attributesBySlot,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (capacity < 0 || gold < 0)
			throw Error("account_cargo_invalid", "Account cargo capacity and gold must be non-negative.");
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlAccountAssets assets = await LockAccountAssetsAsync(unitOfWork, accountId, cancellationToken)
			.ConfigureAwait(false);
		var rows = new List<(ulong InstanceId, int Slot, uint ItemId, int Quantity)>();
		using (MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `instance_id`, `slot_index`, `item_id`, `quantity` FROM `s9_account_items` "
			+ "WHERE `account_id` = @account ORDER BY `slot_index` FOR UPDATE"))
		{
			command.Parameters.AddWithValue("@account", accountId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				rows.Add((reader.GetUInt64(0), reader.GetInt32(1), reader.GetUInt32(2), reader.GetInt32(3)));
		}
		var matched = new HashSet<int>();
		foreach (MySqlContainerRow entry in target)
		{
			ValidateItemValues(entry.ItemId, Math.Max(1, entry.Quantity), null);
			if (entry.Slot >= capacity)
				throw Error("slot_out_of_range", "Account cargo item is outside its capacity.");
			var existing = rows.Find(row => row.Slot == entry.Slot && row.ItemId == entry.ItemId);
			attributesBySlot.TryGetValue(entry.Slot, out string? attributes);
			if (existing.InstanceId != 0)
			{
				matched.Add(entry.Slot);
				if (existing.Quantity != entry.Quantity || attributes != null)
					await unitOfWork.ExecuteAsync(
						"UPDATE `s9_account_items` SET `quantity` = @quantity, `attributes` = "
						+ (attributes != null ? "@attributes, " : "`attributes`, ") + "`revision` = `revision` + 1, "
						+ "`updated_at_utc` = UTC_TIMESTAMP(6) WHERE `instance_id` = @instance", parameters =>
						{
							parameters.AddWithValue("@quantity", entry.Quantity);
							if (attributes != null) AddAttributesParameter(parameters, attributes);
							parameters.AddWithValue("@instance", existing.InstanceId);
						}, cancellationToken).ConfigureAwait(false);
			}
		}
		foreach (var row in rows)
		{
			if (matched.Contains(row.Slot)) continue;
			await unitOfWork.ExecuteAsync(
				"DELETE FROM `s9_account_items` WHERE `instance_id` = @instance", parameters =>
					parameters.AddWithValue("@instance", row.InstanceId), cancellationToken).ConfigureAwait(false);
		}
		foreach (MySqlContainerRow entry in target)
		{
			if (matched.Contains(entry.Slot)) continue;
			attributesBySlot.TryGetValue(entry.Slot, out string? attributes);
			ulong instanceId = await AllocateInstanceIdAsync(unitOfWork, cancellationToken).ConfigureAwait(false);
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_account_items` (`instance_id`, `account_id`, `container`, `slot_index`, "
				+ "`item_id`, `quantity`, `attributes`, `revision`, `created_at_utc`, `updated_at_utc`) "
				+ "VALUES (@instance, @account, @container, @slot, @item, @quantity, @attributes, 1, "
				+ "UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))", parameters =>
				{
					parameters.AddWithValue("@instance", instanceId);
					parameters.AddWithValue("@account", accountId);
					parameters.AddWithValue("@container", ContainerAccountCargo);
					parameters.AddWithValue("@slot", entry.Slot);
					parameters.AddWithValue("@item", entry.ItemId);
					parameters.AddWithValue("@quantity", Math.Max(1, entry.Quantity));
					AddAttributesParameter(parameters, attributes);
				}, cancellationToken).ConfigureAwait(false);
		}
		if (assets.CargoCapacity != capacity || assets.CargoGold != gold)
			await unitOfWork.ExecuteAsync(
				"UPDATE `s9_account_assets` SET `cargo_capacity` = @capacity, `cargo_gold` = @gold, "
				+ "`revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) WHERE `account_id` = @account",
				parameters =>
				{
					parameters.AddWithValue("@capacity", capacity);
					parameters.AddWithValue("@gold", gold);
					parameters.AddWithValue("@account", accountId);
				}, cancellationToken).ConfigureAwait(false);
	}

	private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

	private static MySqlDomainException Error(string code, string message) => new MySqlDomainException(code, message);
}
