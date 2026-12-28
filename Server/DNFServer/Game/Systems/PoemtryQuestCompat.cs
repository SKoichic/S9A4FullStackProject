using System;
using System.Linq;

namespace FreshRoot;

public static partial class EpicQuests
{
    // C31/C33 与 N561 携带最多三段各 9 bit 的剩余计数（poemtry HuntProgressBits）。
    // S9A4 HuntRemaining 已是同布局（含 9-bit 压缩），直接复用。
    public static uint HuntProgressBits(CharRow? row, uint quest)
    {
        if (!HuntMap.Value.ContainsKey(quest)) return 1u;
        return HuntRemaining(row, quest);
    }
}

internal static partial class ExpertJobs
{
    // poemtry 的 N205 数据包入口名；S9A4 同格式实现为 Details。
    internal static byte[] Info(CharRow row) => Details(row);
}

internal sealed partial class BloodAltar
{
    // 试炼祭坛作为普通任务副本链（poemtry BloodAltar.Route）。
    internal SirocoQuestChain.Layout Route() => new(0, Dungeon, maps[0], maps[^1], 0,
        maps.Select((id, i) => new SirocoQuestChain.Room(id, (byte)i, 0, false)).ToArray(), 0);
}
