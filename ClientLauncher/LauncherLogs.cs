using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed partial class LauncherWindow
{
    // 每种日志最多一个读取任务。值为空表示正在读，非空为期间最新一次请求所属的页面。
    private readonly Dictionary<string,int?> readingLogs=new();
    private static readonly Regex privateValues=new(
        """(?i)(\b(?:account(?:Id)?|username|password|pwd|proof|token|ticket|secret|mac|session(?:Id)?|authorization|args|body|payload|skey|key|cookie)\b["']?\s*[:=]\s*)(?:"[^"]*"|'[^']*'|[^\s,;]+)""",
        RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);
    private static readonly Regex localIdentity=new(
        @"(?i)\bsolo[a-f0-9]{16}\b|\b(?:[a-f0-9]{2}[:-]){5}[a-f0-9]{2}\b|\b[a-f0-9]{32,}\b",
        RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);

    private static (string[] lines,bool clipped) ReadRecentLog(string path)
    {
        const int limit=256*1024;
        ModImport.CheckParents(path);
        try
        {
            using var f=BugLogSources.OpenLog(path);
            long length=f.Length,begin=Math.Max(0,length-limit);
            f.Position=begin;
            var bytes=new byte[(int)(length-begin)];
            int total=0;
            while(total<bytes.Length)
            {
                int n=f.Read(bytes,total,bytes.Length-total);
                if(n==0)break;
                total+=n;
            }
            string raw=Encoding.UTF8.GetString(bytes,0,total).TrimStart('\uFEFF').TrimEnd('\r','\n');
            if(begin>0)
            {
                int split=raw.IndexOf('\n');
                if(split<0)return (["最近一行过长，请等下一条记录。"],true);
                raw=raw[(split+1)..];
            }
            if(raw.Length==0)return ([],begin>0);
            var rows=raw.Split('\n');
            bool clipped=begin>0||rows.Length>300;
            var output=new List<string>(Math.Min(rows.Length,300));
            foreach(string row in rows.TakeLast(300))
            {
                var text=localIdentity.Replace(privateValues.Replace(row.TrimEnd('\r'),"$1***"),"***");
                if(text.Length>1800){text=text[..1800]+"…";clipped=true;}
                output.Add(BugOperation.DisplayLogLine(text));
            }
            return (output.ToArray(),clipped);
        }
        catch(Exception e) when(e is FileNotFoundException or DirectoryNotFoundException){return ([],false);}
    }

    private async Task SendLogsAsync(string kind)
    {
        if(kind is not ("logs" or "serviceLogs"))return;
        if(!readingLogs.TryAdd(kind,null))
        {
            readingLogs[kind]=loadSequence;
            return;
        }
        try
        {
            string path=kind=="logs"?Path.Combine(game.Logs,"单机启动.log"):Path.Combine(game.ServiceLogs,"server.log");
            while(true)
            {
                int page=loadSequence;
                readingLogs[kind]=null;
                string[] lines=[];
                string error="";
                bool clipped=false;
                try { (lines,clipped)=await Task.Run(()=>ReadRecentLog(path)); }
                catch(Exception){error="暂时无法读取这份日志，请稍后刷新。";}
                if(IsDisposed||!initialized)return;
                if(readingLogs[kind] is int next)
                {
                    // 重新打开或超时后重试。丢弃旧结果，同一轮只为当前页补读一次。
                    if(next!=loadSequence)return;
                    continue;
                }
                if(page==loadSequence)
                    Send(JsonSerializer.Serialize(new {type="logView",kind,lines,error,clipped,updated=DateTime.Now.ToString("HH:mm:ss")}));
                return;
            }
        }
        finally {readingLogs.Remove(kind);}
    }
}
