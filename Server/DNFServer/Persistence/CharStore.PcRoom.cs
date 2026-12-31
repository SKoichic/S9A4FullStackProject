#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FreshRoot;

public sealed partial class CharStore
{
    // Keep the account login receipt and the per-character rental receipts in
    // the same transaction. A legacy Box=true has no character ID. Honour it
    // through the old day to avoid a second payout on migration.
    internal sealed record PcClaimDay(string Day,bool Login=false,bool Box=false,int[]? RentalCharacters=null)
    {
        public bool Rented(int character) => Box || (RentalCharacters?.Contains(character) ?? false);
    }
    internal sealed record PcGrant(CharRow Row,PcClaimDay Receipt,int Slot,long Item,long Count);
    private const string PcBagDay="pc_room_inventory_day", PcCargoDay="pc_room_cargo_day";

    internal static bool PcDailyItem(long item) =>
        item is 490007905 or 490007906 or >=490007908 and <=490007912 or >=490018656 and <=490018660;

    private static bool OldPcDay(string? stamp) => stamp is {Length:8} &&
        DateTime.TryParseExact(stamp,"yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,out _) &&
        string.CompareOrdinal(stamp,FatigueRules.FatigueDay(DateTimeOffset.UtcNow))<0;

    private static bool OldPcBag(JsonElement root) =>
        root.TryGetProperty(PcBagDay,out var day) && day.ValueKind==JsonValueKind.String && OldPcDay(day.GetString());
    private static bool OldPcCargo(JsonObject root) =>
        root[PcCargoDay] is JsonValue value && value.TryGetValue<string>(out var date) && OldPcDay(date);

    private static void SetPcDay(JsonObject root,string key,bool present)
    {
        if (present) root[key]=FatigueRules.FatigueDay(DateTimeOffset.UtcNow);
        else root.Remove(key);
    }

    private static void CopyPcCargoDay(JsonObject target,JsonObject source)
    {
        if (source[PcCargoDay] is JsonValue date) target[PcCargoDay]=date.DeepClone();
        else target.Remove(PcCargoDay);
    }

    private static PcClaimDay CurrentPcDay(PcClaimDay? saved,string day) =>
        saved==null || string.CompareOrdinal(saved.Day,day)<0 ? new(day) : saved;


    internal PcClaimDay PcDay(string account,DateTimeOffset now)
    {
        string today=FatigueRules.FatigueDay(now);
                    lock (_gate) return CurrentPcDay(_file.PcRoomClaims.GetValueOrDefault(account),today);
        
    }

    internal PcGrant? ClaimPcReward(CharRow expected,ushort op,DateTimeOffset now,SoloPerks perks)
    {
        if (op is not (1542 or 1629) || !perks.HasRewardGrade || (op==1629 && !perks.Epic)) return null;
        string account=expected.AccountId, today=FatigueRules.FatigueDay(now);
        bool login=op==1542;
        long item=login ? perks.LoginItem : 490018656;
        var inventory=GetInventory(expected);
        if (!PlaceInBag(expected,inventory,item,1,out var part)) return null;
        var planned=expected with {StateJson=WithInventory(expected.StateJson,inventory)};
        if (!GetInventory(planned).OrderBy(p=>p.Slot).SequenceEqual(inventory.OrderBy(p=>p.Slot))) return null;

        PcGrant? Prepare(PcClaimDay current)
        {
            if (current.Day!=today || (login ? current.Login : current.Rented(expected.Id))) return null;
            var receipt=login ? current with { Login=true }
                : current with { RentalCharacters=[..current.RentalCharacters ?? [],expected.Id] };
            return new(planned,receipt,part.Slot,item,part.Count);
        }
                    lock (_gate)
            {
                int index=_file.Characters.FindIndex(c=>c.Id==expected.Id && c.AccountId==account &&
                    c.StateJson==expected.StateJson);
                if (index<0 || Prepare(CurrentPcDay(_file.PcRoomClaims.GetValueOrDefault(account),today)) is not { } grant)
                    return null;
                var next=_file.StageRoster();
                next.Characters[index]=planned;
                next.PcRoomClaims=new(_file.PcRoomClaims) { [account]=grant.Receipt };
                try { SaveFile(next); return grant; }
                catch (Exception) { return null; }
            }
        
    }
}
