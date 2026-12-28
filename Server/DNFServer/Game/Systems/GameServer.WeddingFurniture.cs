using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using WeddingLayout = System.Collections.Generic.Dictionary<ushort,uint>;
using WeddingCabinet = System.Collections.Generic.Dictionary<ushort,(uint Item,int Count)>;

namespace FreshRoot;

public sealed partial class CharStore
{
    // Shop 1206, itemshop/chn_mago.shp, 75 [couple room item] entries.
    private static int DecorPrice(uint item) => item switch
    {
        10002698 => 10,
        >=10002688 and <=10002691 or 10002715 or >=10002770 and <=10002777 or 10002788 or 10002789 => 15,
        10002694 or 10002695 or 10002726 => 20,
        10002712 => 25,
        10002685 or 10002697 or 10002711 or 10002716 or 10002720 or 10002778 or 10002779 or
            10002782 or 10002783 or 10002786 or 10002799 => 30,
        10002686 or 10002687 or 10002692 or 10002699 or 10002713 or 10002717 or 10002769 or 10002787 => 50,
        10002684 or 10002794 or 10002795 => 80,
        >=10002701 and <=10002710 or 10002714 or >=10002721 and <=10002723 or 10002780 or
            10002781 or 10002784 or 10002785 or >=10002790 and <=10002793 or 10002797 or
            10002798 or >=10002800 and <=10002802 => 100,
        10002724 => 150,
        10002693 or 10002696 or 10002718 or 10002719 or 10002725 => 200,
        _ => 0
    };

    private static WeddingCabinet ReadCabinet(JsonObject root)
    {
        var items=new WeddingCabinet();
        if (!root.ContainsKey("wedding_cabinet")) return items;
        if (root["wedding_cabinet"] is not JsonArray rows || rows.Count>40) return null;
        foreach (var row in rows)
        {
            if (row is not JsonArray r || r.Count!=3 ||
                r[0] is not JsonValue a || !a.TryGetValue<ushort>(out var slot) || slot>=40 ||
                r[1] is not JsonValue b || !b.TryGetValue<uint>(out var item) || DecorPrice(item)==0 ||
                r[2] is not JsonValue c || !c.TryGetValue<int>(out var count) || count<=0 ||
                !items.TryAdd(slot,(item,count))) return null;
        }
        return items;
    }

    internal WeddingCabinet WeddingFurniture(CharRow row)
    {
        if (!WeddingMarried(row) || WeddingPartner(row) is not {} partner) return null;
        var own=ReadCabinet(JsonNode.Parse(row.StateJson)!.AsObject());
        var other=ReadCabinet(JsonNode.Parse(partner.StateJson)!.AsObject());
        return own!=null && other!=null && own.Count==other.Count &&
            own.All(pair=>other.TryGetValue(pair.Key,out var value) && pair.Value==value) ? own : null;
    }

    // decoration/coupleroomiteminfo.etc: first field of each position tuple only.
    private static bool WeddingPosition(uint item,ushort slot) => item switch
    {
        10002797 or 10002798 => slot is 0,
        10002799 or 10002800 or 10002801 => slot is 1,
        10002802 or 10002684 => slot is 25 or 26 or 27,
        10002685 or 10002686 or 10002687 => slot is 25,
        10002711 or 10002782 or 10002783 or 10002710 or 10002780 or 10002781 => slot is 3 or 14 or 15,
        10002699 or 10002698 or 10002697 or 10002778 or 10002779 => slot is 2 or 4 or 5,
        10002714 or 10002784 or 10002785 or 10002721 or 10002790 or 10002791 or 10002722 or 10002792 or 10002793 => slot is 6 or 7,
        10002715 or 10002787 or 10002717 or 10002712 or 10002713 or 10002786 => slot is 6 or 7 or 8 or 9,
        10002788 or 10002716 => slot is 26 or 27,
        10002789 or 10002718 or 10002719 or 10002723 or 10002724 or 10002794 or 10002795 or 10002708 or 10002693 or 10002694 or 10002705 or 10002706 or 10002707 => slot is 10 or 12 or 13,
        10002720 => slot is 12 or 13,
        10002701 or 10002702 or 10002703 or 10002704 or 10002709 or 10002769 => slot is 16 or 17 or 18 or 19 or 20 or 21 or 22 or 23,
        10002695 or 10002696 or 10002725 or 10002726 or 10002692 => slot is 19 or 20 or 21,
        10002688 or 10002770 or 10002771 or 10002689 or 10002772 or 10002773 or 10002690 or 10002774 or 10002775 or 10002691 or 10002776 or 10002777 => slot is 16 or 17 or 18 or 19 or 20 or 22 or 23,
        _ => false
    };

    private static WeddingLayout ReadWeddingLayout(JsonObject root)
    {
        var result=new WeddingLayout();
        if (!root.ContainsKey("wedding_placed")) return result;
        if (root["wedding_placed"] is not JsonArray rows || rows.Count>28) return null;
        foreach (var entry in rows)
            if (entry is not JsonArray r || r.Count!=2 ||
                r[0] is not JsonValue a || !a.TryGetValue<ushort>(out var slot) ||
                r[1] is not JsonValue b || !b.TryGetValue<uint>(out var item) ||
                !WeddingPosition(item,slot) || !result.TryAdd(slot,item)) return null;
        return result;
    }

    internal WeddingLayout WeddingPlaced(CharRow row)
    {
        if (!WeddingMarried(row) || WeddingPartner(row) is not {} partner) return null;
        var root=JsonNode.Parse(row.StateJson)!.AsObject();
        var other=JsonNode.Parse(partner.StateJson)!.AsObject();
        return JsonNode.DeepEquals(root["wedding_placed"],other["wedding_placed"])
            ? ReadWeddingLayout(root) : null;
    }

    private CharRow SaveWeddingCabinet(CharRow row,CharRow partner,WeddingCabinet items,int debit,WeddingLayout layout=null)
    {
        var root=JsonNode.Parse(row.StateJson)!.AsObject();
        var other=JsonNode.Parse(partner.StateJson)!.AsObject();
        if (!ReadWeddingBalance(root,out int points) || debit<0 || debit>points) return null;
        // Verify both snapshots before writing. Never overwrite the other character's progress.
        var a=ReadCabinet(root);
        var b=ReadCabinet(other);
        if (a==null || b==null || a.Count!=b.Count ||
            a.Any(p=>!b.TryGetValue(p.Key,out var value) || value!=p.Value)) return null;
        if (!JsonNode.DeepEquals(root["wedding_placed"],other["wedding_placed"]) ||
            ReadWeddingLayout(root)==null || ReadWeddingLayout(other)==null) return null;
        if (layout!=null)
        {
            var placed=new JsonArray();
            foreach (var (pos,item) in layout.OrderBy(p=>p.Key))
                placed.Add(new JsonArray(pos,item));
            root["wedding_placed"]=placed;
            other["wedding_placed"]=placed.DeepClone();
        }
        if (debit>0) root["wedding_points"]=points-debit;
        var rows=new JsonArray();
        foreach (var (slot,value) in items.OrderBy(p=>p.Key))
            rows.Add(new JsonArray(slot,value.Item,value.Count));
        root["wedding_cabinet"]=rows;
        other["wedding_cabinet"]=rows.DeepClone();
        var saved=row with {StateJson=root.ToJsonString()};
        var shared=partner with {StateJson=other.ToJsonString()};
        return SaveMiangParty([row,partner],[saved,shared]) ? saved : null;
    }

    internal NpcBuyResult BuyWeddingDecor(CharRow row,uint item,uint qty,out string reason)
    {
        int price=DecorPrice(item);
        reason="请核对装饰物、数量和心意点余额，未扣款。";
        if (!WeddingMarried(row) || price<=0 || qty==0 || (long)price*qty>WeddingPoints(row) ||
            WeddingPartner(row) is not {} partner) return null;
        var items=ReadCabinet(JsonNode.Parse(row.StateJson)!.AsObject());
        if (items==null) return null;
        int slot=items.Where(p=>p.Value.Item==item).Select(p=>(int)p.Key).DefaultIfEmpty(-1).First();
        if (slot<0) slot=Enumerable.Range(0,40).FirstOrDefault(i=>!items.ContainsKey((ushort)i),-1);
        reason="婚房保管箱已满或记录不一致，未扣心意点。";
        if (slot<0) return null;
        int prior=items.GetValueOrDefault((ushort)slot).Count;
        if ((long)prior+qty>int.MaxValue) return null;
        int count=prior+(int)qty;
        items[(ushort)slot]=(item,count);
        var saved=SaveWeddingCabinet(row,partner,items,checked(price*(int)qty));
        return saved==null ? null : new(saved,slot,item,count);
    }

    // 0447C9ED: the normal delete dialog routes container 31 to its own C1041.
    // Only cabinet stacks can be discarded. Never touch placed decor or the bag.
    internal CharRow DiscardWeddingDecor(CharRow row,ushort slot,uint item,int count)
    {
        if (slot>=40 || count<=0 || !WeddingMarried(row) || WeddingPartner(row) is not {} partner)
            return null;
        var items=ReadCabinet(JsonNode.Parse(row.StateJson)!.AsObject());
        if (items==null || !items.TryGetValue(slot,out var stack) ||
            stack.Item!=item || stack.Count<count) return null;
        if (stack.Count==count) items.Remove(slot);
        else items[slot]=(item,stack.Count-count);
        return SaveWeddingCabinet(row,partner,items,0);
    }

    internal CharRow MoveWeddingDecor(CharRow row,byte side,ushort from,uint item,
        byte destination,ushort to,uint expected)
    {
        if (side==1 && destination==1) return ReorderWeddingCabinet(row,from,item,to,expected);
        // 02ACC933, 02ACCBDE: both item fields carry the moving item.
        if (item!=expected || !WeddingMarried(row) || WeddingPartner(row) is not {} partner) return null;
        var root=JsonNode.Parse(row.StateJson)!.AsObject();
        if (ReadCabinet(root) is not {} items || ReadWeddingLayout(root) is not {} layout) return null;

        bool PutBack(ushort slot,uint code)
        {
            if (slot>=40) return false;
            var prior=items.GetValueOrDefault(slot);
            if ((prior.Item!=0 && prior.Item!=code) || prior.Count==int.MaxValue) return false;
            items[slot]=(code,prior.Count+1);
            return true;
        }

        if (side==1 && destination==0)
        {
            if (!WeddingPosition(item,to) || !items.TryGetValue(from,out var source) ||
                source.Item!=item || layout.GetValueOrDefault(to)==item) return null;
            if (source.Count==1) items.Remove(from);
            else items[from]=(item,source.Count-1);
            if (layout.TryGetValue(to,out uint previous))
            {
                int target=items.Where(p=>p.Value.Item==previous && p.Value.Count<int.MaxValue)
                    .Select(p=>(int)p.Key).DefaultIfEmpty(-1).First();
                if (target<0) target=Enumerable.Range(0,40).FirstOrDefault(p=>!items.ContainsKey((ushort)p),-1);
                if (target<0 || !PutBack((ushort)target,previous)) return null;
            }
            layout[to]=item;
        }
        else if (side==0 && destination==1)
        {
            if (!layout.TryGetValue(from,out var existing) || existing!=item || !PutBack(to,item)) return null;
            layout.Remove(from);
        }
        else return null;
        return SaveWeddingCabinet(row,partner,items,0,layout);
    }

    internal CharRow ReorderWeddingCabinet(CharRow row,ushort from,uint source,ushort to,uint expected)
    {
        if (!WeddingMarried(row) || WeddingPartner(row) is not {} partner || from>=40 || to>=40 ||
            from==to || DecorPrice(source)==0) return null;
        var items=ReadCabinet(JsonNode.Parse(row.StateJson)!.AsObject());
        if (items==null || !items.TryGetValue(from,out var first) || first.Item!=source ||
            items.GetValueOrDefault(to).Item!=expected) return null;
        if (items.TryGetValue(to,out var second)) items[from]=second;
        else items.Remove(from);
        items[to]=first;
        return SaveWeddingCabinet(row,partner,items,0);
    }
}

public sealed partial class GameServer
{
    private async Task SendWeddingLayoutAsync(Stream stream,GameSession s,bool changeCharacter=false)
    {
        if (s.Selected is not {} row) return;
        var placed=_store.WeddingPlaced(row);
        // N999 sets each listed position. N1002 removes the old character's positions.
        if (changeCharacter)
        {
            var clear=new List<byte>();
            Wire.PutU32(clear,28);
            for (ushort i=0;i<28;i++)
            {
                clear.Add(0);
                Wire.PutU32(clear,0);
                Wire.PutU16(clear,i);
                Wire.PutU32(clear,0);
            }
            await SendAsync(stream,s,0,1002,clear.ToArray(),"wedding-clear-layout1002");
        }
        var info=new List<byte>();
        Wire.PutU32(info,(uint)(placed?.Count??0));
        if (placed!=null)
            foreach (var (slot,item) in placed.OrderBy(p=>p.Key))
            {
                Wire.PutU16(info,slot);
                Wire.PutU32(info,item);
            }
        info.AddRange(_store.WeddingTreeInfo(row,DateTimeOffset.UtcNow));
        await SendAsync(stream,s,0,999,info.ToArray(),"wedding-room999");
    }

    private async Task SendWeddingFurnitureAsync(Stream stream,GameSession s)
    {
        if (!WeddingAccess(s) || s.Town!=WeddingCN.Home || s.Area!=0 ||
            _store.WeddingFurniture(s.Selected) is not {} items) return;
        await SendWeddingLayoutAsync(stream,s);
        var rows=new List<byte>();
        Wire.PutU32(rows,(uint)items.Count);
        foreach (var (slot,value) in items.OrderBy(p=>p.Key))
        {
            Wire.PutU16(rows,slot);
            Wire.PutU32(rows,value.Item);
            Wire.PutU32(rows,(uint)value.Count);
        }
        Wire.PutU32(rows,0); // 02AC9D20 reads one reserved trailing dword.
        await SendAsync(stream,s,0,1000,rows.ToArray(),"wedding-cabinet1000");
    }

    private async Task WeddingCabinetAsync(Stream stream,GameSession s,ushort op,byte[] body)
    {
        string message="请在自己的婚房中打开物品保管箱。";
        if (WeddingAccess(s) && s.Town==WeddingCN.Home && s.Area==0 && s.PartyId==0 && s.Selected is {} row)
        {
            if (op==1039 && body.Length==14 && body[13]<=1 && _store.WeddingFurniture(row)!=null)
            {
                if (body[13]==0) await SendWeddingFurnitureAsync(stream,s);
                await SendAsync(stream,s,1,op,new byte[]{1,0,0,0,0,body[13]},"wedding-cabinet1039");
                return;
            }
            if (op==1041 && body.Length==23)
            {
                // 02AC838E-02AC83BE: slot, catalog id and requested quantity.
                byte[] key=body.AsSpan(13,10).ToArray();
                message="请确认婚房保管箱中的装饰物和丢弃数量，物品已保留。";
                if (GoodsReplay(s,row.Id,op,key))
                    message="这次丢弃已处理，请检查婚房保管箱。";
                else if (_store.DiscardWeddingDecor(row,BitConverter.ToUInt16(key,0),
                    BitConverter.ToUInt32(key,2),BitConverter.ToInt32(key,6)) is {} saved)
                {
                    GoodsReplay(s,row.Id,op,key,true);
                    ApplyTicketRow(s,saved);
                    // 02AC8980 only unlocks input. Publish authoritative contents through N1000.
                    await SendAsync(stream,s,1,op,new byte[]{1},"wedding-cabinet1041");
                    await SendWeddingFurnitureAsync(stream,s);
                    return;
                }
            }
            if (op==1040 && body.Length==27)
            {
                message="装饰位置或物品已变化，请检查可摆位置和保管箱空格。";
                byte[] key=body.AsSpan(13,14).ToArray();
                ushort from=BitConverter.ToUInt16(body,14),to=BitConverter.ToUInt16(body,21);
                uint item=BitConverter.ToUInt32(body,16);
                if (!GoodsReplay(s,row.Id,op,key) && _store.MoveWeddingDecor(row,
                    body[13],from,item,body[20],to,BitConverter.ToUInt32(body,23)) is {} saved)
                {
                    GoodsReplay(s,row.Id,op,key,true);
                    ApplyTicketRow(s,saved);
                    await SendAsync(stream,s,1,op,new byte[]{1,0,0,0,0},"wedding-cabinet1040");
                    if (body[13]==0 || body[20]==0)
                    {
                        var delta=new List<byte>();
                        Wire.PutU32(delta,1);
                        delta.Add(0);
                        Wire.PutU32(delta,item);
                        Wire.PutU16(delta,body[13]==0?from:to);
                        Wire.PutU32(delta,body[13]==0?0u:1u);
                        await SendAsync(stream,s,0,1002,delta.ToArray(),"wedding-layout1002");
                    }
                    await SendWeddingFurnitureAsync(stream,s);
                    return;
                }
            }
        }
        await SendAsync(stream,s,1,op,Packets.Fail(20),"wedding-cabinet-denied");
        if (CurrentPlayer(s)) await ActivityFeedbackAsync(stream,s,message);
    }
}
