using System.Globalization;

internal static partial class BugLogSummary
{
    private static Event? LauncherIssue(string body)
    {
        if(body.StartsWith(BugOperation.Prefix,StringComparison.Ordinal))
        {
            string code=body[BugOperation.Prefix.Length..];
            if(BugOperation.Describe(code) is not { } label)return null;
            return code[3..] is "01" or "08" or "12" or "13" or "14" or "17" ? Refusal(label) : Error(label);
        }
        if(body.StartsWith("游戏进程 ",StringComparison.Ordinal))
        {
            int separator=body.IndexOf(' ',5);
            if(separator is >=6 and <=15 &&
               int.TryParse(body.AsSpan(5,separator-5),NumberStyles.None,Invariant,out int pid) && pid>0)
            {
                string tail=body[(separator+1)..];
                if(tail.StartsWith("恢复处理器分配时遇到问题。",StringComparison.Ordinal))
                    return Error("[L29] 启动兼容 · 恢复处理器分配时发生异常");
                if(tail.StartsWith("未应用启动兼容调度。",StringComparison.Ordinal))
                    return Error("[L30] 启动兼容 · 未应用调度");
                if(tail.StartsWith("首次看到窗口，请求后 ",StringComparison.Ordinal))return Step("启动器 · 首次观察到游戏窗口");
                if(tail=="未确认恢复原处理器分配。")return Error("[L31] 启动兼容 · 未确认调度恢复");
                if(tail=="已启用短时启动兼容调度。")return Step("启动兼容 · 已启用短时调度");
                if(tail=="已恢复原处理器分配。")return Step("启动兼容 · 已恢复原调度");
            }
        }
        // 先匹配具体失败，再处理通用前缀。任何未知的错误说明和文件名都不拼入结果。
        foreach(var (prefix,note) in LauncherIssues)
            if(body.StartsWith(prefix,StringComparison.Ordinal))return note;
        return body switch
        {
            "换机档已导入并回读。下次开始游戏时将加载导入的账号。"=>Step("换机 · 导入已回读"),
            "已恢复中断前的本机文件。"=>Step("换机 · 已恢复中断前的数据"),
            "已恢复上一次切换前的本机文件，撤销前的进度也已保留。"=>Step("换机 · 已撤销切换"),
            "本机还没有可撤销的换机记录。"=>Step("换机 · 无可撤销记录"),
            "GM 管理正在准备本机服务。"=>Step("管理 · 准备本机服务"),
            "缺少运行文件"=>Error("[L32] 启动器 · 运行文件缺失"),
            "游戏进程仍在运行，正在等待窗口完成初始化。"=>Step("启动器 · 等待窗口初始化"),
            "游戏或服务状态已变化，已取消自动重试。"=>Refusal("[L33] 启动器 · 状态改变，停止重试"),
            "准备期间服务或游戏状态发生变化，已取消本次启动。"=>Refusal("[L34] 启动器 · 准备阶段状态改变"),
            "游戏或服务状态已变化，请稍候再试。"=>Refusal("[L35] 启动器 · 运行状态已变化"),
            "未认领已退出或无法核实的游戏进程。"=>Step("启动器 · 未认领进程"),
            _=>null
        };
    }

    private static readonly (string Prefix,Event Note)[] LauncherIssues=
    [
        ("本地界面加载失败。等待本地界面超过 15 秒。",Error("[L36] 启动器 · 界面等待超时")),
        ("本地界面加载失败。页面加载未完成。",Error("[L37] 启动器 · 页面导航失败")),
        ("本地界面加载失败。本地界面进程异常。",Error("[L38] 启动器 · 界面进程异常")),
        ("本地界面加载失败。",Error("[L39] 启动器 · 界面加载失败")),
        ("服务端频道应指向本机",Error("[L40] 启动器 · 频道配置不符")),
        ("游戏组件没有指向本机",Error("[L41] 启动器 · 组件配置不符")),
        ("跳过启动兼容调度，无法确认本机组件版本或处理器组。",Error("[L42] 启动兼容 · 运行条件未确认")),
        ("无法读取本机服务状态。",Error("[L43] 启动器 · 服务状态不可读")),
        ("无法确认角色已保存，保留服务和启动器。",Error("[L44] 启动器 · 退出时保存状态未确认")),
        ("上次 MOD 切换尚未完成，",Refusal("[L45] 启动器 · 资源操作待恢复")),
        ("游戏启动条件已变化，",Refusal("[L46] 启动器 · 启动条件改变")),
        ("服务端或游戏状态已变化，",Refusal("[L47] 启动器 · 服务或游戏状态改变")),
        ("GM 回执后刷新中断　",Error("[G34] 管理 · 回执已返回，启动器刷新中断")),
        ("GM 管理　本机服务应答超时，",Error("[G01] 管理 · 本机服务应答超时")),
        ("GM 管理　GM 数据格式不符，",Error("[G02] 管理 · 数据格式不符")),
        ("GM 管理　结果未确认，",Error("[G03] 管理 · 操作结果未确认")),
        ("GM 管理　",Refusal("[G04] 管理 · 操作未完成")),
        ("GM 物品目录暂未预载，",Error("[G05] 管理 · 物品目录预载未完成")),
        ("活动资源状态暂时不可用。",Error("[G06] 管理 · 活动资源状态不可用")),
        ("图标覆盖包不可读。",Error("[G07] 管理 · 图标覆盖包不可读")),
        ("跳过无效图标 ",Error("[G08] 管理 · 忽略无效图标"))
    ];

    // 发现帧只说明中继已收到请求，不能据此认定客户端绑定或房间同步成功。
    private static readonly System.Text.RegularExpressions.Regex CompanionDiscoveryLog = Pattern(
        @"DIAG companion-discovery peer=[1-9][0-9]{0,9} party=[1-9][0-9]{0,3} slots=[1-3]\z");
    private static readonly System.Text.RegularExpressions.Regex CompanionUnsettledLog = Pattern(
        @"MOD-0020 combat char=[0-9]{1,5} dungeon=[0-9]{1,5} kills=[0-9]{1,10} clear=(?:True|False) saved=False\z");

    private static Event? ServiceIssue(string body)
    {
        if(CompanionDiscoveryLog.IsMatch(body))return Step("智能队友 · 中继已收到发现帧");
        if(CompanionUnsettledLog.IsMatch(body))return Refusal("[D25] 智能队友 · 本次战斗未提交成长");
        if(body=="DIAG quest-helper contract read deferred")return Error("[Q05] 任务助手 · 契约读取推迟");
        if(body=="DIAG quest-helper mailbox deferred")return Error("[Q06] 任务助手 · 邮箱处理推迟");
        if(body=="solo-profile rejected")return Refusal("[S38] 本机服务 · 本地验证未通过");
        foreach(var (prefix,note) in ServiceIssues)
            if(body.StartsWith(prefix,StringComparison.Ordinal))return note;
        if(!body.StartsWith("gm ",StringComparison.Ordinal))return null;
        int split=body.IndexOf(' ',3);
        if(split is <4 or >28)return null;
        string op=body[3..split];
        string outcome=body[(split+1)..];
        // ok 只表示管道已处理，不证明送达、刷新或持久化。共用查询也可能来自退出流程。
        if(outcome=="ok")return op switch
        {
            "gm-panel"=>Step("管理 · 控制台读取请求已处理"),
            "gm-panel-edit"=>Step("管理 · 控制台修改请求已处理"),
            _=>null
        };
        if(!outcome.StartsWith("error=",StringComparison.Ordinal))return null;
        return op switch
        {
            "convenience-get"=>Error("[G31] 便捷设置 · 读取未完成"),
            "convenience-set"=>Error("[G32] 便捷设置 · 更新未完成"),
            "convenience-shortcut"=>Error("[G33] 便捷设置 · 快捷操作未完成"),
            "gm-panel"=>Error("[G11] 管理 · 控制台读取未完成"),
            "gm-panel-edit"=>Error("[G12] 管理 · 控制台修改未完成"),
            "status" or "characters"=>Error("[G13] 本机服务 · 共用状态查询未完成"),
            "gold-status" or "cera-status" or "fatigue-status"=>Error("[G14] 管理 · 角色数值查询未完成"),
            "gold" or "cera" or "level" or "fatigue"=>Error("[G15] 管理 · 角色数值修改未完成"),
            "quests" or "quest-preview"=>Error("[G16] 管理 · 任务查询未完成"),
            "quest-complete" or "quest-uncomplete" or "quest-level" or "quest-dungeons"=>
                Error("[G17] 管理 · 任务调整未完成"),
            "events-status"=>Error("[G18] 管理 · 活动查询未完成"),
            "events-update"=>Error("[G19] 管理 · 活动修改未完成"),
            "gm-counts" or "gm-gear" or "gm-history"=>Error("[G20] 管理 · 次数、装备或历史查询未完成"),
            "gm-count-set"=>Error("[G21] 管理 · 次数修改未完成"),
            "gm-gear-set"=>Error("[G22] 管理 · 装备修改未完成"),
            "gm-undo"=>Error("[G23] 管理 · 撤销未完成"),
            "inbox" or "item-options" or "receipt" or "full-receipt"=>Error("[G24] 管理 · 收件箱或发放查询未完成"),
            "mail"=>Error("[G25] 管理 · 单件入包未完成"),
            "full-prepare"=>Error("[G26] 管理 · 批量准备未完成"),
            "full-mail"=>Error("[G27] 管理 · 批量入包未完成"),
            "test-clear-room-now"=>Error("[G28] 管理 · 调试操作未完成"),
            _=>null
        };
    }

    private static readonly (string Prefix,Event Note)[] ServiceIssues=
    [
        ("MOD-0020 departure-skipped dungeon=",Error("[D26] 智能队友 · 未能随队出发")),
        ("MOD-0020 room-not-projected dungeon=",Error("[D27] 智能队友 · 房间内队员显示未同步")),
        ("MOD-0020 growth-not-saved char=",Error("[D28] 智能队友 · 成长保存异常")),
        ("companion-town-appearance owner=",Error("[D29] 智能队友 · 城镇队员外观生成异常")),
        ("DIAG miang-return-pending char=",Error("[D12] 未央 · 返还待处理")),
        ("DIAG raid-auction-stop actor=",Error("[D13] 攻坚 · 竞拍中止")),
        ("festival-raid-progress-save-deferred char=",Error("[D14] 活动 · 攻坚进度待保存")),
        ("recommended-clear-save-deferred char=",Error("[D15] 推荐地下城 · 通关进度待保存")),
        ("forest-clear-cancelled dungeon=",Refusal("[D16] 森林 · 结算取消")),
        ("DIAG raid-combat-inactive op=",Refusal("[D17] 攻坚 · 战斗状态不符")),
        ("DIAG oculus-time-expired party=",Refusal("[D18] 洞察之眼 · 已到期或已结束")),
        ("DIAG oculus-move-denied char=",Refusal("[D19] 洞察之眼 · 移动未通过")),
        ("DIAG anton-reject char=",Refusal("[D20] 安徒恩 · 操作未通过")),
        ("DIAG anton-clear-reject char=",Refusal("[D21] 安徒恩 · 通关未确认")),
        ("postgres set-accepted-quests failed, using file fallback: ",Error("[Q07] 任务 · 接取记录转入备用保存流程")),
        ("postgres set-tutorial-finished failed, using file fallback: ",Error("[Q08] 教学 · 完成记录转入备用保存流程")),
        ("freshroot starting backend=",Step("服务端 · 开始启动")),
        ("DIAG auth-http loop error: ",Error("[S39] 登录 · 本机验证监听失败")),
        ("gm pipe unavailable: ",Error("[S40] 本机服务 · 通道不可用")),
        ("gm connection closed: ",Step("本机服务 · 通道连接已关闭")),
        ("gm pipe listener stopped: ",Error("[S41] 本机服务 · 通道监听中止")),
        ("DIAG relay-closed peer=",Step("本机服务 · 中继连接已关闭")),
        ("存档写入失败，保留上次存档。",Error("[S42] 服务端 · 持久化失败，已保留上次记录")),
        ("GM 副本设置无法加载，保留原文件并使用默认规则。",Error("[G29] 管理 · 副本设置加载失败，使用默认规则")),
        ("DIAG gm-mail-enhance-rejected char=",Refusal("[G30] 管理 · 单件入包不支持打造")),
        ("DIAG story progress pending dungeon=",Error("[Q01] 剧情 · 通关进度待提交")),
        ("Past quests kept unchanged char=",Refusal("[Q02] 任务 · 过去任务未变更")),
        ("DIAG soul-tournament reward not committed quest=",Error("[Q03] 任务 · 奖励未提交")),
        ("DIAG guide-reward-repair-pending char=",Error("[Q04] 任务 · 引导奖励补发待处理")),
        ("DIAG oculus-award-pending char=",Error("[D02] 洞察之眼 · 奖励待发")),
        ("DIAG next-room45 DROP id=",Refusal("[D03] 地下城 · 房间移动请求被忽略")),
        ("DIAG raid-clear-unconfirmed kind=",Refusal("[D04] 攻坚 · 通关未确认")),
        ("ruby-save-deferred char=",Error("[D05] 红玉 · 进度待保存")),
        ("DIAG guild-retry46 id=",Refusal("[D06] 公会地下城 · 等待重试")),
        ("DIAG hope-save-deferred id=",Error("[D07] 代号希望 · 进度待保存")),
        ("DIAG card-claim-deferred char=",Error("[D08] 翻牌 · 领取待处理")),
        ("DIAG raid-stage-save-deferred id=",Error("[D09] 攻坚 · 阶段记录待保存")),
        ("weekly-reward skipped dungeon=",Error("[D10] 周常 · 特殊奖励跳过")),
        ("DIAG special-party persistence rejected: ",Error("[D11] 特殊地下城 · 队伍记录未提交")),
        ("DIAG special-party save rolled back: ",Error("[D22] 特殊地下城 · 队伍记录写入已回退")),
        ("DIAG blade-song commit rolled back: ",Error("[D23] 刃影 · 进度提交已回退")),
        ("DIAG interrupted-fatigue-save char=",Error("[D24] 地下城 · 中断后疲劳记录保存异常")),
        ("DIAG relay-rejected-header peer=",Refusal("[S43] 中继 · 连接头未通过检查")),
        ("DIAG level100-mail-deferred id=",Error("[S44] 满级邮件 · 投递待处理"))
    ];
}
