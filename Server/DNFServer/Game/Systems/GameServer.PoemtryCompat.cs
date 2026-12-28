using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    // 适配 poemtry 新功能模块：大区共享材料（op13 list45）变动后推送最新快照。
    private async Task SyncCommonInventoryAsync(Stream stream, GameSession s)
    {
        if (s.Selected == null) return;
        await SendAsync(stream, s, 0, 13, Packets.CommonInventory45(s.Selected), "common45-sync");
    }

    // 适配 poemtry GameServer.Season.WatcherInfo：凝视之光计量（0..300000）U32。
    private byte[] WatcherInfo(GameSession s)
    {
        int gauge = s.Selected == null || s.Selected.AccountId != s.Account ? 0 :
            _store.GetSeason(s.Account).WatcherGauge.GetValueOrDefault(s.Selected.Id);
        return BitConverter.GetBytes(Math.Clamp(gauge, 0, 300000));
    }

    // 适配 poemtry GameServer.Epic 的史诗操作去重回执（507 等带序号的 op）。


    // 适配 poemtry GameServer.BladeTravel.QuestSnapshot：S9A4 使用加速区域/路段解锁参数构建 342 已完成任务快照。

    // 适配 poemtry ThirdRewards.QueueThirdMail：S9A4 邮箱无 DungeonReceipt 字段，
    // 此处以新增的 AuctionMail.DungeonReceipt 作为去重回执键；附件上限沿用 poemtry 的 10。
    private bool QueueThirdMail(AuctionState st, CharRow row, string key, string sender, string title,
        List<(long Id, long Count)> items, long gold = 0)
    {
        if (st.Mails.Any(m => m.DungeonReceipt == key && m.ToCharId == row.Id && m.ToAccount == row.AccountId)) return true;
        if (gold < 0 || gold == 0 && items.Count == 0 || items.Count > 10 || items.Any(i => i.Id <= 0 || i.Count <= 0)) return false;
        var mail = new AuctionMail {
            Id = st.NextId++, ToCharId = row.Id, ToAccount = row.AccountId,
            Sender = sender, Title = title, Body = title + "奖励已送达，请查收。",
            CreatedAt = AuctionNow(), ExpiresAt = AuctionNow() + AuctionMailExpireDays * 86400L,
            Gold = gold, DungeonReceipt = key,
            Items = items.Select(i => new AuctionMailItem { ItemId = i.Id, Count = i.Count }).ToList()
        };
        st.Mails.Add(mail);
        try { return SaveAuctionState(st); }
        catch { st.Mails.Remove(mail); return false; }
    }
}
