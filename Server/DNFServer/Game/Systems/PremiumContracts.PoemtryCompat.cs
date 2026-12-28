using System;
using System.Collections.Generic;
using System.Linq;

namespace FreshRoot;

// poemtry 角色服务契约（etc/(r)cerashop.etc [selectable character premium]）。
public static partial class PremiumContracts
{
    public const byte ConquerorType = 22, SkillMasterType = 27, GrowthType = 84, GrowthUnused = 0;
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

public sealed partial class GameServer
{
    private bool PremiumActive(GameSession s, byte type, long now)
    {
        if (s.PremiumDeadlines == null) s.PremiumDeadlines = _store.PremiumExpirations(s.Account ?? "");
        return s.PremiumDeadlines.TryGetValue(type, out long until) && until > now;
    }
}
