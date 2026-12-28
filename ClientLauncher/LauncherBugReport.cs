using System.Text.Json;

internal sealed partial class LauncherWindow
{
    private BugLogArchive.Result? lastBugReport;
    private int bugReportPage=-1;

    // 只接收两个固定动作和一段正整数请求序号。页面不能携带路径或日志内容。
    private static bool TryParseBugAction(string action,out bool reveal,out int requestId)
    {
        reveal=false;
        requestId=0;
        int split=action.LastIndexOf(':');
        if(split<=0)return false;
        string command=action[..split];
        if(command is not ("tools:bugCollect" or "tools:bugReveal"))return false;
        string digits=action[(split+1)..];
        if(digits.Length is <1 or >9 || digits[0]=='0' || !digits.All(char.IsAsciiDigit))return false;
        reveal=command=="tools:bugReveal";
        return int.TryParse(digits,System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,out requestId);
    }

    private async Task HandleBugReportAsync(bool reveal,int requestId,int sequence)
    {
        // 关窗还可能因游戏未退出而取消。拒绝新请求，但让已受理的同页请求收到最终结果。
        bool Current()=>!IsDisposed && initialized && sequence==loadSequence;
        void Reply(bool ok,string message,BugLogArchive.Result? result=null)
        {
            if(!Current())return;
            Send(JsonSerializer.Serialize(new
            {
                type=reveal?"bugReveal":"bugReport",id=requestId,ok,message,
                file=result?.FilePath??"",bytes=result?.Size??0,sources=result?.ReadCount??0,
                entries=result?.Events??0
            }));
        }

        if(exitRequested||!Current())return;
        if(busy || inspecting || preparing)
        {
            Reply(false,"[B01] 启动器正在处理其他操作，完成后请重试。");
            return;
        }
        var previous=lastBugReport;
        if(reveal && (previous==null || bugReportPage!=sequence))
        {
            Reply(false,"[B02] 请先在当前页面生成日志包。");
            return;
        }
        // 游戏运行或服务状态读取失败时仍可收集。与正常关闭逻辑共用 busy，防止写包中途退出。
        busy=true;
        try
        {
            PushState(true);
            if(reveal)
            {
                await Task.Run(()=>BugLogArchive.Reveal(game,previous!));
                Reply(true,"已请求在资源管理器中选中日志包。");
                return;
            }

            lastBugReport=null;
            bugReportPage=-1;
            var current=state;
            bool unavailable=lastError.Length!=0;
            string web="";
            try {web=browser?.CoreWebView2?.Environment.BrowserVersionString??"";}
            catch(Exception){ /* WebView 版本不可读时仍可导出其他事件。 */ }
            var result=await Task.Run(()=>BugLogArchive.Collect(game,current,DisplayVersion,web,unavailable));
            if(!Current())return;
            lastBugReport=result;
            bugReportPage=sequence;
            Reply(true,result.Message,result);
        }
        catch(Exception ex)
        {
            // 文件异常可能包含用户目录，既不透传也不追加到日志。
            string id=(reveal,ex) switch
            {
                (true,FileNotFoundException or DirectoryNotFoundException)=>"B03",
                (true,InvalidDataException)=>"B04",
                (true,_)=>"B05",
                (false,UnauthorizedAccessException)=>"B06",
                (false,InvalidDataException)=>"B07",
                (false,IOException)=>"B08",
                _=>"B09"
            };
            Reply(false,"["+id+"] "+(reveal?"未能定位日志包。文件可能已移动、被替换或无法读取，请核对位置或重新收集。":
                "未能确认日志包已保存。请检查本机日志目录的写入权限、可用空间及路径是否含有目录链接。"));
        }
        finally
        {
            busy=false;
            if(!IsDisposed && !exitRequested)PushState(true);
        }
    }
}

