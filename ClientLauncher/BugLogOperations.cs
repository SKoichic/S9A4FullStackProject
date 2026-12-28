using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// 这些动作原来只有弹窗或页面回执。只把常量表生成的编号交给日志，不接受异常文本或页面输入。
internal static class BugOperation
{
    private static readonly Dictionary<string,string> Actions = new(StringComparer.Ordinal)
    {
        ["TX"]="换机导出", ["TI"]="换机导入", ["TU"]="换机撤销",
        ["EL"]="离线列表", ["ER"]="离线读取", ["EP"]="修改预览",
        ["EB"]="还原预览", ["EA"]="确认修改", ["EU"]="确认还原"
    };

    private static readonly Dictionary<string,string> Causes = new(StringComparer.Ordinal)
    {
        ["01"]="运行状态不允许", ["02"]="文件访问受限", ["03"]="读写未完成",
        ["04"]="格式校验失败", ["05"]="本机保护操作失败", ["06"]="未通过数据检查",
        ["07"]="数据包校验失败", ["08"]="重复导入已拦截", ["09"]="上次操作中断",
        ["10"]="写入中断，待恢复", ["11"]="切换未完成，已保留原数据",
        ["12"]="预览或数据已变化", ["13"]="预览已过期", ["14"]="请求条件不符",
        ["15"]="离线事务未完成", ["16"]="字段检查未通过", ["17"]="无匹配的还原记录",
        ["18"]="还原记录无法验证", ["19"]="写入核对失败，未替换原件", ["99"]="结果未确认"
    };

    internal const string Prefix="BUG-EVENT ";
    internal static string? Describe(string code)
    {
        if(code.Length!=5 || code[2]!='-' || !Actions.TryGetValue(code[..2],out var action) ||
           !Causes.TryGetValue(code[3..],out var cause))return null;
        bool transfer=code[0]=='T';
        if(code[3..] is ("07" or "08") && code[..2]!="TI")return null;
        if(code[..2]=="TX" && code[3..] is ("10" or "11"))return null;
        if(transfer && code[3..] is ("12" or "13" or "14" or "15" or "16" or "17" or "18" or "19"))return null;
        if(!transfer && code[3..] is ("05" or "06" or "07" or "08" or "09" or "10" or "11"))return null;
        return $"[{code}] {action} · {cause}";
    }

    // 本机查看器会按“警告/失败”等关键词筛选。只有完整、已知的操作编号才补充显示文字。
    internal static string DisplayLogLine(string line)
    {
        const string head=" [A] "+Prefix;
        if(line.Length!=19+head.Length+5 ||
           !line.AsSpan(19).StartsWith(head,StringComparison.Ordinal) ||
           !DateTime.TryParseExact(line.AsSpan(0,19),"yyyy-MM-dd HH:mm:ss",
               CultureInfo.InvariantCulture,DateTimeStyles.None,out _))return line;
        string code=line[^5..];
        if(Describe(code) is not { } detail)return line;
        string notice=code[3..] is "01" or "08" or "12" or "13" or "14" or "17" ? "警告" : "操作未能完成";
        return line[..19]+" [A] "+notice+" "+detail;
    }

    internal static string? GetCode(string action,Exception? error)
    {
        string? area=action switch
        {
            "exportTransfer"=>"TX", "importTransfer"=>"TI", "undoTransfer"=>"TU",
            "list"=>"EL", "read"=>"ER", "preview"=>"EP", "restorePreview"=>"EB",
            "apply"=>"EA", "restore"=>"EU", _=>null
        };
        if(area==null)return null;
        // 只比较本版明确的提示常量。未知分支不截取提示或拼接异常类型。
        string reason=area[0]=='T' ? error switch
        {
            InvalidDataException e=>e.Message switch
            {
                "游戏或服务端状态已变化。请退出游戏并等待写入完成。" or "服务或游戏状态发生变化，请稍后再试。" or
                "请先退出游戏并等待本机服务正常结束。" or "游戏、单机组件或服务仍在运行。请退出后再操作。"=>"01",
                "口令不正确或换机档不完整。请核对口令和文件。"=>"07",
                "本机已是这份存档，未重复导入，原撤销记录保持不变。"=>"08",
                "上次换机中断。请先到存档管理选择「撤销换机」恢复原档。"=>"09",
                "写入中断，回退件已保留。请排除占用或空间不足后选择「撤销换机」。"=>"10",
                "本次切换未完成，已保留切换前的本机存档。请检查磁盘空间与占用。"=>"11",
                _=>"06"
            },
            UnauthorizedAccessException=>"02", IOException=>"03", JsonException=>"04",
            CryptographicException=>"05", _=>"99"
        } : error switch
        {
            null or OfflineSaveBusyException=>"01",
            OfflineSaveTransaction.Error data=>data.Message switch
            {
                "存档已有变化，请刷新角色并重新预览。"=>"12",
                "存档结构不完整或存在重复记录，已停止操作。"=>"04",
                "没有匹配当前角色和存档版本的离线修改备份。"=>"17",
                "离线修改备份损坏、被占用或无法验证，已停止操作。"=>"18",
                "写入核对失败，原存档未替换。"=>"19",
                _=>"15"
            },
            OfflineSaveRole.Error=>"16",
            UnauthorizedAccessException=>"02", IOException=>"03", JsonException=>"04",
            _=>"99"
        };
        return area+"-"+reason;
    }
}

internal sealed partial class LauncherWindow
{
    private string RecordSaveIssue(string action,Exception? failure,string localNotice)
    {
        if(failure is SaveEditProblem && localNotice=="已取消，没有写入存档。")return localNotice;
        string? code=BugOperation.GetCode(action,failure);
        if(code==null)return localNotice;
        if(failure is SaveEditProblem)
        {
            string cause=localNotice switch
            {
                "启动器正在处理其他操作，请稍候再读取。"=>"01",
                "角色、日期或存档已变化，请重新读取角色。"=>"12",
                "预览已过期，请重新读取角色后再确认。"=>"13",
                _=>"14"
            };
            code=code[..3]+cause;
        }
        if(BugOperation.Describe(code)==null)return localNotice;
        game.LogOperationCode(code);
        return localNotice+" ["+code+"]";
    }
}

internal sealed partial class GameRuntime
{
    internal void LogOperationCode(string code)
    {
        // 不因诊断写入失败而改变原操作、回滚或回执。即使日志不可写，玩家仍能看到编号。
        try { lock(logGate)BugLogSources.AppendCode(Logs,code); }
        catch(Exception) { }
    }
}

internal static partial class BugLogSources
{
    private static bool IsLogFolder(string folder) =>
        folder.EndsWith(@"\服务端\日志",StringComparison.Ordinal) ||
        folder.EndsWith(@"\01-单机运行\日志",StringComparison.Ordinal);

    internal static void AppendCode(string folder,string code)
    {
        if(BugOperation.Describe(code)==null)return;
        AppendLauncher(folder,BugOperation.Prefix+code);
    }

    // 与普通启动通知共用同一写入口，防止收集时的退出通知经链接写到别处。
    internal static void AppendLauncher(string folder,string message)
    {
        if(!IsLogFolder(folder))return;
        using var directories=PinDirectory(folder,true);
        var path=Path.Combine(folder,"单机启动.log");
        const uint genericWrite=0x40000000;
        using var handle=CreateFileW(Prefix+path,genericWrite|GenericRead,FileShare.Read,IntPtr.Zero,
            FileMode.OpenOrCreate,OpenReparsePoint,IntPtr.Zero);
        if(handle.IsInvalid)return;
        CheckHandle(handle,path,false);
        using var stream=new FileStream(handle,FileAccess.ReadWrite,1,false);
        // 上次写入若在换行前中断，不让新编号粘到上一行。只查看同一句柄的末字节。
        string separator="";
        if(stream.Length>0)
        {
            stream.Seek(-1,SeekOrigin.End);
            if(stream.ReadByte()!='\n')separator="\r\n";
        }
        stream.Seek(0,SeekOrigin.End);
        string time=DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
        stream.Write(Encoding.UTF8.GetBytes(separator+time+" [A] "+message+"\r\n"));
    }
}
