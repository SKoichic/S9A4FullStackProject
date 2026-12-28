#nullable enable
using System.Linq;

namespace FreshRoot;

internal static partial class LostLandCN
{
    internal sealed partial class Run
    {
        // V34 37253 increments a dungeon symbol. No key enters the character inventory.
        internal int Keys {get;private set;}
        private bool rescued;

        internal void EarnKeys(GameSession s,uint actor)
        {
            uint code=Actors.FirstOrDefault(m=>m.Item1==actor).Item2;
            Keys+=code switch
            {
                59803 or 59804 or 59805 or 59807 or 59808 or 59810 or 59811 or 59812 or 59814 or
                59816 or 59817 or 59819 or 59820 or 59821 => 1,
                69634 => 3,
                _=>0
            };
            // The rescued king's Last_2.act invokes the key action twice.
            if(Here.Id==11214 && !rescued && Actors.Where(m=>m.Item2==69641).All(m=>s.RoomKills.Contains(m.Item1)))
            {
                rescued=true;
                Keys+=2;
            }
        }

        internal void DefeatHunter()
        {
            if(ChaserPresent)Keys+=8;
            RemoveHunter();
        }
    }
}
