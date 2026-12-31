#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    // Invoked by the B4–B6 selftest against its disposable database, never a live account.
    private async Task MySqlTutorialRewardsSelfTestAsync(Stream stream, GameSession s, StorageRuntime runtime,
        CancellationToken cancellationToken)
    {
        _ = stream;
        var initial = s.MySqlSession ?? throw new InvalidOperationException("Tutorial test needs a selected character.");
        int id = initial.Character.CharacterId;
        string account = initial.Character.AccountId;
        var beforeWallet = initial.B3.Wallets[MySqlB3Repository.CurrencyGold];
        var beforeBag = CharStore.GetInventory(s.Selected!);
        uint[] beforeQuests = s.AcceptedQuests.ToArray();
        var saved = (s.Phase, s.DungeonId, s.DungeonEnteredAt, s.Room, s.MapId,
            s.RoomKills, s.PickedDrops, s.Op43Count, s.ItemLockRestorePending);
        using var frames = new MemoryStream();
        byte[] potionRequest = [0, 38, 0, 0, 0, 1];
        async Task CheckPackets(ushort op, byte[] body, Func<(byte Class, ushort Opcode, byte[] Payload)[]> expected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            frames.SetLength(0);
            ushort sequence = s.Seq;
            await DispatchCoreAsync(frames, s, "mysql-tutorial-selftest", op, body).ConfigureAwait(false);
            byte[] encoded = expected().SelectMany(packet =>
                Wire.EncodeServer(packet.Class, packet.Opcode, sequence++, packet.Payload)).ToArray();
            TutorialTestAssert(frames.ToArray().SequenceEqual(encoded), $"unexpected packet sequence for C{op}");
        }

        try
        {
            s.Phase = "Dungeon";
            s.DungeonId = 7115;
            s.DungeonEnteredAt = DateTimeOffset.UtcNow;
            s.Room = 1;
            s.MapId = 53128;
            s.RoomKills = new HashSet<uint>();
            s.PickedDrops = new HashSet<uint>();
            s.Op43Count = 0;
            await CheckPackets(143, potionRequest, () => [(1, 143, [1, 0])]);
            TutorialTestAssert(!CharStore.GetWatchedCutscenes(s.Selected!).Contains(StorageRuntime.TutorialPotionFlag),
                "wrong-room C143 must not leave the one-time flag in the view");
            s.Room = 2;
            s.MapId = 53129;
            await CheckPackets(43, BitConverter.GetBytes(415u), () => [(1, 43, Packets.Fail(22))]);
            TutorialTestAssert(s.Op43Count == 0 && CharStore.GetGold(s.Selected!) == beforeWallet.Balance,
                "pre-kill C43 cannot award gold");

            await CheckPackets(143, potionRequest, () =>
            {
                var row = s.Selected!;
                var inventory = CharStore.GetInventory(row);
                var potion = inventory.Single(i => i.ItemId == StorageRuntime.TutorialPotionItem);
                var ack = (byte[])S100LogBytes.Op143_Room3_12.Clone();
                BitConverter.GetBytes((ushort)potion.Slot).CopyTo(ack, 2);
                var bag = Packets.ItemMain13((uint)CharStore.GetGold(row), inventory,
                    CharStore.GetExpansionExtraSlots(row), CharStore.GetUnsealed(row), CharStore.GetDurability(row));
                return [(1, 143, ack), (0, 13, ProjectCraftPacket(s, 0, 13, bag))];
            });
            var firstB2 = await MySqlB2Repository.LoadCharacterStateAsync(runtime.Factory, account, id, cancellationToken);
            var firstB3 = await MySqlB3Repository.LoadCharacterAssetsAsync(runtime.Factory, account, id, cancellationToken);
            var issuedPotion = firstB3.Items.Single(i => i.Container == MySqlB3Repository.ContainerInventory
                && i.ItemId == StorageRuntime.TutorialPotionItem);
            TutorialTestAssert(issuedPotion.Quantity == 1 && issuedPotion.SlotIndex is >= 3 and <= 8
                && StorageRuntime.TutorialPotionSeen(firstB2.Documents) && firstB2.State == initial.B2.State
                && firstB2.Quests.SequenceEqual(initial.B2.Quests) && s.AcceptedQuests.SequenceEqual(beforeQuests)
                && beforeBag.All(CharStore.GetInventory(s.Selected!).Contains) && s.MySqlSession!.B3.Items.Contains(issuedPotion),
                "C143 commits receipt and correct slot without rewriting unrelated state");
            await CheckPackets(143, potionRequest, () => [(1, 143, [1, 0])]);
            var duplicateB2 = await MySqlB2Repository.LoadCharacterStateAsync(runtime.Factory, account, id, cancellationToken);
            var duplicateB3 = await MySqlB3Repository.LoadCharacterAssetsAsync(runtime.Factory, account, id, cancellationToken);
            TutorialTestAssert(firstB2.Documents[StorageRuntime.TutorialPotionDocumentKey]
                == duplicateB2.Documents[StorageRuntime.TutorialPotionDocumentKey]
                && firstB3.Items.SequenceEqual(duplicateB3.Items), "C143 replay must not add or alter any item");

            Task Pickup(uint key, uint amount, long balance) => CheckPackets(43, BitConverter.GetBytes(key), () =>
                [(1, 43, [1]), (0, 39, Packets.PickupGoldResult39(key, (ushort)id, amount)),
                    (0, 14, Packets.GoldWallet14(checked((uint)balance)))]);
            s.RoomKills.Add(412u);
            await Pickup(415, 18, beforeWallet.Balance + 18);
            // Force the durable replay path, not just the in-memory picked set.
            s.PickedDrops.Remove(415);
            await Pickup(415, 18, beforeWallet.Balance + 18);
            await CheckPackets(43, BitConverter.GetBytes(421u), () => [(1, 43, Packets.Fail(22))]);
            s.Room = 3;
            s.MapId = 53130;
            s.RoomKills.Clear();
            s.RoomKills.Add(416u);
            await Pickup(421, 17, beforeWallet.Balance + 35);
            var finalB3 = await MySqlB3Repository.LoadCharacterAssetsAsync(runtime.Factory, account, id, cancellationToken);
            var gold = finalB3.Wallets[MySqlB3Repository.CurrencyGold];
            TutorialTestAssert(gold.Balance == beforeWallet.Balance + 35 && gold.Revision == beforeWallet.Revision + 2
                && gold == s.MySqlSession!.B3.Wallets[MySqlB3Repository.CurrencyGold]
                && finalB3.Items.SequenceEqual(firstB3.Items), "C43 credits each published object exactly once");
        }
        finally
        {
            (s.Phase, s.DungeonId, s.DungeonEnteredAt, s.Room, s.MapId, s.RoomKills, s.PickedDrops,
                s.Op43Count, s.ItemLockRestorePending) = saved;
        }
        await MySqlTutorialRewardStorageSelfTestAsync(runtime, cancellationToken).ConfigureAwait(false);
    }

    private static void AssertMySqlTutorialRewardsReselected(GameSession s)
    {
        var selected = s.MySqlSession!;
        var row = s.Selected!;
        var gold = selected.B3.Wallets[MySqlB3Repository.CurrencyGold];
        TutorialTestAssert(StorageRuntime.TutorialPotionSeen(selected.B2.Documents)
            && CharStore.GetWatchedCutscenes(row).Contains(StorageRuntime.TutorialPotionFlag)
            && CharStore.GetInventory(row).Count(i => i.ItemId == StorageRuntime.TutorialPotionItem && i.Count == 1) == 1
            && CharStore.GetGold(row) == gold.Balance && gold.Balance >= 35, "reselect restores both tutorial rewards");
    }

    private static async Task MySqlTutorialRewardStorageSelfTestAsync(StorageRuntime runtime, CancellationToken ct)
    {
        const string account = "acct-tutorial-reward";
        TutorialTestAssert(await runtime.RegisterLocalAsync(account, "tutorial-test-123", ct), "create tutorial test account");
        int fullId = (await runtime.CreateCharacterAsync(account, "TutorFull", 0, 0, 0, ct)).CharacterId;
        int stackId = (await runtime.CreateCharacterAsync(account, "TutorStack", 0, 1, 0, ct)).CharacterId;
        const string inventory = MySqlB3Repository.ContainerInventory;
        MySqlItemInstance stack;
        await using (var uow = await runtime.Lease.BeginUnitOfWorkAsync(ct))
        {
            foreach (int slot in Enumerable.Range(3, 6).Concat(Enumerable.Range(65, 32)))
                await MySqlB3Repository.AddCharacterItemAsync(uow, account, fullId, inventory, slot,
                    slot == 65 ? StorageRuntime.TutorialPotionItem : 8490u, slot == 65 ? 1000 : 1, cancellationToken: ct);
            stack = await MySqlB3Repository.AddCharacterItemAsync(uow, account, stackId, inventory, 65,
                StorageRuntime.TutorialPotionItem, 999, "{\"future\":17}", ct);
            await uow.CommitAsync(ct);
        }
        Task<MySqlCharacterAssetSnapshot> Assets(int id) => MySqlB3Repository.LoadCharacterAssetsAsync(runtime.Factory, account, id, ct);
        Task<MySqlCharacterB2Snapshot> State(int id) => MySqlB2Repository.LoadCharacterStateAsync(runtime.Factory, account, id, ct);
        CharRow View(MySqlCharacterAssetSnapshot assets, bool lockFirstExpansion = false)
        {
            var c = assets.Character;
            var bag = new JsonArray(assets.Items.Where(i => i.Container == inventory)
                .Select(i => (JsonNode?)new JsonArray(i.SlotIndex, i.ItemId, i.Quantity)).ToArray());
            var state = new JsonObject { ["inventory_expansion_stage"] = assets.Containers.InventoryExpansionStage, ["inventory"] = bag };
            if (lockFirstExpansion) state["sort_lock"] = new JsonObject { ["97"] = 1 };
            return new CharRow(c.CharacterId, account, c.SlotIndex, c.Name, c.Level, c.Job, state.ToJsonString());
        }

        var full = await Assets(fullId);
        await TutorialExpectDomainErrorAsync(() => runtime.ReceiveTutorialPotionAsync(View(full), ct), "inventory_full");
        TutorialTestAssert(full.Items.SequenceEqual((await Assets(fullId)).Items)
            && !StorageRuntime.TutorialPotionSeen((await State(fullId)).Documents), "full bag leaves no receipt or item changes");
        await using (var uow = await runtime.Lease.BeginUnitOfWorkAsync(ct))
        {
            await MySqlB3Repository.SetContainerStagesAsync(uow, account, fullId, full.Containers.Revision, 1,
                full.Containers.AvatarExpansionStage, full.Containers.PersonalCargoExpansionStage, ct);
            await uow.CommitAsync(ct);
        }
        var expanded = await runtime.ReceiveTutorialPotionAsync(View(await Assets(fullId), lockFirstExpansion: true), ct);
        TutorialTestAssert(expanded.Receipt != null && expanded.New && expanded.Item is { SlotIndex: 98, Quantity: 1 },
            "after expansion skip locked 97 and do not stack above the cap");
        var stacked = await runtime.ReceiveTutorialPotionAsync(View(await Assets(stackId)), ct);
        TutorialTestAssert(stacked.Item is {} item && !stacked.New && item.InstanceId == stack.InstanceId
            && item.Quantity == 1000 && item.Revision == stack.Revision + 1 && item.AttributesJson == stack.AttributesJson,
            "valid existing stack is preferred over a new quick slot and keeps its attributes");
    }

    private static async Task TutorialExpectDomainErrorAsync(Func<Task> work, string code)
    {
        try { await work().ConfigureAwait(false); }
        catch (MySqlDomainException ex) when (ex.Code == code) { return; }
        throw new InvalidOperationException("Tutorial selftest expected rejection: " + code);
    }

    private static void TutorialTestAssert(bool passed, string reason)
    {
        if (!passed) throw new InvalidOperationException("Tutorial selftest: " + reason);
    }
}
