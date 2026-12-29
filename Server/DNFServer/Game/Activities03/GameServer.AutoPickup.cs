using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FreshRoot;

// 便利优化：刷图掉落自动入包（用户 2026-12-25）。
// 装备粉品级（神器 3）以下、金钱、材料紫品级（稀有 2）以上代拾；
// 史诗（4）/传说（6）/神话（7）装备留地面手动拾（用户同日改）：
// 地面行只带物品 ID，客户端依 PVF 品级原生触发史诗闪光（光柱），
// 服务端无闪光包可送；此前 0.35 秒代拾移除，闪光来不及播。
// 留地面后闪光原生播放，手动拾取走原生流程（史诗确认框照原生）。
// 实作点：N38 地面掉落包发出后，解析其中地面物件，逐件复用既有
// HandleDungeonPickupAsync（与一键拾取快捷同一路径，含各特殊掉落的
// 专属校验与入帐回执），背包满则物品留地面并提示一次。
// 只拾本 session 自己登记的 GroundDrops（组队各人各一份掉落表），
// 不抢队友的；回城自动卖白装/分解蓝装在进城时处理，与此不冲突。
public sealed partial class GameServer
{
    // 经典材料品级表：不可交易材料不在拍卖池、非礼盒定义、也不在剧情
    // stack 表，四源全查不到（2026-12-25 实证：3052 赫仑皇帝的印章、
    // 3332 无尽的永恒紫材料留地面，装备/金钱正常代拾）。整类补齐
    // IsDropMaterial（世界/独立掉落材料）+ 生产材料 + 元素/魔石系，
    // 白/蓝明列 0/1 留地面，紫以上 2+ 代拾，不再靠品级不明猜。
    internal static int MaterialRarity(long item) => item switch
    {
        // 世界/独立掉落白材料：碎布片/破旧的皮革/生锈的铁片/风化的碎骨/
        // 最下级硬化剂/最下级砥石。
        3030 or 3028 or 3027 or 3142 or 3151 or 3156 => 0,
        // 宝石：紫玛瑙/黑曜石白，血滴石/海蓝宝石蓝，金刚石紫。
        3019 or 3020 => 0,
        3021 or 3022 => 1,
        3023 => 2,
        // 印章系全紫：克尔顿/斯卡迪女王/赫仑皇帝/撒勒/魔法师琳恩/波罗丁。
        3050 or 3051 or 3052 or 3053 or 3176 or 3186 => 2,
        // 世界掉落紫材料：灵魂晶石/灾难的征兆/英雄的宿命/无尽的永恒。
        3187 or 3221 or 3303 or 3332 => 2,
        // 魔石/碎片/票据：混沌魔石碎片/虚空魔石碎片/强烈的气息/魔刹石/
        // 混沌魔石/虚空魔石/光辉魔石/光辉魔石碎片/深渊派对邀请函紫，
        // 深渊派对挑战书粉。
        3229 or 3300 or 3326 or 3341 or 3228 or 3299 or 3240 or 3241 or 3330 => 2,
        3331 => 3,
        3309 or 3324 => 2, // 卡勒特指令书/卡勒特勋章
        // 元素结晶：下级蓝、上级粉；加工石（火焰/冰晶/闪光/暗影/透明）紫。
        3166 => 1,
        3167 => 3,
        3168 or 3169 or 3172 or 3173 or 3174 => 2,
        3170 => 2, // 无重力碎片
        3171 => 1, // 炉岩炭
        // 异次元系：矛盾的结晶体/浓缩的纯洁之骸粉，强烈之痕迹/华丽的曲玉紫，
        // 普通的曲玉蓝。
        3242 or 3244 => 3,
        3243 or 3323 => 2,
        3329 => 1,
        // 生产材料五阶（布片/皮革/碎骨/铁片/硬化剂/砥石）：最高阶紫，
        // 次高蓝，其余白/蓝留地面。
        3137 or 3141 or 3146 or 3150 or 3155 or 3160 => 2,
        3136 or 3140 or 3145 or 3149 or 3154 or 3159 => 1,
        3134 or 3135 or 3138 or 3139 or 3143 or 3144 or 3147 or 3148 or
        3152 or 3153 or 3157 or 3158 => 0,
        _ => -1
    };

    // 品级来源（服务端无完整 stackable 品级表，逐源合并，取已知最高）：
    // 装备表、拍卖池 PVF 品级、礼盒定义 [rarity]、剧情掉落 stack 表、
    // 经典材料品级表（上）。
    internal static int KnownItemRarity(long item)
    {
        int rarity = EquipmentMetadata.Rarity(item);
        rarity = Math.Max(rarity, PoolRarity(item)); // AuctionHouse.cs 池子品级
        rarity = Math.Max(rarity, GiftCatalog.StackableRarity(item));
        rarity = Math.Max(rarity, DungeonRewards.StackRarity(item));
        rarity = Math.Max(rarity, MaterialRarity(item));
        return rarity;
    }

    internal static bool AutoPickupEligible(long item)
    {
        if (item == 0) return true; // 金钱
        if (item < 0) return false;
        // 虚拟机制石（红玉石头走过触发限时 buff）与骑士碎片（活动专属
        // 校验）不代拾，维持原玩法。
        if (item is RubyFloor03.NormalStone or RubyFloor03.BrightStone or KnightFragment03)
            return false;
        if (QuestCollectionDrops.IsQuestItem(item)) return false;
        // 装备粉品级以下代拾：可穿戴位、装备栏、符文/护石、宠物栏、
        // 辟邪玉/司南。史诗 4/勇者 5/传说 6/神话 7 留地面闪光手动拾；
        // 品级不明（-1）维持代拾，避免漏拾普通装备。
        if (EquipmentMetadata.WornSlot(item) >= 0 || QuestRewards.IsEquipment(item) ||
            CharStore.CategoryRange(item).Start == 9 ||
            CharStore.IsRune(item) || CharStore.IsTalisman(item) ||
            CharStore.IsPetTabItem(item) ||
            JadeInventory.IsJade(item) || JadeInventory.IsCompass(item))
            return KnownItemRarity(item) < 4;
        // 怪物卡片（专家栏）全为紫品级以上，同样不在拍卖池/礼盒定义，
        // 品级查不到会留地面，整类代拾（含魂卡 3779-3792）。
        if (EnchantCards.Items.ContainsKey(item) || item is >= 3779 and <= 3792)
            return true;
        // 材料类（材料栏/专家栏）紫品级以上；品级不明或白/蓝留地面手动拾。
        int start = CharStore.CategoryRange(item).Start;
        return start is 121 or 233 && KnownItemRarity(item) >= 2;
    }

    // N38 地面行布局：actor u16、count u16、每行 key u32 + 153B 物件行
    // + FFFF u16 + owner u16。只回 (key,item)，呼叫端再与 GroundDrops 核对，
    // 其他布局的 N38（清图/终端演出）解析不出吻合行即无动作。
    internal static List<(uint Key, long Item)> ParseGround38(byte[] body)
    {
        var rows = new List<(uint, long)>();
        if (body.Length < 4) return rows;
        int count = BitConverter.ToUInt16(body, 2);
        const int stride = 4 + 153 + 4;
        if (count == 0 || body.Length < 4 + count * stride) return rows;
        for (int i = 0; i < count; i++)
        {
            int at = 4 + i * stride;
            uint key = BitConverter.ToUInt32(body, at);
            long item = BitConverter.ToUInt32(body, at + 4 + 2);
            rows.Add((key, item));
        }
        return rows;
    }

    private async Task AutoPickupGroundAsync(Stream stream, GameSession s, byte[] body)
    {
        if (s.AutoPickupBusy || s.Phase != "Dungeon" || s.Selected == null ||
            s.Account != s.Selected.AccountId || s.Stream != stream || !CurrentPlayer(s))
            return;
        var targets = ParseGround38(body)
            .Where(r => s.GroundDrops.TryGetValue(r.Key, out var d) && !d.Picked &&
                        d.Item == r.Item && d.Map == s.MapId && AutoPickupEligible(d.Item))
            .Select(r => r.Key).Distinct().ToArray();
        if (targets.Length == 0) return;
        s.AutoPickupBusy = true;
        try
        {
            // 等掉落物件在客户端落地再发移除/入包，避免同帧生成又移除留残影。
            await Task.Delay(350);
            foreach (uint key in targets)
            {
                if (s.Phase != "Dungeon" || s.Stream != stream || s.Selected == null ||
                    !CurrentPlayer(s) ||
                    !s.GroundDrops.TryGetValue(key, out var drop) || drop.Picked ||
                    drop.Map != s.MapId)
                    continue;
                await HandleDungeonPickupAsync(stream, s, BitConverter.GetBytes(key));
                if (s.GroundDrops.TryGetValue(key, out var after) && !after.Picked)
                {
                    // 背包满（或专属栏满）：留地面，只提示一次；专属掉落
                    // handler 已自带提示的不重复。
                    string promptKey = $"{s.DungeonEnteredAt.UtcTicks}:{key}";
                    if (s.AutoPickupPrompted.Add(promptKey) &&
                        !JadeInventory.IsJade(drop.Item) && !JadeInventory.IsCompass(drop.Item) &&
                        drop.Item != GoldenDust.Sand && drop.Item != JarPiece03 &&
                        s.SanctuaryRun == null && s.MiangRun == null)
                        await ActivityFeedbackAsync(stream, s,
                            "自动拾取：背包已满，物品留在地面，腾出空位后手动拾取。");
                    _log.Write($"DIAG auto-pickup-left char={s.Selected?.Id} key={key} item={drop.Item} map={drop.Map}");
                }
                else
                    _log.Write($"DIAG auto-pickup char={s.Selected?.Id} key={key} item={drop.Item} count={drop.Count}");
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _log.Write($"DIAG auto-pickup-abort char={s.Selected?.Id} {ex.GetType().Name}");
        }
        finally { s.AutoPickupBusy = false; }
    }

    internal static string AutoPickupSelfTest()
    {
        var checks = new List<(string Name, bool Ok)>();
        void Check(string name, bool ok) => checks.Add((name, ok));
        Check("gold", AutoPickupEligible(0));
        Check("white-gear", AutoPickupEligible(10018));   // rarity 0 可穿戴
        Check("blue-gear", AutoPickupEligible(10019));    // rarity 1
        Check("purple-gear", AutoPickupEligible(10020));  // rarity 2
        Check("pink-gear", AutoPickupEligible(10021));    // rarity 3 神器仍代拾
        Check("epic-gear-stays", !AutoPickupEligible(10114)); // rarity 4 史诗留地面闪光
        Check("mythic-gear-stays", !AutoPickupEligible(100050897)); // rarity 7 神话留地面
        Check("guidance-stone-material", AutoPickupEligible(10312874)); // 材料栏 品级3
        Check("plain-material-stays", !AutoPickupEligible(3028)); // 白/蓝材料留地面
        // 经典紫材料（2026-12-25 截图留地面实证 3052/3332，同类整批）：
        Check("seal-helm", AutoPickupEligible(3052));       // 赫仑皇帝的印章
        Check("endless-eternity", AutoPickupEligible(3332)); // 无尽的永恒
        Check("seals-all", new long[] { 3050, 3051, 3053, 3176 }
            .All(AutoPickupEligible));
        Check("world-purple-materials", new long[] { 3187, 3221, 3303, 3023 }
            .All(AutoPickupEligible)); // 灵魂晶石/灾难的征兆/英雄的宿命/金刚石
        Check("world-white-materials-stay", new long[]
            { 3030, 3027, 3142, 3151, 3156, 3019, 3020, 3021, 3022 }
            .All(i => !AutoPickupEligible(i)));
        // IsDropMaterial 整类品级都有表，不再有查不到留地面的紫材料。
        Check("drop-materials-all-graded", new long[]
            { 3028, 3142, 3151, 3156, 3019, 3020, 3021, 3022, 3027, 3030,
              3176, 3051, 3052, 3053, 3187, 3221, 3303, 3332,
              3309, 3324, 3326, 3229, 3300, 3330, 3331, 3341, 10159142 }
            .All(i => KnownItemRarity(i) >= 0));
        Check("monster-card", AutoPickupEligible(3600)); // 光之城主赛格哈特卡片
        Check("soul-card", AutoPickupEligible(3779));    // 魂卡
        Check("ruby-stone-stays", !AutoPickupEligible(RubyFloor03.NormalStone));
        Check("knight-fragment-stays", !AutoPickupEligible(KnightFragment03));
        Check("negative", !AutoPickupEligible(-1));
        // N38 解析：GroundDeath 产包后逐行还原 key/item，空包与短包无行。
        var drops = new[]
        {
            new DungeonGroundDrop(200001, 1, 0, 500, 42),
            new DungeonGroundDrop(200002, 2, 10114, 1, 42),
        };
        var parsed = ParseGround38(Packets.GroundDeath(7, 0, drops));
        Check("parse38", parsed.Count == 2 && parsed[0] == (200001u, 0L) &&
              parsed[1] == (200002u, 10114L));
        Check("parse38-empty", ParseGround38(Packets.GroundDeath(7, 0, [])).Count == 0);
        Check("parse38-short", ParseGround38(new byte[] { 1, 0, 0, 0, 0, 0, 255, 0, 0 }).Count == 0);
        int failed = checks.Count(c => !c.Ok);
        return $"auto-pickup-selftest {(failed == 0 ? "PASS" : "FAIL")} " +
               string.Join(" ", checks.Select(c => $"{c.Name}={(c.Ok ? 1 : 0)}"));
    }
}
