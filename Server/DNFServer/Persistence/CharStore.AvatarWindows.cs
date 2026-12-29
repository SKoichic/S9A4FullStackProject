#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class CharStore
{
    internal const long AvatarWindowTicket=490704493;
    private const int WindowMaximum=6;
    private const string WindowsKey="avatar_presets";
    // Only references to actual instances live here. No preset is a source of inventory rows.
    // Use the original date as well as the template to distinguish a rental from a permanent piece.
    private sealed record PieceRef(int Part,uint Item,int Period,long Started,int Ability,ushort Tint,
        ulong Sockets,AvatarCopy? Copy,bool ModelSockets=false,long SkinSource=0);
    private sealed record Window(byte Id,string Name,PieceRef[] Items);
    private sealed record Wardrobe(byte Active,Window[] Order,long LastExpand);
    private static Wardrobe BaseWindows() => new(0,[new(0,"",[]),new(1,"",[])],0);

    private static bool WindowName(string? name) => name!=null && name.Length<=8 &&
        !name.Any(c=>char.IsControl(c) || char.IsSurrogate(c) || c=='\u2028' || c=='\u2029');

    private static Wardrobe? ReadWindows(CharRow row)
    {
        if (!row.StateJson.Contains(WindowsKey,StringComparison.Ordinal)) return BaseWindows();
        try
        {
            var root=ReadState(row.StateJson).RootElement;
            if (!root.TryGetProperty(WindowsKey,out var value)) return BaseWindows();
            var w=value.Deserialize<Wardrobe>();
            if (w?.Order is not {Length: >=2 and <=WindowMaximum} list || w.Active>=list.Length ||
                list.Any(v=>v==null || v.Id>=list.Length || !WindowName(v.Name) ||
                    v.Items==null || v.Items.Length>12 ||
                    v.Items.Any(x=>x==null || ActorSlotForEquipSlot(x.Part) is <0 or >11 ||
                        x.Item is 0 or uint.MaxValue || x.Tint>47 ||
                        !(AvatarWornSlot(x.Item)==x.Part || x.Part==24 && AvatarWornSlot(x.Item)==9)) ||
                    v.Items.Select(i=>i.Part).Distinct().Count()!=v.Items.Length) ||
                list.Select(v=>v.Id).Distinct().Count()!=list.Length) return null;
            return w;
        }
        catch (JsonException) { return null; }
    }

    private static string PutWindows(string state,Wardrobe w)
    {
        var root=JsonNode.Parse(state)!.AsObject();
        root[WindowsKey]=JsonSerializer.SerializeToNode(w);
        return root.ToJsonString();
    }

    private static string? AvatarWindowLimit(CharRow row,int requested)
    {
        var w=ReadWindows(row);
        if (w==null) return "无法读取装扮预设，未扣点券。";
        long room=WindowMaximum-w.Order.Length;
        foreach (var stack in GetInventory(row))
        {
            if (stack.ItemId!=AvatarWindowTicket) continue;
            if (stack.Count<=0 || stack.Count>room) { room=0; break; }
            room-=stack.Count;
        }
        if (requested<1 || requested>room)
            return "每个角色最多拥有6个装扮预设橱窗，请先检查已开橱窗和背包里的扩展券。";
        return null;
    }

    internal CharRow? ExpandAvatarWindow(CharRow row,ushort slot,out string reason)
    {
        reason="请检查装扮预设橱窗扩展券的栏位和锁定状态。";
        var w=ReadWindows(row);
        if (w==null || !AllowedBagPosition(row,AvatarWindowTicket,slot) || LockedInBag(row,slot)) return null;
        var now=DateTimeOffset.UtcNow;
        var id=(byte)w.Order.Length;
        if (id>=WindowMaximum) { reason="装扮预设橱窗已达到6个。"; return null; }
        if (now.ToUnixTimeMilliseconds()-w.LastExpand<5000)
        { reason="装扮预设橱窗扩展券每5秒可使用一次。"; return null; }
        var cost=PrepareBagRemoval(row,[(0u,slot,AvatarWindowTicket,1L)],out var bag);
        if (cost==null || WriteDebitedInventory(row,cost,bag,now) is not {} staged) return null;
        var updated=w with {Order=[..w.Order,new(id,"",[])],LastExpand=now.ToUnixTimeMilliseconds()};
        var after=row with {StateJson=PutWindows(staged,updated)};
        reason="装扮预设橱窗没有保存成功。";
        if (ReadWindows(after)?.Order.Length!=id+1 ||
            !GetInventory(after).OrderBy(i=>i.Slot).SequenceEqual(bag.OrderBy(i=>i.Slot)) ||
            GetGold(row)!=GetGold(after) || GetCera(row)!=GetCera(after)) return null;
        return CommitCharacterState(row,after.StateJson);
    }

    internal CharRow? EditAvatarWindow(CharRow row,byte id,string? name,byte second)
    {
        if (ReadWindows(row) is not {} w || id>=w.Order.Length) return null;
        if (name!=null)
        {
            if (!WindowName(name)) return null;
            int position=Array.FindIndex(w.Order,x=>x.Id==id);
            w.Order[position]=w.Order[position] with {Name=name};
        }
        else
        {
            // C1587 calls 012B09A0 on the two presentation indices, not the immutable IDs.
            if (second>=w.Order.Length || id==second) return null;
            (w.Order[id],w.Order[second])=(w.Order[second],w.Order[id]);
        }
        return CommitCharacterState(row,PutWindows(row.StateJson,w));
    }

    private static PieceRef[] Wearing(CharRow row)
    {
        var details=GetWornAvatars(row);
        var colors=AvatarTints(row);
        var copies=ReadCopies(row);
        var valid=CopiedStyles(row);
        var pieces=new List<PieceRef>();
        foreach (var (part,item) in GetEquipment(row))
        {
            if (ActorSlotForEquipSlot(part) is <0 or >11 || item==0) continue;
            var worn=details.FirstOrDefault(i=>i.Slot==part && i.ItemId==item);
            var tint=colors.GetValueOrDefault(WornTint+part);
            pieces.Add(new(part,item,worn.ItemId==0 ? 3 : worn.Period,worn.PurchasedAt,worn.Ability,
                tint?.Item==item ? tint.Color : (ushort)0,SkinDetail(row,WornTint+part,item),
                valid.ContainsKey(part) ? copies.GetValueOrDefault(part) : null,
                part==8 && ModelSockets(row,WornTint+part,item),
                part==8 ? SkinGrantSource(row,WornTint+part,item) : 0));
        }
        return pieces.ToArray();
    }

    private static bool Live(PieceRef piece,long now) =>
        Packets.AvatarExpiry(piece.Period,piece.Started,now).AvatarValue!=uint.MaxValue;

    private static bool MatchesPiece(PieceRef a,PieceRef b) =>
        (a with {Copy=null})==(b with {Copy=null});

    private static int InBag(CharRow row,PieceRef piece)
    {
        var colors=AvatarTints(row);
        foreach (var bag in GetAvatarInventory(row))
        {
            if (bag.Count!=1 || bag.Slot<0 || bag.ItemId!=piece.Item || bag.Period!=piece.Period ||
                bag.PurchasedAt!=piece.Started || bag.Ability!=piece.Ability) continue;
            var dye=colors.GetValueOrDefault(bag.Slot);
            if ((dye?.Item==bag.ItemId ? dye.Color : 0)!=piece.Tint ||
                SkinDetail(row,bag.Slot,piece.Item)!=piece.Sockets ||
                (piece.Part==8 && ModelSockets(row,bag.Slot,piece.Item))!=piece.ModelSockets ||
                (piece.Part==8 ? SkinGrantSource(row,bag.Slot,piece.Item) : 0)!=piece.SkinSource) continue;
            return bag.Slot;
        }
        return -1;
    }

    private static bool Available(CharRow row,PieceRef[] wearing,PieceRef piece,long now) =>
        Live(piece,now) && (wearing.Any(current=>MatchesPiece(current,piece)) || InBag(row,piece)>=0);

    private static bool HasCopySource(CharRow row,PieceRef piece,long now)
    {
        if (piece.Copy is not {} look || look.WornItem!=piece.Item || !ClearAvatars.Contains(piece.Item) ||
            ClearAvatars.Contains(look.Source) || AvatarWornSlot(look.Source)!=piece.Part ||
            Packets.AvatarExpiry(look.Period,look.Started,now).AvatarValue==uint.MaxValue) return false;
        return GetAvatarInventory(row).Any(i=>i.ItemId==look.Source && i.Period==look.Period &&
            i.PurchasedAt==look.Started && i.Count>0);
    }

    private static IEnumerable<(long ItemId,int Period,long PurchasedAt,int Ability,long Count)> WardrobeTotals(CharRow row)
    {
        // Check conservation independently of slot order. Old permanent pieces without a
        // detail row receive their first purchase timestamp on the first normal C19 removal.
        return GetAvatarInventory(row).Select(x=>(x.ItemId,x.Period,x.PurchasedAt,x.Ability,x.Count))
            .Concat(Wearing(row).Select(x=>((long)x.Item,x.Period,x.Started,x.Ability,1L)))
            .GroupBy(x=>(Item:x.Item1,Period:x.Item2,Stamp:x.Item2==3 ? 0L : x.Item3,Ability:x.Item4))
            .OrderBy(g=>g.Key).Select(g=>(g.Key.Item,g.Key.Period,g.Key.Stamp,g.Key.Ability,g.Sum(x=>x.Item5)));
    }

    internal sealed record AppliedWindow(CharRow Row,int[] Actors,bool Switched);

    internal AppliedWindow? ApplyAvatarWindow(CharRow row,byte id,out string reason)
    {
        reason="请重新选择一个已开启的装扮预设。";
        if (ReadWindows(row) is not {} w || id>=w.Order.Length || w.Active==id) return null;
        int from=Array.FindIndex(w.Order,v=>v.Id==w.Active);
        int to=Array.FindIndex(w.Order,v=>v.Id==id);
        var original=Wearing(row);
        var desired=w.Order[to].Items;
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        reason="请检查装扮的期限和穿戴状态。";
        if (original.Any(x=>!Live(x,now)) || original.Select(x=>x.Part).Distinct().Count()!=original.Length ||
            !AvatarRowsIntact(row,"avatar_inventory",GetAvatarInventory(row).Count,6) ||
            !AvatarRowsIntact(row,"worn_avatars",GetWornAvatars(row).Count,5)) return null;

        var available=desired.Where(x=>Available(row,original,x,now)).ToArray();
        if (available.Length!=desired.Length)
        {
            // Never partially strip the current outfit on a stale selection. First retire
            // broken references only and refresh the preview for the user's next selection.
            w.Order[to]=w.Order[to] with {Items=available};
            reason="预设里的部分装扮已变更或到期，已更新预览。请确认后再应用。";
            var trimmed=CommitCharacterState(row,PutWindows(row.StateJson,w));
            return trimmed==null ? null : new(trimmed,[],false);
        }

        reason="请检查装扮背包空位、物品锁和穿戴条件，当前装扮已保留。";
        var changed=new List<int>();
        var saved=original.ToArray();
        var next=row;
        // Fitting items first frees as many bag positions as possible before unequipping.
        foreach (var part in desired.Select(i=>i.Part).Concat(original.Select(i=>i.Part)).Distinct())
        {
            var incoming=desired.FirstOrDefault(x=>x.Part==part);
            var outgoing=original.FirstOrDefault(x=>x.Part==part);
            if (incoming!=null && outgoing!=null && MatchesPiece(incoming,outgoing))
            {
                if (incoming.Copy!=outgoing.Copy) changed.Add(ActorSlotForEquipSlot(part));
                continue;
            }
            var actor=checked((ushort)ActorSlotForEquipSlot(part));
            var root=JsonNode.Parse(next.StateJson)!.AsObject();
            if (AvatarCraftLocked(root,WornTint+part)) return null;
            AvatarMove? move;
            if (incoming!=null)
            {
                int bagSlot=InBag(next,incoming);
                if (bagSlot is <0 or >511 || AvatarCraftLocked(root,bagSlot)) return null;
                move=PlanAvatarMove(next,1,(ushort)bagSlot,incoming.Item,3,actor,outgoing?.Item??0,1);
            }
            else
            {
                if (outgoing==null) return null;
                move=PlanAvatarMove(next,3,actor,outgoing.Item,1,ushort.MaxValue,0,1);
            }
            if (move==null || move.Changed.Any(n=>AvatarCraftLocked(root,n))) return null;
            next=move.Row;
            if (outgoing!=null && outgoing.Started==0)
            {
                var returned=GetAvatarInventory(next).FirstOrDefault(x=>
                    move.Changed.Contains(x.Slot) && x.ItemId==outgoing.Item);
                if (returned.ItemId!=outgoing.Item) return null;
                saved[Array.IndexOf(original,outgoing)]=outgoing with {Started=returned.PurchasedAt};
            }
            changed.Add(actor);
        }

        // A clear avatar must use the chosen preset's source, not the item it just replaced.
        var looks=new Dictionary<int,AvatarCopy>();
        foreach (var item in desired)
            if (HasCopySource(next,item,now)) looks[item.Part]=item.Copy!;
        var state=JsonNode.Parse(next.StateJson)!.AsObject();
        if (looks.Count==0) state.Remove(CopyKey);
        else state[CopyKey]=JsonSerializer.SerializeToNode(looks);
        w.Order[from]=w.Order[from] with {Items=saved};
        w.Order[to]=w.Order[to] with {Items=[]};
        next=next with {StateJson=PutWindows(state.ToJsonString(),w with {Active=id})};
        var wearing=Wearing(next);
        long finalTime=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (wearing.Length!=desired.Length || !WardrobeTotals(row).SequenceEqual(WardrobeTotals(next)) ||
            saved.Any(x=>!Available(next,wearing,x,finalTime)) ||
            desired.Any(x=>!Live(x,finalTime) || !wearing.Any(y=>MatchesPiece(x,y))) ||
            ReadWindows(next)?.Active!=id) return null;

        var result=CommitCharacterState(row,next.StateJson);
        return result==null ? null : new(result,changed.ToArray(),true);
    }

    private static void WriteWindow(List<byte> data,Window window,CharRow? row,PieceRef[] wearing,long now,bool current)
    {
        data.Add(window.Id);
        var name=Encoding.GetEncoding(54936).GetBytes(window.Name);
        Wire.PutI32(data,name.Length);
        data.AddRange(name);
        var entries=current ? wearing : window.Items;
        int countAt=data.Count;
        data.Add(0);
        if (row==null) return;
        var tints=AvatarTints(row);
        var used=new HashSet<int>();
        foreach (var item in entries)
        {
            int actor=ActorSlotForEquipSlot(item.Part);
            if (actor is <0 or >11 || !used.Add(actor) || !Live(item,now) ||
                !current && !Available(row,wearing,item,now)) continue;
            data[countAt]++;
            var look=HasCopySource(row,item,now) ? item.Copy : null;
            ushort color=item.Tint;
            if (look!=null)
            {
                var source=GetAvatarInventory(row).First(x=>x.ItemId==look.Source && x.Period==look.Period &&
                    x.PurchasedAt==look.Started && x.Count>0);
                var tint=tints.GetValueOrDefault(source.Slot);
                color=tint?.Item==look.Source ? tint.Color : (ushort)0;
            }
            if (color==0) color=FixedPackageAvatars.HairColor(look?.Source??item.Item);

            // 012B100F..1068 / 012B15B0..1609. 03533BB1..3BF7 places the three IDs
            // and color at the same actor offsets as 0336582E..595B in the N2 decoder.
            data.Add((byte)actor);
            Wire.PutU32(data,item.Item);
            Wire.PutU32(data,look?.Source??0);
            Wire.PutU16(data,actor<=7 ? color : (ushort)0);
            Wire.PutU16(data,0);
            Wire.PutU32(data,look?.Source??0);
            // Display sockets only on the real gear part. Actor 11 only mirrors a look.
        if (actor==8 ? item.ModelSockets : actor==TwinAvatarPart(item.Item))
            {
                Wire.PutU16(data,0xffef);
                Wire.PutU32(data,(uint)item.Sockets);
                Wire.PutU16(data,0xffef);
                Wire.PutU32(data,(uint)(item.Sockets>>32));
                data.AddRange(new byte[18]);
            }
            else data.AddRange(new byte[30]);
        }
    }

    internal static byte[] AvatarWindows1585(CharRow? row)
    {
        var w=row==null ? BaseWindows() : ReadWindows(row)??BaseWindows();
        var data=new List<byte>{w.Active,(byte)w.Order.Length};
        var wearing=row==null ? Array.Empty<PieceRef>() : Wearing(row);
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var window in w.Order)
            WriteWindow(data,window,row,wearing,now,window.Id==w.Active);
        return data.ToArray();
    }

    internal static byte[] ActiveWindow1587(CharRow row)
    {
        var w=ReadWindows(row)??BaseWindows();
        var data=new List<byte>();
        WriteWindow(data,w.Order.Single(x=>x.Id==w.Active),row,Wearing(row),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),true);
        return data.ToArray();
    }

    internal static string? DecodeWindowName(byte[] body)
    {
        if (body.Length is <5 or >37 || BitConverter.ToInt32(body,1)!=body.Length-5) return null;
        try
        {
            var codec=Encoding.GetEncoding(54936,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
            string name=codec.GetString(body,5,body.Length-5);
            return WindowName(name) && codec.GetBytes(name).AsSpan().SequenceEqual(body.AsSpan(5)) ? name : null;
        }
        catch (DecoderFallbackException) { return null; }
        catch (EncoderFallbackException) { return null; }
    }
}

public sealed partial class GameServer
{
    private async Task ExpandAvatarWindowAsync(Stream stream,GameSession s,byte[] body)
    {
        ushort slot=BitConverter.ToUInt16(body,0);
        string reason="请在城镇使用装扮预设橱窗扩展券。";
        var before=s.Selected;
        var result=before!=null && CurrentPlayer(s) && s.Phase=="Town" && body[2]==0 &&
            BitConverter.ToUInt32(body,3)==0 && BitConverter.ToUInt32(body,7)==220 &&
            BitConverter.ToUInt32(body,11)==0 && BitConverter.ToUInt32(body,15)==0 &&
            !GoodsReplay(s,before.Id,507,body) ? _store.ExpandAvatarWindow(before,slot,out reason) : null;
        if (result==null)
        {
            await SendTicket507FailAsync(stream,s,slot,220);
            if (CurrentPlayer(s)) await ActivityFeedbackAsync(stream,s,reason+" 扩展券已保留。");
            return;
        }
        GoodsReplay(s,result.Id,507,body,true);
        ApplyTicketRow(s,result);
        await SendAsync(stream,s,0,1585,CharStore.AvatarWindows1585(result),"expanded-windows1585");
        await SendAsync(stream,s,1,507,[1,..body.AsSpan(0,2),0,220,0,0,0],"window-ticket507");
        await SendQuestInventoryChangesAsync(stream,s,before!,result);
    }

    private async Task HandleAvatarWindowAsync(Stream stream,GameSession s,ushort op,byte[] body)
    {
        string reason="请在城镇选择已开启的装扮预设。";
        CharRow? result=null;
        CharStore.AppliedWindow? applied=null;
        if (s.Phase=="Town" && CurrentPlayer(s) && s.Selected is {} row &&
            !GoodsReplay(s,row.Id,op,body))
        {
            if (op==1585 && CharStore.DecodeWindowName(body) is {} name)
                result=_store.EditAvatarWindow(row,body[0],name,0);
            else if (op==1587 && body.Length==2)
                result=_store.EditAvatarWindow(row,body[0],null,body[1]);
            else if (op==1586 && body.Length==1)
            {
                applied=_store.ApplyAvatarWindow(row,body[0],out reason);
                result=applied?.Row;
            }
        }

        if (result!=null)
        {
            GoodsReplay(s,result.Id,op,body,true);
            ApplyTicketRow(s,result);
        }
        if (result==null || applied is {Switched:false})
        {
            await SendAsync(stream,s,1,op,Packets.Fail(3),"window-rejected");
            if (CurrentPlayer(s))
            {
                await SendAsync(stream,s,0,1585,CharStore.AvatarWindows1585(s.Selected),"window-restored1585");
                if (op==1586) await ActivityFeedbackAsync(stream,s,reason);
            }
            return;
        }

        await SendAsync(stream,s,1,op,[1,..body],"window-updated");
        if (applied==null) return;
        if (applied.Actors.Length!=0)
        {
            DiscardChangedBeast(s);
            await SendAvatarInventoryAsync(stream,s);
            await SendAsync(stream,s,0,2,UserInfo637For(s,2),"window-appearance2");
            await SendAsync(stream,s,0,2,TownUserInfo549For(s),"window-stats2");
            var equipped=CharStore.GetEquipment(result);
            foreach (int actor in applied.Actors)
            {
                int part=CharStore.InternalSlotForActorSlot(actor);
                var item=equipped.FirstOrDefault(x=>x.EquipSlot==part).ItemId;
                var worn=Packets.WornUpdate14(actor,part,item,owner:result);
                await SendAsync(stream,s,0,14,worn,"window-worn14");
            }
            await SendAsync(stream,s,0,1617,Packets.AvatarStyles1617(result),"window-styles1617");
            await NotifyBeastPeersAsync(s);
        }
        await SendAsync(stream,s,0,1585,CharStore.AvatarWindows1585(result),"window-applied1585");
    }
}
