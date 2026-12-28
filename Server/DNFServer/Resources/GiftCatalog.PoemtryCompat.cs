using System.Collections.Generic;

namespace FreshRoot;

// 对齐 poemtry 的礼盒开箱计划字段：批量开箱/奖章/初始镶嵌/工艺/护石 由
// GiftCatalog 的 poemtry 版批量逻辑填充。S9A4 既有单开路径不读这些字段，默认值保持兼容。
public static partial class GiftCatalog
{
    public sealed partial record Plan
    {
        public int GoldDelta {get;init;}
        public List<long> DeferredItems {get;init;}=new();
        public Dictionary<int,string> InitialSockets {get;init;}=new();
        public List<(long Item,long Count)> Medals {get;init;}=new();
        public Dictionary<int,CharStore.CraftState> Craft {get;init;}=new();
        public List<CharStore.TalismanItem> Talismans {get;init;}=new();
    }

    internal static bool RetiredEventItem(long item) => item is 490016725 or 490021624;
}
