#nullable enable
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
    internal const byte TutorialPotionFlag = 38;
    internal const uint TutorialPotionItem = 8474;
    internal const string TutorialPotionDocumentKey = "tutorial_potion";
    private const int TutorialPotionStackLimit = 1000;

    internal static bool TutorialPotionSeen(IReadOnlyDictionary<string, MySqlCharacterDocument> documents) =>
        documents.TryGetValue(TutorialPotionDocumentKey, out var receipt) && ReadTutorialPotionFlag(receipt);

    private static bool ReadTutorialPotionFlag(MySqlCharacterDocument receipt)
    {
        if (receipt.FormatVersion != 1) return false;
        using var body = JsonDocument.Parse(receipt.BodyJson);
        return body.RootElement.ValueKind == JsonValueKind.Object
            && body.RootElement.TryGetProperty("flag", out var flag)
            && flag.ValueKind == JsonValueKind.Number && flag.TryGetInt32(out int value) && value == TutorialPotionFlag;
    }

    internal static int TutorialGoldAmount(uint key) => key switch { 415u => 18, 421u => 17, _ => 0 };

    internal async Task<(MySqlCharacterDocument? Receipt, MySqlItemInstance? Item, bool New)> ReceiveTutorialPotionAsync(
        CharRow view, CancellationToken cancellationToken = default)
    {
        string account = view.AccountId;
        int id = view.Id;
        await using var uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
        await LockSelectableCharacterAsync(uow, account, id, cancellationToken).ConfigureAwait(false);
        var state = await MySqlB2Repository.LockStateAsync(uow, id, cancellationToken).ConfigureAwait(false);
        var receipt = await LockPotionReceiptAsync(uow, id, cancellationToken).ConfigureAwait(false);
        if (receipt != null && !ReadTutorialPotionFlag(receipt))
            throw new MySqlDomainException("tutorial_receipt_invalid", "Unknown tutorial potion receipt.");
        if (receipt != null || state.TutorialFinished)
            return (receipt, null, false);

        var containers = await MySqlB3Repository.LockContainersAsync(uow, id, cancellationToken).ConfigureAwait(false)
            ?? throw new MySqlDomainException("character_assets_incomplete", "Character containers are missing.");
        var inventory = await MySqlB3Repository.LockTutorialInventoryAsync(uow, id, cancellationToken).ConfigureAwait(false);
        var viewInventory = CharStore.GetInventory(view).ToLookup(i => i.Slot);
        JsonObject viewState = JsonNode.Parse(view.StateJson)!.AsObject();
        int extra = Math.Min(Math.Clamp(containers.InventoryExpansionStage, 0, 3) * 8,
            CharStore.GetExpansionExtraSlots(view));
        int last = 96 + extra;
        bool PotionSlot(int slot) => slot is >= 3 and <= 8 || slot >= 65 && slot <= last;
        // Other legacy commands can still alter the temporary view. Ignore any
        // slot where those unpersisted changes disagree with durable inventory.
        var stack = inventory.FirstOrDefault(item => item.ItemId == TutorialPotionItem
            && item.Quantity is > 0 and < TutorialPotionStackLimit && PotionSlot(item.SlotIndex)
            && !CharStore.TutorialBagSlotLocked(viewState, item.SlotIndex)
            && viewInventory[item.SlotIndex].SequenceEqual(new[] { (item.SlotIndex, (long)item.ItemId, (long)item.Quantity) }));
        MySqlItemInstance granted;
        if (stack != null)
        {
            granted = await MySqlB3Repository.AdjustInventoryQuantityAsync(uow, account, id,
                stack.InstanceId, stack.Revision, 1, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var occupied = inventory.Select(i => i.SlotIndex).ToHashSet();
            int slot = Enumerable.Range(3, last - 2).FirstOrDefault(slot => PotionSlot(slot)
                && !occupied.Contains(slot) && !viewInventory.Contains(slot)
                && !CharStore.TutorialBagSlotLocked(viewState, slot), -1);
            if (slot < 0)
                throw new MySqlDomainException("inventory_full", "No unlocked tutorial potion slot is available.");
            granted = await MySqlB3Repository.AddCharacterItemAsync(uow, account, id, MySqlB3Repository.ContainerInventory,
                slot, TutorialPotionItem, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        receipt = await MySqlB2Repository.SaveDocumentAsync(uow, account, id, TutorialPotionDocumentKey, 1,
            "{\"flag\":38}", 0, cancellationToken).ConfigureAwait(false);
        await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (receipt, granted, stack == null);
    }

    private static async Task<MySqlCharacterDocument?> LockPotionReceiptAsync(MySqlUnitOfWork uow, int id,
        CancellationToken cancellationToken)
    {
        using var command = uow.CreateCommand(
            "SELECT `format_version`, CAST(`body` AS CHAR), `revision`, `updated_at_utc` FROM `s9_character_documents` "
            + "WHERE `character_id` = @character AND `doc_key` = @key FOR UPDATE");
        command.Parameters.AddWithValue("@character", id);
        command.Parameters.AddWithValue("@key", TutorialPotionDocumentKey);
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return !await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? null
            : new MySqlCharacterDocument(TutorialPotionDocumentKey, reader.GetInt32(0), reader.GetString(1),
                reader.GetUInt64(2), DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc));
    }

    internal async Task<MySqlCharacterWallet> ReceiveTutorialGoldAsync(MySqlSessionSnapshot selected, DateTimeOffset enteredAt,
        uint dropKey, CancellationToken cancellationToken = default)
    {
        int amount = TutorialGoldAmount(dropKey);
        if (amount == 0 || enteredAt == default)
            throw new MySqlDomainException("tutorial_drop_invalid", "Unknown fixed tutorial drop or run.");
        string account = selected.Character.AccountId;
        int id = selected.Character.CharacterId;
        string key = FormattableString.Invariant($"tutorial-7115:{enteredAt.UtcTicks}:{dropKey}");
        string payload = FormattableString.Invariant($"{{\"dungeon\":7115,\"key\":{dropKey}}}");
        await using var uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
        await LockSelectableCharacterAsync(uow, account, id, cancellationToken).ConfigureAwait(false);
        await MySqlB6Repository.GrantRewardAsync(uow, account, id, key, payload, gold: amount,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var wallet = await MySqlB3Repository.LockCharacterWalletAsync(uow, id, MySqlB3Repository.CurrencyGold, cancellationToken)
            .ConfigureAwait(false) ?? throw new MySqlDomainException("wallet_not_found", "Character gold wallet is missing.");
        await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
        return wallet;
    }

    internal async Task<MySqlSessionSnapshot> UseTutorialPotionAsync(MySqlSessionSnapshot selected,
        int slot, long viewQuantity, CancellationToken ct = default)
    {
        string account = selected.Character.AccountId;
        int id = selected.Character.CharacterId;
        var potion = selected.B3.Items.SingleOrDefault(i => i.Container == MySqlB3Repository.ContainerInventory && i.SlotIndex == slot);
        if (potion == null || potion.ItemId != TutorialPotionItem || potion.Quantity != viewQuantity)
            throw new MySqlDomainException("tutorial_potion_stale", "The tutorial potion stack differs from its durable view.");
        await using var uow = await Lease.BeginUnitOfWorkAsync(ct).ConfigureAwait(false);
        await LockSelectableCharacterAsync(uow, account, id, ct).ConfigureAwait(false);
        MySqlItemInstance? next = null;
        if (potion.Quantity == 1)
            await MySqlB3Repository.RemoveCharacterItemAsync(uow, account, id, potion.InstanceId, potion.Revision, ct).ConfigureAwait(false);
        else
            next = await MySqlB3Repository.AdjustInventoryQuantityAsync(uow, account, id, potion.InstanceId, potion.Revision, -1, ct).ConfigureAwait(false);
        await uow.CommitAsync(ct).ConfigureAwait(false);
        var items = selected.B3.Items.Where(i => i.InstanceId != potion.InstanceId);
        if (next != null) items = items.Append(next);
        return selected with { B3 = selected.B3 with { Items = items.ToArray() } };
    }
}

internal static partial class MySqlB3Repository
{
    // Caller has already locked account, character and containers in that order.
    internal static async Task<IReadOnlyList<MySqlItemInstance>> LockTutorialInventoryAsync(
        MySqlUnitOfWork uow, int id, CancellationToken cancellationToken)
    {
        using var command = uow.CreateCommand(
            "SELECT `instance_id`, 'character', CAST(`character_id` AS CHAR), `container`, `slot_index`, `item_id`, `quantity`, "
            + "CAST(`attributes` AS CHAR), `revision`, `created_at_utc`, `updated_at_utc` FROM `s9_character_items` "
            + "WHERE `character_id` = @character AND `container` = 'inventory' ORDER BY `slot_index` FOR UPDATE");
        command.Parameters.AddWithValue("@character", id);
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var inventory = new List<MySqlItemInstance>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            inventory.Add(MapItem(reader));
        return inventory;
    }
}
