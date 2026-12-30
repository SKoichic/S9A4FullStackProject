using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

internal sealed partial class GameRuntime
{
    // 管理页只使用本机独立服务。读请求可按需开服，写请求不能越过服务重启。
    internal async Task<int> PrepareGmAsync(Func<bool> closing)
    {
        var current=Read();
        if(current.CanStart)
        {
            if(Mods.LaunchBlocked)throw new InvalidOperationException("请先在 MOD 管理中恢复上次操作。");
            // 从上一版升级后第一次打开的可能是 GM。目录和服务均须对应同一份合包。
            if(ModManager.FeatureEnabled) await Task.Run(Mods.RefreshInstalledScriptsForGm);
            if (closing()) throw new InvalidOperationException("窗口正在关闭，本次管理请求未发送。");
            Log("GM 管理正在准备本机服务。");
            try { return await StartAsync(); }
            catch(TimeoutException ex)
            {
                // 只区分本次读取前的准备超时，不改变已提交指令的超时回执。
                throw new InvalidOperationException("本机服务准备超时，本次 GM 读取请求未发送。"+ex.Message,ex);
            }
        }
        if(current.Phase=="ready"&&current.Pid>0)return current.Pid;
        throw new InvalidOperationException(current.Phase=="legacy"?"请先退出旧服务端。":"本机服务还在切换，请稍后点击刷新。");
    }

    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out uint id);

    // 每个请求独占一次连接，超时不重发。只使用启动器构造的参数。
    internal async Task<JsonElement> GmCallAsync(int pid,string operation,object payload)
    {
        if(operation is not ("solo-runtime" or "status" or "characters" or "gold-status" or "cera-status" or "fatigue-status"
            or "inbox" or "quests" or "events-status" or "mail" or "gold" or "cera" or "level" or "fatigue"
            or "quest-complete" or "quest-uncomplete" or "events-update" or "quest-preview" or "quest-level" or "quest-dungeons"
            or "gm-panel" or "gm-panel-edit" or "gm-counts" or "gm-count-set" or "gm-gear" or "gm-gear-set" or "gm-history" or "gm-undo"
            or "item-options" or "receipt" or "full-receipt" or "full-prepare" or "full-mail" or "test-clear-room-now"))
            throw new InvalidOperationException("当前版本不支持此项操作。");
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(new {operation,payload});
        if(bytes.Length>65536)throw new InvalidDataException("本次内容太长，请分次操作。");
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var ct=deadline.Token;
        using var channel=new NamedPipeClientStream(".",LocalChannelName(),PipeDirection.InOut,PipeOptions.Asynchronous);
        try { await channel.ConnectAsync(3500,ct); }
        catch(Exception ex) when(ex is IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException)
        {
            throw new InvalidDataException("未能连接本机服务，本次请求未提交。请刷新后重试。",ex);
        }
        var (phase,current)=ServiceStatus();
        if(phase!="ready"||current!=pid||pid<=0||!GetNamedPipeServerProcessId(channel.SafePipeHandle,out var owner)||owner!=pid)
        {
            if(operation is "events-status" or "events-update")
                throw new InvalidDataException("本机服务已变化，请刷新活动后重试。");
            throw new InvalidDataException("本机服务已变化，本次请求未提交。请刷新角色后重试。");
        }
        byte[] size=new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size,bytes.Length);
        await channel.WriteAsync(size,ct);
        await channel.WriteAsync(bytes,ct);
        await channel.FlushAsync(ct);
        await channel.ReadExactlyAsync(size,ct);
        int length=BinaryPrimitives.ReadInt32LittleEndian(size);
        if(length is <1 or >8388608)throw new IOException("本机服务返回的数据长度异常。");
        var body=new byte[length];
        await channel.ReadExactlyAsync(body,ct);
        using var reply=JsonDocument.Parse(body);
        var root=reply.RootElement;
        if(!root.GetProperty("success").GetBoolean())
            throw new InvalidDataException(root.GetProperty("error").GetString()??"本机服务未执行本次操作。");
        return root.GetProperty("data").Clone();
    }
}

internal sealed partial class LauncherWindow
{
    private sealed record GmRole(int characterId,string name,int level,int job,bool online,string accountId,bool inTown,long Created,
        [property: JsonIgnore] string? RoleToken,[property: JsonIgnore] string? Visit);
    private sealed record GmSnapshot(int Pid,string Tab,GmRole? Role,string Ticket,JsonElement Data,GmRole[]? People=null);
    private readonly List<object> gmHistory=[];
    private GmSnapshot? gmSnapshot;
    private bool gmWriting;
    private bool gmReadWaiting;
    // GM 写入回执会触发页面再次读取。关闭期间先留存回执，只有取消关闭才交回原页。
    private (int Sequence,string Json)? gmExitReply;

    private void ResumeGmReply()
    {
        var pending=gmExitReply;
        gmExitReply=null;
        if(pending is { } reply && reply.Sequence==loadSequence && pageReady && !initialized &&
           browser?.CoreWebView2 is { } web && Local(web.Source) && !Local(web.Source,true))
            PostToPage(reply.Json,false);
    }
    private const int MaxHistory=100;

    private async Task<GmRole[]> GmCharactersAsync(int pid)
    {
        var result=await game.GmCallAsync(pid,"characters",new {includeTarget=true});
        return result.EnumerateArray().Select(r=>new GmRole(
            r.GetProperty("characterId").GetInt32(),r.GetProperty("name").GetString()??"",
            r.GetProperty("level").GetInt32(),r.GetProperty("job").GetInt32(),r.GetProperty("online").GetBoolean(),r.GetProperty("accountId").ToString(),
            r.TryGetProperty("inTown",out var town)&&town.GetBoolean(),
            r.TryGetProperty("created",out var created)?created.GetInt64():0,
            r.TryGetProperty("roleToken",out var token)?token.GetString():null,
            r.TryGetProperty("visit",out var visit)?visit.GetString():null)).ToArray();
    }

    // 凭据来自启动器内存，不经网页往返。写角色前还要核对预览时的在线状态和选角。
    private async Task<JsonElement> GmTargetAsync(int pid,GmRole role,string operation,object payload)
    {
        if(role.RoleToken==null)return await game.GmCallAsync(pid,operation,payload);
        var fields=JsonSerializer.SerializeToNode(payload)!.AsObject();
        fields["expectedRole"]=role.RoleToken;
        if(operation is not ("inbox" or "full-prepare" or "full-receipt" or "receipt"))
            fields["expectedVisit"]=role.Visit??throw new InvalidDataException("本次选角信息不完整，请刷新。");
        var reply=await game.GmCallAsync(pid,operation,fields);
        if(reply.ValueKind!=JsonValueKind.Object||reply.GetProperty("characterId").GetInt32()!=role.characterId||
           reply.GetProperty("roleToken").GetString()!=role.RoleToken)
            throw new IOException("回执与所选角色不符，请先刷新核对。");
        var result=reply.GetProperty("result");
        if(result.ValueKind!=JsonValueKind.Object)
            throw new IOException("角色操作回执格式异常，请刷新核对。");
        if((result.TryGetProperty("characterId",out var id)&&id.GetInt32()!=role.characterId)||
           (result.TryGetProperty("charId",out var debug)&&debug.GetInt32()!=role.characterId)||
           (result.TryGetProperty("accountId",out var account)&&account.ToString()!=role.accountId)||
           (operation=="inbox"&&result.GetProperty("inbox").GetProperty("characterId").GetInt32()!=role.characterId))
            throw new IOException("操作结果与所选角色不符，请先刷新核对。");
        return result;
    }

    private async Task<object> LoadGmAsync(JsonElement request,int sequence)
    {
        gmSnapshot=null;
        string tab=request.GetProperty("tab").GetString()??"";
        if(tab is not ("mail" or "money" or "grow" or "quest" or "event" or "records" or "counter" or "gear" or "undo" or "batch" or "control" or "debug"))
            throw new InvalidDataException("该管理页面不存在。");
        int wanted=request.GetProperty("characterId").GetInt32();
        if(tab=="records")return new {records=gmHistory.ToArray()};
        int pid=await game.PrepareGmAsync(()=>exitRequested||IsDisposed);
        if(tab=="event")return await LoadEventPageAsync(pid,sequence);
        if(tab=="control"&&request.GetProperty("panel").GetString()=="rates")
        {
            // 全服规则不依赖角色列表，也不能继承某个角色的确认票。
            var rates=await game.GmCallAsync(pid,"gm-panel",new{characterId=0,panel="rates"});
            if(rates.GetProperty("panel").GetString()!="rates"||string.IsNullOrEmpty(rates.GetProperty("token").GetString()))
                throw new InvalidDataException("全服设置回执不完整，请刷新。");
            string globalTicket=Guid.NewGuid().ToString("N");
            if(sequence==loadSequence&&!exitRequested)gmSnapshot=new(pid,tab,null,globalTicket,rates);
            return new {ticket=globalTicket,people=Array.Empty<GmRole>(),selected=0,data=rates,backend="本机全服设置"};
        }
        var stateInfo=await game.GmCallAsync(pid,"status",new {});
        // 新页面不能把直发请求交给仍会寄信的服务。
        if((tab is "mail" or "batch" || tab=="control" && request.GetProperty("panel").GetString() is ("send" or "closet" or "jade")) &&
           (!stateInfo.TryGetProperty("directGifts",out var direct) || direct.ValueKind!=JsonValueKind.True))
            throw new InvalidOperationException("本机服务尚未支持直接入包，请更新并重启本机服务。");
        var people=await GmCharactersAsync(pid);
        // 已选角色消失时保持未选，禁止把另一人的数据自动填入原来的操作。
        var role=wanted!=0 ? people.FirstOrDefault(p=>p.characterId==wanted)
            : people.Length==1 ? people[0] : people.Count(p=>p.online)==1 ? people.First(p=>p.online) : null;
        var args=new {characterId=role?.characterId??0};
        JsonElement data=JsonSerializer.SerializeToElement(new {});
        if(role!=null)
        {
            switch(tab)
            {
                case "money":
                    var gold=await GmTargetAsync(pid,role,"gold-status",args);
                    var points=await GmTargetAsync(pid,role,"cera-status",args);
                    data=JsonSerializer.SerializeToElement(new {gold=gold.GetProperty("gold"),cera=points.GetProperty("cera")});
                    break;
                case "grow":
                    data=await GmTargetAsync(pid,role,"fatigue-status",args);
                    break;
                case "quest":
                    var tasks=JsonNode.Parse((await GmTargetAsync(pid,role,"quests",args)).GetRawText())!.AsObject();
                    bool awaken=request.TryGetProperty("awaken",out var stage)&&stage.ValueKind==JsonValueKind.True;
                    int faction=request.TryGetProperty("faction",out _)?GmNumber(request,"faction",0,3874):0;
                    tasks["plan"]=JsonNode.Parse((await GmTargetAsync(pid,role,"quest-preview",new{args.characterId,awaken,faction})).GetRawText());
                    tasks["awaken"]=awaken;tasks["faction"]=faction;
                    data=JsonSerializer.SerializeToElement(tasks);
                    break;
                case "control":
                    data=await GmTargetAsync(pid,role,"gm-panel",new{args.characterId,panel=request.GetProperty("panel").GetString()});
                    break;
                case "counter":case "gear":case "undo":case "batch":
                    data=await GmTargetAsync(pid,role,tab switch{"counter"=>"gm-counts","gear"=>"gm-gear","undo"=>"gm-history",_=>"full-receipt"},args);
                    break;
            }
        }
        object? names=null;
        if(tab=="control"&&role!=null&&data.GetProperty("panel").GetString() is "bag" or "cargo" or "closet" or "jade" or "affix" or "damage" or "post" or "role")
            names=await Task.Run(()=>game.Mods.PanelNames(data.GetProperty("data"),data.GetProperty("panel").GetString()=="damage"));
        string? ticket=role==null?null:Guid.NewGuid().ToString("N");
        if(sequence==loadSequence&&!exitRequested&&ticket!=null)gmSnapshot=new(pid,tab,role,ticket,data,tab=="batch"?people:null);
        return new {ticket,people,selected=args.characterId,data,names,backend=stateInfo.GetProperty("backend").ToString()};
    }

    private static int GmNumber(JsonElement source,string key,int min=1,int max=int.MaxValue)
    {
        if(!source.TryGetProperty(key,out var field)||!field.TryGetInt32(out int number)||number<min||number>max)
            throw new InvalidDataException($"请填写 {min} 至 {max} 之间的整数。");
        return number;
    }

    // 活动只依赖全服配置。角色列表为空或不可读时，也能使用同一套活动接口。
    private async Task<object> LoadEventPageAsync(int pid,int sequence)
    {
        // 先读当前客户端的修复标记，再取最新配置，避免计算资源摘要期间配置变旧。
        // 空数组也可能表示无法核实。标记不写回服务端，不使用下次启动才应用的选择。
        var applied=await Task.Run(game.Mods.AppliedEventRepairs);
        var saved=await game.GmCallAsync(pid,"events-status",new {});
        var view=JsonNode.Parse(saved.GetRawText())!.AsObject();
        view["events"]=JsonSerializer.SerializeToNode(saved.GetProperty("events").EnumerateArray().Where(x=>x.GetProperty("id").GetInt32()!=295));
        view["builtInEvents"]=JsonSerializer.SerializeToNode(ActivitySettings.Value.BuiltIn);
        view["applied"]=JsonSerializer.SerializeToNode(applied.Applied);
        view["repairPending"]=applied.Pending;
        view["revisionText"]=saved.GetProperty("revision").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
        string ticket=Guid.NewGuid().ToString("N");
        if(sequence==loadSequence&&!exitRequested)gmSnapshot=new(pid,"event",null,ticket,saved);
        return new {ticket,people=Array.Empty<GmRole>(),selected=0,data=view,backend="本机全服活动"};
    }

    private sealed record EventEntry(int id,string name,bool enabled,DateTimeOffset? startUtc,DateTimeOffset? endUtc);
    private sealed record EventPatch(long revision,bool masterEnabled,EventEntry[] changes);

    private static EventEntry ReadEventEntry(JsonElement item) => new(
        item.GetProperty("id").GetInt32(),item.GetProperty("name").GetString()!,
        item.GetProperty("enabled").GetBoolean(),EventDate(item,"startUtc"),EventDate(item,"endUtc"));

    private static DateTimeOffset? EventDate(JsonElement item,string key)
    {
        var input=item.GetProperty(key);
        return input.ValueKind==JsonValueKind.Null?null:input.GetDateTimeOffset();
    }

    private static EventPatch EventUpdate(JsonElement fields,JsonElement current)
    {
        long revision=current.GetProperty("revision").GetInt64();
        bool master=fields.GetProperty("masterEnabled").GetBoolean();
        var entries=current.GetProperty("events").EnumerateArray().Select(ReadEventEntry).ToArray();
        int selected=0;
        bool enabled=false;
        if(fields.TryGetProperty("event",out var change))
        {
            selected=GmNumber(change,"id",1,65535);
            if(selected==312)throw new InvalidDataException("流浪之旅的普通任务由 #389 统一控制。");
            if(selected==4179)throw new InvalidDataException("精灵宝戒手工坊由 #4181 统一控制。");
            if(selected==295)throw new InvalidDataException("旧计数窗口已停用。");
            if(selected is 414 or 462 or 482 or 2449)
                throw new InvalidDataException("常驻团本入口不受活动开关控制。");
            if((selected is 368 or 851)&&entries.Any(e=>e.id==2107))
                throw new InvalidDataException("选角和提升任务共用 #2107。请在成长加速作战中调整。");
            if(!entries.Any(e=>e.id==selected))throw new InvalidDataException("活动不存在，请刷新后重试。");
            enabled=change.GetProperty("enabled").GetBoolean();
        }
        // 只写选中的开关，保留原始配置和其余各项。
        var changes=new List<EventEntry>();
        foreach(var before in entries)
        {
            var after=before.id==selected ? before with {enabled=enabled} : before;
            if(after!=before)changes.Add(after);
        }
        if(changes.Count==0&&master==current.GetProperty("masterEnabled").GetBoolean())
            throw new InvalidDataException("活动设置没有变化。");
        return new(revision,master,changes.ToArray());
    }

    private static string EventReceipt(EventPatch patch,JsonElement result)
    {
        long revision=result.GetProperty("revision").GetInt64();
        var entries=result.GetProperty("events").EnumerateArray();
        if(revision!=checked(patch.revision+1)||result.GetProperty("masterEnabled").GetBoolean()!=patch.masterEnabled||
           patch.changes.Any(c=>!entries.Any(item=>item.GetProperty("id").GetInt32()==c.id&&
               ReadEventEntry(item)==(c with {name=c.name.Trim()}))))
            throw new IOException("活动保存回执与确认内容不一致。");
        return revision.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private Task<object> SearchGmAsync(JsonElement request)
    {
        if(gmSnapshot is not {Tab:"mail" or "batch" or "control"} session||request.GetProperty("ticket").GetString()!=session.Ticket)
            throw new InvalidOperationException("请先刷新物品发放页面。");
        var query=request.GetProperty("query").GetString()??"";
        var category=request.GetProperty("category").GetString()??"";
        var offset=GmNumber(request,"offset",0);
        return Task.Run(()=>game.Mods.FindGmItems(query,category,offset));
    }

    private async Task<object> InspectGmAsync(JsonElement request)
    {
        var s=gmSnapshot;
        if(s==null||s.Tab is not ("mail" or "batch")||s.Role==null||request.GetProperty("ticket").GetString()!=s.Ticket)
            throw new InvalidOperationException("请刷新入包页面。");
        string? op=request.GetProperty("op").GetString();
        if(s.Tab=="mail"&&op=="inbox")
            return (await GmTargetAsync(s.Pid,s.Role,"inbox",new{s.Role.characterId})).GetProperty("inbox");
        if(op=="item-options")
            return await game.GmCallAsync(s.Pid,"item-options",new{itemId=GmNumber(request,"itemId"),singleMail=s.Tab=="mail"});
        if(s.Tab!="batch"||op!="receipt")throw new InvalidOperationException("请在批量入包中查询回执。");
        var batch=request.GetProperty("batch").GetString();
        if(!s.Data.GetProperty("batches").EnumerateArray().Any(b=>b.GetProperty("batch").GetString()==batch))
            throw new InvalidDataException("没有找到发放批次。");
        return await GmTargetAsync(s.Pid,s.Role,"receipt",new{s.Role.characterId,batch,target=GmNumber(request,"target")});
    }

    private async Task<object> ApplyGmAsync(JsonElement request)
    {
        long startedAt=Environment.TickCount64;
        var snapshot=gmSnapshot;
        gmSnapshot=null; // 确认仅可使用一次，失败也必须重新读取。
        if(snapshot==null||request.GetProperty("ticket").GetString()!=snapshot.Ticket)
            throw new InvalidOperationException("页面数据已更新，请刷新后重新确认。");
        var op=request.GetProperty("op").GetString()??"";
        var args=request.GetProperty("args");
        int pid=snapshot.Pid;
        int characterId=request.GetProperty("characterId").GetInt32();
        string who,description;
        Func<IDisposable>? holdItem=null;
        object payload;
        if(op=="events-update"&&snapshot.Tab=="event")
        {
            who="全部角色";
            var patch=EventUpdate(args,snapshot.Data);
            payload=patch;
            var edits=new List<string>();
            if(patch.masterEnabled!=snapshot.Data.GetProperty("masterEnabled").GetBoolean())
                edits.Add(patch.masterEnabled?"开启总开关":"关闭总开关");
            foreach(var entry in patch.changes)
                edits.Add($"#{entry.id} {(entry.enabled?"开":"关")}");
            description="活动 · "+string.Join("，",edits);
        }
        else if(op=="gm-panel-edit"&&snapshot.Tab=="control"&&snapshot.Role==null&&
                snapshot.Data.GetProperty("panel").GetString()=="rates")
        {
            if(characterId!=0||args.GetProperty("action").GetString()!="set")
                throw new InvalidDataException("请刷新全服设置后重新确认。");
            who="全部角色";
            description="控制台 · 掉落与疲劳";
            payload=new{characterId=0,panel="rates",token=snapshot.Data.GetProperty("token").GetString(),edit=args};
        }
        else
        {
            if(snapshot.Role==null||characterId!=snapshot.Role.characterId)
                throw new InvalidOperationException("角色已变化，请重新选择。");
            var people=await GmCharactersAsync(pid);
            var role=people.FirstOrDefault(c=>c.characterId==characterId);
            if(role==null||role.name!=snapshot.Role.name||role.job!=snapshot.Role.job||role.accountId!=snapshot.Role.accountId||
               role.Created!=snapshot.Role.Created||role.RoleToken!=snapshot.Role.RoleToken)
                throw new InvalidOperationException("角色已变化，请刷新后重新确认。");
            if(op!="full-prepare" &&
                (role.online!=snapshot.Role.online||role.Visit!=snapshot.Role.Visit))
                throw new InvalidOperationException("角色已重新登录、切换或离线，请刷新后重新确认。");
            if(role.online && !role.inTown && op is not ("full-prepare" or "full-mail" or "test-clear-room-now"))
                throw new InvalidOperationException("请结束副本或攻坚，回到城镇后刷新。");
            who=$"{role.name} · #{characterId}";
            switch(op)
            {
                case "gm-panel-edit" when snapshot.Tab=="control":
                {
                    string panel=snapshot.Data.GetProperty("panel").GetString()!;
                    string action=args.GetProperty("action").GetString()!;
                    if(string.IsNullOrWhiteSpace(action)||action.Length>32||action.Any(c=>!char.IsAsciiLetter(c)))
                        throw new InvalidDataException("无效的操作类型。");
                    if(panel is "send" or "closet")
                    {
                        var items=args.GetProperty("items");
                        foreach(var item in items.EnumerateArray())
                            if(ModManager.IsJewelAttribute(item.GetProperty("itemId").GetInt32()))
                                throw new InvalidDataException("临时属性无法发放。");
                        holdItem=()=>game.Mods.HoldPanelItems(items);
                    }
                    payload=new{characterId,panel,token=snapshot.Data.GetProperty("token").GetString(),edit=args,requestId=snapshot.Ticket};
                    description="控制台 · "+GmPanelTitle(panel)+" / "+(action=="deliver"?"直接入包":action);
                    break;
                }
                case "quest-dungeons" when snapshot.Tab=="quest":
                {
                    if(role.level!=snapshot.Role.level || !snapshot.Data.TryGetProperty("dungeons",out var gates))
                        throw new InvalidOperationException("副本前置清单已变化，请刷新。");
                    var token=gates.GetProperty("token").GetString();
                    if(string.IsNullOrEmpty(token)||token!=args.GetProperty("token").GetString())
                        throw new InvalidOperationException("副本前置范围已变化，请刷新。");
                    int count=gates.GetProperty("ids").GetArrayLength();
                    if(count==0)throw new InvalidOperationException("副本前置已齐全。");
                    payload=new{characterId,token};
                    description=$"解锁全部副本前置 · {count} 项";
                    break;
                }
                case "quest-level" when snapshot.Tab=="quest":
                {
                    if(role.level!=snapshot.Role.level)throw new InvalidOperationException("角色等级变化，需重新预览。");
                    var plan=snapshot.Data.GetProperty("plan");
                    var token=plan.GetProperty("token").GetString();
                    if(token!=args.GetProperty("token").GetString())throw new InvalidOperationException("范围已变化。");
                    payload=new{characterId,token,awaken=snapshot.Data.GetProperty("awaken").GetBoolean(),faction=snapshot.Data.GetProperty("faction").GetInt32()};
                    description=$"完成当前等级任务 · {plan.GetProperty("ids").GetArrayLength()} 项";
                    break;
                }
                case "gm-count-set" when snapshot.Tab=="counter":
                {
                    string key=args.GetProperty("key").GetString()??"";
                    var counter=snapshot.Data.GetProperty("counts").EnumerateArray().Single(e=>e.GetProperty("key").GetString()==key);
                    int before=counter.GetProperty("value").GetInt32(),value=GmNumber(args,"value",0,counter.GetProperty("limit").GetInt32());
                    payload=new{characterId,key,before,value,day=snapshot.Data.GetProperty("day").GetString()};
                    description=$"{counter.GetProperty("label")} · {before} → {value}";
                    break;
                }
                case "gm-gear-set" when snapshot.Tab=="gear":
                {
                    int slot=GmNumber(args,"slot",0);
                    var item=snapshot.Data.GetProperty("items").EnumerateArray().Single(e=>e.GetProperty("slot").GetInt32()==slot);
                    bool remodel=item.TryGetProperty("remodel",out var flag)&&flag.GetBoolean();
                    int level=GmNumber(args,"level",0,item.TryGetProperty("maxLevel",out var cap)?cap.GetInt32():31);
                    int attribute=GmNumber(args,"attribute",0,remodel?0:4);
                    payload=new{characterId,slot,level,attribute,token=item.GetProperty("token").GetString()};
                    description=$"调整单件装备 #{item.GetProperty("item")} · 位置 {slot} · +{level}";
                    break;
                }
                case "gm-undo" when snapshot.Tab=="undo":
                {
                    string id=args.GetProperty("snapshot").GetString()??"";
                    var change=snapshot.Data.GetProperty("items").EnumerateArray().Single(e=>e.GetProperty("id").GetString()==id);
                    payload=new{characterId,snapshot=id};
                    description="撤销 · "+change.GetProperty("label");
                    break;
                }
                case "test-clear-room-now" when snapshot.Tab=="debug":
                    if(!role.online||!args.GetProperty("developer").GetBoolean())throw new InvalidOperationException("需要在线角色并明确确认开发调试。");
                    payload=new{charId=characterId,developer=true};description="开发调试 · 清理当前房间";break;
                case "full-prepare" when snapshot.Tab=="batch":
                {
                    int itemId=GmNumber(args,"itemId"),count=GmNumber(args,"count"),gold=GmNumber(args,"gold",0),
                        level=GmNumber(args,"level",0,31),attribute=GmNumber(args,"attribute",0,4);
                    if(ModManager.IsJewelAttribute(itemId))throw new InvalidOperationException("临时属性无法发放。");
                    int[] targets=args.GetProperty("targets").EnumerateArray().Select(x=>x.GetInt32()).Distinct().ToArray();
                    if(targets.Length is <1 or >128||targets.Any(t=>t<=0))throw new InvalidDataException("请核对目标角色。");
                    string text=args.GetProperty("text").GetString()?.Trim()??"";
                    if(args.TryGetProperty("selection",out var item)&&item.ValueKind==JsonValueKind.Object)
                        holdItem=()=>game.Mods.HoldSelectedItem(item.GetProperty("hash").GetString()!,itemId,item.GetProperty("name").GetString()!,item.GetProperty("path").GetString()!);
                    else holdItem=()=>game.Mods.HoldGmNumber(itemId);
                    var expectedTargets=new Dictionary<int,string>();
                    foreach(var id in targets)
                    {
                        var preview=snapshot.People?.FirstOrDefault(c=>c.characterId==id);
                        var current=people.FirstOrDefault(c=>c.characterId==id);
                        if(preview==null||current==null||preview.accountId!=role.accountId||current.accountId!=preview.accountId||
                           current.name!=preview.name||current.job!=preview.job||current.Created!=preview.Created||current.RoleToken!=preview.RoleToken)
                            throw new InvalidDataException("目标角色已变化，请刷新后重新确认清单。");
                        if(preview.RoleToken!=null)expectedTargets.Add(id,preview.RoleToken);
                    }
                    payload=new{characterId,batch=snapshot.Ticket,itemId,count,gold,text,targets,level,attribute,expectedTargets};
                    description=$"预备批次 · {targets.Length} 人 · #{itemId} × {count}";
                    break;
                }
                case "full-mail" when snapshot.Tab=="batch":
                {
                    var batch=args.GetProperty("batch").GetString();
                    var plan=snapshot.Data.GetProperty("batches").EnumerateArray().SingleOrDefault(b=>b.GetProperty("batch").GetString()==batch);
                    if(plan.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("批次已变化，请刷新。");
                    int itemId=GmNumber(plan,"itemId");
                    holdItem=()=>game.Mods.HoldGmNumber(itemId);
                    var expectedTargets=new Dictionary<int,object>();
                    foreach(var entry in plan.GetProperty("targets").EnumerateArray())
                    {
                        if(entry.GetProperty("delivered").GetBoolean()||!entry.GetProperty("suitable").GetBoolean())continue;
                        int id=entry.GetProperty("characterId").GetInt32();
                        var preview=snapshot.People?.SingleOrDefault(c=>c.characterId==id);
                        if(preview?.RoleToken==null||preview.Visit==null||preview.accountId!=role.accountId||
                           preview.name!=entry.GetProperty("name").GetString()||preview.Created!=entry.GetProperty("created").GetInt64()||
                           preview.online&&!preview.inTown)continue;
                        expectedTargets.Add(id,new{expectedRole=preview.RoleToken,expectedVisit=preview.Visit});
                    }
                    if(expectedTargets.Count==0)throw new InvalidDataException("没有可发放的目标，请刷新核对。");
                    payload=new{characterId,batch,expectedTargets};
                    description="批量入包 · "+batch;
                    break;
                }
                case "mail" when snapshot.Tab=="mail":
                {
                    int itemId=GmNumber(args,"itemId"),count=GmNumber(args,"count"),gold=GmNumber(args,"gold",0);
                    if(ModManager.IsJewelAttribute(itemId))throw new InvalidOperationException("精灵宝戒临时属性无法发放。");
                    payload=new {characterId,role.accountId,itemId,count,gold,requestId=snapshot.Ticket};
                    string label="物品";
                    if(args.TryGetProperty("selection",out var selectedItem))
                    {
                        var digest=selectedItem.GetProperty("hash").GetString()??"";
                        var path=selectedItem.GetProperty("path").GetString()??"";
                        label=selectedItem.GetProperty("name").GetString()??"";
                        holdItem=()=>game.Mods.HoldSelectedItem(digest,itemId,label,path);
                    }
                    else holdItem=()=>game.Mods.HoldGmNumber(itemId);
                    description=$"直接入包 · {label} #{itemId} × {count}"+(gold>0?$" · 金币 {gold}":"");
                    break;
                }
                case "gold" or "cera" when snapshot.Tab=="money":
                {
                    bool set=args.GetProperty("set").GetBoolean();
                    int amount=GmNumber(args,"amount",set?0:1);
                    int before=snapshot.Data.GetProperty(op).GetInt32();
                    long after=set?amount:(long)before+amount;
                    if(after>int.MaxValue||after==before)throw new InvalidDataException("余额不变或超过允许的上限。");
                    // 余额核对移动到服务端写锁内，避免二次查询和写入之间被交易改变。
                    payload=new {characterId,set,amount,expectedBalance=before};
                    description=$"{(op=="gold"?"金币":"账号点券")} · {before:N0} → {after:N0}";
                    break;
                }
                case "level" when snapshot.Tab=="grow":
                {
                    int level=GmNumber(args,"level",1,100);
                    if(role.level!=snapshot.Role.level||role.level==level)
                        throw new InvalidOperationException("当前等级已变化或与目标相同，请刷新等级。");
                    payload=new {characterId,level,expectedLevel=role.level,expectedExp=snapshot.Data.GetProperty("exp").GetUInt64()};
                    description=$"修改等级 · {role.level} → {level}";
                    break;
                }
                case "fatigue" when snapshot.Tab=="grow":
                {
                    bool full=args.GetProperty("full").GetBoolean();
                    int amount=full?0:GmNumber(args,"amount");
                    payload=new {characterId,full,amount,expectedRemaining=snapshot.Data.GetProperty("remaining").GetInt32(),
                        expectedMaximum=snapshot.Data.GetProperty("maximum").GetInt32()};
                    description=full?"恢复全部疲劳":$"恢复疲劳 · {amount} 点";
                    break;
                }
                case "quest-complete" when snapshot.Tab=="quest":
                {
                    var ids=args.GetProperty("questIds");
                    if(ids.GetArrayLength() is <1 or >100)throw new InvalidDataException("每次只能标记 1 至 100 项任务。");
                    int[] questIds=ids.EnumerateArray().Select(i=>i.GetInt32()).Distinct().ToArray();
                    if(questIds.Any(i=>i is <1 or >65535))throw new InvalidDataException("任务编号应在 1 至 65535 之间。");
                    payload=new {characterId,questIds,manualToken=snapshot.Data.GetProperty("manualToken").GetString()??""};
                    description="标记完成 · "+string.Join("、",questIds);
                    break;
                }
                case "quest-uncomplete" when snapshot.Tab=="quest":
                {
                    int questId=GmNumber(args,"questId",1,65535);
                    payload=new {characterId,questId,manualToken=snapshot.Data.GetProperty("manualToken").GetString()??""};
                    description=$"取消任务完成 · #{questId}";
                    break;
                }
                default:throw new InvalidDataException("当前页面不支持此操作。");
            }
        }
        using var itemLease=holdItem==null?null:await Task.Run(holdItem);
        if(exitRequested)throw new InvalidOperationException("正在退出，本次操作已取消。");
        // 页面写请求 120 秒超时。预留本机管道的完整 18 秒，不在旧页面超时后首次提交。
        if(Environment.TickCount64-startedAt>=102000)
            throw new InvalidDataException("本次确认已超时，请刷新后重新确认。操作未提交。");
        try
        {
            var result=snapshot.Role is {} target
                ? await GmTargetAsync(pid,target,op,payload)
                : await game.GmCallAsync(pid,op,payload);
            bool grant=op=="mail"||op=="gm-panel-edit"&&snapshot.Data.GetProperty("panel").GetString() is ("send" or "closet" or "jade");
            if(grant)
            {
                if(result.GetProperty("requestId").GetString()!=snapshot.Ticket ||
                   result.GetProperty("characterId").GetInt32()!=characterId ||
                   result.GetProperty("accountId").GetString()!=snapshot.Role!.accountId)
                    throw new IOException("入包回执与本次确认不符。");
                if(op=="mail" && (result.GetProperty("gold").GetInt32()!=args.GetProperty("gold").GetInt32() ||
                   result.GetProperty("counts").EnumerateArray().Single().GetInt32()!=args.GetProperty("count").GetInt32() ||
                   result.GetProperty("items").EnumerateArray().Single().GetInt64()!=args.GetProperty("itemId").GetInt32()))
                    throw new IOException("物品或金币回执与本次确认不符。");
            }
            if(op is "full-prepare" or "full-mail")
            {
                string? expectedBatch=op=="full-prepare"?snapshot.Ticket:args.GetProperty("batch").GetString();
                var recipients=op=="full-prepare"
                    ? args.GetProperty("targets").EnumerateArray().Select(t=>t.GetInt32()).Distinct()
                    : snapshot.Data.GetProperty("batches").EnumerateArray().Single(b=>b.GetProperty("batch").GetString()==expectedBatch)
                        .GetProperty("targets").EnumerateArray().Select(t=>t.GetProperty("characterId").GetInt32());
                var reported=result.GetProperty("targets").EnumerateArray().ToArray();
                if(result.GetProperty("batch").GetString()!=expectedBatch||
                   result.GetProperty("total").GetInt32()!=reported.Length||
                   result.GetProperty("delivered").GetInt32()!=reported.Count(t=>t.GetProperty("delivered").GetBoolean())||
                   reported.Any(t=>t.GetProperty("delivered").GetBoolean()!=(t.GetProperty("direct").GetBoolean()||t.GetProperty("mailId").GetString()!="0"))||
                   !recipients.Order().SequenceEqual(reported.Select(t=>t.GetProperty("characterId").GetInt32()).Order()))
                    throw new IOException("回执与发放批次不一致。");
            }
            if(payload is EventPatch patch)
            {
                var eventRevision=EventReceipt(patch,result);
                string receipt=$"活动设置已保存 · 版本 {eventRevision}。";
                RecordGm(who,description,receipt);
                return new {message=receipt,eventRevision};
            }
            // 保存完成后若城镇推送失败，服务端只回 message，不能再按正常回执取 after 等字段。
            if(result.TryGetProperty("refreshInterrupted",out var interrupted)&&interrupted.ValueKind==JsonValueKind.True)
            {
                string notice=result.GetProperty("message").GetString()??"已保存，请重新进入角色核对。";
                RecordGm(who,description,notice);
                return new {message=notice,refreshInterrupted=true};
            }
            string message=op switch {
                "gm-panel-edit" or "quest-level" or "quest-dungeons" or "gm-count-set" or "gm-gear-set" or "gm-undo"=>result.GetProperty("message").GetString()!,
                "test-clear-room-now"=>$"已处理房间 {result.GetProperty("mapId")} 中的 {result.GetProperty("killed")} 个目标。",
                "full-prepare"=>$"已保存 {result.GetProperty("total")} 人的清单。核对后点击批量入包。",
                "full-mail"=>GmBatchMessage(result),
                "mail"=>result.GetProperty("message").GetString()!,
                "gold"=>$"金币余额已更新为 {result.GetProperty("after").GetInt32():N0}。",
                "cera"=>$"点券余额已更新为 {result.GetProperty("afterCera").GetInt32():N0}。",
                "fatigue"=>$"实际恢复 {result.GetProperty("recovered")} 点疲劳。",
                "level"=>$"等级已设为 {result.GetProperty("afterLevel")} 级。",
                "quest-complete"=>$"新完成 {result.GetProperty("completed").GetArrayLength()} 项，已完成 {result.GetProperty("alreadyCompleted").GetArrayLength()} 项。",
                "quest-uncomplete"=>result.GetProperty("deleted").GetInt32()>0?"已取消完成标记。":"此任务没有完成标记。",
                _=>throw new InvalidOperationException("未识别的操作回执。")
            };
            RecordGm(who,description,message);
            return new {message,partial=op=="full-mail"&&result.GetProperty("targets").EnumerateArray().Any(t=>
                    !t.GetProperty("delivered").GetBoolean()||t.GetProperty("refreshInterrupted").GetBoolean()),
                notices=op=="full-mail"?result.GetProperty("targets").EnumerateArray().Where(t=>
                    !t.GetProperty("delivered").GetBoolean()||t.GetProperty("refreshInterrupted").GetBoolean()).ToArray():null,
                batch=op is "full-prepare" or "full-mail"?result.GetProperty("batch").GetString():null};
        }
        catch(InvalidDataException ex){RecordGm(who,description,"服务端提示　"+ex.Message);throw;}
        catch(Exception)
        {
            const string uncertain="结果未确认，请先刷新并核对实际数据，避免重复操作。";
            RecordGm(who,description,uncertain);
            throw new IOException(uncertain);
        }
    }

    private static string GmBatchMessage(JsonElement result)
    {
        var rows=result.GetProperty("targets").EnumerateArray().ToArray();
        int direct=rows.Count(t=>t.GetProperty("direct").GetBoolean());
        int old=rows.Count(t=>t.GetProperty("mailId").GetString()!="0");
        string message=$"本批共 {rows.Length} 人，已直接入包 {direct} 人"+(old==0?"。":$"，历史邮件已送达 {old} 人。");
        var refused=rows.Where(t=>!t.GetProperty("delivered").GetBoolean()).ToArray();
        if(refused.Length>0)
        {
            message+=$"待发 {refused.Length} 人。"+string.Join(" ",refused.Take(3).Select(t=>
                $"{t.GetProperty("name")}（#{t.GetProperty("characterId")}）{t.GetProperty("reason")}"))+" 请核对后在原批次补发。";
        }
        if(rows.Any(t=>t.GetProperty("refreshInterrupted").GetBoolean()))
            message+="城镇刷新中断，请重新进入角色核对，勿重复提交。";
        return message;
    }

    private static string GmPanelTitle(string panel)=>panel switch
    {
        "role"=>"角色进阶","bag"=>"背包与装备","affix"=>"词条自定义","cargo"=>"仓库与金库",
        "jobs"=>"任务批处理","send"=>"装备与物品","jade"=>"未央幻境","closet"=>"装扮搭配",
        "post"=>"邮件管理","guild"=>"公会管理","perks"=>"网吧特权","challenges"=>"攻坚与周常",
        _=>panel
    };

    // 写入和查询的结果由服务端回执决定。附加日志失败不能覆盖原回执或追加一条相反的记录。
    private void GmDiagnostic(string message)
    {
        try { game.Log(message); }
        catch(Exception error) { System.Diagnostics.Debug.WriteLine(error.GetType().Name); }
    }

    private void RecordGm(string who,string description,string result)
    {
        gmHistory.Insert(0,new {time=DateTime.Now.ToString("MM-dd HH:mm:ss"),who,description,result});
        if(gmHistory.Count>MaxHistory)gmHistory.RemoveAt(gmHistory.Count-1);
        GmDiagnostic($"GM　{who}　{description}　{result}");
    }

    private async Task ExecuteGmAsync(string json,int sequence)
    {
        string id="";
        bool ownsBusy=false;
        void Reply(object? data,string? error=null)
        {
            if(!IsDisposed&&sequence==loadSequence&&browser?.CoreWebView2 is { } web&&
                Local(web.Source)&&!Local(web.Source,true))
            {
                string response=JsonSerializer.Serialize(new {type="gm",id,data,error});
                if(exitRequested)gmExitReply=(sequence,response);
                else PostToPage(response,false);
            }
        }
        try
        {
            using var doc=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=8});
            var request=doc.RootElement;
            id=request.GetProperty("id").GetString()??"";
            if(id.Length is <1 or >64)return;
            if(json.Length>16000)throw new InvalidDataException("请求内容太长，请分次操作。");
            string? kind=request.GetProperty("kind").GetString();
            if(kind is not ("load" or "write" or "search" or "inspect"))throw new InvalidDataException("无法识别该操作。");
            if(kind=="load")gmReadWaiting=busy;
            if(busy)
            {
                Reply(null,kind=="load"?"启动器正在处理其他操作，空闲后将重新读取。":"启动器正在处理其他操作，请稍后刷新。");
                return;
            }
            ownsBusy=busy=true;
            gmWriting=kind=="write";
            object result=kind switch {
                "inspect"=>await InspectGmAsync(request),
                "search"=>await SearchGmAsync(request),
                "write"=>await ApplyGmAsync(request),
                _=>await LoadGmAsync(request,sequence)
            };
            // 关闭期间 LoadGmAsync 不签发新票。不能让页面沿用这份没有对应票据的列表。
            if(kind=="load" && exitRequested)
                Reply(null,"上次读取已随关闭请求取消，请刷新数据。");
            else Reply(result);
        }
        catch(Exception ex)
        {
            string error=ex switch {
                TimeoutException or OperationCanceledException=>"本机服务应答超时，请刷新后核对结果。",
                JsonException or KeyNotFoundException or FormatException or OverflowException=>"GM 数据格式不符，请刷新或查看服务日志。",
                _=>ex.Message
            };
            GmDiagnostic("GM 管理　"+error);
            Reply(null,error);
        }
        finally
        {
            if(ownsBusy)
            {
                gmWriting=busy=false;
                if(!IsDisposed&&!exitRequested)
                {
                    // 已经发送 GM 回执。收尾刷新失败由下一次轮询恢复，不再弹出相反的操作结果。
                    try { RefreshState();PushState(true);await FlushModList(); }
                    catch(Exception error) { GmDiagnostic("GM 回执后刷新中断　"+error.Message); }
                }
            }
        }
    }
}
