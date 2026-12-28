using System;
using System.Collections.Generic;

namespace FreshRoot;

// poemtry 团队攻坚结束后的竞拍（RaidSale）入口占位。
// S9A4 现役竞拍为 AssaultAuction 的单人单次出价模型（SingleBid），与 poemtry 的团队竞拍
// （多成员共享 RaidSale、出价托管 raid_bid_hold、每 0.5s 推进/结算）在扣款项与回调入口上都不同。
// 本批只保证新迁入的 RaidSettlement 可编译；团队竞拍是否接入需人工确认（见迁移文档待办）。
public sealed partial class GameServer
{
    private void StartRaidSale(object run, uint final, List<GameSession> granted, DateTimeOffset now)
        => _log.Write($"raid-sale-skipped final={final} members={granted.Count}");
}
