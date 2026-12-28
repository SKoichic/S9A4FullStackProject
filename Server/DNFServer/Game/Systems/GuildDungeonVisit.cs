#nullable enable
using System;
using System.Linq;

namespace FreshRoot;

// 1.2 GuildDungeonVisit：B 保留 A 版公会数据模型，仅保留 1.2 单人公会地下城进入会话类型。
internal sealed record GuildDungeonVisit(int Character, int Guild, Guid Ticket, SirocoQuestChain.Layout Route)
{
    internal bool Matches(GameSession s) => s.Selected is {} row && row.Id == Character &&
        row.AccountId == s.Account && s.GuildVisit == this && s.Phase == "Dungeon" && !s.PlayerDead &&
        s.DungeonId == Route.Dungeon && s.ActiveDungeonRoute == Route &&
        Route.Rooms.Any(r => r.Id == s.MapId) && s.SpecialRunKind == 0 && s.SpecialRunPartyId == 0;
}
