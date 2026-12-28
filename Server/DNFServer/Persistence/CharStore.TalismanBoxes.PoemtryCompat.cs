using System;
using System.Collections.Generic;

namespace FreshRoot;

// poemtry 将护石箱池的加载拆到 CharStore.TalismanBoxes.Pvf.cs，池条目类型与两个静态池仍定义在
// poemtry 版 CharStore.TalismanBoxes.cs 顶部。S9A4 该文件为旧版（走 RuneBook），这里按 poemtry
// 原样补出 Pvf 加载器依赖的三个声明，不改 S9A4 既有护石箱抽取实现。
public sealed partial class CharStore
{
    private sealed record BoxReward(uint Id, string[] Jobs, int[] Grows, int Level)
    {
        public int Rarity { get; init; }
    }

    private static Lazy<BoxReward[]> TalismanBoxPool = new(LoadTalismanPool, true);
    private static Lazy<BoxReward[]> SaintTalismanBoxPool = new(LoadSaintTalismanPool, true);
}
