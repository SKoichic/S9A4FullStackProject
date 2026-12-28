using System;
using System.IO;

namespace FreshRoot;

// 适配 poemtry 新功能模块（GM 掉落配置 / 新品质装备）所需的 DungeonRewards 公共入口。
public static partial class DungeonRewards
{
    // poemtry 的掉落判定：排除符文/护石，再按已知装备或装备表命中。
    public static bool IsDropGear(long id) => id > 0 && !CharStore.IsRune(id) && !CharStore.IsTalisman(id)
        && (CharStore.IsKnownEquipment(id) || IsEquipment(id));

    // 与 CharStore.GmTools 中装备调整道具使用同一品质编码。
    public static uint NewQuality() => CharStore.EncodeQuality(Random.Shared.Next(101));

    // 万分比（1300 = 13%，7 = 0.07%）换算为内部权重并校验组合是否可被 PrepareWisdom 抽取。
    private static int ResolveWisdomWeight(int fallback, int? perTenThousand, int scale)
    {
        if (!perTenThousand.HasValue) return fallback;
        int weight = perTenThousand.Value;
        if (weight < 0 || weight > 10_000) throw new InvalidDataException("Invalid Wisdom rate: 万分比需在 0~10000 之间");
        return checked((int)((long)weight * scale / 10_000));
    }

    public static void ValidateWisdomRates(int epicPerTenThousand, int mythicPerTenThousand)
    {
        var cfg = WisdomRules.Value.RootElement;
        int scale = cfg.GetProperty("scale").GetInt32();
        var rates = cfg.GetProperty("rates");
        int epic = ResolveWisdomWeight(0, epicPerTenThousand, scale);
        int mythic = ResolveWisdomWeight(0, mythicPerTenThousand, scale);
        int gold = rates.GetProperty("goldPillarWeight").GetInt32();
        int companion = rates.TryGetProperty("rainbowEpicWeight", out var companionValue) ? companionValue.GetInt32() : epic;
        long normalEpic = (long)epic * scale - (long)gold * scale - (long)mythic * companion;
        long normalScale = (long)(scale - mythic - gold) * scale;
        if (scale <= 0 || epic <= 0 || epic > scale || mythic < 0 || gold < 0 || companion < 0 || companion > scale || normalScale <= 0 || normalEpic < 0 || normalEpic > normalScale)
            throw new InvalidDataException("史诗/神话概率组合无效（金色柱子固定 10%，请提高史诗概率或降低神话概率）");
    }
}
