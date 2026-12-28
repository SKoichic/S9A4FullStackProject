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
    // 入場次數統整清單（與 GMWorkbench/Ops.cs CountsGm 同步，改一處必改另一處）。
    // 次數均為已用次數，上限取自各副本入場結算的 cap。Stamp 非空時該計數
    // 自帶日期戳（"day:<鍵>"=每日06:00、"week:<鍵>"=週四06:00），戳不符
    // 視為 0、寫入時補當前戳；Stamp 空的走 NormalizeDungeonCountsState。
    // 虛擬鍵（grief_tower_tries/lost_land_used/revelation_daily）不是
    // StateJson 頂層整數，由 Read/WriteGmCount 映射到各自的狀態物件。
    // 帳號共享次數（啟示之夜每週、聖域、成長副本、悲嘆之塔帳號名額）
    // 不在此列，避免工作台離線版與熱通道語意不一致。
    internal static readonly (string Group,string Title,string Key,int Limit,string Stamp)[] CountsGm=[
        ("亡者峽谷","無盡的祭壇 · 每日入場","infinite_altar_entries",3,"day:altar_entry_day"),
        ("亡者峽谷","極限的祭壇 · 每日入場","ultimate_altar_entries",3,"day:altar_entry_day"),
        ("亡者峽谷","悲嘆之塔 · 每日挑戰","grief_tower_tries",2,""),
        ("亡者峽谷","艾肯神殿 · 每日入場","ekern_entries",3,"day:ekern_day"),
        ("亡者峽谷","艾肯神殿 · 每日通關","ekern_clears",3,"day:ekern_day"),
        ("亡者峽谷","艾肯試煉 · 每日入場","ekern_trials",1,"day:ekern_day"),
        ("哈林","強襲模式 · 每日入場","assault_spent",3,"day:assault_day"),
        ("哈林","強襲隱藏關 · 每日入場","assault_hidden_spent",1,"day:assault_day"),
        ("哈林","黎明裂縫 · 每日入場","daybreak_spent",2,"day:daybreak_day"),
        ("洞察之眼","洞察之眼 · 每日入場","oculus_daily",1,""),
        ("洞察之眼","洞察之眼 · 每周入場","oculus_weekly",3,""),
        ("洞察之眼","洞察之眼 · 每周翻牌","oculus_reward_weekly",2,""),
        ("洞察之眼","洞察之眼 · 深淵每日獎勵","oculus_abyss_reward_daily",1,""),
        ("魔界大戰","魔界大戰 · 每日入場","fiend_daily",1,""),
        ("魔界大戰","魔界大戰 · 每周入場","fiend_weekly",1,""),
        ("流放者山脈","流放者山脈 · 每日入場","exile_daily",1,""),
        ("流放者山脈","流放者山脈 · 每周入場","exile_weekly",2,""),
        ("流放者山脈","流放者山脈 · 首領獎勵","exile_boss_reward_weekly",1,""),
        ("流放者山脈","流放者山脈 · 翻牌獎勵","exile_card_weekly",1,""),
        ("黑鴉之境","黑鴉之境 · 每日入場","blackcrow_daily",1,""),
        ("黑鴉之境","黑鴉之境 · 每周入場","blackcrow_weekly",2,""),
        ("黑鴉之境","黑鴉之境 · 每周翻牌","blackcrow_reward_weekly",1,""),
        ("黑鴉之境","黑鴉之境 · 每日最終獎勵","blackcrow_final_daily",1,""),
        ("黑鴉之境","黑鴉之境 · 每日 522","blackcrow_daily_522",1,""),
        ("黑鴉之境","黑鴉之境 · 每日 523","blackcrow_daily_523",1,""),
        ("黑鴉之境","黑鴉之境 · 每日 524","blackcrow_daily_524",1,""),
        ("黑鴉之境","黑鴉之境 · 每日 525","blackcrow_daily_525",1,""),
        ("攻堅戰","普雷 · 每日入場","prey_daily",1,""),
        ("攻堅戰","普雷 · 每周入場","prey_weekly",2,""),
        ("攻堅戰","超時空漩渦 · 每日入場","cosmofiend_daily",1,""),
        ("攻堅戰","超時空漩渦 · 每周通關","cosmofiend_weekly",2,""),
        ("攻堅戰","希洛克攻堅 · 每日入場","sirocco_raid_daily",1,""),
        ("攻堅戰","希洛克攻堅 · 每周通關","sirocco_raid_weekly",2,""),
        ("攻堅戰","奧茲瑪 · 每日入場","ozma_daily",1,""),
        ("攻堅戰","奧茲瑪 · 每周通關","ozma_weekly",2,""),
        ("攻堅戰","安徒恩 · 每周通關","anton_week_clears",2,"week:anton_week"),
        ("其他有限次","希洛克挑戰 · 每日入場","sirocochallenge_daily",1,"day:sirocochallenge_day"),
        ("其他有限次","希洛克挑戰 · 每周入場","sirocochallenge_weekly",2,"week:sirocochallenge_week"),
        ("其他有限次","作戰的希望 · 每日入場","hope_daily",6,"day:hope_day"),
        ("其他有限次","作戰的希望 · 每周入場","hope_weekly",30,"week:hope_week"),
        ("其他有限次","遺忘之地 · 每日入場","lost_land_used",1,""),
        ("其他有限次","啟示之夜 · 每日入場","revelation_daily",2,"")];
    internal static int ReadGmCount(JsonObject root,(string Group,string Title,string Key,int Limit,string Stamp) e,DateTimeOffset now)
    {
        switch(e.Key)
        {
            case "grief_tower_tries":
            {
                var st=root["grief_tower_cn"] as JsonObject;
                if(st==null||st["Day"]?.GetValue<string>()!=FatigueDay(now))return 0;
                return st["Cleared"]?.GetValue<bool>()==true?2:Math.Clamp(ReadCount(st,"Tries"),0,2);
            }
            case "lost_land_used":
            {
                var st=root["lost_land_day"] as JsonObject;
                return st!=null&&st["day"]?.GetValue<int>()==AdventureServiceDay()&&st["used"]?.GetValue<bool>()==true?1:0;
            }
            case "revelation_daily":
            {
                var st=root[WeeklySpecialKey] as JsonObject;
                if(st==null||st["day"]?.GetValue<int>()!=AdventureServiceDay())return 0;
                var counts=st["counts"]?.Deserialize<int[]>();
                return counts is {Length:29}?Math.Clamp(counts[RevelationColumn],0,2):0;
            }
        }
        if(e.Stamp.Length>0)
        {
            string want=e.Stamp.StartsWith("week:",StringComparison.Ordinal)?DungeonCountsWeek(now):DungeonCountsDay(now);
            if(root[e.Stamp[(e.Stamp.IndexOf(':')+1)..]]?.GetValue<string>()!=want)return 0;
        }
        return ReadCount(root,e.Key);
    }
    internal static void WriteGmCount(JsonObject root,(string Group,string Title,string Key,int Limit,string Stamp) e,int value,DateTimeOffset now)
    {
        switch(e.Key)
        {
            case "grief_tower_tries":
            {
                var st=root["grief_tower_cn"] as JsonObject??new JsonObject();
                int passed=ReadCount(st,"Passed");
                bool cleared=st["Day"]?.GetValue<string>()==FatigueDay(now)&&st["Cleared"]?.GetValue<bool>()==true;
                // 今日已通關後歸零=重打今天那層，Passed 退一層；其餘保留進度。
                if(cleared&&value<2)passed=Math.Max(0,passed-1);
                root["grief_tower_cn"]=new JsonObject{["Day"]=FatigueDay(now),["Passed"]=passed,
                    ["Tries"]=value,["Cleared"]=value>=2&&cleared,["Entry"]="00000000-0000-0000-0000-000000000000"};
                return;
            }
            case "lost_land_used":
            {
                var st=root["lost_land_day"] as JsonObject;
                bool ticket=st!=null&&st["day"]?.GetValue<int>()==AdventureServiceDay()&&st["ticket"]?.GetValue<bool>()==true;
                root["lost_land_day"]=new JsonObject{["day"]=AdventureServiceDay(),["used"]=value>0,["ticket"]=ticket};
                return;
            }
            case "revelation_daily":
            {
                var st=root[WeeklySpecialKey] as JsonObject;
                var counts=st!=null&&st["day"]?.GetValue<int>()==AdventureServiceDay()
                    ?st["counts"]?.Deserialize<int[]>()??new int[29]:new int[29];
                if(counts.Length!=29)counts=new int[29];
                counts[RevelationColumn]=value;
                root[WeeklySpecialKey]=new JsonObject{["day"]=AdventureServiceDay(),
                    ["counts"]=JsonSerializer.SerializeToNode(counts)};
                return;
            }
            case "sirocochallenge_daily" when value==0:
                // 歸零同時清掉進行中的挑戰進度，否則重進會接舊 cleared 列表。
                root.Remove("sirocochallenge_cleared");root.Remove("sirocochallenge_open");
                break;
        }
        if(e.Stamp.Length>0)
            root[e.Stamp[(e.Stamp.IndexOf(':')+1)..]]=
                e.Stamp.StartsWith("week:",StringComparison.Ordinal)?DungeonCountsWeek(now):DungeonCountsDay(now);
        root[e.Key]=value;
    }
    internal static object GmCounts(CharRow row)
    {
        var now=DateTimeOffset.UtcNow;
        var root=JsonNode.Parse(NormalizeDungeonCountsState(row.StateJson,now,out _))!.AsObject();
        return new {day=FatigueDay(now),counts=CountsGm.Select(x=>new{key=x.Key,group=x.Group,label=x.Title,limit=x.Limit,value=ReadGmCount(root,x,now)}).ToArray()};
    }
    internal object ChangeCount(CharRow row,JsonElement args)
    {
        var now=DateTimeOffset.UtcNow;
        var entry=CountsGm.SingleOrDefault(x=>x.Key==args.GetProperty("key").GetString());
        int value=args.GetProperty("value").GetInt32();
        var root=JsonNode.Parse(NormalizeDungeonCountsState(row.StateJson,now,out _))!.AsObject();
        // day/before 是啟動器面板的防 stale 護欄；工作台不帶時不強制
        // （帶了仍校驗），value 本身仍受上限約束。
        bool staleDay=args.TryGetProperty("day",out var dayEl)&&dayEl.GetString()!=FatigueDay(now);
        bool staleBefore=args.TryGetProperty("before",out var beforeEl)&&(entry.Key==null||ReadGmCount(root,entry,now)!=beforeEl.GetInt32());
        if(entry.Key==null||value<0||value>entry.Limit||staleDay||staleBefore)
            throw new InvalidDataException("次数无变化、已刷新或超过范围。");
        WriteGmCount(root,entry,value,now);
        return SaveGm(row,root,$"{entry.Title} 已用 {value} 次。");
    }
    // 全部重置（group 空）或分組重置：一次寫入歸零所選全部入場次數。
    internal object ResetCounts(CharRow row,JsonElement args)
    {
        var now=DateTimeOffset.UtcNow;
        string group=args.TryGetProperty("group",out var g)&&g.ValueKind==JsonValueKind.String?g.GetString()??"":"";
        var targets=CountsGm.Where(x=>group.Length==0||x.Group==group).ToArray();
        if(targets.Length==0)throw new InvalidDataException("未知次數分組："+group+"。");
        var root=JsonNode.Parse(NormalizeDungeonCountsState(row.StateJson,now,out _))!.AsObject();
        foreach(var e in targets)WriteGmCount(root,e,0,now);
        return SaveGm(row,root,group.Length==0
            ?$"已重置全部 {targets.Length} 項入場次數。"
            :$"已重置「{group}」{targets.Length} 項入場次數。");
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

    // 裝備品級編碼與品級調整箱一致（CharStore.Adjustments）：100% =
    // 999999998，p<100% = 999999893+p；0 = 未調整（客戶端預設），顯示為 null。
    internal const uint Quality100 = 999999998u;
    internal static uint EncodeQuality(int percent) =>
        percent >= 100 ? Quality100 : 999999893u + (uint)Math.Max(0, percent);
    internal static int? QualityPercent(uint quality) => quality switch
    {
        Quality100 => 100,
        >= 999999893u and <= 999999992u => (int)(quality - 999999893u),
        _ => null,
    };

    // 全部裝備批次操作的目標：穿戴+背包全部可穿戴裝備（含鎖定件，
    // 鎖定只擋手動操作不擋 GM），租借/成長中/記錄與物品不符者除外。
    // 100% 品級與一鍵 +15 共用同一範圍。
    internal static (int Slot, long Item)[] GearAllTargets(CharRow row)
    {
        var records = GetCraftState(row);
        return GetInventory(row).Where(x => x.Count == 1).Select(x => (slot: x.Slot, item: x.ItemId))
            .Concat(GetEquipment(row).Select(x => (slot: x.EquipSlot + 65536, item: (long)x.ItemId)))
            .Where(x => EditableGear(x.item) && !PcRoomRental.IsRental(x.item) && !PrivilegeRentals.Contains(x.item))
            .GroupBy(x => x.slot).Select(g => g.First())
            .Where(x =>
            {
                var state = records.GetValueOrDefault(x.slot);
                return state == null || (state.Item == x.item && state.GrowthUntil == 0 && state.PrivilegeLease == 0);
            }).ToArray();
    }

    internal static (int Total, (int Slot, long Item)[] Changed) PlanGearQualityAll(CharRow row)
    {
        var records = GetCraftState(row);
        var eligible = GearAllTargets(row);
        var changed = eligible
            .Where(x => records.GetValueOrDefault(x.Slot)?.Quality != Quality100).ToArray();
        return (eligible.Length, changed);
    }

    // 一鍵 +15：mode "reinforce" 全部轉強化，mode "amplify" 全部轉
    // 指定異次元屬性（1力量/2智力/3體力/4精神，與 CraftState.Type 一致；
    // 強化與增幅互斥，共用 Upgrade 等級）。已是目標類型且 >=+15 者不
    // 降級（already）；改造裝備不可增幅、EQU 禁止增幅、未淨化異次元
    // （Type>=128）者跳過（skipped）；強化模式下改造裝備只提升改造
    // 等級至 15（不降級）。其餘一律設為目標類型 +15（含類型轉換）。
    internal static (int Total, (int Slot, long Item)[] Changed, int Already, int Skipped)
        PlanGearPlus15(CharRow row, string mode, int attribute)
    {
        var records = GetCraftState(row);
        var targets = GearAllTargets(row);
        int targetType = mode == "amplify" ? attribute : 0;
        var changed = new List<(int Slot, long Item)>();
        int already = 0, skipped = 0;
        foreach (var (slot, item) in targets)
        {
            var state = records.GetValueOrDefault(slot);
            int type = state?.Type ?? 0, level = state?.Upgrade ?? 0;
            if (type >= 128) { skipped++; continue; }
            if (mode == "amplify" && !WeaponCraftCN.CanAmplifyItem(item)) { skipped++; continue; }
            if (type == targetType && level >= 15) { already++; continue; }
            changed.Add((slot, item));
        }
        return (targets.Length, changed.ToArray(), already, skipped);
    }

    internal object GearPlus15(CharRow row, JsonElement args)
    {
        string mode = args.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String
            ? m.GetString() ?? "" : "";
        int attribute = args.TryGetProperty("attribute", out var a) && a.TryGetInt32(out int av) ? av : 0;
        if (mode is not ("reinforce" or "amplify") || mode == "amplify" && attribute is < 1 or > 4)
            throw new InvalidDataException("一鍵 +15 模式或增幅屬性無效，請刷新後重選。");
        var (total, changed, already, skipped) = PlanGearPlus15(row, mode, attribute);
        if (total == 0) throw new InvalidDataException("此角色目前無可調整的裝備。");
        string label = mode == "amplify"
            ? "增幅" + new[] { "", "力量", "智力", "體力", "精神" }[attribute] + " +15"
            : "強化 +15";
        if (changed.Length == 0)
            return new { message = $"全部裝備已是{label}或不可調整（共 {total} 件，已達 {already} 件，跳過 {skipped} 件），無需調整。",
                total, changed = 0, already, skipped };
        var root = JsonNode.Parse(row.StateJson)!.AsObject();
        var records = (root["equipment_craft"] ??= new JsonObject()).AsObject();
        int targetType = mode == "amplify" ? attribute : 0;
        foreach (var (slot, item) in changed)
        {
            string key = slot.ToString();
            if (records[key] is JsonObject record)
            {
                bool sameType = record["Type"] is JsonValue tv
                    && tv.TryGetValue<int>(out int cur) && cur == targetType;
                if (!sameType) record["Value"] = 0;
                record["Type"] = targetType;
                record["Upgrade"] = 15;
            }
            else if (records.ContainsKey(key))
                throw new InvalidDataException("裝備記錄格式異常，請刷新後重試。");
            else records[key] = JsonSerializer.SerializeToNode(
                new CraftState(item, Type: targetType, Upgrade: 15));
        }
        return SaveGm(row, root,
            $"一鍵{label}完成（共 {total} 件，調整 {changed.Length} 件" +
            (already > 0 ? $"，已達 +15 不降級 {already} 件" : "") +
            (skipped > 0 ? $"，不可增幅跳過 {skipped} 件" : "") + "）。");
    }

    internal static string GearPlus15SelfTest()
    {
        // 穿戴增幅智力+10、背包強化+20、背包無記錄各一；另加未淨化
        // 異次元（Type=129）一件，兩種模式都必須跳過。
        var row = new CharRow(1, "selftest", 0, "selftest", 100, 0,
            "{\"equipment\":[[11,101011020]],\"inventory\":[[9,100060745,1],[10,100160672,1],[12,100060745,1]]," +
            "\"equipment_craft\":{\"65547\":{\"Item\":101011020,\"Type\":2,\"Upgrade\":10}," +
            "\"9\":{\"Item\":100060745,\"Type\":0,\"Upgrade\":20}," +
            "\"12\":{\"Item\":100060745,\"Type\":129,\"Upgrade\":3}}}");
        var re = PlanGearPlus15(row, "reinforce", 0);
        bool reinforce = re.Total == 4 && re.Already == 1 && re.Skipped == 1 &&
            re.Changed.Length == 2 && re.Changed.Any(x => x.Slot == 65547) &&
            re.Changed.Any(x => x.Slot == 10);
        var amp = PlanGearPlus15(row, "amplify", 1);
        bool amplify = amp.Total == 4 && amp.Skipped >= 1 &&
            amp.Changed.Length + amp.Already + amp.Skipped == amp.Total &&
            !amp.Changed.Any(x => x.Slot == 12) &&
            (amp.Changed.Any(x => x.Slot == 65547) || amp.Skipped > 1);
        return $"gear-plus15-selftest {(reinforce && amplify ? "PASS" : "FAIL")} " +
            $"reinforce total={re.Total} changed={re.Changed.Length} already={re.Already} skipped={re.Skipped} " +
            $"amplify changed={amp.Changed.Length} already={amp.Already} skipped={amp.Skipped}";
    }

    internal object GearQualityAll(CharRow row)
    {
        var (total, changed) = PlanGearQualityAll(row);
        if (total == 0) throw new InvalidDataException("此角色目前無可調整品級的裝備。");
        if (changed.Length == 0)
            return new { message = $"全部 {total} 件裝備品級已是 100%，無需調整。", total, changed = 0 };
        var root = JsonNode.Parse(row.StateJson)!.AsObject();
        var records = (root["equipment_craft"] ??= new JsonObject()).AsObject();
        foreach (var (slot, item) in changed)
        {
            string key = slot.ToString();
            if (records[key] is JsonObject record) record[nameof(CraftState.Quality)] = Quality100;
            else if (records.ContainsKey(key))
                throw new InvalidDataException("裝備記錄格式異常，請刷新後重試。");
            else records[key] = JsonSerializer.SerializeToNode(new CraftState(item, Quality: Quality100));
        }
        return SaveGm(row, root,
            $"全部裝備品級已設為 100%（共 {total} 件，本次調整 {changed.Length} 件）。");
    }

    internal static string GearQualitySelfTest()
    {
        bool codec = QualityPercent(0) == null && QualityPercent(EncodeQuality(0)) == 0 &&
            QualityPercent(EncodeQuality(86)) == 86 && QualityPercent(EncodeQuality(99)) == 99 &&
            QualityPercent(EncodeQuality(100)) == 100 && EncodeQuality(100) == Quality100;
        var row = new CharRow(1, "selftest", 0, "selftest", 100, 0,
            "{\"equipment\":[[11,101011020]],\"inventory\":[[9,100060745,1],[10,100160672,1]]," +
            "\"equipment_craft\":{\"65547\":{\"Item\":101011020,\"Upgrade\":5,\"Quality\":999999979}," +
            "\"9\":{\"Item\":100060745,\"Quality\":999999998}}}");
        var (total, changed) = PlanGearQualityAll(row);
        bool plan = total == 3 && changed.Length == 2 &&
            changed.Any(x => x.Slot == 65547) && changed.Any(x => x.Slot == 10);
        return $"gear-quality-selftest {(codec && plan ? "PASS" : "FAIL")} codec-0/86/99/100 total={total} changed={changed.Length}";
    }
    internal object ChangeGear(CharRow row,JsonElement args)
    {
        int slot=args.GetProperty("slot").GetInt32(),level=args.GetProperty("level").GetInt32();
        // attribute：啟動器送整數類型；工作台送 "None" 字串或不送，視為不改類型。
        int type=args.TryGetProperty("attribute",out var attrEl)&&attrEl.ValueKind==JsonValueKind.Number
            ?attrEl.GetInt32():-1;
        int forge=args.TryGetProperty("forge",out var forgeEl)&&forgeEl.TryGetInt32(out int fv)?fv:-1;
        var target=JsonSerializer.SerializeToElement(GmGear(row)).EnumerateArray().SingleOrDefault(x=>x.GetProperty("slot").GetInt32()==slot);
        if(target.ValueKind!=JsonValueKind.Object||target.GetProperty("token").GetString()!=args.GetProperty("token").GetString()||
            level<0||level>target.GetProperty("maxLevel").GetInt32()||type is <0 or >4)
            throw new InvalidDataException("装备已变化或属性无效，请刷新后重选。");
        if(target.GetProperty("remodel").GetBoolean()&&type!=0)
            throw new InvalidDataException("改造装备不能增幅。");
        if(target.GetProperty("level").GetInt32()==level&&target.GetProperty("attribute").GetInt32()==type)
            throw new InvalidDataException("装备属性没有变化。");

        var item=target.GetProperty("item").GetInt64();
        // 強化/增幅互斥共用 Upgrade：type 0=強化，1力量/2智力/3體力/
        // 4精神=增幅。改造裝備只有改造等級（上限49）不可增幅；EQU
        // 禁止增幅的裝備直接拒絕並說明，不靜默寫入無效屬性。
        bool remodel=RemodelCN.CanRemodel(item);
        if(level>(remodel?RemodelCN.Limit:31))
            throw new InvalidDataException(remodel?"改造等級上限為 49。":"強化/增幅等級上限為 31。");
        if(type>0&&remodel)throw new InvalidDataException("改造裝備不可增幅，只能調整改造等級。");
        if(type>0&&!WeaponCraftCN.CanAmplifyItem(item))
            throw new InvalidDataException("此裝備不可增幅（遊戲規則禁止），未做修改。");
        var root=JsonNode.Parse(row.StateJson)!.AsObject();
        var records=(root["equipment_craft"]??=new JsonObject()).AsObject();
        var gear=(records[slot.ToString()]??=JsonSerializer.SerializeToNode(new CraftState(item))!).AsObject();
        gear["Upgrade"]=level;
        if(type>=0){gear["Type"]=type;
            if(target.GetProperty("attribute").GetInt32()!=type)gear["Value"]=0;}
        if(forge>=0)gear["Forge"]=forge;
        int shownType=type>=0?type:target.GetProperty("attribute").GetInt32();
        string label=remodel?$"改造 {level} 階":shownType==0?$"強化 +{level}"
            :$"增幅{new[]{"","力量","智力","體力","精神"}[shownType]} +{level}";
        return SaveGm(row,root,$"裝備 #{item} 已調整為{label}。");
    }
}
