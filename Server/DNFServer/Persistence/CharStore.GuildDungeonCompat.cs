#nullable enable
using System;

namespace FreshRoot;

// 1.2 公会地下城账本依赖旧 GuildBook(Groups/People)；B 使用 A 版 Guild 模型，
// 这里提供只读/空账本适配，不写入 1.2 公会进度，也不伪造消耗或奖励。
public sealed partial class CharStore
{
    internal Guild? GuildFor(CharRow? row, DateTimeOffset now) =>
        row == null ? null : GuildMembership(row.Id);

    internal sealed record GuildAttemptLedger(int Weekly, int Daily)
    {
        internal bool Valid(DateTimeOffset now) => false;
    }

    internal GuildAttemptLedger? GuildAttempts(CharRow row, DateTimeOffset now) => null;

    internal CharRow? EnterGuildDungeon(CharRow row, GuildDungeonVisit visit, DateTimeOffset now) => row;
}
