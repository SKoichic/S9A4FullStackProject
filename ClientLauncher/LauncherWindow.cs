using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal sealed partial class LauncherWindow : Form
{
    private static readonly string DisplayVersion = Application.ProductVersion;
    private const string Host = "cn100.launcher.invalid";
    private readonly GameRuntime game;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    private bool pageReady;
    private long? launchSince;
    private long? warmupUntil;
    private WebView2? browser;
    private GameState state = new("unknown",0,false,0);
    private bool busy, preparing, exitRequested, initialized, canClose;
    private string working="", lastError="";
    private string? lastJson;
    private bool catalogStarted;
    // 只缓存已投递的显示字段，不缓存游戏状态读取或操作前置校验。
    private readonly record struct PageState(GameState State,bool Busy,bool Preparing,bool Exiting,
        bool Pending,int? Queued,string Working,bool ReadFailed);
    private PageState? sentState;

    public LauncherWindow(GameRuntime runtime,EventWaitHandle wake)
    {
        game=runtime;
        this.wake=wake;
        Text=$"100CN 典藏端 {DisplayVersion}  ·  本地单机";
        Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        BackColor=Color.FromArgb(12,16,29);
        ForeColor=Color.AntiqueWhite;
        Font=new Font("Microsoft YaHei UI",10);
        StartPosition=FormStartPosition.Manual;
        MaximizeBox=true;
        CreateShell();
        FitWindow(Screen.FromPoint(launchAt),true,true);
        DpiChanged+=(_,_)=>QueueFit();
        timer.Tick+=async (_,_)=>await Poll();
        FormClosing+=OnClosingRequest;
        Shown+=async (_,_)=>{
            // 先发起 WebView 环境初始化，首次状态读取仍在窗口线程按原顺序完成。
            var loading=LoadView();
            await Poll();
            if(!IsDisposed)timer.Start();
            await loading;
        };
    }

    private void FitPage()
    {
        if(browser?.CoreWebView2==null||browser.Width<100||browser.Height<100)return;
        // 首页的窄版能在 920 × 530 排下操作区，管理页沿用原来的账簿宽度。
        string url=browser.CoreWebView2.Source;
        bool home=Local(url,true)&&new Uri(url).Fragment is "" or "#home";
        double fit=(home ? Math.Min(browser.Width/920.0,browser.Height/530.0)
                         : Math.Min(browser.Width/1240.0,browser.Height/745.0))*96/DeviceDpi;
        double zoom=Math.Clamp(fit,0.25,1);
        if(Math.Abs(browser.ZoomFactor-zoom)>.001)browser.ZoomFactor=zoom;
    }

    private static bool Local(string source, bool mainOnly=false)
    {
        if(!Uri.TryCreate(source,UriKind.Absolute,out var uri) || uri.Scheme!="https" ||
           uri.Host!=Host || !uri.IsDefaultPort || uri.UserInfo.Length!=0)return false;
        var path=Uri.UnescapeDataString(uri.AbsolutePath);
        return path=="/Launcher.html" || (!mainOnly && path=="/GmAdmin.html");
    }
    private async Task LoadView()
    {
        // 首次打开和超时后重新加载都要覆盖创建环境的等待。旧调用不能接手后来的控件。
        int attempt=++loadSequence;
        _=GuardLoadAsync(attempt);
        try
        {
            string ui=PortableCheck.RequireInterface();
            string profile=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "100CN典藏端","启动器","本地界面");
            var view=new WebView2 {Dock=DockStyle.Fill,DefaultBackgroundColor=BackColor,Visible=false};
            browser=view;
            surface.Controls.Add(view);
            // 隐藏控件不会随窗体自动创建句柄，先创建宿主再异步装入本地页面。
            _=view.Handle;
            view.BringToFront();
            var env=await CoreWebView2Environment.CreateAsync(null,profile);
            if(IsDisposed||attempt!=loadSequence||browser!=view)return;
            await view.EnsureCoreWebView2Async(env);
            if(IsDisposed||attempt!=loadSequence||browser!=view)return;
            var core=view.CoreWebView2;
            core.SetVirtualHostNameToFolderMapping(Host,ui,CoreWebView2HostResourceAccessKind.Deny);
            core.Settings.AreDefaultContextMenusEnabled=false;
            core.Settings.IsStatusBarEnabled=false;
            core.Settings.IsZoomControlEnabled=false;
            view.SizeChanged+=(_,_)=>{if(!IsDisposed&&browser==view)FitPage();};
            core.SourceChanged+=(_,_)=>{
                if(IsDisposed||browser?.CoreWebView2!=core)return;
                if(!OnSavePage())LeaveSavePage();
                FitPage();
            };
            FitPage();
            core.Settings.AreDevToolsEnabled=false;
            core.Settings.AreHostObjectsAllowed=false;
            core.Settings.IsWebMessageEnabled=true;
            core.NavigationStarting+=(_,e)=>{
                if(IsDisposed||browser!=view||!Local(e.Uri)||exitRequested||modPicker!=null||gmWriting||saveEditWriting){e.Cancel=true;return;}
                if(e.Uri.Contains('#')&&pageReady&&core.Source.Split('#')[0]==e.Uri.Split('#')[0])return;
                CancelPendingUi();
                _=GuardLoadAsync(++loadSequence);
            };
            core.NewWindowRequested+=(_,e)=>e.Handled=true;
            core.PermissionRequested+=(_,e)=>e.State=CoreWebView2PermissionState.Deny;
            core.WebMessageReceived+=(_,e)=>{
                if(!Local(e.Source)||IsDisposed||browser?.CoreWebView2!=core)return;
                string action;
                try {action=e.TryGetWebMessageAsString();}catch(ArgumentException){return;}
                if(string.IsNullOrEmpty(action)||action.Length>320000)return;
                bool main=Local(e.Source,true);
                int sequence=loadSequence;
                int visit=savePageVisit;
                BeginInvoke(new Action(async ()=>{
                    if(IsDisposed||browser?.CoreWebView2!=core||sequence!=loadSequence||
                       !Local(core.Source)||Local(core.Source,true)!=main)return;
                    try
                    {
                        if(action=="shellReady"&&!main){RevealPage();return;}
                        if(!main && !exitRequested && action.StartsWith("gm:",StringComparison.Ordinal))
                        {
                            if(!pageReady)RevealPage();
                            await ExecuteGmAsync(action[3..],sequence);
                            return;
                        }
                        if(!main||!Local(core.Source,true))return;
                        if(action=="ready"){initialized=true;RevealPage();PushState(true);await FlushModList();return;}
                        if(!initialized||exitRequested)return;
                        if((action is "list" or "backup" or "openBackups" or "exportTransfer" or "importTransfer" or "undoTransfer"
                            || action.StartsWith("saveEdit:",StringComparison.Ordinal)) && !CurrentSavePage(visit))return;
                        if(action=="tools:center"){CenterLauncher(Screen.FromControl(this));return;}
                        if(action.StartsWith("shortcuts:",StringComparison.Ordinal)){await HandleShortcutsAsync(action);return;}
                        if(action.StartsWith("tools:",StringComparison.Ordinal)){await RunTools(action,sequence);return;}
                        if(action.StartsWith("perks:",StringComparison.Ordinal)){
                            Send(game.PerkSettings(action,state,!busy&&!preparing));
                            return;
                        }
                        if(action is "logs" or "serviceLogs"){await SendLogsAsync(action);return;}
                        if(action.StartsWith("picker:",StringComparison.Ordinal)){await HandlePickerAsync(action);return;}
                        if(action.StartsWith("saveEdit:",StringComparison.Ordinal)){await HandleSaveEditAsync(action[9..],sequence);return;}
                        if(action=="list"){await SendBackups();return;}
                        if(action.StartsWith("mods:",StringComparison.Ordinal)){await ExecuteMods(action[5..]);return;}
                        if(action is "play" or "backup" or "openBackups" or "exportTransfer" or "importTransfer" or "undoTransfer")await Execute(action);
                    }
                    catch(Exception ex){Notify("本次操作未完成。"+ex.Message,true);}
                }));
            };
            core.NavigationCompleted+=(_,e)=>{
                if(IsDisposed||browser?.CoreWebView2!=core)return;
                if(!e.IsSuccess)
                {
                    if(e.WebErrorStatus!=CoreWebView2WebErrorStatus.OperationCanceled)FailPage("页面加载未完成。"+e.WebErrorStatus);
                    return;
                }
                // ready 始终强制发送。导航完成只补发尚未成功投递或已变化的状态。
                if(Local(core.Source,true))PushState();
            };
            core.ProcessFailed+=(_,e)=>{
                if(!IsDisposed&&browser?.CoreWebView2==core)FailPage("本地界面进程异常。"+e.ProcessFailedKind);
            };
            core.Navigate($"https://{Host}/Launcher.html?v={DisplayVersion}&ui=20261226audit3");
        }
        catch(Exception ex)
        {
            if(!IsDisposed&&attempt==loadSequence)FailPage(ex.Message);
        }
    }

    // 同一文档内的 #saves 跳转不一定触发整页导航。离开再返回也算另一次访问。
    // 留在存档页时清空角色预览不影响本次换机。
    private int savePageVisit;
    private bool SavePageOpen=>!IsDisposed&&!exitRequested&&pageReady&&initialized&&OnSavePage();
    private bool CurrentSavePage(int visit)=>visit==savePageVisit&&SavePageOpen;
    private void LeaveSavePage()
    {
        ++savePageVisit;
        ResetSaveEditor();
    }

    private void CancelPendingUi()
    {
        initialized=pageReady=false;
        gmReadWaiting=false;
        gmExitReply=null;
        LeaveSavePage();
        sentState=null;
        lastJson=null;
        lastReport=null;
        gmSnapshot=null;
        CancelModPicker();
    }

    private bool PostToPage(string json,bool mainOnly)
    {
        if(!pageReady||IsDisposed||browser?.CoreWebView2==null||(mainOnly&&!initialized))return false;
        try
        {
            var core=browser.CoreWebView2;
            if(!Local(core.Source,mainOnly))return false;
            core.PostWebMessageAsJson(json);
            return true;
        }
        catch(Exception ex) when(ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            game.Log("界面消息暂不可用。"+ex.Message);
            return false;
        }
    }

    private void Send(string json)=>PostToPage(json,true);

    private void PushState(bool force=false)
    {
        if(IsDisposed||!pageReady||!initialized)return;
        var current=new PageState(state,busy,preparing,exitRequested,modPending,queuedMods,working,lastError.Length!=0);
        // 倒计时取实时钟，不可用静态显示字段截断。正常轮询仍每秒读取状态。
        if(!force&&!warmupUntil.HasValue&&sentState==current)return;
        bool blocked=busy||exitRequested;
        string label=exitRequested?"正在退出":preparing?"正在启动":state.Playing?"游戏运行中":state.Phase switch {
            "ready"=>"本机服务已就绪","offline"=>"独立单机","stopping"=>"正在保存存档",
            "legacy"=>"旧服务端运行中","pending"=>"本机服务准备中",_=>"服务状态未知"
        };
        string tip=working.Length!=0?working:modPending?"请先到 MOD 管理恢复上次操作":
            state.Playing?"退出游戏后可调整 MOD 和备份存档":
            state.Grace>0?$"游戏正在退出 · {state.Grace} 秒":
            queuedMods>0&&state.CanPrepare?$"{queuedMods} 项 MOD 改动将在开始游戏时应用":state.Phase switch{
                "legacy"=>"请先退出旧服务端","offline"=>"","ready"=>"",
                "unknown"=>"请查看服务日志，确认服务状态",_=>label
            };
        bool idle=!blocked&&lastError.Length==0;
        if(!state.CanStart||preparing||exitRequested)ResetSaveEditor();
        const int totalMs=GameRuntime.WarmupSeconds*1000;
        var warmup=preparing&&!exitRequested&&warmupUntil is long until
            ?new {totalMs,remainingMs=Math.Clamp(until-Environment.TickCount64,0L,totalMs)}
            :null;
        var json=JsonSerializer.Serialize(new {type="state",phase=state.Phase,label,tip,
            busy=blocked,modPending,canNpk=idle&&state.CanNpk,canPvf=idle&&state.CanPrepare,
            canApply=idle&&!modPending&&state.CanPvf,version=DisplayVersion,
            canPlay=idle&&!modPending&&state.CanPrepare,canBackup=idle&&state.CanPrepare,
            canSaveEdit=idle&&!preparing&&state.CanStart,
            playing=state.Playing,launching=preparing&&!exitRequested,warmup});
        if(force||lastJson!=json)
        {
            if(!PostToPage(json,true))
            {
                sentState=null;
                lastJson=null;
                return;
            }
            lastJson=json;
        }
        sentState=warmupUntil.HasValue?null:current;
    }

    private void Notify(string message,bool error=false)
    {
        if(IsDisposed||message.Length==0)return;
        game.Log(message);
        PostToPage(JsonSerializer.Serialize(new {type=error?"failure":"notice",message}),false);
    }

    private Task? listingBackups;
    private bool backupsChanged;
    private int listingBackupsVisit;

    private Task SendBackups(bool changed=false)
    {
        if(!SavePageOpen)return Task.CompletedTask;
        // 同一次访问的并发查看合并。生成新备份或重新进入存档页时，补读新快照。
        if(listingBackups is {IsCompleted:false})
        {
            backupsChanged|=changed||listingBackupsVisit!=savePageVisit;
            return listingBackups;
        }
        return listingBackups=ReadBackupListAsync();
    }

    private async Task ReadBackupListAsync()
    {
        do
        {
            backupsChanged=false;
            listingBackupsVisit=savePageVisit;
            try
            {
                var entries=await Task.Run(game.Backups.List);
                if(!backupsChanged&&CurrentSavePage(listingBackupsVisit))
                    Send(JsonSerializer.Serialize(new {type="backups",entries}));
            }
            catch(Exception e)
            {
                if(!backupsChanged&&CurrentSavePage(listingBackupsVisit))Notify("无法读取备份目录。"+e.Message,true);
            }
        } while(backupsChanged&&SavePageOpen);
    }

    private bool RefreshState()
    {
        RefreshModPending();
        try {state=game.Read();lastError="";return true;}
        catch(Exception e)
        {
            state=new GameState("unknown",0,false,0);
            if(lastError!=e.Message){game.Log(e.Message);lastError=e.Message;}
            return false;
        }
    }

    private async Task Poll()
    {
        if(IsDisposed||exitRequested)return;
        WakeIfRequested();
        if(IsDisposed||exitRequested)return;
        if(busy&&launchSince.HasValue)
        {
            long seconds=(Environment.TickCount64-launchSince.Value)/1000;
            working=$"正在等待游戏窗口 · {seconds} 秒";
            PushState();
        }
        if(busy)return;
        // 换页时上一个操作可能尚未结束。只通知当前 GM 页补读，不保留或重放操作请求。
        if(gmReadWaiting&&pageReady&&!initialized&&PostToPage("{\"type\":\"gmReady\"}",false))
            gmReadWaiting=false;
        var prev=state;
        bool inBackground=WindowState==FormWindowState.Minimized||Form.ActiveForm!=this;
        if(!game.KeepPlayingDisplay(state,inBackground&&pageReady&&!modListRequested&&!modPending&&lastError.Length==0))
            RefreshState();
        PushState();
        if(prev.Phase=="ready"&&state.Phase=="offline")
            Notify("服务端已退出，请查看服务日志。",true);
        else if(prev.Playing&&!state.Playing&&state.Phase=="ready")
            Notify("游戏已退出。需要备份时请打开存档管理。");
        await FlushModList();
        // 主页投递状态后的空闲轮询才启动预读。把首次点击、待恢复的事务及前台操作放在前面。
        if(!catalogStarted&&!busy&&!exitRequested&&!IsDisposed&&!modPending&&pageReady&&initialized&&sentState.HasValue)
        {
            catalogStarted=true;
            _=game.Mods.WarmCatalogAsync();
        }
    }

    private void ShowFolder(string directory)
    {
        bool backups=directory==game.Backups.Folder;
        if(!backups&&directory!=game.Mods.Folder)return;
        ModImport.CheckParents(directory);
        var options=new EnumerationOptions {AttributesToSkip=FileAttributes.ReparsePoint|FileAttributes.System|FileAttributes.Hidden};
        string[] entries=Directory.Exists(directory)
            ? new DirectoryInfo(directory).EnumerateFileSystemInfos("*",options)
              .Where(f=>!backups||f.Extension.Equals(".zip",StringComparison.OrdinalIgnoreCase))
              .Take(501).Select(f=>f.Name).OrderByDescending(n=>n,StringComparer.CurrentCultureIgnoreCase).ToArray()
            : [];
        Send(JsonSerializer.Serialize(new {type="directory",title=backups?"独立单机备份目录":"已添加的作品目录",
            folder=directory,items=entries.Take(500),clipped=entries.Length>500}));
    }

    private void ProgressText(string message,long? deadline=null)
    {
        working=message;
        warmupUntil=deadline;
        PushState();
    }

    private async Task Execute(string action)
    {
        if(busy||exitRequested||IsDisposed)return;
        busy=true;
        try
        {
            if(action=="play")game.Mods.AllowCatalogPreload(false);
            if(action=="openBackups"){ShowFolder(game.Backups.Folder);return;}
            int displayedPid=state.Pid;
            if(!RefreshState())throw new InvalidOperationException("无法读取本机服务状态。"+lastError);
            if(action=="play")
            {
                if(modPending)throw new InvalidOperationException("上次 MOD 切换尚未完成，请先到 MOD 管理恢复。");
                if(!state.CanPrepare||state.Pid!=displayedPid)
                    throw new InvalidOperationException("游戏或服务状态已变化，请稍候再试。");
                preparing=true;
                var prepared=await PrepareModsForPlayAsync(displayedPid);
                if(exitRequested)return;
                void ShowPlayProgress(string text,long? deadline)
                {
                    // 仅在服务已就绪的既有倒计时内让未取消的预读继续。此处不创建新任务。
                    if(deadline.HasValue)game.Mods.AllowCatalogPreload(true);
                    ProgressText(text,deadline);
                }
                int pid=await game.PreparePlayAsync(prepared.ServicePid,ShowPlayProgress,()=>exitRequested||IsDisposed);
                if(exitRequested||pid==0)return;
                game.Mods.AllowCatalogPreload(false);
                launchSince=Environment.TickCount64;
                ProgressText("正在启动单机游戏");
                var result=await game.PlayAsync(pid,prepared.Revision,()=>exitRequested||IsDisposed,waiting=>{
                    launchSince=waiting?null:Environment.TickCount64;
                    ProgressText(waiting?"游戏提前退出，3 秒后重试一次":"正在重新启动游戏");
                });
                if(!exitRequested)Notify(result);
            }
            else if(action is "exportTransfer" or "importTransfer" or "undoTransfer")
            {
                await TransferAsync(action,displayedPid);
            }
            else if(action=="backup")
            {
                if(state.Pid!=displayedPid||!state.CanPrepare)
                    throw new InvalidOperationException("请先退出游戏，等待存档写入完成。");
                ProgressText("正在备份存档");
                string result=state.CanStop ? await game.StopAsync(state.Pid,true) : await game.SaveBackupAsync();
                Notify(result);
                await SendBackups(changed:true);
            }
        }
        catch(Exception ex){Notify(ex.Message,true);}
        finally
        {
            if(action=="play")
            {
                // 合包或布局升级取消的预读由下一次空闲轮询重新建立，普通启动继续原进度。
                game.Mods.AllowCatalogPreload(true);
                if(game.Mods.CatalogPreloadCanceled)catalogStarted=false;
            }
            busy=preparing=false;working="";launchSince=warmupUntil=null;
            if(!IsDisposed&&!exitRequested)
            {
                RefreshState();PushState(true);
                await FlushModList();
            }
        }
    }

    private async void OnClosingRequest(object? sender,FormClosingEventArgs e)
    {
        if(canClose||e.CloseReason is CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing)return;
        e.Cancel=true;
        if(exitRequested)return;
        exitRequested=true;
        try
        {
            // 离开 FormClosing 回调后才允许再次 Close，避免同步重入。
            await Task.Yield();
            if(IsDisposed)return;
            if(modPicker!=null)
            {
                Send(JsonSerializer.Serialize(new {type="modPickerDone",view=modPicker.View}));
                CancelModPicker();
            }
            // 启动中立即撤下倒计时。存档修改或换机正在提交时，不提前刷新编辑状态。
            if(busy)
            {
                if(preparing)ProgressText("当前启动操作结束后会自动退出。");
                Notify("当前操作结束后会自动退出。");
            }
            while(busy&&!IsDisposed)await Task.Delay(150);
            if(IsDisposed)return;
            ProgressText("正在退出");
            game.ReleaseDisplayWatch();
            await FinishSessionAsync();
            if(!IsDisposed){canClose=true;Close();}
        }
        catch(Exception ex)
        {
            if(IsDisposed)return;
            exitRequested=false;working="";
            if(WindowState==FormWindowState.Minimized)WindowState=FormWindowState.Normal;
            RefreshState();PushState(true);
            ResumeGmReply();
            Notify(ex.Message,true);
            if(!pageReady)FailPage(ex.Message);
        }
    }

    private Task FinishSessionAsync() => game.EndSessionAsync(text=>{ProgressText(text);Notify(text);});

    protected override void Dispose(bool disposing)
    {
        if(disposing){timer.Dispose();game.ReleaseDisplayWatch();CancelPendingUi();}
        base.Dispose(disposing);
    }
}
