using System;

namespace FreshRoot;

// 每日重置的视图提交入口（原 CharStore.DailyFatigue.cs 拆分的存储耦合部分）。
// 纯规则在 FatigueRules；本方法提交后的 fatigue 变更由提交点 CommitB6Direct 直写 MySQL。
public sealed partial class CharStore
{
    public CharRow RefreshDailyFatigue(CharRow expected, DateTimeOffset now)
    {
        string state = FatigueRules.NormalizeFatigueState(expected.StateJson, now);
        return state == expected.StateJson ? expected : CommitCharacterState(expected, state);
    }
}
