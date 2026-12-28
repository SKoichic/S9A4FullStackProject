using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace FreshRoot;

public static partial class GiftCatalog
{
    // CN100 10002631. All 16 class groups contain five independent, certain
    // awards. Do not relax ReadRandom for other conditional boosters.
    private static void ReadWeddingGift(CharRow row,string text,List<Reward> rewards)
    {
        const string shape=@"(?m)^\[charactor\]\s*\x60\[([a-z ]+)\]\x60\s+1\s+200\s+1\s+(\d+)\s+100000\s+(\d+)\s*\[/charactor\]";
        var region=Regex.Match(text,@"(?ms)^\[booster info\]\s*(.*?)^\[/booster info\]");
        string data=region.Groups[1].Value;
        var pools=Regex.Matches(data,shape);
        if(!region.Success || pools.Count!=80 || Regex.Replace(data,shape,"").Trim().Length!=0)
            throw new InvalidDataException("Unexpected luxury wedding booster layout");
        var group=new List<Reward>();
        string job="";
        foreach(Match pool in pools)
        {
            if(!AvatarOptionRules.MatchesJob(row.Job,[pool.Groups[1].Value]))continue;
            job=pool.Groups[1].Value;
            long id=long.Parse(pool.Groups[2].Value);
            long count=long.Parse(pool.Groups[3].Value);
            group.Add(new Reward(id,count,Kind(id,"stackable")));
        }
        if(group.Count!=5 || group[0].Count!=1 ||
           !Definitions.Value.TryGetValue(group[0].Item,out var package) ||
           !Section(package,"stackable type").Contains("[usable cera package]") ||
           !Section(package,"suitable job").Contains("["+job+"]") ||
           group[1].Count!=1 || AvatarSlot(group[1].Item)!=10 ||
           group[2] is not { Item:10002901, Count:100 } ||
           group[3] is not { Item:10002611, Count:1 } ||
           group[4] is not { Item:10002612, Count:1 })
            throw new InvalidDataException("No matching wedding rewards for this character");
        rewards.AddRange(group);
    }
}
