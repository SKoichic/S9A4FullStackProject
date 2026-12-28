using System;
using System.Linq;

namespace FreshRoot;

public static partial class QuestCatalog
{
    // N342 位图保留位：V34 的 warp gate 以该 clearQuest 位控制无名镇传送按钮。
    internal const int NamelessWarpFlag = 29998;

    // poemtry 的四参 Completed：附带无名镇传送标记与 Oculus 对话（12154）回放判定。
    internal static byte[] Completed(CharRow row, uint town, uint area, bool showNameless)
    {
        var bytes = new byte[30004]; BitConverter.GetBytes(30000u).CopyTo(bytes, 0);
        if (row != null) foreach (uint id in EffectiveCompleted(row)) if (id > 0 && id < 30000) bytes[4 + id] = 1;
        bytes[4 + NamelessWarpFlag] = showNameless ? (byte)1 : (byte)0;
        if (town == 22 && area == 3 && bytes[4 + 12154] != 0 &&
            CharStore.GetAcceptedQuests(row).Any(id => (id is 3868 or 3869 or 3871 or 3872)
                && bytes[4 + id] == 0 && FactionQuests.Visible(row, id) && CharacterEligible(row, id)))
            bytes[4 + 12154] = 0;
        return Wire.ZlibCompress(bytes);
    }
}
