#nullable enable
using System.IO;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    // 活动 10003 的任务 NPC 在世界树城镇（town 156），普通城镇没有到那里的
    // 寻路路线：已接任务后点任务路径提示，客户端本地算路会闪退（日志证据：
    // 接 9758 后无任何请求包直接断线）。接取/进城时由服务端直接传送到
    // 任务 NPC 旁边，路径提示只剩同城镇短距离，不再触发跨城镇算路。
    private async Task<bool> TryWorldTreeQuestTeleportAsync(Stream stream, GameSession s, uint quest)
    {
        if (!WorldTreeStory.Handles(quest) || s.Phase != "Town" || !CurrentPlayer(s) ||
            s.Selected == null || InElfTown(s) ||
            !VisibleTogether(WorldTreeStory.PortalEvent) ||
            !s.AcceptedQuests.Contains(quest))
            return false;
        s.WorldTreeQuestTeleported = true;
        s.Town = WorldTreeStory.Town;
        s.Area = WorldTreeStory.Area;
        // 9758 找传送门妖精（697,378），9759 找长老（594,237）；落在 NPC 旁边。
        (s.X, s.Y) = quest == 9758 ? (650, 378) : (550, 237);
        s.Dir = 5;
        _log.Write($"DIAG world-tree-quest-teleport char={s.Selected.Id} quest={quest} target=156/0 xy={s.X},{s.Y}");
        await SendTownAreaAsync(stream, s);
        await ActivityFeedbackAsync(stream, s,
            "世界树 · 已传送到周年庆世界树城镇，任务 NPC 就在附近。出村找传送门妖精即可返回赛丽亚旅馆。");
        return true;
    }

    // 已接任务但人在活动城镇外（例如修复前已接取）：进城同步完成后传送一次。
    private async Task MaybeWorldTreeQuestTeleportAsync(Stream stream, GameSession s)
    {
        if (s.WorldTreeQuestTeleported) return;
        foreach (uint quest in new uint[] { 9758, 9759 })
            if (await TryWorldTreeQuestTeleportAsync(stream, s, quest)) return;
    }
}
