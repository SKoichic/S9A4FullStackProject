using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    private async Task RefreshDailyFatigueAsync(Stream stream,GameSession s)
    {
        if(s.Selected==null||s.Account!=s.Selected.AccountId)return;
        var now=DateTimeOffset.UtcNow;
        if(FatigueRules.NormalizeFatigueState(s.Selected.StateJson,now)==s.Selected.StateJson)return;
        var updated=_store.RefreshDailyFatigue(s.Selected,now);
        if(updated==null||updated.StateJson==s.Selected.StateJson)return;
        bool questsChanged=CharStore.GetCompletedQuests(s.Selected).Count!=CharStore.GetCompletedQuests(updated).Count;
        s.Selected=updated;int at=s.Roster.FindIndex(c=>c.Id==updated.Id);if(at>=0)s.Roster[at]=updated;
        await SendAsync(stream,s,0,36,FatiguePacketFor(s),"daily-fatigue-reset");
        if (s.PcRoomBuff!=0 && s.Phase is "Town" or "Dungeon")
            await SendPcRoomBuffAsync(stream,s,"pcroom-day473",now);
        if (s.Phase=="Town")
        {
            await SendPcClaimStateAsync(stream,s,_store.PcDay(s.Account,now));
            bool refreshRentals=false;
            if (updated.StateJson.Contains("\"GrowthUntil\"",StringComparison.Ordinal))
                foreach (var item in CharStore.GetCraftState(updated).Values)
                    if (item.GrowthUntil>0 && item.GrowthUntil<=now.ToUnixTimeSeconds() &&
                        (PcRoomRental.IsRental(item.Item) || item.PrivilegeLease!=0 || CharStore.EpicTrialGear(item.Item)))
                    {
                        refreshRentals=true;
                        break;
                    }
            if (refreshRentals)
                await SendAsync(stream,s,0,14,Packets.WornSnapshot14(updated),"pcroom-daily-worn14");
            if (refreshRentals || updated.StateJson.Contains("\"pc_room_inventory_day\"",StringComparison.Ordinal) ||
                updated.StateJson.Contains("\"special_item_inventory_week\"",StringComparison.Ordinal))
                await SendAsync(stream,s,0,13,Packets.ItemMain13Town((uint)Math.Max(0,CharStore.GetGold(updated)),
                    CharStore.GetInventory(updated),CharStore.GetExpansionExtraSlots(updated),CharStore.GetUnsealed(updated),
                    CharStore.GetDurability(updated)),"pcroom-daily-bag13");
        }
        if(questsChanged && s.Phase=="Town"){
            await SendAsync(stream,s,0,342,QuestCatalog.Completed(updated,AccelerationRoadStage(s,updated)),"daily-quests342",compressed:true);

            await SendAsync(stream,s,0,21,Packets.QuestList(updated.Level,QuestCatalog.Available(updated, Activities)),"daily-quests21");
        }
    }
}
