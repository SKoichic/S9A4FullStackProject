#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FreshRoot;

// S1/S2 离线自检：只使用临时目录，不接触真实存档、数据库或 GM 邮箱。
public sealed partial class CharStore
{
    private sealed class CheckScope
    {
        private readonly string _name;
        public CheckScope(string name) => _name = name;
        public void True(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(_name + " FAIL " + label);
        }
    }

    private static string TempRoot(string prefix)
    {
        string root = Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "state"));
        return root;
    }

    // 角色栏默认 50、按账号独立扩至 100；C64 点券与 C44 扩展券共用同一服务；
    // 上限后不扣费，新档重开仍保留每账号容量，另一账号不受影响。
    internal static string CN100RosterSelfTest()
    {
        var check = new CheckScope("cn100-roster-selftest");
        string root = TempRoot("cn100-roster-selftest");
        try
        {
            var log = new FileLog(root);
            var cfg = AppConfig.Load(root, log);
            var store = new CharStore(cfg, log, root);
            store.EnsureAccount("roster-a");
            store.EnsureAccount("roster-b");
            store.EnsureAccount("roster-c");
            var created = store.CreateCharacter("roster-a", "roster-a", 0, 0);
            check.True(created != null, "create");
            check.True(AppConfig.RosterCapacity == 50, "default-50");
            check.True(store.RosterSlotsFor("roster-a") == 50 && store.RosterSlotsFor("roster-b") == 50,
                "per-account-default");
            check.True(store.CreateCharacter("roster-a", "slot50", 0, 50) == null, "slot50-denied");
            check.True(CashShopCatalog.TryGet(RosterSale, out var offer) && offer is { Item: RosterTicket, Count: 1, Cera: 2900 },
                "sale-offer");
            check.True(RosterSale == 103660u && RosterTicket == 2660239u, "sale-ids");
            check.True(RosterWrapper(10313993) && RosterWrapper(490025509) && !RosterWrapper(RosterTicket),
                "wrapper-ids");
            store.SetCera("roster-a", created!.Id, 2900 * 51);
            for (int n = 1; n <= 50; n++)
            {
                var row = store.FindCharacter(created.Id)!;
                var paid = store.PurchaseRosterSlot(row, offer!, out int capacity, out string reason);
                check.True(paid != null && capacity == 50 + n, "purchase-" + n + ":" + reason);
            }
            check.True(store.RosterSlotsFor("roster-a") == 100, "cap-100");
            check.True(store.RosterSlotsFor("roster-b") == 50, "other-account-unchanged");
            var full = store.FindCharacter(created.Id)!;
            long cera = GetCera(full);
            check.True(store.PurchaseRosterSlot(full, offer!, out _, out string fullReason) == null &&
                fullReason.Contains("100"), "cap-reject");
            check.True(GetCera(store.FindCharacter(created.Id)!) == cera, "cap-no-charge");
            var last = store.CreateCharacter("roster-a", "slot99", 0, 99);
            check.True(last != null && last.Slot == 99, "create-slot99");
            var bChar = store.CreateCharacter("roster-b", "roster-b", 0, 0)!;
            var bPaid = store.PurchaseRosterSlot(bChar, offer!, out int bCap, out _);
            check.True(bPaid != null && bCap == 51 && store.RosterSlotsFor("roster-a") == 100,
                "account-isolation");

            var c = store.CreateCharacter("roster-c", "roster-c", 0, 0)!;
            var seeded = store.MutateState("roster-c", c.Id,
                st => WithInventoryState(st, new List<(int Slot, long ItemId, long Count)> { (3, RosterTicket, 1L) }));
            check.True(seeded != null, "seed-ticket");
            var redeemed = store.RedeemRosterSlot(seeded!, 3, RosterTicket, out int ticketCap, out string ticketReason);
            check.True(redeemed != null && ticketCap == 51, "ticket-expand:" + ticketReason);
            check.True(!GetInventory(redeemed!).Any(i => i.ItemId == RosterTicket), "ticket-consumed");
            check.True(store.RedeemRosterSlot(store.FindCharacter(c.Id)!, 3, RosterTicket, out _, out _) == null,
                "ticket-replay-denied");

            check.True(store.FlushPendingSave(), "flush");
            var reopened = new CharStore(cfg, log, root);
            check.True(reopened.RosterSlotsFor("roster-a") == 100 && reopened.RosterSlotsFor("roster-b") == 51 &&
                reopened.RosterSlotsFor("roster-c") == 51, "reopen");
            return "cn100-roster-selftest PASS default50 cap100 ticket account-isolation reopen";
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // GM 直接入包共用普通背包规则，独写 gm_bag_receipts，不写邮件；同一 requestId 幂等拒绝。
    internal static string GmDirectSelfTest()
    {
        var check = new CheckScope("gm-direct-selftest");
        string root = TempRoot("gm-direct-selftest");
        try
        {
            var log = new FileLog(root);
            var cfg = AppConfig.Load(root, log);
            var store = new CharStore(cfg, log, root);
            store.EnsureAccount("gm-bag");
            var created = store.CreateCharacter("gm-bag", "gm-bag", 0, 0)!;
            string guid = Guid.NewGuid().ToString("D");
            string key = "grant/" + Guid.ParseExact(guid, "D").ToString("N");
            check.True(!HasGmGrant(created, key), "no-prior-receipt");
            var granted = store.GrantGm(created, new[] { new PanelGift(3033, 2) }, 1000, guid);
            check.True(granted.CharacterId == created.Id && granted.RequestId == guid, "receipt-result");
            var after = store.FindCharacter(created.Id)!;
            check.True(HasGmGrant(after, key), "grant-receipt");
            check.True(GetGold(after) == GetGold(created) + 1000, "gold-credited");
            check.True(GetInventory(after).Any(i => i.ItemId == 3033 && i.Count == 2), "item-in-bag");
            check.True(!after.StateJson.Contains("mail_receipts") && !after.StateJson.Contains("mailbox"),
                "no-mail-written");
            bool rejected = false;
            try { store.GrantGm(after, new[] { new PanelGift(3033, 2) }, 1000, guid); }
            catch (InvalidDataException) { rejected = true; }
            check.True(rejected, "replay-rejected");
            string batch = Guid.NewGuid().ToString("N");
            store.GrantGm(store.FindCharacter(created.Id)!, new[] { new PanelGift(3033, 1) }, 0, batch, batch: true);
            check.True(HasGmGrant(store.FindCharacter(created.Id)!, "batch/" + batch), "batch-receipt");
            bool invalid = false;
            try { store.GrantGm(store.FindCharacter(created.Id)!, new[] { new PanelGift(3033, 1) }, 0, "not-a-guid"); }
            catch (InvalidDataException) { invalid = true; }
            check.True(invalid, "invalid-request-rejected");
            var game = new GameServer(cfg, store, log);
            var app = new GmApplication(store, game, log, root);
            var empty = JsonDocument.Parse("{}").RootElement;
            var status = JsonSerializer.SerializeToNode(app.Dispatch("status", empty).GetAwaiter().GetResult())!;
            check.True(status["directGifts"]?.GetValue<bool>() == true, "status-directGifts");
            var current = JsonSerializer.SerializeToNode(app.Dispatch("client-current", empty).GetAwaiter().GetResult())!;
            check.True(current["cid"]?.GetValue<int>() == 0, "client-current-offline");
            return "gm-direct-selftest PASS bag-receipt idempotency directGifts client-current";
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // C48 独立报损帧的耐久引擎：一次一帧只扣一点，破损标记准确，非法线位拒绝。
    internal static string CombatWearSelfTest()
    {
        var check = new CheckScope("combat-wear-selftest");
        string root = TempRoot("combat-wear-selftest");
        try
        {
            var log = new FileLog(root);
            var cfg = AppConfig.Load(root, log);
            var store = new CharStore(cfg, log, root);
            store.EnsureAccount("wear");
            var created = store.CreateCharacter("wear", "wear", 0, 0)!;
            var equipped = store.MutateState("wear", created.Id,
                st => WithEquipment(st, new[] { (11, 101011020u) }));
            check.True(equipped != null, "equip");
            store.SetDurability("wear", created.Id, 65536 + 11, 2);
            var row = store.FindCharacter(created.Id)!;
            byte wire = checked((byte)ActorSlotForEquipSlot(11));
            check.True(ActorSlotForEquipSlot(11) >= 0 && ActorSlotForEquipSlot(11) <= byte.MaxValue,
                "wire-slot");
            int key = 65536 + 11;
            var first = store.ApplyCombatWear(row, wire, out bool broken1);
            check.True(first != null && !broken1 && GetDurabilityFor(first, 101011020, key) == 1,
                "wear-1");
            var second = store.ApplyCombatWear(first!, wire, out bool broken2);
            check.True(second != null && broken2 && GetDurabilityFor(second, 101011020, key) == 0,
                "wear-2-broken");
            check.True(store.ApplyCombatWear(second!, wire, out _) == null, "wear-zero-denied");
            check.True(store.ApplyCombatWear(row, (byte)(wire == 0 ? 1 : 0), out _) == null,
                "wrong-wire-denied");
            store.FlushPendingSave();
            return "combat-wear-selftest PASS c48 one-point broken non-equip-denied";
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}

public sealed partial class GameServer
{
    // C408 6 字节单件提取与 C26 多槽分解的帧头/回包口径，防止把 C26 包长套到 C408。
    internal static string CN100DisassemblySelfTest()
    {
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("cn100-disassembly-selftest FAIL " + name);
        }
        byte[] c408 = { 1, 10, 0, 0, 9, 0 }; // [profession][toolLo][toolHi][list][slotLo][slotHi]
        Check(TryParseDisassemblyHeader(408, c408, out byte list, out int count,
            out ushort reference, out int extractor), "c408-header");
        Check(list == 0 && count == 1 && reference == 10 && extractor == 10, "c408-fields");
        Check(!TryParseDisassemblyHeader(408, new byte[10], out _, out _, out _, out _), "c408-reject-8byte");
        Check(TryParseDisassemblyHeader(26, new byte[] { 0, 10, 0, 0, 0, 9, 0, 1, 9, 0 },
            out byte c26List, out int c26Count, out ushort c26Ref, out int c26Tool) &&
            c26List == 0 && c26Count == 1 && c26Ref == 10 && c26Tool == 10, "c26-header");
        var rewards = new List<(ushort Slot, uint ItemId, uint Granted)> { (65, 3033u, 2u) };
        var ack = DisassemblyAck(true, new ushort[] { 9 }, 0, 9, rewards);
        Check(ack.Length == 1 + 1 + 2 + 1 + 10 && ack[0] == 1 && ack[1] == 0 &&
            BitConverter.ToUInt16(ack, 2) == 9 && ack[4] == 1, "c408-ack");
        var multi = DisassemblyAck(false, new ushort[] { 9, 10 }, 0, 10, rewards);
        Check(multi[1] == 2 && BitConverter.ToUInt16(multi, 2) == 9 &&
            BitConverter.ToUInt16(multi, 4) == 10, "c26-ack");
        return "cn100-disassembly-selftest PASS c408-single c26-multi ack";
    }
}
