#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    // NPC 20010 is at (691,193). The gift box is also accessible to
    // the couple from their own wedding window after leaving the church.
    private bool CanReadWeddingBook(GameSession s,Ceremony visit)
    {
        if (!WeddingLobby(s) || s.Selected is not {} viewer) return false;
        var b=visit.Book;
        if (!IsChurch(s)) return b.Participant(viewer.Id);
        return s.Area==b.Area && b.Channel==ChannelOp1For(s)[9] &&
            Math.Abs((long)s.X-691)<=150 && Math.Abs((long)s.Y-193)<=100 &&
            (b.Participant(viewer.Id) || b.Guest(viewer) is {Gift:>0});
    }

    private bool PostWeddingNote(GameSession s,Ceremony visit,string text)
    {
        if (!CanReadWeddingBook(s,visit) || s.Selected is not {} row || string.IsNullOrWhiteSpace(text) ||
            text.Any(char.IsControl) || Encoding.GetEncoding(54936).GetByteCount(text)>254 ||
            !WeddingName(new byte[30],0,row.Name)) return false;
        var b=visit.Book;
        if (b.Next==int.MaxValue || b.Notes.Length>=200 ||
            b.Notes.Any(n=>n.Sender==row.Id && n.Text==text)) return false;
        var note=new CharStore.WeddingNote(b.Next,row.Id,row.Name,text,checked((int)HallNow()));
        return SaveCeremony(s,visit,b with {Notes=[..b.Notes,note],Next=b.Next+1});
    }

    private static byte[]? WeddingMessages(CharStore.WeddingHall book)
    {
        using var buffer=new MemoryStream();
        using var writer=new BinaryWriter(buffer);
        writer.Write((byte)1);
        writer.Write(0);
        writer.Write(book.Id);
        writer.Write(book.Notes.Length);
        foreach (var n in book.Notes)
        {
            var name=new byte[30];
            if (!WeddingName(name,0,n.Name)) return null;
            writer.Write(n.Id);
            writer.Write(name);
            writer.Write(0); // +34 is copied but its meaning is not established.
            if(!NativeSocialText.Write(writer,n.Text,254)) return null;
        }
        return buffer.ToArray();
    }

    private async Task WeddingHallPacketAsync(Stream stream,GameSession s,ushort op,byte[] body)
    {
        if(op==1028)
        {
            await WeddingMoneyAsync(stream,s,body);
            return;
        }
        if(op==1032)
        {
            await WeddingInviteAsync(stream,s,body);
            return;
        }
        int id=op==1034 && body.Length>=8 ? BitConverter.ToInt32(body,0) :
            op==1036 && body.Length==18 || (op==1033 || op==1035) && body.Length==22
                ? BitConverter.ToInt32(body,13) : 0;
        var visit=ReadCeremony(s,id,op==1033);
        byte[] reply=Packets.Fail(20);
        if (visit!=null && s.Selected is {} viewer)
        {
            var b=visit.Book;
            if(op==1033)
            {
                // The guest branch writes a one-byte area into the dword field.
                // Both paths require the actual area bound to the reservation.
                if (body[21]<=1 && BitConverter.ToInt32(body,17)==b.Area &&
                    await EnterWeddingChurchAsync(stream,s,visit,body[21]==1,true)) return;
            }
            else if(CanReadWeddingBook(s,visit))
            {
                byte remote=(byte)(IsChurch(s)?0:1);
                if(op==1034)
                {
                    int at=4;
                    if(NativeSocialText.Read(body,ref at,254,out string note) && at==body.Length &&
                        PostWeddingNote(s,visit,note)) reply=[1,0,0,0,0];
                }
                else if(op==1035 && body[21]==remote && b.Participant(viewer.Id))
                {
                    int key=BitConverter.ToInt32(body,17);
                    var keep=b.Notes.Where(n=>n.Id!=key).ToArray();
                    if(keep.Length==b.Notes.Length-1 && SaveCeremony(s,visit,b with {Notes=keep}))
                        reply=[1,0,0,0,0,..BitConverter.GetBytes(key)];
                }
                else if(op==1036 && body[17]==remote)
                    reply=WeddingMessages(b)??reply;
            }
        }
        await SendAsync(stream,s,1,op,reply,"wedding-hall");
        if (reply[0]==0 && op==1033 && CurrentPlayer(s) && s.Phase=="Town")
            await ActivityFeedbackAsync(stream,s,"请核对本场请柬、礼金、频道、开场时间和背包空间。未扣除金币。");
    }
}
