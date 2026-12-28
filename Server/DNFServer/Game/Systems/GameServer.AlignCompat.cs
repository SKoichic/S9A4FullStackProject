#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FreshRoot;

// 首轮对齐兼容层：1.2 主分发未覆盖的 poemtry-of-elves 既有 opcode。
// 1.2 客户端协议为权威；此处仅保留 B 已实现的兼容能力，不改动 1.2 行为。
public sealed partial class GameServer
{
    private async Task HandleAlignedOpAsync(Stream stream, GameSession s, ushort op, byte[] body)
    {
        switch (op)
        {
            case 988: await SealCreatureAsync(stream, s, body); return;
            case 1787: await HandleUniqueAvatarAsync(stream, s, body); return;
            case 1591: await HandleMakeWeaponSkinAsync(stream, s, body); return;
            case 2038: await HandleEmoticonShortcutAsync(stream, s, body); return;
            case 2139: await HandleUseSprayAsync(stream, s, body); return;
            case 201: await HandleAvatarEmblemAsync(stream, s, body); return;
            case 206: await HandleAvatarDrillAsync(stream, s, body); return;
            case 400: await HandleUpgradeCargoAsync(stream, s, body); return;
            case 422: await HandleUpgradeInventoryAsync(stream, s, body); return;
            case 1111: await HandleUpgradeAvatarAsync(stream, s, body); return;
            case 467: await HandleImageCommunicationAsync(stream, s, body); return;
            case 705:
            case 706: await HandleBagSortLockAsync(stream, s, op, body); return;
            case 24: await HandleTradeStateAsync(stream, s, body); return;
            case 707: await HandleShopPurchaseCountAsync(stream, s, body); return;
            case 379: if (body.Length <= 16) await ListTownPartiesAsync(stream, s); return;
            case 60:
            case 61:
            case 136:
            case 290: await HandleContactAsync(stream, s, op, body); return;
            case 1676: await HandleFriendRefreshAsync(stream, s, body); return;
            case 1431:
            case 1432:
            case 1433:
            case 1434:
            case 1435:
            case 1675: await HandleAccountFriendAsync(stream, s, op, body); return;
            case 798: await HandleRequestUserChannelAsync(stream, s, body); return;
            case 817:
            case 826: await HandleMedalGemAsync(stream, s, op, body); return;
            case 880:
            case 881:
            case 889:
            case 890: await HandleEquipmentEmblemAsync(stream, s, op, body); return;
            case 527: await HandleCrystalSelectionAsync(stream, s, body); return;
            case 316 when s.Selected != null && Packets.RetainGateRoom(s.DungeonId, s.SirocoChainQuest)
                && s.LoadedStoryRooms.Contains(s.MapId) && body.Length == 7
                && body[0] is 1 or 2 or 3 && BitConverter.ToUInt32(body, 1) == 61235
                && (s.Phase == "Dungeon" || (s.Phase == "Town" && body[0] == 3)):
                await SendAsync(stream, s, 1, 316, Packets.Ack(), "ghent-at5t-operation316");
                return;
            case 829 when s.Selected != null && Packets.RetainGateRoom(s.DungeonId, s.SirocoChainQuest)
                && s.LoadedStoryRooms.Contains(s.MapId) && s.MapId is 92270 or 92271 or 92291
                && s.Phase is "Dungeon" or "Town":
                await SendAsync(stream, s, 1, 829, Packets.Ack(), "ghent-at5t-interact829");
                return;
            case 1710:
            case 1873:
            case 1913:
            case 1949: await FestivalPanelActionAsync(stream, s, op, body); return;
        }
    }

    private async Task HandleRequestUserChannelAsync(Stream stream, GameSession s, byte[] body)
    {
        int off = 1;
        if (body.Length < 5 || !GuildClientPackets.TryReadText(body, ref off, 49, out var name) || off != body.Length || name.Length == 0)
        {
            await SendAsync(stream, s, 1, 798, GuildClientPackets.UserChannelNotFound(1), "user-channel-notfound798");
            return;
        }
        byte serverGroup = body[0];
        var target = _online.Values.FirstOrDefault(v => v != null && CurrentPlayer(v) && v.Stream != null && v.Selected != null
            && v.Account == v.Selected.AccountId && string.Equals(v.Selected.Name, name, StringComparison.Ordinal));
        if (target?.Selected is not { } selected)
        {
            await SendAsync(stream, s, 1, 798, GuildClientPackets.UserChannelNotFound(1), "user-channel-notfound798");
            return;
        }
        var channel = ChannelOp1For(target);
        byte channelGroup = channel[7];
        byte channelNo = channel[9];
        byte replyServerGroup = serverGroup != 0 ? serverGroup : channelGroup;
        await SendAsync(stream, s, 1, 798, GuildClientPackets.UserChannelFound(replyServerGroup, selected.Name, channelGroup, channelNo), "user-channel798");
    }
}
