using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FreshRoot;

// FIX-0001. Use the client's altar actor list, not the empty ordinary-room
// placement list. A C255 can contain several kills for the current list.
internal sealed partial class BloodAltar
{
    private sealed record WaveEntry(byte Index,uint Code,byte Kind,byte Copies,ushort X,ushort Y,ushort Z,
        int Gap,byte Group,int Delay,byte Choice);
    internal readonly record struct Enemy(byte Index,ushort Actor,uint Code,byte Kind,byte Level,
        ushort Time,ushort X,ushort Y,ushort Z);

    internal readonly uint Dungeon;
    private readonly int owner;
    private readonly uint[] maps;
    internal readonly Dictionary<ushort,Enemy> Active = new();
    private WaveEntry[][] rows;
    private ushort nextActor=400;
    internal bool Ultimate => Dungeon==11007;
    internal int CoinLimit => Ultimate ? 7 : 5;
    internal int CoinsUsed;
    // 通关奖励：击杀权重（种类 0 记 1、种类 1 记 2），结算时按 etc/bloodclearreward.etc 规则抽一次。
    internal uint KillWeight;
    internal uint PrizeGold;
    internal (uint Item,uint Count)[] Prizes=[];
    internal bool PrizePaid;
    internal int Room { get; private set; }
    internal int Round { get; private set; }
    internal int MaxRounds => Ultimate ? 7 : 15;
    internal uint Map => maps[Room];
    internal bool Loaded { get; set; }
    internal bool Waiting => !Won && !RoomDone && Loaded && Active.Count==0;
    internal bool RoomDone { get; private set; }
    internal bool Won => Round==MaxRounds;
    internal bool NeedChoice => Ultimate && Round is >=1 and <=5;
    // 0/210 末尾 u16 是开门开关：客户端清空怪物后，只有最近一次收到 0 才开门。
    // 每个房间只有最后一波发 0（无尽每房 5 轮、极限 7 轮），其余波次必须非 0。
    internal static bool LastWaveOfRoom(uint dungeon,int round) =>
        round==(dungeon==11007 ? 7 : 15)-1 || dungeon!=11007 && round%5==4;
    internal bool LastWave => LastWaveOfRoom(Dungeon,Round);
    internal byte Choice;
    internal bool Prepared;
    internal bool Spawned;
    internal int WaveGen;
    // 结算阶段：0=已送208排名等209，1=209奖励已送。C72回城可提前推进。
    internal int ResultStage;

    internal BloodAltar(int character,uint dungeon)
    {
        owner=character;
        Dungeon=dungeon;
        maps=Ultimate ? [17030u] :
            [(uint)Random.Shared.Next(16348,16351),(uint)Random.Shared.Next(16351,16354),16354u];
        rows=Table(Map);
    }

    internal static bool CanEnter(GameSession s,uint dungeon) => s.Town==38 && s.Area==5 &&
        s.Phase=="Town" && s.SpecialRunKind==0 && s.SpecialRunPartyId==0 && s.Altar==null &&
        s.Selected!=null && s.Selected.Level>=(dungeon==11006 ? 60 : 65);
    internal EpicQuests.Entry Entry() => new(Dungeon,Ultimate ? 65 : 60,0,0,[],
        [new(0,Dungeon,maps[0],maps[^1],0,
            maps.Select((id,i)=>new SirocoQuestChain.Room(id,(byte)i,0,false)).ToArray(),0)]);

    internal bool InRoom(GameSession s) => s.Altar==this && s.Selected?.Id==owner &&
        s.Account==s.Selected.AccountId && s.DungeonId==Dungeon && s.MapId==Map &&
        s.Phase=="Dungeon" && Loaded;
    internal bool Current(GameSession s) => InRoom(s) && !s.SettlementStarted && !s.PlayerDead;

    // 入场改正常StartMap(N29)序列：原N211自制头在100客户端进图即闪退
    // （无尽/极限祭坛皆然，C37都没发出）。波次仍走215/214/210。
    internal byte[] StartMap()
    {
        byte[] packet=Packets.StartMap(Map,(uint)Random.Shared.Next(),null,0,[]);
        packet[0]=(byte)Room;
        packet[1]=0;
        return packet;
    }

    internal byte[] Interval()
    {
        var packet=new List<byte>{(byte)(Round+1)};
        Wire.PutU32(packet,NeedChoice ? 5000u : 3000u);
        return packet.ToArray();
    }

    internal byte[] StartRound()
    {
        if (!Waiting || !Prepared || NeedChoice && Choice==0) return null;
        // Clear the free-slot chain as well as the live entries. Otherwise a new round
        // can enumerate in reverse death order rather than the script's phase order.
        Active.Clear();
        var selected=rows[Ultimate ? Round : Round%5].Where(e=>e.Choice==0 || e.Choice==Choice);
        var groupTimes=new Dictionary<byte,int>();
        int start=0;
        foreach (var e in selected)
        {
            if (!groupTimes.TryGetValue(e.Group,out int time))
            {
                time=start+e.Delay;
                groupTimes[e.Group]=time;
                start=time;
            }
            for (int i=0;i<e.Copies;i++)
            {
                ushort actor=checked(++nextActor);
                var unit=new Enemy(e.Index,actor,e.Code,e.Kind,(byte)(Ultimate ? 70 : 60),
                    checked((ushort)(time+e.Gap*i)),e.X,e.Y,e.Z);
                Active.Add(actor,unit);
            }
        }
        if (Active.Count==0) throw new InvalidDataException("Missing altar phase.");
        var packet=new List<byte>();
        Wire.PutU16(packet,checked((ushort)Active.Count));
        foreach (var enemy in Active.Values)
        {
            packet.Add(enemy.Index);
            Wire.PutU16(packet,enemy.Actor);
            Wire.PutU32(packet,enemy.Code);
            packet.Add(enemy.Kind);
            packet.Add(enemy.Level);
            Wire.PutU16(packet,enemy.Time);
            Wire.PutU16(packet,enemy.X);
            Wire.PutU16(packet,enemy.Y);
            Wire.PutU16(packet,enemy.Z);
        }
        Wire.PutU16(packet,(ushort)(LastWave ? 0 : 1));
        return packet.ToArray();
    }

    internal Enemy[] Deaths(byte[] body)
    {
        if (body.Length<3 || body.Length!=1+2*body[0] || body[0]>Active.Count) return [];
        var seen=new HashSet<ushort>();
        var batch=new Enemy[body[0]];
        for (int i=0;i<batch.Length;i++)
        {
            ushort actor=BitConverter.ToUInt16(body,1+2*i);
            if (!seen.Add(actor) || !Active.TryGetValue(actor,out batch[i])) return [];
        }
        return batch;
    }

    internal void Advance()
    {
        if (Active.Count!=0 || Won || RoomDone || !Prepared) return;
        Prepared=false;
        Spawned=false;
        WaveGen++;
        Choice=0;
        Round++;
        RoomDone=Won || !Ultimate && Round%5==0;
    }

    internal bool NextRoom(byte[] body)
    {
        if (body.Length<2 || Won || !RoomDone || body[0]!=Room+1 || body[1]!=0) return false;
        Room++;
        rows=Table(Map);
        Loaded=RoomDone=false;
        Spawned=false;
        WaveGen++;
        return true;
    }

    // 祭坛原生结算不是普通翻牌（34/35 客户端不开）：208 排名六个 u32
    // [本次耗时,完成回合,最佳耗时,最佳回合,最大回合,经验]，209 奖励
    // [完成回合 u8,最大回合 u8,自己那组条数 u8,(物品/数量 u32 对)*条数,其余三个队员条数 u8=0]。
    // dof 亡者峡谷修复：排名页播完客户端自己打开奖励窗口；自己那组一件奖励都没有时，
    // 窗口停在黑幕和蓝色魔法阵上不会关闭，所以 209 必须带 1–10 件。物品号 0 表示金币。
    internal static byte[] Ranking208(uint elapsedMs,int rounds,int maxRounds)
    {
        var packet=new List<byte>();
        foreach (uint field in new[]{elapsedMs,(uint)rounds,elapsedMs,(uint)rounds,(uint)maxRounds,0u})
            Wire.PutU32(packet,field);
        return packet.ToArray();
    }

    internal static byte[] Reward209(int rounds,int maxRounds,(uint Item,uint Count)[] own)
    {
        // 保底一件金币，避免空列表让客户端卡在黑幕。
        if (own.Length==0) own=[(0u,1u)];
        if (own.Length>10) own=own[..10];
        var packet=new List<byte>{(byte)rounds,(byte)maxRounds,(byte)own.Length};
        foreach (var (item,count) in own)
        {
            Wire.PutU32(packet,item);
            Wire.PutU32(packet,count);
        }
        packet.AddRange([0,0,0]);
        return packet.ToArray();
    }

    internal sealed record PrizePlan(uint Gold,(uint Item,uint Count)[] Cards);

    // etc/bloodclearreward.etc（dof 亡者峡谷修复的读法）：打满抽 10 张，每完成一轮中奖率提高一档、
    // 十轮封顶；无尽每张 50% 金币、47% 物品、3% 空，极限只有 7 轮所以按七成算。
    // 空牌不下发，全空时补一份金币。金币是同级普通翻牌的 7 倍。
    // 本服普通翻牌金币为 等级*170..等级*230；物品沿用普通翻牌的同级装备池。
    internal static PrizePlan DrawPrizes(int level,int round,int rounds,uint weightedKills,Random rng)
    {
        int count=Math.Clamp(round*10/Math.Max(1,rounds),1,10),progress=Math.Clamp(round,0,10);
        int basis=Math.Max(1,level);
        uint Gold()
        {
            uint ordinary=(uint)rng.Next(basis*170,basis*230+1);
            return (uint)Math.Clamp((ulong)ordinary*7,1UL,100_000_000UL);
        }
        var cards=new List<(uint Item,uint Count)>();
        ulong gold=0;
        for (int n=0;n<count;n++)
        {
            int roll=rng.Next(10000);
            if (roll<500*progress)
            {
                uint g=Gold();
                gold+=g;
                cards.Add((0u,g));
            }
            else if (roll<970*progress)
            {
                uint item;
                try { item=DungeonRewards.Card(basis); }
                catch (InvalidDataException) { item=0; }
                if (item!=0) cards.Add((item,1u));
            }
        }
        if (cards.Count==0)
        {
            uint g=Gold();
            gold+=g;
            cards.Add((0u,g));
        }
        _=weightedKills;
        return new((uint)Math.Min(gold,100_000_000UL),cards.Take(10).ToArray());
    }
}

public sealed partial class GameServer
{
    private async Task LoadAltarAsync(Stream stream, GameSession s)
    {
        if (s.Altar is not {} run || !CurrentPlayer(s) || s.Phase is not ("DungeonSelect" or "Dungeon") ||
            s.DungeonId!=run.Dungeon || s.MapId!=run.Map || s.SettlementStarted) return;
        bool first=!run.Loaded;
        run.Loaded=true;
        s.Phase="Dungeon";
        await SendFinishLoadingAsync(stream,s,"altar");
        if (first)
        {
            await SendAsync(stream,s,0,215,run.Interval(),"altar-interval215");
            ScheduleAltarWave(stream,s,run);
        }
    }

    // 死亡确认 N38 必送（无掉落也送）：不送客户端不移除尸体（白影）
    // 且会每秒重送 C39。重复/未知 actor 只回空 N38，不重复结算。
    private async Task<bool> SlayAltarEnemyAsync(Stream stream,GameSession s,BloodAltar run,ushort actor)
    {
        if (!run.Active.TryGetValue(actor,out var enemy))
        {
            await SendAsync(stream,s,0,38,Packets.GroundDeath(actor,0,[]),"altar-death-replay38");
            return true;
        }
        if (!await CreditAltarEnemyAsync(stream,s,enemy.Code))
        {
            await ActivityFeedbackAsync(stream,s,"本次任务材料未保存，请检查任务栏空间。");
            return false;
        }
        run.Active.Remove(actor);
        run.KillWeight+=enemy.Kind==1 ? 2u : 1u;
        s.Kills++;
        var drops=AddModDrops(s,TrialLoot(s,enemy.Code));
        await SendAsync(stream,s,0,38,Packets.GroundDeath(actor,0,drops),"altar-death38");
        return true;
    }

    private async Task AdvanceAltarAsync(Stream stream,GameSession s,BloodAltar run)
    {
        if (run.Active.Count!=0 || !run.Prepared || run.Won) return;
        run.Advance();
        if (run.Won)
        {
            // 只开结算许可等客户端 C46：此前立刻 Finish+261，C46 到时
            // 已 Published 被挡，208/209 从未送出，刷完不进结算画面。
            s.SettlementStarted=true;
            s.Op31Sent=true;
            await SendAsync(stream,s,0,31,new byte[1],"altar-boss31");
        }
        else if (run.RoomDone)
        {
            // 原版没有「本房间五轮试炼已完成」弹窗（dof 亡者峡谷修复），门由 210 末尾的开门开关打开。
        }
        else
        {
            await SendAsync(stream,s,0,215,run.Interval(),"altar-next215");
            ScheduleAltarWave(stream,s,run);
        }
    }

    // 客户端 C258 只在首波发（实测 Round2 起不再发），后续波次靠
    // 服务器计时刷（95JP 同模型）：215 间隔到期直接 214+210，
    // C258/C317 提前触发与计时共用 Spawned 守卫不重刷。
    private void ScheduleAltarWave(Stream stream,GameSession s,BloodAltar run)
    {
        int gen=run.WaveGen, round=run.Round;
        int delay=run.NeedChoice ? 5000 : 3000;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay);
                if (s.Altar!=run || run.WaveGen!=gen || run.Round!=round) return;
                await SpawnAltarWaveAsync(stream,s,run);
            }
            catch (Exception ex) { _log.Write($"DIAG altar-wave-timer failed: {ex.Message}"); }
        });
    }

    private async Task SpawnAltarWaveAsync(Stream stream,GameSession s,BloodAltar run)
    {
        if (!run.Current(s) || run.Won || run.RoomDone || run.Spawned || run.Active.Count!=0) return;
        if (run.NeedChoice && run.Choice==0) run.Choice=1;
        run.Prepared=true;
        if (run.StartRound() is not {} spawn) return;
        run.Spawned=true;
        var time=new List<byte>{1,(byte)(run.Round+1)};
        Wire.PutU32(time,0);
        Wire.PutU32(time,0);
        await SendAsync(stream,s,0,214,time.ToArray(),"altar-round214");
        await SendAsync(stream,s,0,210,spawn,"altar-enemies210");
    }

    private async Task HandleAltarAsync(Stream stream,GameSession s,ushort op,byte[] body)
    {
        if (!CurrentPlayer(s) || s.Altar is not {} run) return;
        // C39 死亡报告：即使已通关/玩家死亡也要回 N38，否则白影+重送洪水。
        if (op==39)
        {
            if (body.Length<4) return;
            uint actor=BitConverter.ToUInt32(body,0);
            if (actor>ushort.MaxValue) return;
            if (!run.Current(s) || run.Won)
            {
                await SendAsync(stream,s,0,38,Packets.GroundDeath((ushort)actor,0,[]),"altar-death-replay38");
                return;
            }
            if (await SlayAltarEnemyAsync(stream,s,run,(ushort)actor))
                await AdvanceAltarAsync(stream,s,run);
            return;
        }
        if (!run.Current(s) || run.Won) return;
        if (op==255)
        {
            var slain=run.Deaths(body);
            if (slain.Length==0) return;
            foreach (var enemy in slain)
            {
                if (!run.Current(s)) return;
                if (!await SlayAltarEnemyAsync(stream,s,run,enemy.Actor)) return;
            }
            await AdvanceAltarAsync(stream,s,run);
            return;
        }
        if (op==317)
        {
            if (!run.Waiting || !run.NeedChoice || run.Choice!=0 || body.Length!=1 || body[0] is not (1 or 2))
            {
                await SendAsync(stream,s,1,317,Packets.Fail(20),"altar-choice-denied317");
                return;
            }
            run.Choice=body[0];
            await SendAsync(stream,s,1,317,new byte[]{1,run.Choice},"altar-choice317");
        }
        else if (op==258 && run.Waiting && body.Length==0 && !run.Spawned)
        {
            await SpawnAltarWaveAsync(stream,s,run);
            return;
        }
        else return;

        await SpawnAltarWaveAsync(stream,s,run);
    }

    private async Task<bool> CreditAltarEnemyAsync(Stream stream,GameSession s,uint code)
    {
        // Use the real monster from the outstanding N210 row. Never take a
        // monster template or a quest id from the client's list of death ids.
        var before=s.Selected;
        var drops=_store.GrantQuestCollections(before,s.DungeonId,s.DungeonDifficulty,code);
        if (drops.Row==null) return false;
        if (drops.Updates.Count!=0)
        {
            ApplyTicketRow(s,drops.Row);
            await SendQuestInventoryChangesAsync(stream,s,before,drops.Row);
        }
        var hunt=_store.RecordEpicHuntKill(s.Selected,s.DungeonId,code,s.DungeonDifficulty,1,
            code is 61165 or 62134,0);
        if (hunt.Changed)
        {
            if (hunt.Row==null) return false;
            ApplyTicketRow(s,hunt.Row);
        }
        if (drops.Updates.Count!=0 || hunt.Changed)
            await SendAsync(stream,s,0,561,Packets.ActiveQuestList(
                QuestCatalog.EffectiveAccepted(s.Selected,s.AcceptedQuests),s.Selected),"altar-progress561");
        return true;
    }

    private async Task MoveAltarAsync(Stream stream, GameSession s,byte[] body)
    {
        if (!CurrentPlayer(s) || s.Altar is not {} run || !run.Current(s) || !run.NextRoom(body))
        {
            await SendAsync(stream,s,1,45,Packets.Fail(20),"altar-move-denied45");
            return;
        }
        s.MapId=run.Map;
        s.Room=run.Room;
        s.Phase="DungeonSelect";
        s.RoomKills.Clear();
        await SendAsync(stream,s,1,45,Packets.Ack(),"altar-move45");
        await SendAsync(stream,s,0,29,run.StartMap(),"altar-next29");
    }

    private async Task FinishAltarAsync(Stream stream,GameSession s,byte[] body)
    {
        if (!CurrentPlayer(s) || s.Altar is not { Won:true } run ||
            !run.InRoom(s) || s.SettlementPublished) return;
        var saved=_store.RecordSettlementProgress(s);
        if (saved==null) return;
        ApplyTicketRow(s,saved);
        await PayAltarPrizesAsync(stream,s,run);
        s.SettlementStarted=s.SettlementPublished=s.FreeCardClaimed=true;
        s.CardRound=null;
        s.AutoCardDue=default;
        _store.RecordAdventureDungeon(s);
        await RecordEventClearAsync(stream,s,body);
        uint elapsed=s.DungeonEnteredAt==default ? 0u :
            (uint)Math.Clamp((DateTimeOffset.UtcNow-s.DungeonEnteredAt).TotalMilliseconds,0,uint.MaxValue);
        await SendAsync(stream,s,0,208,BloodAltar.Ranking208(elapsed,run.Round,run.MaxRounds),"altar-ranking208");
        await SendAsync(stream,s,0,561,Packets.ActiveQuestList(
            QuestCatalog.EffectiveAccepted(s.Selected,s.AcceptedQuests),s.Selected),"altar-clear561");
        // 209 奖励页在排名页后约 8 秒（原生节奏）；C72 回城可提前推进。
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(8000);
                if (s.Altar!=run || s.Phase!="Dungeon") return;
                await PublishAltarRewardAsync(stream,s,run);
            }
            catch (Exception ex) { _log.Write($"DIAG altar-result-timer failed: {ex.Message}"); }
        });
    }

    internal async Task PublishAltarRewardAsync(Stream stream,GameSession s,BloodAltar run)
    {
        if (s.Altar!=run || !run.Won || run.ResultStage!=0 || !s.SettlementPublished) return;
        run.ResultStage=1;
        await SendAsync(stream,s,0,209,BloodAltar.Reward209(run.Round,run.MaxRounds,run.Prizes),"altar-reward209");
        // 不送261：261紧跟209把客户端切进EPLP暗屏，奖励页不跑、不出
        // 回城菜单（11:30日志实证，208/209/261全送仍无C72）。
        // 同95JP三段：209后约8秒送经验刷新收尾，客户端原生出菜单送C72。
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(8000);
                if (s.Altar!=run || s.Phase!="Dungeon" || run.ResultStage!=1) return;
                run.ResultStage=2;
                await SendAsync(stream,s,0,37,Packets.ExpBody((byte)s.Selected.Level,
                    CharStore.GetExp(s.Selected),(ushort)AvailableSp(s,s.Selected.Level),
                    DuelWinPointGain(s,s.Selected)),"altar-exp37");
                // 100客户端专用页后不出回城菜单（11:41实证无C72）：
                // 经验收尾后6秒服务器主动回城，不再等玩家ESC。
                s.SettlementAutoReturnRun=run;
                s.SettlementAutoReturnDue=DateTimeOffset.UtcNow.AddSeconds(6);
            }
            catch (Exception ex) { _log.Write($"DIAG altar-result-stage2 failed: {ex.Message}"); }
        });
    }
}

public sealed partial class CharStore
{
    internal static bool AltarBagReady(CharRow row,uint dungeon)
    {
        var bag=GetInventory(row);
        var state=row.StateJson;
        foreach (uint q in GetAcceptedQuests(row))
        {
            if (!(dungeon==11006 ? q is >=5651 and <=5654 : q==7342)) continue;
            var goal=QuestCollectionDrops.Get(q);
            if (goal==null) return false;
            foreach (var (item,count) in QuestCollectionDrops.Required(goal))
            {
                long missing=count-QuestCollectionDrops.Held(row,item);
                if (missing<=0) continue;
                if (item==4365 && q==5654 || bag.Any(i=>i.ItemId==item && LockedInBag(row,i.Slot)) ||
                    !AddQuestItems(row,bag,[(item,missing)],ref state)) return false;
            }
        }
        return true;
    }
}

public sealed partial class GameServer
{
    // 奖励先入帐再显示。背包放不下时物品整份寄到本角色邮箱，金币照常入帐。
    private async Task PayAltarPrizesAsync(Stream stream,GameSession s,BloodAltar run)
    {
        if (run.PrizePaid || s.Selected is not {} row) return;
        run.PrizePaid=true;
        int level=run.Ultimate ? 70 : 60;
        var plan=BloodAltar.DrawPrizes(level,run.Round,run.MaxRounds,run.KillWeight,Random.Shared);
        run.PrizeGold=plan.Gold;
        run.Prizes=plan.Cards;
        var items=plan.Cards.Where(c=>c.Item!=0).GroupBy(c=>c.Item)
            .Select(g=>((long)g.Key,(long)g.Sum(c=>c.Count))).ToList();
        var before=row;
        var paid=_store.GrantAltarPrizes(row,plan.Gold,items,out bool bagFull);
        var mailed=new List<(long,long)>();
        if (paid==null && bagFull && items.Count>0)
        {
            paid=_store.GrantAltarPrizes(row,plan.Gold,[],out _);
            if (paid!=null) mailed=items;
        }
        if (paid==null)
        {
            _log.Write($"DIAG altar-prize-save-failed id={row.Id} dungeon={run.Dungeon}");
            return;
        }
        ApplyTicketRow(s,paid);
        if (plan.Gold>0)
            await SendAsync(stream,s,0,14,Packets.GoldWallet14((uint)Math.Max(0,CharStore.GetGold(paid))),"altar-prize-gold14");
        if (mailed.Count==0)
            await SendQuestInventoryChangesAsync(stream,s,before,paid);
        else
        {
            var state=await EnsureAuctionStateAsync();
            AppendAuctionMail(state,paid.Id,paid.AccountId,"亡者峡谷",run.Ultimate ? "极限的祭坛" : "无尽的祭坛",
                "领取时背包空间不足，奖励已随信寄出。",0,0,mailed);
            await AlarmMailboxAsync(paid.Id);
            await ActivityFeedbackAsync(stream,s,"背包空间不足，祭坛奖励已寄往邮箱。");
        }
        _log.Write($"DIAG altar-prize id={paid.Id} dungeon={run.Dungeon} rounds={run.Round}/{run.MaxRounds} gold={plan.Gold} cards={plan.Cards.Length} mailed={mailed.Count}");
    }
}

public sealed partial class CharStore
{
    internal CharRow? GrantAltarPrizes(CharRow expected,uint gold,List<(long,long)> items,out bool bagFull)
    {
        bagFull=false;
        if (PostgresUp) return null;
        lock (_gate)
        {
            if (!_file.Characters.Any(c=>c.Id==expected.Id && c.AccountId==expected.AccountId &&
                c.StateJson==expected.StateJson)) return null;
            long total=(long)GetGold(expected)+gold;
            if (total>int.MaxValue) total=int.MaxValue;
            string state=WithGold(expected.StateJson,(int)total);
            if (items.Count>0)
            {
                var inventory=GetInventory(expected);
                if (!AddQuestItems(expected,inventory,items,ref state))
                {
                    bagFull=true;
                    return null;
                }
                if (WriteReceivedItems(expected,state,inventory) is not {} updated) return null;
                state=updated;
            }
            return CommitCharacterState(expected,state);
        }
    }
}
