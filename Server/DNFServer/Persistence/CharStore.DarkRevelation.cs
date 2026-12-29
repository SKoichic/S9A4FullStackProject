#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace FreshRoot;

internal static partial class PreyCraftCN
{
    // darkrevelation.etc [enchant condition]. The client enables the
    // tab for each completed set separately (013FD8E4, 00F482F0).
    private static readonly (int Part,uint First,uint Last)[] DarkSets =
    [
        (21,100301034,100301036),(22,100312744,100312746),(23,100322623,100322625),
        (18,100345109,100345111),(19,100353290,100353292),(20,100390249,100390251)
    ];

    internal static bool HasDarkSet(CharRow row,int index)
    {
        if(index is not (0 or 1)) return false;
        var worn=CharStore.GetEquipment(row);
        for(int i=index*3;i<index*3+3;i++)
        {
            var (part,min,max)=DarkSets[i];
            var here=worn.Where(t=>t.EquipSlot==part).ToArray();
            if(here.Length!=1 || here[0].ItemId<min || here[0].ItemId>max) return false;
        }
        return true;
    }

    // Five native action conditions, four options each. Only the selected
    // slot can be replaced. Neither slot may duplicate the other's condition.
    internal static bool DarkOption(int effect) =>
        effect is >=1 and <=4 or >=11 and <=14 or >=21 and <=24 or >=31 and <=34 or >=41 and <=44;
}

public sealed partial class CharStore
{
    internal CharRow? ChangeDarkRevelation(CharRow row,byte[] body)
    {
        var started=DateTimeOffset.UtcNow;
        if(PostgresUp || body.Length!=9 || body[6]>1 || body[8]>1) return null;
        ushort slot=BitConverter.ToUInt16(body);
        uint weapon=BitConverter.ToUInt32(body,2);
        int index=body[6];
        byte effect=body[7];
        bool remove=body[8]!=0;
        if(slot is <9 or >64 || (remove ? effect!=0 : !PreyCraftCN.DarkOption(effect)) ||
            !(PreyCraftCN.WeaponImprint.ContainsKey(weapon) || PreyCraftCN.WeaponImprint.Values.Contains(weapon)) ||
            !PreyCraftCN.HasDarkSet(row,index)) return null;
        var inv=GetInventory(row);
        var root=JsonNode.Parse(row.StateJson)!.AsObject();
        if(inv.Select(i=>i.Slot).Distinct().Count()!=inv.Count ||
            !CraftBagRow(row,root,inv,slot,weapon) || !inv.Any(i=>i.Slot==slot && i.Count==1) ||
            GetChangeAbility(row).ContainsKey(slot)) return null;
        var original=GetCraftState(row).GetValueOrDefault(slot) ?? new CraftState(weapon);
        if(!PreyCraftable(original,weapon,11) || original.Myth is not {Length:0 or 10} ||
            !original.Myth.All(Uri.IsHexDigit)) return null;

        // 034D341E reads the active weapon instance's custom ability array.
        // These 74 items declare two dark revelation options. Other types
        // (mythic, epic production, raid fusion) never reach this method.
        var bytes=original.Myth.Length==0 ? new byte[5] : Convert.FromHexString(original.Myth);
        if(bytes[2]!=0 || bytes[3]!=0 || bytes[4]!=0 ||
            (bytes[0]!=0 && !PreyCraftCN.DarkOption(bytes[0])) ||
            (bytes[1]!=0 && !PreyCraftCN.DarkOption(bytes[1]))) return null;
        int old=bytes[index],other=bytes[1-index];
        if(old==effect || !remove && other!=0 && effect/10==other/10) return null;
        var lines=new List<(uint,int,long,long)>();
        if(!remove && (!PlanLandMaterial(row,10158964,1,lines) || !PlanLandMaterial(row,10099775,1,lines)))
            return null;
        if(old!=0 && !PlanLandMaterial(row,10308559,1,lines)) return null;
        if(PrepareBagRemoval(row,lines,out var bag) is not {} staged) return null;
        if((staged["equipment_craft"]??=new JsonObject()) is not JsonObject marks ||
            (marks[slot.ToString()]??=new JsonObject { [nameof(CraftState.Item)]=weapon }) is not JsonObject gear)
            return null;
        bytes[index]=effect;
        string options=bytes[0]==0 && bytes[1]==0 ? "" : Convert.ToHexString(bytes);
        gear[nameof(CraftState.Myth)]=options;
        if(WriteDebitedInventory(row,staged,bag,started) is not {} state) return null;
        var check=row with {StateJson=state};
        if(GetCraftState(check).GetValueOrDefault(slot) is not {} changed || changed.Item!=weapon ||
            changed.Myth!=options || !PreyCraftCN.HasDarkSet(check,index) ||
            !GetInventory(check).OrderBy(x=>x.Slot).SequenceEqual(bag.OrderBy(x=>x.Slot))) return null;
        return CommitCharacterState(row,state);
    }
}

public sealed partial class GameServer
{
    private async Task HandleDarkRevelationAsync(Stream stream,GameSession s,byte[] body)
    {
        var before=s.Selected;
        CharRow? after=null;
        try
        {
            if(before!=null && AtPreyForge(s) && body.Length==9 && !GoodsReplay(s,before.Id,1597,body))
                after=_store.ChangeDarkRevelation(before,body);
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            after=null;
        }
        if(before==null || after==null)
        {
            await SendAsync(stream,s,1,1597,Packets.Fail(20),"dark-revelation-denied");
            return;
        }
        GoodsReplay(s,before.Id,1597,body,true);
        ApplyTicketRow(s,after);
        await SendCraftChangesAsync(stream,s,before,BitConverter.ToUInt16(body));
        // 00F46980 reads the selected slot and effect from the pending action,
        // and looks up that weapon in the refreshed bag. No payload follows.
        await SendAsync(stream,s,1,1597,new byte[]{1},"dark-revelation-complete");
    }
}
