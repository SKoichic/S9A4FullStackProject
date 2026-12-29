using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    // 装扮预设橱窗扩展券。橱窗数量与预设内容的数据包尚未确认，先明确拒绝并保留道具，
    // 同时记下请求内容。不得以扣一张券代替真正的解锁。
    internal const long WardrobeWindowTicket = 490704493;

    private async Task RefuseWardrobeTicketAsync(Stream stream, GameSession s, ushort slot, byte[] body)
    {
        _log.Write($"DIAG wardrobe-ticket op=44 char={s.Selected?.Id} slot={slot} body={Convert.ToHexString(body)}");
        await SendAsync(stream, s, 1, 44, Packets.Fail(20), "wardrobe-ticket-unavailable44");
        await ActivityFeedbackAsync(stream, s, "装扮预设橱窗 · 该功能尚未开放，扩展券已保留。");
    }

    // 2026-12-27 实测：客户端右键使用走 C507，动作 220，其余栏位皆为 0。
    // 之前落入 ticket507-badbody，没有任何回复。
    private async Task<bool> RefuseWardrobeActionAsync(Stream stream, GameSession s, byte[] body)
    {
        const uint action = 220;
        if (body.Length != 19 || s.Selected == null || BitConverter.ToUInt32(body, 7) != action) return false;
        ushort slot = BitConverter.ToUInt16(body, 0);
        if (!CharStore.GetInventory(s.Selected).Any(i => i.Slot == slot && i.ItemId == WardrobeWindowTicket)) return false;
        _log.Write($"DIAG wardrobe-ticket op=507 char={s.Selected.Id} slot={slot} body={Convert.ToHexString(body)}");
        await SendTicket507FailAsync(stream, s, slot, action);
        await ActivityFeedbackAsync(stream, s, "装扮预设橱窗 · 该功能尚未开放，扩展券已保留。");
        return true;
    }

    // 2026-12-27 下架：商城商品 105511 与探险记 60 级奖励皆已移除。
    // 客户端商城页面来自 PVF，仍会显示该商品，在此说明并且不扣点券。
    private const uint WardrobeWindowSale = 105511;

    private async Task<bool> RefuseWardrobeSaleAsync(Stream stream, GameSession s, byte[] body)
    {
        if (body.Length < 4 || body[2] is < 1 or > 32 || body.Length < 4 + 15 * body[2] ||
            !Enumerable.Range(0, body[2]).Any(i => BitConverter.ToUInt32(body, 7 + 15 * i) == WardrobeWindowSale)) return false;
        int lines = body[2] > 1 ? body[2] : 0;
        _log.Write($"DIAG wardrobe-sale-closed char={s.Selected?.Id} lines={body[2]}");
        await SendAsync(stream, s, 1, 64, Packets.CashShopRejected(Packets.CashShopExplained, WardrobeWindowSale, lines, lines), "wardrobe-sale-closed64");
        await SendAsync(stream, s, 0, 53, Packets.CeraWallet53(s.Selected == null ? 0 : CharStore.GetCera(s.Selected)), "wardrobe-sale-wallet53");
        await ActivityFeedbackAsync(stream, s, "装扮预设橱窗扩展券已下架，整单未扣点券。");
        return true;
    }

    // C1586 [U8 预设序号]：套用装扮预设。回包格式未确认，只提示，不送猜测的 ACK。
    private async Task RefuseWardrobePresetAsync(Stream stream, GameSession s, byte[] body)
    {
        _log.Write($"DIAG wardrobe-preset1586 char={s.Selected?.Id} body={Convert.ToHexString(body)}");
        if (s.Selected != null) await ActivityFeedbackAsync(stream, s, "装扮预设 · 该功能尚未开放。");
    }

    // 只在城镇、持有该券且请求很短时记下未知请求的内容，用来找出开窗与切换预设的数据包。
    private static bool HoldsWardrobeTicket(GameSession s, byte[] body) =>
        body.Length <= 64 && s.Phase == "Town" && s.Selected != null &&
        CharStore.GetInventory(s.Selected).Any(i => i.ItemId == WardrobeWindowTicket);
}
