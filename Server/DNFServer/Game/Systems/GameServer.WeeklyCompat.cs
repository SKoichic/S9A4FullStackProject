#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace FreshRoot;

public sealed partial class GameServer
{
    // poemtry 的新周历快照（FreshRoot.WeeklyFacts，0914 版规则）投影到 225B 的 op2110。
    // 结构与 1.2 版 WeeklyWindow 一致，规则表改读 WeeklyRules。
    private static byte[] WeeklyMissionView(GameSession s, CharRow row, FreshRoot.WeeklyFacts log)
    {
        var body = new byte[225];
        void Write(int at, int value) => BitConverter.TryWriteBytes(body.AsSpan(at, 4), value);
        Write(0, log.Points);
        uint mask = log.Claimed.GetValueOrDefault(row.Id);
        for (int tier = 0; tier < WeeklyRules.WeeklyPoints.Length; tier++)
            body[4 + tier] = (byte)((mask >> tier) & 1);
        foreach (var task in WeeklyRules.WeeklyMissions)
        {
            int pos = 9 + 12 * (task.Id - 1);
            Write(pos, task.Id);
            Write(pos + 4, Math.Clamp(log.Counts[task.Id - 1], 0, task.Goal));
        }
        int slot = 0;
        foreach (var claim in log.Claimed)
        {
            if (claim.Key <= 0 || claim.Value == 0 || slot >= WeeklyRules.WeeklyCharacterCap) continue;
            int pos = 105 + 40 * slot++;
            Write(pos + 4, claim.Key);
            string? name = claim.Key == row.Id ? row.Name :
                s.Roster.FirstOrDefault(c => c.Id == claim.Key && c.AccountId == row.AccountId)?.Name
                ?? log.ClaimNames.GetValueOrDefault(claim.Key);
            if (string.IsNullOrEmpty(name)) continue;
            var bytes = Encoding.GetEncoding(54936).GetBytes(name);
            if (bytes.Length <= 31) bytes.CopyTo(body, pos + 8);
        }
        return body;
    }
}
