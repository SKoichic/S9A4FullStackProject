#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    // 角色身份用于定向投递。城镇修改还要核对本次选角，C7 后即使复用连接也不能沿用旧确认。
    private readonly Guid _gmInstance = Guid.NewGuid();
    private sealed class GmVisit { internal readonly string Id = Guid.NewGuid().ToString("N"); }
    private readonly ConditionalWeakTable<GameSession,GmVisit> _gmVisits = new();

    private void ForgetGmSession(GameSession s) => _gmVisits.Remove(s);
    internal string GmRoleToken(CharRow row,long? created=null) =>
        CharStore.GmToken(new { instance=_gmInstance,row.Id,row.AccountId,row.Name,row.Job,created=created??CharStore.GetCreated(row) });

    private (bool Online,bool InTown,string Visit) GmPresence(int id)
    {
        if (!_online.TryGetValue(id,out var s)) return (false,false,"");
        var visit = _gmVisits.GetValue(s,static _ => new GmVisit()).Id;
        return (true,GmTownReady(id),visit);
    }

    // 只有管理页面要签发选角凭据，退出时的在线查询仍用原有轻量入口。
    internal async Task<object> GmTargetsAsync()
    {
        if (!await _testCommandGate.WaitAsync(3000))
            throw new InvalidDataException("角色正在处理操作，请稍后刷新。");
        (CharRow Row,(bool Online,bool InTown,string Visit) State)[] rows;
        try
        {
            rows=_store.ListAllCharacters().Select(c=>(c,GmPresence(c.Id))).ToArray();
        }
        finally { _testCommandGate.Release(); }
        return rows.Select(entry=>
        {
            var c=entry.Row;
            long created=CharStore.GetCreated(c);
            return new { characterId=c.Id,accountId=c.AccountId,name=c.Name,level=c.Level,job=c.Job,
                growType=CharStore.GetGrowType(c),created,online=entry.State.Online,inTown=entry.State.InTown,
                roleToken=GmRoleToken(c,created),visit=entry.State.Visit };
        }).ToArray();
    }

    internal string CheckGmTarget(CharRow row,JsonElement payload)
    {
        var token=GmRoleToken(row);
        if (payload.GetProperty("expectedRole").GetString()!=token)
            throw new InvalidDataException("角色身份或本机服务已变化，请刷新后重新确认。");
        if (payload.TryGetProperty("expectedVisit",out var visit))
        {
            // 查询不能登记新凭据，避免在 C7 退角过程中把离开的连接重新登记。
            string? current=_online.TryGetValue(row.Id,out var session)
                ? (_gmVisits.TryGetValue(session,out var value)?value.Id:null) : "";
            if (current==null || visit.GetString()!=current)
                throw new InvalidDataException("角色已重新登录、切换或离线，请刷新后重新确认。");
        }
        return token;
    }

    // 必须从 EditGmCharacterAsync 进入，批量也逐人核对在线状态及本次选角。
    internal CharStore.GmGrantResult GiveGmItems(CharRow row,IReadOnlyList<CharStore.PanelGift> items,
        int gold,string requestId,bool batch=false)
    {
        if(!_testCommandContext.Value)throw new InvalidOperationException("未锁定角色操作。");
        RequireGmEdit(row.Id);
        if(items.Any(i=>AdventureRules.AccountGift(i.Id)) &&
            _online.Values.Any(s=>s.Account==row.AccountId && (s.Selected==null || !GmTownReady(s.Selected.Id))))
            throw new InvalidDataException("同账号角色仍在副本或切换场景，请回城后再发账号材料。");
        return _store.GrantGm(row,items,gold,requestId,batch);
    }

    private async Task SyncGmGrantAsync(GameSession s,CharRow before)
    {
        if (s.Stream is not { } stream || s.Selected is not { } row) return;
        if(!GmTownReady(row.Id)||s.Selected?.Id!=row.Id||s.Account!=row.AccountId||
           _store.FindCharacter(row.Id) is not {} saved||saved.AccountId!=row.AccountId)
            throw new InvalidOperationException("入包后角色状态已变化。");
        ApplyTicketRow(s,saved);
        if(CharStore.GetGold(saved)!=CharStore.GetGold(before))
            await SendAsync(stream,s,0,14,Packets.GoldWallet14((uint)Math.Max(0,CharStore.GetGold(saved))),"gm-gold14");
        await SendAsync(stream,s,0,13,Packets.ItemMain13Town((uint)Math.Max(0,CharStore.GetGold(saved)),
            CharStore.GetInventory(saved),(ushort)CharStore.GetExpansionExtraSlots(saved),
            CharStore.GetUnsealed(saved),CharStore.GetDurability(saved)),"gm-direct-bag13");
        await SendGmItemChangesAsync(stream,s,before,saved);
        await SendAsync(stream,s,0,13,TalismanInventory(saved),"gm-direct-stones46");
        if(!CharStore.GetMedals(before).SequenceEqual(CharStore.GetMedals(saved)))
            await SendAsync(stream,s,0,13,MedalInventory(saved),"gm-direct-medals13");
        if(!CharStore.GetWornAvatars(before).SequenceEqual(CharStore.GetWornAvatars(saved)) ||
           !CharStore.GetAvatarInventory(before).SequenceEqual(CharStore.GetAvatarInventory(saved)))
            await SendAvatarInventoryAsync(stream,s);
        if(!PetInventory.Read(before).SequenceEqual(PetInventory.Read(saved)))
            await SendPetsAsync(stream,s);
        await SendJadesAsync(stream,s);
        await SendCompassesAsync(stream,s);
        await SyncSwitchChangesAsync(stream,s,before);
    }

    // 与角色请求、选角、结算定时器使用同一把锁。界面的状态仅作提示。
    // 不要求玩家连线是 loopback：云端玩家远端连入，GM 通道本身已是
    // loopback+token 鉴权（gm-http）或本机命名管道，编辑权限由通道把关。
    internal bool GmTownReady(int id) =>
        _online.TryGetValue(id,out var s) && !s.Closing && s.IsLoopback && s.Stream != null && CurrentPlayer(s) &&

        s.Selected?.Id == id && s.Phase == "Town" && s.PendingRoom == null && s.SpecialRunKind == 0 &&
        s.AccelerationRun == null && s.GrowthRun == null && s.ForestRun == null && s.MiangRun == null &&
        s.Sirocco == null && s.Ozma == null;

    internal void RequireGmEdit(int id)
    {
        if (IsOnline(id) && (!_testCommandContext.Value || !GmTownReady(id)))
            throw new InvalidDataException("角色在副本、攻坚或切换场景中，请结束后回城再修改。");
    }

    internal async Task<object?> EditGmCharacterAsync(int id,string op,JsonElement payload,Func<Task<object?>> edit)
    {
        if (!await _testCommandGate.WaitAsync(3000)) throw new InvalidDataException("角色正在处理操作，请稍后刷新。");
        _testCommandContext.Value = true;
        try
        {
            var panel = op == "gm-panel-edit" ? payload.Required("panel") : "";
            if (panel == "rates")
            {
                // 即使没有角色，也须在同一把锁内检查全部在线会话，避免副本途中改变已确认的规则。
                if (_online.Keys.Any(k => !GmTownReady(k)))
                    throw new InvalidDataException("副本结束后才能修改掉落与疲劳设置。");
                return await edit();
            }
            RequireGmEdit(id);
            if (payload.TryGetProperty("expectedRole",out _))
                CheckGmTarget(_store.FindCharacter(id)??throw new InvalidDataException("角色已不存在，请刷新。"),payload);
            _online.TryGetValue(id,out var session);
            var before = session?.Selected;
            var result = await edit();
            if (session == null) return result;
            // 持久化已成功。其后的角色回读、会话替换、城镇通知失败都不能重放这次写入。
            try
            {
                if (before == null || !GmTownReady(id) || before.Id != id || session.Selected?.Id != id)
                    throw new InvalidOperationException("角色状态已变化。");
                var row = _store.FindCharacter(id);
                if (row == null || row.AccountId != session.Account)
                    throw new InvalidOperationException("角色已切换。");
                ApplyTicketRow(session,row);
                bool direct=op=="mail" || panel=="send" ||
                    (panel is "closet" or "jade")&&payload.GetProperty("edit").GetProperty("direct").GetBoolean();
                await SyncGmEditAsync(session,before,op,panel,direct);
            }
            catch (Exception error)
            {
                _log.Write($"GM saved but refresh failed char={id} op={op} panel={panel} {error.GetType().Name}");
                return new {refreshInterrupted=true,message="已保存，客户端刷新中断。请勿重复提交，请重新进入角色核对。"};
            }
            return result;
        }
        finally { _testCommandContext.Value = false; _testCommandGate.Release(); }
    }

    // GM 可能只更换黑鸦遴选，或只改穿戴中的打造。分别比较装备行及其两份属性表，
    // 由 SendAsync 的正常 ProjectCraftPacket 投影最终 N14 属性；不重复补发同一格。
    private async Task SendGmItemChangesAsync(Stream stream,GameSession s,CharRow before,CharRow row)
    {
        var oldCraft=CharStore.GetCraftState(before);
        var newCraft=CharStore.GetCraftState(row);
        var oldAbility=CharStore.GetChangeAbility(before);
        var newAbility=CharStore.GetChangeAbility(row);
        var durability=CharStore.GetDurability(row);
        var unsealed=CharStore.GetUnsealed(row);
        bool AttributeChanged(int key)
        {
            if(oldAbility.GetValueOrDefault(key)!=newAbility.GetValueOrDefault(key))return true;
            var a=oldCraft.GetValueOrDefault(key);
            var b=newCraft.GetValueOrDefault(key);
            // CraftState 中的徽章数组按引用比较会令无关格位误报变化。
            return a!=b && (a==null||b==null||JsonSerializer.Serialize(a)!=JsonSerializer.Serialize(b));
        }

        var oldBag=CharStore.GetInventory(before).ToLookup(i=>i.Slot);
        var newBag=CharStore.GetInventory(row).ToLookup(i=>i.Slot);
        foreach(int slot in oldBag.Select(g=>g.Key).Union(newBag.Select(g=>g.Key)).OrderBy(k=>k))
        {
            if(oldBag[slot].Count()>1||newBag[slot].Count()>1)continue;
            var a=oldBag[slot].FirstOrDefault();
            var b=newBag[slot].FirstOrDefault();
            if(a==b&&!AttributeChanged(slot))continue;
            await SendAsync(stream,s,0,14,Packets.UpdateItem14(slot,b.ItemId>0?b.ItemId:uint.MaxValue,
                b.Count,unsealed,durability),"gm-bag14");
        }

        var oldWorn=CharStore.GetEquipment(before).ToLookup(i=>i.EquipSlot);
        var newWorn=CharStore.GetEquipment(row).ToLookup(i=>i.EquipSlot);
        foreach(int part in oldWorn.Select(g=>g.Key).Union(newWorn.Select(g=>g.Key)).OrderBy(k=>k))
        {
            if(part is not (>=11 and <=23 or CharStore.OffHandSlot or 32))continue;
            int actor=CharStore.ActorSlotForEquipSlot(part);
            if(WornPacketSlot(actor)!=part||oldWorn[part].Count()>1||newWorn[part].Count()>1)continue;
            var a=oldWorn[part].FirstOrDefault();
            var b=newWorn[part].FirstOrDefault();
            if(a==b&&!AttributeChanged(65536+part))continue;
            var update=b.ItemId>0?Packets.WornUpdate14(actor,part,b.ItemId,unsealed,durability,row)
                :Packets.WornUpdate14(actor,part,0,null);
            await SendAsync(stream,s,0,14,update,"gm-worn14");
        }
    }

    // 公会热更新后刷新所有在线城镇角色的公会显示（加入/退出/满级/改名）。
    // 与玩家请求同一把锁，避免与角色操作交错下发。
    internal async Task RefreshGmGuildAsync()
    {
        if (_testCommandContext.Value) { await RefreshGmGuildCoreAsync(); return; }
        if (!await _testCommandGate.WaitAsync(3000)) return;
        _testCommandContext.Value = true;
        try { await RefreshGmGuildCoreAsync(); }
        finally { _testCommandContext.Value = false; _testCommandGate.Release(); }
    }

    private async Task RefreshGmGuildCoreAsync()
    {
        foreach (var (id, s) in _online.ToArray())
        {
            if (!GmTownReady(id) || s.Stream is not { } stream || s.Selected is not { } row)
                continue;
            try
            {
                if (_store.GuildFor(row, DateTimeOffset.UtcNow) is { } view)
                    await GuildShowAsync(stream, s, view);
                else
                    await SendAsync(stream, s, 0, 151, Array.Empty<byte>(), "gm-guild-left");
            }
            catch (Exception error)
            {
                _log.Write($"GM guild refresh failed char={id} {error.GetType().Name}");
            }
        }
    }


    private async Task SyncGmEditAsync(GameSession s,CharRow before,string op,string panel,bool direct)
    {
        if (s.Stream is not { } stream || s.Selected == null)
            throw new InvalidOperationException("客户端连接已结束。");
        if (direct && (op == "mail" || panel is "send" or "closet" or "jade"))
        {
            await SyncGmGrantAsync(s,before);
            return;
        }
        if (panel == "perks")
        {
            s.Perks = SoloPerks.Read(_store.StateDir);
            ApplyTicketRow(s,_store.ApplyRoomAndDiamond(s.Selected,s.Perks,DateTimeOffset.UtcNow));
            await SendPcRoomBuffAsync(stream,s,"gm-room473",DateTimeOffset.UtcNow);
        }
        if (s.Selected is not { } row) return;
        bool undo = op == "gm-undo";
        bool quests = undo || op.StartsWith("quest-",StringComparison.Ordinal) || op == "level" || panel is "role" or "jobs";
        bool gear = undo || op == "gm-gear-set" || op == "gm-gear-quality-all" || op == "gm-gear-plus15" || panel is "bag" or "affix" or "cargo" or "guild";
        if (undo || op == "gold" || CharStore.GetGold(row)!=CharStore.GetGold(before))
            await SendAsync(stream,s,0,14,Packets.GoldWallet14((uint)Math.Max(0,CharStore.GetGold(row))),"gm-gold14");
        if (undo || op == "cera" || CharStore.GetCera(row)!=CharStore.GetCera(before))
            await SendAsync(stream,s,0,53,Packets.CeraWallet53(CharStore.GetCera(row)),"gm-cera53");
        if (quests || op == "fatigue" || panel == "perks")
            await SendAsync(stream,s,0,36,FatiguePacketFor(s),"gm-fatigue36");
        if (gear || quests) await SendGmItemChangesAsync(stream,s,before,row);
        if (gear || quests) await SendQuestCharacterStateAsync(stream,s);
        if (op == "duel" || undo)
        {
            // Duel grade lives in mode0, win point gain in NOTI37:
            // resend both so an online town character updates without
            // relogging (only an increase carries a gain delta).
            if (op == "duel") await SendQuestCharacterStateAsync(stream,s);
            await SendAsync(stream,s,0,37,Packets.ExpBody((byte)row.Level,CharStore.GetExp(row),
                (ushort)AvailableSp(s,row.Level),DuelWinPointGain(s,row)),"gm-duel37");
            // 段位达标即完成决斗任务（4742/4744）：重发已接列表，
            // 在线玩家不用重登就看到任务变完成可交付。
            if (op == "duel")
                await SendQuestSnapshotAsync(stream,s,row,Packets.ActiveQuestList(QuestCatalog.EffectiveAccepted(row,s.AcceptedQuests),row),
                    "gm-duel-active561","gm-duel-completed342");
        }
        if (quests)
        {
            await SendQuestSnapshotAsync(stream,s,row,Packets.ActiveQuestList(QuestCatalog.EffectiveAccepted(row,s.AcceptedQuests),row),
                "gm-active561","gm-completed342");
            await SendAsync(stream,s,0,21,Packets.QuestList(row.Level,QuestCatalog.Available(row,Activities)),"gm-available21");
            if (row.Level != before.Level)
            {
                await PublishAccelerationEntryAsync(stream,s);
                await RefreshGrowthWindowAsync(stream,s);
            }
        }
        if (panel == "role" || undo)
        {
            await SendPremiumContractsAsync(stream,s);
            await SendAsync(stream,s,0,205,ExpertJobs.Details(row),"gm-expert205");
        }
        if (panel is "bag" or "cargo" || undo)
        {
            await SendAsync(stream,s,0,13,Packets.ItemMain13Town((uint)Math.Max(0,CharStore.GetGold(row)),
                CharStore.GetInventory(row),(ushort)CharStore.GetExpansionExtraSlots(row),
                CharStore.GetUnsealed(row),CharStore.GetDurability(row)),"gm-bag13");
            await SendAsync(stream,s,0,13,Packets.PersonalCargo13(row),"gm-cargo13");
            await SendAsync(stream,s,0,13,AccountCargo13(s),"gm-shared13");
        }
        if ((panel=="bag"||undo)&&!CharStore.GetMedals(before).SequenceEqual(CharStore.GetMedals(row)))
            await SendAsync(stream,s,0,13,MedalInventory(row),"gm-medals13");
        if (gear||panel=="role")
            await SyncSwitchChangesAsync(stream,s,before);
        if (panel is "closet" or "jade" or "send" or "post")
        {
            if (direct && panel=="closet") await SendAvatarInventoryAsync(stream,s);
            else if (direct)
            {
                await SendJadesAsync(stream,s);
                await SendCompassesAsync(stream,s);
            }
            else
            {
                // PanelDelivery 此时已释放邮箱锁。使用当前会话直接发送，异常由外层标记为已保存。
                var state=await EnsureAuctionStateAsync();
                int unread;
                await _auctionLock.WaitAsync();
                try { unread=UnreadMailCount(state,row.Id,row.AccountId,AuctionNow()); }
                finally { _auctionLock.Release(); }
                await SendMailboxAlarmAsync(stream,s,unread);
            }
        }
        if (panel == "guild")
        {
            if (_store.GuildFor(row,DateTimeOffset.UtcNow) is { } view) await GuildShowAsync(stream,s,view);
            else await SendAsync(stream,s,0,151,Array.Empty<byte>(),"gm-guild-left");
        }
        if (undo || op == "gm-count-set" || op == "gm-count-reset" || panel == "challenges")
        {
            await SendDungeonCountsAsync(stream,s);
            await SendAsync(stream,s,0,1734,RewardCountsFor(row),"gm-counts1734");
            await SendExileCounts1947Async(stream,s);
            await SendRaidEntranceInfoAsync(stream,s);
            // 统整清单新增的亡者峡谷/哈林/希望等次数同样在线重发，不踢人。
            await PublishAltarEntriesAsync(stream,s);
            await PublishHarlemEntriesAsync(stream,s);
            await PublishEkernCountsAsync(stream,s);
            if (row.Level>=25)
            {
                var land=new byte[6];
                BitConverter.GetBytes(LostLandCN.Dungeon).CopyTo(land,0);
                land[4]=(byte)CharStore.LandLeft(row,FestivalDay(DateTimeOffset.UtcNow));
                land[5]=255;
                await SendAsync(stream,s,0,537,land,"gm-land537");
            }
            if (CharStore.HopeUnlocked(row))
                await SendAsync(stream,s,0,537,CharStore.HopeEntryCounts(row,DateTimeOffset.UtcNow),"gm-hope537");
            if (CharStore.RevelationUnlocked(row))
                await SendAsync(stream,s,0,537,_store.RevelationCounts(row),"gm-revelation537");
        }
    }
}
