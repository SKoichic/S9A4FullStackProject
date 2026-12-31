#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    private bool MySqlTutorialRewardContext(GameSession s, out MySqlSessionSnapshot selected, out CharRow view)
    {
        if (s.MySqlSession is {} snapshot && s.Selected is {} row && _storageRuntime != null
            && row.Id == snapshot.Character.CharacterId && row.Id == s.MySqlSelectedCharacterId
            && row.AccountId == snapshot.Character.AccountId && s.Account == row.AccountId)
        {
            selected = snapshot;
            view = row;
            return true;
        }
        selected = null!;
        view = null!;
        return false;
    }

    private async Task<(CharRow? Row, int Slot, long Count, bool New)> ReceiveMySqlTutorialPotionAsync(GameSession s)
    {
        if (!MySqlTutorialRewardContext(s, out var selected, out var view)) return default;
        try
        {
            var grant = await _storageRuntime!.ReceiveTutorialPotionAsync(view).ConfigureAwait(false);
            if (grant.Receipt == null) return (view, -1, 0, false);
            var documents = new Dictionary<string, MySqlCharacterDocument>(selected.B2.Documents)
            {
                [grant.Receipt.DocKey] = grant.Receipt
            };
            var assets = selected.B3;
            if (grant.Item is {} potion)
            {
                var items = assets.Items.Where(item =>
                    item.Container != MySqlB3Repository.ContainerInventory || item.SlotIndex != potion.SlotIndex)
                    .Append(potion).ToArray();
                assets = assets with { Items = items };
            }
            s.MySqlSession = selected with { B2 = selected.B2 with { Documents = documents }, B3 = assets };
            var row = PublishMySqlTutorialReward(s, view, seen: true, potion: grant.Item);
            return (row, grant.Item?.SlotIndex ?? -1, grant.Item?.Quantity ?? 0, grant.New);
        }
        catch (MySqlDomainException ex)
        {
            _log.Write("DIAG mysql-tutorial-potion-rejected code=" + ex.Code);
            return default;
        }
    }

    private async Task<bool> ReceiveMySqlTutorialGoldAsync(GameSession s, uint dropKey)
    {
        if (!MySqlTutorialRewardContext(s, out var selected, out var view)) return false;
        try
        {
            var gold = await _storageRuntime!.ReceiveTutorialGoldAsync(selected, s.DungeonEnteredAt, dropKey)
                .ConfigureAwait(false);
            var wallets = new Dictionary<string, MySqlCharacterWallet>(selected.B3.Wallets) { [gold.Currency] = gold };
            s.MySqlSession = selected with { B3 = selected.B3 with { Wallets = wallets } };
            PublishMySqlTutorialReward(s, view, wallet: gold);
            return true;
        }
        catch (MySqlDomainException ex)
        {
            _log.Write("DIAG mysql-tutorial-gold-rejected code=" + ex.Code);
            return false;
        }
    }

    private async Task<CharRow?> UseMySqlTutorialPotionAsync(GameSession s, ushort slot, long quantity)
    {
        if (!CurrentPlayer(s) || !MySqlTutorialRewardContext(s, out var selected, out var view)) return null;
        var rule = RegularPotions.Items[StorageRuntime.TutorialPotionItem];
        long now = Environment.TickCount64;
        if (s.PotionReadyAt.GetValueOrDefault(rule.Key) > now || view.Level < rule.Level
            || CharStore.PlanMySqlTutorialPotionUse(view,slot) is not {} planned) return null;
        try
        {
            s.MySqlSession = await _storageRuntime!.UseTutorialPotionAsync(selected,slot,quantity).ConfigureAwait(false);
            var row = _store.PublishMySqlPlannedView(view,planned)
                ?? throw new MySqlStorageException("Committed potion debit could not be applied to its session view.");
            s.PotionReadyAt[rule.Key] = now + rule.Delay;
            return row;
        }
        catch (MySqlDomainException ex)
        {
            _log.Write("DIAG mysql-tutorial-potion-use-rejected code=" + ex.Code);
            return null;
        }
    }

    private CharRow PublishMySqlTutorialReward(GameSession s, CharRow view, bool seen = false,
        MySqlItemInstance? potion = null, MySqlCharacterWallet? wallet = null)
    {
        // Do not publish success over a stale view or retry an uncertain write.
        // The existing session error path closes it and a fresh select reads MySQL.
        var row = _store.ApplyMySqlTutorialReward(view, seen, potion, wallet)
            ?? throw new MySqlStorageException("Committed tutorial reward could not be applied to its session view.");
        s.Selected = row;
        int index = s.Roster.FindIndex(current => current.Id == row.Id);
        if (index >= 0) s.Roster[index] = row;
        return row;
    }
}
