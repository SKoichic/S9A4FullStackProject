#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// 入口只接收 GameRuntime 的独立 state 目录。页面不传路径、账号、角色原文或备份文件名。
internal sealed class OfflineSaveTransaction
{
    internal sealed class Error(string message) : Exception(message) { }

    private const int MaxStore = 256 * 1024 * 1024;
    private const int MaxStateToken = 16 * 1024 * 1024;
    private const int MaxReceipt = 32 * 1024 * 1024;
    private const string Changed = "存档已有变化，请刷新角色并重新预览。";
    private const string Invalid = "存档结构不完整或存在重复记录，已停止操作。";
    private const string NoUndo = "没有匹配当前角色和存档版本的离线修改备份。";
    private const string BadUndo = "离线修改备份损坏、被占用或无法验证，已停止操作。";
    private const string Failed = "无法安全读写存档，请检查是否已退出游戏、目录权限及磁盘空间。";
    private static readonly byte[] Purpose = "100CN.OfflineSave.v1"u8.ToArray();
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    private readonly string state;
    private readonly string store;
    private readonly string folder;
    private readonly Action requireIdle;
    private readonly Action? requireFresh;

    internal OfflineSaveTransaction(string stateDirectory, Action requireIdle, Action? requireFresh = null)
    {
        if (!Path.IsPathFullyQualified(stateDirectory) || stateDirectory.StartsWith(@"\\", StringComparison.Ordinal))
            throw new Error("请使用本机独立存档目录。");
        state = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateDirectory));
        store = Path.Combine(state, "store.json");
        folder = Path.Combine(state, "离线修改备份");
        this.requireIdle = requireIdle ?? throw new ArgumentNullException(nameof(requireIdle));
        this.requireFresh = requireFresh;
    }

    internal (string Revision, T[] Characters) Read<T>(Func<JsonObject,T> project) =>
        Locked(null, view => (view.Version, view.Rows.Select(c => project(c.Row)).ToArray()));

    internal (string Revision, string Backup) Save(string revision, int characterId,
        Action<JsonObject> apply, bool confirmed)
    {
        Confirm(confirmed, revision);
        return Locked(revision, view =>
        {
            var target = view.Find(characterId);
            var edited = (JsonObject)target.Row.DeepClone();
            apply(edited);
            var next = Guard(() => Edit(view, target, edited), Invalid);
            return Publish(view, target, next.Bytes, next.FatigueDay);
        });
    }

    internal (string Backup, T Before) ReadRestore<T>(string revision, int characterId, Func<JsonObject,T> project)
    {
        if (string.IsNullOrEmpty(revision)) throw new Error(Changed);
        return Locked(revision, view =>
        {
            var target = view.Find(characterId);
            var undo = LoadUndo(view, target);
            T before = project(undo.Row);
            CheckDay(undo.FatigueDay);
            return (undo.Token, before);
        });
    }

    internal (string Revision, string Backup) Restore(string revision, int characterId, string backup, bool confirmed)
    {
        Confirm(confirmed, revision);
        return Locked(revision, view =>
        {
            var target = view.Find(characterId);
            var undo = LoadUndo(view, target);
            if (undo.Token != backup) throw new Error("备份已发生变化，请重新预览恢复内容。");
            return Publish(view, target, undo.Bytes, undo.FatigueDay, backup);
        });
    }

    private static void Confirm(bool confirmed, string revision)
    {
        if (!confirmed) throw new Error("请先核对预览，再确认本次操作。");
        if (string.IsNullOrEmpty(revision)) throw new Error(Changed);
    }

    // 原始系统异常可能含路径、账号或 JSON 片段。界面只显示固定提示。
    // 桥接层自己的 requireIdle、project、apply 在 Guard 外执行。
    private static T Guard<T>(Func<T> work, string message)
    {
        try { return work(); }
        catch (Error) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            InvalidDataException or CryptographicException or JsonException or FormatException or
            InvalidOperationException or KeyNotFoundException or ArgumentException or OverflowException or
            NotSupportedException or System.Security.SecurityException)
        { throw new Error(message); }
    }

    private static void CheckPath(string path)
    {
        // 也检查失效的重解析点。不能用 File.Exists 为假推断可安全新建。
        string? parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent)) CheckPath(parent);
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new Error("存档或备份路径含有链接，已停止操作。");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    // 与存档管理的换机操作共用 server.lock。只看固定标记的属性，绝不打开或清理标记。
    // 仅“文件不存在”可放行。目录、重解析点、权限错误及目录失效均不能证明换机已结束。
    private void RequireSettled()
    {
        try
        {
            CheckPath(state);
            _ = File.GetAttributes(Path.Combine(state, "solo-transfer.pending"));
        }
        catch (FileNotFoundException) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException or NotSupportedException or Error) { }
        throw new Error("换机尚未完成或无法确认状态，请先到存档管理选择「撤销换机」恢复原档。");
    }

    private T Locked<T>(string? expected, Func<View,T> action)
    {
        using var gate = Guard(() =>
        {
            CheckPath(state);
            if (!Directory.Exists(state)) throw new Error("尚未找到独立单机存档。");
            string path = Path.Combine(state, "server.lock");
            CheckPath(path);
            return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }, "独立存档正在使用或无法锁定，请退出游戏和服务后重试。");
        requireIdle();
        RequireSettled();

        // SoloProfile.Open 只读取，绝不 Prepare/Complete。保持身份文件不可写直到本次操作结束。
        using var profileLock = Guard(() =>
        {
            string path = Path.Combine(state, SoloProfile.FileName);
            CheckPath(path);
            return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }, "缺少本机身份或身份文件正在使用。");
        var view = Guard(() =>
        {
            if (profileLock.Length is <1 or >16384) throw new Error("本机身份文件长度异常。");
            byte[] identity = SHA256.HashData(profileLock);
            var profile = SoloProfile.Open(state);
            try
            {
                if (profile.NewProfile) throw new Error("本机身份尚未完成首次登录。");
                string account = profile.Name;
                return Guard(() =>
                {
                    byte[] bytes = ReadFile(store, MaxStore);
                    string version = Version(account, identity, bytes);
                    if (expected != null && expected != version) throw new Error(Changed);
                    return Parse(bytes, account, identity, version, profile);
                }, Failed);
            }
            finally { profile.Clear(); }
        }, "本机身份不可用，请使用创建此存档的 Windows 用户。");
        return action(view);
    }

    private static byte[] ReadFile(string path, int maximum)
    {
        CheckPath(path);
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length <= 0 || file.Length > maximum) throw new InvalidDataException();
        byte[] data = new byte[checked((int)file.Length)];
        file.ReadExactly(data);
        return data;
    }

    private static string Version(string account, byte[] identity, byte[] data)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(account + "\0"));
        hash.AppendData(identity);
        hash.AppendData(data);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private sealed record Character(int Id, int Index, JsonObject Row);
    private sealed record View(byte[] Bytes, string Account, byte[] Identity, string Version, List<Character> Rows)
    {
        internal Character Find(int id) => Rows.Find(c => c.Id == id)
            ?? throw new Error("所选角色不在本机账号中，请刷新后重试。");
    }

    private static int Header(byte[] data) => data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;

    private static View Parse(byte[] bytes, string account, byte[] identity, string version, SoloProfile profile)
    {
        using var doc = JsonDocument.Parse(bytes.AsMemory(Header(bytes)), Strict);
        var root = doc.RootElement;
        // 版本摘要只能识别文件变更。同名账号更新过凭据时仍须重新核对，不能仅按名称放行。
        int accounts = 0;
        string? passwordHash = null;
        foreach (var row in root.GetProperty("Accounts").EnumerateArray())
        {
            if (row.GetProperty("Id").GetString() != account) continue;
            accounts++;
            if (row.TryGetProperty("PasswordHash", out var hash) && hash.ValueKind == JsonValueKind.String)
                passwordHash = hash.GetString();
        }
        if (accounts != 1 || !SoloTransferCheck.MatchesCredential(profile, passwordHash))
            throw new Error("独立存档与本机身份不一致，已停止操作。");

        var ids = new HashSet<int>();
        var local = new List<Character>();
        int index = -1;
        foreach (var row in root.GetProperty("Characters").EnumerateArray())
        {
            index++;
            int id = row.GetProperty("Id").GetInt32();
            if (id <= 0 || !ids.Add(id)) throw new Error(Invalid);
            if (row.GetProperty("AccountId").GetString() != account) continue;
            // 单独解析，回调拿不到 Parent 或其他账号的角色。
            var copy = JsonNode.Parse(row.GetRawText())!.AsObject();
            Validate(copy);
            local.Add(new Character(id, index, copy));
        }
        return new View(bytes, account, identity, version, local);
    }

    private static void Validate(JsonObject row)
    {
        if (row["Level"]?.GetValue<int>() is not (>= 1 and <= 100) ||
            row["StateJson"]?.GetValue<string>() is not { Length: > 0 } json ||
            Encoding.UTF8.GetByteCount(json) > MaxStateToken) throw new Error(Invalid);
        using var doc = JsonDocument.Parse(json, Strict);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new Error(Invalid);
    }

    // 在原始 UTF-8 中仅定位 StateJson。多账号、未知字段、数值文本、转义和空白均不经重序列化。
    private readonly record struct Segment(int Start, int Length)
    {
        internal int End => Start + Length;
        internal byte[] Copy(byte[] bytes) => bytes.AsSpan(Start, Length).ToArray();
    }

    private static Segment Locate(byte[] bytes, Segment parent, string? name, int index = -1)
    {
        var reader = new Utf8JsonReader(bytes.AsSpan(parent.Start, parent.Length));
        if (!reader.Read()) throw new Error(Invalid);
        int at = 0;
        while (reader.Read() && reader.TokenType is not (JsonTokenType.EndObject or JsonTokenType.EndArray))
        {
            bool match = name == null ? at++ == index : reader.ValueTextEquals(name);
            if (name != null && !reader.Read()) break;
            int start = checked((int)reader.TokenStartIndex);
            reader.Skip();
            if (match) return new Segment(parent.Start + start, checked((int)reader.BytesConsumed) - start);
        }
        throw new Error(Invalid);
    }

    private static Segment Target(View view, Character c)
    {
        byte[] data = view.Bytes;
        int start = Header(data);
        var characters = Locate(data, new Segment(start, data.Length-start), "Characters");
        var row = Locate(data, characters, null, c.Index);
        var token = Locate(data, row, "StateJson");
        if (token.Length > MaxStateToken) throw new Error("该角色数据过大，无法安全备份。");
        return token;
    }

    private static byte[] Replace(byte[] bytes, Segment token, byte[] value)
    {
        if (value.Length is <2 or >MaxStateToken) throw new Error(Invalid);
        int size = checked(bytes.Length - token.Length + value.Length);
        if (size > MaxStore) throw new Error("修改后的存档过大，已停止操作。");
        var result = new byte[size];
        bytes.AsSpan(0,token.Start).CopyTo(result);
        value.AsSpan().CopyTo(result.AsSpan(token.Start));
        bytes.AsSpan(token.End).CopyTo(result.AsSpan(token.Start+value.Length));
        return result;
    }

    private static void CheckDay(string? day)
    {
        if (day != null && day != OfflineSaveRole.ServiceDay(DateTimeOffset.UtcNow))
            throw new Error("已跨过每日疲劳刷新时间，请进入游戏刷新并重新预览。");
    }

    private static JsonObject StateOf(JsonObject row) =>
        JsonNode.Parse(row["StateJson"]!.GetValue<string>())!.AsObject();

    private static string? CheckEdit(JsonObject original, JsonObject edited, bool restoring)
    {
        Validate(edited);
        if (edited.Count != original.Count || original.Any(p => p.Key != "StateJson" &&
            (!edited.ContainsKey(p.Key) || !JsonNode.DeepEquals(p.Value, edited[p.Key]))))
            throw new Error("不可修改等级、角色身份或其他角色属性。");

        var a = StateOf(original);
        var b = StateOf(edited);
        static long? Number(JsonObject obj, string key)
        {
            // gm_sp 是有符号的预算差额。没有该键与显式 null 不等价。
            if (key == "gm_sp" && !obj.ContainsKey(key)) return null;
            if (obj[key] is not JsonValue v || !v.TryGetValue<long>(out var n) ||
                (key == "gm_sp" ? n is < int.MinValue or > int.MaxValue : n < 0))
                throw new Error(Invalid);
            return n;
        }
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in new[] { "gold", "exp", "fatigue", "gm_sp" })
        {
            if (Number(a,key) != Number(b,key)) keys.Add(key == "gm_sp" ? "sp" : key);
            a.Remove(key);
            b.Remove(key);
        }
        if (!JsonNode.DeepEquals(a,b)) throw new Error("存档中含有未获准修改的字段。");
        if (keys.Count == 0) throw new Error("角色数据没有变化。");

        var now = DateTimeOffset.UtcNow;
        string? day = null;
        if (keys.Contains("fatigue"))
        {
            day = OfflineSaveRole.ServiceDay(now);
            if (a["fatigue_day"]?.GetValue<string>() != day)
                throw new Error(restoring
                    ? "这笔操作包含上个刷新日的疲劳，已不能整笔还原。"
                    : "疲劳记录与今天不符，请先在游戏里刷新。");
        }

        // 复用相同的等级经验区间、钱包上限和 SP 预算，以原始行重算允许的结果。
        // 撤销后的逆向备份方向相反。只在受保护的撤销流程中允许交换前后状态复核。
        bool CanProduce(JsonObject from, JsonObject to)
        {
            try
            {
                var requested = OfflineSaveRole.Read(to, now).Fields.Where(f => keys.Contains(f.Key))
                    .ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
                if (requested.Count != keys.Count) return false;
                var copy = (JsonObject)from.DeepClone();
                OfflineSaveRole.Apply(copy, requested, () => now);
                return JsonNode.DeepEquals(StateOf(copy), StateOf(to));
            }
            catch (OfflineSaveRole.Error) { return false; }
        }
        if (!CanProduce(original,edited) && !(restoring && CanProduce(edited,original)))
            throw new Error("本次角色数值超出可修改范围，或对应的记录已不能还原。");
        return day;
    }

    private static (byte[] Bytes, string? FatigueDay) Edit(View view, Character target, JsonObject edited)
    {
        string? day = CheckEdit(target.Row, edited, restoring: false);
        string text = edited["StateJson"]!.GetValue<string>();
        return (Replace(view.Bytes, Target(view,target), JsonSerializer.SerializeToUtf8Bytes(text)), day);
    }

    // 索引仅由本次持锁读取的角色 ID 和整档摘要生成，不用页面参数构造路径。
    // 同一精确版本再次出现时，以最近一次成功到达此版本的逆操作为准。
    private string ReceiptPath(int id, string version) =>
        Path.Combine(folder, id.ToString(CultureInfo.InvariantCulture) + "-" + version + ".undo");

    private sealed record Receipt(int CharacterId, string Before, string After, byte[] Old);
    private sealed record Undo(string Token, byte[] Bytes, JsonObject Row, string? FatigueDay);

    private static byte[] Protect(Receipt receipt)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(receipt);
        try { return ProtectedData.Protect(plain, Purpose, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static Receipt Unprotect(byte[] data)
    {
        var plain = ProtectedData.Unprotect(data, Purpose, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<Receipt>(plain) ?? throw new Error(BadUndo); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private Undo LoadUndo(View view, Character target) => Guard(() =>
    {
        string path = ReceiptPath(target.Id, view.Version);
        byte[] data;
        try { data = ReadFile(path, MaxReceipt); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        { throw new Error(NoUndo); }
        var receipt = Unprotect(data);
        if (receipt.CharacterId != target.Id || receipt.After != view.Version ||
            receipt.Before == view.Version || receipt.Old is not { Length: >=2 and <= MaxStateToken })
            throw new Error(BadUndo);
        // 只接收单个 JSON 字符串，原角色行的等级、身份和所有其他属性保持不变。
        var row = (JsonObject)target.Row.DeepClone();
        row["StateJson"] = JsonSerializer.Deserialize<string>(receipt.Old);
        string? day = CheckEdit(target.Row, row, restoring: true);
        byte[] before = Replace(view.Bytes, Target(view, target), receipt.Old);
        if (Version(view.Account, view.Identity, before) != receipt.Before) throw new Error(BadUndo);
        return new Undo(Convert.ToHexString(SHA256.HashData(data)), before, row, day);
    }, BadUndo);

    private (string Revision, string Backup) Publish(View view, Character target, byte[] next,
        string? fatigueDay, string? restoreToken = null)
    {
        RequireSettled();
        string after = Version(view.Account, view.Identity, next);
        if (view.Version == after) throw new Error("角色数据没有变化。");
        string path = ReceiptPath(target.Id, after);
        CheckDay(fatigueDay);
        byte[] receipt = Guard(() =>
        {
            CheckPath(folder);
            Directory.CreateDirectory(folder);
            CheckPath(path);
            var original = Target(view, target).Copy(view.Bytes);
            var bytes = Protect(new Receipt(target.Id, view.Version, after, original));
            if (bytes.Length > MaxReceipt) throw new Error("备份过大，已停止操作。");
            return bytes;
        }, BadUndo);

        using var stagedBackup = Guard(() => Pending.Create(path, receipt), BadUndo);
        using var stagedStore = Guard(() => Pending.Create(store, next), Failed);
        // 编辑和落盘可能耗时，先复核占用、原档和逆操作，确认能还原才发布。
        requireIdle();
        RequireSettled();
        using var live = Guard(() => OpenCurrent(view), Failed);
        Guard(() =>
        {
            stagedBackup.Verify(receipt);
            var saved = Unprotect(receipt);
            if (saved.Before != view.Version || saved.After != after || saved.CharacterId != target.Id ||
                saved.Old is not { Length: >=2 and <= MaxStateToken }) throw new Error(BadUndo);
            var nextView = new View(next,view.Account,view.Identity,after,view.Rows);
            if (!Replace(next, Target(nextView, target), saved.Old).AsSpan().SequenceEqual(view.Bytes))
                throw new Error(BadUndo);
            CheckDay(fatigueDay);
            return true;
        }, BadUndo);

        // 最后一次进程核查可能耗时。持有原件读锁，等回调结束后再核对撤销来源和待写字节。
        // 仅凭回调前的结果会把等待期间被改写或截断的临时件发布到主档。
        requireIdle();
        Guard(() =>
        {
            if (restoreToken != null)
            {
                var source = ReadFile(ReceiptPath(target.Id, view.Version), MaxReceipt);
                if (Convert.ToHexString(SHA256.HashData(source)) != restoreToken) throw new Error(BadUndo);
            }
            if ((File.GetAttributes(store) & FileAttributes.ReadOnly) != 0) throw new Error(Failed);
            return true;
        }, Failed);
        CheckDay(fatigueDay);
        RequireSettled();
        requireFresh?.Invoke();
        // 同一精确版本可能已有逆向回执。保留受本机保护的原始字节，直到主档替换成功。
        var prior = Guard<byte[]?>(() =>
        {
            try { return ReadFile(path, MaxReceipt); }
            catch (FileNotFoundException) { return null; }
        }, BadUndo);
        string token = Convert.ToHexString(SHA256.HashData(receipt));
        Guard(() =>
        {
            stagedBackup.Verify(receipt);
            stagedBackup.Publish(liveStore: false);
            return true;
        }, BadUndo);
        try
        {
            using var published = Guard(() =>
            {
                CheckPath(path);
                var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                try
                {
                    if (!Matches(file, receipt)) throw new Error(BadUndo);
                    return file;
                }
                catch { file.Dispose(); throw; }
            }, BadUndo);
            return Guard(() =>
            {
                stagedStore.Verify(next);
                CheckDay(fatigueDay);
                RequireSettled();
                requireFresh?.Invoke();
                // 直到最后替换之前都持有原档只读锁。绝不跨线程操作 UI。
                live.Dispose();
                stagedStore.Publish(liveStore: true);
                return (after, token);
            }, Failed);
        }
        catch
        {
            // 仅在主档仍是旧版本、回执仍是本次写入时回退索引。状态不明保留现场。
            Guard(() =>
            {
                using var unchanged = OpenCurrent(view);
                if (!ReadFile(path,MaxReceipt).AsSpan().SequenceEqual(receipt)) throw new Error(BadUndo);
                if (prior == null) File.Delete(path);
                else
                {
                    using var previous = Pending.Create(path,prior);
                    previous.Verify(prior);
                    previous.Publish(liveStore: false);
                }
                return true;
            }, BadUndo);
            throw;
        }
    }

    private FileStream OpenCurrent(View view)
    {
        CheckPath(store);
        var file = File.Open(store, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!Matches(file, view.Bytes)) throw new Error(Changed);
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    private static bool Matches(FileStream stream, byte[] expected)
    {
        if (stream.Length != expected.Length) return false;
        Span<byte> buffer = stackalloc byte[8192];
        for (int at = 0; at < expected.Length;)
        {
            int count = Math.Min(buffer.Length, expected.Length - at);
            stream.ReadExactly(buffer[..count]);
            if (!buffer[..count].SequenceEqual(expected.AsSpan(at,count))) return false;
            at += count;
        }
        return true;
    }

    private sealed class Pending(string temp, string destination) : IDisposable
    {
        private bool owned;

        internal static Pending Create(string destination, byte[] bytes)
        {
            string temp = Path.Combine(Path.GetDirectoryName(destination)!, $".offline-{Guid.NewGuid():N}.tmp");
            CheckPath(temp);
            var item = new Pending(temp,destination);
            try
            {
                using var writer = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                item.owned = true;
                writer.Write(bytes);
                writer.Flush(flushToDisk: true);
                return item;
            }
            catch
            {
                item.Dispose();
                throw;
            }
        }

        internal void Verify(byte[] expected)
        {
            CheckPath(temp);
            using var file = File.Open(temp, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!Matches(file,expected)) throw new Error("写入核对失败，原存档未替换。");
        }

        internal void Publish(bool liveStore)
        {
            CheckPath(temp);
            CheckPath(destination);
            if (liveStore) File.Replace(temp, destination, null);
            else File.Move(temp, destination, overwrite: true);
            owned = false;
        }

        public void Dispose()
        {
            if (!owned) return;
            try { CheckPath(temp); File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Error) { }
        }
    }
}
