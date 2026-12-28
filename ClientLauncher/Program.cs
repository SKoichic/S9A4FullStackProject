internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // 发行版子进程（服务端、合并器）共用随包桌面运行时。环境仅在本进程及子进程中生效。
        var server=new DirectoryInfo(AppContext.BaseDirectory).Parent;
        if(server?.Name=="服务端")
        {
            string runtime=Path.Combine(server.FullName,"运行库");
            if(Directory.Exists(Path.Combine(runtime,"host","fxr")))
                Environment.SetEnvironmentVariable("DOTNET_ROOT_X64",runtime);
        }
        string? checkedRoot=null;
        // --check-runtime 单独调用仍只自检。普通双击由同一外壳发出一次性的本地接管事件。
        if(args.Length>1&&args[0]=="--check-runtime")return 2;
        if(args is ["--check-runtime"])
        {
            using var ready=TakeLaunchEvent();
            string report;
            try
            {
                checkedRoot=Workspace();
                report=PortableCheck.Verify(checkedRoot);
            }
            catch(Exception e)
            {
                WriteCheckReport(e.GetBaseException().Message);
                return 20;
            }
            if(ready==null)
            {
                WriteCheckReport(report);
                return 0;
            }
            // 此后使用原来的互斥、唤醒与主窗口流程，不把临时管道留给服务或客户端。
            DisconnectProbeOutput();
            ready.Set();
        }
        if(args.Length>0&&args[0]=="--open-solo")
        {
            if(args.Length!=3||!int.TryParse(args[1],out var pid)||pid<=0||!Guid.TryParseExact(args[2],"N",out _))
                return 10;
            // 只有启动本机游戏的短时进程需要提升权限，不给整个桌面界面提升权限。
            try { return new GameRuntime(Workspace()).OpenSoloAsync(pid,args[2]).GetAwaiter().GetResult(); }
            catch { return 19; }
        }
        ApplicationConfiguration.Initialize();
        try
        {
            var root=checkedRoot??Workspace();
            // 保留原版单实例门槛和固定端口。唤醒事件只属于这一套实际运行目录。
            string run=Path.TrimEndingDirectorySeparator(Path.GetFullPath(new LocalPaths(root).Run));
            var key=System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(run.ToUpperInvariant()));
            string name=@"Local\CN100DesktopLauncherWakeV2_"+Convert.ToHexString(key);
            using var single=new Mutex(false,@"Local\CN100DesktopLauncherA");
            if(!ClaimWindow(single,name))return 0;
            try
            {
                using var wake=new EventWaitHandle(false,EventResetMode.ManualReset,name);
                var runtime=new GameRuntime(root);
                using var window=new LauncherWindow(runtime,wake);
                Application.Run(window);
            }
            finally { single.ReleaseMutex(); }
        }
        catch (UnauthorizedAccessException)
        {
            LauncherWindow.ReportStartupError("无法访问本机启动器或运行目录。请确认当前账号有权限，并检查已有窗口是否以其他权限运行。");
            return 1;
        }
        catch (Exception ex)
        {
            LauncherWindow.ReportStartupError(ex.Message);
            return 1;
        }
        return 0;
    }

    private static bool ClaimWindow(Mutex single,string name)
    {
        static bool Own(Mutex mutex,int wait)
        {
            try { return mutex.WaitOne(wait); }
            catch(AbandonedMutexException){return true;}
        }

        // 保留首次建窗前的短暂等待。只等同目录、同协议的接收者确认唤醒。
        for(int i=0;i<6;i++)
        {
            if(Own(single,i==0 ? 0 : 40))return true;
            if(!EventWaitHandle.TryOpenExisting(name,out var wake))continue;
            using(wake)
            {
                // 手动复位。旧窗口真正接回前台后才复位。退出期间不能吞掉重开请求。
                wake.Set();
                long until=Environment.TickCount64+8000;
                while(wake.WaitOne(0))
                {
                    if(Own(single,80))
                    {
                        // 原窗口已经正常接收，随后才关闭时，不再替用户打开。
                        if(wake.WaitOne(0))return true;
                        single.ReleaseMutex();
                        return false;
                    }
                    if(Environment.TickCount64>=until && wake.WaitOne(0))
                        throw new InvalidOperationException("本目录的启动器仍在处理操作。请等原窗口处理完成后再试。");
                }
                return false;
            }
        }
        throw new InvalidOperationException("已有启动器正在运行，无法确认它属于本目录。请退出已打开的启动器后再打开这一份。");
    }

    private static void WriteCheckReport(string text)
    {
        using var output=new StreamWriter(Console.OpenStandardOutput(),new System.Text.UTF8Encoding(false));
        output.WriteLine(text);
    }

    private static EventWaitHandle? TakeLaunchEvent()
    {
        const string key="CN100_CHECK_AND_SHOW";
        string? value=Environment.GetEnvironmentVariable(key);
        if(value==null)return null;
        Environment.SetEnvironmentVariable(key,null);
        if(value.Length<32||!Guid.TryParseExact(value[..32],"N",out _)||
           !Console.IsOutputRedirected||!Console.IsErrorRedirected)return null;
        try
        {
            if(!EventWaitHandle.TryOpenExisting(@"Local\CN100CheckAndShow_"+value[..32],out var ready))return null;
            Environment.SetEnvironmentVariable("DOTNET_DISABLE_GUI_ERRORS",value.Length==32 ? null : value[32..]);
            return ready;
        }
        catch(UnauthorizedAccessException){return null;}
        catch(WaitHandleCannotBeOpenedException){return null;}
        catch(IOException){return null;}
    }

    private static void DisconnectProbeOutput()
    {
        // 只处理外壳为本次检查重定向的 stdout 与 stderr。它们尚未由 Console 打开。
        foreach(int stream in new[]{-11,-12})
        {
            var handle=GetStdHandle(stream);
            if(handle==0||handle==-1||GetFileType(handle)!=3)continue;
            if(SetStdHandle(stream,0))
                new Microsoft.Win32.SafeHandles.SafeFileHandle(handle,ownsHandle:true).Dispose();
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll",ExactSpelling=true)]
    private static extern nint GetStdHandle(int stream);
    [System.Runtime.InteropServices.DllImport("kernel32.dll",ExactSpelling=true)]
    private static extern uint GetFileType(nint handle);
    [System.Runtime.InteropServices.DllImport("kernel32.dll",ExactSpelling=true)]
    private static extern bool SetStdHandle(int stream,nint handle);

    private static string Workspace()
    {
        var dir=new DirectoryInfo(AppContext.BaseDirectory);
        // 成品启动器的路径还须与 FreshRoot.SoloLogin 认领的完整路径一致。
        // 如果只复制了启动器目录，不向上寻找另一份游戏或数据。
        if(dir.Name.Equals("100CN典藏启动器",StringComparison.OrdinalIgnoreCase))
        {
            if(dir.Parent is {Name:"服务端",Parent:{} release})return release.FullName;
            if(dir.Parent is {Name:"单机版本",Parent:{Name:"06-版本成品",Parent:{} development}})
                return development.FullName;
            throw new DirectoryNotFoundException("启动器目录不完整。请将整套游戏一起移动，保留原目录层级。");
        }
        // 调试输出只认启动器源码工程自己的 bin。普通副本改名后不得从上级认领另一份离线资料。
        for(DirectoryInfo? node=dir;node!=null;node=node.Parent)
        {
            if(node.Name is "服务端" or "06-版本成品")break;
            if(node.Name.Equals("bin",StringComparison.OrdinalIgnoreCase) &&
                node.Parent is {Name:"100CN启动器",Parent:{Name:"02-开发源码",Parent:{} root}} project &&
                File.Exists(Path.Combine(project.FullName,"100CN启动器.csproj")) &&
                Directory.Exists(Path.Combine(root.FullName,"01-单机运行","服务端")) &&
                Directory.Exists(Path.Combine(root.FullName,"06-版本成品","客户端-脱壳")))
                return root.FullName;
        }
        throw new DirectoryNotFoundException("请完整解压，保留同级的「服务端」和「客户端」，再从「服务端」打开启动单机。");
    }
}
