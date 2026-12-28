using System;

namespace FreshRoot;

// CN100 etc/weddingsystem.etc. All timestamps consumed by this table are in seconds.
internal static class WeddingTableCN
{
    internal readonly record struct Ceremony(int Gold, int Ticket, int TicketCount, int Gift, int GiftCount);
    internal const int MinimumLevel = 30;
    internal const int NoticeSeconds = 60;
    internal const int MinGift = 10000;
    internal const int MaxGift = 400000000;

    internal static int DelaySeconds(int minuteIndex) => minuteIndex switch
    {
        0 => 300,
        1 => 600,
        2 => 900,
        _ => 0
    };

    internal static bool TryCeremony(int tier, out Ceremony plan)
    {
        plan = tier switch
        {
            0 => new Ceremony(500000, 0, 0, 10002629, 1),
            1 => new Ceremony(2000000, 0, 0, 10002630, 1),
            2 => new Ceremony(0, 2683401, 1, 10002631, 1),
            _ => default
        };
        return plan.GiftCount > 0;
    }

    // Each of the three ceremonies has the same guest rewards for a given amount.
    private static readonly (int Item, int Count)[] Band0 = [(10002623, 2), (10002622, 3)];
    private static readonly (int Item, int Count)[] Band1 = [(10002623, 10), (10002622, 10), (10002624, 5)];
    private static readonly (int Item, int Count)[] Band2 = [(10002623, 10), (10002622, 10), (10002624, 5), (10002916, 1)];
    private static readonly (int Item, int Count)[] Band3 = [(10002623, 10), (10002622, 10), (10002624, 5), (10002917, 1)];
    private static readonly (int Item, int Count)[] Band4 = [(10002623, 10), (10002622, 10), (10002624, 5), (10002918, 1)];
    private static readonly (int Item, int Count)[] Band5 = [(10002623, 10), (10002622, 10), (10002624, 5), (10002919, 1)];
    internal static ReadOnlySpan<(int Item, int Count)> GuestGifts(int tier, long paid)
    {
        if ((uint)tier > 2 || paid < MinGift || paid > MaxGift) return default;
        if (paid <= 99999) return Band0;
        if (paid <= 399999) return Band1;
        if (paid <= 999999) return Band2;
        if (paid <= 4999999) return Band3;
        if (paid <= 19999999) return Band4;
        if (paid <= 400000000) return Band5;
        return default;
    }
}
