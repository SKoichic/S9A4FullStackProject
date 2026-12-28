#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FreshRoot;

public sealed partial class GameServer
{
    // 达人契约（27）有效期内技能展示 +5 级，与 DisplaySkills 的契约抬升同源。
    private static bool SkillMasterForDisplay(GameSession s) =>
        !IsDuelChannel(s) &&
        (s.PremiumDeadlines?.GetValueOrDefault(PremiumContracts.SkillMasterType) ?? 0) > DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // 城镇/地下城刷技能（op19）：已开启技能树时发双页快照，否则发普通技能包。
    private byte[] SkillInfoFor(GameSession s, bool town, int? sp = null, int? tp = null)
    {
        if (s.Selected != null && !IsDuelChannel(s) && CharStore.IsSkillTreeExpanded(s.Selected))
            return Packets.SkillInfoTrees(CharStore.GetSkillTreeSnapshots(s.Selected, SkillMasterForDisplay(s)));
        int spValue = sp ?? AvailableSp(s, s.Selected?.Level ?? 1);
        int tpValue = tp ?? AvailableTp(s);
        return town ? Packets.SkillInfoTown(spValue, SkillList(s), tpValue) : Packets.SkillInfo(spValue, SkillList(s), tpValue);
    }
}
