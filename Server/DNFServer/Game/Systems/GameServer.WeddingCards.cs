#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    // CN100 weddingsystem.etc ceremony column 4. Each delivered card
    // occupies one seat, shared by the two characters in this ceremony.
    private static ushort WeddingCardsLeft(CharStore.WeddingHall value) =>
        (ushort)Math.Max(0,10*(value.Tier+1)-value.Guests.Length);

    private async Task PublishWeddingReservationAsync(Stream stream,GameSession s)
    {
        if(!WeddingLobby(s) || s.Selected is not {} row ||
            CharStore.WeddingOf(row) is not {State:3,Start:>0} bond ||
            bond.Start<HallNow()-WeddingTableCN.NoticeSeconds ||
            ReadCeremony(s,bond.Id,true) is not {} visit) return;
        var b=visit.Book;
        if(!b.Participant(row.Id) || b.Start>int.MaxValue) return;
        var data=new byte[79];
        BitConverter.GetBytes(b.Id).CopyTo(data,0);
        BitConverter.GetBytes(b.Area).CopyTo(data,4);
        BitConverter.GetBytes((int)b.Start).CopyTo(data,8);
        BitConverter.GetBytes(b.Channel).CopyTo(data,12);
        data[16]=(byte)b.Tier;
        if(!WeddingName(data,17,visit.Host.Name) || !WeddingName(data,47,visit.Partner.Name)) return;
        BitConverter.GetBytes(WeddingCardsLeft(b)).CopyTo(data,77);
        if(visit.Created && !SaveCeremony(s,visit,b)) return;
        await SendAsync(stream,s,0,995,data,"wedding-reservation995");
    }

    private async Task WeddingInviteAsync(Stream stream,GameSession s,byte[] body)
    {
        // Both reply paths consume a dword. Success then consumes a ushort.
        byte[] reply=[0,..BitConverter.GetBytes(-1)];
        if(WeddingLobby(s) && body.Length==21 && s.Selected is {} row &&
            !GoodsReplay(s,row.Id,1032,body) && CharStore.WeddingOf(row) is {State:3} bond &&
            ReadCeremony(s,bond.Id) is {} visit && visit.Book is {} book &&
            book.Open(HallNow()) && book.Participant(row.Id) &&
            book.Channel==ChannelOp1For(s)[9] && WeddingCardsLeft(book)>0)
        {
            var pool=_store.ListCharacters(row.AccountId).Where(g=>g.AccountId==row.AccountId &&
                !book.Participant(g.Id) && g.Level>=17 && !IsOnline(g.Id) &&
                !book.Guests.Any(old=>old.Id==g.Id)).ToArray();
            CharRow? target=null;
            // C1032 +13=1 has seven zero bytes after it. For directed
            // invitations, never resolve an unrelated live UID as an alt.
            if(body[13]==1 && body.Skip(14).All(x=>x==0) && pool.Length!=0)
                target=pool[Random.Shared.Next(pool.Length)];
            else if(body[13]==0 && BitConverter.ToUInt16(body,18)==0)
                target=pool.FirstOrDefault(g=>g.Id==BitConverter.ToInt32(body,14));
            if(target!=null)
            {
                var sent=book with {Guests=[..book.Guests,new(target.Id,target.Name,HallNow())]};
                if(SaveCeremony(s,visit,sent))
                {
                    GoodsReplay(s,row.Id,1032,body,true);
                    reply=[1,0,0,0,0,..BitConverter.GetBytes(WeddingCardsLeft(sent))];
                }
            }
        }
        await SendAsync(stream,s,1,1032,reply,"wedding-invite1032");
        if(reply[0]==0 && CurrentPlayer(s) && s.Phase=="Town")
            await ActivityFeedbackAsync(stream,s,"请在预约频道核对剩余请柬和时间。可以在大司祭旁输入“邀请宾客 角色名”，指定同账号的其他角色。");
    }

    private async Task WeddingMoneyAsync(Stream stream,GameSession s,byte[] body)
    {
        // The client consumes a dword even on transport failure. Values -6
        // and -7 use the client's own min/max amount messages.
        byte[] reply=[0,..BitConverter.GetBytes(-1)];
        int at=8;
        string reason="没有可用请柬，未扣金币。";
        if(WeddingLobby(s) && s.Selected is {} guest && body.Length>=12 &&
            NativeSocialText.Read(body,ref at,254,out string text) && at==body.Length &&
            ReadCeremony(s,BitConverter.ToInt32(body,0)) is {} visit &&
            CharStore.WeddingOf(visit.Host)?.State==3 && visit.Book.Start>HallNow() &&
            visit.Book.Channel==ChannelOp1For(s)[9] && visit.Book.Guest(guest) is {} invitation)
        {
            int amount=BitConverter.ToInt32(body,4);
            if(amount<WeddingTableCN.MinGift) reply=[1,..BitConverter.GetBytes(-6)];
            else if(amount>WeddingTableCN.MaxGift) reply=[1,..BitConverter.GetBytes(-7)];
            else if(invitation.Gift!=0)
                reason="本场已经送过礼金，不重复扣款。";
            else if(CharStore.GetGold(guest)<amount) reason="金币不足，未送礼。";
            else
            {
                // [money gift charge] 50 does not specify the unit, rounding,
                // or the two recipients. Do not reserve or spend any funds.
                reason="礼金结算暂未开放，未扣金币。";
            }
        }
        await SendAsync(stream,s,1,1028,reply,"wedding-gift1028");
        if(reply[0]==0 && CurrentPlayer(s) && s.Phase=="Town")
            await ActivityFeedbackAsync(stream,s,reason);
    }
}
