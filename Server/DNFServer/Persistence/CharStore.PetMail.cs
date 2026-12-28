#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FreshRoot;

public sealed partial class CharStore
{
    // The creature template (including actual creature eggs) is type 26.
    // Pet equipment and food have no 5-byte N97 prefix.
    internal static bool MailCreature(long id) => id is >0 and <=uint.MaxValue &&
        !GiftCatalog.IsCreatureArtifact(id) && !GiftCatalog.IsCreatureConsumable(id) && GiftCatalog.IsCreature(id);

    internal static bool MailPetSlot(long id) => id is >0 and <=uint.MaxValue &&
        (GiftCatalog.IsCreatureArtifact(id) || GiftCatalog.IsCreatureConsumable(id) || MailCreature(id));

    private static string? AddPetMail(CharRow row,long item,int count)
    {
        if (!MailPetSlot(item) || count<1) return null;
        try
        {
            var pets=PetInventory.Read(row);
            var used=pets.Select(p=>p.Slot).ToHashSet();
            if (used.Count!=pets.Count) return null;
            uint id=(uint)item;
            if (GiftCatalog.IsCreatureConsumable(item))
            {
                int i=pets.FindIndex(p=>PetInventory.IsFoodSlot(p.Slot) && p.Item==id);
                if (i>=0)
                {
                    var old=pets[i];
                    if ((long)old.Serial+count>int.MaxValue) return null;
                    pets[i]=old with{Serial=old.Serial+(uint)count};
                }
                else
                {
                    int slot=FirstFreeSlot(used,216,271);
                    if (slot<0) return null;
                    pets.Add(new PetItem(slot,id,(uint)count));
                }
            }
            else
            {
                bool creature=MailCreature(item);
                var (first,last)=creature?(0,159):(160,215);
                if (count>last-first+1) return null;
                uint serial=pets.Where(p=>PetInventory.IsCreatureSlot(p.Slot))
                    .Select(p=>p.Serial).DefaultIfEmpty(0u).Max();
                for(int i=0;i<count;i++)
                {
                    int slot=FirstFreeSlot(used,first,last);
                    if (slot<0 || (creature && serial==uint.MaxValue)) return null;
                    used.Add(slot);
                    pets.Add(creature ? PetProgress.New(slot,id,++serial) : new PetItem(slot,id,1u));
                }
            }
            return PetInventory.Write(row.StateJson,pets);
        }
        catch (InvalidDataException) { return null; }
        catch (JsonException) { return null; }
    }
}
