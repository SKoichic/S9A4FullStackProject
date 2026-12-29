using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class CharStore
{
    // 一次扣除多个契约并延长期限，同一笔存档。锁定或位置不符的格子跳过，不影响其他契约。
    internal (CharRow? Row, List<(int Slot, long Item, long Left)> Changed) UseBagContracts(CharRow row, bool all)
    {
        var changed = new List<(int Slot, long Item, long Left)>();
        var parts = new List<(uint, int, long, long)>();
        var rewards = new List<GiftCatalog.Reward>();
        var types = new HashSet<byte>();
        foreach (var held in GetInventory(row).Where(i => i.Count > 0 && PremiumContracts.Rules.ContainsKey(i.ItemId))
                     .OrderBy(i => PremiumContracts.Rules[i.ItemId].Seconds).ThenBy(i => i.Slot))
        {
            if (!AllowedBagPosition(row, held.ItemId, held.Slot) || LockedInBag(row, held.Slot)) continue;
            if (!types.Add(PremiumContracts.Rules[held.ItemId].Type) && !all) continue;
            long count = all ? Math.Min(held.Count, 1000) : 1;
            parts.Add((0u, held.Slot, held.ItemId, count));
            rewards.Add(new GiftCatalog.Reward(held.ItemId, count, "premium"));
            changed.Add((held.Slot, held.ItemId, held.Count - count));
        }
        if (parts.Count == 0) return (null, changed);
        var root = PrepareBagRemoval(row, parts, out var inv);
        if (root == null) return (null, changed);
        return (CommitPremiumGift(row, WithInventory(root.ToJsonString(), inv), rewards), changed);
    }
}

public sealed partial class GameServer
{
    // 部分契约在客户端走 C507（带动作号）而不是 C44。两条路径使用同一笔扣除与期限规则。
    private async Task<bool> UseContractActionAsync(Stream stream, GameSession s, byte[] body)
    {
        if (body.Length != 19 || s.Selected is not { } before || !CurrentPlayer(s)) return false;
        ushort slot = BitConverter.ToUInt16(body, 0);
        long item = CharStore.GetInventory(before).FirstOrDefault(i => i.Slot == slot && i.Count > 0).ItemId;
        if (!PremiumContracts.Rules.ContainsKey(item)) return false;
        uint action = BitConverter.ToUInt32(body, 7);
        var (saved, remaining) = s.Phase is "Town" or "Dungeon"
            ? _store.UsePremiumContract(before, slot, item) : (null, 0L);
        _log.Write($"DIAG contract-use op=507 char={before.Id} slot={slot} item={item} action={action} ok={saved != null}");
        if (saved == null)
        {
            await SendTicket507FailAsync(stream, s, slot, action);
            await ActivityFeedbackAsync(stream, s, "契约 · 暂时无法使用，请检查道具锁和所在栏位，契约已保留。");
            return true;
        }
        ApplyTicketRow(s, saved);
        var ack = new byte[8];
        ack[0] = 1;
        BitConverter.GetBytes(slot).CopyTo(ack, 1);
        BitConverter.GetBytes(action).CopyTo(ack, 4);
        await SendAsync(stream, s, 1, 507, ack, "premium-contract507");
        await SendAsync(stream, s, 0, 14, Packets.UpdateItem14(slot, remaining > 0 ? item : uint.MaxValue, remaining,
            CharStore.GetUnsealed(saved), CharStore.GetDurability(saved)), "premium-contract14");
        await SendPremiumContractsAsync(stream, s);
        await ActivityFeedbackAsync(stream, s, $"契约 · 已生效，持续时间延长 {ContractSpan(PremiumContracts.Rules[item].Seconds)}。");
        return true;
    }

    private static string ContractSpan(long seconds) =>
        seconds >= 86400 ? $"{seconds / 86400} 天" : $"{Math.Max(1, seconds / 3600)} 小时";

    // 客户端不肯送出使用请求时的备用入口。「使用契约」各类用 1 个，「全部契约」把背包里的全部用掉。
    private async Task<bool> TryContractChatAsync(Stream stream, GameSession s, byte[] body)
    {
        if (body.Length < 17 || body[0] is not (2 or 3) || s.Phase != "Town" || !CurrentPlayer(s)) return false;
        int at = 7;
        if (!NativeSocialText.Read(body, ref at, 8, out string text) || at != body.Length ||
            text is not ("使用契约" or "使用契约" or "全部契约" or "全部契约")) return false;
        var before = s.Selected!;
        var (saved, changed) = _store.UseBagContracts(before, text.StartsWith("全部", StringComparison.Ordinal));
        _log.Write($"DIAG contract-chat char={before.Id} stacks={changed.Count} ok={saved != null}");
        if (saved == null)
        {
            await ActivityFeedbackAsync(stream, s, changed.Count == 0
                ? "契约 · 背包里没有可使用的契约，请检查道具锁。" : "契约 · 未能保存，契约已保留，请稍后重试。");
            return true;
        }
        await PublishUsedContractsAsync(stream, s, saved, changed, "已生效");
        return true;
    }

    // 原版的单个契约取得后立即生效，只有礼盒会进背包。罐子、任务、邮件等流程仍照常发放，
    // 在该次请求的回复全部送出后，于城镇把背包里的契约一次转成账号期限。上锁的保留不动。
    private async Task ActivateReceivedContractsAsync(Stream stream, GameSession s)
    {
        if (s.Phase != "Town" || DuelChannel(s) || !CurrentPlayer(s) || s.Selected is not { } row ||
            ReferenceEquals(s.ContractsCheckedRow, row)) return;
        s.ContractsCheckedRow = row;
        if (!CharStore.GetInventory(row).Any(i => i.Count > 0 && PremiumContracts.Rules.ContainsKey(i.ItemId))) return;
        var (saved, changed) = _store.UseBagContracts(row, all: true);
        if (changed.Count == 0) return;
        _log.Write($"DIAG contract-auto char={row.Id} items=[{string.Join(",", changed.Select(c => c.Item))}] ok={saved != null}");
        if (saved == null) return;
        await PublishUsedContractsAsync(stream, s, saved, changed, "已自动生效");
        s.ContractsCheckedRow = s.Selected;
    }

    private async Task PublishUsedContractsAsync(Stream stream, GameSession s, CharRow saved,
        List<(int Slot, long Item, long Left)> changed, string done)
    {
        ApplyTicketRow(s, saved);
        foreach (var (slot, item, left) in changed)
            await SendAsync(stream, s, 0, 14, Packets.UpdateItem14(slot, left > 0 ? item : uint.MaxValue, left,
                CharStore.GetUnsealed(saved), CharStore.GetDurability(saved)), "contract-chat14");
        await SendPremiumContractsAsync(stream, s);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expires = _store.PremiumExpirations(s.Account);
        var lines = new List<string>();
        foreach (byte type in changed.Select(c => PremiumContracts.Rules[c.Item].Type).Distinct())
        {
            string name = type switch { 22 => "霸王契约", 27 => "达人契约", 84 => "成长契约", 97 => "晶之契约", _ => "契约" };
            lines.Add(name + "剩 " + ContractSpan(Math.Max(0, expires.GetValueOrDefault(type) - now)));
        }
        string summary = string.Join("、", lines);
        await ActivityFeedbackAsync(stream, s, "契约 · " + done + "。" + summary + "。");
    }
}
