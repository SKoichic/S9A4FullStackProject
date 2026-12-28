#nullable enable
using System;
namespace FreshRoot;

// GM only. An estimate is never added to the equipment row, native stats or a hit.
// Keep scalar fields for value equality when comparing two cached outfits.
internal sealed partial record BattleCraft100(int grade,int rarity,int dimension,int auxiliary,
    int physical,int magical,int independent,int forged,string notice)
{
    private static int Subtype(uint item)
    {
        var map=WeaponTypes;
        int lo=0,hi=map.Length/3-1;
        while(lo<=hi)
        {
            int mid=lo+(hi-lo)/2,at=mid*3;
            if(item<map[at])hi=mid-1;
            else if(item>map[at+1])lo=mid+1;
            else return map[at+2];
        }
        return -1;
    }

    // 036597F0 reads grade, correction, bonus row [upgrade][type-1], rarity, base and tier.
    // The .01 and rarity factors are stored as singles and promoted before truncation.
    // CraftState.Value is a separate field. Do not fold it into the native calculation a second time.
    private static int Dimension(int grade,int rarity,int plus,int type,float[] bonus)
    {
        float weight=AmpWeights[rarity];
        double growth=1d+(grade-Corrections[rarity]-55)*(double)0.01f;
        double part=bonus[plus*4+type-1]*(double)weight;
        return (int)(growth*part)+(int)(5d*weight)+(plus>=12 ? 10 : 5);
    }

    internal static BattleCraft100? Create(int job,int slot,uint item,CharStore.CraftState? craft)
    {
        if(craft==null || craft.Item!=item ||
           (craft.Type==0 && craft.Upgrade==0 && craft.Forge==0 && craft.Value==0))return null;
        int grade=WeaponCraftCN.UpgradeGrade(item),rarity=EquipmentMetadata.Rarity(item);
        BattleCraft100 Skip(string reason)=>new(grade,rarity,0,0,0,0,0,0,reason);
        if(slot is not (12 or >=14 and <=23 or 25))return Skip("此部位的打造另算");
        if(RemodelCN.Group(item)!=0)return Skip("智慧改造另算");
        if(grade<=0 || grade>255 || rarity is <0 or >7)return Skip("缺少普通打造所需的品级资料");
        if(craft.Type is <0 or >4 || craft.Upgrade is <0 or >31 || craft.Forge>8)
            return Skip("未解封或超出本版普通打造范围");
        int plus=craft.Upgrade;
        var data=EquipmentCraftCatalog.Data.Value;
        int dimension=craft.Type==0 ? 0 : Dimension(grade,rarity,plus,craft.Type,data.Bonus);
        int aux=0,p=0,m=0,i=0,forged=0;
        string note="";
        if(plus>0)
        {
            // The first 8 fields agree for all 31 ordinary/amp rows. Rows use level-1.
            // Amplified items receive these once, in addition to the dimension above.
            var rule=data.Rows[plus-1];
            if(slot==12)
            {
                int sub=Subtype(item);
                int ix=job*12+sub*2;
                if((uint)job>=16 || sub<0 || WeaponFactors[ix]<=0 || WeaponFactors[ix+1]<=0)
                    note="该职业与武器子类的强化倍率未计入";
                else
                {
                    float attack=(grade/8f+1f)*rule[0]*StatWeights[rarity];
                    p=(int)(attack*WeaponFactors[ix]);
                    m=(int)(attack*WeaponFactors[ix+1]);
                }
            }
            else if(slot is 22 or 23)aux=(int)((grade/24f+1f)*rule[5]*StatWeights[rarity]);
            else if(slot==25)p=m=i=(int)((grade/24f+1f)*rule[7]*StatWeights[rarity]);
            else note="防御强化不计入攻击对照";
        }
        if(craft.Forge>0 && slot==12)
            forged=(int)((grade/8f+1f)*ForgeValues[craft.Forge]*StatWeights[rarity]+0.5f);
        else if(craft.Forge>0)note="非武器锻造未计入";
        if(craft.Value!=0)note+=(note==""?"":"，")+"附加值单列，未重复相加";
        return new(grade,rarity,dimension,aux,p,m,i,forged,note);
    }
}
