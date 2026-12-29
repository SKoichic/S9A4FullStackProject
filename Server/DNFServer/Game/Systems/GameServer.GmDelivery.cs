#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace FreshRoot;
public sealed partial class GameServer
{
    private sealed record GmRecipient(int Id,string Account,string Name,long Created);
    private sealed record GmDelivery(string Batch,int Owner,long At,long Item,int Count,int Gold,string Title,
        int Level,int Attribute,GmRecipient[] Recipients,Dictionary<int,ulong> Sent);
    private sealed record GmReceipt(int CharacterId,string Name,long Created,bool Suitable,
        string MailId,bool Direct,string Reason,bool RefreshInterrupted)
    {
        public bool Delivered=>Direct||MailId!="0";
    }

    // Sent 只保留旧邮件编号。直发是否成功取角色内的批次回执，物品用掉也不能补发。
    private GmReceipt ReadGmReceipt(GmDelivery d,GmRecipient target)
    {
        string mail=d.Sent.GetValueOrDefault(target.Id).ToString();
        var row=_store.FindCharacter(target.Id);
        bool same=row!=null && row.AccountId==target.Account && CharStore.GetCreated(row)==target.Created;
        bool direct=mail=="0" && same && CharStore.HasGmGrant(row!,"batch/"+d.Batch.ToLowerInvariant());
        string reason=mail!="0"||direct ? "" :
            !same || row!.Name!=target.Name ? "角色身份已变化" :
            !CharStore.CanReceiveGmAvatar(row,d.Item) ? "装扮职业不符" :
            IsOnline(target.Id)&&!GmTownReady(target.Id) ? "请回城后刷新" : "";
        return new(target.Id,target.Name,target.Created,reason=="",mail,direct,reason,false);
    }

    private object DeliveryView(GmDelivery d,int? filter=null,Dictionary<int,string>? refused=null,HashSet<int>? interrupted=null)
    {
        var rows=d.Recipients.Select(target=>{
            var view=ReadGmReceipt(d,target);
            if(!view.Delivered && refused!=null && refused.TryGetValue(target.Id,out var reason))
                view=view with{Reason=reason};
            return view with{RefreshInterrupted=interrupted?.Contains(target.Id)==true};
        }).ToArray();
        return new{
            batch=d.Batch,at=d.At,itemId=d.Item,count=d.Count,gold=d.Gold,text=d.Title,level=d.Level,
            attribute=d.Attribute,remodel=RemodelCN.CanRemodel(d.Item),
            total=rows.Length,delivered=rows.Count(x=>x.Delivered),unavailable=rows.Count(x=>!x.Delivered && x.Reason!=""),
            targets=rows.Where(x=>filter==null || x.CharacterId==filter).ToArray()};
    }

    private static void CheckGmBatchItem(long item,int count,int level,int attribute)
    {
        CharStore.CheckGmAttachment(item,count);
        if(level is <0 or >31||attribute is <0 or >4||CharStore.EditableGear(item)&&count!=1||
           (level!=0||attribute!=0)&&!CharStore.EditableGear(item)||
           attribute!=0&&RemodelCN.CanRemodel(item))
            throw new InvalidDataException("装备属性无效。改造装备不能增幅，普通物品不能附加打造属性。");
    }

    // 保留原清单和历史回执。准备时只保存清单，执行时先释放拍卖锁，再逐人进角色命令锁。
    internal async Task<object> DeliveryAsync(string op,CharRow owner,JsonElement args)
    {
        long started=Environment.TickCount64;
        var st=await EnsureAuctionStateAsync();
        GmDelivery? plan;
        await _auctionLock.WaitAsync();
        try
        {
            if(args.TryGetProperty("expectedRole",out _))
                CheckGmTarget(_store.FindCharacter(owner.Id)??throw new InvalidDataException("原角色已不存在，请刷新。"),args);
            if(st.GmDeliveries==null)throw new InvalidDataException("批次清单无法读取。");
            if(op=="full-receipt"&&!args.TryGetProperty("batch",out _))
                return new{batches=st.GmDeliveries.Values.Where(d=>d.Owner==owner.Id&&d.Recipients.All(x=>x.Account==owner.AccountId))
                    .OrderByDescending(d=>d.At).ThenByDescending(d=>d.Batch).Select(d=>DeliveryView(d)).ToArray()};
            string batch=args.GetProperty("batch").GetString()??"";
            if(!Guid.TryParseExact(batch,"N",out var batchId)||batchId==Guid.Empty)throw new InvalidDataException("批次编号无效。");
            st.GmDeliveries.TryGetValue(batch,out plan);
            if(op=="full-prepare")
            {
                int item=args.GetProperty("itemId").GetInt32(),count=args.GetProperty("count").GetInt32(),
                    gold=args.GetProperty("gold").GetInt32(),level=args.GetProperty("level").GetInt32(),
                    attr=args.GetProperty("attribute").GetInt32();
                var ids=args.GetProperty("targets").EnumerateArray().Select(x=>x.GetInt32()).Distinct().Order().ToArray();
                string title=(args.GetProperty("text").GetString()??"").Trim();
                if(title=="")title="GM发放";
                if(ids.Length is 0 or >128||title.Length>40||title.Any(char.IsControl)||gold<0)
                    throw new InvalidDataException("请检查目标角色、备注和金币数量。");
                CheckGmBatchItem(item,count,level,attr);
                bool bound=args.TryGetProperty("expectedTargets",out var expected);
                var recipients=ids.Select(id=>{
                    if(_store.FindCharacter(id) is not {} c||c.AccountId!=owner.AccountId)
                        throw new InvalidDataException("目标角色已变动或不属于当前账号。");
                    if(bound && (!expected.TryGetProperty(id.ToString(System.Globalization.CultureInfo.InvariantCulture),out var stamp) ||
                                 stamp.GetString()!=GmRoleToken(c)))
                        throw new InvalidDataException("目标角色身份已变化，请刷新后重新确认清单。");
                    if(!CharStore.CanReceiveGmAvatar(c,item))
                        throw new InvalidDataException($"角色 {c.Name} 无法穿戴此职业的装扮，请调整清单。");
                    return new GmRecipient(id,c.AccountId,c.Name,CharStore.GetCreated(c));
                }).ToArray();
                var draft=new GmDelivery(batch,owner.Id,AuctionNow(),item,count,gold,title,level,attr,recipients,new());
                if(plan!=null)
                {
                    if(CharStore.GmToken(plan with{At=draft.At,Sent=new()})!=CharStore.GmToken(draft))
                        throw new InvalidDataException("批次内容不符，不会重复入包。");
                    return DeliveryView(plan);
                }
                st.GmDeliveries.Add(batch,draft);
                if(!SaveAuctionState(st)){st.GmDeliveries.Remove(batch);throw new IOException("未保存发放清单。");}
                return DeliveryView(draft);
            }
            if(plan==null||plan.Owner!=owner.Id||plan.Recipients.Any(x=>x.Account!=owner.AccountId))
                throw new InvalidDataException("该角色没有这份发放记录。");
            if(op=="receipt")
            {
                int recipient=args.GetProperty("target").GetInt32();
                if(!plan.Recipients.Any(r=>r.Id==recipient))throw new InvalidDataException("该目标角色不在批次中。");
                return DeliveryView(plan,recipient);
            }
            if(op=="full-receipt")return DeliveryView(plan);
            if(op!="full-mail")throw new InvalidDataException("未知发放操作。");
        }
        finally { _auctionLock.Release(); }

        int? only=args.TryGetProperty("target",out var target)?target.GetInt32():null;
        if(only!=null&&!plan.Recipients.Any(r=>r.Id==only))throw new InvalidDataException("没有该目标角色。");
        var pending=plan.Recipients.Where(r=>(only==null||r.Id==only)&&!ReadGmReceipt(plan,r).Delivered).ToArray();
        if(pending.Length==0)return DeliveryView(plan);
        CheckGmBatchItem(plan.Item,plan.Count,plan.Level,plan.Attribute);
        CharStore.CraftState? gear=plan.Attribute!=0||plan.Level!=0
            ? new(plan.Item,plan.Attribute,Upgrade:plan.Level) : null;
        var rejected=new Dictionary<int,string>();
        var interrupted=new HashSet<int>();
        var targets=args.GetProperty("expectedTargets");
        foreach(var recipient in pending)
        {
            int id=recipient.Id;
            var preview=ReadGmReceipt(plan,recipient);
            if(preview.Delivered)continue;
            // 管道共 18 秒，连接最多 3.5 秒，角色锁最多 3 秒，预留回执时间。
            if(Environment.TickCount64-started>=10000)
            {
                rejected[id]="本批处理耗时较长，尚未发放";
                continue;
            }
            if(!preview.Suitable){rejected[id]=preview.Reason;continue;}
            if(!targets.TryGetProperty(id.ToString(System.Globalization.CultureInfo.InvariantCulture),out var stamp) ||
               !stamp.TryGetProperty("expectedRole",out _) || !stamp.TryGetProperty("expectedVisit",out _))
            {
                rejected[id]="不在本次确认的可发名单中，请刷新";
                continue;
            }
            try
            {
                var result=await EditGmCharacterAsync(id,"full-mail",stamp,()=>
                {
                    CheckGmTarget(_store.FindCharacter(owner.Id)??throw new InvalidDataException("清单所属角色已不存在。"),args);
                    var row=_store.FindCharacter(id);
                    if(row==null || row.AccountId!=recipient.Account || row.Name!=recipient.Name ||
                       CharStore.GetCreated(row)!=recipient.Created)
                        throw new InvalidDataException("目标角色身份已变化。");
                    return Task.FromResult<object?>(GiveGmItems(row,[new(plan.Item,plan.Count,gear)],plan.Gold,plan.Batch,true));
                });
                if(result is CharStore.GmGrantResult {RefreshInterrupted:true})interrupted.Add(id);
            }
            catch(InvalidDataException ex)
            {
                // 各角色独立提交，拒绝者可在原批次重试。已提交的回执始终优先。
                rejected[id]=ex.Message;
            }
        }
        return DeliveryView(plan,refused:rejected,interrupted:interrupted);
    }
}
