#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace FreshRoot;

// Exit reconcile. When a MySQL session view ends (op3 exit, op7 roster return
// or disconnect) the final legacy view state is authoritative for everything
// the gameplay handlers touched. This mirrors it into the structured domains
// inside one fenced transaction and then deletes the session_state document so
// no stale view data survives a clean exit.
internal sealed partial class StorageRuntime
{
	// Account cargo lives in the legacy view's account snapshot until exit.
	// The reconcile mirrors it into s9_account_assets / s9_account_items.
	internal sealed record MySqlAccountCargoExit(
		int Capacity, long Gold,
		IReadOnlyList<MySqlContainerRow> Items,
		IReadOnlyDictionary<int, string> AttributesBySlot);

	public async Task ReconcileSessionExitAsync(MySqlSessionSnapshot expected, CharRow final,
		int? viewAccountCera = null, MySqlAccountCargoExit? accountCargo = null,
		CancellationToken cancellationToken = default)
	{
		if (final == null || expected == null)
			throw new ArgumentNullException(expected == null ? nameof(expected) : nameof(final));
		string account = final.AccountId;
		int characterId = final.Id;
		if (account != expected.Character.AccountId || characterId != expected.Character.CharacterId)
			throw new MySqlDomainException("session_identity_mismatch", "The session view does not match its snapshot.");
		JsonObject root;
		try
		{
			root = JsonNode.Parse(final.StateJson)!.AsObject();
		}
		catch (Exception ex)
		{
			throw new MySqlDomainException("view_state_invalid", "The session view state is not valid JSON.", ex);
		}

		MarkSessionEnded(characterId);
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await MySqlB2Repository.LockAccountRowAsync(uow, account, cancellationToken).ConfigureAwait(false);
			await MySqlB2Repository.LockCharacterRowAsync(uow, characterId, cancellationToken).ConfigureAwait(false);
			try { await ReconcileGrowthAsync(uow, account, characterId, final, root, cancellationToken).ConfigureAwait(false); }
			catch (Exception ex) when (ex is MySqlDomainException or InvalidOperationException or ArgumentOutOfRangeException)
			{ Log?.Write("DIAG mysql-exit-growth-failed account=" + account + " char=" + characterId + " " + ex.GetType().Name + " " + ex.Message); }
			try { await ReconcileSkillsAsync(uow, account, characterId, final, root, cancellationToken).ConfigureAwait(false); }
			catch (Exception ex) when (ex is MySqlDomainException or InvalidOperationException or ArgumentOutOfRangeException)
			{ Log?.Write("DIAG mysql-exit-skills-failed account=" + account + " char=" + characterId + " " + ex.GetType().Name + " " + ex.Message); }
			try { await ReconcileQuestsAsync(uow, account, characterId, final, cancellationToken).ConfigureAwait(false); }
			catch (Exception ex) when (ex is MySqlDomainException or InvalidOperationException or ArgumentOutOfRangeException)
			{ Log?.Write("DIAG mysql-exit-quests-failed account=" + account + " char=" + characterId + " " + ex.GetType().Name + " " + ex.Message); }
			try { await ReconcileWalletsAsync(uow, account, characterId, final, root, viewAccountCera, cancellationToken).ConfigureAwait(false); }
			catch (Exception ex) when (ex is MySqlDomainException or InvalidOperationException or ArgumentOutOfRangeException)
			{ Log?.Write("DIAG mysql-exit-wallets-failed account=" + account + " char=" + characterId + " " + ex.GetType().Name + " " + ex.Message); }
			try { await ReconcileItemsAsync(uow, account, characterId, final, root, cancellationToken).ConfigureAwait(false); }
			catch (Exception ex) when (ex is MySqlDomainException or InvalidOperationException or ArgumentOutOfRangeException)
			{ Log?.Write("DIAG mysql-exit-items-failed account=" + account + " char=" + characterId + " " + ex.GetType().Name + " " + ex.Message); }
			try { await ReconcileContainersAsync(uow, account, characterId, root, cancellationToken).ConfigureAwait(false); }
			catch (Exception ex) when (ex is MySqlDomainException or InvalidOperationException or ArgumentOutOfRangeException)
			{ Log?.Write("DIAG mysql-exit-containers-failed account=" + account + " char=" + characterId + " " + ex.GetType().Name + " " + ex.Message); }
			try
			{
				if (accountCargo != null)
					await ReconcileAccountCargoAsync(uow, account, accountCargo, cancellationToken).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is MySqlDomainException or InvalidOperationException or ArgumentOutOfRangeException)
			{ Log?.Write("DIAG mysql-exit-account-cargo-failed account=" + account + " " + ex.GetType().Name + " " + ex.Message); }
			try { await ReconcileProgressAsync(uow, account, characterId, root, cancellationToken).ConfigureAwait(false); }
			catch (Exception ex) when (ex is MySqlDomainException or InvalidOperationException or ArgumentOutOfRangeException)
			{ Log?.Write("DIAG mysql-exit-progress-failed account=" + account + " char=" + characterId + " " + ex.GetType().Name + " " + ex.Message); }
			await MySqlB2Repository.DeleteCharacterDocumentAsync(uow, characterId,
				StorageRuntime.SessionStateDocumentKey, cancellationToken).ConfigureAwait(false);
			await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
			Log?.Write("DIAG mysql-exit-reconciled account=" + account + " char=" + characterId
				+ " level=" + final.Level + " exp=" + CharStore.GetExp(final) + " gold=" + CharStore.GetGold(final));
		}
		catch
		{
			await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
			throw;
		}
	}

	// Dungeon and quest experience raised the view above the durable growth
	// row during the session. Commit the absolute delta so a re-select never
	// rolls the level back.
	private async Task ReconcileGrowthAsync(MySqlUnitOfWork uow, string account, int characterId,
		CharRow final, JsonObject root, CancellationToken cancellationToken)
	{
		MySqlCharacterGrowth growth = await MySqlB2Repository.LockGrowthAsync(uow, characterId, cancellationToken)
			.ConfigureAwait(false) ?? throw new MySqlDomainException("character_state_incomplete", "Growth row is missing.");
		ulong target = (ulong)Math.Max(0, CharStore.GetExp(final));
		ulong cap = CharStore.TotalExpForLevel(MySqlB2Repository.MaxLevel);
		target = Math.Min(target, cap);
		if (target != growth.Exp)
		{
			long delta = checked((long)target - (long)growth.Exp);
			await MySqlB2Repository.AddExperienceAsync(uow, account, characterId, growth.Revision,
				(ulong)Math.Max(0, delta), cancellationToken).ConfigureAwait(false);
		}
		if (final.Level > await MySqlB2Repository.LockCharacterLevelAsync(uow, characterId, cancellationToken)
			.ConfigureAwait(false))
		{
			await MySqlB2Repository.SetCharacterLevelAsync(uow, account, characterId, final.Level, cancellationToken)
				.ConfigureAwait(false);
		}
	}

	private async Task ReconcileSkillsAsync(MySqlUnitOfWork uow, string account, int characterId,
		CharRow final, JsonObject root, CancellationToken cancellationToken)
	{
		var state = await MySqlB2Repository.LockStateAsync(uow, characterId, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlDomainException("character_state_incomplete", "State row is missing.");
		var skills = new List<MySqlCharacterSkill>();
		foreach (var (skillId, skill) in CharStore.GetSkills(final))
		{
			if (skillId is < 1 || skill.Level is < 1 or > short.MaxValue || skill.Slot is < 0 or > 255)
				continue;
			skills.Add(new MySqlCharacterSkill("normal", skillId, skill.Level, skill.Slot));
		}
		foreach (var (skillId, skill) in CharStore.GetDuelSkills(final))
		{
			if (skillId is < 1 || skill.Level is < 1 or > short.MaxValue || skill.Slot is < 0 or > 255)
				continue;
			skills.Add(new MySqlCharacterSkill("duel", skillId, skill.Level, skill.Slot));
		}
		uint spSpent = root.TryGetPropertyValue("sp_spent", out var sp) && sp is JsonValue spValue &&
			spValue.TryGetValue<int>(out int spent) && spent >= 0 ? (uint)spent : state.SpSpent;
		await MySqlB2Repository.SetSkillsAsync(uow, account, characterId, state.Revision, skills, spSpent,
			cancellationToken).ConfigureAwait(false);
	}

	private async Task ReconcileQuestsAsync(MySqlUnitOfWork uow, string account, int characterId,
		CharRow final, CancellationToken cancellationToken)
	{
		var state = await MySqlB2Repository.LockStateAsync(uow, characterId, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlDomainException("character_state_incomplete", "State row is missing.");
		var accepted = CharStore.GetAcceptedQuests(final).Where(id => id is >= 1 and <= int.MaxValue && id != EntryQuestId)
			.Select(id => (int)id).ToList();
		var completed = CharStore.GetCompletedQuests(final).Where(id => id is >= 1 and <= int.MaxValue && id != EntryQuestId)
			.Select(id => (int)id).ToList();
		// 3145 already has a native command for every transition. Never recreate
		// or remove it from a stale legacy view. Read under the exit's owner locks.
		using (var command = uow.CreateCommand("SELECT `quest_state` FROM `s9_character_quests` "
			+ "WHERE `character_id` = @id AND `quest_id` = @quest"))
		{
			command.Parameters.AddWithValue("@id", characterId);
			command.Parameters.AddWithValue("@quest", EntryQuestId);
			using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			{
				if (reader.GetString(0) == "accepted") accepted.Add(EntryQuestId);
				else if (reader.GetString(0) == "completed") completed.Add(EntryQuestId);
			}
		}
		await MySqlB2Repository.SetQuestsAsync(uow, account, characterId, state.Revision,
			accepted, completed, cancellationToken).ConfigureAwait(false);
	}

	private async Task ReconcileWalletsAsync(MySqlUnitOfWork uow, string account, int characterId,
		CharRow final, JsonObject root, int? viewAccountCera, CancellationToken cancellationToken)
	{
		MySqlCharacterWallet gold = await MySqlB3Repository.LockCharacterWalletAsync(uow, characterId,
			MySqlB3Repository.CurrencyGold, cancellationToken).ConfigureAwait(false)
			?? throw new MySqlDomainException("wallet_not_found", "Character gold wallet is missing.");
		long targetGold = Math.Clamp((long)CharStore.GetGold(final), 0, int.MaxValue);
		if (targetGold != gold.Balance)
			await MySqlB3Repository.AdjustGoldAsync(uow, account, characterId,
				checked(targetGold - gold.Balance), gold.Revision, cancellationToken).ConfigureAwait(false);
		int targetCera = viewAccountCera ?? (root.TryGetPropertyValue("cera", out var ceraNode) &&
			ceraNode is JsonValue ceraValue && ceraValue.TryGetValue<int>(out int parsedCera) && parsedCera >= 0
				? parsedCera : 0);
		MySqlAccountWallet cera = await MySqlB3Repository.LockAccountWalletAsync(uow, account,
			MySqlB3Repository.CurrencyCera, cancellationToken).ConfigureAwait(false);
		if (cera != null && targetCera != cera.Balance)
			await MySqlB3Repository.AdjustAccountWalletAsync(uow, account, MySqlB3Repository.CurrencyCera,
				checked((long)targetCera - cera.Balance), cera.Revision, cancellationToken).ConfigureAwait(false);
	}

	private async Task ReconcileItemsAsync(MySqlUnitOfWork uow, string account, int characterId,
		CharRow final, JsonObject root, CancellationToken cancellationToken)
	{
		var equipment = new List<MySqlContainerRow>();
		foreach (var equip in CharStore.GetEquipment(final))
		{
			if (equip.EquipSlot is < 0 or > short.MaxValue || equip.ItemId <= 0) continue;
			equipment.Add(new MySqlContainerRow(equip.EquipSlot, checked((uint)equip.ItemId), 1));
		}
		var inventory = new List<MySqlContainerRow>();
		foreach (var (slot, itemId, count) in CharStore.GetInventory(final))
		{
			if (slot is < 0 or > short.MaxValue || itemId <= 0 || count < 1) continue;
			inventory.Add(new MySqlContainerRow(slot, checked((uint)itemId), (int)Math.Min(count, int.MaxValue)));
		}
		var avatars = new List<MySqlContainerRow>();
		foreach (var (slot, itemId, _, _, _, _) in CharStore.GetAvatarInventory(final))
		{
			if (slot is < 0 or > short.MaxValue || itemId <= 0) continue;
			avatars.Add(new MySqlContainerRow(slot, checked((uint)itemId), 1));
		}
		var cargo = new List<MySqlContainerRow>();
		foreach (var (slot, itemId, count) in CharStore.GetPersonalCargo(final))
		{
			if (slot is < 0 or > short.MaxValue || itemId <= 0 || count < 1) continue;
			cargo.Add(new MySqlContainerRow(slot, checked((uint)itemId), (int)Math.Min(count, int.MaxValue)));
		}
		await MySqlB3Repository.SyncCharacterContainerAsync(uow, account, characterId,
			MySqlB3Repository.ContainerEquipment, equipment, cancellationToken).ConfigureAwait(false);
		await MySqlB3Repository.SyncCharacterContainerAsync(uow, account, characterId,
			MySqlB3Repository.ContainerInventory, inventory, cancellationToken).ConfigureAwait(false);
		await MySqlB3Repository.SyncCharacterContainerAsync(uow, account, characterId,
			MySqlB3Repository.ContainerAvatar, avatars, cancellationToken).ConfigureAwait(false);
		await MySqlB3Repository.SyncCharacterContainerAsync(uow, account, characterId,
			MySqlB3Repository.ContainerPersonalCargo, cargo, cancellationToken).ConfigureAwait(false);
	}

	private async Task ReconcileContainersAsync(MySqlUnitOfWork uow, string account, int characterId,
		JsonObject root, CancellationToken cancellationToken)
	{
		var containers = await MySqlB3Repository.LockContainersAsync(uow, characterId, cancellationToken)
			.ConfigureAwait(false) ?? throw new MySqlDomainException("character_assets_incomplete", "Containers are missing.");
		int ReadStage(string key, int max)
		{
			if (root.TryGetPropertyValue(key, out var node) && node is JsonValue value &&
				value.TryGetValue<int>(out int stage) && stage is >= 0)
				return Math.Min(stage, max);
			return 0;
		}
		int inventory = ReadStage("inventory_expansion_stage", 3);
		int avatar = ReadStage("avatar_expansion_stage", 44);
		int personal = ReadStage("personal_cargo_expansion_stage", 16);
		if (inventory != containers.InventoryExpansionStage || avatar != containers.AvatarExpansionStage
			|| personal != containers.PersonalCargoExpansionStage)
			await MySqlB3Repository.SetContainerStagesAsync(uow, account, characterId, containers.Revision,
				inventory, avatar, personal, cancellationToken).ConfigureAwait(false);
	}

	private async Task ReconcileAccountCargoAsync(MySqlUnitOfWork uow, string account,
		MySqlAccountCargoExit cargo, CancellationToken cancellationToken)
	{
		await MySqlB3Repository.SyncAccountCargoAsync(uow, account, cargo.Capacity, cargo.Gold,
			cargo.Items, cargo.AttributesBySlot, cancellationToken).ConfigureAwait(false);
	}

	private async Task ReconcileProgressAsync(MySqlUnitOfWork uow, string account, int characterId,
		JsonObject root, CancellationToken cancellationToken)
	{
		var fatigue = await MySqlB6Repository.LockFatigueRowAsync(uow, characterId, cancellationToken)
			.ConfigureAwait(false);
		if (fatigue != null && root.TryGetPropertyValue("fatigue", out var fatigueNode) &&
			fatigueNode is JsonValue fatigueValue && fatigueValue.TryGetValue<int>(out int targetFatigue) &&
			targetFatigue >= 0 && targetFatigue <= fatigue.FatigueLimit &&
			targetFatigue != fatigue.Fatigue)
		{
			await MySqlB6Repository.SetFatigueAsync(uow, account, characterId, fatigue.Revision,
				targetFatigue, cancellationToken).ConfigureAwait(false);
		}
		var duel = await MySqlB6Repository.LockDuelRowAsync(uow, characterId, cancellationToken).ConfigureAwait(false);
		if (duel != null)
		{
			int ReadInt(string key, int fallback)
				=> root.TryGetPropertyValue(key, out var node) && node is JsonValue value &&
					value.TryGetValue<int>(out int parsed) && parsed >= 0 ? parsed : fallback;
			int grade = ReadInt("duel_grade", duel.Grade);
			int point = ReadInt("duel_win_point", duel.WinPoint);
			int wins = ReadInt("duel_wins", duel.Wins);
			int losses = ReadInt("duel_losses", duel.Losses);
			if (grade != duel.Grade || point != duel.WinPoint || wins != duel.Wins || losses != duel.Losses)
				await MySqlB6Repository.SetDuelRecordAsync(uow, account, characterId, duel.Revision,
					grade, point, wins, losses, cancellationToken).ConfigureAwait(false);
		}
	}

}
