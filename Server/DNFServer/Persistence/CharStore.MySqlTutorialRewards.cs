#nullable enable
using System;
using System.Linq;
using System.Text.Json.Nodes;

namespace FreshRoot;

public sealed partial class CharStore
{
    internal static bool TutorialBagSlotLocked(JsonObject root, int slot) => LockedForCraft(root, slot);

    internal static CharRow? PlanMySqlTutorialPotionUse(CharRow row, int slot)
    {
        const uint item = StorageRuntime.TutorialPotionItem;
        if (!AllowedBagPosition(row,item,slot)) return null;
        var started = DateTimeOffset.UtcNow;
        var root = PrepareBagRemoval(row, [(0u,slot,(long)item,1L)], out var bag);
        if (root == null || WriteDebitedInventory(row,root,bag,started) is not {} state) return null;
        return row with { StateJson = state };
    }

    // The persistent mutation has already committed. Patch only the legacy
    // fields it owns; never stage/save the temporary FileDb as durable state.
    internal CharRow? ApplyMySqlTutorialReward(CharRow expected, bool seen = false,
        MySqlItemInstance? potion = null, MySqlCharacterWallet? wallet = null)
    {
        lock (_gate)
        {
            if (!_mySqlViewActive) return null;
            int index = _file.Characters.FindIndex(row => row.Id == expected.Id && row.AccountId == expected.AccountId);
            if (index < 0 || _file.Characters[index] != expected) return null;
            JsonObject state = JsonNode.Parse(expected.StateJson)!.AsObject();
            if (seen)
            {
                var watched = GetWatchedCutscenes(expected);
                if (!watched.Contains(StorageRuntime.TutorialPotionFlag))
                    WriteWatchedCutscenes(state, watched.Append(StorageRuntime.TutorialPotionFlag));
            }
            if (potion != null)
            {
                if (state["inventory"] is not JsonArray bag) return null;
                JsonArray? existing = bag.OfType<JsonArray>()
                    .SingleOrDefault(row => row.Count >= 3 && row[0]?.GetValue<int>() == potion.SlotIndex);
                if (existing == null)
                    bag.Add(new JsonArray(potion.SlotIndex, potion.ItemId, potion.Quantity));
                else
                {
                    if (existing[1]?.GetValue<long>() != potion.ItemId) return null;
                    existing[2] = potion.Quantity;
                }
            }
            if (wallet != null)
                state["gold"] = checked((int)wallet.Balance);
            var row = expected with { StateJson = state.ToJsonString() };
            _file.Characters[index] = row;
            return row;
        }
    }
}
