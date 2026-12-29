#nullable enable
using System;
using System.Collections.Generic;

namespace FreshRoot;

// S3/S4 离线自检：只验证规则模型、协议构包与入口判定，不接触真实存档或网络。
public sealed partial class GameServer
{
    private static byte[] DropToGroundAck(byte[] body) =>
        new byte[] { 0, 19, 0, body.Length == 12 ? body[4] : (byte)0 };

    internal static string CN100S3SelfTest()
    {
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("cn100-s3-selftest FAIL " + name);
        }

        // C271/C370：原生转换票与异次元气息/保留物品判定。
        Check(NativeConversionCN.Ticket(10306619) && !NativeConversionCN.Ticket(3033),
            "conversion-ticket");
        Check(NativeConversionCN.Reserved(10012055) && !NativeConversionCN.Reserved(3033),
            "conversion-reserved");
        Check(NativeConversionCN.Inputs(10305605, 100050801).Length == 3 &&
            NativeConversionCN.Inputs(3033, 0).Length == 0, "conversion-inputs");
        Check(NativeConversionCN.Target(10305605, 100050801) == 100050802,
            "conversion-target");
        Check(NativeConversionCN.Level(10305808) == 1 && NativeConversionCN.Level(10306619) == 95,
            "conversion-level");

        // C1410/1413：史诗制作帧解码与选项范围。
        Check(EpicProductionCN.Decode(1409, new byte[4]) is { Length: 0 } &&
            EpicProductionCN.Decode(1409, new byte[3]) == null, "epic-decode-1409");
        byte[] one = { 0, 0, 0, 0, 1, 0, 0x10, 0x27, 0, 0, 3, 0, 0, 0 };
        var decoded = EpicProductionCN.Decode(1410, one);
        Check(decoded is { Length: 1 } && decoded[0].Item == 10000 && decoded[0].Slot == 3 &&
            decoded[0].Count == 1, "epic-decode-1410");
        byte[] dup = { 0, 0, 0, 0, 2, 0,
            0x10, 0x27, 0, 0, 3, 0, 0, 0,
            0x10, 0x27, 0, 0, 3, 0, 0, 0 };
        Check(EpicProductionCN.Decode(1410, dup) == null, "epic-decode-duplicate-slot");
        Check(EpicProductionCN.Option(0, 1) && !EpicProductionCN.Option(0, 9) &&
            EpicProductionCN.Option(1, 11) && !EpicProductionCN.Option(2, 1), "epic-option");

        // C1556/1596/1636：普雷制作材料与暗黑启示选项。
        Check(PreyCraftCN.Materials(1, false).Length == 3 &&
            PreyCraftCN.Materials(1, true).Length == 2 &&
            PreyCraftCN.Materials(0, true).Length == 0, "prey-materials");
        Check(PreyCraftCN.DarkOption(1) && PreyCraftCN.DarkOption(44) &&
            !PreyCraftCN.DarkOption(0) && !PreyCraftCN.DarkOption(5), "dark-option");

        // C1737：追加战利品表与固定兑换口径。
        Check(AdditionalRaidTrophyCN.Find(10316048) is { Price: 500, Item: 10316048, Count: 1 } &&
            AdditionalRaidTrophyCN.Find(10305821) == null, "trophy-find");
        Check(AdditionalRaidTrophyCN.Draw(999999, 0) == null, "trophy-unknown-dungeon");

        // C406/595：怪物卡片工具映射与升级概率。
        Check(MonsterCardsCN.Tool(2600479) == 0 && MonsterCardsCN.Tool(10307440) == 3 &&
            MonsterCardsCN.Tool(3033) == -1, "monster-card-tool");
        Check(MonsterCardsCN.UpgradeChance(0, 1) == 100 && MonsterCardsCN.UpgradeChance(1, 1) == 80 &&
            MonsterCardsCN.UpgradeChance(1, 2) == 100 && MonsterCardsCN.UpgradeChance(9, 1) == 0,
            "monster-card-chance");

        // C47：禁止丢到地面的回复沿用请求里的第 5 字节。
        byte[] drop = DropToGroundAck(new byte[] { 1, 2, 3, 4, 9, 6, 7, 8, 9, 10, 11, 12 });
        Check(drop.Length == 4 && drop[0] == 0 && drop[1] == 19 && drop[2] == 0 && drop[3] == 9,
            "drop-to-ground-ack");
        Check(DropToGroundAck(new byte[] { 1, 2 })[3] == 0, "drop-to-ground-short");
        return "cn100-s3-selftest PASS conversion epic prey trophy cards drop";
    }

    internal static string CN100S4SelfTest()
    {
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("cn100-s4-selftest FAIL " + name);
        }

        // C237：传送药剂的物品集合、等级与旅馆目标。
        Check(TravelPotionsCN.IsTravelItem(TravelPotionsCN.Alchemy) &&
            TravelPotionsCN.IsTravelItem(TravelPotionsCN.Seria) &&
            !TravelPotionsCN.IsTravelItem(3033), "travel-items");
        Check(TravelPotionsCN.Allows(TravelPotionsCN.Alchemy, 60) &&
            !TravelPotionsCN.Allows(TravelPotionsCN.Alchemy, 59) &&
            TravelPotionsCN.Allows(TravelPotionsCN.Seria, 8) &&
            !TravelPotionsCN.Allows(2680443, 100), "travel-levels");
        Check(TravelPotionsCN.InnTarget(1, 1) && TravelPotionsCN.InnTarget(2680728, 17) &&
            !TravelPotionsCN.InnTarget(TravelPotionsCN.AccountInn, 17), "travel-inn-target");

        // 公会月榜/评分（C1498/C1499）与货物历史（C262）。
        var local = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).AddHours(-6);
        int month = local.Year * 100 + local.Month;
        var first = new Guild { Id = 7, Name = "Alpha", Master = 1, ScoreMonth = month };
        first.Members[1] = new Guild.Member("One", Grade: 1, MonthlyContribution: 100,
            ContributionMonth: month, WeeklyContribution: 5);
        first.Members[2] = new Guild.Member("Two", Grade: 4, MonthlyContribution: 50,
            ContributionMonth: month);
        var second = new Guild { Id = 8, Name = "Beta", Master = 3, ScoreMonth = month };
        second.Members[3] = new Guild.Member("Three", Grade: 1, MonthlyContribution: 10,
            ContributionMonth: month, WeeklyContribution: 1);
        int[] scores = CharStore.GuildScores(first);
        Check(scores[0] == 2 && scores[1] == 1 && scores[2] == 150 &&
            scores[3] == 0, "guild-scores");
        var book = new CharStore.GuildBook { Guilds = { second, first } };
        CharStore.AdvanceScores(book, DateTimeOffset.UtcNow);
        Check(first.ScoreMonth == month && second.ScoreMonth == month, "guild-advance-current");
        DateTimeOffset old = local.AddMonths(-1);
        int oldMonth = old.Year * 100 + old.Month;
        first.ScoreMonth = oldMonth;
        first.ScoreClears = 4;
        var book2 = new CharStore.GuildBook { Guilds = { second, first } };
        CharStore.AdvanceScores(book2, DateTimeOffset.UtcNow);
        Check(first.ScoreMonth == month && first.ScoreClears == 0 &&
            first.PreviousRank == 1 && first.PreviousScores.Length == 6, "guild-advance-roll");

        byte[] self = GuildTable(book2, first, 1498, Array.Empty<byte>());
        Check(self.Length == 117 && self[0] == 1 && BitConverter.ToInt32(self, 1) == 7 &&
            BitConverter.ToInt32(self, 5) == 1 && BitConverter.ToSingle(self, 9) > 0, "guild-table-1498");
        byte[] page = GuildTable(book2, first, 1499, new byte[] { 0, 0, 1, 0 });
        Check(page.Length == 6 + 80 * 2 && page[0] == 1 && page[1] == 0 &&
            BitConverter.ToUInt16(page, 2) == 1 && BitConverter.ToUInt16(page, 4) == 2,
            "guild-table-1499");
        byte[] bad = GuildTable(book2, first, 1499, new byte[] { 1 });
        Check(bad.Length == 3 && bad[0] == 0, "guild-table-1499-reject");

        first.RecordCargo(1, "One", 3033, 2, new Guild.CargoSeal(new byte[] { 1 }, new byte[] { 2 }, new byte[] { 3 }));
        first.RecordCargo(2, "Two", 3034, 1);
        Check(first.CargoHistory.Count == 2 && first.CargoHistory[0].Kind == 2, "cargo-history-order");
        byte[] history = GuildClientPackets.CargoHistory(first);
        Check(history.Length == 5 + 57 * 2 && history[0] == 1 &&
            BitConverter.ToUInt32(history, 1) == 2, "cargo-history-packet");
        Check(history[5 + 57 + 43] == 1 && history[5 + 57 + 44] == 2 && history[5 + 57 + 45] == 3 &&
            history[5 + 57 + 46] == 0, "cargo-history-seal-options");

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var gift = new Guild.Envelope(1, 490003263, "One", 2, 50000, now + 600, new());
        Check(gift.Available("acct-a", now) && !gift.Available("acct-a", now + 700), "envelope-window");
        gift.Claims.Add(new Guild.Claim("acct-a", "One", 5, now));
        Check(!gift.Available("acct-a", now) && gift.Available("acct-b", now), "envelope-account-limit");
        return "cn100-s4-selftest PASS travel guild-score table cargo-history envelope";
    }
}
