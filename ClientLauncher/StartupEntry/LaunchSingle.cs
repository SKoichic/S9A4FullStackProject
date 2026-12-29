using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("100CN 典藏端 · 启动单机")]
[assembly: AssemblyVersion("1.3.0.0")]
[assembly: AssemblyInformationalVersion("1.3")]

internal static class StartSolo
{
    // 用 Windows 自带的 .NET Framework 4 启动。即使缺 .NET 10 也能提示安装桌面运行时。
    [STAThread]
    private static int Main(string[] args)
    {
        bool check=args.Length==1 && args[0]=="--check";
        if(args.Length!=0 && !check)return 2;
        try
        {
            var here=new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            string developer=Path.Combine(here.FullName,@"06-版本成品\单机版本\100CN典藏启动器");
            string packaged=Path.Combine(here.FullName,"100CN典藏启动器");
            bool release=here.Name=="服务端";
            // 工作区整体移动后，最外层目录也可能叫“服务端”。两套入口同时存在时不猜。
            if(release && Directory.Exists(developer) && Directory.Exists(Path.Combine(here.FullName,@"01-单机运行\服务端")))
            {
                if(Directory.Exists(packaged) || Directory.Exists(Path.Combine(here.FullName,"核心")) ||
                    Directory.Exists(Path.Combine(here.FullName,"单机通信")))
                    throw new InvalidOperationException("此处同时存在两套目录。请从要使用的那一套 100CN典藏启动器 目录直接打开 100CN启动器.exe。");
                release=false;
            }
            string folder=release ? packaged : developer;
            string exe=Path.Combine(folder,"100CN启动器.exe");
            foreach(string suffix in new[]{".exe",".dll",".deps.json",".runtimeconfig.json"})
                if(!File.Exists(Path.ChangeExtension(exe,suffix)))
                    throw new FileNotFoundException("缺少 100CN启动器"+suffix+"。请完整解压，保留同级的「服务端」和「客户端」，恢复同版启动器。");
            var probe=new ProcessStartInfo(exe,"--check-runtime"){
                UseShellExecute=false, WorkingDirectory=folder, CreateNoWindow=true,
                RedirectStandardOutput=true, RedirectStandardError=true, StandardOutputEncoding=Encoding.UTF8
            };
            // 旧启动器只认单个 --check-runtime 参数。只有普通双击才提供本次接管事件。
            probe.EnvironmentVariables.Remove(LaunchEvent);
            var previous=probe.EnvironmentVariables["DOTNET_DISABLE_GUI_ERRORS"];
            probe.EnvironmentVariables["DOTNET_DISABLE_GUI_ERRORS"]="1";
            string report;
            using(var ready=check ? null : CreateLaunchEvent(probe,previous))
            using(var child=Process.Start(probe))
            {
                var error=child.StandardError.ReadToEndAsync();
                var output=child.StandardOutput.ReadToEndAsync();
                if(ready!=null)
                {
                    // 先收到同一进程的检查成功信号就放行。唤醒已有窗口时进程也可能先退出。
                    while(!child.HasExited)
                        if(ready.WaitOne(30))return 0;
                    if(ready.WaitOne(0))return 0;
                }
                child.WaitForExit();
                report=output.GetAwaiter().GetResult().Trim();
                error.GetAwaiter().GetResult();
                if(child.ExitCode==20 && report.Length!=0)throw new InvalidOperationException(report);
                if(child.ExitCode!=0 || report.Length==0)
                    throw new InvalidOperationException("无法载入 100CN 启动器。请安装或修复 Microsoft .NET 10 桌面运行时（Windows Desktop Runtime x64，可用离线安装程序），再试一次。\n检查代码 "+child.ExitCode);
            }
            if(check)Write(report);
            // 旧版没有接管信号。必须先收齐非空的成功报告并核对退出码。
            else using(Process.Start(new ProcessStartInfo(exe){WorkingDirectory=folder,UseShellExecute=false})){}
            return 0;
        }
        catch(Exception e)
        {
            if(check)Write(e.Message);
            else MessageBox.Show(e.Message,"100CN 典藏端 · 启动检查",MessageBoxButtons.OK,MessageBoxIcon.Warning);
            return 1;
        }
    }

    private const string LaunchEvent="CN100_CHECK_AND_SHOW";

    private static EventWaitHandle CreateLaunchEvent(ProcessStartInfo probe,string previous)
    {
        string id=Guid.NewGuid().ToString("N");
        try
        {
            bool created;
            var ready=new EventWaitHandle(false,EventResetMode.ManualReset,@"Local\CN100CheckAndShow_"+id,out created);
            if(!created){ready.Dispose();return null;}
            // 只传给这一子进程。后缀用于进检查前后的子进程环境还原。
            probe.EnvironmentVariables[LaunchEvent]=id+(previous??"");
            return ready;
        }
        catch(UnauthorizedAccessException){return null;}
        catch(WaitHandleCannotBeOpenedException){return null;}
        catch(IOException){return null;}
    }

    private static void Write(string text)
    {
        using(var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)))output.WriteLine(text);
    }
}
