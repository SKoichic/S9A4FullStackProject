#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class CharStore
{
    // CN100 etc/(r)cerashop.etc [premium]. Gold and CERA are separate
    // columns. Match the ordinary catalog as well to avoid repricing variants.
    internal static (long Item,int Gold) GoldContract(uint product) => product switch
    {
        105770 => (490706833,2_000_000),
        105771 => (490706834,4_000_000),
        105772 => (490706835,2_000_000),
        103061 => (10000389,1_500_000),
        _ => default
    };

    // 单买与购物车共用同一份商品/价格校验，避免批量结算绕过目录校验。
    internal static bool ValidGoldContractOffer(uint product)
    {
        var (item, price) = GoldContract(product);
        return price > 0 && CashShopCatalog.TryGet(product, out var offer) &&
            offer is { Cera: 0, Count: 1 } && offer.Item == item &&
            PremiumContracts.Rules.TryGetValue(item, out var rule) && rule.Seconds == 7 * 86400;
    }

    private CharRow? PurchaseGoldContractLines(CharRow row, IReadOnlyList<(uint Product, int Quantity)> lines, out string reason)
    {
        reason = "契约购买未完成，请核对商品和金币余额。";
        long cost = 0;
        var rewards = new List<GiftCatalog.Reward>();
        foreach (var (product, quantity) in lines)
        {
            if (quantity is < 1 or > 32 || !ValidGoldContractOffer(product)) return null;
            var (item, price) = GoldContract(product);
            cost = checked(cost + (long)price * quantity);
            rewards.Add(new GiftCatalog.Reward(item, quantity, "premium"));
        }
        if (rewards.Count == 0) return null;
        int balance = GetGold(row);
        if (cost > balance) { reason = "金币余额不足。"; return null; }
        string paid = WithGold(row.StateJson, balance - (int)cost);
        if (GetGold(row with { StateJson = paid }) != balance - cost) return null;
        return CommitPremiumGift(row, paid, rewards);
    }

    internal CharRow? PurchaseGoldContract(CharRow row,uint product,int quantity)
    {
        if (quantity is < 1 or > 32) return null;
        return PurchaseGoldContractLines(row, new[] { (product, quantity) }, out _);
    }

    // 购物车里多件金币契约一次性校验并扣金币，再统一写入各契约时长。
    internal CharRow? PurchaseGoldContracts(CharRow row, IReadOnlyList<uint> products, out string reason)
    {
        reason = "契约购买未完成，请核对商品和金币余额。";
        if (products.Count is < 1 or > 32) return null;
        var lines = new (uint Product, int Quantity)[products.Count];
        for (int i = 0; i < products.Count; i++) lines[i] = (products[i], 1);
        return PurchaseGoldContractLines(row, lines, out reason);
    }

    // 商城购物车离线自检：4 个金币契约整单扣金币并写入各契约时长，金币不足不落账，
    // 同时核对混合购物车允许只含 1 个普通商品行。
    internal static string CashBasketSelfTest()
    {
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("cash-basket-selftest FAIL " + name);
        }
        uint[] cart = { 103061u, 105771u, 105770u, 105772u };
        foreach (uint product in cart) Check(ValidGoldContractOffer(product), "offer-" + product);
        Check(!ValidGoldContractOffer(100063u), "reject-non-contract");
        string root = Path.Combine(Path.GetTempPath(), "cash-basket-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "state"));
        try
        {
            var log = new FileLog(root);
            var cfg = AppConfig.Load(root, log);
            var store = new CharStore(cfg, log, root);
            store.EnsureAccount("basket");
            var created = store.CreateCharacter("basket", "basket", 0, 0);
            Check(created != null, "create");
            long start = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var funded = store.SetGold("basket", created!.Id, 10_000_000);
            Check(funded != null && GetGold(funded) == 10_000_000, "fund-gold");
            var paid = store.PurchaseGoldContracts(funded!, cart, out string reason);
            Check(paid != null, "contracts-" + reason);
            Check(GetGold(paid!) == 500_000, "gold-charged");
            var deadlines = store.PremiumExpirations("basket");
            foreach (byte type in new byte[] { 22, 27, 84, 97 })
                Check(deadlines.TryGetValue(type, out long until) &&
                    until >= start + 604800 && until <= start + 605000, "contract-type-" + type);
            int goldBefore = GetGold(paid!);
            Check(store.PurchaseGoldContracts(paid!, cart, out _) == null, "insufficient-rejected");
            Check(GetGold(store.FindCharacter(created.Id)!) == goldBefore, "insufficient-unchanged");
            Check(CashShopCatalog.TryGet(105293u, out var offer) && offer != null, "ordinary-offer");
            var cera = store.SetCera("basket", created.Id, 10_000);
            Check(cera != null, "fund-cera");
            var single = store.PurchaseBasket(cera!, new List<CashLine> { new(offer!, false, 0, 0) }, start, out string singleReason);
            Check(single != null && GetCera(single) == 10_000 - (int)offer!.Cera, "single-ordinary-" + singleReason);
            Check(store.FlushPendingSave(), "flush");
            return "cash-basket-selftest PASS contracts gold single-line";
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}

public sealed partial class GameServer
{
    private async Task<bool> BuyGoldContractAsync(Stream stream,GameSession s,uint product,int quantity)
    {
        if (CharStore.GoldContract(product).Item==0) return false;
        var saved=CurrentPlayer(s) && s.Selected!=null && s.Selected.AccountId==s.Account
            ? _store.PurchaseGoldContract(s.Selected,product,quantity) : null;
        if (saved==null)
            await SendAsync(stream,s,1,64,Packets.CashShopRejected(20,product),"contract-gold-reject64");
        else
        {
            ApplyTicketRow(s,saved);
            int multiple=quantity>1 ? quantity : 0;
            await SendAsync(stream,s,1,64,Packets.CashShopPurchased(product,multiple,multiple),"contract-gold64");
            await SendPremiumContractsAsync(stream,s);
        }
        if (s.Selected!=null)
        {
            await SendAsync(stream,s,0,14,Packets.GoldWallet14((uint)Math.Max(0,CharStore.GetGold(s.Selected))),"contract-gold14");
            await SendAsync(stream,s,0,53,Packets.CeraWallet53(CharStore.GetCera(s.Selected)),"contract-cera53");
        }
        return true;
    }
}
