#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

// 只产出固定事件、校验后的时间和数值。不要把未识别行、错误原文、标签或路径写入摘要。
internal static partial class BugLogSummary
{
    private const int Limit = 160;
    private const string Clock = "yyyy-MM-dd HH:mm:ss";
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private enum Rank { Packet, Step, Refusal, Error }
    private readonly record struct Event(string Text, Rank Rank);
    private readonly record struct Row(long Order, DateTime? Time, string Text)
    {
        // 时间不明的两次进程事件不能推定发生在同一秒。
        internal (long, string) Key => (Time.HasValue ? 0L : Order, Text);
    }

    private static Event Step(string text) => new(text, Rank.Step);
    private static Event Error(string text) => new(text, Rank.Error);
    private static Event Refusal(string text) => new(text, Rank.Refusal);

    internal static string[] Summarize(string kind, IEnumerable<string> lines) => Summarize(kind,lines,out _);

    internal static string[] Summarize(string kind, IEnumerable<string> lines,out bool limited)
    {
        limited=false;
        if (kind is not ("launcher" or "service" or "bridge" or "client") || lines is null) return [];
        var errors = new Queue<Row>();
        var refusals = new Queue<Row>();
        var steps = new Queue<Row>();
        var nearby = new Queue<Row>();
        var tail = new Queue<Row>();
        long order = 0;
        Row? previous = null;
        DateTime? after = null;
        foreach (var raw in lines)
        {
            if (raw is null || raw.Length > 4096) continue;
            string line = kind=="client" ? raw : raw.TrimStart('\uFEFF').TrimEnd('\r');
            if (line.IndexOfAny(['\r','\n','\0','\u0085','\u2028','\u2029']) >= 0) continue;
            DateTime? time = null;
            Event? parsed;
            string? localClock=null;
            if (kind == "client")
            {
                parsed=ClientEvent(line,out var clock);
                localClock="日期未知 "+clock;
            }
            else if (kind == "bridge")
            {
                // LaunchReport.Status 允许 0–48 字前缀，后面必须有一个空格和完整进程事件。
                int split = line.LastIndexOf(" game-", StringComparison.Ordinal);
                if (split is < 0 or > 48) continue;
                parsed = Bridge(line[(split+1)..]);
                if (TryReadTime(line[..(split+1)], true, out var stamp, out var rest) && rest.Length == 0)
                    time = stamp;
            }
            else
            {
                if (!TryReadTime(line, false, out var stamp, out var body)) continue;
                time = stamp;
                parsed = kind switch
                {
                    "launcher" when body.StartsWith("[A] ", StringComparison.Ordinal) => Launcher(body[4..]),
                    "service" => Service(body),
                    _ => null
                };
            }
            if (parsed is not { } item) continue;
            var text = (localClock ?? time?.ToString(Clock, Invariant) ?? "时间未知") + " " + item.Text;
            if (text.Length > 180) continue;
            var row = new Row(++order, time, text);
            if (item.Rank == Rank.Packet)
            {
                limited |= Push(tail, row, 12);
                if (after is { } prior && Close(prior, time)) limited |= Push(nearby, row, 40);
                after = null;
                previous = row;
                continue;
            }
            if (item.Rank == Rank.Step)
            {
                limited |= Push(steps, row, Limit);
                continue;
            }
            limited |= Push(item.Rank == Rank.Error ? errors : refusals, row, Limit);
            // 相邻通信仅标出时序，不以它推断发生错误的角色或因果。
            if (previous is { } before && Close(before.Time, time)) limited |= Push(nearby, before, 40);
            previous = null;
            after = time;
        }
        int cap=kind is "bridge" or "client" ? Limit / 2 : Limit;
        var sampled=errors.Reverse().Concat(refusals.Reverse()).Concat(steps.Reverse())
            .Concat(nearby.Reverse()).Concat(tail.Reverse())
            .DistinctBy(r => r.Key).Take(cap+1).ToArray();
        limited |= sampled.Length>cap;
        return sampled.Take(cap).OrderBy(r => r.Order).Select(r => r.Text).ToArray();
    }

    private static bool Close(DateTime? a, DateTime? b) =>
        a is { } start && b is { } end && end >= start && (end - start).TotalSeconds <= 5;

    // 同秒同类去重不算超限。候选队列淘汰或最终超过条数都要告知。
    private static bool Push(Queue<Row> queue, Row row, int limit)
    {
        if (queue.Any(saved => saved.Key == row.Key)) return false;
        bool evict=queue.Count==limit;
        if (evict) queue.Dequeue();
        queue.Enqueue(row);
        return evict;
    }

    private static bool TryReadTime(string line, bool bridge, out DateTime time, out string body)
    {
        time = default;
        body = "";
        bool bracket = bridge && line.StartsWith('[');
        int first = bracket ? 1 : 0;
        int end = first + 19;
        if (line.Length <= end) return false;
        bool fractions = bridge && line[end] == '.';
        if (fractions) end += 4;
        if (line.Length <= end ||
            !DateTime.TryParseExact(line.AsSpan(first, end - first), fractions ? Clock + ".fff" : Clock,
                Invariant, DateTimeStyles.None, out time)) return false;
        if (bracket && line[end++] != ']') return false;
        if (line.Length <= end || line[end] != ' ') return false;
        body = line[(end+1)..];
        return true;
    }

    private static Regex Pattern(string pattern) =>
        new(@"\A" + pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex LaunchExit = Pattern(
        @"游戏进程 [0-9]{1,10} 在请求后 [0-9]{1,12} 毫秒退出，退出码 (0x[0-9A-Fa-f]{8}|未记录)，(尚未看到窗口|窗口已出现但未稳定)。\z");
    private static readonly Regex EarlyExit = Pattern(
        @"游戏在窗口就绪前退出，退出码 (0x[0-9A-Fa-f]{8})。(?:已重试一次，停止重试。)?\z");
    private static readonly Regex LaunchStage = Pattern(
        @"游戏启动中断，阶段 (1[0-5])，([A-Za-z0-9_.]+)。\z");
    private static readonly Regex ServiceExit = Pattern(
        @"服务端启动失败（退出码 (-?[0-9]{1,10})）。请查看服务端日志。\z");
    private static readonly Regex BridgeStatus = Pattern(
        @"game-(started|exited) pid=([0-9]{1,10})(?: exitCode=(0x[0-9A-Fa-f]{8}))?\z");

    private static string ExitCode(string field) => field.Length == 10 &&
        uint.TryParse(field.AsSpan(2), NumberStyles.AllowHexSpecifier, Invariant, out var code)
        ? "0x" + code.ToString("X8", Invariant) : "未记录";

    private static Event? Bridge(string body)
    {
        var status = BridgeStatus.Match(body);
        if (!status.Success || !int.TryParse(status.Groups[2].Value, NumberStyles.None, Invariant, out int pid)
            || pid <= 0) return null;
        if (status.Groups[1].Value == "started")
            return status.Groups[3].Success ? null : Step("启动组件 · 游戏进程已创建");
        if (!status.Groups[3].Success) return null;
        string code = ExitCode(status.Groups[3].Value);
        return code == "0x00000000" ? Step("启动组件 · 游戏退出 0x00000000")
            : Error("[L01] 启动组件 · 游戏退出 " + code);
    }

    private static Event? Launcher(string body)
    {
        if(LauncherIssue(body) is { } extra)return extra;
        var stage = LaunchStage.Match(body);
        if (stage.Success && stage.Groups[2].Length <= 100)
        {
            string step = stage.Groups[1].Value switch
            {
                "10" => "10 环境检查", "11" => "11 读取本机配置", "12" => "12 等待通信组件",
                "13" => "13 首次验证", "14" => "14 本机验证", _ => "15 请求启动"
            };
            return Error("[L02] 启动器 · 中断阶段 " + step + ExceptionSuffix(stage.Groups[2].Value));
        }
        var exit = LaunchExit.Match(body);
        if (exit.Success)
        {
            string step = exit.Groups[2].Value == "尚未看到窗口" ? "出现窗口前退出" : "窗口稳定前退出";
            return Error("[L03] 启动器 · " + step + "，退出码 " + ExitCode(exit.Groups[1].Value));
        }
        var early = EarlyExit.Match(body);
        if (early.Success) return Error("[L04] 启动器 · 窗口就绪前退出 " + ExitCode(early.Groups[1].Value));
        var serviceExit = ServiceExit.Match(body);
        if (serviceExit.Success && int.TryParse(serviceExit.Groups[1].Value, NumberStyles.AllowLeadingSign,
            Invariant, out int code)) return Error("[L05] 启动器 · 服务启动失败，退出码 " + code.ToString(Invariant));
        foreach (var (prefix, note) in LauncherSteps)
            if (body.StartsWith(prefix, StringComparison.Ordinal)) return note;
        return null;
    }

    private static readonly (string Prefix, Event Note)[] LauncherSteps =
    [
        ("启动本机服务端，进程号 ", Step("启动器 · 启动服务")),
        ("服务端已就绪。", Step("启动器 · 服务已就绪")),
        ("开始游戏，服务进程 ", Step("启动器 · 连接通信组件")),
        ("本机验证通过，正在请求启动游戏。", Step("启动器 · 本机验证通过")),
        ("游戏进程已创建，进程号 ", Step("启动器 · 已创建游戏进程")),
        ("游戏窗口已出现，启动用时 ", Step("启动器 · 窗口已就绪")),
        ("申请正常停服，进程号 ", Step("启动器 · 请求停服")),
        ("服务端已正常关闭。", Step("启动器 · 服务已关闭")),
        ("游戏已退出。需要备份时请打开存档管理。", Step("启动器 · 游戏已退出")),
        ("正在重试一次，沿用服务进程 ", Step("启动器 · 重试启动")),
        ("窗口出现前发生 0xC0000005，等待游戏退出后仅重试一次。", Error("[L06] 启动器 · 窗口前异常 0xC0000005")),
        ("等待游戏窗口超过 45 秒，", Error("[L07] 启动器 · 等待窗口超时 45 秒")),
        ("组件已应答，10 秒内未观察到本区游戏进程。", Error("[L08] 启动器 · 组件应答后 10 秒未见进程")),
        ("本机组件未接受游戏启动请求。", Error("[L09] 启动器 · 启动请求被拒绝")),
        ("游戏或服务端状态已改变。", Error("[L10] 启动器 · 阶段 10 环境状态改变")),
        ("请使用创建本机存档的 Windows 用户，", Error("[L11] 启动器 · 阶段 11 本机身份不匹配")),
        ("本机通信组件没有就绪。", Error("[L12] 启动器 · 阶段 12 通信组件未就绪")),
        ("首次建立单机档失败，", Error("[L13] 启动器 · 阶段 13 首次验证失败")),
        ("本机存档未能通过验证。", Error("[L14] 启动器 · 阶段 14 本机验证失败")),
        ("本机档案已就绪，但游戏未能启动。", Error("[L15] 启动器 · 阶段 15 未能启动游戏")),
        ("本机启动组件应答超时。", Error("[L16] 启动器 · 阶段 16 组件应答超时")),
        ("已通过本机验证，但未检测到游戏进程。", Error("[L17] 启动器 · 阶段 17 未见游戏进程")),
        ("游戏进程已提前退出，未能打开稳定的窗口。", Error("[L18] 启动器 · 阶段 18 游戏提前退出")),
        ("已检测到游戏进程，但还没有看到游戏窗口。", Error("[L19] 启动器 · 阶段 20 窗口未就绪")),
        ("未完成单机启动，", Error("[L20] 启动器 · 启动未完成")),
        ("等待就绪超过 30 秒。", Error("[L21] 启动器 · 等待服务超时 30 秒")),
        ("服务端仍在退出。未强制结束，", Error("[L22] 启动器 · 服务退出超时")),
        ("未能确认服务端正常退出。", Error("[L23] 启动器 · 未确认服务退出")),
        ("服务端已退出，请查看服务日志。", Error("[L24] 启动器 · 检测到服务退出")),
        ("界面消息暂不可用。", Error("[L25] 启动器 · 界面消息失败")),
        ("读取 MOD 选择失败。", Error("[L26] 启动器 · 读取 MOD 选择失败")),
        ("读取 MOD 恢复状态失败。", Error("[L27] 启动器 · 读取 MOD 恢复状态失败")),
        ("快捷助手设置未完成。", Error("[L28] 启动器 · 快捷助手设置失败")),
        ("典藏内辅设置未完成。", Error("[L28] 启动器 · 典藏内辅设置失败"))
    ];

    private static readonly Regex Protocol = Pattern(
        @"op (C2S|S2C) (game|channel) opcode=([0-9]{1,5}) body=[0-9]{1,9}(?: |\z)");
    private static readonly Regex Unknown = Pattern(
        @"(game unknown opcode=|channel unknown type=)([0-9]{1,5}) from=");
    private const string HandlerError = "DIAG game session handler error ";

    // 分段跳过远端和账号，避免在 NonBacktracking 中展开多个大范围重复。
    private static string ServiceException(string body, string prefix)
    {
        var field = body.AsSpan(prefix.Length);
        if (prefix == HandlerError)
        {
            int remoteEnd = field.IndexOf(' ');
            if (remoteEnd is < 1 or > 96) return "";
            field = field[(remoteEnd+1)..];
            const string marker = "account=";
            if (!field.StartsWith(marker, StringComparison.Ordinal)) return "";
            field = field[marker.Length..];
            int accountEnd = field.IndexOf(' ');
            if (accountEnd is < 1 or > 96) return "";
            field = field[(accountEnd+1)..];
        }
        int end = field.IndexOfAny(' ', ':');
        if (end >= 0) field = field[..end];
        if (field.Length is < 1 or > 100) return "";
        foreach (var c in field)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_' && c != '.') return "";
        return ExceptionSuffix(field.ToString());
    }

    // 始终从本地常量集返回类型名。未列入的异常只保留故障发生的环节。
    private static readonly HashSet<string> ExceptionKinds = new(StringComparer.Ordinal)
    {
        "Exception", "InvalidOperationException", "ArgumentException", "ArgumentOutOfRangeException",
        "ArgumentNullException", "NullReferenceException", "IndexOutOfRangeException", "KeyNotFoundException",
        "OverflowException", "InvalidCastException", "FormatException", "InvalidDataException", "JsonException",
        "IOException", "FileNotFoundException", "FileLoadException", "DirectoryNotFoundException",
        "EndOfStreamException", "PathTooLongException", "UnauthorizedAccessException", "Win32Exception",
        "SocketException", "HttpRequestException", "TimeoutException", "TaskCanceledException",
        "OperationCanceledException", "ObjectDisposedException", "NotSupportedException",
        "PlatformNotSupportedException", "OutOfMemoryException", "AccessViolationException", "COMException",
        "DllNotFoundException", "BadImageFormatException", "TypeInitializationException",
        "WebView2RuntimeNotFoundException", "AggregateException"
    };

    private static string ExceptionSuffix(string field)
    {
        string name = field[(field.LastIndexOf('.')+1)..];
        return ExceptionKinds.TryGetValue(name, out var known) ? " · " + known : "";
    }

    private static Event? Service(string body)
    {
        if (body.StartsWith("op ", StringComparison.Ordinal)) return Packet(body);
        if(ServiceIssue(body) is { } extra)return extra;
        if (body == "freshroot ready") return Step("服务端 · 已就绪");
        if (body == "freshroot stopped") return Step("服务端 · 已关闭");
        if (body == "stop timeout, no process was force-killed") return Error("[S01] 服务端 · 退出超时");
        if (body == "roster-image-save-failed") return Error("[S02] 服务端 · 角色背景保存失败");
        var unknown = Unknown.Match(body);
        if (unknown.Success && ushort.TryParse(unknown.Groups[2].Value, NumberStyles.None, Invariant, out ushort op))
        {
            bool channel = unknown.Groups[1].Value == "channel unknown type=";
            if (channel && op > byte.MaxValue) return null;
            return Refusal("[S30] " + (channel ? "频道" : "游戏") + " · 未识别请求 C" + op.ToString(Invariant));
        }
        foreach (var (prefix, label) in ExceptionSources)
        {
            if (!body.StartsWith(prefix, StringComparison.Ordinal)) continue;
            return Error(label + ServiceException(body, prefix));
        }
        foreach (var (prefix, note) in ServiceSteps)
            if (body.StartsWith(prefix, StringComparison.Ordinal)) return note;
        return null;
    }

    private static readonly (string Prefix, string Label)[] ExceptionSources =
    [
        ("本机服务异常退出 ", "[S31] 服务端 · 异常退出"),
        ("本机服务收尾失败 ", "[S46] 服务端 · 收尾失败"),
        ("entry indexes not ready: ", "[S32] 服务端 · 入口索引未就绪"),
        ("solo-profile verification failed: ", "[S33] 服务端 · 本机验证失败"),
        (HandlerError, "[S34] 游戏 · 会话处理异常"),
        ("DIAG auth-http connection error: ", "[S35] 登录 · 验证连接异常"),
        ("DIAG channel connection error: ", "[S36] 频道 · 连接异常"),
        ("DIAG relay connection error: ", "[S45] 中继 · 连接异常"),
        ("DIAG game connection error: ", "[S37] 游戏 · 连接异常"),
        ("DIAG miang-entry-save-rejected ", "[D01] 未央 · 入场保存未完成")
    ];

    private static readonly (string Prefix, Event Note)[] ServiceSteps =
    [
        ("preflight channel-script FAIL ", Error("[S03] 服务端 · 频道脚本检查失败")),
        ("preflight ports-unique FAIL ", Error("[S04] 服务端 · 端口重复")),
        ("preflight port-free FAIL ", Error("[S05] 服务端 · 端口不可用")),
        ("preflight local-file FAIL ", Error("[S06] 服务端 · 本地文件模式检查失败")),
        ("initialize-db FAIL ", Error("[S07] 服务端 · 初始化失败")),
        ("validate-db FAIL ", Error("[S08] 服务端 · 数据检查失败")),
        ("entry indexes ready in ", Step("服务端 · 入口索引就绪")),
        ("DIAG peer-handshake-header remote=", Error("[S09] 登录 · 初始通信校验失败")),
        ("DIAG auth-http handler error: ", Error("[S10] 登录 · 本机验证请求处理失败")),
        ("auth login-parse-fail ", Error("[S11] 登录 · 请求解析失败")),
        ("DIAG login-retry ", Refusal("[S12] 登录 · 未确认本次登录")),
        ("DIAG channel op17 sent op18, closing channel to=", Step("频道 · 已返回频道列表")),
        ("channel session closed ", Step("频道 · 连接关闭")),
        ("game session closed ", Step("游戏 · 连接关闭")),
        ("DIAG persist-quests FAILED char=", Error("[S13] 任务 · 在接任务保存失败")),
        ("DIAG tutorial-finished FAILED char=", Error("[S14] 教学 · 完成记录保存失败")),
        ("DIAG dungeon-select-invalid length=", Refusal("[S15] 地下城 · 选图数据格式无效")),
        ("DIAG dungeon-count-save-failed id=", Error("[S16] 地下城 · 次数保存失败")),
        ("weekly-mission-save-failed char=", Error("[S17] 任务 · 每周进度保存失败")),
        ("world-tree-progress-save-failed character=", Error("[S18] 活动 · 世界树进度保存失败")),
        ("danjin-journey-save-failed char=", Error("[S19] 活动 · 流浪之旅保存失败")),
        ("DIAG growth-action-save-failed char=", Error("[S20] 活动 · 成长进度保存失败")),
        ("DIAG blade-song clear-save-failed char=", Error("[S21] 活动 · 刃影通关保存失败")),
        ("DIAG blade-song mission-save-failed char=", Error("[S22] 活动 · 刃影任务保存失败")),
        ("DIAG level-acc clear-save-failed char=", Error("[S23] 活动 · 升级加速结算保存失败")),
        ("DIAG auction-load-failed path=", Error("[S24] 拍卖 · 读取失败")),
        ("DIAG auction-save-failed err=", Error("[S25] 拍卖 · 写入失败")),
        ("DIAG auction-bot-tick-failed err=", Error("[S26] 拍卖 · 定时处理失败")),
        ("GM saved but refresh failed char=", Error("[G10] 管理 · 保存后刷新失败"))
    ];

    private static Event? Packet(string body)
    {
        var match = Protocol.Match(body);
        if (!match.Success ||
            !ushort.TryParse(match.Groups[3].Value, NumberStyles.None, Invariant, out ushort op)) return null;
        bool channel = match.Groups[2].Value == "channel";
        if (channel && op > byte.MaxValue) return null;
        bool request = match.Groups[1].Value == "C2S";
        var context = (channel ? "频道" : "游戏") + (request ? " · C2S " : " · S2C ") + op.ToString(Invariant);
        if (channel || request) return new Event(context, Rank.Packet);

        // 方向和编号来自协议头。只识别固定的答复标签，不输出日志中的标签或后续字段。
        int end = body.IndexOf(' ', match.Length);
        if (end < 0) end = body.Length;
        if (end <= match.Length || end - match.Length > 56) return new Event(context, Rank.Packet);
        string tag = body[match.Length..end];
        if(ProgressIssue(op,tag,context) is { } extra)return extra;
        return (op, tag) switch
        {
            (1, "fail-login-parse" or "fail-login-unconfirmed") => Refusal("[P01] " + context + " · 登录拒绝"),
            (4, "fail-select" or "fail-unconfirmed4") => Refusal("[P02] " + context + " · 选角拒绝"),
            (5, "fail-create" or "fail-create-name" or "fail-create-namelen" or "fail-create-job" or
                "fail-create-short" or "fail-create-full" or "fail-unconfirmed5") => Refusal("[P03] " + context + " · 建角拒绝"),
            (16, "ack-select-dungeon16") => Step(context + " · 选图应答"),
            (16, "wisdom-ticket-rejected16") => Refusal("[P04] " + context + " · 智慧引导门票拒绝"),
            (16, "oculus-entry-denied16" or "dark-admission-denied16" or "watcher-entry-denied16" or
                "guild-denied16" or "bastet-denied16" or "soul-rush-denied16" or "neo-entry-denied16" or
                "revelation-denied16" or "sanctuary-entry-denied16" or "awakening-entry-denied16" or
                "harlem-hell-denied16" or "forest-entry-denied16" or "blackcrow-entry-denied16") =>
                    Refusal("[P05] " + context + " · 入场拒绝"),
            (19, "fail-op19-nochar" or "fail-op19-move") => Refusal("[P06] " + context + " · 移动物品拒绝"),
            (23, "repair-denied23") => Refusal("[P07] " + context + " · 修理拒绝"),
            (28, "skillslot28-persistfail") => Error("[P08] " + context + " · 技能栏保存失败"),
            (31, "quest-accept31-not-saved") => Error("[P09] " + context + " · 接取保存失败"),
            (31, "quest-accept31-ineligible" or "quest-accept31-requirements" or "quest-accept31-completed" or
                "dana-mission-area31") => Refusal("[P10] " + context + " · 接取拒绝"),
            (33, "npc-quest33-rejected" or "siroco-range-rejected33" or "quest-trigger33-unproven") =>
                Refusal("[P11] " + context + " · 任务触发拒绝"),
            (34, "quest-finish-rejected34" or "quest-session-rejected34") =>
                Refusal("[P12] " + context + " · 任务交付拒绝"),
            (42, "ack-exit42") => Step(context + " · 退出地下城应答"),
            (44, "use-stackable-savefail44") => Error("[P13] " + context + " · 使用物品保存失败"),
            (44, "use-stackable-invalid44" or "equipment-tool-denied44" or "equipment-select-denied44") =>
                Refusal("[P14] " + context + " · 使用物品拒绝"),
            (45, "ordinary-prey-denied45" or "sirocco-room-denied45" or "oculus-room-denied45" or
                "blackcrow-room-denied45" or "fiendwar-room-denied45" or "prey-room-denied45" or
                "growth-room-denied45" or "episode-path-denied45") => Refusal("[P15] " + context + " · 房间移动拒绝"),
            (1860, "ilrustrea-mission-denied1860") => Refusal("[P16] " + context + " · 每日委托拒绝"),
            (1919, "weekly-claim-denied-1919") => Refusal("[P17] " + context + " · 每周领取拒绝"),
            _ => new Event(context, Rank.Packet)
        };
    }
}
