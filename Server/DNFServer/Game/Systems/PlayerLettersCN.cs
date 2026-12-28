#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace FreshRoot;

internal sealed record PlayerLetterCN(string Name,string Text,uint Gold,
    List<(uint Bag,int Slot,long Item,long Count)> Items)
{
    private static bool ReadText(byte[] body,ref int at,uint limit,out string text)
    {
        text="";
        if (body.Length-at<4) return false;
        uint count=BitConverter.ToUInt32(body,at);
        at+=4;
        if (count>limit || count>body.Length-at) return false;
        try
        {
            text=Encoding.GetEncoding(54936,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback)
                .GetString(body,at,(int)count);
        }
        catch (DecoderFallbackException) { return false; }
        at+=(int)count;
        return !text.Any(c=>char.IsControl(c) && c is not ('\n' or '\r'));
    }

    internal static PlayerLetterCN? Parse(ushort op,byte[] body)
    {
        int at=0;
        if (!ReadText(body,ref at,29,out var name) || string.IsNullOrWhiteSpace(name) ||
            name.Any(char.IsControl) || body.Length-at<5) return null;
        uint gold=BitConverter.ToUInt32(body,at);
        at+=4;
        // 03B132E7: only the multi-attachment command includes a count.
        int count=op==315?body[at++]:1;
        if (count>10 || count<(op==315?2:1) || body.Length-at<11*count+9) return null;
        var items=new List<(uint,int,long,long)>(count);
        for (int i=0;i<count;i++,at+=11)
        {
            byte bag=body[at];
            int slot=BitConverter.ToUInt16(body,at+1);
            uint item=BitConverter.ToUInt32(body,at+3);
            uint qty=BitConverter.ToUInt32(body,at+7);
            // 03B133BD: a letter with no physical item still writes an empty row.
            if (op==94 && bag==0 && slot==0 && item==0 && qty==0) continue;
            if (bag!=0 || item==0 || qty is 0 or >int.MaxValue) return null;
            items.Add((bag,slot,item,qty));
        }
        if (!ReadText(body,ref at,511,out var text) || body.Length-at!=5 ||
            BitConverter.ToUInt32(body,at)!=0 || body[at+4]>1 ||
            items.Count==0 && gold==0 && string.IsNullOrWhiteSpace(text)) return null;
        return new(name,text,gold,items);
    }
}

public sealed partial class CharStore
{
    // Generated from fixed-tool STK exports and this build's equipment
    // price / attachment tables. Unknown or time-limited rows are denied.
    private static readonly Lazy<Dictionary<long,int>> PostageUnits=new(()=>
    {
        using var raw=typeof(CharStore).Assembly.GetManifestResourceStream("FreshRoot.player-postage-cn.json.gz")!;
        using var stream=new GZipStream(raw,CompressionMode.Decompress);
        return JsonSerializer.Deserialize<Dictionary<long,int>>(stream)!;
    });

    internal static AuctionEdit? PlanPlayerLetter(CharRow row,PlayerLetterCN letter)
    {
        string state=row.StateJson;
        long value=0;
        if (letter.Items.Count!=0)
        {
            var started=DateTimeOffset.UtcNow;
            var root=PrepareBagRemoval(row,letter.Items,out var bag);
            if (root==null) return null;
            foreach (var (_,slot,item,qty) in letter.Items)
            {
                if (!AllowedBagPosition(row,item,slot) || FixedCubeSlot(item)>=0 || slot is >=177 and <=232 ||
                    DailyShopItem(item) || VoucherDays(item)>0 || SpecialWeekly(item) || MondayCashItem(item) ||
                    MonthlyCashItem(item) || RaidWeeklyItem(item) || SharedStone(item) ||
                    AdventureRules.Product(item)!=null || FestivalMaterials.Shared(item) ||
                    PcRoomRental.IsRental(item) || PrivilegeRentals.Contains(item) ||
                    GetCraftState(row).ContainsKey(slot) || GetChangeAbility(row).ContainsKey(slot) ||
                    GetUnsealed(row).ContainsKey(slot)) return null;
                // Only transfer items whose standard row represents the entire
                // object. Do not turn an equipped, dated or modified copy into
                // an unrestricted new copy by passing only its number.
                if (!PostageUnits.Value.TryGetValue(item,out int unit) ||
                    unit<0 || unit*qty>int.MaxValue-value || MailPetSlot(item) ||
                    AvatarWornSlot(item)>=0 || MedalDaphne.Dedicated(item) || IsRune(item) ||
                    IsTalisman(item) || JadeInventory.IsJade(item) || JadeInventory.IsCompass(item) ||
                    AdventureRules.Currency(item)!=TeamCurrency.None) return null;
                if (CategoryRange(item).Start==9 &&
                    (qty!=1 || bag.Any(i=>i.Slot==slot) || EquipmentMetadata.WornSlot(item)<11 ||
                        GetDurabilityFor(row,(int)item,slot)<RepairCatalog.MaxDurability((int)item))) return null;
                value+=unit*qty;
            }
            if (WriteDebitedInventory(row,root,bag,started) is not {} debited) return null;
            state=debited;
            if (!GetInventory(row with {StateJson=state}).OrderBy(i=>i.Slot)
                .SequenceEqual(bag.OrderBy(i=>i.Slot))) return null;
            // 寄件由拍卖事务一次保存，不经过普通背包提交。
            state=DropMissingSwitchItems(row,state);
        }
        // 03B0B2FF, 03B140F0-03B1415E: 100 base, 1000 per item row and
        // separate truncated 5% charges on the remittance and total item value.
        long postage=100L+letter.Items.Count*1000L+letter.Gold/20+value/20;
        return AuctionWallet(row,-postage-letter.Gold,0,state);
    }
}
