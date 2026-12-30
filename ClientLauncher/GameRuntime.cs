using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// 换机页可直接显示此类固定停服提示。系统异常和路径只保留在内部异常中。
internal sealed class ServiceStopException(string message,Exception? inner=null) : IOException(message,inner) { }
internal sealed class ServiceStopTimeoutException(string message,OperationCanceledException inner) : TimeoutException(message,inner) { }

internal readonly record struct GameState(string Phase, int Pid, bool Playing, int Grace)
{
    public bool ReadyAndIdle => Phase=="ready" && !Playing && Grace == 0 && Pid>0;
    public bool CanStart => Phase == "offline" && !Playing && Grace == 0;
    public bool CanStop => ReadyAndIdle;
    public bool CanPlay => ReadyAndIdle;
    public bool CanPrepare => CanStart || ReadyAndIdle;
    public bool CanNpk => !Playing && Grace == 0;
    public bool CanPvf => CanNpk && Phase == "offline";
}

internal sealed partial class GameRuntime
{
    private readonly string serviceDir, service, oldService, client, oldClient, bridgeDir, bridge, state;
    public string Logs { get; }
    public string ServiceLogs => Path.Combine(serviceDir, "Logs");
    internal string? ClientPath { get; }
    internal bool HasClient => ClientPath!=null && File.Exists(ClientImage);
    internal bool ManualClient { get; }
    public BackupStore Backups { get; }
    public ModManager Mods { get; }
    private bool watchingClient;
    private long? idleSince;
    private readonly object logGate = new();

    public GameRuntime(string workspace)
    {
        var paths = new LocalPaths(workspace);
        serviceDir = paths.Run;
        oldService = paths.Core;
        service = Path.Combine(oldService, "FreshRoot.exe");
        state = Path.Combine(serviceDir, "state");
        ManualClient = ClientLocation.IsManual(workspace);
        ClientPath = ClientLocation.Resolve(workspace);
        client = ClientPath ?? paths.NoClient;
        oldClient = Path.Combine(workspace, "Client");
        bridgeDir = paths.Bridge;
        bridge = Path.Combine(bridgeDir, "DnfBridge.exe");
        Logs = Path.Combine(paths.Launcher, "Logs");
        Backups = new BackupStore(workspace, serviceDir);
        Mods = new ModManager(workspace, client, serviceDir, Read, Log);
    }

    public void Log(string message)
    {
        try
        {
            lock (logGate)
            {
                BugLogSources.AppendLauncher(Logs,message);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private int Marker(string name,bool legacy=false,bool strict=false)
    {
        try
        {
            // 正常退出会撤下标记。状态读取不应阻止服务端删掉或替换它。
            string path=Path.Combine(legacy?Path.Combine(oldService,"state"):state,name);
            // 通常没有停服请求。每轮仍重新查询，严格停服回读始终直接打开。
            if(!strict && name=="stop.request" && ModImport.MissingLocalFile(path))return 0;
            using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            using var reader=new StreamReader(input);
            var content=reader.ReadToEnd().Trim();
            if(int.TryParse(content,out int id) && id>0)return id;
            if(strict)throw new InvalidDataException("服务状态标记无效，未能确认正常停服。");
            return 0;
        }
        catch (FileNotFoundException) { return 0; }
        catch (IOException) when(!strict) { return 0; }
    }

    private static bool Matches(string? actual, string expected) =>
        string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    // 只按本区可执行文件的完整路径关联进程。路径不可读时不能据此停掉服务。
    private (string Phase, int Pid) ServiceStatus()
    {
        int pid = Marker("server.pid");
        bool unreadable = false;
        var processes = Process.GetProcessesByName("FreshRoot");
        try
        {
            foreach (var p in processes)
            {
                try
                {
                    if (p.HasExited || !Matches(p.MainModule?.FileName,service)) continue;
                    if (p.Id != pid)
                    {
                        if(Marker("server.pid",true)==p.Id&&Marker("ready",true)==p.Id)
                            return (Marker("stop.request",true)==p.Id?"stopping":"legacy",p.Id);
                        return ("pending",0);
                    }
                    if (Marker("stop.request") == pid) return ("stopping",pid);
                    return (Marker("ready")==pid ? "ready" : "pending",pid);
                }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { if (p.Id==pid || pid==0) unreadable=true; }
            }
        }
        finally { foreach (var p in processes) p.Dispose(); }
        if (unreadable) return ("unknown",0);
        // 非标准方式起服也可能持有锁，不把仍在写盘的服务显示为已关闭。
        string path=Path.Combine(state,"server.lock");
        if (File.Exists(path))
        {
            try { using var guard=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite); }
            catch (FileNotFoundException) { }
            catch (IOException) { return ("unknown",0); }
        }
        return ("offline",0);
    }

    private static bool Active(string relative, string current, string previous)
    {
        string a=Path.Combine(current,relative), b=Path.Combine(previous,relative);
        var processes=Process.GetProcessesByName(Path.GetFileNameWithoutExtension(relative));
        try
        {
            foreach(var p in processes)
            {
                try
                {
                    if(p.HasExited) continue;
                    string? path=p.MainModule?.FileName;
                    if(path==null || Matches(path,a) || Matches(path,b)) return true;
                }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { return true; } // 进程权限不同时先保护运行中的游戏。
            }
            return false;
        }
        finally { foreach(var p in processes) p.Dispose(); }
    }

    // 客户端刚退出时稍等片刻，再停服或改动资源。
    public GameState Read()
    {
        var (phase,pid)=ServiceStatus();
        if(phase!="ready"||pid!=preparedPid)preparedPid=0;
        bool playing=Active("DNF.exe",client,oldClient);
        int grace=0;
        if(playing) {watchingClient=true;idleSince=null;}
        else if(watchingClient)
        {
            idleSince??=Environment.TickCount64;
            var left=3000-(Environment.TickCount64-idleSince.Value);
            if(left>0) grace=(int)((left+999)/1000);
            else watchingClient=false;
        }
        return new GameState(phase,pid,playing,grace);
    }

    private static void Require(params string[] paths)
    {
        foreach (string path in paths)
        {
            ModImport.CheckParents(path);
            if(!File.Exists(path)) throw new FileNotFoundException("缺少运行文件\n"+path);
        }
    }
    private void RequireService()
    {
        string config=Path.Combine(serviceDir,"config.json");
        Require(service, Path.ChangeExtension(service,".dll"),config, Path.Combine(serviceDir,"channel_info.etc"));
        ModImport.CheckParents(Path.Combine(state,SoloProfile.FileName));
        var settings=JsonNode.Parse(File.ReadAllText(config));
        if(settings?["launcherManaged"]?.GetValue<bool>()!=true || settings["storage"]?["mode"]?.GetValue<string>()!="mysql" ||
            settings["publicAddress"]?.GetValue<string>()!="127.0.0.1" || settings["channelPort"]?.GetValue<int>()!=7001
            || settings["channelScriptPath"]?.GetValue<string>()!="channel_info.etc")
            throw new InvalidDataException("Server/config.json 必须使用登录器托管的 MySQL 和本机频道 127.0.0.1:7001，未覆盖现有配置。");
    }
    private void RequireClient() => CheckClient(false);

    internal void PrepareClient()
    {
        CheckClient(true);
        InstallClientUpdate();
    }

    private void CheckClient(bool sync)
    {
        if(!HasClient)throw new IOException("请先选择包含 DNF.exe 的客户端目录。");
        string config=Path.Combine(bridgeDir,"Config","launcher.json");
        Require(bridge,Path.Combine(bridgeDir,"DnfBridge.dll"),Path.Combine(bridgeDir,"DnfBridge.runtimeconfig.json"),
            Path.Combine(bridgeDir,"DnfBridge.deps.json"),config,Path.Combine(client,"DNF.exe"),Path.Combine(client,"Script.pvf"),
            Path.Combine(client,"sk.dat"),Path.Combine(client,"100Plugins","100CN.dll"),Path.Combine(client,"100Plugins","100CNPlugins.dll"),
            Path.Combine(client,"100Plugins","us100_client.dll"),Path.Combine(client,"100Plugins","us100_shortcuts.dll"));
        var c=JsonNode.Parse(File.ReadAllText(config));
        if(c?["mode"]?.GetValue<string>()!="online" ||
            c["serverAddress"]?.GetValue<string>()!="127.0.0.1:7001" ||
            c["server"]?["host"]?.GetValue<string>()!="127.0.0.1" || c["server"]?["port"]?.GetValue<int>()!=7001)
            throw new InvalidDataException("游戏组件没有指向本机 127.0.0.1:7001。请检查 "+config);
        string target=Path.GetRelativePath(bridgeDir,client);
        if(c["clientDirectory"]?.GetValue<string>()==target)return;
        if(!sync || !Read().CanPrepare || Active("DnfBridge.exe",bridgeDir,bridgeDir))
            throw new IOException("通信组件正在使用其他客户端，请退出后重新准备。");
        c["clientDirectory"]=target;
        SaveSettings(config,c,true);
    }

    private string LocalChannelName()
    {
        // 与本工作区 FreshRoot.GmPipeHost.PipeName 保持一致，客户端与 GM 共用。
        var path=Path.GetFullPath(Path.Combine(state,"store.json")).ToUpperInvariant();
        return "DNF100-GM-"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..24];
    }

    private void SyncClientChannel()
    {
        var name=LocalChannelName();
        string dest=Path.Combine(client,"100Plugins","us100_pipe.txt");
        ModImport.CheckParents(dest);
        if(File.Exists(dest) && File.ReadAllText(dest,Encoding.UTF8)==name && new FileInfo(dest).Length==name.Length) return;
        string temp=dest+"."+Guid.NewGuid().ToString("N")+".tmp";
        bool created=false;
        try
        {
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                created=true;
                output.Write(Encoding.UTF8.GetBytes(name));
            }
            ModImport.CheckParents(dest);
            File.Move(temp,dest,true);
            created=false;
            Log("已同步本区客户端通信配置。");
        }
        finally { if(created&&File.Exists(temp))File.Delete(temp); }
    }

    private Process InvokeService(string verb,int? expectedPid=null)
    {
        string folder=serviceDir;
        var info=new ProcessStartInfo(service){
            WorkingDirectory=folder, UseShellExecute=false, CreateNoWindow=true,
            ArgumentList={verb,"--root",folder}
        };
        info.Environment["DOTNET_ROOT_X64"]=Path.Combine(serviceDir,"Runtime");
        info.Environment.Remove("PVF_PATH");
        if(verb!="stop")
        {
            var db=database??throw new InvalidOperationException("数据库尚未就绪。");
            bool migrate=verb=="storage-migrate";
            info.ArgumentList.Add("--launcher-managed");
            info.Environment["DNF100CN_STORAGE"]=JsonSerializer.Serialize(new {
                Mode="mysql",db.Host,db.Port,db.Database,
                Username=migrate?db.MigrationUsername:db.Username,Password=migrate?db.MigrationPassword:db.Password
            });
            info.Environment["DNF100CN_CLIENT"]=ClientPath;
            info.Environment["DNF100CN_MOD_HOME"]=Mods.ServiceHome;
        }
        if(expectedPid.HasValue)
        {
            info.ArgumentList.Add("--expected-pid");
            info.ArgumentList.Add(expectedPid.Value.ToString());
        }
        return Process.Start(info)??throw new IOException("无法执行本地服务端。");
    }

    // 通知只负责提前唤醒原轮询。就绪仍须由本次子进程和两份标记共同确认。
    private FileSystemWatcher? WatchServiceReady(TaskCompletionSource<bool> written)
    {
        FileSystemWatcher? watcher=null;
        try
        {
            watcher=new FileSystemWatcher(state,"ready") { NotifyFilter=NotifyFilters.LastWrite|NotifyFilters.FileName };
            watcher.Changed+=(_,_)=>written.TrySetResult(true);
            watcher.Created+=(_,_)=>written.TrySetResult(true);
            watcher.Renamed+=(_,_)=>written.TrySetResult(true);
            watcher.EnableRaisingEvents=true;
            return watcher;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            watcher?.Dispose();
            return null;
        }
    }

    internal async Task<int> StartAsync(Action<string>? progress=null)
    {
        var before=Read();
        if(!before.CanStart || Mods.LaunchBlocked) throw new InvalidOperationException("请确认本机服务已关闭且没有待恢复的 MOD 操作。");
        await ReleaseDatabaseAsync();
        await Task.Run(PrepareSoloDirectory);
        progress?.Invoke("正在准备 MySQL 数据库");
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            database=await Task.Run(()=>LocalDatabase.StartAsync(serviceDir,deadline.Token));
            progress?.Invoke("正在迁移并校验 MySQL 结构");
            // storage-migrate 已执行完整 schema 校验；run 再用低权限账号复核并取得租约。
            using(var migration=InvokeService("storage-migrate"))
            {
                try { await migration.WaitForExitAsync(deadline.Token); }
                catch(OperationCanceledException)
                {
                    if(!migration.HasExited)migration.Kill();
                    await migration.WaitForExitAsync();
                    throw new TimeoutException("数据库迁移超时，请检查服务端日志后重试。");
                }
                if(migration.ExitCode!=0)throw new IOException("MySQL 迁移或结构校验失败，请查看服务端日志。");
            }
            progress?.Invoke("正在启动本机服务并核对连接");
            if(!Read().CanStart || !database.IsRunning || Mods.LaunchBlocked)throw new IOException("启动条件已变化，请重新检查本机服务。");
            return await RunServiceAsync();
        }
        catch
        {
            if(!OwnedServiceAlive())await ReleaseDatabaseAsync();
            throw;
        }
    }

    private async Task<int> RunServiceAsync()
    {
        using var child=InvokeService("run");
        managedService=SessionProcess.Of(child);
        try
        {
            int pid=await WaitForReadyAsync(child);
            await VerifyRuntimeAsync(pid);
            Log($"本机 MySQL 服务已就绪，进程号 {pid}。");
            return pid;
        }
        catch
        {
            // 只清理本次未交付给客户端的子进程；绝不按名称或旧 PID 强杀其它实例。
            if(!child.HasExited && Marker("server.pid")==child.Id)
            {
                using var stop=InvokeService("stop",child.Id);
                await stop.WaitForExitAsync();
            }
            if(!child.HasExited && Marker("ready")!=child.Id)child.Kill();
            if(!child.HasExited)await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            managedService=null;
            throw;
        }
    }

    private async Task<int> WaitForReadyAsync(Process child)
    {
        Log($"启动本机服务端，进程号 {child.Id}。");
        var written=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher=WatchServiceReady(written);
        Task? wake=watcher==null ? null : written.Task;
        var timer=Stopwatch.StartNew();
        while(timer.Elapsed < TimeSpan.FromSeconds(30))
        {
            if(child.HasExited)
            {
                if(child.ExitCode==0)
                    throw new InvalidOperationException("本机服务在确认就绪前已退出（退出码 0）。本次准备已取消，请刷新服务状态。");
                throw new IOException($"服务端启动失败（退出码 {child.ExitCode}）。请查看服务端日志。");
            }
            if(Marker("server.pid")==child.Id && Marker("ready")==child.Id)
            {
                if(Marker("stop.request")==child.Id)
                    throw new InvalidOperationException("已检测到本机服务的停服请求。本次准备已取消，请刷新服务状态。");
                if(!child.HasExited)
                {
                    return child.Id;
                }
            }
            var poll=Task.Delay(180);
            if(wake==null) await poll;
            else if(await Task.WhenAny(wake,poll)==wake) wake=null; // 只提前唤醒一次，防止无效通知空转。
        }
        throw new TimeoutException("服务端等待就绪超过 30 秒，请查看服务端日志。");
    }

    private int preparedPid;

    public async Task<int> PreparePlayAsync(int displayedPid,Action<string> progress,Func<bool> closing)
    {
        // 合包结束后仍重新核对组件。只把文件读取移出窗口线程，随后按实际进程和待提交状态决定。
        await Task.Run(RequireClient);
        if(closing())return 0;
        var before=Read();
        if(!before.CanPrepare || before.Pid!=displayedPid || Mods.LaunchBlocked)
            throw new InvalidOperationException("游戏或服务状态已变化，请稍候再试。");
        if(closing())return 0;
        int pid=before.Pid;
        if(before.CanStart)
        {
            preparedPid=0;
            pid=await StartAsync(progress);
        }
        else await VerifyRuntimeAsync(pid);
        if(closing())return 0;
        RequireService();
        SyncClientChannel();
        var current=Read();
        if(!current.CanPlay || current.Pid!=pid)throw new IOException("准备期间服务或游戏状态发生变化，请重新准备。");
        preparedPid=pid;
        return pid;
    }

    public async Task<string> PlayAsync(int expectedPid,string revision,Func<bool> closing,Action<bool> retryProgress)
    {
        var before=Read();
        if(!before.CanPlay||before.Pid!=expectedPid||expectedPid<=0||preparedPid!=expectedPid||Mods.LaunchBlocked)
            throw new InvalidOperationException("游戏启动条件已变化，请稍后再试。");
        // 读文件和重算清单不占用窗口线程，避免卡住进度和关窗。Read 仍回原线程执行。
        await Task.Run(()=>
        {
            RequireClient();
            RequireService();
            if(ModManager.FeatureEnabled) Mods.RequireApplied(revision);
        });
        if(closing())return string.Empty;
        var now=Read();
        if(!now.CanPlay||now.Pid!=expectedPid||preparedPid!=expectedPid||Mods.LaunchBlocked)
            throw new IOException("服务端或游戏状态已变化，请稍后重试。");
        try
        {
            Log($"开始游戏，服务进程 {expectedPid}，MOD 清单 {revision}，正在连接本机启动组件。");
            await StartLocalGameAsync(expectedPid,revision,closing,retryProgress);
            return "游戏窗口已打开。";
        }
        catch(Win32Exception ex) when(ex.NativeErrorCode==1223)
        {
            throw new InvalidOperationException("已取消 Windows 管理员授权，游戏没有启动。",ex);
        }
    }


    public async Task<string> StopAsync(int expectedPid, bool manualBackup=false)
    {
        var now=Read();
        if(!now.CanStop || now.Pid!=expectedPid || expectedPid<=0 || !OwnsService(expectedPid))
            throw new InvalidOperationException("游戏或服务端状态已变化，本次没有停服。");
        using var parent=Process.GetProcessById(expectedPid);
        _=parent.Handle; // 持有原进程句柄到停服回读结束，与子命令核对同一实例。
        if(parent.HasExited || !Matches(parent.MainModule?.FileName,service) ||
           Marker("server.pid")!=expectedPid || Marker("ready")!=expectedPid)
            throw new InvalidOperationException("无法确认服务端归属，本次没有停服。");
        Log($"申请正常停服，进程号 {expectedPid}。");
        using var stop=InvokeService("stop",expectedPid);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(32));
        // 两段共用同一限时。子命令的退出码只描述请求提交，不能据此判定原服务已退出。
        try { await stop.WaitForExitAsync(timeout.Token); }
        catch(OperationCanceledException ex) when(timeout.IsCancellationRequested)
        {
            throw new ServiceStopTimeoutException("等待停服命令回执超时，无法确认请求是否已提交。未强制结束，请先刷新服务状态。",ex);
        }
        if(stop.ExitCode!=0)
            throw new ServiceStopException($"停服命令返回退出码 {stop.ExitCode}，无法确认请求已提交。请刷新服务状态。");
        try { await parent.WaitForExitAsync(timeout.Token); }
        catch(OperationCanceledException ex) when(timeout.IsCancellationRequested)
        {
            throw new ServiceStopTimeoutException("停服请求已提交，但等待原服务退出超时。未强制结束，请先刷新服务状态。",ex);
        }
        if(parent.ExitCode!=0)
            throw new ServiceStopException($"原服务异常退出，退出码为 {parent.ExitCode}。请查看服务端日志。");
        bool remaining;
        try
        {
            remaining=Marker("server.pid",strict:true)!=0 || Marker("ready",strict:true)!=0 ||
                Marker("stop.request",strict:true)!=0;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new ServiceStopException("原服务已退出（退出码 0），但无法核对服务标记。请检查服务状态和日志。",ex);
        }
        if(remaining)
            throw new ServiceStopException("原服务已退出（退出码 0），但目录中仍有服务标记。请刷新状态，确认是否已重新启动。");
        Log("服务端已正常关闭。");
        preparedPid=0;
        managedService=null;
        await ReleaseDatabaseAsync();
        if(!manualBackup)return "已正常保存并停服。";
        try { return "服务端已正常关闭。"+await SaveBackupAsync(); }
        catch(IOException ex)
        {
            throw new IOException("服务端已正常关闭。"+ex.Message,ex);
        }
    }

    public async Task<string> SaveBackupAsync()
    {
        try
        {
            string? file=await Task.Run(Backups.CreateManual);
            if(file==null)return "还没有可备份的角色存档。";
            Log("存档备份完成。"+file);
            return "已备份 "+file;
        }
        catch(Exception ex){throw new IOException("存档备份未完成，请在存档管理中重试。"+ex.Message,ex);}
    }
}
