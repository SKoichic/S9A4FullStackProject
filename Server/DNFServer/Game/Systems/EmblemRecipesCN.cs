#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace FreshRoot;

// CN100 emblemcompound_chn.etc uses [grade], not [rarity]. Grade 4 is
// platinum and grade 7 is luminous, although both have rarity 6.
internal static partial class EmblemRecipesCN
{
    internal const uint Fragments=490706607;
    private const int PlatinumBooster=490701271;
    private sealed record Pick(int Booster,int Weight);
    private sealed record Booster(int Draws,Pick[] Picks);
    private sealed record Rules(Dictionary<int,int[]> Recipes,Dictionary<uint,int> Grades,
        Dictionary<int,Booster> Weighted,Dictionary<int,uint[]> Pools,uint[][] Platinum,
        Dictionary<int,int> Extra,Dictionary<uint,string> Names);
    private static readonly Lazy<Rules> Source=new(()=>
    {
        using var data=new MemoryStream(Convert.FromBase64String(Data));
        using var input=new GZipStream(data,CompressionMode.Decompress);
        return JsonSerializer.Deserialize<Rules>(input)!;
    });

    internal static string Name(uint id) => id==Fragments ? "劣化的徽章碎片" :
        Source.Value.Names.GetValueOrDefault(id) ?? $"徽章 {id}";

    // Calendar cutoffs still present in the installed STK. Only check loose
    // materials and their boxes. Never strip or disable an installed emblem.
    internal static bool Expired(long item,long now)
    {
        long end=item switch
        {
            >=10148609 and <=10148620 => 1438207200L, // 2015-07-30
            >=10161057 and <=10161060 or 10161062 => 1487196000L, // 2017-02-16
            >=490005378 and <=490005381 => 1505944800L, // 2017-09-21
            >=10303409 and <=10303412 or >=10303479 and <=10303486 => 1516226400L, // 2018-01-18
            >=490007338 and <=490007341 or >=490007414 and <=490007417 => 1524088800L, // 2018-04-19
            >=490702289 and <=490702308 => 1533160800L, // 2018-08-02
            >=10307415 and <=10307418 => 1545861600L, // 2018-12-27
            >=10307852 and <=10307861 => 1551304800L, // 2019-02-28
            490010978 => 1555970400L, // 2019-04-23
            >=10309295 and <=10309296 or >=10309299 and <=10309311 => 1558562400L, // 2019-05-23
            >=10310443 and <=10310579 or >=10310645 and <=10310648 => 1566424800L, // 2019-08-22
            >=10310339 and <=10310350 or >=490012164 and <=490012167 => 1567634400L, // 2019-09-05
            >=490012572 and <=490012576 or >=490704496 and <=490704499 => 1569276000L, // 2019-09-24
            >=10312176 and <=10312182 or >=10312220 and <=10312232 or >=490704916 and <=490704919 => 1572472800L, // 2019-10-31
            >=490013074 and <=490013077 or >=490705036 and <=490705039 => 1574892000L, // 2019-11-28
            >=10312918 and <=10312929 => 1576101600L, // 2019-12-12
            >=490013816 and <=490013819 => 1578952800L, // 2020-01-14
            490705276 or 490705284 or >=490705293 and <=490705296 => 1582149600L, // 2020-02-20
            490016132 or >=490016137 and <=490016140 => 1594850400L, // 2020-07-16
            >=10316822 and <=10316846 => 1599084000L, // 2020-09-03
            >=10316993 and <=10317006 or >=10317014 and <=10317025 => 1600293600L, // 2020-09-17
            490707185 or >=490707195 and <=490707198 or 490707205 => 1607551200L, // 2020-12-10
            >=10318689 and <=10318777 or 10318779 or 10318789 => 1609365600L, // 2020-12-31
            >=10320697 and <=10320716 => 1614808800L, // 2021-03-04
            490021564 or 490021844 or 490708650 => 1622671200L, // 2021-06-03
            >=490021333 and <=490021336 or >=490021611 and <=490021614 => 1623276000L, // 2021-06-10
            >=490709576 and <=490709579 or 490709585 or 490709626 => 1639000800L, // 2021-12-09
            >=490024322 and <=490024330 => 1640815200L, // 2021-12-30
            490709786 => 1642024800L, // 2022-01-13
            490710373 or >=490710384 and <=490710391 => 1644444000L, // 2022-02-10
            >=490710580 and <=490710588 => 1649282400L, // 2022-04-07
            490710724 => 1655330400L, // 2022-06-16
            _ => 0L
        };
        return end>0 && now>=end;
    }

    internal static bool ThreeDay(long item) => item is
        >=2500005 and <=2500017 or >=2510005 and <=2510019 or >=2520005 and <=2520019 or
        >=2530005 and <=2530019 or >=2550003 and <=2550007;

    // Explicit limits on native loose stacks. The 63 three-day variants
    // are issued as separate copies (including old boxes giving four).
    internal static int StackLimit(long item) => item switch
    {
        >=2059 and <=2060 or >=2500049 and <=2500061 or >=2510055 and <=2510067 => 100,
        >=2520055 and <=2520069 or >=2530055 and <=2530069 or >=2540102 and <=2540107 or 2540118 => 100,
        >=2550116 and <=2550120 => 100,
        >=2540006 and <=2540101 or >=2540108 and <=2540117 or 2540119 or 2540123 => 1000,
        >=2540125 and <=2540126 or >=2540128 and <=2540130 or >=2540132 and <=2540164 => 1000,
        >=2550018 and <=2550056 or >=2550058 and <=2550059 or >=2550061 and <=2550062 => 1000,
        >=2550064 and <=2550065 or >=2550067 and <=2550098 or >=2550100 and <=2550101 => 1000,
        >=2550103 and <=2550104 or >=2550106 and <=2550107 or >=2550109 and <=2550115 => 1000,
        >=10001268 and <=10001278 or >=10088976 and <=10088982 or >=10092545 and <=10092550 => 1000,
        >=10093684 and <=10093689 or 10094844 or 10094876 or >=10094878 and <=10094886 => 1000,
        >=10094888 and <=10094896 or 10094898 or >=10094901 and <=10094906 => 1000,
        >=10094908 and <=10094916 or >=10094918 and <=10094934 or 10094939 => 1000,
        >=10094941 and <=10094950 or >=10094952 and <=10094959 or 10094961 => 1000,
        >=10094964 and <=10094969 or >=10094971 and <=10094979 or >=10094981 and <=10094998 => 1000,
        >=10095003 and <=10095011 or >=10095013 and <=10095015 or >=10095017 and <=10095018 => 1000,
        >=10095020 and <=10095024 or >=10095026 and <=10095027 or >=10095029 and <=10095033 => 1000,
        >=10095035 and <=10095037 or >=10095039 and <=10095041 or >=10095043 and <=10095049 => 1000,
        >=10095052 and <=10095061 or >=10095066 and <=10095074 or 10095076 => 1000,
        >=10095078 and <=10095079 or >=10095081 and <=10095084 or 10095087 => 1000,
        >=10095089 and <=10095094 or >=10095096 and <=10095098 or >=10095101 and <=10095102 => 1000,
        >=10095104 and <=10095110 or >=10095113 and <=10095122 or >=10095127 and <=10095128 => 1000,
        >=10095130 and <=10095131 or >=10095135 and <=10095138 or >=10095140 and <=10095141 => 1000,
        10095143 or 10095145 or >=10095150 and <=10095153 or >=10095155 and <=10095157 => 1000,
        >=10095162 and <=10095164 or >=10095166 and <=10095169 or >=10095173 and <=10095182 => 1000,
        10095187 or >=10095189 and <=10095192 or >=10095196 and <=10095197 => 1000,
        >=10095199 and <=10095204 or >=10095206 and <=10095211 or >=10095215 and <=10095217 => 1000,
        10095220 or >=10095222 and <=10095226 or >=10095229 and <=10095237 or 10095239 => 1000,
        >=10095243 and <=10095250 or >=10095255 and <=10095256 or >=10095258 and <=10095261 => 1000,
        10095264 or >=10095266 and <=10095270 or >=10095273 and <=10095280 or 10095284 => 1000,
        >=10095286 and <=10095287 or >=10095289 and <=10095291 or >=10095293 and <=10095297 => 1000,
        >=10095300 and <=10095303 or 10095306 or >=10095309 and <=10095316 => 1000,
        >=10095320 and <=10095325 or >=10095327 and <=10095330 or >=10095333 and <=10095340 => 1000,
        10095342 or >=10095345 and <=10095346 or >=10095349 and <=10095353 => 1000,
        >=10095355 and <=10095359 or 10095362 or 10095364 or >=10095366 and <=10095367 => 1000,
        >=10095370 and <=10095382 or >=10095386 and <=10095398 or >=10095400 and <=10095402 => 1000,
        >=10095406 and <=10095420 or 10095423 or >=10095429 and <=10095444 => 1000,
        >=10095449 and <=10095450 or >=10095452 and <=10095453 or 10095455 or 10095457 => 1000,
        >=10095459 and <=10095460 or 10095463 or >=10095465 and <=10095467 => 1000,
        >=10095469 and <=10095472 or >=10095475 and <=10095477 or >=10095479 and <=10095484 => 1000,
        >=10095486 and <=10095487 or >=10095489 and <=10095491 or 10095493 => 1000,
        >=10095495 and <=10095496 or 10095498 or >=10095500 and <=10095502 => 1000,
        >=10095504 and <=10095507 or >=10095509 and <=10095510 or >=10095512 and <=10095523 => 1000,
        >=10095529 and <=10095530 or >=10095540 and <=10095551 or >=10095553 and <=10095577 => 1000,
        >=10095579 and <=10095580 or >=10095663 and <=10095669 or >=10096062 and <=10096074 => 1000,
        >=10097050 and <=10097051 or 10098306 or >=10099346 and <=10099347 or 10099374 => 1000,
        >=10146859 and <=10146868 or >=10146870 and <=10146872 or >=10146902 and <=10146903 => 1000,
        >=10148216 and <=10148234 or 10148600 or 10149240 or >=10150791 and <=10150792 or 10151289 => 1000,
        >=10151920 and <=10151922 or >=10154354 and <=10154382 or >=10154429 and <=10154432 => 1000,
        >=10157181 and <=10157187 or >=10157920 and <=10157921 or 10157940 => 1000,
        >=10158528 and <=10158569 or 10158691 or >=10159610 and <=10159613 or 10159829 => 1000,
        >=10159831 and <=10159839 or 10159841 or 10161093 or >=10161103 and <=10161160 => 1000,
        >=10162863 and <=10162867 or >=10163848 and <=10163879 or >=10164550 and <=10164556 => 1000,
        >=10300887 and <=10300915 or >=10301396 and <=10301397 or 10301421 or 10302539 => 1000,
        >=10303671 and <=10303696 or 10303710 or 10303753 or 10303889 or >=10304233 and <=10304261 => 1000,
        >=10304869 and <=10304871 or >=10305317 and <=10305319 or >=10306719 and <=10306721 => 1000,
        >=10307365 and <=10307366 or >=10308450 and <=10308459 or >=10308464 and <=10308487 => 1000,
        >=10309091 and <=10309092 or 10309255 or >=10309459 and <=10309460 or 10309761 or 10310318 => 1000,
        >=10314152 and <=10314168 or >=10315082 and <=10315097 or >=10319005 and <=10319067 => 1000,
        >=10319087 and <=10319214 or 10321834 or >=10323343 and <=10323357 => 1000,
        >=10325219 and <=10325220 or >=10326886 and <=10326899 or 490006364 => 1000,
        >=490706364 and <=490706377 => 1000,
        _ => 0
    };

    // Event 601 removed the old calendar expiry from these four items.
    // Job extensions supply their own platinum items and on/off test.
    private static int IngredientGrade(uint id) => id switch
    {
        >=490020862 and <=490020865 => 2,
        _ => Source.Value.Grades.TryGetValue(id,out int grade) ? grade : -1
    };

    internal static bool Compound(int job,uint[] materials,Dictionary<uint,int> results)
    {
        var rules=Source.Value;
        if (materials.Length is <2 or >5) return false;
        int grade=IngredientGrade(materials[0]);
        if (grade<1 || !materials.All(i=>IngredientGrade(i)==grade) ||
            !rules.Recipes.TryGetValue(grade,out var formulas) ||
            materials.Length>formulas.Length+1) return false;
        return Roll(job,formulas[materials.Length-2],results);
    }

    // Mounted non-platinum emblems. The item's actual native grade determines
    // these points, not whether two loose emblems can be compounded. Grade
    // zero has no extra points in avatardisjointinfo_chn.etc.
    internal static int MountedPoints(uint item) => item switch
    {
        0 => 0,
        >=2500000 and <=2500004 or >=2510000 and <=2510004 or >=2520000 and <=2520004 or
        >=2530000 and <=2530004 or >=2550000 and <=2550002 => 0,
        >=2050 and <=2053 or >=2055 and <=2057 or >=2059 and <=2066 or
        >=2500005 and <=2500017 or >=2500049 and <=2500061 or >=2510005 and <=2510019 or
        >=2510055 and <=2510067 or >=2520005 and <=2520019 or >=2520055 and <=2520069 or
        >=2530005 and <=2530019 or >=2530055 and <=2530069 or >=2550003 and <=2550007 or
        >=2550116 and <=2550120 or >=10303483 and <=10303486 or >=490706378 and <=490706380 => 1,
        >=2500018 and <=2500030 or >=2500044 and <=2500048 or >=2510020 and <=2510034 or
        >=2510050 and <=2510054 or >=2520020 and <=2520034 or >=2520050 and <=2520054 or
        >=2530020 and <=2530034 or >=2530050 and <=2530054 or >=2550008 and <=2550012 or
        >=2550018 and <=2550056 or >=2550058 and <=2550059 or >=2550061 and <=2550062 or
        >=2550064 and <=2550065 or >=2550067 and <=2550073 or >=10303479 and <=10303482 or
        490005378 or 490005381 or >=490007338 and <=490007341 or
        >=490007414 and <=490007417 or 490010978 or >=490012164 and <=490012167 or
        >=490012572 and <=490012576 or >=490013074 and <=490013077 or >=490016137 and <=490016140 or
        >=490020862 and <=490020865 or >=490024323 and <=490024330 or >=490026241 and <=490026248 or
        >=490704496 and <=490704499 or >=490704916 and <=490704919 or >=490705036 and <=490705039 or
        >=490705293 and <=490705296 or >=490706381 and <=490706383 or >=490707195 and <=490707198 or
        >=490709576 and <=490709579 => 5,
        >=2500031 and <=2500043 or >=2510035 and <=2510049 or >=2520035 and <=2520049 or
        >=2530035 and <=2530049 or >=2550013 and <=2550017 or >=2550074 and <=2550098 or
        >=2550100 and <=2550101 or >=2550103 and <=2550104 or >=2550106 and <=2550107 or
        >=2550109 and <=2550115 or >=10303409 and <=10303412 or >=10307852 and <=10307861 or
        >=10312684 and <=10312693 or >=10318695 and <=10318714 or >=10318977 and <=10318997 or
        >=490005379 and <=490005380 or >=490013816 and <=490013819 or >=490014505 and <=490014508 or
        >=490021333 and <=490021336 or >=490021611 and <=490021614 or >=490025640 and <=490025647 or
        >=490025922 and <=490025929 or >=490702289 and <=490702308 or >=490706049 and <=490706052 or
        >=490706384 and <=490706386 or >=490710384 and <=490710391 or >=490710581 and <=490710588 or
        >=490710598 and <=490710605 => 25,
        >=490706338 and <=490706377 => 30,
        _ => -1
    };

    // avatardisjointinfo_chn.etc: 10, 20 or 120 base points. Apply each
    // listed result booster once. Individual draw counts live in the stk.
    internal static bool Disjoint(int job,int grade,int socketPoints,Dictionary<uint,int> results)
    {
        int baseline=grade switch {1=>10,2=>20,3=>120,_=>0};
        if (baseline==0 || socketPoints<0) return false;
        int[] tables=(baseline+socketPoints) switch
        {
            <20=>[490701272],
            <50=>[490701272,490701273],
            <70=>[490701272,490701274],
            <120=>[490701275,490701276,490701277],
            _=>[490701275,490706412,490701277]
        };
        foreach(int id in tables)
            if (!Roll(job,id,results)) return false;
        return true;
    }

    // Outer booster chooses a pool. [stackable] and [charactor] rows in
    // these CN tables have equal weights of 100 and give one emblem.
    internal static bool Roll(int job,int booster,Dictionary<uint,int> results,int depth=0)
    {
        var rules=Source.Value;
        if (depth>3 || job<0 || job>=rules.Platinum.Length) return false;
        if (rules.Weighted.TryGetValue(booster,out var group))
        {
            for(int k=0;k<group.Draws;k++)
            {
                int ticket=RandomNumberGenerator.GetInt32(group.Picks.Sum(p=>p.Weight));
                var chosen=group.Picks.First(p=>(ticket-=p.Weight)<0);
                if (!Roll(job,chosen.Booster,results,depth+1)) return false;
            }
            return true;
        }
        uint[]? pool=booster==PlatinumBooster ? rules.Platinum[job] : rules.Pools.GetValueOrDefault(booster);
        if (pool==null || pool.Length==0) return false;
        uint id=pool[RandomNumberGenerator.GetInt32(pool.Length)];
        if (!MedalDaphne.Data.Value.Emblems.ContainsKey(id)) return false;
        results[id]=results.GetValueOrDefault(id)+1;
        // Seven same-grade pools also have a guaranteed [etc] row.
        if (rules.Extra.TryGetValue(booster,out int count))
            results[Fragments]=results.GetValueOrDefault(Fragments)+count;
        return true;
    }
}
