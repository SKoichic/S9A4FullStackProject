using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bag = System.Collections.Generic.List<(int Slot,long ItemId,long Count)>;

namespace FreshRoot;

public sealed partial class CharStore
{
    private const int PieceSetting = -1140;
    private static bool EpicLocked(JsonObject root,int slot) =>
        new[]{"sort_lock","equipment_lock","inventory_locks"}.Any(k =>
            root[k]!=null && (root[k] is not JsonObject map || map.ContainsKey(slot.ToString())));

    private static bool EpicSpend(JsonObject root,Bag bag,int slot,long item,int amount)
    {
        if (amount<=0 || slot<3 || slot>374 || EpicLocked(root,slot) ||
            bag.Count(x=>x.Slot==slot)!=1 || !ConsumeCraft(bag,slot,item,amount)) return false;
        if (!bag.Any(i=>i.Slot==slot))
            foreach (var key in new[]{"durability","equipment_craft","unsealed","change_ability"})
                (root[key] as JsonObject)?.Remove(slot.ToString());
        return true;
    }

    private static string EpicOutput(CharRow row,JsonObject root,Bag bag,long item,int qty,bool gear)
    {
        if (item!=0)
        {
            var range=gear ? (Start:9,End:64) : CategoryRange(item);
            int end=Math.Min(range.End,range.Start+23+GetExpansionExtraSlots(row));
            int index=gear ? -1 : bag.FindIndex(i=>i.ItemId==item && !EpicLocked(root,i.Slot));
            if(index>=0)
            {
                var old=bag[index];
                if(old.Count>int.MaxValue-qty)return null;
                bag[index]=(old.Slot,item,old.Count+qty);
            }
            else
            {
                int slot=FirstFreeSlot(bag.Select(i=>i.Slot).ToHashSet(),range.Start,end);
                if(slot<0 || EpicLocked(root,slot))return null;
                bag.Add((slot,item,qty));
                if(gear)
                {
                    foreach(var key in new[]{"durability","unsealed","change_ability"})
                        (root[key] as JsonObject)?.Remove(slot.ToString());
                    var attrs=root["equipment_craft"]??=new JsonObject();
                    attrs[slot.ToString()]=JsonSerializer.SerializeToNode(new CraftState(item,Quality:DungeonRewards.NewQuality()));
                    int max=RepairCatalog.MaxDurability((int)item);
                    if(max>0)(root["durability"]??=new JsonObject())[slot.ToString()]=max;
                }
            }
        }
        return WithInventory(root.ToJsonString(),bag);
    }


    public Dictionary<uint,int> EpicPieces(string account)
    {
        lock(_gate)return new(_file.EpicPieces.GetValueOrDefault(account)??new Dictionary<uint,int>());
    }

    // A disassembly may update an unrelated shop owner as well as the customer's account.
    private CharRow CommitPieces(CharRow row,string state,Dictionary<uint,int> delta,CharRow owner=null,CharRow vendor=null)
    {
        if(state==null || state==row.StateJson || delta.Count==0)return null;
        var updated=row with {StateJson=EnsureMythOptions(state)};
        var pairs=new List<(CharRow Before,CharRow After)>{(row,updated)};
        if(owner!=null)pairs.Add((owner,vendor));
        bool Adjust(Dictionary<uint,int> pieces)
        {
            foreach(var (key,change) in delta)
            {
                long total=(long)pieces.GetValueOrDefault(key)+change;
                if(key==0 || total<0 || total>int.MaxValue)return false;
                if(total==0)pieces.Remove(key);else pieces[key]=(int)total;
            }
            return true;
        }
                    lock(_gate)
            {
                var slots=pairs.Select(p=>_file.Characters.FindIndex(c=>c.Id==p.Before.Id &&
                    c.AccountId==p.Before.AccountId && c.StateJson==p.Before.StateJson)).ToArray();
                if(slots.Any(i=>i<0))return null;
                var old=_file.EpicPieces.GetValueOrDefault(row.AccountId);
                var next=EpicPieces(row.AccountId);
                if(!Adjust(next))return null;
                _file.EpicPieces[row.AccountId]=next;
                for(int i=0;i<slots.Length;i++)_file.Characters[slots[i]]=pairs[i].After;
                if(WriteStoreFileAtomicLocked())return updated;
                for(int i=0;i<slots.Length;i++)_file.Characters[slots[i]]=pairs[i].Before;
                if(old==null)_file.EpicPieces.Remove(row.AccountId);else _file.EpicPieces[row.AccountId]=old;
                return null;
            }
        
    }

}
