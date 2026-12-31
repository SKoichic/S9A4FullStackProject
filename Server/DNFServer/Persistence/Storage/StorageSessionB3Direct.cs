#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

// B3 直写：会话视图每次提交（CommitCharacterState）时，把金币、装备/背包/装扮/个人仓库
// 物品、扩容阶段在该提交返回前同步写入 s9_character_wallets / s9_character_items /
// s9_character_containers；账号材料（晶块/灵魂，AccountCubes）在 SaveFile 视图提交时
// 直写 s9_account_materials。协议应答时 MySQL 已是新值，写穿泵与退出回彻继续兜底。
internal sealed partial class StorageRuntime
{
	public void CommitB3Direct(string account, int characterId, string beforeStateJson, string afterStateJson)
	{
		if (string.IsNullOrEmpty(account) || characterId <= 0) return;
		JsonObject? before = TryParseStateJson(beforeStateJson);
		JsonObject? after = TryParseStateJson(afterStateJson);
		if (after == null) return;
		bool goldChanged = Changed(before, after, "gold");
		bool ceraChanged = Changed(before, after, "cera");
		bool equipmentChanged = after["equipment"] is JsonArray && Changed(before, after, "equipment");
		bool inventoryChanged = after["inventory"] is JsonArray && Changed(before, after, "inventory");
		bool avatarChanged = after["avatar_inventory"] is JsonArray && Changed(before, after, "avatar_inventory");
		bool cargoChanged = after["personal_cargo_items"] is JsonArray && Changed(before, after, "personal_cargo_items");
		int invStage = ClampStage(after, before, "inventory_expansion_stage", 3);
		int avatarStage = ClampStage(after, before, "avatar_expansion_stage", 44);
		int personalStage = ClampStage(after, before, "personal_cargo_expansion_stage", 16);
		bool stagesChanged = invStage != ClampStage(before, null, "inventory_expansion_stage", 3)
			|| avatarStage != ClampStage(before, null, "avatar_expansion_stage", 44)
			|| personalStage != ClampStage(before, null, "personal_cargo_expansion_stage", 16);
		if (!goldChanged && !ceraChanged && !equipmentChanged && !inventoryChanged && !avatarChanged && !cargoChanged
			&& !stagesChanged)
			return;
		int gold = ReadOptionalInt(after, "gold") ?? -1;
		int cera = ReadOptionalInt(after, "cera") ?? -1;
		try
		{
			CommitB3DirectAsync(account, characterId, after, goldChanged, gold, ceraChanged, cera, stagesChanged,
				invStage, avatarStage, personalStage, equipmentChanged, inventoryChanged, avatarChanged, cargoChanged)
				.GetAwaiter().GetResult();
		}
		catch (Exception ex)
		{
			// 直写失败不阻断玩法提交：写穿泵与退出回彻仍会按最终视图补齐。
			LogSessionWriteFailure("b3-direct", account, characterId, ex);
		}
	}

	private async Task CommitB3DirectAsync(string account, int characterId, JsonObject after,
		bool goldChanged, int targetGold, bool ceraChanged, int targetCera, bool stagesChanged,
		int invStage, int avatarStage, int personalStage,
		bool equipmentChanged, bool inventoryChanged, bool avatarChanged, bool cargoChanged)
	{
		var afterRow = new CharRow(characterId, account, 0, string.Empty, 1, 0, after.ToJsonString());
		List<MySqlContainerRow>? equipment = equipmentChanged ? BuildEquipmentRows(afterRow) : null;
		List<MySqlContainerRow>? inventory = inventoryChanged ? BuildInventoryRows(afterRow) : null;
		List<MySqlContainerRow>? avatars = avatarChanged ? BuildAvatarRows(afterRow) : null;
		List<MySqlContainerRow>? personalCargo = cargoChanged ? BuildPersonalCargoRows(afterRow) : null;
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(CancellationToken.None).ConfigureAwait(false);
		await MySqlB2Repository.LockAccountRowAsync(uow, account, CancellationToken.None).ConfigureAwait(false);
		await MySqlB2Repository.LockCharacterRowAsync(uow, characterId, CancellationToken.None).ConfigureAwait(false);
		bool changed = false;
		if (goldChanged && targetGold >= 0)
		{
			MySqlCharacterWallet? wallet = await MySqlB3Repository.LockCharacterWalletAsync(uow, characterId,
				MySqlB3Repository.CurrencyGold, CancellationToken.None).ConfigureAwait(false);
			if (wallet != null && wallet.Balance != targetGold)
			{
				await MySqlB3Repository.AdjustGoldAsync(uow, account, characterId, targetGold - wallet.Balance,
					wallet.Revision, CancellationToken.None).ConfigureAwait(false);
				changed = true;
			}
		}
		if (ceraChanged && targetCera >= 0)
		{
			MySqlAccountWallet? wallet = await MySqlB3Repository.LockAccountWalletAsync(uow, account,
				MySqlB3Repository.CurrencyCera, CancellationToken.None).ConfigureAwait(false);
			if (wallet != null && wallet.Balance != targetCera)
			{
				await MySqlB3Repository.AdjustAccountWalletAsync(uow, account, MySqlB3Repository.CurrencyCera,
					targetCera - wallet.Balance, wallet.Revision, CancellationToken.None).ConfigureAwait(false);
				changed = true;
			}
		}
		if (stagesChanged)
		{
			MySqlCharacterContainers? containers = await MySqlB3Repository.LockContainersAsync(uow, characterId,
				CancellationToken.None).ConfigureAwait(false);
			if (containers != null && (containers.InventoryExpansionStage != invStage
				|| containers.AvatarExpansionStage != avatarStage
				|| containers.PersonalCargoExpansionStage != personalStage))
			{
				await MySqlB3Repository.SetContainerStagesAsync(uow, account, characterId, containers.Revision,
					invStage, avatarStage, personalStage, CancellationToken.None).ConfigureAwait(false);
				changed = true;
			}
		}
		if (equipment != null)
		{
			await MySqlB3Repository.SyncCharacterContainerAsync(uow, account, characterId,
				MySqlB3Repository.ContainerEquipment, equipment, CancellationToken.None).ConfigureAwait(false);
			changed = true;
		}
		if (inventory != null)
		{
			await MySqlB3Repository.SyncCharacterContainerAsync(uow, account, characterId,
				MySqlB3Repository.ContainerInventory, inventory, CancellationToken.None).ConfigureAwait(false);
			changed = true;
		}
		if (avatars != null)
		{
			await MySqlB3Repository.SyncCharacterContainerAsync(uow, account, characterId,
				MySqlB3Repository.ContainerAvatar, avatars, CancellationToken.None).ConfigureAwait(false);
			changed = true;
		}
		if (personalCargo != null)
		{
			await MySqlB3Repository.SyncCharacterContainerAsync(uow, account, characterId,
				MySqlB3Repository.ContainerPersonalCargo, personalCargo, CancellationToken.None).ConfigureAwait(false);
			changed = true;
		}
		if (changed) await uow.CommitAsync(CancellationToken.None).ConfigureAwait(false);
		else await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
	}

	// 账号金库（容量/仓库金币/物品/属性）直写：视图提交成功后同步 s9_account_assets
	// 与 s9_account_items；失败只记 DIAG，写穿文档与退出回彻继续兜底。
	public void CommitAccountCargoDirect(string account, MySqlAccountCargoExit cargo)
	{
		if (string.IsNullOrEmpty(account) || cargo == null) return;
		try
		{
			CommitAccountCargoDirectAsync(account, cargo).GetAwaiter().GetResult();
		}
		catch (Exception ex)
		{
			LogSessionWriteFailure("b3-account-cargo", account, 0, ex);
		}
	}

	private async Task CommitAccountCargoDirectAsync(string account, MySqlAccountCargoExit cargo)
	{
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(CancellationToken.None).ConfigureAwait(false);
		await MySqlB2Repository.LockAccountRowAsync(uow, account, CancellationToken.None).ConfigureAwait(false);
		await MySqlB3Repository.SyncAccountCargoAsync(uow, account, cargo.Capacity, cargo.Gold, cargo.Items,
			cargo.AttributesBySlot, CancellationToken.None).ConfigureAwait(false);
		await uow.CommitAsync(CancellationToken.None).ConfigureAwait(false);
	}

	// 账号金库开启（C305）直写：与旧规则一致——角色 ≥60 级、身上金币 ≥100000，
	// 事务内扣 100000 金币并把 s9_account_assets.cargo_capacity 从 0 开到 1。
	// 返回 true 表示事务已提交；调用方随后把同样的变化同步到会话视图缓存。
	public async Task<bool> CreateAccountCargoAsync(string account, int characterId,
		CancellationToken cancellationToken = default)
	{
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.LockAccountRowAsync(uow, account, cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.LockCharacterRowAsync(uow, characterId, cancellationToken).ConfigureAwait(false);
		int level;
		using (MySqlCommand levelCommand = uow.CreateCommand(
			"SELECT `level` FROM `s9_characters` WHERE `character_id` = @character"))
		{
			levelCommand.Parameters.AddWithValue("@character", characterId);
			level = Convert.ToInt32(await levelCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
				System.Globalization.CultureInfo.InvariantCulture);
		}
		int capacity;
		using (MySqlCommand capacityCommand = uow.CreateCommand(
			"SELECT `cargo_capacity` FROM `s9_account_assets` WHERE `account_id` = @account"))
		{
			capacityCommand.Parameters.AddWithValue("@account", account);
			object? value = await capacityCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
			capacity = value == null || value == DBNull.Value ? 0
				: Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
		}
		if (level < 60 || capacity != 0)
		{
			await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
			return false;
		}
		MySqlCharacterWallet? wallet = await MySqlB3Repository.LockCharacterWalletAsync(uow, characterId,
			MySqlB3Repository.CurrencyGold, cancellationToken).ConfigureAwait(false);
		if (wallet == null || wallet.Balance < 100000)
		{
			await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
			return false;
		}
		await MySqlB3Repository.AdjustGoldAsync(uow, account, characterId, -100000, wallet.Revision, cancellationToken)
			.ConfigureAwait(false);
		await MySqlB3Repository.SyncAccountCargoAsync(uow, account, 1, 0,
			Array.Empty<MySqlContainerRow>(), new Dictionary<int, string>(), cancellationToken).ConfigureAwait(false);
		await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
		return true;
	}

	// 账号材料（小晶块/灵魂共享仓，AccountCubes 余额）直写 s9_account_materials。
	public void CommitAccountMaterialsDirect(string account, long[] cubes)
	{
		if (string.IsNullOrEmpty(account) || cubes == null || cubes.Length == 0) return;
		int[] items = CharStore.AccountCubeItemIds;
		var rows = new List<(string Kind, uint ItemId, long Quantity)>();
		for (int i = 0; i < items.Length && i < cubes.Length; i++)
		{
			string kind = AccountMaterialKind((uint)items[i]);
			if (kind.Length == 0) continue;
			rows.Add((kind, (uint)items[i], Math.Max(0, cubes[i])));
		}
		if (rows.Count == 0) return;
		try
		{
			CommitAccountMaterialsAsync(account, rows).GetAwaiter().GetResult();
		}
		catch (Exception ex)
		{
			LogSessionWriteFailure("b3-materials", account, 0, ex);
		}
	}

	private async Task CommitAccountMaterialsAsync(string account,
		List<(string Kind, uint ItemId, long Quantity)> rows)
	{
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(CancellationToken.None).ConfigureAwait(false);
		await MySqlB2Repository.LockAccountRowAsync(uow, account, CancellationToken.None).ConfigureAwait(false);
		foreach ((string kind, uint itemId, long quantity) in rows)
			await MySqlB3Repository.SetAccountMaterialAsync(uow, account, kind, itemId, quantity, CancellationToken.None)
				.ConfigureAwait(false);
		await uow.CommitAsync(CancellationToken.None).ConfigureAwait(false);
	}

	// 账号材料映射：小晶块（3033–3037 与金色小晶块 3262）→ cube；灵魂（369–374 固定槽）→ soul。
	internal static string AccountMaterialKind(uint itemId) => itemId switch
	{
		3033 or 3034 or 3035 or 3036 or 3037 or 3262 => "cube",
		10100115 or 10100116 or 10099773 or 10099774 or 10099775 or 10158124 => "soul",
		_ => string.Empty
	};

	private static int ClampStage(JsonObject? root, JsonObject? fallback, string key, int max)
	{
		int? value = ReadOptionalInt(root, key);
		if (value == null && fallback != null) value = ReadOptionalInt(fallback, key);
		return Math.Clamp(value ?? 0, 0, max);
	}

	private static List<MySqlContainerRow> BuildEquipmentRows(CharRow row)
	{
		var rows = new List<MySqlContainerRow>();
		foreach (var (equipSlot, itemId) in CharStore.GetEquipment(row))
		{
			if (equipSlot is < 0 or > short.MaxValue || itemId == 0) continue;
			rows.Add(new MySqlContainerRow(equipSlot, itemId, 1));
		}
		return rows;
	}

	private static List<MySqlContainerRow> BuildInventoryRows(CharRow row)
	{
		var rows = new List<MySqlContainerRow>();
		foreach (var (slot, itemId, count) in CharStore.GetInventory(row))
		{
			if (slot is < 0 or > short.MaxValue || itemId is <= 0 or > uint.MaxValue || count < 1) continue;
			rows.Add(new MySqlContainerRow(slot, (uint)itemId, (int)Math.Min(count, int.MaxValue)));
		}
		return rows;
	}

	private static List<MySqlContainerRow> BuildAvatarRows(CharRow row)
	{
		var rows = new List<MySqlContainerRow>();
		foreach (var (slot, itemId, _, _, _, _) in CharStore.GetAvatarInventory(row))
		{
			if (slot is < 0 or > short.MaxValue || itemId is <= 0 or > uint.MaxValue) continue;
			rows.Add(new MySqlContainerRow(slot, (uint)itemId, 1));
		}
		return rows;
	}

	private static List<MySqlContainerRow> BuildPersonalCargoRows(CharRow row)
	{
		var rows = new List<MySqlContainerRow>();
		foreach (var (slot, itemId, count) in CharStore.GetPersonalCargo(row))
		{
			if (slot is < 0 or > short.MaxValue || itemId is <= 0 or > uint.MaxValue || count < 1) continue;
			rows.Add(new MySqlContainerRow(slot, (uint)itemId, (int)Math.Min(count, int.MaxValue)));
		}
		return rows;
	}
}
