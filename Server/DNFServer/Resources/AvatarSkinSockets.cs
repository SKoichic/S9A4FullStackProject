#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace FreshRoot;

public static partial class GiftCatalog
{
    // Use only the .equ selected by the active manifest. Row 4 alone does not
    // mean two multicolor sockets. Never infer holes from a rarity or item ID.
    private static readonly Regex TwinSkinRow = new(
        @"(?m)^\[avatar type select\]\s+(?:-?\d+\s+){27}2\s+\x60\[M socket\]\x60\s+\x60\[M socket\]\x60\s+\[/avatar type select\][ \t]*\r?$");
    internal static bool DeclaresSkinSockets(string script)
    {
        if (!TwinSkinRow.IsMatch(script)) return false;
        return !script.Contains("[avatar emblem socket num]",StringComparison.Ordinal) ||
            Regex.IsMatch(script,@"(?m)^\[avatar emblem socket num\]\s+2[ \t]*\r?$");
    }

    // Bags predating C201 contain no model column. Only accept an unambiguous
    // row for this skin across all active selectors, and the real .equ above.
    private static readonly Lazy<HashSet<long>> TwinSkins = new(() =>
    {
        var allowed = new HashSet<long>();
        var conflict = new HashSet<long>();
        foreach (string text in ModCatalog.Data.Gifts.Values)
        {
            if (!text.Contains("[avatar]",StringComparison.Ordinal)) continue;
            foreach (Match category in Categories(text))
            {
                long[] cells;
                try { cells=Numbers(Section(category.Groups[1].Value,"avatar")); }
                catch (InvalidDataException) { continue; }
                if (cells.Length%4!=0) continue;
                for (int i=0;i<cells.Length;i+=4)
                {
                    if (!ModCatalog.HasSkinSockets(cells[i])) continue;
                    if (cells[i+2]==4) allowed.Add(cells[i]);
                    else conflict.Add(cells[i]);
                }
            }
        }
        allowed.ExceptWith(conflict);
        return allowed;
    });
    internal static bool TwinSkin(long item) => item is >0 and <uint.MaxValue &&
        ModCatalog.HasSkinSockets(item) && TwinSkins.Value.Contains(item) && AvatarSlot(item)==8;
}

public sealed partial class CharStore
{
    // Keep the six/five-field avatar rows intact. Bag and worn slots are
    // distinct, including when two copies of the same skin opened in one second.
    internal const string SkinSocketKey="skin_emblems_v1";
    // Native .equ files with two default multicolor sockets on the
    // aura itself. Exclude all model-dependent variants. The extra
    // appearance slot (internal 24 / actor 11) has no active sockets.
    private static bool TwinAura(long item) => item is
        >=42700 and <=42706 or >=46700 and <=46706 or >=50700 and <=50706 or
        >=54700 and <=54706 or >=58700 and <=58706 or >=1700000 and <=1700006 or
        >=1820000 and <=1820006 or >=2060000 and <=2060006 or >=2180001 and <=2180004 or
        >=101590015 and <=101590025 or >=101590027 and <=101590033 or >=101590035 and <=101590043 or
        >=101590047 and <=101590069 or >=101590072 and <=101590073 or >=101590079 and <=101590081 or
        >=101590093 and <=101590095 or >=101590098 and <=101590099 or >=101590104 and <=101590107 or
        101590214 or >=101590218 and <=101590220 or >=101590224 and <=101590228 or
        >=101590234 and <=101590236 or 101590239 or >=101590241 and <=101590246 or
        >=101590250 and <=101590268 or >=101590284 and <=101590298 or >=101590301 and <=101590304 or
        >=101590311 and <=101590317 or >=101590321 and <=101590346 or >=101590349 and <=101590355 or
        >=101590358 and <=101590360 or >=101590362 and <=101590364 or >=101590366 and <=101590368 or
        >=101590370 and <=101590487 or >=101590489 and <=101590509 or >=101590514 and <=101590519 or
        >=101590523 and <=101590528 or >=101590530 and <=101590531 or >=101590535 and <=101590544 or
        >=101590546 and <=101590559 or >=101590562 and <=101590596 or >=102590011 and <=102590017 or
        >=102590210 and <=102590214 or >=103590011 and <=103590017 or >=103590210 and <=103590214 or
        >=104590011 and <=104590017 or >=104590210 and <=104590214 or >=105590011 and <=105590017 or
        105590021 or >=105590210 and <=105590214 or >=106590011 and <=106590017 or
        >=106590215 and <=106590219 or >=107590022 and <=107590028 or >=107590221 and <=107590225 or
        >=108590011 and <=108590017 or 108590208 or >=108590210 and <=108590214 or
        >=109590011 and <=109590017 or >=109590210 and <=109590214 or >=112590005 and <=112590011 or
        >=112590224 and <=112590226 or 113590000 or 113590003 or
        >=116600437 and <=116600440 or >=116600899 and <=116600902 or >=401590007 and <=401590009 or
        >=401590018 and <=401590019 or >=401590036 and <=401590037 or 401590048 or
        >=401590054 and <=401590057 or 401590062 or >=401590070 and <=401590077 or
        401590082 or 401590089 or >=401590098 and <=401590100 or
        401590105 or >=401590112 and <=401590113 or 401590123 or
        >=401590127 and <=401590129 or >=401590134 and <=401590141 or 401590146 or
        >=401590148 and <=401590150 or >=401590160 and <=401590164 or >=413590000 and <=413590002 or
        >=413590007 and <=413590008 or 414590001 or 416590000;

    internal static int TwinAvatarPart(long item) =>
        (AvatarCraftCatalog.CloneWeapon(item) || item is 101501732 or 101501832) &&
            AvatarWornSlot(item)==10 ? 10 :
        TwinAura(item) && AvatarWornSlot(item)==9 ? 9 :
        GiftCatalog.TwinSkin(item) ? 8 : -1;
    // Record the actual selected row when the native box grants the item.
    // 41 CN100 selectors have a row 4 with two M sockets on every skin in
    // that row. A skin number alone is insufficient: many are also row 3
    // in another box. Other models keep their original non-socket status.
    private sealed record SkinGems(long Item,int Period,long Started,uint First,uint Second,
        long NativeSource=0,int NativeModel=0);

    private static bool SkinSocketSelector(long source) => source is
        10008766 or 10008776 or 10101850 or 10101851 or 10101852 or 10101853 or
        10101854 or 10101855 or 10101856 or 10101857 or 10101858 or 10101859 or
        10308787 or 10309126 or 10316662 or 10316663 or 10318290 or 10318884 or
        10318971 or 10319221 or 490011144 or 490014240 or 490705387 or 490705388 or
        490705699 or 490706763 or 490706764 or 490706765 or 490707186 or 490707664 or
        490707704 or 490707864 or 490708011 or 490709620 or 490709630 or 490709667 or
        490710470 or 490710552 or 490710561 or 490710567 or 490711259;

    private static string? StampGiftSkins(CharRow before,GiftCatalog.Plan plan,string state)
    {
        if (!plan.Rewards.Any(r=>r.NativeSkin)) return state;
        var root=JsonNode.Parse(state)!.AsObject();
        if ((root[SkinSocketKey] ??= new JsonObject()) is not JsonObject map) return null;
        var original=GetAvatarInventory(before).Select(a=>a.Slot).ToHashSet();
        var avatars=plan.Avatars.ToDictionary(a=>a.Slot);
        var added=new Dictionary<int,SkinGems>();
        int i=0;
        foreach (var reward in plan.Rewards)
        {
            if (reward.Kind!="avatar") continue;
            if (reward.Count<=0 || reward.Count>plan.NewAvatarSlots.Count-i) return null;
            for (int n=0;n<reward.Count;n++)
            {
                int slot=plan.NewAvatarSlots[i++];
                if (!original.Add(slot) || !avatars.TryGetValue(slot,out var item) ||
                    item.ItemId!=reward.Item || item.Count!=1 || item.Ability!=reward.Ability) return null;
                if (!reward.NativeSkin) continue;
                if (AvatarWornSlot(item.ItemId)!=8 || map.ContainsKey(slot.ToString()) ||
                    plan.Source<=0 || reward.Model is <0 or >65535) return null;
                var record=new SkinGems(item.ItemId,item.Period,item.PurchasedAt,0,0,plan.Source,reward.Model);
                map[slot.ToString()]=JsonSerializer.SerializeToNode(record);
                added.Add(slot,record);
            }
        }
        if (i!=plan.NewAvatarSlots.Count || added.Count==0) return null;
        state=root.ToJsonString();
        var check=before with {StateJson=state};
        foreach (var (slot,record) in added)
            if (!SkinRecord(check,slot,out var stored) || stored!=record) return null;
        return state;
    }

    internal static long SkinGrantSource(CharRow row,int key,long item) =>
        AvatarWornSlot(item)==8 && SkinRecord(row,key,out var gems) && gems!=null && gems.Item==item
            ? gems.NativeSource : 0;

    internal static bool ModelSockets(CharRow row,int key,long item)
    {
        if (AvatarWornSlot(item)!=8 || !SkinRecord(row,key,out var gems)) return false;
        if (gems==null || gems.NativeSource==0) return GiftCatalog.TwinSkin(item);
        return gems.Item==item && gems.NativeModel==4 && SkinSocketSelector(gems.NativeSource);
    }

    private static int TwinPartAt(CharRow row,int key,long item) =>
        AvatarWornSlot(item)==8 ? (ModelSockets(row,key,item) ? 8 : -1) : TwinAvatarPart(item);

    // A same-template swap can be replayed after the first C201, even if
    // neither copy had emblems when the original C19 succeeded.
    internal static bool TrackSkinMove(byte from,byte to,uint item,uint other) =>
        (from==1 || to==1) &&
        (AvatarWornSlot(item)==8 || AvatarWornSlot(other)==8 || TwinAvatarPart(item)>=0 || TwinAvatarPart(other)>=0);

    private static bool SkinColor(uint item) =>
        MedalDaphne.Data.Value.Emblems.TryGetValue(item,out var colors) &&
        colors.Any(c=>c is "[A socket]" or "[B socket]" or "[C socket]" or "[D socket]" or "[M socket]");

    private static bool SkinRecord(CharRow row,int key,out SkinGems? gems)
    {
        gems=null;
        var state=ReadState(row.StateJson).RootElement;
        if (!state.TryGetProperty(SkinSocketKey,out var records)) return true;
        if (records.ValueKind!=JsonValueKind.Object) return false;
        if (!records.TryGetProperty(key.ToString(),out var entry)) return true;
        if (entry.ValueKind!=JsonValueKind.Object) return false;
        try { gems=entry.Deserialize<SkinGems>(); }
        catch (JsonException) { return false; }
        if (gems==null || gems.Item is <=0 or >=uint.MaxValue ||
            gems.First!=0 && !SkinColor(gems.First) || gems.Second!=0 && !SkinColor(gems.Second)) return false;
        var saved=gems;
        if (key>=WornTint)
        {
            int actual=key-WornTint;
            // Keep the original holes while a real aura is worn purely
            // for its appearance. Never send or edit them as actor 11.
            int part=AvatarWornSlot(saved.Item);
            if (!(actual==part && part is 8 or 9 or 10 || actual==24 && part==9)) return false;
            return GetWornAvatars(row).Any(a=>a.Slot==actual && a.ItemId==saved.Item &&
                a.Period==saved.Period && a.PurchasedAt==saved.Started);
        }
        return GetAvatarInventory(row).Any(a=>a.Slot==key && a.ItemId==saved.Item && a.Count==1 &&
            a.Period==saved.Period && a.PurchasedAt==saved.Started);
    }

    internal static ulong SkinDetail(CharRow row,int key,long item)
    {
        if (!row.StateJson.Contains(SkinSocketKey,StringComparison.Ordinal) ||
            !SkinRecord(row,key,out var gems) || gems==null || gems.Item!=item || TwinPartAt(row,key,item)<0)
            return 0;
        return ((ulong)gems.Second<<32) | gems.First;
    }

    private static bool ExchangeSkinSockets(ref string state,CharRow row,int incoming,int outgoing,int returned)
    {
        if (!row.StateJson.Contains(SkinSocketKey,StringComparison.Ordinal)) return true;
        if (!SkinRecord(row,incoming,out var a) || !SkinRecord(row,outgoing,out var b)) return false;
        if (a==null && b==null) return true;
        var root=JsonNode.Parse(state)!.AsObject();
        if (root[SkinSocketKey] is not JsonObject map ||
            returned!=incoming && map.ContainsKey(returned.ToString())) return false;
        // Move the original nodes, so e.g. an option adjustment cannot move
        // the jewels to another copy or drop unrelated metadata.
        var first=map[incoming.ToString()];
        var second=map[outgoing.ToString()];
        map.Remove(incoming.ToString());
        map.Remove(outgoing.ToString());
        if (first!=null) map[outgoing.ToString()]=first;
        if (second!=null) map[returned.ToString()]=second;
        state=root.ToJsonString();
        return true;
    }

    // CN100 04DCE840 zeroes five packed (u16 type,u32 emblem) cells.
    // 04641F0F/04641F15 display 0010 as platinum and FFEF as multicolor.
    // 046440E1 tests the emblem mask against the slot mask.
    private static byte[] SkinBlock(byte[] packet,int lengthAt,ulong pair)
    {
        const int size=5*6;
        if (BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(lengthAt))!=0) return packet;
        var output=new byte[packet.Length+size];
        packet.AsSpan(0,lengthAt).CopyTo(output);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(lengthAt),size);
        for (int i=0;i<2;i++)
        {
            int offset=lengthAt+4+6*i;
            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(offset),0xFFEF);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(offset+2),unchecked((uint)(pair>>(32*i))));
        }
        packet.AsSpan(lengthAt+4).CopyTo(output.AsSpan(lengthAt+4+size));
        return output;
    }

    // N13 list 1 uses this single-row form without the first three bytes.
    // N916 jumps to N14 at 0307B427. Keep any following color and visual data.
    internal static byte[] SkinItem(byte[] packet,CharRow row)
    {
        if (packet.Length<168 || packet[0] is not (1 or 3) || BitConverter.ToUInt16(packet,1)!=1) return packet;
        uint item=BitConverter.ToUInt32(packet,5);
        int slot=BitConverter.ToUInt16(packet,3);
        int key=packet[0]==3 ? WornTint+slot : slot;
        int part=TwinPartAt(row,key,item);
        if (part<0 || packet[0]==3 && slot!=part ||
            BitConverter.ToUInt32(packet,9)==uint.MaxValue) return packet;
        return SkinBlock(packet,156,SkinDetail(row,key,item));
    }

    // Mode 1 consumes the actual avatar block at 0304F412. Call only after
    // pet, talisman and fixed-offset projections, from the last avatar back.
    internal static byte[] SkinActor(byte[] packet,CharRow row,int at)
    {
        uint item=BitConverter.ToUInt32(packet,at+1);
        int part=TwinPartAt(row,WornTint+packet[at],item);
        return part==packet[at] && BitConverter.ToUInt32(packet,at+5)!=uint.MaxValue
            ? SkinBlock(packet,at+30,SkinDetail(row,WornTint+part,item)) : packet;
    }

    internal CharRow? SocketSkin(CharRow row,byte list,ushort slot,uint item,
        (ushort Slot,uint Item,byte Socket)[] entries)
    {
        var started=DateTimeOffset.UtcNow;
        int key=list==1 ? slot : WornTint+slot;
        int part=TwinPartAt(row,key,item);
        if (PostgresUp || list is not (1 or 3) || part<0 ||
            entries.Length is <1 or >2 || entries.Select(x=>x.Socket).Distinct().Count()!=entries.Length)
            return null;
        int period;
        long mark;
        if (list==1)
        {
            var bag=GetAvatarInventory(row);
            if (slot>LastAvatarSlot(row) || !AvatarRowsIntact(row,"avatar_inventory",bag.Count,6) ||
                bag.Count(x=>x.Slot==slot)!=1) return null;
            var selected=bag.First(x=>x.Slot==slot);
            if (selected.ItemId!=item || selected.Count!=1) return null;
            period=selected.Period;
            mark=selected.PurchasedAt;
        }
        else
        {
            var worn=GetWornAvatars(row);
            var gear=GetEquipment(row);
            if (slot!=part || !AvatarRowsIntact(row,"worn_avatars",worn.Count,5) ||
                worn.Count(x=>x.Slot==part)!=1 || gear.Count(x=>x.EquipSlot==part)!=1 ||
                !gear.Any(x=>x.EquipSlot==part && x.ItemId==item)) return null;
            var selected=worn.First(x=>x.Slot==part);
            if (selected.ItemId!=item || !AvatarOptionRules.CanWear(row,item,selected.Ability)) return null;
            period=selected.Period;
            mark=selected.PurchasedAt;
        }
        if (Packets.AvatarExpiry(period,mark,started.ToUnixTimeSeconds()).AvatarValue==uint.MaxValue ||
            !SkinRecord(row,key,out var current)) return null;
        var values=new uint[]{current?.First??0,current?.Second??0};
        foreach (var e in entries)
        {
            if (e.Socket>1 || !SkinColor(e.Item) || values[e.Socket]==e.Item ||
                !EmblemInTime(row,e.Slot,e.Item,started.ToUnixTimeSeconds()) ||
                !(e.Slot is >=289 and <=344 or >=3 and <=8 ||
                    e.Slot>=65 && e.Slot<=96+GetExpansionExtraSlots(row))) return null;
            values[e.Socket]=e.Item;
        }
        // A single stack can fund both holes. The same source slot with
        // different template IDs fails PrepareBagRemoval's unique-slot check.
        var costs=entries.GroupBy(x=>(x.Slot,x.Item))
            .Select(group=>(0u,(int)group.Key.Slot,(long)group.Key.Item,group.LongCount())).ToList();
        var root=PrepareBagRemoval(row,costs,out var after);
        if (root==null || AvatarCraftLocked(root,key) || list==3 && LockedForCraft(root,key) ||
            root["avatar_emblems"]!=null || root["avatar_sockets"]!=null ||
            after.Any(x=>x.Count<=0) || after.Select(x=>x.Slot).Distinct().Count()!=after.Count) return null;
        var data=root[SkinSocketKey] ??= new JsonObject();
        if (data is not JsonObject records) return null;
        var updated=current==null ? new SkinGems(item,period,mark,values[0],values[1]) :
            current with {First=values[0],Second=values[1]};
        records[key.ToString()]=JsonSerializer.SerializeToNode(updated);
        if (WriteDebitedInventory(row,root,after,started) is not {} state) return null;
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Packets.AvatarExpiry(period,mark,now).AvatarValue==uint.MaxValue ||
            entries.Any(e=>!EmblemInTime(row,e.Slot,e.Item,now))) return null;
        var next=row with {StateJson=state};
        if (!GetInventory(next).OrderBy(x=>x.Slot).SequenceEqual(after.OrderBy(x=>x.Slot)) ||
            !SkinRecord(next,key,out var stored) || stored!=updated ||
            SkinDetail(next,key,item)!=((ulong)values[1]<<32 | values[0])) return null;
        return CommitCharacterState(row,state);
    }
}

public sealed partial class GameServer
{
    private async Task RefreshSkinAsync(Stream stream,GameSession s,byte list,ushort slot)
    {
        if (!CurrentPlayer(s) || s.Selected is not {} row) return;
        if (list==3 && slot is 8 or 9 or 10)
        {
            var skin=CharStore.GetEquipment(row).FirstOrDefault(x=>x.EquipSlot==slot);
            await SendAsync(stream,s,0,14,Packets.WornUpdate14(slot,slot,skin.ItemId,owner:row),"skin-worn14");
        }
        else if (list==1 && slot<=CharStore.LastAvatarSlot(row))
        {
            var skin=CharStore.GetAvatarInventory(row).FirstOrDefault(x=>x.Slot==slot);
            var body=Packets.UpdateAvatar14(slot,skin.ItemId,skin.ItemId==0 ? 3 : skin.Period,
                skin.PurchasedAt,skin.Ability,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await SendAsync(stream,s,0,14,AvatarTintRows.Bag(body,CharStore.AvatarTints(row)),"skin-bag14");
        }
    }

    // 0464519C..04645252 adds the destination list before the C907 fields.
    // 036B05BC resolves an avatar bag slot, 036B0870 resolves a worn slot.
    private async Task HandleSkinEmblemAsync(Stream stream,GameSession s,byte[] body)
    {
        var before=s.Selected;
        CharRow? saved=null;
        byte list=0;
        ushort slot=0;
        var sources=Array.Empty<ushort>();
        if (s.Phase=="Town" && CurrentPlayer(s) && before!=null && s.Account==before.AccountId &&
            body.Length>=8 && body[0] is 1 or 3 && body[7] is 1 or 2 && body.Length==8+7*body[7])
        {
            list=body[0];
            slot=BitConverter.ToUInt16(body,1);
            var entries=new (ushort Slot,uint Item,byte Socket)[body[7]];
            for (int i=0;i<entries.Length;i++)
            {
                int at=8+i*7;
                entries[i]=(BitConverter.ToUInt16(body,at),BitConverter.ToUInt32(body,at+2),body[at+6]);
            }
            // Keep the validated destination for the rejection refresh on replay.
            if (!GoodsReplay(s,before.Id,201,body) && entries.All(x=>SupplyAvailable(s,x.Item)))
            {
                sources=entries.Select(x=>x.Slot).Distinct().ToArray();
                saved=_store.SocketSkin(before,list,slot,BitConverter.ToUInt32(body,3),entries);
            }
        }
        if (saved==null)
        {
            await SendAsync(stream,s,1,201,Packets.Fail(17),"skin-emblem-rejected");
            if (CurrentPlayer(s) && s.Phase=="Town")
            {
                await RefreshSkinAsync(stream,s,list,slot);
                if (body.Length>=7 && CharStore.AvatarWornSlot(BitConverter.ToUInt32(body,3))!=8) return;
                await ActivityFeedbackAsync(stream,s,"未扣徽章。请检查皮肤彩色槽、徽章颜色、数量和锁定状态。");
            }
            return;
        }
        GoodsReplay(s,saved.Id,201,body,true);
        ApplyTicketRow(s,saved);
        var bag=CharStore.GetInventory(saved);
        var ack=new List<byte>{1,(byte)sources.Length};
        foreach (var source in sources)
        {
            Wire.PutU16(ack,source);
            Wire.PutU32(ack,(uint)bag.FirstOrDefault(x=>x.Slot==source).Count);
        }
        await SendAsync(stream,s,1,201,ack.ToArray(),"skin-emblem-ok");
        await SendCraftChangesAsync(stream,s,before!);
        await RefreshSkinAsync(stream,s,list,slot);
        if (list==3)
            await SendAsync(stream,s,0,1587,CharStore.ActiveWindow1587(saved),"window-skin1587");
    }
}
