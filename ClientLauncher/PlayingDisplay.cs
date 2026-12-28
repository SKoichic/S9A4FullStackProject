using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal sealed partial class GameRuntime
{
    // 仅供窗口定时刷新。启动、退出和所有实际操作仍使用 Read() 核对当前状态。
    private SafeProcessHandle? displayClient, displayService;
    private (SessionProcess Player,SessionProcess Server)? displaySession;
    private long nextDisplayRead, retryDisplayWatch;
    private const int DisplayCheckMs=10_000;
    private const uint Synchronize=0x00100000, WaitTimeout=258;

    [DllImport("kernel32.dll",ExactSpelling=true)]
    private static extern SafeProcessHandle OpenProcess(uint access,bool inheritHandle,int processId);
    [DllImport("kernel32.dll",ExactSpelling=true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle,uint milliseconds);

    private static SafeProcessHandle? WatchForDisplay(SessionProcess expected,string image)
    {
        // 只取同步等待权。先取得这一实例的句柄，再复核路径和启动时间，避免进程号复用。
        var handle=OpenProcess(Synchronize,false,expected.Id);
        bool keep=false;
        try
        {
            if(handle.IsInvalid)return null;
            using var current=Process.GetProcessById(expected.Id);
            if(!expected.MatchesProcess(current,image))return null;
            keep=true;
            return handle;
        }
        catch(Exception e) when(e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
        finally { if(!keep)handle.Dispose(); }
    }

    internal void ReleaseDisplayWatch()
    {
        displayClient?.Dispose();
        displayService?.Dispose();
        displayClient=displayService=null;
        displaySession=null;
        nextDisplayRead=retryDisplayWatch=0;
    }

    internal bool KeepPlayingDisplay(GameState shown,bool background)
    {
        if(!background||!shown.Playing||shown.Phase!="ready"||shown.Grace!=0||
           managedClient is not {} player||managedService is not {} server||server.Id!=shown.Pid)
        {
            ReleaseDisplayWatch();
            return false;
        }
        var now=Environment.TickCount64;
        if(displaySession is {} previous&&previous!=(player,server))ReleaseDisplayWatch();
        if(now<retryDisplayWatch)return false;
        displayClient??=WatchForDisplay(player,ClientImage);
        if(displayClient!=null)displayService??=WatchForDisplay(server,service);
        if(displayClient==null||displayService==null)
        {
            ReleaseDisplayWatch();
            retryDisplayWatch=now+DisplayCheckMs;
            return false;
        }
        displaySession=(player,server);
        // 两个进程都仍存活才能保留「游戏运行中」。退出或等待失败立即走原流程。
        if(WaitForSingleObject(displayClient,0)!=WaitTimeout||WaitForSingleObject(displayService,0)!=WaitTimeout)
        {
            ReleaseDisplayWatch();
            return false;
        }
        if(now<nextDisplayRead)return true;
        nextDisplayRead=now+DisplayCheckMs;
        return false;
    }
}
