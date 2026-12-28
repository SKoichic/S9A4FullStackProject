#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    private sealed record Ceremony(CharRow Host,CharRow Partner,CharStore.WeddingHall Book,bool Created);
    private static bool IsChurch(GameSession s) => s.Town==39 && s.Area is >=8 and <=37;
    private static string? WeddingAreaDenial(GameSession s,uint town,uint area) =>
        town==39 && area is >=8 and <=38 && !(IsChurch(s) && s.Area==area)
            ? "礼堂需凭本场婚礼资格进入。请在大司祭旁输入“婚礼指引”。" : null;

    private static long HallNow() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private bool WeddingLobby(GameSession s) =>
        CurrentPlayer(s) && s.Phase=="Town" && s.PartyId==0 && s.SpecialRunKind==0 &&
        LoginChannelType(s)==22 && !BladeSongRestricted(s);

    private Ceremony? ReadCeremony(GameSession s,int id,bool create=false)
    {
        if (!WeddingLobby(s) || s.Selected is not {} viewer || id<=0 ||
            _store.FindCharacter(id) is not {} host || host.AccountId!=viewer.AccountId ||
            CharStore.WeddingOf(host) is not {State:3 or 4,Initiator:true,Start:>0} bond ||
            _store.WeddingPartner(host) is not {} partner) return null;
        var hall=CharStore.WeddingBooking(host);
        if (hall!=null) return new(host,partner,hall,false);
        if (!create || (viewer.Id!=host.Id && viewer.Id!=partner.Id) ||
            bond.State!=3 || bond.Start<=HallNow()) return null;
        var occupied=_store.ListCharacters(viewer.AccountId).Select(CharStore.WeddingBooking)
            .Where(book=>book!=null && book.Start>HallNow()).Select(book=>book!.Area).ToHashSet();
        int area=Enumerable.Range(8,30).FirstOrDefault(i=>!occupied.Contains(i));
        if (area==0) return null;
        return new(host,partner,new(host.Id,partner.Id,bond.Start,bond.Tier,ChannelOp1For(s)[9],
            area,[],[]),true);
    }

    private bool SaveCeremony(GameSession s,Ceremony visit,CharStore.WeddingHall book)
    {
        if (s.Selected is not {} viewer || !WeddingLobby(s) ||
            !_store.SaveWeddingBook(visit.Host,visit.Partner,viewer,book,out var current)) return false;
        if (viewer!=current) ApplyTicketRow(s,current);
        return true;
    }

    private static bool WeddingHallWords(GameSession s,byte[] body,out string words)
    {
        words="";
        int at=7;
        if (body.Length<12 || body[0] is not (2 or 3) || s.Phase!="Town" ||
            !NativeSocialText.Read(body,ref at,80,out words) || at!=body.Length) return false;
        if (IsChurch(s)) return words is "离开礼堂" or "婚礼名单" or "查看留言" ||
            words.StartsWith("婚礼留言 ",StringComparison.Ordinal);
        return AtWeddingPriest(s) && (words is "查看请柬" or "进入礼堂" or "婚礼名单" ||
            words.StartsWith("邀请宾客 ",StringComparison.Ordinal));
    }

    private static bool WeddingName(byte[] bytes,int offset,string name)
    {
        var codec=Encoding.GetEncoding(54936,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
        try
        {
            var raw=codec.GetBytes(name);
            if (raw.Length is 0 or >=30 || name.Any(char.IsControl)) return false;
            raw.CopyTo(bytes,offset);
            return true;
        }
        catch (EncoderFallbackException) { return false; }
    }

    private IEnumerable<Ceremony> Invitations(GameSession s,CharRow viewer)
    {
        foreach(var r in _store.ListCharacters(viewer.AccountId))
        {
            if (CharStore.WeddingBooking(r) is not {} hall || hall.Start<=HallNow() ||
                hall.Guest(viewer)==null || ReadCeremony(s,hall.Id) is not {} visit ||
                visit.Book.Guest(viewer)==null || CharStore.WeddingOf(visit.Host)?.State!=3) continue;
            yield return visit;
        }
    }

    // The wedding list reads one fixed 82-byte record per N996. Its key is
    // the relation id, the second field is the town area, not the player id.
    private async Task SendWeddingCardsAsync(Stream stream,GameSession s,bool explain=false)
    {
        if (!WeddingLobby(s) || s.Selected is not {} viewer) return;
        int count=0;
        foreach (var visit in Invitations(s,viewer))
        {
            var b=visit.Book;
            if (b.Start>int.MaxValue || b.Guest(viewer) is not {} guest) continue;
            byte[] card=new byte[82];
            BitConverter.GetBytes(b.Id).CopyTo(card,0);
            BitConverter.GetBytes(b.Area).CopyTo(card,4);
            BitConverter.GetBytes((int)b.Start).CopyTo(card,8);
            BitConverter.GetBytes(b.Channel).CopyTo(card,12);
            card[16]=(byte)b.Tier;
            if (!WeddingName(card,17,visit.Host.Name) || !WeddingName(card,47,visit.Partner.Name)) continue;
            card[77]=(byte)(guest.Gift>0 ? 1 : 0);
            await SendAsync(stream,s,0,996,card,"wedding-card996");
            ++count;
            if (explain) await ActivityTextAsync(stream,s,
                $"请柬 · {visit.Host.Name}和{visit.Partner.Name}，频道 {b.Channel}，还有 {Math.Max(0,b.Start-HallNow())} 秒。"+
                (guest.Gift>0 ? "已送礼。" : "礼金暂未开放，不会扣款。"));
        }
        if (explain && count==0) await ActivityFeedbackAsync(stream,s,"当前没有有效请柬。");
    }

    private async Task WeddingHallChatAsync(Stream stream,GameSession s,string words)
    {
        if (!CurrentPlayer(s) || s.Selected is not {} viewer) return;
        Task Tell(string text)=>ActivityFeedbackAsync(stream,s,"礼堂 · "+text);
        if (IsChurch(s) && words=="离开礼堂")
        {
            await SetWeddingHomeAsync(stream,s,false);
            return;
        }
        if (!WeddingLobby(s)) {await Tell("请在普通频道独自办理。");return;}
        if (words=="查看请柬") {await SendWeddingCardsAsync(stream,s,true);return;}
        int id=CharStore.WeddingOf(viewer)?.Id??0;
        if (IsChurch(s))
        {
            var invited=Invitations(s,viewer).FirstOrDefault(v=>v.Book.Area==s.Area);
            if (invited!=null) id=invited.Book.Id;
        }
        var visit=ReadCeremony(s,id,true);
        if (visit==null || CharStore.WeddingOf(visit.Host)?.State!=3 || visit.Book.Start<=HallNow() ||
            visit.Book.Channel!=ChannelOp1For(s)[9])
        { await Tell("请先双方确认婚礼，并在预约频道开场前办理。");return; }
        var book=visit.Book;
        if (IsChurch(s) && (words=="查看留言" || words.StartsWith("婚礼留言 ",StringComparison.Ordinal)))
        {
            if (!CanReadWeddingBook(s,visit)) { await Tell("请到本场礼堂的祝福箱旁。"); return; }
            if (words=="查看留言")
            {
                if (book.Notes.Length==0) await Tell("还没有留言。");
                foreach(var note in book.Notes.TakeLast(10)) await Tell(note.Name+" · "+note.Text);
                return;
            }
            await Tell(PostWeddingNote(s,visit,words[5..]) ? "留言已保存。" : "留言未能保存。");
            return;
        }
        if(!book.Participant(viewer.Id)) {await Tell("只能由本场新人办理。");return;}
        if(words=="婚礼名单")
        {
            await Tell(book.Guests.Length==0 ? "还未邀请宾客。" : $"已邀请 {book.Guests.Length} 位宾客。");
            foreach(var g in book.Guests) await Tell(g.Name+(g.Gift>0 ? " · 已送礼" : " · 未送礼"));
            return;
        }
        if (words=="进入礼堂")
        {
            if(!await EnterWeddingChurchAsync(stream,s,visit,false,false))await Tell("礼堂暂时无法进入，请核对预约。");
            return;
        }
        if(!book.Open(HallNow())) {await Tell("开场前最后一分钟已停止邀请。");return;}
        string name=words[5..];
        var guests=_store.ListCharacters(viewer.AccountId).Where(g=>g.Name==name &&
            !book.Participant(g.Id) && g.AccountId==viewer.AccountId).Take(2).ToArray();
        if(guests.Length!=1 || IsOnline(guests[0].Id) || guests[0].Level<17)
        {await Tell("请填写同账号另一名达到 17 级的离线角色全名。");return;}
        var target=guests[0];
        if(WeddingCardsLeft(book)==0) {await Tell("请柬已经发完。");return;}
        if(book.Guests.Any(g=>g.Id==target.Id)) {await Tell("本场已邀请该角色。");return;}
        var next=book with {Guests=[..book.Guests,new(target.Id,target.Name,HallNow())]};
        bool sent=SaveCeremony(s,visit,next);
        if (sent) await PublishWeddingReservationAsync(stream,s);
        await Tell(sent
            ? "已发送请柬。切换角色后可在大司祭旁输入“查看请柬”。礼金暂未开放。"
            : "邀请未能保存。");
    }

    private async Task<bool> EnterWeddingChurchAsync(Stream stream,GameSession s,Ceremony visit,bool guest,bool native)
    {
        var b=visit.Book;
        if(!WeddingLobby(s) || s.Selected is not {} viewer || IsChurch(s) ||
            CharStore.WeddingOf(visit.Host)?.State!=3 || b.Channel!=ChannelOp1For(s)[9] ||
            b.Start<=HallNow() || b.Participant(viewer.Id)==guest) return false;
        if(guest && (!b.Open(HallNow()) || viewer.Level<17 || b.Guest(viewer) is not {Gift:>0} ||
            !CharStore.WeddingGuestSpace(viewer))) return false;
        if(!guest && (viewer.Level<30 || !AtWeddingPriest(s))) return false;
        if(visit.Created && !SaveCeremony(s,visit,b)) return false;
        if(native)await SendAsync(stream,s,1,1033,[1,0,0,0,0],"wedding-enter1033");
        s.Town=39;
        s.Area=(uint)b.Area;
        s.X=viewer.Id==b.Id?670:685;
        s.Y=viewer.Id==b.Id?330:360;
        s.Dir=5;
        s.PendingStoryWalk=null;
        s.SeriaWarpTown=0;
        s.SeriaDoorSentUntil=0;
        await SendTownAreaAsync(stream,s);
        await ActivityFeedbackAsync(stream,s,"礼堂 · 祝福箱旁可以输入“婚礼留言 内容”或“查看留言”。找大司祭或输入“离开礼堂”回城。");
        return true;
    }
}
