using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

// 只检查调用方已合法打开的身份和同一份主档。这里不读写文件、不建号、不改凭据。
internal static class SoloTransferCheck
{
    private const int RosterCapacity = 50; // FreshRoot.AppConfig.RosterCapacity
    private const int NativeRosterLimit = 100; // FreshRoot.CharStore.RosterExpansion, 32 + 68

    // A slot grant belongs to its account, including an account with no remaining characters.
    private static Dictionary<string,int> RosterGrants(JsonElement root,HashSet<string> accounts)
    {
        var extra = new Dictionary<string,int>(StringComparer.Ordinal);
        if (!root.TryGetProperty("ExtraRosterSlots", out var grants) || grants.ValueKind == JsonValueKind.Null)
            return extra;
        foreach (var pair in Object(grants).EnumerateObject())
        {
            int value = pair.Value.GetInt32();
            if (!accounts.Contains(pair.Name) || value < 0 || value > NativeRosterLimit - RosterCapacity ||
                !extra.TryAdd(pair.Name, value)) throw Invalid();
        }
        return extra;
    }

    // 离线编辑要求主档以及单独编码的 StateJson 内均无重复属性。
    // 换机包必须在切换本机原档前满足同一条件，不能只查几个外层对象。
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    internal static int Validate(byte[] store, SoloProfile profile)
    {
        if (store is null || profile is null) throw Invalid();
        try
        {
            ReadOnlyMemory<byte> bytes = store;
            if (bytes.Span.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
            using var document = JsonDocument.Parse(bytes, Strict);
            var root = Object(document.RootElement);
            var owner = profile.Name;
            var accounts = new HashSet<string>(StringComparer.Ordinal);
            string? passwordHash = null;
            foreach (var row in ArrayOf(root, "Accounts"))
            {
                Object(row);
                string account = Text(row, "Id");
                if (!accounts.Add(account)) throw Invalid();
                if (row.TryGetProperty("Created", out var created)) _ = created.GetInt64();
                if (row.TryGetProperty("PasswordHash", out var hash))
                {
                    var stored = hash.GetString();
                    if (account == owner) passwordHash = stored;
                }
            }
            if (!MatchesCredential(profile, passwordHash))
                throw Invalid();

            var extra = RosterGrants(root, accounts);
            var roles = new HashSet<int>();
            var active = new HashSet<string>(StringComparer.Ordinal);
            var slots = new HashSet<(string, int)>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int count = 0;
            foreach (var row in ArrayOf(root, "Characters"))
            {
                Object(row);
                string account = Text(row, "AccountId");
                int id = Int(row, "Id"), slot = Int(row, "Slot");
                int level = Int(row, "Level"), job = Int(row, "Job");
                if (!accounts.Contains(account) || id is < 1 or > ushort.MaxValue ||
                    slot < 0 || slot >= RosterCapacity + extra.GetValueOrDefault(account) ||
                    level is < 1 or > 100 || job is < 0 or > 15 ||
                    !roles.Add(id) || !slots.Add((account, slot)) || !names.Add(Text(row, "Name")))
                    throw Invalid();
                using var state = JsonDocument.Parse(Text(row, "StateJson"), Strict);
                var body = Object(state.RootElement);
                // ParseState 允许单项缺失，分别按 1 级、基础职业 0 读取。
                bool hasLevel = body.TryGetProperty("level", out var lv);
                bool hasJob = body.TryGetProperty("job", out var profession);
                if ((!hasLevel && !hasJob) || (hasLevel ? lv.GetInt32() : 1) != level ||
                    (hasJob ? profession.GetInt32() : 0) != job) throw Invalid();
                // 旧角色可能尚未初始化装备。缺字段和已经脱空的 [] 都保留原样。
                if (body.TryGetProperty("inventory", out var bag)) _ = bag.GetArrayLength();
                if (body.TryGetProperty("equipment", out var gear)) _ = gear.GetArrayLength();
                active.Add(account);
                if (account == owner) count++;
            }
            if (root.TryGetProperty("NextCharId", out var next)) _ = next.GetInt32();
            if (root.TryGetProperty("LatestAuctionChange", out var change)) _ = change.GetGuid();
            CheckLedgers(root, active);
            CheckStoreTables(root);
            CheckOrders(root, extra);
            return count; // 合法的空账号保留 0，绝不改选其他账号。
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or
            ArgumentException or KeyNotFoundException or OverflowException or CryptographicException)
        {
            // 不向外传递解析器的原文、字段名、身份或凭据。
            throw Invalid();
        }
    }

    // 与 FreshRoot.CharStore.HashPassword / CheckPassword 使用相同的固定参数和定时安全比较。
    internal static bool MatchesCredential(SoloProfile profile, string? stored)
    {
        // 换机和离线修改均由调用者先定位唯一、精确匹配的账号。
        if (string.IsNullOrEmpty(stored)) return false;
        var pieces = stored.Split('$', 5);
        if (pieces.Length != 4 || pieces[0] != "pbkdf2-sha256" || pieces[1] != "100000" ||
            pieces[2].Length != 24 || pieces[3].Length != 44) return false;
        byte[] salt = Convert.FromBase64String(pieces[2]);
        byte[] expected = Convert.FromBase64String(pieces[3]);
        if (salt.Length != 16 || expected.Length != 32) return false;
        byte[] actual = Rfc2898DeriveBytes.Pbkdf2(profile.Proof, salt, 100000, HashAlgorithmName.SHA256, 32);
        try { return CryptographicOperations.FixedTimeEquals(actual, expected); }
        finally { CryptographicOperations.ZeroMemory(actual); }
    }

    // 旧档可没有账号账本，服务端会在首次读取时从角色初始化。
    private static void CheckLedgers(JsonElement root, HashSet<string> active)
    {
        if (root.TryGetProperty("AccountCera", out var cera) && cera.ValueKind != JsonValueKind.Null)
            foreach (var wallet in Object(cera).EnumerateObject())
                _ = wallet.Value.GetInt32();
        if (root.TryGetProperty("AccountCubes", out var cubes) && cubes.ValueKind != JsonValueKind.Null)
            foreach (var pair in Object(cubes).EnumerateObject())
            {
                // PrepareAccountCubes 仅对仍有角色的账号核对 12 个固定位置。
                bool inUse = active.Contains(pair.Name);
                if (!inUse && pair.Value.ValueKind == JsonValueKind.Null) continue;
                if (inUse && pair.Value.GetArrayLength() != 12) throw Invalid();
                foreach (var amount in pair.Value.EnumerateArray())
                    if (amount.GetInt64() < 0 && inUse) throw Invalid();
            }
    }

    // FreshRoot 在读角色前先反序列化整份 CharStore.FileDb。即使另一账号的表类型不符，
    // 也会使下次启动失败。只核对本版已有的表结构，缺省项目和未识别的新字段保持原样。
    private static void CheckStoreTables(JsonElement root)
    {
        void CheckValues<T>(string name)
        {
            if (!root.TryGetProperty(name, out var table) || table.ValueKind == JsonValueKind.Null) return;
            foreach (var pair in Object(table).EnumerateObject())
                _ = pair.Value.Deserialize<T>();
        }

        CheckValues<long>("FormerCharacterNames");
        CheckValues<int[]>("SharedCollectBoxes");
        CheckValues<Dictionary<byte,long>>("PremiumExpirations");
        CheckValues<string>("AccountCargoItems");
        CheckValues<int>("AccountCargoCapacity");
        CheckValues<string>("AdventureGroups");
        CheckValues<List<byte>>("AccountTutorialFlags");

        // 复杂玩法记录只检查字典与记录的外层类型，不在启动器重复实现玩法规则。
        foreach (string key in new[] { "JourneyKills", "BattlePass", "BladeSong", "DevilServices", "RoomControl",
            "PcRoomClaims", "RubyChests", "AdventureAccounts", "SocialAccounts", "NativeOptions" })
        {
            if (!root.TryGetProperty(key, out var table) || table.ValueKind == JsonValueKind.Null) continue;
            foreach (var item in Object(table).EnumerateObject())
                if (item.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null)) throw Invalid();
        }

        if (!root.TryGetProperty("Guilds", out var guilds) || guilds.ValueKind == JsonValueKind.Null) return;
        Object(guilds);
        if (guilds.TryGetProperty("Serial", out var serial)) _ = serial.GetInt32();
        foreach (string name in new[] { "Groups", "People" })
        {
            if (!guilds.TryGetProperty(name, out var table) || table.ValueKind == JsonValueKind.Null) continue;
            foreach (var item in Object(table).EnumerateObject())
                if (!int.TryParse(item.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out _) ||
                    item.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null)) throw Invalid();
        }
    }

    private static void CheckOrders(JsonElement root, Dictionary<string,int> extra)
    {
        if (!root.TryGetProperty("RosterOrders", out var orders) || orders.ValueKind == JsonValueKind.Null)
            return;
        foreach (var pair in Object(orders).EnumerateObject())
        {
            if (pair.Value.ValueKind == JsonValueKind.Null) continue;
            var order = Object(pair.Value);
            int capacity = RosterCapacity + extra.GetValueOrDefault(pair.Name);
            // DisplayRoster 忽略旧排序中的失效编号，允许新角色暂未排入列表。
            // 只拦会让普通排序或有效收藏位置 ToDictionary 失败的重复值。
            var used = new HashSet<int>();
            foreach (var item in ArrayOf(order, "Ordinary"))
                if (!used.Add(item.GetInt32())) throw Invalid();
            used.Clear();
            foreach (var item in Object(order.GetProperty("Favorites")).EnumerateObject())
            {
                int id = item.Value.GetInt32();
                if (!int.TryParse(item.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int slot))
                    throw Invalid();
                if (slot >= 1 && slot <= capacity && !used.Add(id)) throw Invalid();
            }
        }
    }

    private static JsonElement Object(JsonElement value)
        => value.ValueKind == JsonValueKind.Object ? value : throw Invalid();

    private static JsonElement.ArrayEnumerator ArrayOf(JsonElement value, string name)
        => value.GetProperty(name).EnumerateArray();

    private static string Text(JsonElement value, string name)
    {
        var text = value.GetProperty(name).GetString();
        return string.IsNullOrWhiteSpace(text) ? throw Invalid() : text;
    }

    private static int Int(JsonElement value, string name) => value.GetProperty(name).GetInt32();

    private static InvalidDataException Invalid() => new("存档内容不完整，或与配套的单机身份不匹配。");
}
