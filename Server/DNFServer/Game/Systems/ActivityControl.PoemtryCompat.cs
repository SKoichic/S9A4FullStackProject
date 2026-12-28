using System;
using System.Collections.Generic;
using System.Linq;

namespace FreshRoot;

public sealed partial class ActivityControl
{
    // poemtry 的 N108 参数化下发：沿用 S9A4 既有 VisibleEventIds/OfficialFullRecords/额外参数尾部，
    // 仅按接收角色与升级活动状态过滤/追加入口（851/485 等级活动入口、2603 登录奖励入口）。
    public byte[] VisibilityPacket(CharRow? character, bool bladeTownGuide, bool showLevelup)
    {
        var view = ReadVisibility();
        var snapshot = view.Settings;
        var list = view.Ids.ToList();
        if (character != null && !showLevelup)
            list = list.Where(id => id is not (851 or 485)).ToList();
        if (bladeTownGuide && character is { Job: 11, Level: >= 17 and <= 100 } && (CharStore.GetGrowType(character) & 15) == 5
            && snapshot.MasterEnabled && list.Contains((ushort)851) && list.Contains((ushort)368))
            list.Add(485);
        if (!GameServer.BladeLoginEligible(character)) list.Remove(2603);
        var ids = list.Distinct().OrderBy(id => id).ToArray();
        var bytes = new List<byte>();
        Wire.PutU16(bytes, (ushort)ids.Length);
        foreach (var id in ids)
        {
            if (OfficialFullRecords.TryGetValue(id, out var full)) { bytes.AddRange(full); continue; }
            Wire.PutU16(bytes, id); bytes.Add(1); Wire.PutU32(bytes, 0); Wire.PutU32(bytes, 0); Wire.PutU32(bytes, 0);
        }
        WriteActivity03Parameters(bytes, snapshot, ids);
        return bytes.ToArray();
    }
}
