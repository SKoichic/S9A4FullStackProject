#nullable enable
using System.Linq;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    private async Task<CharRow?> TryReceiveMySqlGroundMaterialAsync(GameSession s, DungeonGroundDrop drop)
    {
        if (!MySqlTutorialRewardContext(s, out var selected, out var view) || !CurrentPlayer(s) || s.PlayerDead)
            return null;
        var bag = CharStore.GetInventory(view);
        var proposed = bag.ToList();
        (int Slot, long Before)? placement = null;
        string? projected = null;
        if (CharStore.PlaceInBag(view, proposed, drop.Item, drop.Count, out var position) &&
            (projected = CharStore.WriteReceivedItems(view, view.StateJson, proposed)) != null)
            placement = (position.Slot, bag.SingleOrDefault(i => i.Slot == position.Slot).Count);

        try
        {
            var item = await _storageRuntime!.ReceiveGroundMaterialAsync(view.AccountId, view.Id, s.DungeonEnteredAt,
                drop.Key, checked((uint)drop.Item), checked((int)drop.Count), placement);
            if (item == null) return null; // Durable replay: do not emit another pickup grant.
            var items = selected.B3.Items.Where(i => i.Container != item.Container || i.SlotIndex != item.SlotIndex)
                .Append(item).ToArray();
            s.MySqlSession = selected with { B3 = selected.B3 with { Items = items } };
            return _store.ApplyCommittedMySqlGroundMaterial(view, projected!)
                ?? throw new MySqlStorageException("Committed ground material could not be projected.");
        }
        catch (MySqlDomainException ex)
        {
            _log.Write("DIAG mysql-ground-material-rejected code=" + ex.Code);
            return null;
        }
    }
}
