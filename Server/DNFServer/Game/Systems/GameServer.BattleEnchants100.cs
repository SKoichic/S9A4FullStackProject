#nullable enable
using System.Collections.Generic;
using System.Linq;
namespace FreshRoot;

public sealed partial class GameServer
{
    // D projects a complete battle-only record, including the original card's own effects.
    // E's native values are a separate reference. Neither is a delta to add to the other.
    private sealed record BattleOverlay100(int slot,uint item,uint card,byte stage,
        uint sourceCard,byte sourceStage,string kind,int group,int code,
        BattleData100.Rule? sourceEnchant,BattleData100.Rule? sourceSolo,bool valid);

    private static BattleOverlay100[] DescribeBattleOverlays100(BattleLine100[] worn,BattleLine100[] sent)
    {
        var result=new List<BattleOverlay100>();
        foreach(var line in sent)
        {
            if(line.card is <490840000 or >490854174)continue;
            int id=checked((int)line.card);
            (string kind,int group,int code)=id switch
            {
                <490850125 => ("jewel",(id-490840000)/15,(id-490840000)%15+1),
                <490851475 => ("crow",(id-490850125)/2,(id-490850125)%2),
                _ => ("jewelSkill",(id-490851475)/4,((id-490851475)%4) switch
                    {0=>19,1=>35,2=>36,_=>42})
            };
            // The same group may represent several distinct original cards. The actual
            // source is the pre-overlay row, never a reverse lookup by effect group.
            // Actor slot 24 is the off-hand. The eligible internal slots 11..23
            // instead map to actor slots 12..23 and 25 (earring).
            var source=worn.FirstOrDefault(x=>x.slot==line.slot && x.item==line.item);
            bool valid=source!=null && (line.slot is >=12 and <=23 or 25) &&
                worn.Count(x=>x.slot==line.slot)==1 && sent.Count(x=>x.slot==line.slot)==1 &&
                line.hold.Length==0 && source.hold.Length==0 && line.stage==source.stage &&
                JewelEnchantTable03.Cards.TryGetValue(source.card,out var def) &&
                def.Group==group && source.stage<def.Levels &&
                (source.card==0 || source.enchant!=null) && line.enchant!=null &&
                (source.solo!=null)==def.Solo && (line.solo!=null)==def.Solo;
            result.Add(new(line.slot,line.item,line.card,line.stage,source?.card??0u,
                source?.stage??0,kind,group,code,source?.enchant,source?.solo,valid));
        }
        return result.ToArray();
    }

    // Follow the N14 read-only projection path on a private copy. A null skill list and
    // remember:false leave the N2 and worn-item clocks untouched. Never publish this copy
    // as an actor. It is only a guard against expiry, changed carrier or changed follower.
    private BattleLine100[]? ExpectedBattleParts100(GameSession s,BattleLoadout100 load)
    {
        if(!InBattle100(s) || (s.ElfRing==null && s.SpecialRunKind!=11))return null;
        var copy=new Dictionary<int,CharStore.CraftState>(load.Craft);
        var ring=PrepareJewelBattle03(s,load.Gear,null,copy);
        ApplyCrowFollowerBonus(s,ring,load.Gear,copy,remember:false);
        return load.Parts(copy).ToArray();
    }

    private static bool AwaitingBattleParts100(BattleCache100 cache,BattleLine100[]? expected) =>
        cache.Snapshot is {dungeon:true} view && !view.parts.SequenceEqual(expected??cache.Worn);
}
