#nullable enable
using System;
using System.Text.Json;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace FreshRoot;

// Temporary in-memory view of one MySQL-selected character. Gameplay packet
// builders (SelectBurst/TownBurst and the existing town handlers) still read a
// legacy CharRow/FileDb shape; this view mirrors the committed MySQL snapshot
// so a real client can finish town entry. The view is discarded when returning
// to the roster or disconnecting and never writes store.json.
// Documents loaded from MySQL at select time: the last write-through of the
// session view (crash recovery), the account-scoped adventure ledger/profile
// and shared cube balances.
internal sealed record MySqlSessionDocuments(
    string? SessionStateJson, string? AdventureLedgerJson, string? AdventureProfileJson,
    string? AccountCubesJson, string? AccountCargoJson);

public sealed partial class CharStore
{
    private bool _mySqlViewActive;

    internal static IReadOnlyList<string> MySqlCargoAttributeKeys => CargoAttributes;

    // Shared point-cera wallet mirror used by the town handlers and the exit
    // reconcile. Only valid while a MySQL session view is active.
    internal int MySqlViewAccountCeraValue(string account)
    {
        lock (_gate)
            return _file.AccountCera.TryGetValue(account, out int cera) ? cera : 0;
    }

    // 退出回彻用：把视图里的账号金库（容量/金币/物品/属性）转成 B3 同步入参。
    internal StorageRuntime.MySqlAccountCargoExit MySqlViewAccountCargoSnapshot(string account)
    {
        lock (_gate)
        {
            JsonObject root = AccountCargoSnapshot(account);
            int capacity = Math.Max(0, root["Capacity"]?.GetValue<int>() ?? 0);
            long gold = 0;
            if (root["Gold"] is JsonValue goldValue && goldValue.TryGetValue<long>(out long parsedGold) && parsedGold >= 0)
                gold = parsedGold;
            var items = new List<MySqlContainerRow>();
            if (root["Items"] is JsonArray rows)
            {
                foreach (JsonNode? node in rows)
                {
                    if (node is not JsonArray row || row.Count < 3) continue;
                    int slot = row[0]?.GetValue<int>() ?? -1;
                    long itemId = row[1] is JsonValue itemValue && itemValue.TryGetValue<long>(out long parsedItem)
                        ? parsedItem : 0;
                    long count = row[2] is JsonValue countValue && countValue.TryGetValue<long>(out long parsedCount)
                        ? parsedCount : 0;
                    if (slot is < 0 or > short.MaxValue || itemId is <= 0 or > uint.MaxValue || count < 1) continue;
                    items.Add(new MySqlContainerRow(slot, (uint)itemId, (int)Math.Min(count, int.MaxValue)));
                }
            }
            var attributes = new Dictionary<int, string>();
            var bySlot = new Dictionary<int, JsonObject>();
            foreach (string attributeKey in CargoAttributes)
            {
                if (root[attributeKey] is not JsonObject group) continue;
                foreach (var pair in group)
                {
                    if (!int.TryParse(pair.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int key)
                        || key < 131072 || key >= 196608 || pair.Value == null) continue;
                    int slot = key - 131072;
                    if (!bySlot.TryGetValue(slot, out var perSlot)) bySlot[slot] = perSlot = new JsonObject();
                    perSlot[attributeKey] = pair.Value.DeepClone();
                }
            }
            foreach (var (slot, perSlot) in bySlot)
                attributes[slot] = perSlot.ToJsonString();
            return new StorageRuntime.MySqlAccountCargoExit(capacity, gold, items, attributes);
        }
    }


    internal bool MySqlViewActive => _mySqlViewActive;

    internal CharRow BeginMySqlSessionView(string account, MySqlRosterSnapshot roster,
        MySqlSessionSnapshot snapshot, MySqlAccountAssetSnapshot accountAssets, MySqlSessionDocuments? documents = null)
    {
        if (_legacyStateEnabled)
            throw new InvalidOperationException("A MySQL session view requires MySQL storage mode.");
        lock (_gate)
        {
            var db = new FileDb();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            db.Accounts.Add(new AccountRow(account, now, null));
            int cera = 0;
            if (accountAssets.Wallets.TryGetValue("cera", out var wallet) && wallet != null)
                cera = ClampCera(wallet.Balance);
            long gold = 0;
            if (snapshot.B3.Wallets.TryGetValue("gold", out var goldWallet) && goldWallet != null)
                gold = goldWallet.Balance;
            if (gold < 0) gold = 0;

            var seen = new HashSet<int>();
            var ordered = new List<MySqlCharacter>();
            foreach (MySqlCharacter character in roster.DisplayCharacters)
                if (seen.Add(character.CharacterId)) ordered.Add(character);
            foreach (MySqlCharacter character in roster.Characters)
                if (seen.Add(character.CharacterId)) ordered.Add(character);
            if (snapshot.Character.AccountId != account || !roster.Characters.Contains(snapshot.Character))
                throw new MySqlDomainException("character_snapshot_stale", "The selected character changed during entry.");

            CharRow? selectedRow = null;
            foreach (MySqlCharacter character in ordered)
            {
                bool selected = character.CharacterId == snapshot.Character.CharacterId;
                string state = selected
                    ? BuildMySqlLegacyState(character, snapshot, gold, cera)
                    : BuildMySqlLegacyState(character, null, 0, cera);
                var row = new CharRow(character.CharacterId, account, character.SlotIndex, character.Name,
                    character.Level, character.Job, state);
                db.Characters.Add(row);
                if (selected) selectedRow = row;
            }
            if (selectedRow == null)
                throw new InvalidDataException("Selected MySQL character is missing from its roster.");

            db.AccountCera[account] = cera;
            db.AccountCargoCapacity[account] = accountAssets.Assets.CargoCapacity;
            var cargo = new JsonObject
            {
                ["Capacity"] = accountAssets.Assets.CargoCapacity,
                ["Items"] = new JsonArray(accountAssets.CargoItems.Select(item => (JsonNode)new JsonArray(
                    item.SlotIndex, item.ItemId, item.Quantity)).ToArray()),
                ["Gold"] = accountAssets.Assets.CargoGold
            };
            var cargoAttributes = new JsonObject();
            foreach (string attributeKey in CargoAttributes)
            {
                var forAttribute = new JsonObject();
                foreach (MySqlItemInstance item in accountAssets.CargoItems)
                {
                    if (string.IsNullOrEmpty(item.AttributesJson)) continue;
                    try
                    {
                        if (JsonNode.Parse(item.AttributesJson) is not JsonObject parsed ||
                            !parsed.TryGetPropertyValue(attributeKey, out var value) || value == null) continue;
                        forAttribute[(131072 + item.SlotIndex).ToString(CultureInfo.InvariantCulture)] = value.DeepClone();
                    }
                    catch
                    {
                        // A malformed optional attribute must not block selection.
                    }
                }
                cargoAttributes[attributeKey] = forAttribute;
            }
            cargo["Attributes"] = cargoAttributes;
            db.AccountCargoItems[account] = cargo.ToJsonString();
            if (!string.IsNullOrEmpty(snapshot.AdventureGroup.Name))
                db.AdventureGroups[account] = snapshot.AdventureGroup.Name!;
            // B3 账号材料（s9_account_materials）→ 视图共享晶块/灵魂余额；
            // 写穿文档（account_cubes）若存在会在 ApplyMySqlSessionDocuments 中覆盖为更新值。
            if (AccountCubesFromMaterials(accountAssets.Materials) is { } seededCubes)
                db.AccountCubes[account] = seededCubes;

            _file = db;
            _mySqlViewActive = true;
            MySqlViewInstance = this;
            _savePending = false;
            _saveScheduled = false;
            _activitySwitches = null;
            if (documents != null)
            {
                // The recovery document replaces the selected row object inside
                // the view file; the caller must receive that replaced row so
                // session.Selected keeps matching _file.Characters exactly.
                selectedRow = ApplyMySqlSessionDocuments(account, snapshot.Character.CharacterId, selectedRow, documents);
                selectedRow = RestoreMySqlEntryProgress(selectedRow, snapshot.B2);
                selectedRow = RestoreNativeGroundMaterial(selectedRow, snapshot.B3.Items);
                _file.Characters[_file.Characters.FindIndex(c => c.Id == selectedRow.Id)] = selectedRow;
            }
            // B6 奖励回执回播：s9_character_reward_receipts 里的旧状态回执键（dungeon-reward:）
            // 并回 dungeon_reward_receipts；即使崩溃恢复文档比直写旧，也不会丢回执。
            selectedRow = MergeMySqlRewardReceipts(selectedRow, snapshot.Character.CharacterId,
                snapshot.LegacyRewardReceipts);
            return selectedRow;
        }
    }

    // Crash recovery and account-scoped seeding. Runs after the view became
    // active so an exception here leaves the caller's error path a consistent
    // store to end.
    private CharRow ApplyMySqlSessionDocuments(string account, int selectedCharacterId, CharRow selectedRow,
        MySqlSessionDocuments documents)
    {
        if (!string.IsNullOrEmpty(documents.SessionStateJson))
        {
            try
            {
                if (JsonNode.Parse(documents.SessionStateJson) is JsonObject state)
                {
                    int index = _file.Characters.FindIndex(c => c.Id == selectedCharacterId);
                    if (index >= 0)
                    {
                        int level = state.TryGetPropertyValue("level", out var levelNode) &&
                            levelNode is JsonValue levelValue && levelValue.TryGetValue<int>(out int parsed) &&
                            parsed is >= 1 and <= 100 ? parsed : _file.Characters[index].Level;
                        var restored = _file.Characters[index] with
                        {
                            StateJson = state.ToJsonString(),
                            Level = level
                        };
                        _file.Characters[index] = restored;
                        if (selectedRow.Id == selectedCharacterId) selectedRow = restored;
                    }
                }
            }
            catch
            {
                // A malformed recovery document falls back to the normalized rows.
            }
        }
        if (!string.IsNullOrEmpty(documents.AdventureLedgerJson))
        {
            try { _file.AdventureLedgers[account] = documents.AdventureLedgerJson; }
            catch { }
        }
        if (!string.IsNullOrEmpty(documents.AdventureProfileJson))
        {
            try
            {
                if (JsonSerializer.Deserialize<AdventureAccount>(documents.AdventureProfileJson) is { } profile)
                    _file.AdventureAccounts[account] = profile;
            }
            catch { }
        }
        if (!string.IsNullOrEmpty(documents.AccountCubesJson))
        {
            try
            {
                if (JsonSerializer.Deserialize<long[]>(documents.AccountCubesJson) is { } cubes &&
                    cubes.Length == AccountCubesCubeCount)
                    _file.AccountCubes[account] = cubes;
            }
            catch { }
        }
        if (!string.IsNullOrEmpty(documents.AccountCargoJson))
        {
            try
            {
                // The write-through cargo snapshot is newer than the last
                // reconciled s9_account_assets row; it restores the crashed
                // session's account cargo until the next exit reconcile.
                if (JsonNode.Parse(documents.AccountCargoJson) is JsonObject cargo)
                {
                    _file.AccountCargoCapacity[account] = Math.Max(0,
                        cargo["Capacity"]?.GetValue<int>() ?? 0);
                    _file.AccountCargoItems[account] = cargo.ToJsonString();
                }
            }
            catch { }
        }
        return selectedRow;
    }

    // Only these entry domains have dedicated MySQL writers. Leave unrelated
    // legacy quests, cutscenes and skills to their existing recovery policy.
    internal static CharRow RestoreMySqlEntryProgress(CharRow row, MySqlCharacterB2Snapshot b2)
    {
        const uint quest = StorageRuntime.EntryQuestId;
        var accepted = GetAcceptedQuests(row).Where(id => id != quest).ToList();
        var completed = GetCompletedQuests(row).Where(id => id != quest).ToList();
        if (b2.Quests.Any(q => q.QuestId == quest && q.QuestState == "completed")) completed.Add(quest);
        else if (b2.Quests.Any(q => q.QuestId == quest && q.QuestState == "accepted")) accepted.Add(quest);
        string state = WithCompletedQuests(WithAcceptedQuests(row.StateJson, accepted), completed);
        var root = JsonNode.Parse(state)!.AsObject();
        root["tutorial_finished"] = b2.State.TutorialFinished;
        var watched = GetWatchedCutscenes(row).Where(flag => flag != StorageRuntime.TutorialPotionFlag);
        if (StorageRuntime.TutorialPotionSeen(b2.Documents)) watched = watched.Append(StorageRuntime.TutorialPotionFlag);
        WriteWatchedCutscenes(root, watched);
        WriteWisdomReady(root, quest, accepted.Contains(quest) && StorageRuntime.EntryQuestReady(b2) ? true : null);
        return row with { StateJson = root.ToJsonString() };
    }

    internal static CharStore? MySqlViewInstance { get; private set; }

    internal void EndMySqlSessionView()
    {
        lock (_gate)
        {
            if (!_mySqlViewActive) return;
            _mySqlViewActive = false;
            if (ReferenceEquals(MySqlViewInstance, this)) MySqlViewInstance = null;
            _file = new FileDb();
            _savePending = false;
            _saveScheduled = false;
            _activitySwitches = null;
        }
    }

    // Used only when a committed MySQL quest change cannot be replayed through
    // the legacy editor on the view. The database remains the source of truth.
    internal CharRow? ApplyMySqlQuestSnapshot(CharRow expected, MySqlCharacterB2Snapshot b2)
    {
        lock (_gate)
        {
            if (!_mySqlViewActive) return null;
            CharRow? owner = _file.Characters.Find(c => c.Id == expected.Id);
            if (owner == null || owner.AccountId != expected.AccountId || owner.StateJson != expected.StateJson
                || b2.Character.CharacterId != owner.Id) return null;
            uint[] accepted = b2.Quests.Where(q => q.QuestState == "accepted")
                .OrderBy(q => q.Position).Select(q => (uint)q.QuestId).ToArray();
            uint[] completed = b2.Quests.Where(q => q.QuestState == "completed")
                .OrderBy(q => q.Position).Select(q => (uint)q.QuestId).ToArray();
            string state = WithCompletedQuests(WithAcceptedQuests(owner.StateJson, accepted), completed);
            CharRow updated = owner with { StateJson = state, Level = b2.Character.Level };
            _file.Characters[_file.Characters.FindIndex(c => c.Id == owner.Id)] = updated;
            return updated;
        }
    }

    internal CharRow? PublishMySqlPlannedView(CharRow before, CharRow planned)
    {
        if (!_mySqlViewActive) return null;
        return CommitCharacterState(before, planned.StateJson, planned.Level);
    }

    // For this migrated pickup the cache is only a packet projection: no
    // enqueue, SaveFile or B3/B6 legacy write-through after native commit.
    internal CharRow? ApplyCommittedMySqlGroundMaterial(CharRow before, string projected)
    {
        lock (_gate)
        {
            if (!_mySqlViewActive) return null;
            int index = _file.Characters.IndexOf(before);
            if (index < 0) return null;
            return _file.Characters[index] = before with { StateJson = projected };
        }
    }

    internal static CharRow RestoreNativeGroundMaterial(CharRow row, IReadOnlyList<MySqlItemInstance> items)
    {
        var bag = GetInventory(row);
        // A recovery document can predate a native commit (or be written
        // later by the old pump). The typed slots win for this material only.
        var durable = items.Where(i => i.Container == MySqlB3Repository.ContainerInventory).ToArray();
        var slots = bag.Where(i => i.ItemId == StorageRuntime.NativePickupMaterial).Select(i => i.Slot)
            .Concat(durable.Where(i => i.ItemId == StorageRuntime.NativePickupMaterial).Select(i => i.SlotIndex))
            .ToHashSet();
        if (slots.Count == 0) return row;
        bag.RemoveAll(i => slots.Contains(i.Slot));
        bag.AddRange(durable.Where(i => slots.Contains(i.SlotIndex))
            .Select(i => (i.SlotIndex, (long)i.ItemId, (long)i.Quantity)));
        return row with { StateJson = WithInventory(row.StateJson, bag) };
    }

    // 把 s9_character_reward_receipts 回播的旧回执键并进视图行的 dungeon_reward_receipts。
    // 调用方持有 _gate。没有任何新增键时返回 null（调用方保持原行对象）。
    internal static string? MergeMySqlRewardReceiptStateJson(string stateJson, IEnumerable<string> keys)
    {
        if (string.IsNullOrEmpty(stateJson) || keys == null) return null;
        try
        {
            if (JsonNode.Parse(stateJson) is not JsonObject root) return null;
            JsonObject? receipts = root["dungeon_reward_receipts"] as JsonObject;
            bool changed = false;
            foreach (string key in keys)
            {
                if (string.IsNullOrEmpty(key)) continue;
                if (receipts != null && receipts.ContainsKey(key)) continue;
                receipts ??= new JsonObject();
                receipts[key] = true;
                changed = true;
            }
            if (!changed) return null;
            root["dungeon_reward_receipts"] = receipts;
            return root.ToJsonString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private CharRow MergeMySqlRewardReceipts(CharRow selectedRow, int selectedCharacterId,
        IReadOnlyList<string> keys)
    {
        if (keys == null || keys.Count == 0) return selectedRow;
        int index = _file.Characters.FindIndex(c => c.Id == selectedCharacterId);
        if (index < 0) return selectedRow;
        CharRow current = _file.Characters[index];
        string? merged = MergeMySqlRewardReceiptStateJson(current.StateJson, keys);
        if (merged == null) return selectedRow;
        CharRow updated = current with { StateJson = merged };
        _file.Characters[index] = updated;
        return selectedRow.Id == selectedCharacterId ? updated : selectedRow;
    }

    internal static CharRow MySqlEntryHandInBasis(CharRow live, MySqlCharacterB2Snapshot b2)
    {
        // The live view is authoritative: dungeon EXP already leveled it above
        // the durable growth row, and the hand-in commits the absolute values
        // (never a downgrade to the stale durable baseline).
        return live;
    }

    private static int ClampCera(long value) => (int)Math.Clamp(value, 0L, int.MaxValue);

    // s9_account_materials 的 cube/soul 行 → AccountCubes 余额数组（无相关行返回 null）。
    private static long[]? AccountCubesFromMaterials(IReadOnlyList<MySqlAccountMaterial>? materials)
    {
        if (materials == null || materials.Count == 0) return null;
        int[] items = AccountCubeItemIds;
        var cubes = new long[items.Length];
        bool any = false;
        foreach (MySqlAccountMaterial material in materials)
        {
            for (int i = 0; i < items.Length; i++)
            {
                if ((uint)items[i] != material.MaterialId || StorageRuntime.AccountMaterialKind(material.MaterialId)
                    != material.MaterialKind) continue;
                cubes[i] = Math.Max(0, material.Quantity);
                any = true;
            }
        }
        return any ? cubes : null;
    }

    private string BuildMySqlLegacyState(MySqlCharacter character, MySqlSessionSnapshot? snapshot, long gold, int cera)
    {
        JsonObject root = JsonNode.Parse(NewState(character.Job, character.Level, checked((byte)character.GrowType)))!.AsObject();
        root["job"] = character.Job;
        root["level"] = character.Level;
        root["grow_type"] = checked((byte)character.GrowType);
        root["created"] = new DateTimeOffset(DateTime.SpecifyKind(character.CreatedAtUtc, DateTimeKind.Utc))
            .ToUnixTimeSeconds();
        root["gold"] = (int)Math.Clamp(gold, 0L, int.MaxValue);
        root["cera"] = cera;
        if (snapshot == null)
            return root.ToJsonString();

        root["exp"] = snapshot.B2.Growth.Exp;
        root["town_id"] = snapshot.B2.State.TownId;
        root["area_id"] = snapshot.B2.State.AreaId;
        root["pos_x"] = snapshot.B2.State.PosX;
        root["pos_y"] = snapshot.B2.State.PosY;
        root["tutorial_finished"] = snapshot.B2.State.TutorialFinished;
        if (StorageRuntime.TutorialPotionSeen(snapshot.B2.Documents))
            WriteWatchedCutscenes(root, [StorageRuntime.TutorialPotionFlag]);
        root["sp_spent"] = snapshot.B2.State.SpSpent;

        root["fatigue"] = snapshot.Fatigue.Fatigue;
        root["fatigue_day"] = snapshot.Fatigue.DayKey;
        root["duel_grade"] = snapshot.Duel.Grade;
        root["duel_win_point"] = snapshot.Duel.WinPoint;
        root["duel_wins"] = snapshot.Duel.Wins;
        root["duel_losses"] = snapshot.Duel.Losses;

        // B6 计数器映射：s9_character_counters → 旧版 DungeonCounts 字段（仅当前周期生效）。
        var counterNow = DateTimeOffset.UtcNow;
        root["dungeon_counts_day"] = CharStore.DungeonCountsDay(counterNow);
        root["dungeon_counts_week"] = CharStore.DungeonCountsWeek(counterNow);
        root["prey_week"] = CharStore.PreyWeek(counterNow);
        foreach (MySqlCharacterCounter counter in snapshot.Counters)
        {
            string? periodKey = StorageRuntime.DungeonCounterPeriodKey(counter.CounterKey, counterNow);
            if (periodKey != null && periodKey == counter.PeriodKey && counter.Used > 0)
                root[counter.CounterKey] = counter.Used;
        }

        var quests = snapshot.B2.Quests.OrderBy(q => q.Position).ToList();
        var accepted = new JsonArray();
        foreach (MySqlCharacterQuest quest in quests.Where(q => q.QuestState == "accepted"))
            accepted.Add(quest.QuestId);
        var completed = new JsonArray();
        foreach (MySqlCharacterQuest quest in quests.Where(q => q.QuestState == "completed"))
            completed.Add(quest.QuestId);
        root["accepted_quests"] = accepted;
        root["completed_quests"] = completed;
        if (StorageRuntime.EntryQuestReady(snapshot.B2))
            WriteWisdomReady(root, StorageRuntime.EntryQuestId, true);

        var skills = new JsonArray();
        var duelSkills = new JsonArray();
        foreach (MySqlCharacterSkill skill in snapshot.B2.Skills.OrderBy(s => s.SlotIndex))
        {
            var row = new JsonArray(skill.SkillId, skill.Level, skill.SlotIndex);
            if (string.Equals(skill.SkillSet, "duel", StringComparison.Ordinal))
                duelSkills.Add(row);
            else
                skills.Add(row);
        }
        root["skills"] = skills;
        if (duelSkills.Count > 0)
            root["duel_skills"] = duelSkills;

        var equipment = new JsonArray();
        var inventory = new JsonArray();
        var avatarInventory = new JsonArray();
        var personalCargo = new JsonArray();
        foreach (MySqlItemInstance item in snapshot.B3.Items)
        {
            switch (item.Container)
            {
            case MySqlB3Repository.ContainerEquipment:
                equipment.Add(new JsonArray(item.SlotIndex, item.ItemId));
                break;
            case MySqlB3Repository.ContainerInventory:
                inventory.Add(new JsonArray(item.SlotIndex, item.ItemId, item.Quantity));
                break;
            case MySqlB3Repository.ContainerAvatar:
                // Legacy avatar rows carry 6 numbers (slot,item,period,purchased,ability,extra).
                // MySQL creation never seeds avatar items yet; keep only well-formed rows.
                avatarInventory.Add(new JsonArray(item.SlotIndex, item.ItemId, 0, 0, 0, 0));
                break;
            case MySqlB3Repository.ContainerPersonalCargo:
                personalCargo.Add(new JsonArray(item.SlotIndex, item.ItemId, item.Quantity));
                break;
            }
        }
        root["equipment"] = equipment;
        root["inventory"] = inventory;
        root["avatar_inventory"] = avatarInventory;
        if (personalCargo.Count > 0)
            root["personal_cargo_items"] = personalCargo;
        root["inventory_expansion_stage"] = snapshot.B3.Containers.InventoryExpansionStage;
        root["avatar_expansion_stage"] = snapshot.B3.Containers.AvatarExpansionStage;
        root["personal_cargo_expansion_stage"] = snapshot.B3.Containers.PersonalCargoExpansionStage;

        if (snapshot.B2.Documents.TryGetValue(StorageRuntime.LastPublicTownDocumentKey, out var town) && town?.FormatVersion == 1)
        {
            try
            {
                if (JsonNode.Parse(town.BodyJson) is JsonObject location)
                    root[StorageRuntime.LastPublicTownDocumentKey] = location;
            }
            catch
            {
                // A malformed optional document must not block selection.
            }
        }
        return root.ToJsonString();
    }
}
