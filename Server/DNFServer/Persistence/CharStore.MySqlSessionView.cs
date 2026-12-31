#nullable enable
using System;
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
public sealed partial class CharStore
{
    private bool _mySqlViewActive;

    internal bool MySqlViewActive => _mySqlViewActive;

    internal CharRow BeginMySqlSessionView(string account, MySqlRosterSnapshot roster,
        MySqlSessionSnapshot snapshot, MySqlAccountAssetSnapshot accountAssets)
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
                ["Items"] = new JsonArray(),
                ["Gold"] = accountAssets.Assets.CargoGold
            };
            db.AccountCargoItems[account] = cargo.ToJsonString();
            if (!string.IsNullOrEmpty(snapshot.AdventureGroup.Name))
                db.AdventureGroups[account] = snapshot.AdventureGroup.Name!;

            _file = db;
            _mySqlViewActive = true;
            _savePending = false;
            _saveScheduled = false;
            _activitySwitches = null;
            return selectedRow;
        }
    }

    internal void EndMySqlSessionView()
    {
        lock (_gate)
        {
            if (!_mySqlViewActive) return;
            _mySqlViewActive = false;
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

    internal static CharRow MySqlEntryHandInBasis(CharRow live, MySqlCharacterB2Snapshot b2)
    {
        // Unmigrated dungeon kill/settlement EXP may exist only in the view.
        // It cannot become durable by being included in a 3145 hand-in.
        var root = JsonNode.Parse(live.StateJson)!.AsObject();
        root["exp"] = b2.Growth.Exp;
        root["level"] = b2.Character.Level;
        root["grow_type"] = b2.Character.GrowType;
        root["skills"] = new JsonArray(b2.Skills.Where(s => s.SkillSet == "normal").OrderBy(s => s.SlotIndex)
            .Select(s => (JsonNode)new JsonArray(s.SkillId, s.Level, s.SlotIndex)).ToArray());
        root["sp_spent"] = b2.State.SpSpent;
        return live with { Level = b2.Character.Level, Job = b2.Character.Job, StateJson = root.ToJsonString() };
    }

    private static int ClampCera(long value) => (int)Math.Clamp(value, 0L, int.MaxValue);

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
            root["wisdom_map_ready"] = new JsonObject { [StorageRuntime.EntryQuestId.ToString(CultureInfo.InvariantCulture)] = true };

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
