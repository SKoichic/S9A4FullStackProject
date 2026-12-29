#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FreshRoot;

public sealed partial class CharStore
{
    private const string GmGrantKey="gm_bag_receipts";

    internal sealed record GmGrantResult(int CharacterId,string AccountId,string RequestId,
        string Message,long[] Items,int[] Counts,int Gold,bool RefreshInterrupted=false);

    // 批次与单件入包共用角色内的幂等流水。物品被移动或消耗后，仍不能重放同一请求。
    internal static bool HasGmGrant(CharRow row,string key)
    {
        var root=ReadState(row.StateJson).RootElement;
        if(!root.TryGetProperty(GmGrantKey,out var journal))return false;
        if(journal.ValueKind!=JsonValueKind.Object)
            throw new InvalidDataException("入包记录无法读取，已停止发放。");
        if(!journal.TryGetProperty(key,out var stamp))return false;
        if(stamp.ValueKind!=JsonValueKind.Number||!stamp.TryGetInt64(out var time)||time<=0)
            throw new InvalidDataException("入包记录需要核对，未重复发放。");
        return true;
    }

    internal GmGrantResult GrantGm(CharRow row,IReadOnlyList<PanelGift> gifts,int gold,string requestId,bool batch=false)
    {
        if(!Guid.TryParseExact(requestId,requestId.Length==36?"D":"N",out var id)||id==Guid.Empty||
           gifts.Count is <1 or >9 || gold<0)
            throw new InvalidDataException("发放请求无效，请刷新后重新确认。");
        string key=(batch?"batch/":"grant/")+id.ToString("N");
        lock(_gate)
        {
            if(PostgresUp || FindCharacter(row.Id)!=row)
                throw new InvalidDataException("仅支持本区单机角色，角色状态有变化请刷新。");
            if(HasGmGrant(row,key))throw new InvalidDataException("本次已入包，未重复发放。");
            foreach(var gift in gifts)
            {
                CheckGmAttachment(gift.Id,gift.Count);
                if(!CanReceiveGmAvatar(row,gift.Id))
                    throw new InvalidDataException("该角色无法穿戴此装扮，本次未发放。");
            }
            long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var root=PlanDirectIncoming(row,now,gifts,gold,out var adventure,out var issue);
            if(root==null)
                throw new InvalidDataException((issue.Item>0?$"物品 #{issue.Item}，":"")+issue.Reason+"。该角色整单未发放。");
            (root[GmGrantKey]??=new JsonObject()).AsObject().Add(key,now);
            string summary=gifts.Count==1 ? $"物品 #{gifts[0].Id} × {gifts[0].Count}" : $"{gifts.Count} 项物品";
            string destination=gifts.All(g=>AdventureRules.AccountGift(g.Id))?"已记入账号":
                gifts.All(g=>AvatarWornSlot(g.Id)>=0)?"已放入装扮栏":
                gifts.All(g=>JadeInventory.IsJade(g.Id)||JadeInventory.IsCompass(g.Id))?"已放入未央专用栏":
                gifts.All(g=>MailPetSlot(g.Id)||IsPetTabItem(g.Id))?"已放入宠物栏":"已直接入包";
            string message=summary+destination+(gold>0?$"，金币 +{gold:N0}":"")+"。";
            var result=new GmGrantResult(row.Id,row.AccountId,requestId,message,
                gifts.Select(g=>g.Id).ToArray(),gifts.Select(g=>g.Count).ToArray(),gold);
            var saved=adventure==null ? CommitCharacterState(row,root.ToJsonString()) :
                CommitAdventureRewards(row,root.ToJsonString(),adventure);
            if(saved==null)throw new InvalidDataException(adventure==null?
                "入包保存失败，请核对存储空间和角色状态。":"入账失败，请核对账号材料上限、周额度及角色状态。");
            return result;
        }
    }

    // 与邮件领取共用物品入栏、冒险团入账与货币写入规则，只把回执写入
    // 独立的 gm_bag_receipts 流水；不触碰邮件附件与 mail_receipts。
    private static JsonObject? PlanDirectIncoming(CharRow row,long now,
        IReadOnlyList<PanelGift> gifts,long gold,
        out List<(long Item,long Count)>? adventure,out (long Item,int Tab,string Reason) issue)
    {
        var bagStarted=DateTimeOffset.UtcNow;
        var state=row.StateJson;
        var inv=GetInventory(row);
        JsonObject? placementSnapshot=null;
        Dictionary<int,CraftState>? crafts=null;
        bool bagChanged=false;
        List<TalismanItem>? stones=null;
        adventure=null;
        foreach(var gift in gifts)
        {
            long item=gift.Id,count=gift.Count;
            var gear=gift.Gear;
            var raw=gift.Raw;
            issue=(item,0,"请核对物品资料或数量");
            if(count is <=0 or >int.MaxValue)return null;
            if (AdventureRules.AccountGift(item))
                (adventure ??= new()).Add((item,count));
            else if (JadeInventory.IsJade(item) || JadeInventory.IsCompass(item))
            {
                if(count!=1 || gear!=null || raw==null)return null;
                bool jade=JadeInventory.IsJade(item);
                var pending=row with {StateJson=state};
                int slot=jade ? JadeInventory.FreeSlot(pending) : JadeInventory.FreeCompassSlot(pending);
                if(slot<0){issue=(item,0,jade?"辟邪玉栏已满":"司南栏已满");return null;}
                try
                {
                    state=jade ? JadeInventory.Add(state,slot,item,raw)
                        : JadeInventory.AddCompass(state,slot,item,raw);
                }
                catch(InvalidDataException){return null;}
            }
            else if (IsRune(item) || IsTalisman(item))
            {
                bool rune=IsRune(item);
                if(count>(rune?240:80))return null;
                stones??=GetTalismanItems(row);
                if(stones.Select(p=>p.Slot).Distinct().Count()!=stones.Count)return null;
                for(long n=0;n<count;n++)
                {
                    var copy=NewStone(stones,checked((uint)item),rune);
                    if(copy==null){issue=(item,0,rune?"符文栏没有足够空位":"护石栏没有足够空位");return null;}
                    if(raw!=null)
                    {
                        if(count!=1 || raw.Length!=153 || BitConverter.ToUInt32(raw,2)!=item)return null;
                        if(!rune)
                        {
                            byte[] camps=raw[114..117];
                            if(camps.Distinct().Count()!=3 || camps.Any(c=>c is <1 or >5))return null;
                            copy=copy with {Sockets=camps};
                        }
                    }
                    stones.Add(copy);
                }
            }
            else if (AvatarWornSlot(item)>=0)
            {
                if(gear!=null || count!=1 || PanelPutAvatar(row with {StateJson=state},item,now) is not {} updated)
                { issue=(item,0,"请检查装扮栏空位及职业要求");return null; }
                state=updated;
            }
            else if (MedalDaphne.Dedicated(item))
            {
                var plan=PlanMedal(row with {StateJson=state},item,count);
                if(plan.State==null){issue=(item,0,"请检查勋章或守护珠栏的空位与叠加上限");return null;}
                state=plan.State;
            }
            else if (IsPetTabItem(item))
            {
                if(gear!=null)return null;
                var planned=PlanPetTabItem(state,row,item,count,out _);
                if(planned==null){issue=(item,0,"请检查宠物栏空位与叠加上限");return null;}
                state=planned;
            }
            else
            {
                if(gear!=null && (gear.Item!=item || !EditableGear(item) || count!=1 || crafts!=null))return null;
                (int Slot,long Count,bool IsNew) placed;
                bool fits=gear==null
                    ? PlaceShopStacks(row,inv,item,count,out placed,out _,quickFirst:true)
                    : PlaceInBagCore(row,inv,item,count,out placed,ref placementSnapshot,quickFirst:true,gear:true);
                if(!fits)
                {
                    int tab=BagRange(row,item).Start;
                    issue=(item,tab,tab==65?"请检查该栏和快捷栏的空位、锁定格及叠加上限"
                        :"请检查该栏空位、锁定格及叠加上限");
                    return null;
                }
                if(gear!=null)
                {
                    if(!placed.IsNew || !(crafts??=new()).TryAdd(placed.Slot,gear))return null;
                }
                bagChanged=true;
            }
        }
        issue=(0,0,"背包变动未能保存，请稍后重试");
        if(bagChanged)
        {
            var next=WriteReceivedItems(row,state,inv);
            if(next==null || CrossedBagExpiry(row,bagStarted,inv))return null;
            state=next;
        }
        if(gold>0)
        {
            if(gold>int.MaxValue-GetGold(row)){issue=(0,0,"入包后金币余额会超过上限");return null;}
            state=WithGold(state,GetGold(row)+(int)gold);
            if(GetGold(row with {StateJson=state})!=GetGold(row)+gold)return null;
        }
        var root=JsonNode.Parse(state)!.AsObject();
        if(crafts!=null)
        {
            var craft=(root["equipment_craft"]??=new JsonObject()).AsObject();
            foreach(var (slot,gear) in crafts)
            {
                var key=slot.ToString();
                var saved=gear;
                if(craft[key]?.Deserialize<CraftState>() is {} generated)
                {
                    if(generated.Item!=gear.Item)return null;
                    saved=generated with {Type=gear.Type,Upgrade=gear.Upgrade,Forge=gear.Forge};
                }
                craft[key]=JsonSerializer.SerializeToNode(saved);
            }
        }
        if(stones!=null)root["talisman_inventory"]=JsonSerializer.SerializeToNode(stones);
        return root;
    }
}
