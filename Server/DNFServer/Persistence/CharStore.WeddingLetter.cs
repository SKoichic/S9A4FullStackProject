#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class CharStore
{
    // CN100 [community package] 436/437. Restriction 79 102401 0 1 0
    // belongs to the character, not to an inventory stack or a wedding.
    internal const uint WeddingIntroSale=102401, WeddingRegularSale=102463;
    private const string WeddingIntroBought="cash_wedding_102401";
    internal const long WeddingLetter=2683401;

    internal PurchasedItem? PurchaseWeddingLetter(CharRow row,uint sale,int quantity,out string reason)
    {
        reason="请单独购买豪华婚礼订制函。";
        if(sale is not (WeddingIntroSale or WeddingRegularSale) || quantity is <1 or >32) return null;
        bool intro=sale==WeddingIntroSale;
        if(intro && (quantity!=1 || JsonNode.Parse(row.StateJson)!.AsObject().ContainsKey(WeddingIntroBought)))
        {
            reason="14888 点券的豪华婚礼订制函每个角色限购 1 张。";
            return null;
        }
        var offer=new CashShopCatalog.Offer(WeddingLetter,1,intro ? 14888 : 32740);
        if(offer.Cera*quantity>GetCera(row))
        {
            reason="点券余额不足。";
            return null;
        }
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var plan=PlanCashLine(row,offer,quantity,-1,-1,false,0,0,now,out reason);
        if(plan==null) return null;
        var granted=plan.Row;
        if(intro)
        {
            var root=JsonNode.Parse(granted.StateJson)!.AsObject();
            root[WeddingIntroBought]=true;
            granted=granted with { StateJson=root.ToJsonString() };
        }
        reason="订制函订单未保存，请重新进入商城。";
        var saved=SaveCashOrder(row,granted,[(offer,quantity)],now);
        return saved==null ? null : plan with { Row=saved };
    }
}

public sealed partial class GameServer
{
    private async Task<bool> BuyWeddingLetterAsync(Stream stream,GameSession s,byte[] body)
    {
        if(body.Length<19 || body[2] is <1 or >32 || body.Length!=4+15*body[2]) return false;
        int quantity=body[2];
        uint[] sales=Enumerable.Range(0,quantity).Select(i=>BitConverter.ToUInt32(body,7+15*i)).ToArray();
        uint sale=sales.FirstOrDefault(id=>id is CharStore.WeddingIntroSale or CharStore.WeddingRegularSale);
        if(sale==0) return false;

        // This is the ordinary C64 full-price path. No conversion of vouchers,
        // gifts or mixed orders into an ordinary full-price purchase.
        var before=s.Selected;
        string reason="请在城镇用普通点券单独购买豪华婚礼订制函。";
        CharStore.PurchasedItem? result=null;
        if(CurrentPlayer(s) && before!=null && s.Phase=="Town" && before.AccountId==s.Account &&
           body[0]==0 && body[1]==0 && body[3]==0 && sales.All(id=>id==sale) &&
           Enumerable.Range(0,quantity).All(i=>BitConverter.ToUInt64(body,11+15*i)==0))
            result=_store.PurchaseWeddingLetter(before,sale,quantity,out reason);
        if(result==null)
            await DeclineCashAsync(stream,s,sale,"wedding-letter-denied64",reason);
        else
        {
            ApplyTicketRow(s,result.Row);
            await SendPurchaseRowsAsync(stream,s,sales);
            if(result.IsNew)
                await SendAsync(stream,s,0,916,Packets.NewItem916(result.Slot,CharStore.WeddingLetter,result.Count),"wedding-letter916");
            else
                await SendAsync(stream,s,0,14,Packets.UpdateItem14(result.Slot,CharStore.WeddingLetter,result.Count),"wedding-letter14");
        }
        await SendAsync(stream,s,0,53,Packets.CeraWallet53(s.Selected==null ? 0 : CharStore.GetCera(s.Selected)),"wedding-letter53");
        return true;
    }
}
