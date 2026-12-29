using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FreshRoot;

public sealed partial class CharStore
{
    // 晶块（363-368）与灵魂（369-374）仓库的账号共用总量由
    // CharStore.AccountCubes.cs 唯一维护（FileDb.AccountCubes）。旧版
    // FileDb.AccountFixedItems 仅作为首次迁移来源：缺 AccountCubes 帐本时
    // 优先继承该存量，否则加总同账号各角色存量。本档保留账号共用回归自测。
    internal static string SoulCrystalSelfTest()
    {
        string root = Path.Combine(Path.GetTempPath(),
            "soul-crystal-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "state"));
        try
        {
            string StateWith(params (int Slot, long Item, long Count)[] items)
            {
                var obj = JsonNode.Parse(NewState(0))!.AsObject();
                var bag = new JsonArray();
                foreach (var (slot, item, count) in items)
                    bag.Add(new JsonArray(slot, item, count));
                obj["inventory"] = bag;
                return obj.ToJsonString();
            }
            // 旧存档：无 AccountCubes，两角色各有存量；
            // 含金色小晶块历史材料格（留在原格、不并入账号仓库）与落在普通格的灵魂副本。
            var legacy = new
            {
                Accounts = new[]
                {
                    new { Id = "acc1", Created = 1L, PasswordHash = (string?)null },
                    new { Id = "acc2", Created = 1L, PasswordHash = (string?)null },
                },
                Characters = new[]
                {
                    new CharRow(1, "acc1", 0, "甲", 100, 0, StateWith(
                        (363, 3033, 100), (122, 3262, 7), (65, 10100115, 5),
                        (121, 3166, 3))),
                    new CharRow(2, "acc1", 1, "乙", 1, 0, StateWith(
                        (363, 3033, 50), (368, 3262, 3), (374, 10158124, 2))),
                    new CharRow(3, "acc2", 0, "丙", 1, 0, StateWith(
                        (363, 3033, 9))),
                },
                NextCharId = 4,
            };
            File.WriteAllText(Path.Combine(root, "state", "store.json"),
                JsonSerializer.Serialize(legacy));
            var log = new FileLog(root);
            var cfg = AppConfig.Load(root, log);
            var store = new CharStore(cfg, log, root);
            long Count(int charId, long itemId) => GetInventory(
                store.FindCharacter(charId)!).Where(i => i.ItemId == itemId)
                .Sum(i => i.Count);
            void Check(bool ok, string name)
            {
                if (!ok) throw new InvalidOperationException(
                    "soul-crystal-selftest FAIL " + name);
            }
            // 迁移加总：3033=150（两角色仓库合并）、仓库金晶块 3262=3（固定槽 368）；
            // 角色甲历史材料格的 7 个金晶块保留原格，不属于账号仓库；灵魂 5/2 账号共用。
            Check(Count(1, 3033) == 150 && Count(2, 3033) == 150, "migrate-cube");
            Check(Count(1, 3262) == 10 && Count(2, 3262) == 3, "migrate-goldcube");
            Check(GetInventory(store.FindCharacter(1)!)
                .Any(i => i.ItemId == GoldCube && i.Slot == 122 && i.Count == 7),
                "legacy-goldcube-kept");
            Check(Count(1, 10100115) == 5 && Count(2, 10100115) == 5, "migrate-soul");
            Check(Count(1, 10158124) == 2 && Count(2, 10158124) == 2, "migrate-epic");
            Check(Count(3, 3033) == 9, "other-account");
            Check(GetInventory(store.FindCharacter(1)!)
                .Any(i => i.ItemId == 3166 && i.Count == 3), "keep-other-items");
            Check(GetInventory(store.FindCharacter(1)!)
                .All(i => FixedCubeSlot(i.ItemId) < 0 ||
                          i.Slot == FixedCubeSlot(i.ItemId) ||
                          i.ItemId == GoldCube && i.Slot == 122), "fixed-slots");
            // 甲获得白色小晶块，乙同步；乙消耗黑色小晶块，甲同步
            Check(store.AddInventoryItem("acc1", 1, 3034, 40).Row != null, "add");
            Check(Count(2, 3034) == 40, "gain-sync");
            Check(store.SpendItem(store.FindCharacter(2)!, 3033, 30) != null, "spend");
            Check(Count(1, 3033) == 120 && Count(2, 3033) == 120, "spend-sync");
            Check(store.AddInventoryItem("acc1", 2, 10099775, 3).Row != null, "add-soul");
            Check(Count(1, 10099775) == 3, "soul-sync");
            // 新角色继承且不扣总量
            var created = store.CreateCharacter("acc1", "丁", 0, 2);
            Check(created != null && Count(created.Id, 3033) == 120 &&
                  Count(created.Id, 3034) == 40 &&
                  Count(created.Id, 10099775) == 3, "new-char-inherit");
            Check(Count(1, 3033) == 120, "new-char-no-deduct");
            // 删角保留总量
            Check(store.DeleteCharacter("acc1", 2), "delete");
            Check(Count(1, 3033) == 120 && Count(created!.Id, 3033) == 120,
                "delete-keep");
            // 落盘重开不重复加总
            Check(store.FlushPendingSave(), "flush");
            store = new CharStore(cfg, log, root);
            Check(Count(1, 3033) == 120 && Count(created.Id, 3033) == 120 &&
                  Count(3, 3033) == 9, "reopen-no-double");
            // 新账号首角获得后，次角继承（记录于创角/入帐时建立）
            store.EnsureAccount("acc3");
            var first = store.CreateCharacter("acc3", "戊", 0, 0);
            Check(first != null, "new-account-char");
            Check(store.AddInventoryItem("acc3", first!.Id, 3035, 11).Row != null,
                "new-account-add");
            var second = store.CreateCharacter("acc3", "己", 0, 1);
            Check(second != null && Count(second.Id, 3035) == 11 &&
                  Count(first.Id, 3035) == 11, "new-account-inherit");
            Check(store.FlushPendingSave(), "flush2");
            store = new CharStore(cfg, log, root);
            Check(Count(first.Id, 3035) == 11 && Count(second!.Id, 3035) == 11,
                "new-account-reopen");
            return "soul-crystal-selftest PASS migrate gain-spend-sync " +
                   "new-char delete reopen new-account";
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
