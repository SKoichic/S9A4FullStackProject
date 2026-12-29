#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FreshRoot;

// C1787 神器装扮沿用本仓库 GameServer.AvatarCompound.cs 的实现；其余装扮原生表单与 C1950 武器克隆对齐 1.3。

public sealed partial class GameServer
{
    // C1950 mode 2, only the active perfect converter. The two older
    // random forms and their 2022 event versions cannot select a product.
    private async Task HandleWeaponCloneAsync(Stream stream,GameSession s,byte[] body)
    {
        var before=s.Selected;
        CharRow? saved=null;
        int slot=-1;
        if (body.Length==36 && BitConverter.ToUInt32(body,13)==2 && body[17]==0 &&
            BitConverter.ToUInt32(body,20)==AvatarCraftCatalog.WeaponTransformer &&
            body[29]==1 && before!=null && !GoodsReplay(s,before.Id,1950,body))
        {
            int tool=BitConverter.ToUInt16(body,18);
            slot=BitConverter.ToUInt16(body,30);
            if (PortableEquipmentReady(s,AvatarCraftCatalog.WeaponTransformer,tool))
                saved=_store.TransformCloneWeapon(before,tool,slot,BitConverter.ToUInt32(body,32),
                    BitConverter.ToUInt32(body,25),body[24]);
        }
        if (saved==null)
        {
            await SendAsync(stream,s,1,1950,Packets.Fail(20),"weapon-avatar-denied1950");
            return;
        }
        GoodsReplay(s,saved.Id,1950,body,true);
        ApplyTicketRow(s,saved);
        // The result window immediately fetches the existing avatar by
        // slot (002179E6..00217A0A). Synchronize its options and emblems first.
        await SendCraftChangesAsync(stream,s,before!);
        var item=CharStore.GetAvatarInventory(saved).Single(a=>a.Slot==slot);
        await SendAsync(stream,s,0,14,Packets.UpdateAvatar14(slot,item.ItemId,item.Period,
            item.PurchasedAt,item.Ability,DateTimeOffset.UtcNow.ToUnixTimeSeconds()),"weapon-avatar-update14");
        var ack=new byte[7];
        ack[0]=1;
        BitConverter.GetBytes((ushort)slot).CopyTo(ack,1);
        BitConverter.GetBytes((uint)item.ItemId).CopyTo(ack,3);
        await SendAsync(stream,s,1,1950,ack,"weapon-avatar-result1950");
        if (SkillSwitchCN.Has(before)) await SendSwitchInventoryAsync(stream,s,"weapon-avatar-switch1361");
    }

    // N1929 sets the existing four-segment meter. It does not open the form.
    private async Task SendUniqueAvatarGaugeAsync(Stream stream,GameSession s)
    {
        if (s.Selected is not {} row || !CurrentPlayer(s)) return;
        int gauge=CharStore.UniqueAvatarGauge(row);
        if (gauge>=0)
            await SendAsync(stream,s,0,1929,BitConverter.GetBytes(gauge),"unique-avatar-gauge1929");
    }

    // prefix. Only the counted rows are initialized. Never use trailing
    // bytes as more inputs or let a selected id replace the recipe output.
    private async Task HandleAbsoluteAvatarFormAsync(Stream stream,GameSession s,byte[] body)
    {
        CharStore.AvatarCraftChange? change=null;
        if (body.Length==144 && body[15]==0 && CurrentPlayer(s) && s.Selected is {} row &&
            !GoodsReplay(s,row.Id,1113,body))
        {
            int source=BitConverter.ToUInt16(body,13);
            long tool=CharStore.GetInventory(row).FirstOrDefault(i=>i.Slot==source).ItemId;
            long output=BitConverter.ToUInt32(body,16);
            int ability=BitConverter.ToUInt16(body,20);
            int count=BitConverter.ToUInt16(body,22);
            if (count is 4 or 8 && AvatarCraftCatalog.Tool(tool)?.Need==count &&
                AvatarCraftCatalog.Find(row.Job,output) is { Grade:3 } style &&
                AvatarCraftCatalog.AbsoluteOutput(tool,row.Job,style.Part)==output)
            {
                var slots=new int[count];
                var items=new long[count];
                for (int i=0;i<count;i++)
                {
                    slots[i]=BitConverter.ToUInt16(body,24+i*6);
                    items[i]=BitConverter.ToUInt32(body,26+i*6);
                }
                change=MakeAvatarCraft(s,source,slots,style.Part,output,ability,tool,items,out _);
            }
        }
        if (change==null)
        {
            await SendAsync(stream,s,1,1113,Packets.Fail(17),"avatar-absolute-rejected1113");
            return;
        }
        GoodsReplay(s,change.Row.Id,1113,body,true);
        await PublishAvatarCraftAsync(stream,s,change,1113);
    }

    // CN100 [change avatar], C507. The native change dialog uses data
    // 9996/9997/9998 for clone and beast changes. Its avatar confirmation
    // carries action 65, inventory 1 and a slot, not a supplied result id.
    // Other cards sharing this dialog must keep their own original route.
    private async Task<bool> HandleCloneAvatarFormAsync(Stream stream,GameSession s,byte[] body)
    {
        const uint action=65;
        if (body.Length!=19 || s.Selected is not {} row || BitConverter.ToUInt32(body,7)!=action)
            return false;
        ushort source=BitConverter.ToUInt16(body,0);
        long card=CharStore.GetInventory(row).FirstOrDefault(i=>i.Slot==source).ItemId;
        if (AvatarCraftCatalog.Tool(card) is not { Need:1 }) return false;
        string? label=card switch {490026190=>"流浪之旅变更券",490026300=>"美罐变更券",_=>null};
        string reason="请重新选择稀有装扮";
        uint index=BitConverter.ToUInt32(body,15);
        CharStore.AvatarCraftChange? change=null;
        if (body[2]==0 && BitConverter.ToUInt32(body,3)==0 && BitConverter.ToUInt32(body,11)==1 &&
            index<=CharStore.LastAvatarSlot(row))
        {
            int slot=(int)index;
            var original=CharStore.GetAvatarInventory(row).FirstOrDefault(i=>i.Slot==slot);
            if (original.ItemId>0)
                change=MakeAvatarCraft(s,source,[slot],-1,0,-1,card,[original.ItemId],out reason);
        }
        if (change==null)
        {
            await SendTicket507FailAsync(stream,s,source,action);
            if (label!=null) await ActivityFeedbackAsync(stream,s,label+" · "+reason+" 未扣物品");
            return true;
        }
        await PublishAvatarCraftAsync(stream,s,change,507);
        if (SkillSwitchCN.Has(row)) await SendSwitchInventoryAsync(stream,s,"avatar-clone1361");
        if (label!=null)
        {
            await ActivityFeedbackAsync(stream,s,label+" · 消耗 1 张，稀有克隆装扮已放入原装扮位置，保留所选属性。");
        }
        return true;
    }

    private static byte[] AbsoluteAvatarResult(CharStore.AvatarCraftChange change)
    {
        // The success flag is followed by a 54-byte result. The original
        // dialog reads a zero status, product coordinates and ability,
        // then removes the first eight material positions, skipping -1.
        // Leave the unused word before the slot table at its default.
        var product=change.Product;
        var ack=new byte[55];
        ack[0]=1;
        BitConverter.GetBytes((ushort)product.Slot).CopyTo(ack,5);
        BitConverter.GetBytes((uint)product.ItemId).CopyTo(ack,7);
        BitConverter.GetBytes((ushort)product.Ability).CopyTo(ack,11);
        Array.Fill(ack,byte.MaxValue,15,40);
        for(int i=0;i<change.Slots.Length;i++)
            BitConverter.GetBytes((ushort)change.Slots[i]).CopyTo(ack,15+2*i);
        return ack;
    }
}
