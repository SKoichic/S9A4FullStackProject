#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Outfit = (int Slot, long ItemId, int Period, long PurchasedAt, long Count, int Ability);

namespace FreshRoot;

public sealed partial class CharStore
{
    internal sealed record AvatarCraftChange(CharRow Row,int ToolSlot,long Tool,long Left,
        int[] Slots,Outfit Product,Outfit? Bonus);

    internal CharRow? TransformCloneWeapon(CharRow row,int toolSlot,int slot,uint source,uint product,byte option)
    {
        const uint tool=AvatarCraftCatalog.WeaponTransformer;
        if (PostgresUp || slot<0 || slot>LastAvatarSlot(row) || option>3 ||
            !AvatarCraftCatalog.CloneWeapon(source) || !AvatarCraftCatalog.WeaponCloneChoice(row.Job,product) ||
            !CloneAppearance(source) || !CloneAppearance(product) ||
            AvatarWornSlot(source)!=10 || AvatarWornSlot(product)!=10 ||
            !AllowedBagPosition(row,tool,toolSlot) || !AvatarOptionRules.CanWear(row,product,option)) return null;

        var began=DateTimeOffset.UtcNow;
        var outfits=GetAvatarInventory(row);
        if (!AvatarRowsIntact(row,"avatar_inventory",outfits.Count,6) ||
            outfits.Select(x=>x.Slot).Distinct().Count()!=outfits.Count) return null;
        int at=outfits.FindIndex(x=>x.Slot==slot);
        if (at<0) return null;
        var old=outfits[at];
        if (old.ItemId!=source || old.Count!=1 || old.Ability is <0 or >3 ||
            source==product && old.Ability==option ||
            AvatarCraftRemaining(old,began.ToUnixTimeSeconds())<0 || AvatarTints(row).ContainsKey(slot) ||
            !SkinRecord(row,slot,out var gems) || SkillSwitchCN.Read(row) is not {} registration) return null;
        var root=PrepareBagRemoval(row,[(0u,toolSlot,(long)tool,1L)],out var bag);
        if (root==null || AvatarCraftLocked(root,slot) || root["avatar_emblems"]!=null ||
            root["avatar_sockets"]!=null || root["avatar_inventory"] is not JsonArray data ||
            data[at] is not JsonArray cell || cell[0]?.GetValue<int>()!=slot ||
            cell[1]?.GetValue<long>()!=source) return null;
        // A transform mutates the selected instance, including the two M
        // sockets. Retain its expiration and purchase time; change only
        // the template and the chosen native stat.
        cell[1]=(long)product;
        cell[5]=(int)option;
        if (gems!=null)
        {
            if (gems.Item!=source || root[SkinSocketKey] is not JsonObject records ||
                records[slot.ToString()] is not JsonObject pair) return null;
            pair[nameof(SkinGems.Item)]=(long)product;
        }
        var state=WriteDebitedInventory(row,root,bag,began);
        if (state==null) return null;
        bool Refers(SkillSwitchCN.Part p)=>p.Target==10 && p.List==1 && p.Slot==slot &&
            p.Item==source && p.Period==old.Period && p.Mark==old.PurchasedAt && p.Ability==old.Ability;
        if (registration.Parts.Any(Refers))
            state=SkillSwitchCN.Write(state,registration with {Parts=registration.Parts.Select(p=>
                Refers(p) ? p with {Item=product,Ability=option} : p).ToArray()});
        var check=row with {StateJson=state};
        outfits[at]=(slot,product,old.Period,old.PurchasedAt,1,option);
        if (!GetAvatarInventory(check).SequenceEqual(outfits) ||
            AvatarCraftRemaining(outfits[at],DateTimeOffset.UtcNow.ToUnixTimeSeconds())<0 ||
            !SkinRecord(check,slot,out var retained) ||
            (gems==null ? retained!=null : retained!=(gems with {Item=product}))) return null;
        return CommitCharacterState(row,state);
    }

    private const string UniqueGaugeKey="unique_avatar_gauge";
    internal sealed record UniqueAvatarChange(CharRow Row,int[] Slots,bool Made,uint Item,int OptionOrCount);

    internal static int UniqueAvatarGauge(CharRow row)
    {
        var state=ReadState(row.StateJson).RootElement;
        if (!state.TryGetProperty(UniqueGaugeKey,out var gauge)) return 0;
        return gauge.ValueKind==System.Text.Json.JsonValueKind.Number &&
            gauge.TryGetInt32(out int n) && n is >=0 and <=AvatarCraftCatalog.FullGauge ? n : -1;
    }

    // Reserve space for every possible failure before attempting an upgrade.
    // A full reward tab cannot turn a charged failure into a free retry.
    private static bool UniqueRewardSpace(CharRow row,List<(int Slot,long ItemId,long Count)> bag,bool avatars)
    {
        if (!avatars) return PlaceInBag(row,new(bag),AvatarCraftCatalog.MysticFragment,10,out _);
        JsonObject? snapshot=null;
        foreach (uint id in AvatarCraftCatalog.FailEmblems)
            if (!PlaceInBagCore(row,new(bag),id,6,out _,ref snapshot,emblem:true)) return false;
        return true;
    }

    internal UniqueAvatarChange? MakeUniqueAvatar(CharRow row,int mode,int crystal,int a,int b,
        int target,uint preview,int option,int season)
    {
        if (PostgresUp || mode is <0 or >2 || option is <0 or >ushort.MaxValue ||
            (mode==0 && (a!=0 || b!=0)) || (mode==1 && crystal!=-1) ||
            (mode==2 && target!=0)) return null;
        bool compound=mode==2, advanced=mode==1;
        int[] slots=mode switch { 0=>[target],1=>[target,a,b],_=>[a,b] };
        int last=LastAvatarSlot(row);
        if (slots.Distinct().Count()!=slots.Length || slots.Any(x=>x<0 || x>last)) return null;

        var started=DateTimeOffset.UtcNow;
        int gauge=UniqueAvatarGauge(row);
        if (gauge<0) return null;
        var avatars=GetAvatarInventory(row);
        if (!AvatarRowsIntact(row,"avatar_inventory",avatars.Count,6) ||
            avatars.Select(x=>x.Slot).Distinct().Count()!=avatars.Count) return null;
        var selected=slots.Select(slot=>avatars.FirstOrDefault(x=>x.Slot==slot)).ToArray();
        if (selected.Any(x=>x.ItemId<=0 || x.Period!=3 || x.Count!=1 ||
            x.Ability is <0 or >ushort.MaxValue || MayRewardsCN.PandaOutfit(x.ItemId))) return null;
        uint product=AvatarCraftCatalog.UniqueOutput(row.Job,season,selected[0].ItemId,
            compound ? selected[1].ItemId : 0);
        if (product==0 || product!=preview ||
            AvatarCraftCatalog.Find(row.Job,product) is not { Grade:4 } style ||
            !AvatarChangeCN.Allowed(row,490706391,product,option,out _)) return null;
        if (advanced && selected.Skip(1).Any(x=>
            AvatarServices.Material(row.Job,x.ItemId) is not { Grade:2,Combinable:true })) return null;

        var bag=GetInventory(row);
        if (bag.Select(x=>x.Slot).Distinct().Count()!=bag.Count) return null;
        JsonObject? root;
        if (advanced) root=JsonNode.Parse(row.StateJson)!.AsObject();
        else
        {
            if (!PalaceSource(row,crystal,AvatarCraftCatalog.Mystic)) return null;
            root=PrepareBagRemoval(row,[(0u,crystal,(long)AvatarCraftCatalog.Mystic,compound ? 12L : 1L)],out bag);
        }
        if (root==null || root["avatar_emblems"]!=null || root["avatar_sockets"]!=null ||
            CopiedStyles(row).Values.Any(x=>slots.Contains(x.BagSlot))) return null;
        var tints=AvatarTints(row);
        foreach (var x in selected)
        {
            if (AvatarCraftLocked(root,x.Slot) || !SkinRecord(row,x.Slot,out var gems) || gems!=null ||
                !AvatarOptionRules.CanWear(row,x.ItemId,x.Ability)) return null;
            if (tints.TryGetValue(x.Slot,out var tint) && (tint==null || tint.Item!=x.ItemId ||
                tint.Period!=x.Period || tint.Started!=x.PurchasedAt)) return null;
        }
        var registration=SkillSwitchCN.Read(row);
        if (registration==null || !compound && !UniqueRewardSpace(row,bag,advanced)) return null;

        // The dialog checks the *existing* gauge before sending C1787.
        // Both upgrade methods gain one point per attempt, including a win.
        // Only the next try after filling all four points gets the 10% rate.
        bool full=gauge==AvatarCraftCatalog.FullGauge;
        bool made=compound || RandomNumberGenerator.GetInt32(100)<(full ? 10 : 5);
        if (!compound) root[UniqueGaugeKey]=full ? 0 : gauge+1;
        long now=started.ToUnixTimeSeconds();
        uint result=product;
        int value=option;
        int[] changed=made ? slots : slots.Skip(1).ToArray();
        // A failed upgrade preserves the rare instance, its chosen option,
        // original purchase mark, dye and matching switch registration.
        if (!made)
        {
            (result,value)=AvatarCraftCatalog.UniqueCompensation(advanced);
            if (!PlaceInBag(row,bag,result,value,out _,emblem:advanced)) return null;
        }
        avatars.RemoveAll(x=>changed.Contains(x.Slot));
        foreach (int slot in changed) tints.Remove(slot);
        if (made) avatars.Add((slots[0],product,3,now,1,option));

        var state=WriteReceivedItems(row,root.ToJsonString(),bag);
        if (state==null) return null;
        if (changed.Length>0)
        {
            state=WithAvatarInventory(PersistAvatarCapacity(state,last),avatars);
            state=WriteTints(state,tints);
            if (registration.Parts.Length>0)
            {
                var parts=new List<SkillSwitchCN.Part>();
                foreach (var p in registration.Parts)
                {
                    if (p.List!=1 || !changed.Contains((int)p.Slot)) { parts.Add(p); continue; }
                    int index=Array.IndexOf(slots,(int)p.Slot);
                    var original=selected[index];
                    if (p.Item!=original.ItemId || p.Mark!=original.PurchasedAt ||
                        p.Period!=original.Period || p.Ability!=original.Ability) return null;
                    // Never transfer the BUFF setting of a spent advanced piece.
                    if (made && (index==0 || compound) && p.Target==style.Part)
                        parts.Add(p with {Slot=(ushort)slots[0],Item=product,Mark=now,Period=3,Ability=option});
                }
                state=SkillSwitchCN.Write(state,registration with {Parts=parts.ToArray()});
            }
        }
        var after=row with {StateJson=state};
        if (!GetAvatarInventory(after).OrderBy(x=>x.Slot).SequenceEqual(avatars.OrderBy(x=>x.Slot)) ||
            UniqueAvatarGauge(after)!=(compound ? gauge : full ? 0 : gauge+1) ||
            CrossedBagExpiry(row,started,bag)) return null;
        var saved=CommitWithPassFact(row,41,compound ? 1 : 0,()=>CommitCharacterState(row,state));
        return saved==null ? null : new(saved,changed,made,result,value);
    }

    private static bool AvatarCraftLocked(JsonObject root,int slot) =>
        root["avatar_locks"] != null &&
        (root["avatar_locks"] is not JsonObject locks || locks.ContainsKey(slot.ToString()));

    private static long AvatarCraftRemaining(Outfit item,long now)
    {
        if (item.Period == 3) return 0;
        if (item.Period is not (1 or 2) || item.PurchasedAt<=0 || item.PurchasedAt>uint.MaxValue) return -1;
        long left=item.PurchasedAt+(item.Period==1 ? 7L : 30L)*86400-now;
        return left>0 && left<=int.MaxValue && now+left<uint.MaxValue ? left : -1;
    }

    // All three original dialogs use this transaction. Worn pieces must
    // be removed first. Use the selected slots only.
    internal AvatarCraftChange? CraftAvatar(CharRow row,int toolSlot,long toolItem,int[] slots,
        long[] items,int part,long outputItem,int ability,out string error)
    {
        error="物品、数量或位置有变动，请刷新后重新选择。";
        var tool=AvatarCraftCatalog.Tool(toolItem);
        if (tool==null || slots.Length!=tool.Need || slots.Length!=items.Length ||
            slots.Distinct().Count()!=slots.Length || !AllowedBagPosition(row,toolItem,toolSlot) ||
            toolSlot is <3 or >ushort.MaxValue) return null;

        var started=DateTimeOffset.UtcNow;
        var source=GetInventory(row).FirstOrDefault(i=>i.Slot==toolSlot);
        if (source.ItemId!=toolItem || source.Count is <=0 or >uint.MaxValue) return null;
        // PrepareBagRemoval validates inventory locks, duplicates, and the
        // exact item. It only edits a detached snapshot, never the save.
        var root=PrepareBagRemoval(row,new[] {(0u,toolSlot,toolItem,1L)},out var bag);
        if (root==null) { error="合成器或升级券已锁定、已过期或无法使用。";return null; }
        int last=LastAvatarSlot(row);
        var avatars=GetAvatarInventory(row);
        if (avatars.Select(i=>i.Slot).Distinct().Count()!=avatars.Count ||
            root["avatar_inventory"] is not JsonArray original || original.Count!=avatars.Count) return null;
        var tints=AvatarTints(row);
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var inputs=new List<(Outfit Item,AvatarCraftCatalog.Entry Entry)>();
        long remaining=0;
        for(int i=0;i<slots.Length;i++)
        {
            int slot=slots[i];
            var selected=avatars.FirstOrDefault(v=>v.Slot==slot);
            if (MayRewardsCN.PandaOutfit(selected.ItemId))
            { error="胖萌熊猫装扮和美味竹子武器装扮不能合成。";return null; }
            if (slot<0 || slot>last || selected.ItemId!=items[i] || selected.Count!=1 ||
                (ForestAvatarCards.Source(toolItem,row.Job,selected.ItemId) ??
                    (tool.Need>1 ? AvatarServices.Material(row.Job,selected.ItemId) : null)) is not {} entry ||
                selected.Ability is <0 or >ushort.MaxValue) return null;
            if (AvatarCraftLocked(root,slot))
            { error="选中的装扮已锁定。";return null; }
            if (tints.TryGetValue(slot,out var tint) && (tint==null || tint.Item!=selected.ItemId ||
                tint.Period!=selected.Period || tint.Started!=selected.PurchasedAt))
            { error="选中装扮与染色记录不一致，已保留所有物品。";return null; }
            long duration=AvatarCraftRemaining(selected,now);
            if (duration<0) { error="装扮已过期。";return null; }
            if (tool.Need!=2 && duration!=0)
            { error="此道具只能选择永久装扮。";return null; }
            if (i>0 && (duration==0)!=(remaining==0))
            { error="有期限和永久装扮不能混合合成。";return null; }
            remaining+=duration;
            inputs.Add((selected,entry));
        }
        if (remaining>int.MaxValue || now+remaining>=uint.MaxValue)
        { error="两件装扮的剩余时间之和超出可保存范围。";return null; }

        long result;
        long bonus=0;
        var first=inputs[0];
        if (tool.Need==1)
        {
            int grade=tool.Kind is "uniqueClone" or "uniqueRestyle" ? 4 : 3;
            int productGrade=tool.Kind=="beastUpgrade" ? 4 : grade;
            // Combinable is only set on grades 1 and 2 for two-piece recipes.
            // Rare clone cards whitelist individual inputs and products below.
            part=first.Entry.Part;
            result=ForestAvatarCards.Supported(toolItem)
                ? ForestAvatarCards.Product(toolItem,first.Item.ItemId) : first.Entry.CloneItem;
            ability=first.Item.Ability;
            if (first.Entry.Grade!=grade || result==0 || AvatarCraftCatalog.Find(row.Job,result)?.Grade!=productGrade)
            { error="这张升级券不能转换所选款式。";return null; }
        }
        else
        {
            if (inputs.Any(v=>!v.Entry.Combinable))
            { error="材料必须是本职业可合成的普通或高级装扮。";return null; }
            if (tool.Need==2)
            {
                part=first.Entry.Part;
                if (part!=inputs[1].Entry.Part)
                { error="两件装扮的部位必须相同。";return null; }
            }
            else if (inputs.Any(v=>v.Entry.Grade!=tool.MaterialGrade))
            { error=tool.MaterialGrade==1 ? "此合成器只能使用普通装扮。" : "此合成器只能使用高级装扮。";return null; }
            if (AvatarCraftCatalog.For(row.Job,part) is not {} recipe)
            { error="请选择目标部位。";return null; }
            var choices=tool.Need==2 ? recipe.Standard : recipe.Abilities;
            if (ability==-1 && choices.Length>0) ability=choices[0];
            // The 112 eligible rare belt rows also list 6 (STR) and 7 (VIT).
            // These two entries are absent from the advanced-material sample.
            bool belt=tool.Need>=4 && part==7 && ability is 6 or 7;
            if (!belt && !choices.Contains(ability))
            { error="该款式不能选择这个属性。";return null; }
            if (tool.Need!=2)
            {
                result=AvatarCraftCatalog.AbsoluteOutput(toolItem,row.Job,part);
                if (result==0 || outputItem!=0 && outputItem!=result) return null;
            }
            else
            {
                if (outputItem!=0 && !recipe.Advanced.Any(v=>v.Item==outputItem))
                { error="请选择本职业、同部位的高级款式或随机款式。";return null; }
                result=outputItem!=0 ? outputItem : AvatarCraftCatalog.Draw(recipe.Advanced) ?? 0;
                int upper=inputs.Count(v=>v.Entry.Grade==2);
                int chance=AvatarCraftCatalog.RareChance(recipe,toolItem,upper);
                if (RandomNumberGenerator.GetInt32(10000)<chance)
                {
                    if (AvatarCraftCatalog.Draw(recipe.Rare) is not {} extra) return null;
                    bonus=extra;
                }
            }
        }

        bool Fits(long item,int grade) => AvatarCraftCatalog.Find(row.Job,item) is {} target &&
            target.Part==part && target.Grade==grade && FixedPackageAvatars.SkillFits(row.Job,item,ability) &&
            AvatarOptionRules.CanWear(row,item,ability);
        int requiredGrade=tool.Kind=="beastUpgrade" ? 4 : tool.Need==1 ? first.Entry.Grade : tool.Need==2 ? 2 : 3;
        if (!Fits(result,requiredGrade) ||
            bonus!=0 && !Fits(bonus,3))
        { error="本职业没有对应的装扮或属性，已保留所有材料。";return null; }

        // All products occupy the now-free input positions. Even a full
        // bag can receive the base item and bonus in a two-piece recipe.
        // Model 2 is serialized everywhere as start + 30 days. Store its
        // equivalent origin so the end instant is exactly now + sum(left).
        int period=remaining==0 ? 3 : 2;
        long start=remaining==0 ? now : now+remaining-30L*86400;
        Outfit product=(slots[0],result,period,start,1,ability);
        Outfit? extraItem=bonus==0 ? null : (slots[1],bonus,period,start,1,ability);
        avatars.RemoveAll(i=>slots.Contains(i.Slot));
        foreach(int slot in slots) tints.Remove(slot);
        avatars.Add(product);
        if (extraItem is {} gift) avatars.Add(gift);
        var next=WriteReceivedItems(row,root.ToJsonString(),bag);
        if (next==null) return null;
        string state=WithAvatarInventory(PersistAvatarCapacity(next,last),avatars);
        state=WriteTints(state,tints);
        if (tool.Need==1 && part is >=0 and <8 && SkillSwitchCN.Has(row) &&
            AvatarWornSlot(first.Item.ItemId)==part &&
            AvatarOptionRules.CanWear(row,first.Item.ItemId,first.Item.Ability))
        {
            var registration=SkillSwitchCN.Read(row);
            if (registration==null)
            { error="BUFF 强化登记已变化，请重新打开窗口。";return null; }
            // Only retarget this precise registered appearance. A stale
            // reference to a different occupant of the slot is not a match.
            bool Matches(SkillSwitchCN.Part p)=>p.Target==part && p.List==1 && p.Slot==first.Item.Slot &&
                p.Item==first.Item.ItemId && p.Mark==first.Item.PurchasedAt &&
                p.Period==first.Item.Period && p.Ability==first.Item.Ability;
            if (registration.Parts.Any(Matches))
                state=SkillSwitchCN.Write(state,registration with {Parts=registration.Parts.Select(p=>
                    Matches(p) ? p with {Item=product.ItemId,Mark=product.PurchasedAt,
                        Period=product.Period,Ability=product.Ability} : p).ToArray()});
        }
        if (!GetAvatarInventory(row with {StateJson=state}).OrderBy(v=>v.Slot)
            .SequenceEqual(avatars.OrderBy(v=>v.Slot))) return null;
        // Verify the original tool as well as the remaining inventory. The
        // only copy may have disappeared from the staged bag before expiry.
        if (CrossedBagExpiry(row,started,bag) ||
            CrossedBagExpiry(row,started,[(toolSlot,toolItem,source.Count)])) return null;
        // 只有实际合成多件装扮才计数。单件升级券不算装扮合成。
        var saved=CommitWithPassFact(row,41,slots.Length>=2 ? 1 : 0,()=>CommitCharacterState(row,state));
        if (saved==null) { error="角色物品状态已改变，请刷新后再操作。";return null; }
        error="";
        return new(saved,toolSlot,toolItem,source.Count-1,slots,product,extraItem);
    }
}
