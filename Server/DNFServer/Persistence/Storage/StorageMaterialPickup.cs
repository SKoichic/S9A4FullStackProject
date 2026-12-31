#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FreshRoot;

internal sealed partial class StorageRuntime
{
    // Certified ordinary independent-drop material, not shared cubes/souls,
    // timed objects, equipment or a card with secondary awards.
    internal const uint NativePickupMaterial = 3051;

    internal async Task<MySqlItemInstance?> ReceiveGroundMaterialAsync(string account, int id, DateTimeOffset entered,
        uint dropKey, uint itemId, int quantity, (int Slot, long Before)? placement, CancellationToken ct = default)
    {
        if (itemId != NativePickupMaterial || quantity != 1 || entered == default || dropKey == 0)
            throw new MySqlDomainException("ground_material_invalid", "Unsupported material drop.");

        string key = FormattableString.Invariant($"pickup:{entered.UtcTicks}:{dropKey}");
        await using var uow = await Lease.BeginUnitOfWorkAsync(ct).ConfigureAwait(false);
        await LockSelectableCharacterAsync(uow, account, id, ct).ConfigureAwait(false);
        if (!await MySqlB6Repository.TryRecordGroundMaterialAsync(uow, id, key, itemId, quantity, ct).ConfigureAwait(false))
            return null;
        // The receipt is still uncommitted: full bag, stale view, or a failed
        // credit rolls it back so the same ground object can be retried.
        if (placement is not { } plan)
            throw new MySqlDomainException("inventory_full", "No unlocked material slot is available.");
        var containers = await MySqlB3Repository.LockContainersAsync(uow, id, ct).ConfigureAwait(false);
        if (containers == null || plan.Slot < 121 || plan.Slot > 152 + 8 * Math.Clamp(containers.InventoryExpansionStage, 0, 3)
            || plan.Before < 0 || plan.Before > int.MaxValue - quantity)
            throw new MySqlDomainException("ground_material_slot", "Material slot or quantity is outside its durable bounds.");

        MySqlItemInstance granted;
        if (plan.Before == 0)
            granted = await MySqlB3Repository.AddCharacterItemAsync(uow, account, id,
                MySqlB3Repository.ContainerInventory, plan.Slot, itemId, quantity, cancellationToken: ct).ConfigureAwait(false);
        else
        {
            var inventory = await MySqlB3Repository.LockTutorialInventoryAsync(uow, id, ct).ConfigureAwait(false);
            var stack = inventory.SingleOrDefault(i => i.SlotIndex == plan.Slot);
            if (stack == null || stack.ItemId != itemId || stack.Quantity != plan.Before)
                throw new MySqlDomainException("ground_material_stale", "The durable material stack differs from the plan.");
            granted = await MySqlB3Repository.AdjustInventoryQuantityAsync(uow, account, id, stack.InstanceId,
                stack.Revision, quantity, ct).ConfigureAwait(false);
        }
        await uow.CommitAsync(ct).ConfigureAwait(false);
        return granted;
    }
}

internal static partial class MySqlB6Repository
{
    // Use the same table key as old pickups so upgrades do not pay them twice.
    // Native payloads deliberately omit the legacy marker (no JSON replay).
    internal static async Task<bool> TryRecordGroundMaterialAsync(MySqlUnitOfWork uow, int id,
        string key, uint itemId, int quantity, CancellationToken ct)
    {
        string receiptKey = LegacyRewardReceiptKey(key);
        string payload = FormattableString.Invariant($"{{\"kind\":\"ground-material-v1\",\"key\":\"{key}\",\"item\":{itemId},\"quantity\":{quantity}}}");
        string hash = SHA256Hex(payload);
        var existing = await ReadRewardReceiptAsync(uow, id, receiptKey, ct).ConfigureAwait(false);
        if (existing.Hash != null)
        {
            if (existing.Hash == hash || (existing.Payload != null && ReadLegacyRewardReceiptKey(existing.Payload) == key))
                return false;
            throw Error("reward_receipt_conflict", "The ground receipt is already bound to a different reward.");
        }
        await InsertRewardReceiptAsync(uow, id, receiptKey, payload, hash, ct).ConfigureAwait(false);
        return true;
    }
}
