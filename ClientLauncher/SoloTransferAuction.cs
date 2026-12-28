using System.Text.Json;

// 只核对 FreshRoot 两份存档的依赖。结算、重放及旧格式升级仍由服务端负责。
internal static class SoloTransferAuction
{
    internal static void Validate(byte[] store, byte[]? auction)
    {
        try
        {
            using var main = Read(store);
            var db = main.RootElement;
            if (db.ValueKind != JsonValueKind.Object) throw Invalid();
            Guid receipt = db.TryGetProperty("LatestAuctionChange", out var key) ? key.GetGuid() : Guid.Empty;
            bool journey = HasJourneyRun(db);
            if (auction is null)
            {
                // 初次建档可以还没有邮箱。非空结算凭据或角色实际收件凭据证明它曾经存在。
                if (receipt != Guid.Empty || journey || HasMailReceipts(db))
                    throw new InvalidDataException("主存档已有结算、旅程或收件记录，缺少同一份存档的邮件和拍卖数据。");
                return;
            }

            using var data = Read(auction);
            ValidateState(data.RootElement, false, receipt != Guid.Empty || journey, journey);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            // 不传递原始异常，防止错误信息携带存档字段或内容。
            throw Invalid();
        }
    }

    private static InvalidDataException Invalid() => new("邮件、拍卖或结算数据不完整，无法迁移该存档。");

    private static JsonDocument Read(byte[] bytes)
    {
        if (bytes is not { Length: > 0 }) throw Invalid();
        // 与服务端 ReadAllText 一样允许旧 UTF-8 文件带签名，原始内容不变。
        int start = bytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
        return JsonDocument.Parse(bytes.AsMemory(start));
    }

    // 与 CharStore.AuctionFileEvidence 使用相同的旅程提交条件。
    // 未建账的旧档可以没有该表，记录计数只用于依赖核对，不能据此代玩家重放击杀。
    private static bool HasJourneyRun(JsonElement db)
    {
        if (!db.TryGetProperty("JourneyKills", out var table) || table.ValueKind == JsonValueKind.Null)
            return false;
        foreach (var account in table.EnumerateObject())
        {
            var run = account.Value;
            if (run.ValueKind == JsonValueKind.Null) continue;
            int Count(string field) => run.TryGetProperty(field, out var value) ? value.GetInt32() : 0;
            long Total(string field) => run.TryGetProperty(field, out var value) ? value.GetInt64() : 0L;
            long first = Total("FromVersion");
            if (Count("Day") >= 0 && Count("Week") >= 0 && first >= 0 && Count("Today") > 0 &&
                Total("Total") > 0 && Total("Version") > first) return true;
        }
        return false;
    }

    private static bool HasMailReceipts(JsonElement db)
    {
        // 成长加速先提交邮箱与寄送记录，再标记首奖、等级礼盒或任务奖励。
        // 只看已经发放的标志。仅报名、待发和进度不要求旧档有邮箱文件。
        if (db.TryGetProperty("BladeSong", out var growth) && growth.ValueKind != JsonValueKind.Null)
        {
            foreach (var account in growth.EnumerateObject())
            {
                if (account.Value.ValueKind == JsonValueKind.Null) continue;
                if (HasGrowthMail(account.Value)) return true;
                if (!account.Value.TryGetProperty("AdditionalCharacters", out var others) ||
                    others.ValueKind == JsonValueKind.Null) continue;
                foreach (var member in others.EnumerateObject())
                    if (member.Value.ValueKind != JsonValueKind.Null && HasGrowthMail(member.Value)) return true;
            }
        }
        if (!db.TryGetProperty("Characters", out var characters)) return false;
        foreach (var character in characters.EnumerateArray())
        {
            if (!character.TryGetProperty("StateJson", out var value)) continue;
            var text = value.GetString();
            if (string.IsNullOrWhiteSpace(text)) continue;
            using var state = JsonDocument.Parse(text);
            // 满级奖励可以尚未领取，此时没有 mail_receipts，但服务端见标志就不再补寄。
            if (state.RootElement.TryGetProperty("level100_highest_mail_sent", out var sent) &&
                sent.ValueKind == JsonValueKind.True) return true;
            if (state.RootElement.TryGetProperty("mail_receipts", out var receipts) &&
                receipts.ValueKind == JsonValueKind.Object && receipts.EnumerateObject().Any()) return true;
        }
        return false;
    }

    private static bool HasGrowthMail(JsonElement row)
    {
        if (row.TryGetProperty("FirstRewardSent", out var welcome) && welcome.ValueKind == JsonValueKind.True)
            return true;
        if (row.TryGetProperty("ClaimedLevelReward", out var level) &&
            level.ValueKind == JsonValueKind.Number && level.GetInt32() > 0) return true;
        if (row.TryGetProperty("Missions", out var missions) && missions.ValueKind != JsonValueKind.Null)
            foreach (var mission in missions.EnumerateArray())
                if (mission.ValueKind != JsonValueKind.Null && mission.TryGetProperty("Claimed", out var claimed) &&
                    claimed.ValueKind == JsonValueKind.True) return true;
        return false;
    }

    private static JsonElement Rows(JsonElement state, string name)
    {
        if (!state.TryGetProperty(name, out var rows) || rows.ValueKind != JsonValueKind.Array) throw Invalid();
        foreach (var row in rows.EnumerateArray())
            if (row.ValueKind != JsonValueKind.Object) throw Invalid();
        return rows;
    }

    private static void CheckKeys(JsonElement row, params string[] names)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in row.EnumerateObject())
            if (Array.IndexOf(names, property.Name) >= 0 && !seen.Add(property.Name)) throw Invalid();
    }

    private static ulong ValidateState(JsonElement state, bool delta, bool requiredFile, bool journey)
    {
        if (state.ValueKind != JsonValueKind.Object) throw Invalid();
        bool hasPending = state.TryGetProperty("Pending", out var pending) && pending.ValueKind != JsonValueKind.Null;
        if (requiredFile || hasPending || delta)
        {
            // 只有本版确有附档凭据或未决结算时才要求这些头字段，保留无凭据旧档的兼容性。
            CheckKeys(state, "NextId", "BotGoldPool", "Listings", "Bids", "History", "Mails", "Pending", "Festivals");
            if (!state.TryGetProperty("NextId", out _) || !state.TryGetProperty("BotGoldPool", out var pool) ||
                (journey && !state.TryGetProperty("Festivals", out _))) throw Invalid();
            _ = pool.GetInt64();
        }
        var listings = Rows(state, "Listings");
        Rows(state, "Bids");
        Rows(state, "History");
        Rows(state, "Mails");
        if (state.TryGetProperty("Festivals", out var festivals) && festivals.ValueKind != JsonValueKind.Object)
            throw Invalid();
        ulong next = state.TryGetProperty("NextId", out var counter) ? counter.GetUInt64() : 1UL;
        if (!hasPending) return next;

        // CommitAuctionChange 先写 Pending，再写主档。两个 Key 不同可表示尚未扣款，
        // 一致才重放。两者都保留给 RecoverAuctionChange，不在这里结算或清除。
        if (delta || pending.ValueKind != JsonValueKind.Object ||
            !pending.TryGetProperty("Key", out var key) || key.GetGuid() == Guid.Empty ||
            !pending.TryGetProperty("Added", out var added) || ValidateState(added, true, true, journey) < next ||
            !pending.TryGetProperty("Replaces", out _) || !pending.TryGetProperty("Closed", out _) ||
            state.TryGetProperty("Festivals", out _) != added.TryGetProperty("Festivals", out _))
            throw Invalid();
        CheckKeys(pending, "Key", "Added", "Replaces", "Closed");

        // 与待提交记录的原有挂牌逐一对应。
        var required = new HashSet<ulong>();
        ulong replaceId = pending.TryGetProperty("Replaces", out var replaces) ? replaces.GetUInt64() : 0UL;
        if (replaceId != 0) required.Add(replaceId);
        if (pending.TryGetProperty("Closed", out var closed))
            foreach (var entry in closed.EnumerateArray())
                required.Add(entry.GetUInt64());
        if (required.Count != 0)
        {
            var found = new HashSet<ulong>();
            foreach (var lot in listings.EnumerateArray())
            {
                if (!lot.TryGetProperty("Id", out var number)) throw Invalid();
                ulong lotId = number.GetUInt64();
                if (required.Contains(lotId) && !found.Add(lotId)) throw Invalid();
            }
            if (found.Count != required.Count) throw Invalid();
        }
        return next;
    }
}
