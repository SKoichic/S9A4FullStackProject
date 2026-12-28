#pragma once
// Static, language-local display data from O/职业.tsv and the native party's B/验证/name.tsv.
// Equal awakening names across two jobs are intentional. IDs, not labels, identify companions.
// Family selection follows the creation Job order, not the order of the stored IDs.
namespace CompanionPanel {
struct Profile { int job,grow,role; const wchar_t* name; const wchar_t* profession; };
constexpr Profile profiles[]={
    {-1,0,0,L"",L""},
    {0,3,1,L"极诣·狂战士",L"狂战士"}, // 1
    {1,1,3,L"归元·气功师",L"气功师"}, // 2
    {2,2,2,L"重霄·枪炮师",L"枪炮师"}, // 3
    {3,1,2,L"知源·元素师",L"元素师"}, // 4
    {11,2,1,L"极诣·暗殿骑士",L"暗殿骑士"}, // 5
    {14,1,3,L"神启·圣骑士",L"圣骑士"}, // 6
    {0,1,1,L"极诣·剑魂",L"剑魂"}, // 7
    {0,2,1,L"极诣·鬼泣",L"鬼泣"}, // 8
    {0,4,1,L"极诣·阿修罗",L"阿修罗"}, // 9
    {0,5,1,L"极诣·剑影",L"剑影"}, // 10
    {1,2,1,L"归元·散打",L"散打"}, // 11
    {1,3,1,L"归元·街霸",L"街霸"}, // 12
    {1,4,1,L"归元·柔道家",L"柔道家"}, // 13
    {2,1,2,L"重霄·漫游枪手",L"漫游枪手"}, // 14
    {2,3,2,L"重霄·机械师",L"机械师"}, // 15
    {2,4,2,L"重霄·弹药专家",L"弹药专家"}, // 16
    {2,5,1,L"重霄·合金战士",L"合金战士"}, // 17
    {3,2,2,L"知源·召唤师",L"召唤师"}, // 18
    {3,3,1,L"知源·战斗法师",L"战斗法师"}, // 19
    {3,4,2,L"知源·魔道学者",L"魔道学者"}, // 20
    {3,5,3,L"知源·小魔女",L"小魔女"}, // 21
    {4,1,3,L"神启·圣骑士",L"圣骑士"}, // 22
    {4,2,1,L"神启·蓝拳圣使",L"蓝拳圣使"}, // 23
    {4,3,1,L"神启·驱魔师",L"驱魔师"}, // 24
    {4,4,1,L"神启·复仇者",L"复仇者"}, // 25
    {5,1,2,L"重霄·漫游枪手",L"漫游枪手"}, // 26
    {5,2,2,L"重霄·枪炮师",L"枪炮师"}, // 27
    {5,3,2,L"重霄·机械师",L"机械师"}, // 28
    {5,4,2,L"重霄·弹药专家",L"弹药专家"}, // 29
    {6,1,1,L"隐夜·刺客",L"刺客"}, // 30
    {6,2,2,L"隐夜·死灵术士",L"死灵术士"}, // 31
    {6,3,2,L"隐夜·忍者",L"忍者"}, // 32
    {6,4,1,L"隐夜·影舞者",L"影舞者"}, // 33
    {7,1,1,L"归元·气功师",L"气功师"}, // 34
    {7,2,1,L"归元·散打",L"散打"}, // 35
    {7,3,1,L"归元·街霸",L"街霸"}, // 36
    {7,4,1,L"归元·柔道家",L"柔道家"}, // 37
    {8,1,2,L"知源·元素爆破师",L"元素爆破师"}, // 38
    {8,2,1,L"知源·冰结师",L"冰结师"}, // 39
    {8,3,1,L"知源·血法师",L"血法师"}, // 40
    {8,4,1,L"知源·逐风者",L"逐风者"}, // 41
    {8,5,2,L"知源·次元行者",L"次元行者"}, // 42
    {9,0,1,L"极诣·黑暗武士",L"黑暗武士"}, // 43
    {10,0,2,L"知源·缔造者",L"缔造者"}, // 44
    {11,1,1,L"极诣·驭剑士",L"驭剑士"}, // 45
    {11,3,1,L"极诣·契魔者",L"契魔者"}, // 46
    {11,4,1,L"极诣·流浪武士",L"流浪武士"}, // 47
    {11,5,1,L"极诣·刃影",L"刃影"}, // 48
    {12,1,1,L"皓曦·精灵骑士",L"精灵骑士"}, // 49
    {12,2,1,L"皓曦·混沌魔灵",L"混沌魔灵"}, // 50
    {12,3,3,L"皓曦·帕拉丁",L"帕拉丁"}, // 51
    {12,4,1,L"皓曦·龙骑士",L"龙骑士"}, // 52
    {13,1,1,L"千魂·征战者",L"征战者"}, // 53
    {13,2,1,L"千魂·决战者",L"决战者"}, // 54
    {13,3,2,L"千魂·狩猎者",L"狩猎者"}, // 55
    {13,4,2,L"千魂·暗枪士",L"暗枪士"}, // 56
    {14,2,1,L"神启·异端审判者",L"异端审判者"}, // 57
    {14,3,2,L"神启·巫女",L"巫女"}, // 58
    {14,4,1,L"神启·诱魔者",L"诱魔者"}, // 59
    {15,1,1,L"苍暮·暗刃",L"暗刃"}, // 60
    {15,2,1,L"苍暮·特工",L"特工"}, // 61
    {15,3,1,L"苍暮·战线佣兵",L"战线佣兵"}, // 62
    {15,4,2,L"苍暮·源能专家",L"源能专家"}, // 63
};
constexpr int totalJobs=sizeof(profiles)/sizeof(profiles[0])-1;
struct Family { const wchar_t* name; int count; int ids[6]; };
constexpr Family families[]={
    {L"男鬼剑士",5,{7,8,1,9,10}}, // 0
    {L"女格斗家",4,{2,11,12,13}}, // 1
    {L"男神枪手",5,{14,3,15,16,17}}, // 2
    {L"女魔法师",5,{4,18,19,20,21}}, // 3
    {L"男圣职者",4,{22,23,24,25}}, // 4
    {L"女神枪手",4,{26,27,28,29}}, // 5
    {L"暗夜使者",4,{30,31,32,33}}, // 6
    {L"男格斗家",4,{34,35,36,37}}, // 7
    {L"男魔法师",5,{38,39,40,41,42}}, // 8
    {L"黑暗武士",1,{43}}, // 9
    {L"缔造者",1,{44}}, // 10
    {L"女鬼剑士",5,{45,5,46,47,48}}, // 11
    {L"守护者",4,{49,50,51,52}}, // 12
    {L"魔枪士",4,{53,54,55,56}}, // 13
    {L"女圣职者",4,{6,57,58,59}}, // 14
    {L"枪剑士",4,{60,61,62,63}}, // 15
};
constexpr int familyCount=sizeof(families)/sizeof(families[0]);
constexpr int familyPages=(familyCount+5)/6;
constexpr bool CatalogValid() {
    bool seen[totalJobs+1]{};
    for (int i=0;i<familyCount;++i) {
        const auto& f=families[i];
        if (f.count<1 || f.count>6) return false;
        int prev=-1;
        for (int k=0;k<f.count;++k) {
            int id=f.ids[k];
            if (id<1 || id>totalJobs || seen[id] || profiles[id].job!=i || profiles[id].grow<=prev) return false;
            seen[id]=true;
            prev=profiles[id].grow;
        }
    }
    for (int i=1;i<=totalJobs;++i) if (!seen[i]) return false;
    return true;
}
static_assert(CatalogValid(),"Companion families must cover each playable ID once");
} // namespace CompanionPanel
