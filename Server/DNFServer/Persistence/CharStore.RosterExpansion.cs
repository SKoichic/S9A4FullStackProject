#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Npgsql;

namespace FreshRoot;

public sealed partial class CharStore
{
    internal const uint RosterSale=103660;
    internal const long RosterTicket=2660239;

    // CN100 00BF87C0 / 00BF8917 store capacity minus 32, not total characters.
    // 0293B477 and 0361BA60 cap this difference at 68. Local free slots already
    // include the extra 18 for adventure challenge 8, so start at 50, not 32.
    private const int NativeRosterLimit=32+68;

    internal int RosterSlotsFor(string account)
    {
        int slots=_cfg.RosterSlots;
        if (slots!=AppConfig.RosterCapacity || string.IsNullOrEmpty(account)) return slots;
        if (PostgresUp)
        {
            try
            {
                using var c=new NpgsqlConnection(_cfg.ConnectionString);
                ((DbConnection)c).Open();
                using var cmd=new NpgsqlCommand("SELECT extra_roster_slots FROM accounts WHERE id=@a",c);
                cmd.Parameters.AddWithValue("a",account);
                int extra=((DbCommand)cmd).ExecuteScalar() is long value ? checked((int)value) : 0;
                return extra>=0 && extra<=NativeRosterLimit-slots ? slots+extra : slots;
            }
            catch (Exception ex)
            {
                _log.Write("postgres roster slot read failed: "+ex.Message);
                PostgresUp=false;
            }
        }
        lock (_gate)
        {
            int extra=_file.ExtraRosterSlots?.GetValueOrDefault(account) ?? 0;
            return extra>=0 && extra<=NativeRosterLimit-slots ? slots+extra : slots;
        }
    }

    // One C64 purchase, one account slot. No consumable copy. SaveFile applies
    // the wallet delta to the other characters in this same staged write.
    internal CharRow? PurchaseRosterSlot(CharRow row,CashShopCatalog.Offer offer,
        out int capacity,out string reason)
        => ExpandRosterSlot(row,offer,-1,0,out capacity,out reason);

    // The ten native wrappers have exactly one child, the same slot service.
    // Only the normal C160 opening path may submit a wrapper after GiftCatalog
    // has checked the source, availability, slot and actual child.
    internal static bool RosterWrapper(long item) => item is
        10313993 or 10315493 or 10316331 or 10317009 or 10318839 or
        10318931 or 10320919 or 490022831 or 490023150 or 490025509;

    internal CharRow? RedeemRosterSlot(CharRow row,ushort slot,long item,
        out int capacity,out string reason)
        => ExpandRosterSlot(row,null,slot,item,out capacity,out reason);

    private string? PrepareRosterState(CharRow row,CashShopCatalog.Offer? offer,
        int slot,long source,int extra,int target,out long balance,out string reason)
    {
        balance=GetCera(row);
        reason="角色或余额已变化，请刷新后重试。";
        string state;
        if (offer!=null)
        {
            if (balance<offer.Cera) { reason="点券余额不足。"; return null; }
            int left=checked((int)(balance-offer.Cera));
            state=WithCera(row.StateJson,left);
            if (GetCera(row with {StateJson=state})!=left) return null;
        }
        else
        {
            reason="请检查扩展券所在栏位和锁定状态。";
            var started=DateTimeOffset.UtcNow;
            var root=PrepareBagRemoval(row,[(0u,(ushort)slot,source,1L)],out var bag);
            if (root==null || WriteDebitedInventory(row,root,bag,started) is not {} written) return null;
            var used=row with {StateJson=written};
            if (GetCera(used)!=balance || GetGold(used)!=GetGold(row) ||
                !GetInventory(used).OrderBy(i=>i.Slot).SequenceEqual(bag.OrderBy(i=>i.Slot))) return null;
            state=written;
        }
        reason=string.Empty;
        return state;
    }

    private CharRow? ExpandRosterSlot(CharRow row,CashShopCatalog.Offer? offer,
        int slot,long source,out int capacity,out string reason)
    {
        capacity=0;
        reason="当前角色栏设置不支持扩展。";
        if (_cfg.RosterSlots!=AppConfig.RosterCapacity ||
            string.IsNullOrEmpty(row.AccountId) || row.Level<1) return null;
        if (offer!=null)
        {
            if (slot!=-1 || source!=0 || offer is not {Item:RosterTicket,Count:1,Cera:2900} ||
                !CashShopCatalog.TryGet(RosterSale,out var listed) || listed!=offer) return null;
        }
        else if (slot<3 || source!=RosterTicket && !RosterWrapper(source) ||
            !AllowedBagPosition(row,source,slot)) return null;
        if (PostgresUp)
            return ExpandRosterSlotPostgres(row,offer,slot,source,out capacity,out reason);
        lock (_gate)
        {
            string account=row.AccountId;
            int extra=_file.ExtraRosterSlots?.GetValueOrDefault(account) ?? 0;
            if (extra<0 || !_file.Accounts.Any(a=>a.Id==account)) return null;
            if (extra>=NativeRosterLimit-_cfg.RosterSlots)
            {
                reason=$"本账号已达到 {NativeRosterLimit} 个角色栏上限。";
                return null;
            }
            // Activating a previously ignored favorite must not produce duplicate
            // character keys when the next N2 constructs FavoriteSlots.
            int target=_cfg.RosterSlots+extra+1;
            if (_file.RosterOrders?.GetValueOrDefault(account) is {} layout &&
                layout.Favorites.TryGetValue(target,out int pinned) &&
                layout.Favorites.Any(p=>p.Key>0 && p.Key<target && p.Value==pinned))
            {
                reason="新增位置与已有收藏冲突，请先调整角色收藏。";
                return null;
            }
            // C5 fills the lowest free position first. There must be an id
            // available for the new slot after the existing gaps are filled.
            int first=NextLocalCharacterId(_file);
            int free=_cfg.RosterSlots+extra-_file.Characters.Count(c=>c.AccountId==account);
            if (first==0 || free<0 || first+free>ushort.MaxValue)
            {
                reason="可分配的角色编号不足，无法使用新角色栏。";
                return null;
            }
            reason="角色或余额已变化，请刷新后重试。";
            int index=_file.Characters.FindIndex(c=>c.Id==row.Id && c.AccountId==account &&
                c.StateJson==row.StateJson);
            int balance=GetCera(row);
            if (index<0 || _file.AccountCera.GetValueOrDefault(account)!=balance) return null;
            var state=PrepareRosterState(row,offer,slot,source,extra,target,out _,out reason);
            if (state==null) return null;
            // One staged file update covers the source debit and account capacity.
            var next=_file.StageRoster();
            next.Characters[index]=next.Characters[index] with {StateJson=state};
            next.ExtraRosterSlots=_file.ExtraRosterSlots==null ? new() : new(_file.ExtraRosterSlots);
            next.ExtraRosterSlots[account]=extra+1;
            reason="角色栏扩展未保存，请稍后重试。";
            try { SaveFile(next); }
            catch (Exception ex) when (!ReferenceEquals(_file,next) &&
                ex is IOException or UnauthorizedAccessException or InvalidDataException or
                    System.Text.Json.JsonException or System.Security.SecurityException or OverflowException)
            {
                return null;
            }
            capacity=target;
            return next.Characters[index];
        }
    }

    // PostgreSQL mode: debit the exact character state and increment the
    // account's extra_roster_slots inside one row-locked transaction. Any
    // failure rolls back both changes, so a rejected expansion never charges.
    private CharRow? ExpandRosterSlotPostgres(CharRow row,CashShopCatalog.Offer? offer,
        int slot,long source,out int capacity,out string reason)
    {
        capacity=0;
        string account=row.AccountId;
        try
        {
            using var c=new NpgsqlConnection(_cfg.ConnectionString);
            ((DbConnection)c).Open();
            using var tx=((DbConnection)c).BeginTransaction();
            int extra;
            using (var guard=new NpgsqlCommand("SELECT extra_roster_slots FROM accounts WHERE id=@a FOR UPDATE",c))
            {
                ((DbCommand)guard).Transaction=tx;
                guard.Parameters.AddWithValue("a",account);
                if (((DbCommand)guard).ExecuteScalar() is not long current)
                { reason="账号不存在或角色栏状态已变化，请重新登录。"; tx.Rollback(); return null; }
                extra=checked((int)current);
            }
            if (extra<0 || extra>=NativeRosterLimit-_cfg.RosterSlots)
            {
                reason=$"本账号已达到 {NativeRosterLimit} 个角色栏上限。";
                tx.Rollback();
                return null;
            }
            int target=_cfg.RosterSlots+extra+1;
            long owned;
            using (var count=new NpgsqlCommand("SELECT count(*) FROM characters WHERE account_id=@a",c))
            {
                ((DbCommand)count).Transaction=tx;
                count.Parameters.AddWithValue("a",account);
                owned=Convert.ToInt64(((DbCommand)count).ExecuteScalar());
            }
            int free=_cfg.RosterSlots+extra-checked((int)owned);
            if (free<0 || target+free>ushort.MaxValue)
            {
                reason="可分配的角色编号不足，无法使用新角色栏。";
                tx.Rollback();
                return null;
            }
            var state=PrepareRosterState(row,offer,slot,source,extra,target,out _,out reason);
            if (state==null) { tx.Rollback(); return null; }
            int updated;
            using (var write=new NpgsqlCommand(
                "UPDATE characters SET state_json=@n,revision=revision+1 WHERE id=@id AND account_id=@a AND state_json=@old",c))
            {
                ((DbCommand)write).Transaction=tx;
                write.Parameters.AddWithValue("n",state);
                write.Parameters.AddWithValue("id",row.Id);
                write.Parameters.AddWithValue("a",account);
                write.Parameters.AddWithValue("old",row.StateJson);
                updated=((DbCommand)write).ExecuteNonQuery();
            }
            if (updated!=1) { reason="角色或余额已变化，请刷新后重试。"; tx.Rollback(); return null; }
            using (var capacityWrite=new NpgsqlCommand(
                "UPDATE accounts SET extra_roster_slots=@n WHERE id=@a AND extra_roster_slots=@old",c))
            {
                ((DbCommand)capacityWrite).Transaction=tx;
                capacityWrite.Parameters.AddWithValue("n",extra+1);
                capacityWrite.Parameters.AddWithValue("a",account);
                capacityWrite.Parameters.AddWithValue("old",extra);
                if (((DbCommand)capacityWrite).ExecuteNonQuery()!=1)
                { reason="角色栏扩展未保存，请稍后重试。"; tx.Rollback(); return null; }
            }
            tx.Commit();
            capacity=target;
            return row with {StateJson=state};
        }
        catch (Exception ex)
        {
            _log.Write("postgres roster expansion rolled back: "+ex.Message);
            reason="角色栏扩展未保存，请稍后重试。";
            return null;
        }
    }
}

public sealed partial class GameServer
{
    private bool CanExpandRoster(GameSession s) =>
        CurrentPlayer(s) && s.Selected!=null && s.Phase=="Town" &&
        s.SpecialRunKind==0 && s.SpecialRunPartyId==0 && !IsAnyRaidChannel(s);

    private async Task PublishRosterCapacityAsync(Stream stream,GameSession s,int capacity)
    {
        // 0307EC0F registers N66. Selector 8 at 03054FEF reads U8 total.
        await SendAsync(stream,s,0,66,new byte[]{8,0,checked((byte)capacity)},"roster-expanded66");
        await ActivityFeedbackAsync(stream,s,$"本账号的角色栏已扩展至 {capacity} 个。");
    }

    private async Task UseRosterSlotAsync(Stream stream,GameSession s,byte[] body,ushort slot,
        GiftCatalog.Plan? box=null)
    {
        ushort op=box==null ? (ushort)44 : (ushort)160;
        long source=box?.Source ?? CharStore.RosterTicket;
        var before=s.Selected;
        bool valid=box==null
            ? body.Length==15 && body[2]==0 && BitConverter.ToUInt32(body,7)==CharStore.RosterTicket &&
                BitConverter.ToUInt32(body,11)==0
            : body.Length>=6 && BitConverter.ToUInt32(body,2)==1 && box.OpenCount==1 &&
                CharStore.RosterWrapper(source) && box.Rewards.Count==1 &&
                box.Rewards[0].Item==CharStore.RosterTicket && box.Rewards[0].Count==1;
        int capacity=0;
        string reason=valid ? "请在普通城镇使用角色栏扩展券。" : "请每次使用一张角色栏扩展券。";
        var after=valid && CanExpandRoster(s) && before!=null && !GoodsReplay(s,before.Id,op,body)
            ? _store.RedeemRosterSlot(before,slot,source,out capacity,out reason) : null;
        if (after==null)
        {
            await SendAsync(stream,s,1,op,box==null ? Packets.Fail(20) : Packets.CeraPackageFailed510(2),
                "roster-ticket-denied");
            if (CurrentPlayer(s)) await ActivityFeedbackAsync(stream,s,reason+" 扩展券已保留。");
            return;
        }
        GoodsReplay(s,after.Id,op,body,true);
        ApplyTicketRow(s,after);
        if (box==null)
        {
            // C44 returns the original slot, list, instance and ticket code.
            await SendAsync(stream,s,1,op,[1,..body.AsSpan(0,11)],"roster-ticket44");
        }
        else await SendAsync(stream,s,1,op,GiftCatalog.Opened(box),"roster-ticket160");
        await SendQuestInventoryChangesAsync(stream,s,before!,after);
        await PublishRosterCapacityAsync(stream,s,capacity);
    }

    private async Task BuyRosterSlotAsync(Stream stream,GameSession s,byte[] body,CashShopCatalog.Offer offer)
    {
        const uint sale=CharStore.RosterSale;
        string reason="请在普通城镇用点券单独购买一张角色栏扩展券。";
        CharRow? paid=null;
        int capacity=0;
        if (body.Length==19 && body[0]==0 && body[1]==0 && body[2]==1 && body[3]==0 &&
            BitConverter.ToUInt32(body,7)==sale && BitConverter.ToUInt64(body,11)==0 &&
            CanExpandRoster(s) && s.Selected is {} row)
        {
            paid=_store.PurchaseRosterSlot(row,offer,out capacity,out reason);
        }
        if (paid==null)
        {
            if (CurrentPlayer(s) && s.Selected!=null && CharStore.GetCera(s.Selected)<offer.Cera)
                await SendAsync(stream,s,1,64,Packets.CashShopRejected(11,sale),"roster-insufficient64");
            else
                await DeclineCashAsync(stream,s,sale,"roster-denied64",reason);
        }
        else
        {
            // DispatchClientFrameAsync + SendAsync record the first successful C64 receipt.
            ApplyTicketRow(s,paid);
            await SendPurchaseRowsAsync(stream,s,[sale]);
            await PublishRosterCapacityAsync(stream,s,capacity);
        }
        await SendAsync(stream,s,0,53,Packets.CeraWallet53(s.Selected==null ? 0 : CharStore.GetCera(s.Selected)),"roster-wallet53");
    }
}
