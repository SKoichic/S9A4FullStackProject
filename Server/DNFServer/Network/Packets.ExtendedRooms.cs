#nullable enable annotations
using System;using System.Collections.Generic;using System.IO.Compression;using System.Linq;using System.Text.Json;
namespace FreshRoot;
public static partial class Packets {
 private sealed record ExtendedRoom(uint Id,byte X,byte Y,long[][] Monsters,int[] Enemies,Dictionary<int,int>? Phases=null,Dictionary<int,uint>? Teams=null,Dictionary<int,uint>? Indexes=null);
 private static readonly Lazy<Dictionary<uint,ExtendedRoom>> ExtendedQuestRooms=new(()=>{
  var asm=typeof(Packets).Assembly;
  var map=new Dictionary<uint,ExtendedRoom>();
  using(var gzRaw=asm.GetManifestResourceStream("FreshRoot.epic-quest-rooms.json.gz")){
   if(gzRaw!=null){using var gz=new GZipStream(gzRaw,CompressionMode.Decompress);foreach(var r in JsonSerializer.Deserialize<ExtendedRoom[]>(gz)!)map[r.Id]=r;}
  }
  using var input=asm.GetManifestResourceStream("FreshRoot.extended-quest-rooms.json")!;
  foreach(var r in JsonSerializer.Deserialize<ExtendedRoom[]>(input)!)map[r.Id]=r;
  LoadGuildDungeonRooms(map);
  LoadWatcherRooms(map);
  LoadRevelationRooms(map);
  LoadWeeklyRiftRooms(map);
  LoadTimeRiftRooms(map);
  LoadHopeRooms(map);
  LoadStormRooms(map);
  LoadKurunRooms(map);
  LoadOrdinaryHuntRooms(map);
  LoadGriefRooms(map);
  LoadCirculationRooms(map);
  LoadEkernRooms(map);
  LoadDazzlementRooms(map);
  LoadPalaceAndMineRooms(map);
  LoadSanctuaryRooms(map);
  LoadGatheringRooms(map);
  LoadEmpireArenaRooms(map);
  LoadDarkRooms(map);
  LoadAbaddonRooms(map);
  LoadNeoRooms(map);
  LoadWeddingRoom(map);
  LoadHeavenTrialRooms(map);
  // 疑惑之村(53)任务3352电梯房76384与普通入口16408共用电梯召唤器
  // 1112:PVF召唤行唤出独眼巨人56716(Lv49,special1/index0),其死亡
  // 才停稳电梯开出口。衍生房间表只剩布景哥布林(actor423,code1)且
  // 被算作必杀敌人,独眼巨人根本没下发,玩家卡在电梯出不去(110cn
  // 同款修复)。布景怪保留出生槽但移出Enemies不阻塞清房,独眼巨人
  // 以actor424追加为唯一敌人,team100与110cn下发一致。
  if(map.TryGetValue(76384,out var elevator))
   map[76384]=elevator with { Monsters=[..elevator.Monsters,new long[]{424,56716,49,0,1,0}],
    Enemies=[424],Teams=new Dictionary<int,uint>{{424,100}} };
  // 冥域时空「黑色魔物的痕迹」剧情副本(100000286)房间 976-987 的地图沿用世界领主旧图，
  // 109011571/72/76 是同行剧情NPC、63821 是展示假人、109009924 是事件毒鼠，混进 StartMap 会被计入清房数。
  var yuhunAllied=new HashSet<long>{109011571,109011572,109011576,63821,109009924};
  for(uint id=100000976;id<=100000987;id++)
   if(map.TryGetValue(id,out var yuhun)&&yuhun.Monsters!=null)
   {
    var kept=yuhun.Monsters.Where(m=>!yuhunAllied.Contains(m[1])).ToArray();
    var actors=kept.Select(m=>m[0]).ToHashSet();
    map[id]=yuhun with { Monsters=kept, Enemies=(yuhun.Enemies??[]).Where(a=>actors.Contains(a)).ToArray() };
   }
  return map;
 });
 private static void LoadExtendedQuestRooms(){foreach(var r in ExtendedQuestRooms.Value.Values)StartMapRooms[r.Id]=(r.X,r.Y,r.Monsters.Select(m=>((ushort)m[0],(uint)m[1],(byte)m[2],(byte)m[3],(byte)m[4],(byte)m[5])).ToArray());}
 public static uint WisdomRewardActor(uint map)=>ExtendedQuestRooms.Value.TryGetValue(map,out var r)&&r.Phases!=null?(uint)r.Phases.FirstOrDefault(p=>p.Value==8).Key:0u;
 public static ushort WisdomPhase(uint map,ushort actor)=>ExtendedQuestRooms.Value.TryGetValue(map,out var r)&&r.Phases!=null&&r.Phases.TryGetValue(actor,out int phase)?(ushort)phase:(ushort)0;
 public static uint NativeMonsterTeam(uint map,ushort actor)=>GoldenDreamCN.Team(map,actor) is {} golden ? golden : LostLandCN.Team(map,actor) is {} team?team:TutorialCatalog.Map(map) is {} tr?tr.Teams.GetValueOrDefault(actor):ExtendedQuestRooms.Value.TryGetValue(map,out var r)&&r.Teams!=null?r.Teams.GetValueOrDefault(actor):WisdomPhase(map,actor)!=0?100u:0u;
 public static bool IsWisdomBossMap(uint map)=>map is 100000222u or 100000491u or 100000492u or 100000493u;
 // 挑战 250 只认彩虹柱三阶段领主。N29 和 C39 都以本场柱色、房间和演员阶段判定。
 internal static uint WisdomMonsterCode(uint map,byte pillar,ushort phase,uint original)=>
     pillar==6 && phase==3 && original==109010632 && IsWisdomBossMap(map) ? 109010633u : original;
 public static bool IsExtendedQuestMap(uint map)=>ExtendedQuestRooms.Value.ContainsKey(map);
 private static uint? PlacementIndex(uint map, ushort actor) {
  if (TutorialCatalog.Map(map) is {} tutorial && tutorial.Indexes.TryGetValue(actor,out uint tutorialIndex)) return tutorialIndex;
  return ExtendedQuestRooms.Value.TryGetValue(map, out var room) && room.Indexes != null
      && room.Indexes.TryGetValue(actor, out uint index) ? index : null;
 }
 public static int ClearedEnemyCount(uint map,HashSet<uint> killed)=>TutorialCatalog.Map(map) is {} tr?tr.Enemies.Count(a=>killed.Contains((uint)a)):ExtendedQuestRooms.Value.TryGetValue(map,out var room)?room.Enemies.Count(a=>killed.Contains((uint)a)):killed.Count;
 public static bool IsExtendedFriend(uint map,uint actor)
 {
  if (GoldenDreamCN.Friend(map,actor)) return true;
  if (LostLandCN.Team(map,actor) is {} team) return team==0;
  if (TutorialCatalog.Map(map) is {} tr)
   return !tr.Enemies.Contains((int)actor);
  // N29 对房间每个角色调用。多数是敌人，先在连续的编号数组中排除，避免重复遍历摆放表。
  // 不推断未知编号是友军，也不跨房间留存动态阵营或摆放信息。
  if (!ExtendedQuestRooms.Value.TryGetValue(map,out var room) ||
      room.Enemies.AsSpan().Contains((int)actor)) return false;
  foreach (var placement in room.Monsters)
   if (placement[0]==actor) return true;
  return false;
 }
}
