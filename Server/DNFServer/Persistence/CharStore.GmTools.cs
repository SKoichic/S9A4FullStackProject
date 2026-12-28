using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FreshRoot;
public sealed partial class CharStore
{
    private const string HistoryKey="gm_edits";
    private (int Id,string Label,int? Gear)? _editing;
    internal static string GmToken(object data)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));

    // 仅包住一次同步 GM 写入，和实际改动同一次替换 store.json。
    internal object GmWrite(int id,string label,Func<object> write,int? gear=null)
    {
        lock(_gate)
        {
            if(_editing!=null)throw new InvalidDataException("已有修改正在进行。");
            _editing=(id,label,gear);
            try{return write();}
            finally{_editing=null;}
        }
    }
    private sealed record Change(string Key,JsonNode? Before,JsonNode? After);
    private sealed record Snapshot(string Id,string Label,string Time,Change[] Changes,int? Slot,string? GearGuard,string? Day,
        byte? SkillPage=null);
    // 同一次列表读取只解析一次背包、穿戴和打造表。保留旧快照的字段顺序及编号。
    private sealed class GmGearView(CharRow row)
    {
        internal readonly ILookup<int,(int Slot,long ItemId,long Count)> Bag=GetInventory(row).ToLookup(x=>x.Slot);
        internal readonly ILookup<int,(int EquipSlot,uint ItemId)> Worn=GetEquipment(row).ToLookup(x=>x.EquipSlot+65536);
        internal readonly Dictionary<int,CraftState> Records=GetCraftState(row);
        private readonly Dictionary<int,int> durability=GetDurability(row);
        internal string Guard(int slot)=>GmToken(new{
            slot,bag=Bag[slot].Select(x=>new{x.ItemId,x.Count}),worn=Worn[slot].Select(x=>x.ItemId),
            craft=Records.GetValueOrDefault(slot),durability=durability.GetValueOrDefault(slot)});
    }
    private static List<Snapshot> History(JsonObject obj)=>obj[HistoryKey]?.Deserialize<List<Snapshot>>()??new();
    private CharRow WithGmSnapshot(CharRow before,CharRow after)
    {
        if(_editing is not {} scope||scope.Id!=after.Id||after.StateJson==before.StateJson)return after;
        var b=JsonNode.Parse(after.StateJson)!.AsObject();
        string? manualDay=IsManualTask(scope.Label)?b["quest_daily_day"]?.GetValue<string>():null;
        var prior=manualDay!=null?ManualQuestView(before,manualDay).StateJson:
                  scope.Label=="副本次数"?NormalizeDungeonCountsState(before.StateJson,DateTimeOffset.UtcNow,out _):
                  scope.Label=="等级范围任务"?DatedQuests(before).StateJson:before.StateJson;
        var a=JsonNode.Parse(prior)!.AsObject();
        var edits=new List<Change>();
        foreach(var k in a.Select(p=>p.Key).Union(b.Select(p=>p.Key)))
        {
            if(k==HistoryKey||JsonNode.DeepEquals(a[k],b[k]))continue;
            if(k=="equipment_craft"&&scope.Gear is int slot)
            {
                string key=slot.ToString();
                edits.Add(new(k,a[k]?[key]?.DeepClone(),b[k]?[key]?.DeepClone()));
            }
            else edits.Add(new(k,a[k]?.DeepClone(),b[k]?.DeepClone()));
        }
        if(edits.Count==0)return after;
        var history=History(b);
        string? day=scope.Label is "副本次数" or "疲劳" or "等级范围任务" ? FatigueDay(DateTimeOffset.UtcNow) :
            manualDay!=null&&ManualDailyChanged(edits)?manualDay:null;
        history.Insert(0,new(Guid.NewGuid().ToString("N"),scope.Label,DateTime.Now.ToString("MM-dd HH:mm:ss"),edits.ToArray(),
            scope.Gear,scope.Gear is int pos?new GmGearView(after).Guard(pos):null,day,
            edits.Any(IsPageChange)?StyleIndex(after):null));
        b[HistoryKey]=JsonSerializer.SerializeToNode(history.Take(30));
        return after with{StateJson=b.ToJsonString()};
    }

    private static bool IsPageChange(Change edit)=>edit.Key is "skills" or "sp_spent";
    private static string PageRestoreConflict(CharRow row,JsonObject root,Snapshot snap)
    {
        if(!snap.Changes.Any(IsPageChange))return "";
        byte page=StyleIndex(row);
        if(snap.SkillPage is byte saved && saved!=page)return "请先切回这次修改使用的技能页";
        if(snap.SkillPage==null&&page<=1)return "旧记录没有技能页标记，无法确认要恢复的页面";

        // 例如先重置技能，再把可用 SP 降为 0。技能字段没有冲突也不表示原来的消费还能恢复。
        // 只投影本次撤销相关的技能数据，不修改角色或快照。TP 用空技能页取总额，避免可用值在 0 截断。
        var projected=new JsonObject();
        foreach(string field in new[]{"job","grow_type","level","skills","sp_spent","gm_sp","gm_tp",
                    "expert_job","completed_quests","solo_duel_tp"})
        {
            var change=Array.Find(snap.Changes,c=>c.Key==field);
            var value=change==null?root[field]:change.Before;
            if(value!=null)projected[field]=value.DeepClone();
        }
        var candidate=row with {StateJson=projected.ToJsonString(),Level=projected["level"]?.GetValue<int>()??row.Level,
            Job=projected["job"]?.GetValue<int>()??row.Job};
        if(GetSpSpent(candidate)>PanelSp(candidate,candidate.Level))
            return "当前 SP 总额不足以恢复原技能，请先恢复额度";
        projected["skills"]=new JsonArray();
        int tp=AvailableTp(candidate with{StateJson=projected.ToJsonString()});
        byte grow=GetGrowType(candidate);
        foreach(var (id,skill) in GetSkills(candidate))
        {
            var def=SkillBranches.Get(candidate.Job,id,grow);
            if(def?.UsesTp!=true)continue;
            for(int rank=1;rank<=skill.Level;rank++)
                if((tp-=SkillCatalog.Cost(def,rank))<0)return "当前 TP 总额不足以恢复原技能，请先恢复额度";
        }
        return "";
    }

    private static bool HasPointEdit(Snapshot snap)=>snap.Changes.Any(c=>c.Key is "gm_sp" or "gm_tp");

    private static string Conflict(CharRow row,JsonObject root,Snapshot snap,PanelStyles? styles,GmGearView? view=null)
    {
        if(snap.Day!=null&&snap.Day!=FatigueDay(DateTimeOffset.UtcNow))return "已跨每日刷新";
        if(snap.Day==null&&IsManualTask(snap.Label)&&ManualDailyChanged(snap.Changes))return "缺少日常任务操作日期";
        if(snap.Slot is int slot)
        {
            if(LockedForCraft(root,slot))return "目标装备或格位已锁定，不能撤销";
            if(snap.GearGuard!=(view??new GmGearView(row)).Guard(slot))return "装备已移动或属性已变化";
        }
        foreach(var edit in snap.Changes)
        {
            var now=snap.Slot.HasValue&&edit.Key=="equipment_craft"?root[edit.Key]?[snap.Slot.ToString()!]:root[edit.Key];
            if(!JsonNode.DeepEquals(now,edit.After))
                return edit.Key is "gold" or "cera" ? $"余额已从 {edit.After} 变为 {now}，差额 {(long)(now?.GetValue<int>()??0)-(edit.After?.GetValue<int>()??0):+0;-0;0}" : "操作后已有新进度";
            // 加成键不变也可能已在任一页花掉。撤销前按当前等级重新核算，不能靠清页抵消透支。
            if(edit.Key is not ("gm_sp" or "gm_tp"))continue;
            int current=PanelBonus(row,edit.Key),prior=edit.Before?.GetValue<int>()??0;
            if(prior>=current)continue;
            if(styles?.Unavailable==true||styles==null&&StyleIndex(row)<=1)
                return "无法核对备用技能页，不能降低点数";
            if(edit.Key=="gm_sp")
            {
                long target=Math.Clamp(TotalSpForLevel(row.Level)+prior,0L,65535L);
                if(GetSpSpent(row)>target||styles!=null&&styles.OtherSpent>target)
                    return "已有技能页使用了这些 SP，请先退还点数";
            }
            else if((long)AvailableTp(row)+prior<current||
                styles is {Current:>0} && (long)styles.OtherTp+prior<current)
                return "已有技能页使用了这些 TP，请先退还点数";
        }
        return PageRestoreConflict(row,root,snap);
    }
    internal static object GmHistory(CharRow row,CharStore? store=null)
    {
        var root=JsonNode.Parse(row.StateJson)!.AsObject();
        var history=History(root);
        var styles=history.Any(HasPointEdit)?store?.PanelSkillStyles(row):null;
        var view=history.Any(s=>s.Slot.HasValue)?new GmGearView(row):null;
        static string Show(JsonNode? x)=>x switch {JsonArray a=>$"{a.Count} 项",JsonObject o when o["Upgrade"]!=null=>$"+{o["Upgrade"]} 属性 {o["Type"]}",JsonObject o=>$"{o.Count} 项",null=>"无",_=>x.ToString()};
        return history.Select(s=>new{id=s.Id,label=s.Label,time=s.Time,slot=s.Slot,conflict=Conflict(row,root,s,styles,view),
            changes=s.Changes.Select(c=>new{key=c.Key,before=Show(c.Before),after=Show(c.After)})}).ToArray();
    }
    internal object GmUndo(CharRow row,string id,Action ensureWalletOffline)
    {
        lock(_gate)
        {
            var root=JsonNode.Parse(row.StateJson)!.AsObject();
            var history=History(root);
            var snap=history.SingleOrDefault(h=>h.Id==id)??throw new InvalidDataException("该角色没有这条记录，或已经撤销。");
            if(snap.Changes.Any(c=>c.Key=="cera"))ensureWalletOffline();
            string reason=Conflict(row,root,snap,HasPointEdit(snap)?PanelSkillStyles(row):null);
            if(reason!="")throw new InvalidDataException(reason+"，已保留新进度。");
            foreach(var edit in snap.Changes)
            {
                var target=root;string key=edit.Key;
                if(key=="equipment_craft"&&snap.Slot is int slot){target=root[key]!.AsObject();key=slot.ToString();}
                if(edit.Before==null)target.Remove(key);else target[key]=edit.Before.DeepClone();
            }
            history.Remove(snap);
            root[HistoryKey]=JsonSerializer.SerializeToNode(history);
            return SaveGm(row,root,"已撤销"+snap.Label);
        }
    }
    private object SaveGm(CharRow row,JsonObject root,string message)
    {
        lock(_gate)
        {
            int index=_file.Characters.FindIndex(c=>c==row);
            if(index<0)throw new InvalidDataException("角色已变化，请刷新。");
            string state=root.ToJsonString();
            var parsed=ParseState(state);
            SaveRosterRow(index,row with{StateJson=state,Level=parsed.Level,Job=parsed.Job});
            return new {message};
        }
    }
    // 直接复用入场结算使用的日期和字段。次数均为已用次数。
    private static readonly (string Title,string Key,int Limit)[] CountsGm=[
        ("洞察之眼 · 每日入场","oculus_daily",1),("洞察之眼 · 每周入场","oculus_weekly",3),
        ("洞察之眼 · 每周翻牌","oculus_reward_weekly",2),("洞察之眼 · 深渊每日奖励","oculus_abyss_reward_daily",1),
        ("魔界大战 · 每日入场","fiend_daily",1),("魔界大战 · 每周入场","fiend_weekly",1),
        ("流放者山脉 · 每日入场","exile_daily",1),("流放者山脉 · 每周入场","exile_weekly",2),
        ("流放者山脉 · 首领奖励","exile_boss_reward_weekly",1),("流放者山脉 · 翻牌奖励","exile_card_weekly",1),
        ("黑鸦之境 · 每日入场","blackcrow_daily",1),("黑鸦之境 · 每周入场","blackcrow_weekly",2),
        ("黑鸦之境 · 每周翻牌","blackcrow_reward_weekly",1),("黑鸦之境 · 每日最终奖励","blackcrow_final_daily",1),
        ("黑鸦之境 · 每日 522","blackcrow_daily_522",1),("黑鸦之境 · 每日 523","blackcrow_daily_523",1),
        ("黑鸦之境 · 每日 524","blackcrow_daily_524",1),("黑鸦之境 · 每日 525","blackcrow_daily_525",1)];
    internal static object GmCounts(CharRow row)
    {
        var now=DateTimeOffset.UtcNow;
        var root=JsonNode.Parse(NormalizeDungeonCountsState(row.StateJson,now,out _))!.AsObject();
        return new {day=FatigueDay(now),counts=CountsGm.Select(x=>new{key=x.Key,label=x.Title,limit=x.Limit,value=ReadCount(root,x.Key)}).ToArray()};
    }
    internal object ChangeCount(CharRow row,JsonElement args)
    {
        var now=DateTimeOffset.UtcNow;
        var entry=CountsGm.SingleOrDefault(x=>x.Key==args.GetProperty("key").GetString());
        int value=args.GetProperty("value").GetInt32();
        var root=JsonNode.Parse(NormalizeDungeonCountsState(row.StateJson,now,out _))!.AsObject();
        if(entry.Key==null||value<0||value>entry.Limit||args.GetProperty("day").GetString()!=FatigueDay(now)
            ||ReadCount(root,entry.Key)!=args.GetProperty("before").GetInt32()||ReadCount(root,entry.Key)==value)
            throw new InvalidDataException("次数无变化、已刷新或超过范围。");
        root[entry.Key]=value;
        return SaveGm(row,root,$"{entry.Title} 已用 {value} 次。");
    }

    // 与 BagReceipts 的实际入栏顺序保持一致。部分武器装扮的号段也会命中普通武器兜底。
    internal static bool EditableGear(long item)=>WornSlotForEquipment(item) is >=11 and <=23 and not 17 &&
        AvatarWornSlot(item)<0&&!MailPetSlot(item)&&!MedalDaphne.Dedicated(item)&&!IsRune(item)&&!IsTalisman(item)&&
        !JadeInventory.IsJade(item)&&!JadeInventory.IsCompass(item)&&AdventureRules.Currency(item)==TeamCurrency.None;
    internal static bool CanReceiveGmAvatar(CharRow recipient,long item)=>AvatarWornSlot(item)<0||
        AvatarOptionRules.CanWear(recipient,item,AvatarOptionRules.Default(item));
    private static bool UnavailableGmItem(long id)=>id is <=0 or >uint.MaxValue or >=490840000 and <=JewelSkillCards03.Last ||
        PcRoomRental.IsRental(id)||PrivilegeRentals.Contains(id);

    // 对照领取入口。这里仅检查即便专用栏全空也无法装下的数量，不以当前空位拒绝后续领取。
    private static int GmAttachmentLimit(long item)
    {
        if(AdventureRules.Currency(item)!=TeamCurrency.None)return int.MaxValue;
        if(JadeInventory.IsJade(item)||JadeInventory.IsCompass(item)||AvatarWornSlot(item)>=0)return 1;
        if(IsRune(item))return 240;
        if(IsTalisman(item))return 80;
        if(MailCreature(item))return 160;
        if(GiftCatalog.IsCreatureArtifact(item)||MedalDaphne.Data.Value.Flags.ContainsKey(item))return 56;
        if(MailPetSlot(item)||MedalDaphne.Dedicated(item))return int.MaxValue;
        long capacity=StackCapacity(item);
        if(SeparateCopies(item))
        {
            // 普通无打造邮件允许多件按格分开领取。只按该栏全扩容后的最大容量拦截。
            var range=CategoryRange(item);
            int slots=range.End-range.Start+1+(range.Start==65?6:0);
            capacity=Math.Min(capacity,slots);
        }
        return (int)Math.Min(capacity,int.MaxValue);
    }
    internal static void CheckGmAttachment(long item,long count)
    {
        if(UnavailableGmItem(item))throw new InvalidDataException("租赁装备、临时属性或无效编号不可发放。");
        int limit=GmAttachmentLimit(item);
        if(count<1||count>limit)throw new InvalidDataException($"物品 #{item} 每封可发 1 至 {limit} 件，请分开发送。");
    }
    internal static object ItemOptions(long item,bool singleMail=false)
    {
        bool remodel=RemodelCN.CanRemodel(item),unavailable=UnavailableGmItem(item);
        return new{itemId=item,canEdit=!unavailable&&EditableGear(item),slot=WornSlotForEquipment(item),
            remodel,unavailable,maxCount=!singleMail&&EditableGear(item)?1:GmAttachmentLimit(item),maxLevel=31,
            attributes=remodel?new[]{"改造"}:new[]{"强化","体力","精神","力量","智力"}};
    }
    internal static object[] GmGear(CharRow row,bool includeAffixes=false)
    {
        var root=JsonNode.Parse(row.StateJson)!.AsObject();
        var view=new GmGearView(row);
        var list=new List<object>();
        // 一格多条时跳过整个冲突格，不让单格编辑误改另一件，也不阻断其他格位。
        var bag=view.Bag.Where(g=>g.Key is >=3 and <65536&&g.Count()==1).Select(g=>g.First())
            .Where(x=>x.Count==1).Select(x=>(slot:x.Slot,item:x.ItemId));
        var worn=view.Worn.Where(g=>g.Count()==1).Select(g=>g.First())
            .Where(x=>x.EquipSlot==OffHandSlot?FitsOffHand(row,x.ItemId):WornSlotForEquipment(x.ItemId)==x.EquipSlot)
            .Select(x=>(slot:x.EquipSlot+65536,item:(long)x.ItemId));
        foreach(var (slot,item) in bag.Concat(worn))
        {
            if(!EditableGear(item)||UnavailableGmItem(item)||LockedForCraft(root,slot))continue;
            var state=view.Records.GetValueOrDefault(slot)??new CraftState(item);
            if(state.Item!=item||state.Type is <0 or >4||state.GrowthUntil!=0||state.PrivilegeLease!=0)continue;
            bool remodel=RemodelCN.CanRemodel(item);
            // 保留融合件的独立词条入口，但禁止把异常改造记录写成普通增幅。
            bool canEnhance=!remodel||(state.Type==0&&state.Value==0&&state.Forge==0&&
                !state.PurifiedSoul&&state.Fusion==null&&(uint)state.Upgrade<=RemodelCN.Limit);
            if(!canEnhance&&!includeAffixes)continue;
            list.Add(new{slot,item,level=state.Upgrade,attribute=state.Type,forge=state.Forge,remodel,
                maxLevel=remodel?RemodelCN.Limit:31,canEnhance,token=view.Guard(slot)});
        }
        return list.ToArray();
    }
    internal object ChangeGear(CharRow row,JsonElement args)
    {
        int slot=args.GetProperty("slot").GetInt32(),level=args.GetProperty("level").GetInt32(),type=args.GetProperty("attribute").GetInt32();
        var target=JsonSerializer.SerializeToElement(GmGear(row)).EnumerateArray().SingleOrDefault(x=>x.GetProperty("slot").GetInt32()==slot);
        if(target.ValueKind!=JsonValueKind.Object||target.GetProperty("token").GetString()!=args.GetProperty("token").GetString()||
            level<0||level>target.GetProperty("maxLevel").GetInt32()||type is <0 or >4)
            throw new InvalidDataException("装备已变化或属性无效，请刷新后重选。");
        if(target.GetProperty("remodel").GetBoolean()&&type!=0)
            throw new InvalidDataException("改造装备不能增幅。");
        if(target.GetProperty("level").GetInt32()==level&&target.GetProperty("attribute").GetInt32()==type)
            throw new InvalidDataException("装备属性没有变化。");
        var item=target.GetProperty("item").GetInt64();
        var root=JsonNode.Parse(row.StateJson)!.AsObject();
        var records=(root["equipment_craft"]??=new JsonObject()).AsObject();
        var gear=(records[slot.ToString()]??=JsonSerializer.SerializeToNode(new CraftState(item))!).AsObject();
        gear["Upgrade"]=level;gear["Type"]=type;
        if(target.GetProperty("attribute").GetInt32()!=type)gear["Value"]=0;
        return SaveGm(row,root,$"装备 #{item} 已调整为 +{level}。");
    }
}
