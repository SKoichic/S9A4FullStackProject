using System;

namespace FreshRoot;

internal static partial class AdventureRules
{
    // Explicit [recommended level] in the 100CN .dgn records indexed by
    // list/dungeon.lst. Never turn a minimum or EXP basis into a range.
    // Lv100 例外（2026-12-24 实测）：原表只收了普通版 100000498/214/215 等
    // 少数图，希洛克/流放者/黑鸦/奥兹玛的剧情版同图（StoryEntry 门槛
    // Lv100、basis Lv100）整批漏收，满级角色刷剧情图每周推荐任务永远 0。
    // 本服计数从宽（加速本、练级主线本都已计入），剧情版与普通版同图
    // 一并认 Lv100 推荐；试炼/场景（100000163-165、175、194）、成长资源
    // （400002101-104，自有每日任务）、活动本（圣域 400002112-117）不认。
    // 2026-12-25 整类审计补漏：三张 Lv100 支线剧情图 400001383-385
    // （任务 12430-12432）不在表内，成长每周/战令/土罐/公会推荐全不跳；
    // 96-99 级主线剧情图（切斯特 291100426-434、100000006/156）同漏，
    // 且 Lv100 剧情图原 level==100 门槛把 96-99 级通关挡在成长每周外。
    // 96 级起一律认推荐（拿门槛），95 级以下照旧不认这批图。
    internal static bool RecommendedDungeon(uint dungeon, int level) => dungeon switch
    {
        4000 => level is >= 25 and <= 86,
        11006 => level == 60,
        11007 => level is >= 65 and <= 70,
        5109 or 5110 or 5111 or 5112 => level is >= 86 and <= 88,
        5113 or 5114 => level == 86,
        100000002 or 100000003 or 100000151 or
        100000195 or 100000196 or 100000197 or
        100000286 or 100000287 or
        100000006 or 100000156 or
        >= 291100426 and <= 291100434 => level is >= 96 and <= 100,
        // Use the 144 actual world-map 182 routes, not the numeric span:
        // there are unrelated maps and dungeons in the gaps.
        _ when StormLane.Is(dungeon) => level is >= 96 and <= 100,
        100000176 or 100000177 or
        100000178 or 100000179 or 100000180 or 100000181 or 100000199 or
        100000209 or 100000210 or 100000211 or 100000212 or 100000214 or 100000215 or
        // 希洛克剧情 325-329/336-339、流放者剧情 491-500/555-559、
        // 黑鸦剧情 618-629/655、奥兹玛剧情 2474-2489（498 原已在表内）、
        // Lv100 支线剧情 400001383-385。
        >= 100000325 and <= 100000329 or >= 100000336 and <= 100000339 or
        >= 100000491 and <= 100000500 or >= 100000555 and <= 100000559 or
        >= 100000618 and <= 100000629 or 100000655 or
        >= 100002474 and <= 100002489 or
        100000522 or 100000523 or 100000524 or 100000525 or
        100002511 or 100002512 or
        >= 400001383 and <= 400001385 => level is >= 96 and <= 100,
        _ => false
    };

    internal static string RecommendedSelfTest()
    {
        // 2026-12-24 今日通关证据：剧情版 Lv100 图须计入每周推荐，
        // 试炼/低等/成长资源/圣域活动本不计。
        // 2026-12-25：三张 Lv100 支线剧情 400001383-385 补入；
        // 96-99 级通关剧情本拿掉 level==100 门槛一并计（95 级不计），
        // 96-99 主线剧情图 291100426-434、100000006/156 补入。
        uint[] proper100 =
        [
            100000325, 100000326, 100000327, 100000328, 100000329,
            100000491, 100000492, 100000493, 100000494, 100000495, 100000498,
            100000618, 100000619, 100000620, 100000621, 100000622, 100000623,
            100002474, 100002482, 100002489, 100000151, 100000214,
            400001383, 400001384, 400001385,
        ];
        foreach (uint dungeon in proper100)
            if (!RecommendedDungeon(dungeon, 100))
                throw new InvalidOperationException("growth-selftest FAIL proper100 " + dungeon);
        uint[] notProper = [51, 100000163, 100000175, 100000194, 400002101, 400002112];
        foreach (uint dungeon in notProper)
            if (RecommendedDungeon(dungeon, 100))
                throw new InvalidOperationException("growth-selftest FAIL not-proper " + dungeon);
        // 96-99 级：Lv100 剧情/支线图与 96-99 主线剧情图全计，95 级不计。
        uint[] proper96 =
        [
            100000326, 100000176, 100000178, 400001383, 400001384, 400001385,
            291100426, 291100430, 291100431, 291100434, 100000006, 100000156,
            100000196, 100000286,
        ];
        foreach (uint dungeon in proper96)
            foreach (int level in new[]{96, 97, 98, 99})
                if (!RecommendedDungeon(dungeon, level))
                    throw new InvalidOperationException(
                        "growth-selftest FAIL proper96 " + dungeon + "@" + level);
        if (RecommendedDungeon(100000326, 95) || RecommendedDungeon(400001383, 95) ||
            RecommendedDungeon(291100426, 95) || !RecommendedDungeon(100000286, 96))
            throw new InvalidOperationException("growth-selftest FAIL level-range");
        return "growth-selftest PASS recommended-lv100-story proper100/not-proper/level-range/side-story/96-99";
    }
}
