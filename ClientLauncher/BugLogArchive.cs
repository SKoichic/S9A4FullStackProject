using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

internal sealed partial class GameRuntime
{
    // 使用运行时已经确定的目录，禁止通过网页指定输入和输出。
    internal string BugServerAssembly => Path.Combine(oldService,"FreshRoot.dll");
    internal string BugBridgeAssembly => Path.Combine(bridgeDir,"DnfBridge.dll");
}

internal static class BugLogArchive
{
    private const int TextLimit=320*1024;
    private const int ArchiveLimit=384*1024;
    private static readonly UTF8Encoding TextEncoding=new(false,true);
    private static readonly (string Kind,string Name)[] Sources=
        [("launcher","启动器"),("service","服务端"),("bridge","单机通信"),("client","客户端组件")];

    internal sealed record Result(string FilePath,int Size,int ReadCount,int Events,string Message,byte[] Digest);

    private static string NumericVersion(string? text)
    {
        if(text==null || text.Length>80)return "未知";
        string number=text.Split(' ',2)[0];
        return Version.TryParse(number,out var version)?version.ToString():"未知";
    }

    // 同版本号下可有多次补丁。只取两个固定程序的摘要前缀，不写机器或角色标识。
    private static string BuildCode(string file)
    {
        try
        {
            using var input=BugLogSources.OpenSafe(file);
            long left=input.Length;
            if(left<=0 || left>128L*1024*1024)return "未采集";
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer=new byte[64*1024];
            while(left>0)
            {
                int n=input.Read(buffer,0,(int)Math.Min(left,buffer.Length));
                if(n==0)return "读取中断";
                hash.AppendData(buffer,0,n);
                left-=n;
            }
            if(input.ReadByte()!=-1)return "读取时有变化";
            return Convert.ToHexString(hash.GetHashAndReset(),0,8);
        }
        catch(Exception){return "不可用";}
    }

    private static string Phase(GameState current)=>current.Phase switch
    {
        "ready"=>"服务就绪","pending"=>"启动中","stopping"=>"退出中","legacy"=>"旧服务在运行",
        "offline"=>"未启动",_=>"状态未知"
    };

    private static string OutputFolder(GameRuntime game)=>Path.Combine(game.Logs,"BUG反馈");

    internal static Result Collect(GameRuntime game,GameState snapshot,string displayVersion,string webVersion,bool stateUnavailable)
    {
        DateTimeOffset now=DateTimeOffset.Now;
        var launcher=typeof(LauncherWindow).Assembly;
        var report=new StringBuilder();
        report.AppendLine("100CN 典藏端 · 本地故障摘要");
        report.AppendLine("收集时间  "+now.ToString("yyyy-MM-dd HH:mm:ss zzz",CultureInfo.InvariantCulture));
        report.AppendLine("启动器  "+NumericVersion(displayVersion)+"   程序集  "+NumericVersion(launcher.GetName().Version?.ToString())+
            "   构建标识  "+launcher.ManifestModule.ModuleVersionId.ToString("N")[..12]);
        report.AppendLine("服务端 SHA256 前缀  "+BuildCode(game.BugServerAssembly));
        report.AppendLine("单机通信 SHA256 前缀  "+BuildCode(game.BugBridgeAssembly));
        report.AppendLine("Windows  "+Environment.OSVersion.Version+"   .NET  "+Environment.Version+
            "   WebView2  "+NumericVersion(webVersion)+"   进程位数  "+(Environment.Is64BitProcess?"64":"32"));
        report.AppendLine("启动器最近状态  "+(stateUnavailable?"读取失败":Phase(snapshot)+" · "+
            (snapshot.Playing?"游戏运行中":snapshot.Grace>0?"正在退出游戏":"游戏未运行")));
        report.AppendLine();
        report.AppendLine("以下仅含可识别事件。启动器及服务端每份取末尾至多 256 KiB、2000 行、160 条。");
        report.AppendLine("通信及客户端组件每份取末尾至多 128 KiB、1000 行、80 条。合计不超过 480 条。");
        report.AppendLine("方括号内为诊断分类编号。客户端组件日志没有日期，不能推断它与其他事件同时发生。");
        report.AppendLine("不含原始日志、存档、账号、密钥、用户输入或本机目录。时间沿用各日志。");
        report.AppendLine("仅展示部分已识别的事件。有完整日期时间的同秒同类事件会合并。业务拒绝及相邻通信不直接代表故障原因。");
        report.AppendLine("如需反馈，请另附操作步骤、预期、实际现象和大致发生时间。请勿附带个人信息。");
        report.AppendLine();

        BugLogSources.Source[] input=BugLogSources.Read(game);
        int readCount=0,events=0,totalText=0,matchedSources=0;
        using var buffer=new MemoryStream();
        using(var archive=new ZipArchive(buffer,ZipArchiveMode.Create,true,Encoding.UTF8))
        {
            void AddText(string fixedName,string content)
            {
                int size=checked(TextEncoding.GetByteCount(content)+3);
                totalText=checked(totalText+size);
                if(totalText>TextLimit)throw new InvalidDataException();
                using var entry=archive.CreateEntry(fixedName,CompressionLevel.Fastest).Open();
                entry.Write(Encoding.UTF8.Preamble);
                entry.Write(TextEncoding.GetBytes(content));
            }
            foreach(var (kind,name) in Sources)
            {
                var source=input.FirstOrDefault(x=>x.Kind==kind);
                string status=source?.Status switch
                {
                    "已读取"=>"已读取","缺少"=>"[B10] 缺少","受保护"=>"[B11] 受保护或占用，已跳过",
                    "空文件"=>"[B12] 空文件",_=>"[B13] 读取失败"
                };
                if(source is {Status:"已读取"} && source.Lines.Length==0)status="[B14] 无完整可用行";
                int count=0;
                bool limited=false;
                if(source is {Status:"已读取"} && source.Lines.Length>0)
                {
                    readCount++;
                    string[] safe=BugLogSummary.Summarize(kind,source.Lines,out limited);
                    // 严禁导出原行或异常消息。仅接受已按固定事件模板重建的单行结果。
                    var rows=safe.Where(t=>t.Length is >0 and <=180 && !t.Any(char.IsControl))
                        .TakeLast(kind is "client" or "bridge" ? 80 : 160).ToArray();
                    count=rows.Length;
                    if(count>0)
                    {
                        matchedSources++;
                        AddText(name+"事件.txt",string.Join("\r\n",rows)+"\r\n");
                    }
                    events+=count;
                }
                report.AppendLine($"{name}  {status} · {count} 条事件"+(source?.Truncated==true?" · 来源有裁剪或无效行":"")+
                    (limited?" · 事件已限量":""));
            }
            if(events==0)report.AppendLine("本次未提取到可分享的日志事件，仅包含环境与读取状态。");
            AddText("故障摘要.txt",report.ToString());
        }
        if(buffer.Length is <=0 or >ArchiveLimit)throw new InvalidDataException();
        byte[] bytes=buffer.ToArray();
        string folder=OutputFolder(game);
        using var locked=BugLogSources.PinDirectory(folder,true);
        string id=Guid.NewGuid().ToString("N");
        string target=Path.Combine(folder,"100CN-BUG-"+now.ToString("yyyyMMdd-HHmmss",CultureInfo.InvariantCulture)+"-"+id[..10]+".zip");
        string message=events==0?"请在问题出现后尽快重新收集。":
            readCount<Sources.Length?"部分日志未读到完整内容，已跳过。":
            matchedSources<readCount?"部分日志中没有可提取的事件，具体情况见包内故障摘要。":"";
        var result=new Result(target,bytes.Length,readCount,events,message,SHA256.HashData(bytes));
        // 在已固定的目录中只创建一次。整个写入和回读过程独占同一文件。
        using var output=BugLogSources.CreateArchive(target);
        try
        {
            output.Write(bytes);
            output.Flush(true);
            Verify(output,result);
            return result;
        }
        catch
        {
            BugLogSources.DiscardArchive(output);
            throw;
        }
    }

    private static void Verify(FileStream file,Result result)
    {
        if(result.Size is <=0 or >ArchiveLimit || file.Length!=result.Size)throw new InvalidDataException();
        file.Position=0;
        byte[] stored=new byte[result.Size];
        file.ReadExactly(stored);
        if(file.ReadByte()!=-1 || !SHA256.HashData(stored).AsSpan().SequenceEqual(result.Digest))
            throw new InvalidDataException();
        BugLogSources.CheckArchive(file,result.FilePath);
    }

    internal static void Reveal(GameRuntime game,Result result)
    {
        string folder=OutputFolder(game);
        if(!string.Equals(Path.GetDirectoryName(result.FilePath),folder,StringComparison.OrdinalIgnoreCase) ||
           !result.FilePath.EndsWith(".zip",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();
        using var locked=BugLogSources.PinDirectory(folder,false);
        using var stored=BugLogSources.OpenSafe(result.FilePath);
        Verify(stored,result);
        // 固定系统程序，仅定位刚才的 ZIP。WebView 不能指定路径或命令行。
        string windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if(!Path.IsPathFullyQualified(windows))throw new IOException();
        var info=new System.Diagnostics.ProcessStartInfo(Path.Combine(windows,"explorer.exe"))
        {
            UseShellExecute=false,
            Arguments="/select,\""+result.FilePath+"\""
        };
        using var explorer=System.Diagnostics.Process.Start(info);
        if(explorer==null)throw new IOException();
    }
}

