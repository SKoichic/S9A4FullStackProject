using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

internal sealed partial class GameRuntime
{
    // 只传本次独立服务进程号与已核对的 MOD 清单版本。路径和服务地址由工作区固定。
    private async Task<int> LaunchOnceAsync(int servicePid,string revision,Func<bool> closing)
    {
        string launcher=Path.Combine(AppContext.BaseDirectory,"LauncherUI.exe");
        using var identity=WindowsIdentity.GetCurrent();
        bool elevated=new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        // 服务端按实际进程映像确认启动器。管理员用 dotnet 打开时也须交给同目录的正式宿主。
        if(elevated&&Matches(Environment.ProcessPath,launcher))
            return await OpenSoloAsync(servicePid,revision,closing);
        Require(launcher,Path.ChangeExtension(launcher,".dll"));
        var info=new ProcessStartInfo(launcher) {
            WorkingDirectory=AppContext.BaseDirectory,UseShellExecute=!elevated,
            Verb=elevated?string.Empty:"runas",WindowStyle=ProcessWindowStyle.Hidden,
            ArgumentList={"--open-solo",servicePid.ToString(),revision}
        };
        Process helper;
        try { helper=Process.Start(info)??throw new IOException("无法开始单机游戏。"); }
        catch(System.ComponentModel.Win32Exception ex) when(ex.NativeErrorCode is 2 or 3 or 5)
        {
            throw new IOException("Windows 授权时无法打开本目录中的启动器。请确认授权账号能访问同一份游戏目录。",ex);
        }
        using(helper)
        {
            await helper.WaitForExitAsync();
            return helper.ExitCode;
        }
    }

    private async Task StartLocalGameAsync(int servicePid,string revision,Func<bool> closing,Action<bool> retryProgress)
    {
        // 外层按点击计数，重试不再开服、合并，也不重复首次就绪等待。
        for(int attempt=1;attempt<=2;attempt++)
        {
            if(closing())return;
            var report=LaunchReport.Mark(bridgeDir);
            DateTime started=DateTime.UtcNow;
            int result=await LaunchOnceAsync(servicePid,revision,closing);
            TrackLaunch(report,started);
            if(result==0||(result==10&&closing()))return;
            if(result is 17 or 18 or EarlyAccessViolation)
            {
                // 忙时界面不轮询，极早退出也要给客户端原有的三秒退出时间。
                watchingClient=true;
                idleSince=Environment.TickCount64;
                var exited=report?.RecentExit();
                if(result==EarlyAccessViolation&&attempt==1&&!closing())
                {
                    Log($"窗口出现前发生 {AccessViolation}，等待游戏退出后仅重试一次。");
                    retryProgress(true);
                    while(!closing())
                    {
                        var now=Read();
                        if(now.Playing||now.Phase!="ready"||now.Pid!=servicePid||preparedPid!=servicePid||Mods.LaunchBlocked)
                            throw new IOException("游戏或服务状态已变化，已取消自动重试。");
                        if(now.Grace==0)break;
                        await Task.Delay(150);
                    }
                    if(closing())return;
                    if(ModManager.FeatureEnabled) await Task.Run(()=>Mods.RequireApplied(revision));
                    if(closing())return;
                    var retryState=Read();
                    if(!retryState.CanPlay||retryState.Pid!=servicePid||preparedPid!=servicePid||Mods.LaunchBlocked)
                        throw new IOException("游戏或服务状态已变化，已取消自动重试。");
                    retryProgress(false);
                    Log($"正在重试一次，沿用服务进程 {servicePid} 与 MOD 清单 {revision}。");
                    continue;
                }
                string? code=result==EarlyAccessViolation?AccessViolation:exited?.Code;
                if(code!=null)
                    throw new IOException($"游戏在窗口就绪前退出，退出码 {code}。"+
                        (attempt==2?"已重试一次，停止重试。":"")+"\n请查看「启动日志」中的进程号和时间。");
            }
            throw new IOException(LaunchFailure(result));
        }
    }

    private static string LaunchFailure(int result) => result switch
        {
            10=>"游戏或服务端状态已改变。请确认游戏已经退出，等服务端就绪后再试。",
            11=>"请使用创建本机存档的 Windows 用户，并确认独立单机存档和身份文件配套。",
            12=>"本机通信组件没有就绪。请检查 Server/Bridge 目录是否完整。",
            13=>"首次建立单机档失败，已保留原有文件。请检查本机服务端是否就绪。",
            14=>"本机存档未能通过验证。请保留独立单机目录及配套备份。",
            15=>"本机档案已就绪，但游戏未能启动。请检查客户端文件及 Windows 授权。",
            16=>"本机启动组件应答超时。请先确认游戏是否已打开，避免重复启动。",
            17=>"已通过本机验证，但未检测到游戏进程。请查看「启动日志」，稍后可重新开始游戏。",
            18=>"游戏进程已提前退出，未能打开稳定的窗口。请查看启动日志中的退出记录。",
            20=>"已检测到游戏进程，但还没有看到游戏窗口。请稍候，不要重复启动。",
            _=>"未完成单机启动，请检查本地客户端和服务端文件。"
        };

    // 提权子进程沿用原参数。只有直接启动才传入本窗口的退出判断。
    internal async Task<int> OpenSoloAsync(int servicePid,string revision,Func<bool>? closing=null)
    {
        bool Current()
        {
            var now=Read();
            return now.CanPlay&&now.Pid==servicePid&&!Mods.LaunchBlocked;
        }
        int stage=10;
        // 直接将 --open-solo 传给运行时宿主也不应启动一次无法核准的通信组件。
        if(!Matches(Environment.ProcessPath,Path.Combine(AppContext.BaseDirectory,"LauncherUI.exe")))return stage;
        try
        {
            void CheckFiles()
            {
                RequireService();
                RequireClient();
            }
            // 提权子进程没有窗口。管理员直接启动时让出窗口线程，回到原线程后再检查实时状态。
            if(closing==null)CheckFiles();
            else
            {
                await Task.Run(CheckFiles);
                if(closing())return stage;
            }
            if(!Current())return stage;
            if(ModManager.FeatureEnabled) await Task.Run(()=>Mods.RequireApplied(revision));
            if(closing?.Invoke()==true||!Current())return stage;
            stage=11;
            var profile=SoloProfile.Open(state);
            try
            {
                stage=12;
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(50));
                var ct=timeout.Token;
                using var local=new LocalGameBridge(bridge,bridgeDir,client);
                await local.ReadyAsync(ct);
                if(closing?.Invoke()==true||!Current())return 10;
                stage=profile.NewProfile?13:14;
                if(!await AuthorizeSoloProfileAsync(LocalChannelName(),servicePid,local.ProcessId,profile,ct))
                    return stage;
                if(!Current()||!local.IsRunning)return 10;
                profile.Complete();
                stage=10;
                if(closing?.Invoke()==true||!Current())return 10;
                bool compatible=await Task.Run(()=>
                {
                    if(ModManager.FeatureEnabled) Mods.RequireApplied(revision);
                    return NeedsStartupScheduling();
                });
                if(closing?.Invoke()==true)return 10;
                Log("本机验证通过，正在请求启动游戏。");
                var report=LaunchReport.Mark(bridgeDir);
                // 清单、组件摘要和回执定位都可能阻塞。发请求前确认仍是本次服务和桥接组件。
                if(!Current()||!local.IsRunning)return 10;
                stage=15;
                var launched=local.LaunchAsync(profile.Name,client,ct);
                // 在本次启动请求期间即开始观察，避免短时间内退出时遗漏。等待窗口后再回收自己启动的桥接组件。
                return await WaitForWindowAsync(launched,report,compatible);
            }
            finally { profile.Clear(); }
        }
        catch(OperationCanceledException){return stage==15?16:stage;}
        catch(Exception ex){Log($"游戏启动中断，阶段 {stage}，{ex.GetType().Name}。");return stage;}
    }
}

// 本机组件只负责就绪与启动。单机身份验证使用本区服务管道，组件不接收密码。
internal sealed class LocalGameBridge:IDisposable
{
    private const string LocalHost="127.0.0.1";
    private const int ChannelPort=7001;
    private readonly Process component;
    private readonly HttpClient http;
    private readonly long firstProbeAt;
    private readonly int port;
    internal bool IsRunning=>!component.HasExited;
    internal int ProcessId=>IsRunning?component.Id:throw new IOException("本机组件已退出。");

    [DllImport("kernel32.dll", EntryPoint="GetPrivateProfileIntW", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern uint ReadIniInt(string section,string key,int fallback,string path);

    internal LocalGameBridge(string program,string directory,string client)
    {
        ModImport.CheckParents(program);
        ModImport.CheckParents(Path.ChangeExtension(program,".dll"));
        using(var reservation=new TcpListener(IPAddress.Loopback,0))
        {
            reservation.ExclusiveAddressUse=true;
            reservation.Start();
            port=((IPEndPoint)reservation.LocalEndpoint).Port;
        }
        var info=new ProcessStartInfo(program)
        {
            UseShellExecute=false,WorkingDirectory=directory,CreateNoWindow=true,
            WindowStyle=ProcessWindowStyle.Hidden,ArgumentList={"--port",port.ToString()}
        };
        // 配套多开开关还需要本次启动的环境标记，不更改 Windows 或其他程序的环境。
        string multi=Path.Combine(client,"100Plugins","MultiInstance","MultiInstance.ini");
        ModImport.CheckParents(multi);
        if(ReadIniInt("MultiInstance","Enabled",0,multi)==1)
            info.Environment["DNF_MULTI_CLIENT"]="1";
        else
            info.Environment.Remove("DNF_MULTI_CLIENT");
        component=Process.Start(info)??throw new IOException("本机组件未启动。");
        // 组件已在初始化。创建本机 HTTP 客户端所用时间也算进首次探测间隔。
        firstProbeAt=Environment.TickCount64+120;
        http=new HttpClient(new SocketsHttpHandler {
            UseProxy=false,AllowAutoRedirect=false,UseCookies=false,
            ConnectTimeout=TimeSpan.FromSeconds(2)
        })
        {
            BaseAddress=new Uri($"http://{LocalHost}:{port}/"),
            Timeout=TimeSpan.FromSeconds(15),MaxResponseContentBufferSize=65536
        };
        http.DefaultRequestHeaders.ConnectionClose=true;
    }

    internal async Task ReadyAsync(CancellationToken cancel)
    {
        using var ready=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        ready.CancelAfter(TimeSpan.FromSeconds(12));
        long nextProbe=firstProbeAt;
        while(!component.HasExited)
        {
            long delay=nextProbe-Environment.TickCount64;
            if(delay>0)await Task.Delay((int)delay,ready.Token);
            if(component.HasExited)break;
            try
            {
                using var ping=await http.GetAsync("api/ping",ready.Token);
                if(ping.IsSuccessStatusCode&&!component.HasExited)
                {
                    using var json=JsonDocument.Parse(await ping.Content.ReadAsByteArrayAsync(ready.Token));
                    if(HasOk(json.RootElement))return;
                }
            }
            catch(HttpRequestException){ }
            nextProbe=Environment.TickCount64+120;
        }
        throw new IOException("本机游戏组件已退出。");
    }

    private static bool HasOk(JsonElement root)
        => root.ValueKind==JsonValueKind.Object &&
            ((root.TryGetProperty("ok",out var ok)||root.TryGetProperty("Ok",out ok))
                &&ok.ValueKind==JsonValueKind.True);

    internal async Task<bool> LaunchAsync(string account,string clientDir,CancellationToken cancel)
    {
        if(component.HasExited)throw new IOException("本机组件已退出。");
        byte[] json=JsonSerializer.SerializeToUtf8Bytes(new {clientDir,account,host=LocalHost,port=ChannelPort});
        try
        {
            using var body=new ByteArrayContent(json);
            body.Headers.ContentType=new MediaTypeHeaderValue("application/json");
            using var response=await http.PostAsync("api/launch",body,cancel);
            using var parsed=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancel));
            return response.IsSuccessStatusCode&&HasOk(parsed.RootElement);
        }
        finally { CryptographicOperations.ZeroMemory(json); }
    }

    public void Dispose()
    {
        http.Dispose();
        // 仅回收本次创建的短时组件，绝不结束游戏或其他启动器创建的实例。
        try
        {
            if(!component.HasExited)
            {
                component.Kill(entireProcessTree:false);
                component.WaitForExit(2500);
            }
        }
        catch(InvalidOperationException){ }
        finally { component.Dispose(); }
    }
}
