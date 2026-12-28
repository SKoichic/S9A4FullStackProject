#if CN100_SHORTCUTS
#nullable enable
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace FreshRoot;

// GB-80: 智能队友的游戏内聊天指令 (/ai /队友 /隊友) 与 GM 工作台入口。
// 两条入口都在 _testCommandGate 内按 cid 找到在线角色，再调用与 1.2 面板
// 相同的 CompanionSettingsAsync，不要求 loopback、单人或 pressed 时间窗。
public sealed partial class GameServer
{
    // GB-83: 38.9.12.0 客户端把以「/」开头的聊天当作内置聊天命令（/w /tr /帮助 …）在本地处理，
    // 未知的「/ai」不会以 op17 送到服务端。因此主指令改为不带斜杠的「ai」，
    // 「队友 / 隊友」同样可用；斜杠写法仍保留，供客户端未拦截时使用。
    // 只接受整句等于指令，或指令后紧跟空白再接子指令，避免误判普通聊天。
    private static readonly string[] CompanionChatPrefixes =
    {
        "ai", "队友", "隊友",
        "/ai", "/队友", "/隊友", "／ai", "／队友", "／隊友"
    };

    internal static bool TryMatchCompanionChatPrefix(string text, out string rest)
    {
        rest = "";
        string trimmed = (text ?? "").Trim();
        foreach (string prefix in CompanionChatPrefixes)
        {
            if (trimmed.Equals(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            if (trimmed.Length > prefix.Length &&
                trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                char.IsWhiteSpace(trimmed[prefix.Length]))
            {
                rest = trimmed[prefix.Length..].Trim();
                return true;
            }
        }
        return false;
    }

    private static string CompanionStatusText(string? status) => status switch
    {
        "disabled" => "智能队友功能目前未启用。",
        "character" => "角色状态已变化，请稍后再试。",
        "town" => "只能在城镇、且未加入真人队伍/团本时编辑智能队友（副本中不可修改）。",
        "party" => "目前无法组队：请确认在城镇、未加入真人队伍，且队友等级不超过本人。",
        "conflict" => "队友设定刚刚被修改，请重新输入指令再试。",
        "nameinvalid" => "名字无效：最多 12 个字符（GBK 12 字节），只能用中文、英文、数字和「·」。",
        "nametaken" => "这个名字已被使用，请换一个。",
        "version" or "invalid" => "指令参数不正确，输入「ai」查看用法。",
        "busy" => "服务器忙碌，请稍后再试。",
        _ => "操作失败（" + (status ?? "unknown") + "）。"
    };

    private static string? CompanionJsonStatus(object result)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result));
        return doc.RootElement.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
    }

    private static JsonElement CompanionJson(object value) => JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone();

    private static string CompanionHexText(string? hex)
    {
        if (string.IsNullOrEmpty(hex)) return "";
        try { return CompanionNameUtf8.GetString(Convert.FromHexString(hex)); }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException) { return ""; }
    }

    private static string CompanionPhaseText(string phase) => phase switch
    {
        "Town" => "城镇",
        "Dungeon" or "DungeonSelect" => "副本",
        _ => phase
    };

    // ---------- 游戏内聊天指令 ----------

    private async Task<bool> TryCompanionChatAsync(Stream stream, GameSession s, byte[] body)
    {
        if (body.Length < 9 || body[0] is not (2 or 3) || !CurrentPlayer(s) || s.Selected == null) return false;
        int at = 7;
        if (!NativeSocialText.Read(body, ref at, 120, out string raw) || at != body.Length) return false;
        if (!TryMatchCompanionChatPrefix(raw, out string rest)) return false;
        var args = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int cid = s.Selected.Id;
        List<string> lines;
        // GB-83b: op17 聊天已在 DispatchAsync 內持有 _testCommandGate（SemaphoreSlim 不可重入）。
        // 舊寫法在這裡再次等待同一把鎖，必定等滿 3000ms 逾時，每次都回「服务器忙碌」。
        // 已在序列化上下文內就直接執行；只有不在上下文內時才自行取鎖。
        bool owns = !_testCommandContext.Value;
        if (owns && !await _testCommandGate.WaitAsync(3000))
        {
            lines = new() { "智能队友 · 服务器忙碌，请稍后再试。" };
        }
        else
        {
            if (owns) _testCommandContext.Value = true;
            try { lines = await CompanionChatCommandAsync(s, cid, args); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _log.Write($"DIAG companion-chat-failed char={cid} error={ex.GetType().Name}");
                lines = new() { "智能队友 · 操作失败，请稍后再试。" };
            }
            finally
            {
                if (owns) { _testCommandContext.Value = false; _testCommandGate.Release(); }
            }
        }
        // GB-83b: 回覆送到普通對話框（N12 mode 3，只發給本人），不再走系統框 opcode 488。
        await SendAsync(stream, s, 1, 17, new byte[] { 1 }, "chat-ack17");
        byte group = ChannelOp1For(s)[7];
        foreach (string line in lines)
        {
            var packet = ChatAreaPacket(3, (ushort)cid, group, "智能队友", line, null);
            await SendAsync(stream, s, 0, 12, packet, "companion-chat-normal");
        }
        _log.Write($"DIAG companion-chat char={cid} args={args.Length} lines={lines.Count} channel=normal");
        return true;
    }

    private static List<string> CompanionHelpLines() => new()
    {
        "【智能队友】在城镇聊天输入以下指令（ai、队友、隊友 通用，不要加斜杠，不会被其他人看到）：",
        "· ai list 或 ai 列表 —— 查看可选队友与目前队伍",
        "· ai on 或 ai 开 —— 开启智能队友（尚未选人时自动挑选）",
        "· ai off 或 ai 关 —— 解散智能队友",
        "· ai set 1 2 3 或 ai 1 2 3 —— 指定 1~3 位队友并立即开启",
        "· ai rename 编号 新名字 或 ai 改名 编号 新名字 —— 改名（最多12字符/GBK 12字节）",
        "可带人数：未满30级 1 位、30-59级 2 位、60级起 3 位；共 63 位可选。",
        "仅在城镇、且未加入真人队伍/团本时可编辑；进入副本后队友会一起作战。",
    };

    private async Task<(JsonElement? State, string? Error)> CompanionReadStateAsync(GameSession s, int focus)
    {
        object result = await CompanionSettingsAsync(s, CompanionJson(new { action = "companionlist", v = 12, cid = s.Selected!.Id, focus }), false);
        string? status = CompanionJsonStatus(result);
        if (status != "companions") return (null, CompanionStatusText(status));
        return (CompanionJson(result), null);
    }

    private async Task<List<string>> CompanionChatCommandAsync(GameSession s, int cid, string[] args)
    {
        var lines = new List<string>();
        if (s.Selected?.Id != cid || !CurrentPlayer(s)) { lines.Add("智能队友 · 角色状态已变化，请稍后再试。"); return lines; }
        string cmd = args.Length == 0 ? "help" : args[0].ToLowerInvariant();
        string[] rest = args.Skip(1).ToArray();
        if (cmd is "help" or "帮助" or "幫助" or "?" or "？") return CompanionHelpLines();

        if (cmd is "list" or "列表" or "清單" or "清单")
        {
            var (state, error) = await CompanionReadStateAsync(s, 1);
            if (state == null) { lines.Add("智能队友 · " + error); return lines; }
            var st = state.Value;
            int capacity = st.GetProperty("capacity").GetInt32();
            int[] slots = { st.GetProperty("a").GetInt32(), st.GetProperty("b").GetInt32(), st.GetProperty("c").GetInt32() };
            bool enabled = st.GetProperty("enabled").GetInt32() == 1;
            bool formed = st.GetProperty("formed").GetInt32() == 1;
            bool editable = st.GetProperty("editable").GetInt32() == 1;
            string team = string.Join("、", slots.Where(id => id > 0).Select(id => id + "." + CompanionTeamName(s, id)));
            lines.Add($"智能队友 · 等级 {s.Selected!.Level}，可带 {capacity} 位；开关：{(enabled ? "开" : "关")}；目前队伍：{(team.Length == 0 ? "（未选）" : team)}{(formed ? "（已组队）" : "")}");
            lines.Add($"目前{(editable ? "可以" : "不可以")}编辑（需在城镇且未加入真人队伍）。");
            var row = new List<string>();
            for (int id = 1; id <= CompanionRoster.Count; id++)
            {
                var p = CompanionRoster.Profile(id);
                row.Add($"{id}.{CompanionTeamName(s, id)}({p.Profession})");
                if (row.Count == 4 || id == CompanionRoster.Count) { lines.Add(string.Join(" ", row)); row.Clear(); }
            }
            return lines;
        }

        if (cmd is "on" or "开" or "開" or "开启" or "開啟")
        {
            var (state, error) = await CompanionReadStateAsync(s, 1);
            if (state == null) { lines.Add("智能队友 · " + error); return lines; }
            var st = state.Value;
            int capacity = st.GetProperty("capacity").GetInt32();
            int[] slots = { st.GetProperty("a").GetInt32(), st.GetProperty("b").GetInt32(), st.GetProperty("c").GetInt32() };
            var active = slots.TakeWhile(id => id != 0).ToList();
            if (capacity <= 0) { lines.Add("智能队友 · 目前等级无法携带队友。"); return lines; }
            if (active.Count == 0)
                active = Enumerable.Range(1, CompanionRoster.Count).Take(capacity).ToList();
            if (active.Count > capacity)
                active = active.Take(capacity).ToList();
            return await CompanionApplyAsync(s, st, 1, active, "已开启智能队友");
        }

        if (cmd is "off" or "关" or "關" or "关闭" or "關閉" or "解散")
        {
            var (state, error) = await CompanionReadStateAsync(s, 1);
            if (state == null) { lines.Add("智能队友 · " + error); return lines; }
            var st = state.Value;
            int[] slots = { st.GetProperty("a").GetInt32(), st.GetProperty("b").GetInt32(), st.GetProperty("c").GetInt32() };
            return await CompanionApplyAsync(s, st, 0, slots.TakeWhile(id => id != 0).ToList(), "已解散智能队友");
        }

        if (cmd is "rename" or "改名")
        {
            if (rest.Length < 2 || !int.TryParse(rest[0], out int id)) { lines.Add("智能队友 · 用法：ai rename 编号 新名字"); return lines; }
            string name = string.Join(" ", rest.Skip(1)).Trim();
            var (ok, message) = await CompanionRenameAsync(s, id, name, reset: name is "-" or "重置" or "重設");
            lines.Add("智能队友 · " + message);
            return lines;
        }

        // /ai set 1 2 3 或 /ai 1 2 3
        string[] ids = cmd is "set" or "指定" or "设置" or "設置" ? rest : args;
        if (ids.Length is >= 1 and <= 3 && ids.All(x => int.TryParse(x, out _)))
        {
            var picked = ids.Select(int.Parse).ToList();
            var (state, error) = await CompanionReadStateAsync(s, 1);
            if (state == null) { lines.Add("智能队友 · " + error); return lines; }
            var st = state.Value;
            int capacity = st.GetProperty("capacity").GetInt32();
            if (picked.Any(id => id < 1 || id > CompanionRoster.Count)) { lines.Add($"智能队友 · 编号需在 1~{CompanionRoster.Count} 之间。输入「ai list」查看。"); return lines; }
            if (picked.Distinct().Count() != picked.Count) { lines.Add("智能队友 · 不能重复选择同一位队友。"); return lines; }
            if (picked.Count > capacity) { lines.Add($"智能队友 · 目前等级最多可带 {capacity} 位队友。"); return lines; }
            return await CompanionApplyAsync(s, st, 1, picked, "已设定智能队友");
        }

        lines.Add("智能队友 · 无法识别的指令。");
        lines.AddRange(CompanionHelpLines());
        return lines;
    }

    private string CompanionTeamName(GameSession s, int id)
    {
        if (id < 1 || id > CompanionRoster.Count || s.Selected == null) return "";
        var team = _store.ReadCompanions(s.Selected);
        return team?.DisplayName(id) ?? CompanionNames.Default(id);
    }

    private async Task<List<string>> CompanionApplyAsync(GameSession s, JsonElement st, int enabled, List<int> active, string okText)
    {
        var lines = new List<string>();
        int Slot(int i) => i < active.Count ? active[i] : 0;
        object result = await CompanionSettingsAsync(s, CompanionJson(new
        {
            action = "companionsave", v = 12, cid = s.Selected!.Id, focus = 1,
            rev = st.GetProperty("rev").GetInt32(), enabled,
            a = Slot(0), b = Slot(1), c = Slot(2)
        }), true);
        string? status = CompanionJsonStatus(result);
        if (status != "companions") { lines.Add("智能队友 · " + CompanionStatusText(status)); return lines; }
        var after = CompanionJson(result);
        int[] slots = { after.GetProperty("a").GetInt32(), after.GetProperty("b").GetInt32(), after.GetProperty("c").GetInt32() };
        string team = string.Join("、", slots.Where(id => id > 0).Select(id => id + "." + CompanionTeamName(s, id)));
        bool formed = after.GetProperty("formed").GetInt32() == 1;
        lines.Add($"智能队友 · {okText}：{(enabled == 1 ? "开" : "关")}；队伍：{(team.Length == 0 ? "（未选）" : team)}{(enabled == 1 ? (formed ? "（已组队）" : "（尚未组队）") : "")}");
        return lines;
    }

    private async Task<(bool Ok, string Message)> CompanionRenameAsync(GameSession s, int id, string name, bool reset)
    {
        if (id < 1 || id > CompanionRoster.Count) return (false, $"编号需在 1~{CompanionRoster.Count} 之间。");
        var (state, error) = await CompanionReadStateAsync(s, id);
        if (state == null) return (false, error ?? "读取失败");
        var st = state.Value;
        int[] slots = { st.GetProperty("a").GetInt32(), st.GetProperty("b").GetInt32(), st.GetProperty("c").GetInt32() };
        var active = slots.TakeWhile(x => x != 0).ToArray();
        int enabled = st.GetProperty("formed").GetInt32();
        string hex = reset ? "" : Convert.ToHexString(CompanionNameUtf8.GetBytes(name));
        object result = await CompanionSettingsAsync(s, CompanionJson(new
        {
            action = "companionsave", v = 12, cid = s.Selected!.Id, focus = id,
            rev = st.GetProperty("rev").GetInt32(), enabled,
            a = active.Length > 0 ? active[0] : 0, b = active.Length > 1 ? active[1] : 0, c = active.Length > 2 ? active[2] : 0,
            namehex = hex
        }), true);
        string? status = CompanionJsonStatus(result);
        if (status != "companions") return (false, CompanionStatusText(status));
        string now = CompanionTeamName(s, id);
        return (true, reset ? $"已将 {id} 号队友名字重置为「{now}」。" : $"已将 {id} 号队友改名为「{now}」。");
    }

    // ---------- GM 工作台入口（经 127.0.0.1:18082 GM 通道） ----------

    internal async Task<object> CompanionGmAsync(string operation, JsonElement payload)
    {
        if (operation == "companion-gm-online")
        {
            var list = new List<object>();
            foreach (var pair in _online.ToArray().OrderBy(p => p.Key))
            {
                var s = pair.Value;
                if (!CurrentPlayer(s) || s.Selected is not { } row || row.Id != pair.Key) continue;
                list.Add(new { cid = row.Id, name = row.Name, level = (int)row.Level, job = row.Job, phase = s.Phase,
                    phaseText = CompanionPhaseText(s.Phase), editable = CanEditCompanions(s) });
            }
            return new { online = list, count = list.Count };
        }

        int cid = payload.TryGetProperty("cid", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out int parsed) ? parsed : 0;
        if (cid <= 0) throw new InvalidOperationException("缺少角色 cid。");
        if (!await _testCommandGate.WaitAsync(3000)) throw new InvalidOperationException("服务器忙碌，请稍后再试。");
        _testCommandContext.Value = true;
        try
        {
            if (!_online.TryGetValue(cid, out var s) || !CurrentPlayer(s) || s.Selected?.Id != cid)
                throw new InvalidOperationException("该角色目前不在线。");
            if (operation == "companion-gm-rename")
            {
                int id = payload.TryGetProperty("id", out var i) && i.TryGetInt32(out int pid) ? pid : 0;
                string name = payload.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? (n.GetString() ?? "").Trim() : "";
                bool reset = payload.TryGetProperty("reset", out var r) && r.ValueKind == JsonValueKind.True;
                if (!reset && name.Length == 0) throw new InvalidOperationException("请输入新名字。");
                var (ok, message) = await CompanionRenameAsync(s, id, name, reset);
                if (!ok) throw new InvalidOperationException(message);
                return await CompanionGmStateAsync(s, message);
            }
            if (operation == "companion-gm-save")
            {
                var (state, error) = await CompanionReadStateAsync(s, 1);
                if (state == null) throw new InvalidOperationException(error);
                int Read(string f) => payload.TryGetProperty(f, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int x) ? x : 0;
                int enabled = Read("enabled") == 1 ? 1 : 0;
                var active = new[] { Read("a"), Read("b"), Read("c") }.TakeWhile(x => x != 0).ToList();
                if (enabled == 1 && active.Count == 0)
                    active = Enumerable.Range(1, CompanionRoster.Count).Take(Math.Max(0, state.Value.GetProperty("capacity").GetInt32())).ToList();
                var lines = await CompanionApplyAsync(s, state.Value, enabled, active, enabled == 1 ? "已套用并组队" : "已解散队友");
                string message = lines.FirstOrDefault() ?? "";
                if (!message.Contains("已套用") && !message.Contains("已解散")) throw new InvalidOperationException(message.Replace("智能队友 · ", ""));
                return await CompanionGmStateAsync(s, message.Replace("智能队友 · ", ""));
            }
            return await CompanionGmStateAsync(s, null);
        }
        finally { _testCommandContext.Value = false; _testCommandGate.Release(); }
    }

    private async Task<object> CompanionGmStateAsync(GameSession s, string? message)
    {
        var (state, error) = await CompanionReadStateAsync(s, 1);
        if (state == null) throw new InvalidOperationException(error);
        var st = state.Value;
        var row = s.Selected!;
        var team = _store.ReadCompanions(row);
        var roster = new List<object>();
        for (int id = 1; id <= CompanionRoster.Count; id++)
        {
            var p = CompanionRoster.Profile(id);
            var progress = team?.Roster.FirstOrDefault(x => x.Id == id);
            roster.Add(new { id, name = team?.DisplayName(id) ?? CompanionNames.Default(id), profession = p.Profession,
                job = p.Job, level = progress?.Level ?? 0, custom = team?.IsCustomName(id) ?? false });
        }
        return new
        {
            cid = row.Id, name = row.Name, level = (int)row.Level, phase = s.Phase, phaseText = CompanionPhaseText(s.Phase),
            editable = st.GetProperty("editable").GetInt32() == 1,
            enabled = st.GetProperty("enabled").GetInt32(), formed = st.GetProperty("formed").GetInt32(),
            capacity = st.GetProperty("capacity").GetInt32(), rev = st.GetProperty("rev").GetInt32(),
            a = st.GetProperty("a").GetInt32(), b = st.GetProperty("b").GetInt32(), c = st.GetProperty("c").GetInt32(),
            roster, message
        };
    }
}
#endif
