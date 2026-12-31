using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Npgsql;

namespace FreshRoot;

// poemtry 角色服务契约（etc/(r)cerashop.etc [selectable character premium]）。
public static partial class PremiumContracts
{
    public const byte ConquerorType = 22, SkillMasterType = 27, GrowthType = 84;
    public static readonly Dictionary<long, (byte Slot, long Seconds)> ServiceRules = new()
    {
        { 2682205L, (6, 604800L) }, // 自动修理
        { 2682206L, (7, 604800L) }, // 高效开罐
        { 2681931L, (1, 604800L) }, // 双倍袖珍罐服务
        { 2681932L, (2, 604800L) }, // 任务助手
        { 2681933L, (3, 604800L) }, // 7种Buff效果
        { 2681929L, (4, 604800L) }, // HP/MP自动恢复
        { 2681930L, (5, 604800L) }, // 免费解除虚弱状态
    };
    public const byte QuestHelperSlot = 2, AutoRepairSlot = 6, SevenBuffSlot = 3, HpMpSlot = 4;
    public const int AutoRepairDailyLimit = 6, SevenBuffDailyLimit = 10;
    public const byte ServiceKeyBase = 200;
    public static byte ServiceKey(byte slot) => (byte)(ServiceKeyBase + slot);
    public static bool IsPremiumType(byte key) => key is 22 or 27 or 84 or 97;
    public static bool IsServiceKey(byte key) => key >= ServiceKeyBase && key < ServiceKeyBase + 8;
    public static bool TryResolveContractItem(long itemId, out byte key, out long seconds)
    {
        if (Rules.TryGetValue(itemId, out var rule)) { key = rule.Type; seconds = rule.Seconds; return true; }
        if (ServiceRules.TryGetValue(itemId, out var service)) { key = ServiceKey(service.Slot); seconds = service.Seconds; return true; }
        key = 0; seconds = 0; return false;
    }
}

public sealed partial class CharStore
{
    // 角色服务每日使用次数（state_json.character_services = {day, used[8]}），按中国时间 06:00 日切。
    // 注意：S9A4 的 897/NativeDevilStatus 仍以既有 DevilService 账本为准；这些 poemtry 兼容函数供
    // 使用 character_services 的迁移模块调用，不要与 DevilService 同时接入同一 897 流程。
    public static byte[] GetServiceUsage(CharRow? row, DateTimeOffset now)
    {
        var used = new byte[8];
        if (row == null) return used;
        try
        {
            var node = JsonNode.Parse(row.StateJson)?["character_services"];
            if (node == null || node["day"]?.GetValue<string>() != FatigueRules.FatigueDay(now)) return used;
            if (node["used"] is JsonArray arr)
                for (int i = 0; i < 8 && i < arr.Count; i++)
                    used[i] = (byte)Math.Clamp(arr[i]?.GetValue<int>() ?? 0, 0, 255);
        }
        catch { }
        return used;
    }

    public static string WithServiceUsage(string stateJson, byte slot, byte value, DateTimeOffset now)
    {
        var root = JsonNode.Parse(stateJson)!.AsObject();
        string day = FatigueRules.FatigueDay(now);
        var arr = new JsonArray();
        byte[] current = new byte[8];
        if (root["character_services"] is JsonObject old && old["day"]?.GetValue<string>() == day &&
            old["used"] is JsonArray prev)
            for (int i = 0; i < 8 && i < prev.Count; i++)
                current[i] = (byte)Math.Clamp(prev[i]?.GetValue<int>() ?? 0, 0, 255);
        if (slot < 8) current[slot] = value;
        foreach (var b in current) arr.Add(b);
        root["character_services"] = new JsonObject { ["day"] = day, ["used"] = arr };
        return root.ToJsonString();
    }

    internal CharRow? CommitState(CharRow expected, string state) => CommitCharacterState(expected, state);

    public CharRow? IncrementServiceUsage(CharRow expected, byte slot, DateTimeOffset now)
    {
        var usage = GetServiceUsage(expected, now);
        return CommitCharacterState(expected,
            WithServiceUsage(expected.StateJson, slot, (byte)Math.Min(255, usage[slot] + 1), now));
    }

    // 消耗背包中的权益/服务道具并延长账号期限（poemtry UseContractItem）。
    internal CharRow? UseContractItem(CharRow row, int slot, long itemId)
    {
        if (row == null || !PremiumContracts.TryResolveContractItem(itemId, out _, out _) ||
            !AllowedBagPosition(row, itemId, slot)) return null;
        var root = PrepareBagRemoval(row, [(0u, slot, itemId, 1L)], out var inv);
        if (root == null) return null;
        return CommitPremiumGift(row, WithInventory(root.ToJsonString(), inv),
            [new GiftCatalog.Reward(itemId, 1, "premium")]);
    }

    private static void DebitInTransaction(NpgsqlConnection c, NpgsqlTransaction tx, string account, int cost)
    {
        using var q = new NpgsqlCommand(
            "UPDATE accounts SET cera=cera-@cost WHERE id=@a AND cera>=@cost", c, tx);
        q.Parameters.AddWithValue("a", account);
        q.Parameters.AddWithValue("cost", cost);
        if (cost <= 0 || q.ExecuteNonQuery() != 1) throw new InvalidOperationException("点券余额不足或账号不存在");
    }

    internal static string PremiumSelfTest()
    {
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("premium-selftest FAIL " + name);
        }
        var nowOffset = DateTimeOffset.UtcNow;
        long now = nowOffset.ToUnixTimeSeconds();
        Check(PremiumContracts.TryResolveContractItem(30L, out byte contractKey, out long contractSeconds)
            && contractKey == PremiumContracts.ConquerorType && contractSeconds == 86400, "resolve-contract");
        Check(PremiumContracts.TryResolveContractItem(2681933L, out byte serviceKey, out long serviceSeconds)
            && serviceKey == PremiumContracts.ServiceKey(PremiumContracts.SevenBuffSlot) && serviceSeconds == 604800, "resolve-service");
        Check(!PremiumContracts.TryResolveContractItem(1L, out _, out _), "reject-unknown");
        var extended = PremiumContracts.Extend(new Dictionary<byte, long>(),
            [new GiftCatalog.Reward(30L, 1, "premium"), new GiftCatalog.Reward(2681933L, 2, "premium")], now);
        Check(extended[PremiumContracts.ConquerorType] == now + 86400 &&
            extended[serviceKey] == now + 2 * 604800, "extend");
        var state = WithServiceUsage(NewState(0), PremiumContracts.SevenBuffSlot, 3, nowOffset);
        var probe = new CharRow(1, "premium-probe", 0, "probe", 100, 0, state);
        var usage = GetServiceUsage(probe, nowOffset);
        Check(usage[PremiumContracts.SevenBuffSlot] == 3 && usage[PremiumContracts.HpMpSlot] == 0, "usage-roundtrip");
        Check(GetServiceUsage(probe, nowOffset.AddDays(1)).All(x => x == 0), "usage-day-reset");
        var snapshot = Packets.PremiumServicesSnapshot(
            new Dictionary<byte, long> { [serviceKey] = now + 600 }, now, usage);
        Check(snapshot.Length == 77 && snapshot[0] == 1 && snapshot[1] == 1 &&
            BitConverter.ToUInt32(snapshot, 5 + PremiumContracts.SevenBuffSlot * 9 + 4) == now + 600 &&
            snapshot[5 + PremiumContracts.SevenBuffSlot * 9 + 8] == 3, "snapshot-897");

        string root = Path.Combine(Path.GetTempPath(), "premium-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "state"));
        try
        {
            var log = new FileLog(root);
            var cfg = AppConfig.Load(root, log);
            var store = new CharStore(cfg, log, root);
            store.EnsureAccount("premium");
            var created = store.CreateCharacter("premium", "prem", 0, 0);
            Check(created != null, "create");
            var added = store.AddInventoryItem("premium", created!.Id, 2681933L, 1);
            Check(added.Row != null && added.Slot >= 0, "add-item");
            var used = store.UseContractItem(added.Row!, added.Slot, 2681933L);
            Check(used != null, "use-contract-item");
            var deadlines = store.PremiumExpirations("premium");
            Check(deadlines.TryGetValue(serviceKey, out long until) && until > now, "deadline-extended");
            Check(GetInventory(used!).All(i => i.ItemId != 2681933L), "item-consumed");
            var incremented = store.IncrementServiceUsage(used!, PremiumContracts.SevenBuffSlot, nowOffset);
            Check(incremented != null &&
                GetServiceUsage(incremented, nowOffset)[PremiumContracts.SevenBuffSlot] == 1, "increment-usage");
            Check(store.FlushPendingSave(), "flush");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
        return "premium-selftest PASS resolve extend usage snapshot contract-item";
    }
}

public sealed partial class GameServer
{
    private bool PremiumActive(GameSession s, byte type, long now)
    {
        if (s.PremiumDeadlines == null) s.PremiumDeadlines = _store.PremiumExpirations(s.Account ?? "");
        return s.PremiumDeadlines.TryGetValue(type, out long until) && until > now;
    }

    // PC 房每日领取状态：S9A4 以持久化的 FileDb.PcRoomClaims（CharStore.PcDay）为准，
    // 这里仅提供 poemtry 同名的只读适配，不另建 _pcRoomClaimed 内存账本。
    private (int Day, bool Login, bool Box) GetPcRoomState(string account)
    {
        var pc = _store.PcDay(account, DateTimeOffset.UtcNow);
        return int.TryParse(pc.Day, out int day) ? (day, pc.Login, pc.Box) : (0, pc.Login, pc.Box);
    }

    private byte[] ServiceUsageFor(GameSession s, long now)
    {
        var usage = CharStore.GetServiceUsage(s.Selected, DateTimeOffset.FromUnixTimeSeconds(now));
        if (s.Phase == "Dungeon" && s.DungeonEnteredAt != default && s.HpMpRecoveryUsedRun == s.DungeonEnteredAt)
            usage[PremiumContracts.HpMpSlot] = 1;
        return usage;
    }

    // 合并 poemtry PublishPremiumContractsAsync 与 S9A4 既有 SendPremiumContractsAsync：
    // 保留 SoloPerks / PcClaimDay / DevilService 账本，并补上达人契约到期回收、N19 刷新与 N889 投影。
    private async Task PublishPremiumContractsAsync(Stream stream, GameSession s, bool refreshSkills)
    {
        if (s.Selected == null || s.Account == null) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool previousMaster = s.SkillMasterRefreshAt > 0;
        bool expiredSkills = false;
        if (!IsDuelChannel(s))
        {
            var ex = _store.ExpireSkillMaster(s.Selected, now);
            if (ex != null && !ReferenceEquals(ex, s.Selected))
            {
                ApplyTicketRow(s, ex);
                expiredSkills = true;
                _log.Write($"DIAG skill-master-expired char={s.Selected.Id} sp={CharStore.GetSpSpent(s.Selected)}");
            }
        }
        var deadlines = GetPremiumDeadlines(s);
        var active = deadlines.Where(p => p.Value > now && PremiumContracts.IsPremiumType(p.Key))
            .OrderBy(p => p.Key).ToList();
        var list = new List<(byte Type, ulong Remaining)>();
        foreach (var p in active) list.Add((p.Key, (ulong)(p.Value - now)));
        if (!list.Any(x => x.Type == 128)) list.Add((128, uint.MaxValue));
        AddSoloPerks(list, s.Perks);
        await SendAsync(stream, s, 0, 1755, PremiumList(list), "premium-active1755");
        foreach (var p in active)
        {
            var change = new List<byte> { 2, 0, p.Key };
            change.AddRange(BitConverter.GetBytes((ulong)(p.Value - now)));
            await SendAsync(stream, s, 0, 66, change.ToArray(), "premium-change66");
        }
        if (deadlines.Keys.Any(PremiumContracts.IsServiceKey)) await SendDevilStatusAsync(stream, s);
        await SendPcClaimStateAsync(stream, s, _store.PcDay(s.Account, DateTimeOffset.UtcNow));
        await SendAsync(stream, s, 0, 1740, new byte[] { s.Perks.Epic ? (byte)1 : (byte)0 }, "pcroom-rental1740");
        long until = deadlines.GetValueOrDefault(PremiumContracts.SkillMasterType);
        s.SkillMasterRefreshAt = !IsDuelChannel(s) && until > now ? until : 0;
        if (refreshSkills && !IsDuelChannel(s) &&
            (expiredSkills || previousMaster != (s.SkillMasterRefreshAt != 0)))
            await SendAsync(stream, s, 0, 19, SkillInfoFor(s, true), "skill-master-refresh19");
        await SendAsync(stream, s, 0, 889, new byte[] { 0, CharStore.GetCrystalSelection(s.Selected) }, "premium-crystal889");
    }

    // poemtry 的 C897 角色服务请求入口已并入 S9A4 既有 DevilService 账本处理（NativeDevilUseAsync）。
    private Task HandleCharacterServiceRequestAsync(Stream stream, GameSession s, byte[] body) =>
        NativeDevilUseAsync(stream, s, body);
}
