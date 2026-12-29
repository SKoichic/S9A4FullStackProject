#nullable enable
using System;
using System.Globalization;

internal static partial class BugLogSummary
{
    // 只识别本版写出的完整连接记录，不把队伍、槽位掩码或地图编号写进反馈包。
    private static readonly System.Text.RegularExpressions.Regex CompanionLinkLog = Pattern(
        @"\[companions\] local-link party=[1-9][0-9]{0,3} bind=(?:[02468]|1[024]) sync=(?:[02468]|1[024]) map=[0-9]{1,10} discovery=[01]\z");

    // 客户端组件只有本地时刻，没有日期。未识别正文不保留时刻或原文。
    private static Event? ClientEvent(string line, out string clock)
    {
        clock = "";
        if (line is null || line.Length <= 14 || line[12] != ' ' || line[13] != ' ') return null;

        Event? item = line.AsSpan(14) switch
        {
            "[init] bad MZ" => Error("[N01] 组件 · 主程序映像标记异常"),
            "[init] VERSION MISMATCH, hooks disabled" => Error("[N02] 组件 · 主程序版本不匹配"),
            "[init] hook failed, modules still started (framework-only mode)" =>
                Error("[N03] 组件 · 帧回调安装失败，已降级运行"),
            "[init] module start failed" => Error("[N04] 组件 · 模块启动失败"),
            "[init] ready" => Step("组件 · 初始化就绪"),

            "[shortcuts] invalid key file, sale, disassembly and room clear disabled" =>
                Error("[N16] 组件 · 快捷键配置无效，出售、分解和清房已停用"),
            "[shortcuts] v1 loaded" => Step("组件 · 典藏内辅已加载"),
            "[shortcuts] optional DLL missing or incompatible" =>
                Error("[N05] 组件 · 典藏内辅缺失或不兼容"),
            "[helper-menu] layout unavailable" => Error("[N06] 组件 · 助手菜单布局不可用"),
            "[helper-menu] incompatible native controls" => Error("[N17] 组件 · 典藏内辅原生控件不兼容"),
            "[companions] local member check failed, link suspended for this process" =>
                Error("[N18] 智能队友 · 本地成员核对失败，本次进程已暂停连接"),
            _ when CompanionLinkLog.IsMatch(line.AsSpan(14)) =>
                Step(line[^1]=='1' ? "智能队友 · 已应用本地连接，服务端已观察到发现帧"
                                    : "智能队友 · 已应用本地连接，暂未观察到发现帧"),
            "[growth] native choice unavailable, stopped" => Error("[N07] 组件 · 成长选项不可用"),
            "[growth] native choice visible" => Step("组件 · 成长选项已显示"),

            "[wide-fx] effect adaptation paused, retaining native drawing" =>
                Error("[N08] 组件 · 宽屏特效适配已暂停"),
            "[wide-option] unexpected layout, option monitor paused" =>
                Error("[N09] 组件 · 宽屏选项布局异常，已暂停监测"),
            "[wide-option] preference write or verification failed" =>
                Error("[N10] 组件 · 宽屏偏好写入或校验失败"),
            "[wide-option] preference not replaced" =>
                Error("[N19] 组件 · 真宽屏设置未写入，已恢复上次取景"),
            "[wide-option] preference replaced, readback unavailable" =>
                Error("[N20] 组件 · 真宽屏设置已写入，暂时无法回读"),
            "[wide-option] invalid preference after replacement, original view" =>
                Error("[N21] 组件 · 真宽屏设置写入后格式异常，已恢复原版取景"),
            "[wide-option] preference changed after replacement, using current value" =>
                Refusal("[N22] 组件 · 真宽屏设置写入后又有变动，已采用文件现值"),

            "[shortcuts] game message queue unavailable, using window notices" =>
                Error("[N11] 组件 · 游戏消息队列不可用，改用窗口提示"),
            "[shortcuts] unsupported client for game messages, using window notices" =>
                Error("[N12] 组件 · 客户端不支持游戏消息，改用窗口提示"),
            "[shortcuts] game message queue timeout, window fallback" =>
                Error("[N13] 组件 · 游戏消息队列超时，改用窗口提示"),
            "[shortcuts] game message view unavailable, window fallback" =>
                Error("[N14] 组件 · 游戏消息视图不可用，改用窗口提示"),
            "[shortcuts] could not enqueue game message, window fallback" =>
                Error("[N15] 组件 · 游戏消息入队失败，改用窗口提示"),
            _ => null
        };
        if (item is null) return null;

        const string format = "HH:mm:ss.fff";
        var stamp = line.AsSpan(0, 12);
        if (!TimeOnly.TryParseExact(stamp, format, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed)) return null;
        string canonical = parsed.ToString(format, CultureInfo.InvariantCulture);
        if (!stamp.SequenceEqual(canonical.AsSpan())) return null;
        clock = canonical;
        return item;
    }
}
