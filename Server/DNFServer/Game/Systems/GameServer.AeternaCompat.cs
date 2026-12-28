#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FreshRoot;

// 三类迁移引入的 poemtry 调用点：这些成员在 S9A4 里没有同名实现，
// 这里按 poemtry 原文补回，并改接 S9A4 既有等价设施（PublishSanityAsync、
// SendAppearanceFlagsAsync、TownUserInfo549For…）。
public sealed partial class GameServer
{
    // ---- 永恒大陆喇叭（poemtry ExpeditionSpeechAsync） ----
    private async Task ExpeditionSpeechAsync(Stream stream, GameSession s, ushort op, byte[] body)
    {
        int at = 7;
        if (op != 17 || !CurrentPlayer(s) || s.Selected is not { } row || !ExpeditionChannel(s) ||
            !(ExpeditionTown(s) || s.Phase == "Dungeon" && s.Expedition?.Matches(s) == true) ||
            body.Length < 11 || BitConverter.ToUInt16(body, 1) != 0 ||
            !NativeSocialText.Read(body, ref at, 511, out var text) || at != body.Length ||
            text.Length >= 255 || text.Contains('%') || string.IsNullOrWhiteSpace(text) ||
            EpicReplay(s, op, s.EpicSequence) || s.NextHorn > Environment.TickCount64 ||
            HornSpeech(s, row, text, 77) is not { } packet) return;
        int slot = BitConverter.ToInt32(body, 3);
        if (_store.SpendExpeditionHorn(row, slot) is not { } saved) return;
        RememberEpic(s, op, s.EpicSequence);
        s.NextHorn = Environment.TickCount64 + 3000;
        ApplyTicketRow(s, saved);
        await SendAsync(stream, s, 0, 118, packet, "horn118");
        await SendCraftChangesAsync(stream, s, row);
        foreach (var peer in _online.Values)
            if (peer != s && CurrentPlayer(peer) && peer.GamePort == s.GamePort &&
                peer.Phase is "Town" or "Dungeon" && !BlockedPair(s, peer))
                await SendToSessionAsync(peer, 0, 118, packet, "horn118-peer");
    }

    // ---- 永恒大陆补给消耗 / 变身药水预览（poemtry ExpeditionSupplyAsync） ----
    private async Task ExpeditionSupplyAsync(Stream stream, GameSession s, ushort slot, long item, byte[] body)
    {
        Task Reject() => SendAsync(stream, s, 1, 44, Packets.Fail(20), "supply-denied");
        if (!CurrentPlayer(s) || !ExpeditionChannel(s) || s.Selected is not { } row || body.Length != 15 ||
            body[2] != 0 || BitConverter.ToUInt32(body, 7) != item || EpicReplay(s, 44, s.EpicSequence))
        { await Reject(); return; }
        bool costume = AeternaCN.DisguisePotion(item);
        int key = item is 490019768 or 490019772 ? 0 : item is >= 490019763 and <= 490019766 or 490019769 ? 10 : -(int)item;
        long now = Environment.TickCount64;
        if (s.PotionReadyAt.GetValueOrDefault(key) > now || (!costume || !ExpeditionTown(s)) &&
            s.Expedition?.CanUseSupply(s) != true) { await Reject(); return; }
        RememberEpic(s, 44, s.EpicSequence);
        if (costume)
        {
            var view = s.ExpeditionView ??= new AeternaCN.View(row.Id, _expeditionOpened);
            if (view.Character != row.Id || view.PendingDisguise?.Waiting(now) == true || !CharStore.GearSlotsOpen(row, slot))
            { await Reject(); return; }
            view.PendingSlot = slot; view.PendingOwner = row; view.PendingAdmission = s.DungeonEnteredAt;
            view.PendingDisguise = new AeternaCN.Disguise((int)item, 0, now);
            await SendAsync(stream, s, 1, 44, new byte[] { 1 }.Concat(body.Take(11)).ToArray(), "disguise-preview");
            await SendAsync(stream, s, 0, 14, Packets.UpdateItem14(slot, item, CharStore.GetInventory(row).First(i => i.Slot == slot).Count), "disguise-keep");
            return;
        }
        if (_store.PaySupply(row, slot, item) is not { } saved) { await Reject(); return; }
        s.PotionReadyAt[key] = now + (key >= 0 ? 10000 : 1000);
        await ConfirmExpeditionItemAsync(stream, s, row, saved, slot, BitConverter.ToUInt32(body, 3), item);
    }

    // ---- 转职/职业书使用后的角色与技能刷新（poemtry SendCareerStateAsync） ----
    private async Task SendCareerStateAsync(Stream stream, GameSession s)
    {
        await SendAsync(stream, s, 0, 2, UserInfo637For(s, 2), "career-actor2");
        await SendSelfActorAsync(stream, s, TownUserInfo549For(s), "career-detail2");
        await SendAsync(stream, s, 0, 19, SkillInfoFor(s, true, AvailableSp(s, s.Selected?.Level ?? 1), AvailableTp(s)), "career-skills19");
    }

    // ---- 一次性购买整篮回执：每个商品一条 op64（poemtry SendBasketResultsAsync） ----
    private async Task SendBasketResultsAsync(Stream stream, GameSession s, uint[] ids, string label)
    {
        for (int i = 0; i < ids.Length; i++)
            await SendAsync(stream, s, 1, 64, Packets.CashShopPurchased(ids[i], ids.Length, i + 1), label);
    }

    // ---- 城镇技能快照（poemtry RefreshTownSkillsAsync） ----
    private Task RefreshTownSkillsAsync(Stream stream, GameSession s)
    {
        if (s.Selected == null || s.Phase != "Town" || s.Account != s.Selected.AccountId) return Task.CompletedTask;
        return SendAsync(stream, s, 0, 19, Packets.SkillInfoTown(AvailableSp(s, s.Selected.Level), SkillList(s), AvailableTp(s)), "town-actor-skills19");
    }

    // ---- 护石/符文变更后：actor 与技能一起重发（poemtry RefreshRuneSkillsAsync） ----
    private async Task RefreshRuneSkillsAsync(Stream stream, GameSession s)
    {
        if (s.Selected == null || s.Phase != "Town") return;
        // List 46 and worn rows omit the actor's skill modifiers. Send the updated socket order before skills.
        await SendSelfActorAsync(stream, s, TownUserInfo549For(s), "rune-actor2");
        await RefreshTownSkillsAsync(stream, s);
    }

    // ---- 三格护石栏全量（op14，poemtry TalismanWorn14All） ----
    private static byte[] TalismanEmptyRow(int wornSlot)
    {
        var row = new byte[153];
        BitConverter.GetBytes((ushort)wornSlot).CopyTo(row, 0);
        BitConverter.GetBytes(0xFFFFFFFFu).CopyTo(row, 2);
        BitConverter.GetBytes(0u).CopyTo(row, 6);
        return row;
    }

    private static byte[] TalismanWorn14All(CharRow row)
    {
        var worn = CharStore.GetWornTalismans(row);
        var data = new List<byte> { 3 };
        Wire.PutU16(data, 3);
        for (int slot = 34; slot <= 36; slot++)
        {
            var t = worn.FirstOrDefault(x => x.Slot == slot && x.Item > 0);
            data.AddRange(t != null ? TalismanRow(t) : TalismanEmptyRow(slot));
        }
        return data.ToArray();
    }

    // ---- 进入地下城前重发装备/护石快照（poemtry SendDungeonGearAsync） ----
    private async Task SendDungeonGearAsync(Stream stream, GameSession s)
    {
        if (s.Selected is not { } row) return;
        await SendAsync(stream, s, 0, 13, Packets.WornSnapshot13(row), "dungeon-worn13");
        await SendAsync(stream, s, 0, 13, TalismanInventory(row), "dungeon-item13-c46");
        foreach (var worn in CharStore.GetWornTalismans(row))
            await SendAsync(stream, s, 0, 14, TalismanWorn14(worn), "dungeon-talisman-worn14");
    }

    // ---- 外观开关刷新（op343，poemtry RestoreAppearanceAsync 接到 S9A4 外观位图） ----
    private Task RestoreAppearanceAsync(Stream stream, GameSession s) =>
        SendAppearanceFlagsAsync(stream, s, "restore-appearance343");

    // ---- 账号材料（list44）变动后同步（poemtry SyncAccountMaterialsAsync） ----
    private async Task SyncAccountMaterialsAsync(Stream stream, GameSession s)
    {
        if (s.Selected == null) return;
        byte[] body = Packets.AccountMaterialInventory44(s.Selected);
        if (s.LastAccountMaterial44 == null && body.Length <= 3) { s.LastAccountMaterial44 = body; return; }
        if (s.LastAccountMaterial44 != null && body.AsSpan().SequenceEqual(s.LastAccountMaterial44)) return;
        s.LastAccountMaterial44 = body;
        await SendAsync(stream, s, 0, 13, body, "account44-sync");
    }

    // ---- 土罐的袖珍罐窗口（C1956，poemtry JarWindowAsync） ----
    private async Task JarWindowAsync(Stream stream, GameSession s, byte[] body)
    {
        byte[] reply = Array.Empty<byte>();
        if (body.Length != 20 || body[13] > 1 || BitConverter.ToUInt32(body, 16) != DanjinJarCatalog.Jar ||
            !Activities.Active(2636) || !StandardEquipmentTown(s) || EpicReplay(s, 1956, s.EpicSequence) ||
            s.Selected is not { } row || _store.OpenJarWindow(row, BitConverter.ToUInt16(body, 14),
                body[13] == 0 ? 1 : 10, out reply) is not { } saved)
        {
            await SendAsync(stream, s, 1, 1956, Packets.Fail(20), "jar-denied");
            return;
        }
        RememberEpic(s, 1956, s.EpicSequence);
        ApplyTicketRow(s, saved);
        await SendAsync(stream, s, 1, 1956, reply, "jar1956");
        await SendCraftChangesAsync(stream, s, row);
    }

    // ---- 奥兹玛理智同步（poemtry SyncOzmaMeterAsync 接到 S9A4 OzmaRun.Sanity 的 Gauge 模型） ----
    private async Task SyncOzmaMeterAsync(GameSession s, string action, int value = 0)
    {
        if (s.Ozma is not { Finished: false, Failed: false } run || !OzmaMember(s, run) ||
            s.Selected is not { } row) return;
        var now = DateTimeOffset.UtcNow;
        switch (action)
        {
            case "enter":
                run.LoadSanity(row.Id, s.DungeonEnteredAt, now);
                await PublishSanityAsync(run, s);
                break;
            case "report":
                if (run.ReportSanity(row.Id, s.DungeonEnteredAt, (byte)Math.Clamp(value, 0, byte.MaxValue)))
                    await PublishSanityAsync(run);
                break;
            case "camp":
                run.ArriveCamp(row.Id, false, now);
                await PublishSanityAsync(run);
                break;
            case "coin":
                run.SanityCoin(row.Id, s.DungeonEnteredAt);
                await PublishSanityAsync(run);
                break;
            case "expand":
                if (run.SanitySupport(true, false, now)) await PublishSanityAsync(run);
                break;
            case "heal":
                if (run.SanitySupport(false, true, now)) await PublishSanityAsync(run);
                break;
        }
    }

    // ---- 刃影登录资格（poemtry GameServer.FestivalPanels.cs） ----
    internal static bool BladeLoginEligible(CharRow? row) =>
        row is { Level: >= 95 } && IsBladeSongChar(row);
}
