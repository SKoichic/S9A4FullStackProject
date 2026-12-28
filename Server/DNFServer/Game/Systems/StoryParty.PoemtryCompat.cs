using System.Collections.Generic;

namespace FreshRoot;

// poemtry GameServer.StoryParty.cs 定义的组队故事副本会话态（GameSession.StoryParty 字段类型）。
// 本批为 GameSession 字段补齐类型；组队故事入口 RouteStoryEntryAsync 等尚未接线。
internal sealed class StoryPartyRun(uint party, int[] roster)
{
    internal readonly uint Party = party;
    internal readonly HashSet<int> Pending = new(roster);
    internal readonly HashSet<uint> GoldKeys = new();
    internal readonly Dictionary<(uint Map, ushort Actor), DungeonGroundDrop?> Coins = new();
    internal readonly Dictionary<uint, ushort> Winners = new();
    private int scene = 2000;
    internal ushort NextScene() => checked((ushort)scene++);
}
