using System.Security.Cryptography;
using System.Text.Json;

internal sealed partial class GameRuntime
{
    internal SoloTransfer OfflineTransfer()
    {
        if(!Read().CanStart)throw new InvalidDataException("请先退出游戏并等待本机服务正常结束。");
        return new SoloTransfer(state,()=>Active("DNF.exe",client,oldClient) ||
            Active("DnfBridge.exe",bridgeDir,bridgeDir) || Active("FreshRoot.exe",oldService,serviceDir));
    }
}

internal sealed partial class LauncherWindow
{
    private const string TransferFilter="100CN 加密换机档 (*.cn100save)|*.cn100save";

    // 只有本地存档管理页面能发起动作。文件、口令与导入确认均在宿主选择，不接受网页参数。
    private async Task TransferAsync(string action,int displayedPid)
    {
        int visit=savePageVisit;
        if(!CurrentSavePage(visit))return;
        ProgressText("正在准备换机");
        byte[]? password=null;
        // 真正开始写入后必须等待完成，并如实告知结果。此前切页只取消本次选择。
        bool started=false;
        try
        {
            if(!state.CanPrepare || state.Pid!=displayedPid)
                throw new InvalidDataException("游戏或服务端状态已变化。请退出游戏并等待写入完成。");
            if(action=="undoTransfer")
            {
                if(!ConfirmTransfer("将优先恢复中断前的文件，否则切换到上一次操作前的本机存档。\n"+
                    "普通撤销可再次切回，中断恢复仅还原完整原档。若原先没有存档，将恢复为未建档状态。\n"+
                    "若之前拷入的身份在本机不可用，撤销后仍需在原机导出。确定继续吗？"))return;
                var offline=await PrepareTransferAsync(action,displayedPid,visit);
                if(offline==null || !CurrentSavePage(visit))return;
                ResetSaveEditor();
                gmSnapshot=null;
                ProgressText("正在恢复上一次切换前的文件");
                started=true;
                ShowTransferResult(await Task.Run(offline.Undo));
                return;
            }

            bool exporting=action=="exportTransfer";
            string? zip=null;
            string? file;
            if(exporting)
            {
                var choice=MessageBox.Show(this,
                    "选择旧机的导出来源。\n\n「是」使用当前独立存档。\n「否」选择本机原 Windows 用户创建的完整 ZIP 备份。",
                    "导出换机档",MessageBoxButtons.YesNoCancel,MessageBoxIcon.Question);
                if(choice==DialogResult.Cancel||!CurrentSavePage(visit))return;
                if(choice==DialogResult.No)
                {
                    zip=SelectTransferFile(true);
                    if(zip==null||!CurrentSavePage(visit))return;
                }
                file=ChooseTransferDestination();
            }
            else file=SelectTransferFile(false);
            if(file==null || !CurrentSavePage(visit))return;
            password=SoloTransferPrompt.Ask(this,exporting);
            if(password==null || !CurrentSavePage(visit))return;

            if(exporting)
            {
                var offline=await PrepareTransferAsync(action,displayedPid,visit);
                if(offline==null || !CurrentSavePage(visit))return;
                ProgressText("正在校验并加密存档");
                started=true;
                int count=await Task.Run(()=>offline.Export(file,password,zip));
                CryptographicOperations.ZeroMemory(password);
                ShowTransferResult($"已导出换机档，配套账号有 {count} 个角色。\n请把 .cn100save 文件带到新机，在存档管理中导入。请分开保管口令。",exported:true);
                return;
            }

            ProgressText("正在核对换机档和账号");
            using var incoming=await Task.Run(()=>SoloTransfer.ReadPackage(file,password));
            CryptographicOperations.ZeroMemory(password);
            if(!CurrentSavePage(visit))return;
            string description=incoming.Characters==0 ? "该账号没有角色。" : $"该账号有 {incoming.Characters} 个角色。";
            if(!ConfirmTransfer(description+"\n导入后将整组切换账号、角色、邮箱、拍卖和角色快捷设置，不合并两边的进度。\n"+
                "会先保留本机原档，可在存档管理中撤销。确定导入吗？"))return;
            var target=await PrepareTransferAsync(action,displayedPid,visit);
            if(target==null || !CurrentSavePage(visit))return;
            // 换机可能仅替换邮箱和角色设置。即使主档版本未变，也不能沿用旧预览或 GM 会话票据。
            ResetSaveEditor();
            gmSnapshot=null;
            ProgressText("正在保留本机原档并导入");
            started=true;
            await Task.Run(()=>target.Import(incoming));
            ShowTransferResult("换机档已导入并回读。下次开始游戏时将加载导入的账号。");
        }
        catch(Exception error)
        {
            if(password!=null)CryptographicOperations.ZeroMemory(password);
            // 文件选择、链接校验、ZIP 和系统异常可能含路径，不把异常原文交给网页或日志。
            string text=error switch
            {
                InvalidDataException e when e.Message.StartsWith("导入路径不能经过",StringComparison.Ordinal)=>"请选择不经过链接或目录联接的普通文件。",
                InvalidDataException e=>e.Message,
                CryptographicException when action=="exportTransfer"=>"无法打开旧机身份。请用创建存档的原 Windows 用户和配套备份导出。",
                CryptographicException when action=="undoTransfer"=>"无法打开本机回退件。若复制了另一台电脑的中断现场，请保留该目录，在完整的新目录中导入换机档。",
                CryptographicException=>"无法为当前 Windows 用户保护存档，请保留原件并检查本机用户环境。",
                JsonException=>"换机数据不完整，请使用同一次保存的完整文件。",
                UnauthorizedAccessException=>"目录不可读写，请检查文件权限。",
                IOException=>"请检查文件完整性、磁盘空间、文件占用和服务状态。导出时请使用新文件名。",
                _=>"请检查来源文件和本机服务状态，保留原件后重试。"
            };
            text=RecordSaveIssue(action,error,text);
            if(!exitRequested&&!IsDisposed&&(started||CurrentSavePage(visit)))
                ShowTransferDialog(text,"本次换机操作未完成",MessageBoxIcon.Warning);
        }
        finally {if(password!=null)CryptographicOperations.ZeroMemory(password);}
    }

    // 操作已经返回结果。界面或日志不可用时只处理提示，不能把结果改成换机失败。
    private void ShowTransferResult(string message,bool exported=false)
    {
        if(IsDisposed)return;
        if(!exported)
        {
            try
            {
                game.Log(message);
                if(PostToPage(JsonSerializer.Serialize(new {type="notice",message}),false))return;
            }
            catch(Exception) { /* 改用本机窗口提示。 */ }
        }
        ShowTransferDialog(message,exported?"换机档已保存":"存档管理",MessageBoxIcon.Information);
    }

    private void ShowTransferDialog(string message,string title,MessageBoxIcon icon)
    {
        if(exitRequested||IsDisposed)return;
        try { MessageBox.Show(this,message,title,MessageBoxButtons.OK,icon); }
        catch(Exception)
        {
            // 只记录固定标题，不记录导出位置、角色数或系统异常原文。
            try { game.Log(title+"，界面提示暂不可用。"); }
            catch(Exception) { }
        }
    }

    private bool ConfirmTransfer(string prompt)=>!exitRequested&&!IsDisposed &&
        MessageBox.Show(this,prompt,"存档管理",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2)==DialogResult.Yes;

    private async Task<SoloTransfer?> PrepareTransferAsync(string action,int displayedPid,int visit)
    {
        if(!CurrentSavePage(visit))return null;
        var current=game.Read();
        if(!current.CanPrepare||current.Pid!=displayedPid)
            throw new InvalidDataException("服务或游戏状态发生变化，请稍后再试。");
        if(current.CanStop)
        {
            if(!ConfirmTransfer("本机服务仍在运行。是否先正常保存并停服，再继续本次操作？"))return null;
            if(!CurrentSavePage(visit))return null;
            ProgressText("正在正常保存并关闭本机服务");
            try { await game.StopAsync(current.Pid); }
            catch(Exception error)
            {
                // 仅转达服务明确提供的固定提示。系统异常可能包含本机路径。
                string reason=error switch
                {
                    ServiceStopException e=>e.Message,
                    ServiceStopTimeoutException e=>e.Message,
                    TimeoutException=>"等待停服确认超时。请稍后查看本机服务状态。",
                    InvalidOperationException=>"本机服务状态已变化，请刷新后再试。",
                    _=>"未能确认本机服务正常退出，请检查服务状态和日志。"
                };
                // 沿用“运行状态不允许”编号，避免将停服问题归到换机档读写。
                var blocked=new InvalidDataException("请先退出游戏并等待本机服务正常结束。",error);
                string operation=action switch { "exportTransfer"=>"导出","importTransfer"=>"导入",_=>"撤销换机" };
                string text=RecordSaveIssue(action,blocked,reason+"本次未执行"+operation+"。");
                if(CurrentSavePage(visit))
                    ShowTransferDialog(text,"换机准备未完成",MessageBoxIcon.Warning);
                return null;
            }
        }
        return CurrentSavePage(visit) ? game.OfflineTransfer() : null;
    }

    private string? SelectTransferFile(bool zip)
    {
        using var picker=new OpenFileDialog
        {
            Title=zip?"选择原机的完整单机备份":"选择旧机导出的换机档",
            Filter=zip?"本机独立存档备份 (*.zip)|*.zip":TransferFilter,
            CheckFileExists=true,Multiselect=false,RestoreDirectory=true,DereferenceLinks=false,AddToRecent=false
        };
        if(zip && Directory.Exists(game.Backups.Folder))picker.InitialDirectory=game.Backups.Folder;
        if(picker.ShowDialog(this)!=DialogResult.OK)return null;
        return TransferPath(picker.FileName,zip?".zip":".cn100save");
    }

    private string? ChooseTransferDestination()
    {
        using var picker=new SaveFileDialog
        {
            Title="保存新的加密换机档",Filter=TransferFilter,DefaultExt="cn100save",
            FileName=$"100CN-换机-{DateTime.Now:yyyyMMdd-HHmmss}.cn100save",
            AddExtension=true,RestoreDirectory=true,DereferenceLinks=false,OverwritePrompt=false,AddToRecent=false
        };
        while(picker.ShowDialog(this)==DialogResult.OK)
        {
            string file=TransferPath(picker.FileName,".cn100save");
            if(!File.Exists(file)&&!Directory.Exists(file))return file;
            MessageBox.Show(this,"该名称已存在，请另选文件名。","保留已有文件",MessageBoxButtons.OK,MessageBoxIcon.Information);
        }
        return null;
    }

    private static string TransferPath(string path,string extension)
    {
        string file=Path.GetFullPath(path);
        if(!Path.GetExtension(file).Equals(extension,StringComparison.OrdinalIgnoreCase) ||
            file[Path.GetPathRoot(file)!.Length..].Contains(':'))
            throw new InvalidDataException("请选择扩展名为 "+extension+" 的普通文件。");
        ModImport.CheckParents(file);
        return file;
    }
}
