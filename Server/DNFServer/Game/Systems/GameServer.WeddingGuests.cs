#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FreshRoot;

public sealed partial class CharStore
{
    internal sealed record WeddingGuest(int Id,string Name,long Invited,int Gift=0,string Blessing="");
    internal sealed record WeddingNote(int Id,int Sender,string Name,string Text,int Time);
    internal sealed record WeddingHall(int Id,int Other,long Start,int Tier,int Channel,int Area,
        WeddingGuest[] Guests,WeddingNote[] Notes,int Next=1)
    {
        internal bool Participant(int who) => Id==who || Other==who;
        internal WeddingGuest? Guest(CharRow who) =>
            Guests.FirstOrDefault(g=>g.Id==who.Id && g.Name==who.Name);
        internal bool Open(long now) => Start-now>=WeddingTableCN.NoticeSeconds;
    }

    internal static WeddingHall? WeddingBooking(CharRow row)
    {
        if (WeddingOf(row) is not {State:3 or 4,Initiator:true,Start:>0} bond) return null;
        try
        {
            var hall=JsonNode.Parse(row.StateJson)?["wedding_guests"]?.Deserialize<WeddingHall>();
            if (hall is not {Area:>=8 and <=37,Channel:>0,Guests:not null,Notes:not null,Next:>0} ||
                hall.Id!=row.Id || hall.Other!=bond.Other || hall.Tier!=bond.Tier || hall.Start!=bond.Start ||
                hall.Guests.Any(g=>g==null || hall.Participant(g.Id) || g.Id<=0 || string.IsNullOrEmpty(g.Name)) ||
                hall.Guests.Select(g=>g.Id).Distinct().Count()!=hall.Guests.Length ||
                hall.Notes.Any(n=>n==null || n.Id<=0 || n.Id>=hall.Next || n.Name==null || n.Text==null)) return null;
            return hall;
        }
        catch (JsonException) { return null; }
    }

    internal static bool WeddingHasGuestMoney(CharRow owner,CharRow other)
    {
        var first=WeddingOf(owner)?.Initiator==true ? owner : other;
        if (JsonNode.Parse(first.StateJson)?["wedding_guests"]==null) return false;
        return WeddingBooking(first) is not {} hall || hall.Guests.Any(g=>g.Gift!=0);
    }

    internal static bool WeddingGuestSpace(CharRow row)
    {
        int end=96+Math.Min(24,(int)GetExpansionExtraSlots(row));
        var used=GetInventory(row).Select(i=>i.Slot).ToHashSet();
        return Enumerable.Range(3,6).Concat(Enumerable.Range(65,end-64))
            .Where(slot=>!used.Contains(slot) && !LockedInBag(row,slot)).Take(2).Count()==2;
    }

    // The roster belongs to the same three-party transaction as a future gift.
    // Compare the two sides even when the initiating spouse is not logged in.
    internal bool SaveWeddingBook(CharRow host,CharRow partner,CharRow viewer,WeddingHall hall,out CharRow current)
    {
        current=viewer;
        if (viewer.AccountId!=host.AccountId || !WeddingPair(host,partner) ||
            WeddingOf(host) is not {State:3 or 4,Initiator:true} ||
            (viewer.Id==host.Id && viewer!=host || viewer.Id==partner.Id && viewer!=partner)) return false;
        var root=JsonNode.Parse(host.StateJson)!.AsObject();
        if (root["wedding_guests"]!=null && WeddingBooking(host)==null) return false;
        root["wedding_guests"]=JsonSerializer.SerializeToNode(hall);
        var next=host with {StateJson=root.ToJsonString()};
        if (WeddingBooking(next)==null || !SaveMiangParty([host,partner],[next,partner])) return false;
        if (viewer.Id==host.Id) current=next;
        return true;
    }
}
