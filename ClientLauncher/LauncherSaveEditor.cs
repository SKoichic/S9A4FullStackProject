using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RoleView = OfflineSaveRole.View;

internal sealed partial class GameRuntime
{
    // Read() probes server.lock. The transaction already owns it at this point.
    // Check the actual executables instead of mistaking our own lock for a service.
    internal OfflineSaveTransaction CreateSaveEditor(Action requireCurrent) => new(state, () =>
    {
        if (Active("DNF.exe",client,oldClient) ||
            Active("FreshRoot.exe",oldService,serviceDir) ||
            Active("DnfBridge.exe",bridgeDir,bridgeDir))
            throw new OfflineSaveBusyException();
        requireCurrent();
    }, requireCurrent);
}

internal sealed class OfflineSaveBusyException : Exception { }

internal sealed partial class LauncherWindow
{
    private sealed class SaveEditProblem(string text) : Exception(text) { }
    private sealed record EditRoster(string Ticket, string Revision, Dictionary<string,RoleView> Roles);
    private sealed record EditDelta(string Label,long Before,long After);
    private sealed record EditPlan(string Token, string Key, string? Backup, long Started, string Day,
        Dictionary<string,long> Changes, RoleView Before, RoleView After, EditDelta[] Diffs);

    private static readonly JsonSerializerOptions SaveReplyOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] SaveEditorJobs =
    [
        "男鬼剑士","女格斗家","男神枪手","女魔法师","男圣职者","女神枪手","暗夜使者","男格斗家",
        "男魔法师","黑暗武士","缔造者","女鬼剑士","守护者","魔枪士","女圣职者","枪剑士"
    ];
    private EditRoster? editRoster;
    private string? editSelected;
    private EditPlan? editPlan;
    private int saveGeneration;
    private bool saveEditWriting;

    private bool OnSavePage() => browser?.CoreWebView2?.Source is string url &&
        Local(url,true) && new Uri(url).Fragment=="#saves";

    private void ResetSaveEditor()
    {
        editRoster=null;
        editSelected=null;
        editPlan=null;
        ++saveGeneration;
    }

    private static string RoleLabel(RoleView role)
    {
        // Do not allow line breaks or bidi controls inside the native confirmation.
        var name=string.Concat(role.Name.Where(c=>!char.IsControl(c) &&
            CharUnicodeInfo.GetUnicodeCategory(c)!=UnicodeCategory.Format).Take(64));
        string job=(uint)role.Job<(uint)SaveEditorJobs.Length ? SaveEditorJobs[role.Job] : $"职业 {role.Job}";
        return $"{name}  ·  Lv.{role.Level} {job}  ·  #{role.Id}";
    }

    private static string SaveDay() => OfflineSaveRole.ServiceDay(DateTimeOffset.UtcNow);
    private static bool SameRole(RoleView a,RoleView b) =>
        a.Id==b.Id && a.Name==b.Name && a.Job==b.Job && a.Level==b.Level;
    private static bool SameView(RoleView a,RoleView b) =>
        SameRole(a,b) && a.Fields.SequenceEqual(b.Fields);
    // Listing does not project wallet, experience or skills for unselected characters.
    private static RoleView EditRoleName(JsonObject row) =>
        new(row["Id"]!.GetValue<int>(),row["Name"]!.GetValue<string>(),row["Job"]!.GetValue<int>(),
            row["Level"]!.GetValue<int>(),[]);
    private static SaveEditProblem StaleSave() => new("角色、日期或存档已变化，请重新读取角色。");
    private static SaveEditProblem InvalidEdit() => new("修改请求无效，请重新读取角色。");
    private static void RequireFresh(EditPlan plan)
    {
        if (SaveDay()!=plan.Day || Environment.TickCount64-plan.Started>=120000)
            throw new SaveEditProblem("预览已过期，请重新读取角色后再确认。");
    }

    private static void CheckEditShape(JsonElement obj, params string[] names)
    {
        var left=new HashSet<string>(names,StringComparer.Ordinal);
        foreach(var item in obj.EnumerateObject())
            if(!left.Remove(item.Name))throw InvalidEdit();
        if(left.Count!=0)throw InvalidEdit();
    }

    private static string EditString(JsonElement request,string name)
    {
        if(request.TryGetProperty(name,out var p) && p.ValueKind==JsonValueKind.String &&
            p.GetString() is {Length:>0 and <=64} value)return value;
        throw InvalidEdit();
    }

    private static Dictionary<string,long> EditValues(RoleView before,JsonElement values)
    {
        if(values.ValueKind!=JsonValueKind.Object)throw InvalidEdit();
        var result=new Dictionary<string,long>(StringComparer.Ordinal);
        foreach(var entry in values.EnumerateObject())
        {
            var field=before.Fields.SingleOrDefault(f=>f.Key==entry.Name);
            if(field==null || !field.Editable || entry.Value.ValueKind!=JsonValueKind.Number ||
               !entry.Value.TryGetInt64(out long value) || !result.TryAdd(entry.Name,value))
                throw InvalidEdit();
            if(value<field.Min || value>field.Max)
                throw new SaveEditProblem($"{field.Label}只能填写 {field.Min} 至 {field.Max} 之间的整数。");
        }
        if(result.Count==0)throw new SaveEditProblem("请先修改至少一项数值。");
        return result;
    }

    private static EditDelta[] SaveDiff(RoleView before, RoleView after)
    {
        if(before.Id!=after.Id || before.Job!=after.Job || before.Name!=after.Name ||
           before.Level!=after.Level || before.Fields.Length!=after.Fields.Length)throw StaleSave();
        var diffs=new List<EditDelta>();
        foreach(var old in before.Fields)
        {
            var value=after.Fields.SingleOrDefault(x=>x.Key==old.Key) ?? throw StaleSave();
            if(value.Value!=old.Value)diffs.Add(new(old.Label,old.Value,value.Value));
        }
        if(diffs.Count==0)throw new SaveEditProblem("没有需要变更的数值。");
        return diffs.ToArray();
    }

    private static bool ChangesFatigue(EditPlan plan) =>
        plan.Before.Fields.Single(f=>f.Key=="fatigue").Value!=plan.After.Fields.Single(f=>f.Key=="fatigue").Value;
    private const string FatigueUndoNotice="本次包含疲劳，整笔操作只能在下次北京时间早 6 点刷新前还原。";

    private bool ConfirmSaveChange(EditPlan plan)
    {
        bool undo=plan.Backup!=null;
        string caption=undo ? "确认还原角色" : "确认修改角色";
        var text=string.Join(Environment.NewLine,plan.Diffs.Select(d=>$"{d.Label}    {d.Before:N0}  →  {d.After:N0}"));
        var question=undo ? "确定还原以上数值吗？" : "确定写入以上数值吗？";
        return MessageBox.Show(this,$"{RoleLabel(plan.Before)}\n\n{text}\n\n"+
            "将先保留这名角色修改前的记录。游戏继续存档后，旧记录不能覆盖新进度。"+
            (ChangesFatigue(plan) ? "\n"+FatigueUndoNotice : "")+"\n\n"+question,
            caption, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2)==DialogResult.Yes;
    }

    private void ReplySaveEdit(int id,string action,object? data,string? error)
    {
        var body=data==null ? new JsonObject() : JsonSerializer.SerializeToNode(data,SaveReplyOptions)!.AsObject();
        body["type"]="saveEdit";
        body["id"]=id;
        body["action"]=action;
        body["ok"]=error==null;
        body["error"]=error;
        Send(body.ToJsonString());
    }

    private async Task<object> PrepareSaveEdit(string action,JsonElement request,int generation)
    {
        var db=game.CreateSaveEditor(()=>{});
        if(action=="list")
        {
            CheckEditShape(request,"id","action");
            var (version,characters)=await Task.Run(()=>db.Read<RoleView>(EditRoleName));
            var roles=characters.OrderBy(c=>c.Id).ToDictionary(_=>Guid.NewGuid().ToString("N"),c=>c);
            var ticket=Guid.NewGuid().ToString("N");
            if(generation==saveGeneration)editRoster=new(ticket,version,roles);
            return new {revision=ticket,roles=roles.Select(r=>new {key=r.Key,label=RoleLabel(r.Value)}).ToArray()};
        }

        if(action=="preview")CheckEditShape(request,"id","action","key","revision","changes");
        else CheckEditShape(request,"id","action","key","revision");
        var roster=editRoster ?? throw StaleSave();
        var key=EditString(request,"key");
        var revision=EditString(request,"revision");
        if(revision!=roster.Ticket || !roster.Roles.TryGetValue(key,out var role))throw StaleSave();
        string label=RoleLabel(role);
        if(action=="read")
        {
            var current=await Task.Run(()=>db.Read<RoleView>(row=>
                row["Id"]!.GetValue<int>()==role.Id ? OfflineSaveRole.Read(row) : EditRoleName(row)));
            if(current.Revision!=roster.Revision ||
               current.Characters.SingleOrDefault(r=>r.Id==role.Id) is not { } actual ||
               !SameRole(actual,role))throw StaleSave();
            if(generation==saveGeneration)
            {
                roster.Roles[key]=actual;
                editSelected=key;
            }
            return new {key,revision,label,fields=actual.Fields};
        }

        if(editSelected!=key)throw StaleSave();
        var day=SaveDay();
        RoleView after;
        string? backup=null;
        var changes=new Dictionary<string,long>(StringComparer.Ordinal);
        if(action=="restorePreview")
        {
            var restore=await Task.Run(()=>db.ReadRestore<RoleView>(roster.Revision,role.Id,OfflineSaveRole.Read));
            after=restore.Before;
            backup=restore.Backup;
            if(string.IsNullOrEmpty(backup))throw StaleSave();
        }
        else
        {
            changes=EditValues(role,request.GetProperty("changes"));
            var proposal=await Task.Run(()=>db.Read(row=>
            {
                if(row["Id"]!.GetValue<int>()!=role.Id)return EditRoleName(row);
                var before=OfflineSaveRole.Read(row);
                if(!SameView(before,role))throw StaleSave();
                return OfflineSaveRole.Apply(row.DeepClone().AsObject(),changes);
            }));
            if(proposal.Revision!=roster.Revision)throw StaleSave();
            after=proposal.Characters.Single(r=>r.Id==role.Id);
        }

        if(day!=SaveDay())throw StaleSave();
        var diffs=SaveDiff(role,after);
        var token=Guid.NewGuid().ToString("N");
        if(generation==saveGeneration)editPlan=new(token,key,backup,Environment.TickCount64,day,changes,role,after,diffs);
        return new {key,revision,label,token,diffs};
    }

    private async Task<object> CommitSaveEdit(string action,JsonElement request,int generation,int sequence)
    {
        CheckEditShape(request,"id","action","key","revision","token");
        var plan=editPlan;
        var roster=editRoster;
        // A preview is consumed even when the native prompt is declined or the transaction fails.
        editRoster=null;
        editPlan=null;
        var selected=editSelected;
        editSelected=null;
        if(roster==null || plan==null || selected!=plan.Key || EditString(request,"token")!=plan.Token ||
           EditString(request,"revision")!=roster.Ticket || EditString(request,"key")!=plan.Key ||
           (action=="restore")!=(plan.Backup!=null))throw StaleSave();
        RequireFresh(plan);
        if(!ConfirmSaveChange(plan))throw new SaveEditProblem("已取消，没有写入存档。");
        if(IsDisposed || exitRequested || !OnSavePage() || sequence!=loadSequence || generation!=saveGeneration ||
           !RefreshState() || !state.CanStart || state.Pid!=0)throw StaleSave();

        // 确认后仍可能在后台核对大档、等待磁盘。离开再返回存档页也不能让旧预览落盘。
        // 后台只读页面代数，不跨线程访问 WebView。正常关窗仍按原流程等待已受理写入。
        int visit=savePageVisit;
        var db=game.CreateSaveEditor(()=>
        {
            if(Volatile.Read(ref savePageVisit)!=visit || Volatile.Read(ref loadSequence)!=sequence)
                throw StaleSave();
            RequireFresh(plan);
        });
        await Task.Run(()=>
        {
            if(plan.Backup is { } backup)
            {
                db.Restore(roster.Revision,plan.Before.Id,backup,true);
                return;
            }
            db.Save(roster.Revision,plan.Before.Id,row=>
            {
                if(!SameView(OfflineSaveRole.Read(row),plan.Before))throw StaleSave();
                var applied=OfflineSaveRole.Apply(row,plan.Changes);
                if(!SameView(applied,plan.After) || !SameView(OfflineSaveRole.Read(row),plan.After))throw StaleSave();
            },true);
        });
        var message=plan.Backup!=null ? "已还原角色，并保留还原前的记录。" : "角色已保存。需要撤销时，请在继续游戏前重新选中该角色并还原。";
        return new {message=ChangesFatigue(plan) ? message+FatigueUndoNotice : message};
    }

    private async Task HandleSaveEditAsync(string json,int sequence)
    {
        if(!OnSavePage() || json.Length>8192 || !initialized || exitRequested)return;
        int id=0, generation=saveGeneration;
        string action="";
        bool owned=false;
        object? result=null;
        string? error=null;
        Exception? issue=null;
        try
        {
            using var parsed=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=3});
            var request=parsed.RootElement;
            if(request.ValueKind!=JsonValueKind.Object || !request.TryGetProperty("id",out var n) ||
               n.ValueKind!=JsonValueKind.Number || !n.TryGetInt32(out id) || id<=0)return;
            action=EditString(request,"action");
            if(action is "cancel" or "discard")
            {
                if(!saveEditWriting)
                {
                    if(action=="discard")editPlan=null;
                    else ResetSaveEditor();
                }
                return;
            }
            if(action is not ("list" or "read" or "preview" or "restorePreview" or "apply" or "restore"))throw InvalidEdit();
            if(busy||preparing||saveEditWriting||gmWriting||modPicker!=null)
                throw new SaveEditProblem("启动器正在处理其他操作，请稍候再读取。");
            if(action=="list"){ResetSaveEditor();generation=saveGeneration;}
            if(!RefreshState() || !state.CanStart || state.Pid!=0)throw new OfflineSaveBusyException();
            owned=busy=true;
            saveEditWriting=action is "apply" or "restore";
            ProgressText(saveEditWriting ? "正在确认存档修改" : "正在核对本机角色");
            if(saveEditWriting)
                result=await CommitSaveEdit(action,request,generation,sequence);
            else
            {
                editPlan=null;
                if(action=="read")editSelected=null;
                result=await PrepareSaveEdit(action,request,generation);
            }
        }
        catch(OfflineSaveBusyException ex){issue=ex;error="请退出游戏，等待本机服务和通信程序完全退出，再重新读取角色。";}
        catch(SaveEditProblem ex){issue=ex;error=ex.Message;}
        catch(OfflineSaveTransaction.Error ex){issue=ex;error=ex.Message;}
        catch(OfflineSaveRole.Error ex){issue=ex;error=ex.Message;}
        catch(Exception ex)
        {
            issue=ex;
            // Never send JSON, paths or exception details to the UI or to launcher logs.
            error="无法确认操作结果。请重新读取本机角色，核对存档和占用状态后再操作。";
        }
        finally
        {
            if(owned)
            {
                saveEditWriting=busy=false;
                working="";
                if(!IsDisposed && !exitRequested)
                {
                    RefreshState();
                    if(error==null && action is not ("apply" or "restore") && !state.CanStart)
                        error="运行状态已变化，请等待本机服务完全退出。";
                }
            }
            if(error!=null && id>0)error=RecordSaveIssue(action,issue,error);
            // 等待关窗时仍交回已受理请求的结果。确认写入前的退出、角色和页面检查保持不变。
            if(!IsDisposed && id>0 && action is not ("cancel" or "discard") && generation==saveGeneration &&
               sequence==loadSequence && OnSavePage())
            {
                if(error!=null && (owned||!busy))ResetSaveEditor();
                ReplySaveEdit(id,action,error==null ? result : null,error);
            }
            if(owned && !IsDisposed && !exitRequested)
            {
                // Share the backup page's read with any in-flight refresh after a committed write.
                if(error==null && result!=null && (action is "apply" or "restore"))
                    _=SendBackups(changed:true);
                PushState(true);
            }
        }
    }
}
