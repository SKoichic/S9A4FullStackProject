#nullable enable
using System;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class CharStore
{
    // weddingsystem.etc [alimony]. 02AE0160 selects index 0 for an
    // engagement and 1 for a marriage. Neither is the ceremony price.
    internal const int WeddingCancelFee=500000;
    internal const int WeddingDivorceFee=500000;

    // [days after divorce] = 1. The instant is saved for each character,
    // independent of daily points and the former partner's next login.
    internal static long WeddingWait(CharRow row)
    {
        var root=JsonNode.Parse(row.StateJson)!.AsObject();
        if (!root.ContainsKey("wedding_remarry_at")) return 0;
        if (root["wedding_remarry_at"] is not JsonValue value ||
            !value.TryGetValue<long>(out long stamp) || stamp<0 ||
            stamp>DateTimeOffset.MaxValue.ToUnixTimeSeconds()) return -1;
        return Math.Max(0L,stamp-DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    // Keep prior possessions in this relationship's history, never in a
    // later spouse's house. Keep the individual points, day and trials.
    private static void CopyWeddingBookForArchive(CharRow source,JsonObject target)
    {
        if (!target.ContainsKey("wedding_guests") && WeddingBooking(source)!=null)
            target["wedding_guests"]=JsonNode.Parse(source.StateJson)!["wedding_guests"]!.DeepClone();
    }

    private static bool ArchiveWeddingHouse(JsonObject root)
    {
        if (!root.ContainsKey("wedding_history")) root["wedding_history"]=new JsonArray();
        if (root["wedding_history"] is not JsonArray history) return false;
        var record=new JsonObject();
        foreach (var key in new[]{"wedding_bond","wedding_ring","wedding_cabinet",
                                 "wedding_placed","wedding_tree","wedding_partner_removed","wedding_guests","wedding_capsule"})
        {
            if (root[key] is {} value) record[key]=value.DeepClone();
            root.Remove(key);
        }
        history.Add(record);
        return true;
    }

    // 02ADE384 accepts N995 until start+60 and sets client state 2.
    // 02AD82BD rejects a cancellation specifically while state 2 is active.
    internal static bool WeddingReservationActive(WeddingBond? bond) =>
        bond is {State:3,Start:>0} &&
        bond.Start>=DateTimeOffset.UtcNow.ToUnixTimeSeconds()-WeddingTableCN.NoticeSeconds;

    internal CharRow? EndWeddingByOwner(CharRow owner,CharRow other,byte action)
    {
        if (WeddingOf(owner) is not {} bond || !WeddingPair(owner,other) ||
            (action==5 ? bond.State is not (1 or 2 or 3) : action!=6 || bond.State!=4))
            return null;
        if (action==5 && (WeddingReservationActive(bond) || WeddingHasGuestMoney(owner,other)))
            return null;
        int price=action==5 ? WeddingCancelFee : WeddingDivorceFee;
        int wallet=GetGold(owner);
        if (wallet<price) return null;
        var a=JsonNode.Parse(owner.StateJson)!.AsObject();
        var b=JsonNode.Parse(other.StateJson)!.AsObject();
        if (a.ContainsKey("wedding_partner_removed") || b.ContainsKey("wedding_partner_removed"))
            return null;
        if (action==6)
        {
            CopyWeddingBookForArchive(owner,b);
            CopyWeddingBookForArchive(other,a);
            if (!ArchiveWeddingHouse(a) || !ArchiveWeddingHouse(b)) return null;
            long until=DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds();
            a["wedding_remarry_at"]=until;
            b["wedding_remarry_at"]=until;
        }
        else
        {
            // Only an expired, unpaid guest list may follow an engagement here.
            a.Remove("wedding_guests");
            b.Remove("wedding_guests");
        }
        a["gold"]=wallet-price;
        // SaveWeddingPair removes both bonds and compares both original rows
        // before one commit. Replays against a stale snapshot cannot pay twice.
        return SaveWeddingPair(owner,other,null,owner with {StateJson=a.ToJsonString()},
            other with {StateJson=b.ToJsonString()});
    }
}

public sealed partial class GameServer
{
    private const string WeddingCancelHelp="退婚需50万金币。请在大司祭菜单选择“退婚”后确认，尚未扣款。";
    private static string WeddingWaitHelp(CharRow row)
    {
        long wait=CharStore.WeddingWait(row);
        return wait<0 ? "无法核实上次离婚时间。" : $"离婚后需满一天才能再订婚，还需等待{wait}秒。";
    }

    private async Task WeddingSeparationAsync(Stream stream,GameSession s,byte[] body)
    {
        // C1026 02AD7C45..02AD7D46. The first 13 bytes are common metadata.
        // Action 7 has a party UID and an independent confirmation, never
        // reinterpret it as the unilateral request.
        byte action=body[17];
        int fee=action==5 ? CharStore.WeddingCancelFee : CharStore.WeddingDivorceFee;
        if (BitConverter.ToUInt32(body,13)!=0 || BitConverter.ToUInt16(body,18)!=0 ||
            !CurrentPlayer(s) || s.Selected is not {} row || !AtWeddingPriest(s) ||
            s.PartyId!=0 || s.SpecialRunKind!=0 || LoginChannelType(s)!=22 ||
            BladeSongRestricted(s) || row.Level<30 ||
            _store.WeddingPartner(row) is not {} partner || IsOnline(partner.Id) ||
            _store.EndWeddingByOwner(row,partner,action) is not {} saved)
        {
            await SendAsync(stream,s,1,1026,Packets.Fail(20),"wedding-separation-rejected");
            if (CurrentPlayer(s) && AtWeddingPriest(s))
                await ActivityFeedbackAsync(stream,s,action==5 && CharStore.WeddingReservationActive(CharStore.WeddingOf(s.Selected!))
                    ? "大司祭 · 预约生效期间不能退婚，未扣款。"
                    : $"大司祭 · 未办理，未扣款。请独自在普通频道确认双方关系，申请角色需有{fee}金币。");
            return;
        }

        ApplyTicketRow(s,saved);
        // 02ADD150 reads 11 bytes after the success flag. Result=0, no peer
        // UID, operation at offset 8. The caller already receives the popup.
        var reply=new byte[12];
        reply[0]=1;
        reply[9]=action;
        if (action==6)
        {
            await SendWeddingLayoutAsync(stream,s,true);
            await SendAsync(stream,s,0,1000,new byte[8],"wedding-separation-clear-cabinet");
        }
        await SendAsync(stream,s,1,1026,reply,"wedding-separation");
        await SendQuestInventoryChangesAsync(stream,s,row,saved);
        await SendWeddingRelationAsync(stream,s);
        if (action==6) await SendWeddingCapsuleStateAsync(stream,s);
        await ActivityFeedbackAsync(stream,s,action==5
            ? $"大司祭 · 已退婚，扣除{fee}金币。"
            : $"大司祭 · 已离婚，扣除{fee}金币。双方满一天可再订婚。原婚戒和婚房物品已封存，个人心意点保留。");
    }
}
