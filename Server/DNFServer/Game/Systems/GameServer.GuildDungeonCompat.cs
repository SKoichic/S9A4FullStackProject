#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;

namespace FreshRoot;

// B 保留 P5 迁入的 A 版公会数据模型（Guilds.cs / CharStore.GuildClient.cs），
// 与 1.2 的 GuildBook(Groups/People) 模型不兼容。此处为 1.2 服务端主分发中的
// 公会地下城/面板调用提供安全适配，不使用旧公会账本，不伪造通关或奖励结算。
public sealed partial class GameServer
{
    private static bool AtGuildGate(GameSession s) => s.Phase == "Town" && s.Town == 8 && s.Area == 2;

    private async Task GuildDungeonInfoAsync(Stream stream, GameSession s, bool refresh = false)
    {
        // 1.2 N731：17B 头 + 6 个净化进度条目，未启用 1.2 账本时全部为 0。
        byte[] packet = new byte[17];
        packet[0] = 1;
        await SendAsync(stream, s, 0, 731, packet, "guild-dungeon731-compat");
    }

    private string GuildGateReason(GameSession s, uint dungeon, out GuildDungeonVisit? visit)
    {
        visit = null;
        return "当前服务端使用 A 版公会模型，未启用 1.2 公会地下城进度。";
    }

    private async Task<bool> FinishGuildDungeonAsync(Stream stream, GameSession s)
    {
        await Task.CompletedTask;
        return true;
    }

    private async Task RefreshGuildClearAsync(Stream stream, GameSession s, CharRow row)
    {
        await Task.CompletedTask;
    }

    private async Task GuildShowAsync(Stream stream, GameSession s, Guild? guild)
    {
        if (guild == null || s.Selected == null)
        {
            await SendAsync(stream, s, 0, 151, Array.Empty<byte>(), "gm-guild-left");
            return;
        }
        byte grade = (byte)(guild.Master == s.Selected.Id ? 1 : 0);
        await SendGuildInfoAsync(stream, s, guild, grade, "gm-guild-show");
    }
}
