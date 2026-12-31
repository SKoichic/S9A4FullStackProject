#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace FreshRoot;

public sealed partial class CharStore
{
    // string/etc.chn.str guide_book_page_09: every character on the same
    // server shares all small crystals and souls. Only warehouse slots take
    // part; a legacy material-tab gold cube remains at its original address.
    internal static int AccountCubesCubeCount => CubeItems.Length;

    // B3 账号材料映射（StorageSessionB3Direct.AccountMaterialKind）用的固定物品表。
    internal static int[] AccountCubeItemIds => CubeItems;

    private static readonly int[] CubeItems =
        [3033,3034,3035,3036,3037,GoldCube,10100115,10100116,10099773,10099774,10099775,10158124];
    private const int FirstCubeSlot=363;

    private static long[] CubeView(CharRow row)
    {
        var amounts=new long[CubeItems.Length];
        foreach (var (slot,id,count) in ReadInventoryRows(row, warehouseOnly:true))
        {
            int index=slot-FirstCubeSlot;
            if ((uint)index<amounts.Length && CubeItems[index]==id && count>0)
                amounts[index]=checked(amounts[index]+count);
        }
        return amounts;
    }

    private static CharRow WithAccountCubes(CharRow row,long[] balances)
    {
        long[] view=CubeView(row);
        if (view.SequenceEqual(balances)) return row;
        // Update only the fixed slots. Running the general inventory writer
        // for an offline role could also stamp unrelated time-limited items.
        var root=JsonNode.Parse(row.StateJson)!.AsObject();
        var bag=(root["inventory"]??=new JsonArray()).AsArray();
        for (int i=bag.Count-1;i>=0;i--)
        {
            if (bag[i] is not JsonArray entry || entry.Count<3) continue;
            int slot=entry[0]?.GetValue<int>()??-1;
            int address=FixedCubeSlot(entry[1]?.GetValue<long>()??0);
            // GetInventory already projects older soul stacks onto 369..374.
            if (address>=FirstCubeSlot && (address==slot || address>=369))
                bag.RemoveAt(i);
            else if (slot>=FirstCubeSlot && slot<FirstCubeSlot+balances.Length &&
                balances[slot-FirstCubeSlot]!=0)
                throw new InvalidDataException("晶块或灵魂仓库位置被其他物品占用。");
        }
        for (int i=0;i<balances.Length;i++)
            if (balances[i]>0)
                bag.Add(new JsonArray(FirstCubeSlot+i,CubeItems[i],balances[i]));
        var result=row with {StateJson=root.ToJsonString()};
        if (!CubeView(result).SequenceEqual(balances))
            throw new InvalidDataException("晶块或灵魂仓库数量未同步。");
        return result;
    }

    private static void PrepareAccountCubes(FileDb db)
    {
        db.AccountCubes??=new();
        foreach (var group in db.Characters.GroupBy(c=>c.AccountId))
        {
            // Before the account ledger exists, role stacks are independent.
            // The persisted key, including a zero balance, prevents ever
            // counting the same warehouse once per role on a later login.
            if (db.AccountCubes.TryGetValue(group.Key,out var saved))
            {
                if (saved==null || saved.Length!=CubeItems.Length || saved.Any(x=>x<0))
                    throw new InvalidDataException("晶块或灵魂仓库记录不完整。");
                continue;
            }
            var totals=new long[CubeItems.Length];
            // 旧版以 AccountFixedItems 保存同一批账号存量（已镜像到每个角色）。
            // 存在该栏位时直接继承，避免把已镜像的数量再加总一次；没有旧栏位
            // 的存档才依各角色仓库存量首次加总。
            if (db.AccountFixedItems!=null &&
                db.AccountFixedItems.TryGetValue(group.Key,out var legacy) &&
                legacy!=null && legacy.Length==CubeItems.Length)
            {
                for (int i=0;i<totals.Length;i++)
                {
                    if (legacy[i]<0) throw new InvalidDataException("晶块或灵魂仓库记录不完整。");
                    totals[i]=legacy[i];
                }
            }
            else
            {
                foreach (var role in group)
                {
                    var view=CubeView(role);
                    for (int i=0;i<totals.Length;i++) totals[i]=checked(totals[i]+view[i]);
                }
            }
            db.AccountCubes[group.Key]=totals;
        }
        for (int i=0;i<db.Characters.Count;i++)
        {
            var row=db.Characters[i];
            db.Characters[i]=WithAccountCubes(row,db.AccountCubes[row.AccountId]);
        }
    }

    private void StageAccountCubes(FileDb next)
    {
        if (ReferenceEquals(next.Characters,_file.Characters)) return;
        Dictionary<string,long[]>? changed=null;
        for (int i=0;i<next.Characters.Count;i++)
        {
            var row=next.Characters[i];
            var old=i<_file.Characters.Count?_file.Characters[i]:null;
            if (ReferenceEquals(row,old)) continue;
            if (old?.Id!=row.Id)
            {
                // Only a shifted or new row needs a lookup. Preserve the first match.
                old=null;
                foreach (var previous in _file.Characters)
                {
                    if (previous.Id!=row.Id) continue;
                    old=previous;
                    break;
                }
            }
            // Creating or deleting a character neither pays nor resets the
            // warehouse. New characters inherit a view before they are added.
            if (old==null || old.StateJson==row.StateJson) continue;
            var before=CubeView(old);
            var after=CubeView(row);
            if (before.SequenceEqual(after)) continue;
            changed??=new();
            if (!changed.TryGetValue(row.AccountId,out var balance))
                changed[row.AccountId]=balance=_file.AccountCubes.GetValueOrDefault(row.AccountId)?.ToArray()
                    ??new long[CubeItems.Length];
            for (int j=0;j<balance.Length;j++)
            {
                long count=checked(balance[j]+(after[j]-before[j]));
                if (count<0 || count>int.MaxValue && count>balance[j])
                    throw new InvalidDataException("晶块或灵魂仓库余额超出范围。");
                balance[j]=count;
            }
        }
        if (changed==null) return;
        // Copy-on-write, as for AccountCera. A failed save cannot mutate the
        // previous warehouse or any of the other roles' inventory snapshots.
        next.AccountCubes=new(_file.AccountCubes);
        foreach (var (account,balance) in changed) next.AccountCubes[account]=balance;
        for (int i=0;i<next.Characters.Count;i++)
        {
            var row=next.Characters[i];
            if (changed.TryGetValue(row.AccountId,out var balance))
                next.Characters[i]=WithAccountCubes(row,balance);
        }
    }
}
