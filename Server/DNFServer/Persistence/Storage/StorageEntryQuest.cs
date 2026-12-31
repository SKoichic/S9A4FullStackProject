using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace FreshRoot;

internal sealed partial class StorageRuntime
{
	internal const string EntryQuestProgressKey = "entry_quest_3145";

	private static JsonObject EntryProgressBody(MySqlCharacterDocument? document)
	{
		if (document == null) return new JsonObject();
		if (document.FormatVersion != 1 || JsonNode.Parse(document.BodyJson) is not JsonObject body ||
			(body.TryGetPropertyValue("ready", out var ready) && (ready is not JsonValue v || !v.TryGetValue<bool>(out _))))
			throw new MySqlDomainException("entry_progress_invalid", "Entry quest progress format is unsupported.");
		return body;
	}

	internal static bool EntryQuestReady(MySqlCharacterB2Snapshot selected) =>
		EntryProgressBody(selected.Documents.GetValueOrDefault(EntryQuestProgressKey))["ready"]?.GetValue<bool>() == true;

	internal async Task<MySqlSessionSnapshot> MarkEntryQuestRoomClearedAsync(
		MySqlSessionSnapshot selected, CancellationToken ct = default)
	{
		await using var uow = await Lease.BeginUnitOfWorkAsync(ct).ConfigureAwait(false);
		await LockEntryQuestAsync(uow, selected, ct).ConfigureAwait(false);
		var next = await SetEntryProgressAsync(uow, selected.B2, true, ct).ConfigureAwait(false);
		await uow.CommitAsync(ct).ConfigureAwait(false);
		return selected with { B2 = next };
	}

	private static async Task LockEntryQuestAsync(MySqlUnitOfWork uow, MySqlSessionSnapshot selected, CancellationToken ct)
	{
		var character = await LockSelectableCharacterAsync(uow, selected.Character.AccountId,
			selected.Character.CharacterId, ct).ConfigureAwait(false);
		var state = await MySqlB2Repository.LockStateAsync(uow, character.CharacterId, ct).ConfigureAwait(false);
		if (state == null || state.Revision != selected.B2.State.Revision || character.Revision != selected.Character.Revision)
			throw new MySqlDomainException("state_revision_conflict", "Entry quest character snapshot changed.");
		if (selected.B2.Quests.Any(q => q.QuestId == EntryQuestId && q.QuestState == "completed"))
			throw new MySqlDomainException("quest_completed", "The entry quest is already completed.");
		if (!selected.B2.Quests.Any(q => q.QuestId == EntryQuestId && q.QuestState == "accepted"))
			throw new MySqlDomainException("quest_not_active", "The entry quest is not accepted.");
	}

	private static async Task<MySqlCharacterB2Snapshot> SetEntryProgressAsync(MySqlUnitOfWork uow,
		MySqlCharacterB2Snapshot selected, bool ready, CancellationToken ct)
	{
		var document = selected.Documents.GetValueOrDefault(EntryQuestProgressKey);
		var body = EntryProgressBody(document);
		if ((body["ready"]?.GetValue<bool>() ?? false) == ready) return selected;
		body["ready"] = ready;
		var saved = await MySqlB2Repository.SaveDocumentAsync(uow, selected.Character.AccountId,
			selected.Character.CharacterId, EntryQuestProgressKey, 1, body.ToJsonString(), document?.Revision ?? 0, ct)
			.ConfigureAwait(false);
		return selected with { Documents = new Dictionary<string, MySqlCharacterDocument>(selected.Documents)
			{ [EntryQuestProgressKey] = saved } };
	}

	// 'plan' is the regular quest planner's private copy. Never persist its
	// JSON. Check every touched slot against B3 and write only its award delta.
	internal async Task<MySqlSessionSnapshot> HandInEntryQuestAsync(MySqlSessionSnapshot selected,
		CharRow before, CharStore.QuestCompletion plan, CancellationToken ct = default)
	{
		string account = selected.Character.AccountId;
		int id = selected.Character.CharacterId;
		CharRow after = plan.Row;
		if (!EntryQuestReady(selected.B2) || before.Id != id || after.Id != id || before.AccountId != account
			|| after.AccountId != account || before.Level < selected.Character.Level ||
			CharStore.GetExp(before) < selected.B2.Growth.Exp || !CharStore.GetCompletedQuests(after).Contains((uint)EntryQuestId))
			throw new MySqlDomainException("entry_handin_invalid", "The entry quest is not ready or its projection is stale.");
		var oldBag = CharStore.GetInventory(before).ToDictionary(i => i.Slot);
		var newBag = CharStore.GetInventory(after).ToDictionary(i => i.Slot);
		if (oldBag.Keys.Except(newBag.Keys).Any())
			throw new MySqlDomainException("entry_handin_invalid", "The entry quest cannot remove inventory.");
		var changes = newBag.Values.Where(i => !oldBag.TryGetValue(i.Slot, out var old) || old != i).ToArray();
		var items = selected.B3.Items.ToList();
		var gold = (long)CharStore.GetGold(after) - CharStore.GetGold(before);
		ulong exp = CharStore.GetExp(after);
		if (gold < 0 || exp < selected.B2.Growth.Exp)
			throw new MySqlDomainException("entry_handin_invalid", "The entry quest has an unexpected debit.");

		await using var uow = await Lease.BeginUnitOfWorkAsync(ct).ConfigureAwait(false);
		await LockEntryQuestAsync(uow, selected, ct).ConfigureAwait(false);
		var next = await MySqlB2Repository.CompleteEntryQuestAsync(uow, selected.B2, ct).ConfigureAwait(false);
		next = await SetEntryProgressAsync(uow, next, false, ct).ConfigureAwait(false);
		// Commit the session EXP that the view already leveled with before the
		// quest delta, so the durable growth equals the live projection.
		ulong sessionExp = Math.Max(0, CharStore.GetExp(before)) > next.Growth.Exp
			? CharStore.GetExp(before) - next.Growth.Exp : 0;
		if (sessionExp > 0)
		{
			var growth = await MySqlB2Repository.AddExperienceAsync(uow, account, id, next.Growth.Revision,
				sessionExp, ct).ConfigureAwait(false);
			next = next with { Growth = growth.Growth, Character = growth.Character };
		}
		if (exp > next.Growth.Exp)
		{
			var growth = await MySqlB2Repository.AddExperienceAsync(uow, account, id, next.Growth.Revision,
				exp - next.Growth.Exp, ct).ConfigureAwait(false);
			next = next with { Growth = growth.Growth, Character = growth.Character };
		}
		if (after.Level > next.Character.Level)
		{
			await MySqlB2Repository.SetCharacterLevelAsync(uow, account, id, after.Level, ct).ConfigureAwait(false);
			next = next with { Character = next.Character with { Level = after.Level } };
		}
		if (next.Character.Level != after.Level || next.Growth.Exp != exp)
			throw new MySqlDomainException("entry_growth_mismatch", "The entry quest growth projection did not match B2.");
		if (after.Level != before.Level || next.Skills.Count(s => s.SkillSet == "normal") != CharStore.GetSkills(before).Count)
		{
			var skills = next.Skills.Where(s => s.SkillSet == "duel").Concat(CharStore.GetSkills(after)
				.Select(s => new MySqlCharacterSkill("normal", s.Key, s.Value.Level, s.Value.Slot))).ToArray();
			var state = await MySqlB2Repository.SetSkillsAsync(uow, account, id, next.State.Revision, skills,
				next.State.SpSpent, ct).ConfigureAwait(false);
			next = next with { Skills = skills, State = state };
		}
		var wallets = new Dictionary<string, MySqlCharacterWallet>(selected.B3.Wallets);
		if (gold != 0)
			wallets["gold"] = await MySqlB3Repository.AdjustGoldAsync(uow, account, id, gold,
				wallets["gold"].Revision, ct).ConfigureAwait(false);
		foreach (var change in changes)
		{
			int existing = items.FindIndex(i => i.Container == MySqlB3Repository.ContainerInventory && i.SlotIndex == change.Slot);
			if (oldBag.TryGetValue(change.Slot, out var old))
			{
				if (existing < 0 || items[existing].ItemId != old.ItemId || items[existing].Quantity != old.Count
					|| old.ItemId != change.ItemId || old.Count >= change.Count)
					throw new MySqlDomainException("entry_inventory_stale", "The entry quest reward stack is stale.");
				var stack = items[existing];
				items[existing] = await MySqlB3Repository.AdjustInventoryQuantityAsync(uow, account, id,
					stack.InstanceId, stack.Revision, checked((int)(change.Count - old.Count)), ct).ConfigureAwait(false);
			}
			else
			{
				if (existing >= 0) throw new MySqlDomainException("entry_inventory_stale", "The entry quest reward slot is occupied.");
				items.Add(await MySqlB3Repository.AddCharacterItemAsync(uow, account, id,
					MySqlB3Repository.ContainerInventory, change.Slot, checked((uint)change.ItemId),
					checked((int)change.Count), cancellationToken: ct).ConfigureAwait(false));
			}
		}
		await MySqlB6Repository.RecordEntryHandInAsync(uow, id, JsonSerializer.Serialize(new
		{
			Quest = EntryQuestId, Experience = exp - selected.B2.Growth.Exp, Gold = gold,
			Items = changes.Select(i => new { i.Slot, i.ItemId, Quantity = i.Count -
				(oldBag.TryGetValue(i.Slot, out var old) ? old.Count : 0) })
		}), ct).ConfigureAwait(false);
		await uow.CommitAsync(ct).ConfigureAwait(false);
		return selected with { Character = next.Character, B2 = next,
			B3 = selected.B3 with { Character = next.Character, Wallets = wallets, Items = items } };
	}
}
