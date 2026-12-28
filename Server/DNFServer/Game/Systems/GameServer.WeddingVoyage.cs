#nullable enable
using System;

namespace FreshRoot;

public sealed partial class GameServer
{
    // This receipt is installed only after the three invitations commit.
    // The unrelated quest 20737 still checks WeddingMap before counting a win.
    private bool InWeddingVoyage(GameSession s) =>
        s.DungeonId==WeddingCN.Dungeon && s.MapId==WeddingCN.Room && s.DungeonDifficulty==2 &&
        s.SpecialRunKind==0 && s.PartyId==0 && (s.Phase is "DungeonSelect" or "Dungeon") &&
        s.DungeonEnteredAt!=default && s.WeddingEntry is {} entry &&
        entry.Dungeon==s.DungeonId && entry.Entry==s.DungeonEnteredAt.UtcTicks &&
        CurrentPlayer(s) && s.Selected?.Id==entry.Owner;

    // A boss check can arrive before the last C39. Do not grant a kill here.
    private bool WeddingVoyageBossCheck(GameSession s,byte[] body) =>
        InWeddingVoyage(s) && s.Phase=="Dungeon" && !s.PlayerDead &&
        body.Length>=4 && BitConverter.ToUInt16(body,2)==404 &&
        s.KilledByMap.TryGetValue(WeddingCN.Room,out var kills) &&
        kills.Contains(402) && kills.Contains(403);

    private bool WeddingVoyageWon(GameSession s) =>
        InWeddingVoyage(s) && s.Phase=="Dungeon" && !s.PlayerDead && s.SettlementStarted &&
        s.KilledByMap.TryGetValue(WeddingCN.Room,out var kills) &&
        kills.Contains(402) && kills.Contains(403) && kills.Contains(404);
}
