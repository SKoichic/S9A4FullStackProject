#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

// B3 账号金库容量类协议直写命令：C305 开启（见 StorageSessionB3Direct）、
// C306 升级（1→8 金币 200 万；16→24、24→32 消耗 3037×4000）与
// C64 商城点券购容量（8→16、24+8k→32+8k）。规则与旧版 CharStore.AccountCargo.cs
// 一致；事务提交成功后由处理器再用旧视图方法同步会话缓存（钩子幂等）。
internal sealed partial class StorageRuntime
{
	public async Task<bool> UpgradeAccountCargoAsync(string account, int characterId, string currentStateJson,
		CancellationToken cancellationToken = default)
	{
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.LockAccountRowAsync(uow, account, cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.LockCharacterRowAsync(uow, characterId, cancellationToken).ConfigureAwait(false);
		int level = await ReadCharacterLevelAsync(uow, characterId, cancellationToken).ConfigureAwait(false);
		int capacity = await ReadAccountCargoCapacityAsync(uow, account, cancellationToken).ConfigureAwait(false);
		int after;
		long goldCost = 0;
		int material = 0;
		switch (capacity)
		{
		case 1: after = 8; goldCost = 2_000_000; break;
		case 16: after = 24; material = 4000; break;
		case 24: after = 32; material = 4000; break;
		default: after = 0; break;
		}
		if (after == 0 || level < 60)
		{
			await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
			return false;
		}
		if (goldCost > 0)
		{
			MySqlCharacterWallet? wallet = await MySqlB3Repository.LockCharacterWalletAsync(uow, characterId,
				MySqlB3Repository.CurrencyGold, cancellationToken).ConfigureAwait(false);
			if (wallet == null || wallet.Balance < goldCost)
			{
				await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
				return false;
			}
			await MySqlB3Repository.AdjustGoldAsync(uow, account, characterId, -goldCost, wallet.Revision,
				cancellationToken).ConfigureAwait(false);
		}
		if (material > 0)
		{
			if (!await ConsumeInventoryItemAsync(uow, account, characterId, 3037, material, currentStateJson,
					cancellationToken).ConfigureAwait(false))
			{
				await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
				return false;
			}
		}
		await MySqlB3Repository.SetAccountCargoCapacityAsync(uow, account, after, cancellationToken)
			.ConfigureAwait(false);
		await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
		return true;
	}

	public async Task<bool> BuyAccountCargoAsync(string account, int characterId, uint sale, long ceraPrice,
		CancellationToken cancellationToken = default)
	{
		int index = Array.IndexOf(CharStore.AccountCargoSales, sale);
		if (index < 0 || ceraPrice <= 0) return false;
		int before = index == 0 ? 8 : 24 + index * 8;
		int after = index == 0 ? 16 : 32 + index * 8;
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.LockAccountRowAsync(uow, account, cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.LockCharacterRowAsync(uow, characterId, cancellationToken).ConfigureAwait(false);
		int level = await ReadCharacterLevelAsync(uow, characterId, cancellationToken).ConfigureAwait(false);
		int capacity = await ReadAccountCargoCapacityAsync(uow, account, cancellationToken).ConfigureAwait(false);
		if (level < 60 || capacity != before)
		{
			await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
			return false;
		}
		MySqlAccountWallet? wallet = await MySqlB3Repository.LockAccountWalletAsync(uow, account,
			MySqlB3Repository.CurrencyCera, cancellationToken).ConfigureAwait(false);
		if (wallet == null || wallet.Balance < ceraPrice)
		{
			await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
			return false;
		}
		await MySqlB3Repository.AdjustAccountWalletAsync(uow, account, MySqlB3Repository.CurrencyCera, -ceraPrice,
			wallet.Revision, cancellationToken).ConfigureAwait(false);
		await MySqlB3Repository.SetAccountCargoCapacityAsync(uow, account, after, cancellationToken)
			.ConfigureAwait(false);
		await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
		return true;
	}

	// C307/C308 存取金币直写：与旧版 MoveAccountCargoGold 同一规划函数
	// （CharStore.PlanAccountCargoGold）；UoW 内同时扣/加角色金币与仓库金币，
	// 提交成功后处理器再用旧视图方法同步缓存（其钩子幂等）。
	public async Task<bool> MoveAccountCargoGoldAsync(string account, int characterId, bool deposit, uint amount,
		CancellationToken cancellationToken = default)
	{
		if (amount == 0 || amount > int.MaxValue) return false;
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.LockAccountRowAsync(uow, account, cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.LockCharacterRowAsync(uow, characterId, cancellationToken).ConfigureAwait(false);
		int capacity = await ReadAccountCargoCapacityAsync(uow, account, cancellationToken).ConfigureAwait(false);
		long cargoGold = await ReadAccountCargoGoldAsync(uow, account, cancellationToken).ConfigureAwait(false);
		MySqlCharacterWallet? wallet = await MySqlB3Repository.LockCharacterWalletAsync(uow, characterId,
			MySqlB3Repository.CurrencyGold, cancellationToken).ConfigureAwait(false);
		if (wallet == null || wallet.Balance is < 0 or > int.MaxValue)
		{
			await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
			return false;
		}
		(int Carried, long Cargo)? plan = CharStore.PlanAccountCargoGold(
			(int)wallet.Balance, cargoGold, capacity, deposit, amount);
		if (plan == null)
		{
			await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
			return false;
		}
		if (plan.Value.Carried != wallet.Balance)
		{
			await MySqlB3Repository.AdjustGoldAsync(uow, account, characterId, plan.Value.Carried - wallet.Balance,
				wallet.Revision, cancellationToken).ConfigureAwait(false);
		}
		await MySqlB3Repository.SetAccountCargoGoldAsync(uow, account, plan.Value.Cargo, cancellationToken)
			.ConfigureAwait(false);
		await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
		return true;
	}

	private static async Task<long> ReadAccountCargoGoldAsync(MySqlUnitOfWork uow, string account,
		CancellationToken cancellationToken)
	{
		using MySqlCommand command = uow.CreateCommand(
			"SELECT `cargo_gold` FROM `s9_account_assets` WHERE `account_id` = @account");
		command.Parameters.AddWithValue("@account", account);
		object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return value == null || value == DBNull.Value ? 0
			: Convert.ToInt64(value, CultureInfo.InvariantCulture);
	}

	// 读取方迁移用：直接从 MySqlB3Repository 的账号资产（s9_account_assets 的
	// cargo_capacity / cargo_gold 与 s9_account_items）构造与旧 AccountCargoSnapshot
	// 相同形状的 JSON（Capacity / Gold / Items:[slot,item,qty] / Attributes:{属性:{"131072+slot":值}}）。
	public async Task<JsonObject> LoadAccountCargoSnapshotAsync(string account,
		CancellationToken cancellationToken = default)
	{
		MySqlAccountAssetSnapshot assets = await MySqlB3Repository.LoadAccountAssetsAsync(Factory, account,
			cancellationToken).ConfigureAwait(false);
		var items = new JsonArray();
		foreach (MySqlItemInstance item in assets.CargoItems)
			items.Add(new JsonArray(item.SlotIndex, item.ItemId, item.Quantity));
		var attributes = new JsonObject();
		foreach (string attributeKey in new[] { "unsealed", "durability", "equipment_craft", "change_ability", "AdventureExpiry" })
		{
			var group = new JsonObject();
			foreach (MySqlItemInstance item in assets.CargoItems)
			{
				if (string.IsNullOrEmpty(item.AttributesJson)) continue;
				try
				{
					if (JsonNode.Parse(item.AttributesJson) is not JsonObject parsed ||
						!parsed.TryGetPropertyValue(attributeKey, out JsonNode? value) || value == null) continue;
					group[(131072 + item.SlotIndex).ToString(CultureInfo.InvariantCulture)] = value.DeepClone();
				}
				catch { }
			}
			attributes[attributeKey] = group;
		}
		return new JsonObject
		{
			["Capacity"] = assets.Assets.CargoCapacity,
			["Gold"] = assets.Assets.CargoGold,
			["Items"] = items,
			["Attributes"] = attributes
		};
	}

	// C19 仓储物品存取直写：处理器先用 CharStore.PlanAccountCargoMove 在视图行上算出
	// 计划（同旧版 PlanPersonalCargo 规则），本命令把计划结果——角色背包与账号金库——
	// 在一个 UoW 内作为独立事务提交（背包 SyncCharacterContainerAsync、金库
	// SyncAccountCargoAsync）。提交成功后处理器再调用旧视图方法同步缓存。
	public async Task<bool> MoveAccountCargoAsync(string account, int characterId, string plannedStateJson,
		string plannedCargoJson, CancellationToken cancellationToken = default)
	{
		if (string.IsNullOrEmpty(plannedStateJson) || string.IsNullOrEmpty(plannedCargoJson)) return false;
		JsonObject cargo;
		try
		{
			if (JsonNode.Parse(plannedCargoJson) is not JsonObject parsed) return false;
			cargo = parsed;
		}
		catch { return false; }
		int capacity = Math.Max(0, ReadJsonInt(cargo["Capacity"]));
		long gold = Math.Max(0, ReadJsonLong(cargo["Gold"]));
		var items = new List<MySqlContainerRow>();
		if (cargo["Items"] is JsonArray rows)
		{
			foreach (JsonNode? node in rows)
			{
				if (node is not JsonArray row || row.Count < 3) continue;
				int slot = ReadJsonInt(row[0]);
				long itemId = ReadJsonLong(row[1]);
				long count = ReadJsonLong(row[2]);
				if (slot is < 0 or > short.MaxValue || itemId is <= 0 or > uint.MaxValue || count < 1) continue;
				items.Add(new MySqlContainerRow(slot, (uint)itemId, (int)Math.Min(count, int.MaxValue)));
			}
		}
		var attributes = new Dictionary<int, string>();
		var bySlot = new Dictionary<int, JsonObject>();
		foreach (string attributeKey in new[] { "unsealed", "durability", "equipment_craft", "change_ability", "AdventureExpiry" })
		{
			if (cargo[attributeKey] is not JsonObject group) continue;
			foreach (var pair in group)
			{
				if (!int.TryParse(pair.Key, out int key) || key < 131072 || key >= 196608 || pair.Value == null) continue;
				int slot = key - 131072;
				if (!bySlot.TryGetValue(slot, out JsonObject? obj)) bySlot[slot] = obj = new JsonObject();
				obj[attributeKey] = pair.Value.DeepClone();
			}
		}
		foreach (var (slot, perSlot) in bySlot) attributes[slot] = perSlot.ToJsonString();
		var plannedRow = new CharRow(characterId, account, 0, string.Empty, 1, 0, plannedStateJson);
		List<MySqlContainerRow> inventory = BuildInventoryRows(plannedRow);
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.LockAccountRowAsync(uow, account, cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.LockCharacterRowAsync(uow, characterId, cancellationToken).ConfigureAwait(false);
		await MySqlB3Repository.SyncCharacterContainerAsync(uow, account, characterId,
			MySqlB3Repository.ContainerInventory, inventory, cancellationToken).ConfigureAwait(false);
		await MySqlB3Repository.SyncAccountCargoAsync(uow, account, capacity, gold, items, attributes, cancellationToken)
			.ConfigureAwait(false);
		await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
		return true;
	}

	private static int ReadJsonInt(JsonNode? node)
		=> node is JsonValue value && value.TryGetValue<int>(out int parsed) ? parsed
			: node is JsonValue longValue && longValue.TryGetValue<long>(out long longParsed)
				? (int)Math.Clamp(longParsed, int.MinValue, int.MaxValue) : 0;

	private static long ReadJsonLong(JsonNode? node)
		=> node is JsonValue value && value.TryGetValue<long>(out long parsed) ? parsed
			: node is JsonValue intValue && intValue.TryGetValue<int>(out int intParsed) ? intParsed : 0;

	private static async Task<int> ReadCharacterLevelAsync(MySqlUnitOfWork uow, int characterId,
		CancellationToken cancellationToken)
	{
		using MySqlCommand command = uow.CreateCommand(
			"SELECT `level` FROM `s9_characters` WHERE `character_id` = @character");
		command.Parameters.AddWithValue("@character", characterId);
		object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return value == null || value == DBNull.Value ? 0
			: Convert.ToInt32(value, CultureInfo.InvariantCulture);
	}

	private static async Task<int> ReadAccountCargoCapacityAsync(MySqlUnitOfWork uow, string account,
		CancellationToken cancellationToken)
	{
		using MySqlCommand command = uow.CreateCommand(
			"SELECT `cargo_capacity` FROM `s9_account_assets` WHERE `account_id` = @account");
		command.Parameters.AddWithValue("@account", account);
		object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return value == null || value == DBNull.Value ? 0
			: Convert.ToInt32(value, CultureInfo.InvariantCulture);
	}

	// 从角色背包（DB 权威行）消耗指定材料，跳过视图状态里被锁定的槽位（与旧版
	// ConsumeQuestItems 的 LockedInBag 规则一致），通过容器同步落库。
	private static async Task<bool> ConsumeInventoryItemAsync(MySqlUnitOfWork uow, string account, int characterId,
		uint itemId, int count, string? stateJson, CancellationToken cancellationToken)
	{
		var rows = new List<(int Slot, uint ItemId, int Quantity)>();
		using (MySqlCommand query = uow.CreateCommand(
			"SELECT `slot_index`, `item_id`, `quantity` FROM `s9_character_items` "
			+ "WHERE `character_id` = @character AND `container` = @container ORDER BY `slot_index` FOR UPDATE"))
		{
			query.Parameters.AddWithValue("@character", characterId);
			query.Parameters.AddWithValue("@container", MySqlB3Repository.ContainerInventory);
			using MySqlDataReader reader = await query.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				rows.Add((reader.GetInt32(0), reader.GetUInt32(1), reader.GetInt32(2)));
		}
		CharRow? viewRow = null;
		if (!string.IsNullOrEmpty(stateJson))
		{
			try { viewRow = new CharRow(characterId, account, 0, string.Empty, 1, 0, stateJson); }
			catch { viewRow = null; }
		}
		int remaining = count;
		var targets = new List<MySqlContainerRow>();
		foreach ((int slot, uint rowItem, int quantity) in rows)
		{
			int take = 0;
			if (remaining > 0 && rowItem == itemId && quantity > 0)
			{
				bool locked = false;
				if (viewRow != null)
				{
					try { locked = CharStore.LockedInBag(viewRow, slot); }
					catch { locked = false; }
				}
				if (!locked)
				{
					take = Math.Min(quantity, remaining);
					remaining -= take;
				}
			}
			if (quantity - take > 0)
				targets.Add(new MySqlContainerRow(slot, rowItem, quantity - take));
		}
		if (remaining > 0) return false;
		await MySqlB3Repository.SyncCharacterContainerAsync(uow, account, characterId,
			MySqlB3Repository.ContainerInventory, targets, cancellationToken).ConfigureAwait(false);
		return true;
	}
}
