"use strict";
// 控制台使用现有的角色快照和确认窗口。换页或换角色后丢弃未提交的选择。
// GM 查询只持有当前页的一份穿戴参照。模型不改人物、战斗或结算数据。
// 参照 dnfcalc/dcalc Lv100 (a6dbccde) 的系数与分类。游戏数值取自同版角色和装备表。
const realJadeNames100="附加伤害增幅 暗附加伤害增幅 光附加伤害增幅 火附加伤害增幅 冰附加伤害增幅 技能攻击力增幅 暴击伤害增幅 伤害增幅 所有攻击力增幅 物攻魔攻增幅 装备攻击力增幅 全属强增幅 增益属性 增益属性比例 增益攻击力 增益攻击力比例 觉醒增益属性 觉醒增益比例 HP上限 MP上限 物理防御 魔法防御 物理暴击 魔法暴击 暗抗 光抗 火抗 冰抗 速度 回避 命中 暗属性 光属性 火属性 冰属性 10至15级技能 20至25级技能 30至35级技能 40至45级技能 55至60级技能 65至70级技能 75至80级技能 一觉技能 二觉技能 负重 跳跃力 HP恢复 MP恢复".split(" ");
const gmBattle100=(()=>{
 const lanes=["物理百分比","魔法百分比","物理固伤","魔法固伤"];
 const elem=["火","冰","光","暗"];
 const slots={12:"武器",13:"称号",14:"上衣",15:"头肩",16:"下装",17:"鞋",18:"腰带",19:"项链",20:"手镯",21:"戒指",
    22:"辅助装备",23:"魔法石",24:"副手",25:"耳环",26:"出战宠物",27:"宠装一",28:"宠装二",29:"宠装三",32:"勋章"};
 const stats=["力量","智力","物攻","魔攻","独立"];
 const groups=[...stats,"伤害增加","暴击伤害","最终伤害","附加伤害"];
 const flags=["有动态效果","另有模式修正","技能等级或套装","有未识别数值","需生命条件","有触发延迟","按停用处理","另有品级、打造或特殊词条"];
 const pct=n=>1+n/100;
 const format=(n,prec=2)=>n==null||!Number.isFinite(n)?"—":n.toLocaleString("zh-CN",{maximumFractionDigits:prec});
 const signs=v=>(v>0?"+":"")+format(v);
 const details=bits=>flags.filter((_,i)=>bits&(1<<i)).join("、");
 function ruleLine(v,col,fx){
   if(!v)return "缺少对应资料";
   const a=v.points,out=[];
   stats.forEach((t,i)=>{if(a[i*2+col])out.push(t+signs(a[i*2+col]));});
   const values=elem.map((_,i)=>a[i+10]+(fx?a[i+23]:0));
   if(values[0]&&values.every(v=>v===values[0]))out.push("全属强"+signs(values[0]));
   else values.forEach((v,i)=>{if(v)out.push(elem[i]+"强"+signs(v));});
   if(fx){
     groups.forEach((t,i)=>{if(a[i+14])out.push(t+signs(a[i+14])+"%");});
     v.skill.forEach(n=>out.push("技能攻击"+signs(n)+"%"));
   }
   if(v.flags)out.push(details(v.flags));
   return out.join(" · ")||"未计入固定攻击属性";
 }
 const ampNames=["","体力","精神","力量","智力"];
 function tuning(x,c,baseline=false){
   const t=x.tune;
   if(!t)return null;
   const dim=baseline||!c.noDimension?t.dimension:0;
   const plus=baseline||!c.noStrengthen;
   const aux=plus?t.auxiliary:0;
   const forge=baseline||!c.noForge?t.forged:0;
   const lines=[];
   if(dim)lines.push("异次元"+ampNames[x.amp]+signs(dim));
   if(aux)lines.push("四维各"+signs(aux));
   if(plus&&(t.physical||t.magical||t.independent)){
      if(t.physical===t.magical&&t.physical===t.independent)lines.push("三攻各"+signs(t.independent));
      else lines.push("物攻"+signs(t.physical)+" · 魔攻"+signs(t.magical));
   }
   if(forge)lines.push("锻造独立"+signs(forge));
   if(t.notice)lines.push(t.notice);
   return {dim,lines,values:[aux+(x.amp===3?dim:0),aux+(x.amp===4?dim:0),plus?t.physical:0,
            plus?t.magical:0,(plus?t.independent:0)+forge]};
 }
 // Each temporary row already includes the native enchantment. Never sum the two.
 const overlayFor=(p,x)=>p.overlays?.find(o=>o.slot===x.slot&&o.item===x.item&&o.card===x.card&&o.stage===x.stage);
 const selectRule=(x,solo)=>solo&&x.solo||x.enchant;
 const sourceRule=(o,solo)=>solo&&o.sourceSolo||o.sourceEnchant;
 const sourceLabel=o=>!o.valid?"原卡待核对":o.sourceCard?"原卡 #"+o.sourceCard+" 阶段 "+o.sourceStage:"原位无附魔";
 function overlayLabel(o){
   const ranges={19:"30～50 级技能 +3",35:"1～25 级技能 +5",36:"55～95 级技能 +2",42:"100 级技能 +1"};
   const kind=o.kind==="jewelSkill"?"宝戒组合 "+o.code+" · "+ranges[o.code]:
     o.kind==="crow"?"黑鸦追随者"+(o.code===1?"与宝戒暴击":""):
     o.code===15?"宝戒组合 34":"宝戒效果码 "+o.code;
   return kind+" · 临时卡 #"+o.card+" 阶段 "+o.stage;
 }
 function sum(p,c,baseline=false){
   const col=c.col;
   const acc=Array(27).fill(0),dims=[0,0,0,0,0],craft=[0,0,0,0,0];
   let bits=0,skills=1,weapon=false,pet=false;
   function add(r){
     if(!r){bits|=8;return;}
     bits|=r.flags;
     for(let i=0;i<(c.fx?27:14);i++)acc[i]+=r.points[i];
     if(c.fx)for(const n of r.skill)skills*=pct(n);
   }
   for(const x of p.parts){
     if(!baseline&&(c.off.has(x.slot)||(x.slot>=27&&x.slot<=29&&c.off.has(26))))continue;
     if(x.hold){bits|=64;continue;}
     if(x.slot===12&&x.gear)weapon=true;
     if(x.slot===26)pet=true;
     if(x.extra||x.quality>1||x.tune?.notice)bits|=128;
     add(x.gear);
     const t=tuning(x,c,baseline);
     if(t){
       if(t.dim&&x.amp>0&&x.amp<5)dims[x.amp]+=t.dim;
       t.values.forEach((v,i)=>{acc[2*i+col]+=v;craft[i]+=v;});
     }
     if(x.card&&(baseline||(!c.noCards&&!(x.slot===26&&c.noPetCard)))){
       const original=!baseline&&c.native&&overlayFor(p,x);
       if(original?.valid){
         if(original.sourceCard)add(sourceRule(original,c.solo));
       }else add(selectRule(x,c.solo));
     }
   }
   const rates=acc.slice(14,23);
   const elements=elem.map((_,i)=>acc[10+i]+acc[23+i]);
   const flat=[p.str10/10,p.int10/10,0,0,0];
   const values=flat.map((base,i)=>(base+acc[2*i+col]+(baseline?0:c.adjust[i]))*pct(rates[i]));
   const scores=lanes.map((_,i)=>{
      const atk=values[2+Math.min(i,2)],attr=values[i%2];
      if(!weapon||atk<=0||attr<0)return null;
      // Round the floating point residue at the integer boundary before truncation.
      return Math.trunc(Math.round((1+attr/250)*atk*1e7)/1e7);
   });
   return {values,elements,skillFactor:skills,rates,scores,flags:bits,pet,dims,craft};
 }
 function estimate(base,c){
   const score=base.scores[c.lane],r=base.rates;
   const amp=base.elements.map((v,i)=>1.05+.0045*Math.trunc(v+c.elemBonus-c.resist[i]));
   const attr=c.element===-2?1:c.element===-1?Math.max(...amp):amp[c.element];
   const def=Math.max(0,c.defense-c.breakFlat)*(1-c.breakPct/100);
   const mitigation=200*c.level/(def+200*c.level);
   const critical=1-c.crit/100+c.crit/100*1.5*pct(r[6]+c.critBonus);
   const white=pct(r[8]+c.white+c.attrWhite*attr);
   const bonus=pct(Math.trunc(r[5]+c.increase))*critical*pct(r[7]+c.final)*base.skillFactor*
      pct(c.skillBonus)*pct(c.dot*c.dotDuty/100)*white;
   const index=score==null||attr<=0?null:score*attr*bonus*mitigation*pct(c.buff)*pct(c.support)/100/(c.compress?1000:1);
   const hit=index==null?null:index*c.percent*pct(c.passive);
   const petUses=base.pet?c.petCount:0;
   const total=hit==null?null:hit*c.count*pct(c.potion+(base.pet?c.rabbit:0)+c.petBoost*petUses/c.count);
   return {score,attr,mitigation,critical,bonus,index,hit,total};
 }
 function defaults(){
   return {lane:0,col:0,fx:true,solo:false,native:false,off:new Set(),noCards:false,noPetCard:false,noDimension:false,noStrengthen:false,noForge:false,adjust:[0,0,0,0,0],
     element:-2,elemBonus:0,resist:[0,0,0,0],defense:0,level:100,breakFlat:0,breakPct:0,crit:100,critBonus:0,
     white:0,attrWhite:0,increase:0,final:0,skillBonus:0,dot:0,dotDuty:100,buff:0,support:0,compress:true,
     percent:100,passive:0,count:1,petCount:0,petBoost:10,potion:0,rabbit:0};
 }
 let pinned=null;
 function selectRole(id){if(pinned?.character!==id)pinned=null;}
 const pageName=p=>p.style===255?"单页":p.style===0?"方案一":p.style===1?"方案二":"页码未知";
 const skillRank=x=>x?"Lv."+x.level+(x.displayLevel!==x.level?"（显示 "+x.displayLevel+"）":""):"未学";
 const buffName=p=>p.buff.skill?"#"+p.buff.skill:"未选有效技能";
 const hasInputs=p=>Array.isArray(p.skills)&&Array.isArray(p.buff?.parts)&&"jade" in p;
 const rollName=x=>(realJadeNames100[x.id-1]||"词条 #"+x.id)+" "+signs(x.value);
 function jadeLine(p,itemName){
   if(p.jadeIssue)return "穿戴记录或客户端类型异常，暂不使用回报";
   if(!p.jade)return "未穿戴";
   return itemName(p.jade.item)+" · "+p.jade.lines.map(rollName).join(" / ");
 }
 function registered(x,itemName){
   if(!x)return "未登记";
   const list=({0:"背包",1:"装扮栏",3:"穿戴",7:"宠物栏"})[x.list]||"栏 "+x.list;
   return itemName(x.item)+"（"+list+" "+x.slot+"）";
 }
 // Compare the two actual configurations. Local checkboxes and hand-entered multipliers
 // never enter this list and never change the client readings stored with a reference.
 function differences(ref,p,itemName){
   const lines=[];
   const changed=(label,a,b)=>{if(a!==b)lines.push(label+" · "+a+" → "+b);};
   function gear(profile,x){
     if(!x)return "空位";
     const o=overlayFor(profile,x);
     const card=o?" · "+sourceLabel(o)+" · "+overlayLabel(o):x.card?" · 卡 #"+x.card+" 阶段 "+x.stage:"";
     return itemName(x.item)+card+(x.plus?" · +"+x.plus:"")+(x.forge?" · 锻 "+x.forge:"")+(x.hold?" · "+x.hold:"");
   }
   function pairs(a,b,key,visit){
     const left=new Map(a.map(x=>[x[key],x])),right=new Map(b.map(x=>[x[key],x]));
     for(const id of [...new Set([...left.keys(),...right.keys()])].sort((i,j)=>i-j))visit(id,left.get(id),right.get(id));
   }
   pairs(ref.parts,p.parts,"slot",(slot,a,b)=>changed(slots[slot]||"部位 "+slot,gear(ref,a),gear(p,b)));
   if(!lines.length&&ref.detailKey&&p.detailKey&&ref.detailKey!==p.detailKey)
     lines.push("装备编号和附魔等显示项相同，另有词条、装扮或宠物资料变化。");
   if(!hasInputs(ref)||!hasInputs(p))return [...lines,"缺少技能、登记或辟邪玉资料，无法完整比较。"];
   changed("技能页",pageName(ref),pageName(p));
   pairs(ref.skills,p.skills,"id",(id,a,b)=>{
     const x=b||a;
     changed((x.tp?"TP":x.active===false?"被动":"技能")+" #"+id,skillRank(a),skillRank(b));
   });
   changed("增益强化",buffName(ref),buffName(p));
   const count=lines.length;
   pairs(ref.buff.parts,p.buff.parts,"target",(slot,a,b)=>
     changed("登记 · "+(slots[slot]||"装扮 "+slot),registered(a,itemName),registered(b,itemName)));
   if(lines.length===count&&ref.switchKey&&p.switchKey&&ref.switchKey!==p.switchKey)
     lines.push("登记部位相同，登记物品的实例或打造已变化。");
   changed("辟邪玉",jadeLine(ref,itemName),jadeLine(p,itemName));
   return lines;
 }
 // Query and display paths have no edit operation. A change to these checkboxes is local to this calculation.
 function mount(ctx){
   const {d,role,by,esc,readOnly,select,check,title,text,btn,icon,label,itemName,time,small,names}=ctx;
   const p=d?.profile;
   if(!p||p.character!==role.characterId||!Array.isArray(p.parts)||p.columns?.length!==2){
     readOnly(text("没有对应角色的穿戴资料。请刷新后重新选择角色。"));return;
   }
   selectRole(p.character);
   if(pinned&&(pinned.job!==p.job||pinned.branch!==p.branch||pinned.level!==p.level))pinned=null;
   const def=defaults();
   const parsed=Array.from({length:2},(_,col)=>sum(p,{...def,col}));
   const same=(a,b)=>a.length===b.length&&a.every((v,i)=>v==null||b[i]==null?v===b[i]:Math.abs(v-b[i])<1e-6);
   if(!p.columns.every((s,i)=>same([s.strength,s.intelligence,s.physical,s.magical,s.independent,s.skillFactor,...s.scores,...s.elements,...s.rates],
                  [...parsed[i].values,parsed[i].skillFactor,...parsed[i].scores,...parsed[i].elements,...parsed[i].rates]))){
     readOnly(text("属性表与计算结果不一致，请检查启动器及服务端是否已同步。"));return;
   }
   const hasSlot=slot=>p.parts.some(x=>x.slot===slot);
   const scene=x=>x.dungeon?"地下城 #"+x.map+(x.room?" · 房间 #"+x.room+" · 难度码 "+x.difficulty:""):"城镇或离线";
   const source=d.overlayPending?"图内穿戴或临时效果已变化，等待角色资料刷新 · 暂列原穿戴和基础成长":
     d.fromActor?(p.dungeon?scene(p):"城镇")+" · 当前角色基础与穿戴":"已保存的穿戴 · 基础成长";
   const overlays=p.overlays||[];
   const canRestore=overlays.length>0&&overlays.every(o=>o.valid);
   const hasSolo=v=>v?.parts.some(x=>x.solo)||v?.overlays?.some(o=>o.valid&&o.sourceSolo);
   const hasDim=p.parts.some(x=>x.tune?.dimension);
   const hasPlus=p.parts.some(x=>x.tune&&(x.tune.physical||x.tune.magical||x.tune.independent||x.tune.auxiliary));
   const hasForge=p.parts.some(x=>x.tune?.forged);
   const numFields=[];
   function field(key,label,limit=10000,min=0,value=def[key],step="any"){
     const id="db_"+key;
     numFields.push({id,key,value});
     return '<label>'+esc(label)+'<input class="control" type="number" required id="'+id+'" value="'+value+
             '" min="'+min+'" max="'+limit+'" step="'+step+'" inputmode="decimal"></label>';
   }
   const grid=html=>'<div class="battle-grid">'+html+'</div>';
   const fold=(caption,html,open=false)=>'<details class="battle-fold"'+(open?" open":"")+'><summary>'+caption+'</summary>'+html+'</details>';
   const pick=(id,name,opts,init)=>select("db_"+id,name,opts,init);
   function line(x){
     const name=slots[x.slot]||"部位 "+x.slot;
     const tune=[x.amp>0&&x.amp<5?"增幅+"+x.plus+" · "+ampNames[x.amp]:x.amp?"未解封":x.plus?"强化+"+x.plus:"",
               x.forge?"锻造+"+x.forge:"",x.ampValue?"附加值 "+x.ampValue:"",x.extra?"另有打造":""].filter(Boolean);
     return '<label class="gc-row battle-part"><input type="checkbox" id="db_slot'+x.slot+'" checked'+(x.hold?' disabled':'')+'>'+
       icon(names[x.item])+'<span><strong>'+esc(name+' · '+itemName(x.item))+'</strong>'+
       (tune.length?small(tune.join(" · ")):"")+(x.hold?small(x.hold):"")+
       (x.tune?'<small class="battle-card" id="db_tune'+x.slot+'"></small>':"")+
       '<small id="db_attr'+x.slot+'"></small>'+(x.card?'<small class="battle-card" id="db_card'+x.slot+'"></small>':"")+'</span></label>';
   }
   const ordered=p.parts.slice().sort((a,b)=>[12,26].includes(a.slot)=== [12,26].includes(b.slot)?a.slot-b.slot:[12,26].includes(a.slot)?-1:1);
   const live=!d.overlayPending&&d.fromActor&&d.observed?.id===p.character&&d.observed.map===p.map?d.observed:null;
   function report(v){
     return v?time(v.time)+" · 两路原值 "+v.first+" / "+v.second+" · 两路攻击 "+v.attack0+" / "+v.attack1:"无匹配回报";
   }
   function inputs(){
     if(!hasInputs(p))return text("服务端未提供技能、登记和辟邪玉资料。请核对启动器与服务端版本。");
     const passive=p.skills.filter(x=>x.active===false&&!x.tp);
     const ranks=items=>items.map(x=>"#"+x.id+" "+skillRank(x)).join(" · ")||"无";
     return fold("技能页、增益登记与辟邪玉 · "+pageName(p),
       text("当前页已学等级。与角色资料显示等级不同时另列显示值。")+
       text("被动 · "+ranks(passive))+text("TP · "+ranks(p.skills.filter(x=>x.tp)))+
       text("主动及其余技能 · "+ranks(p.skills.filter(x=>x.active!==false&&!x.tp)))+
       text("增益强化 · "+buffName(p)+" · 登记 "+p.buff.parts.length+" 件")+
       p.buff.parts.map(x=>text((slots[x.target]||"装扮 "+x.target)+" · "+registered(x,itemName))).join("")+
       text("辟邪玉 · "+jadeLine(p,itemName))+
       (p.jade?text("按穿戴顺序列出原表数值。"+p.jade.lines.map(x=>"原表 "+x.id+" → 客户端 "+x.type).join(" · ")):"")+
       text("登记不代表已施放。以上资料供核对，均未自动乘入系数。被动和主增益的手填值同时用于两列。"));
   }
   readOnly('<section class="battle100"><div class="battle-meta"><span>'+esc(source)+'</span><span>只读 · 刷新后读取换装</span></div>'+
     grid(pick("lane","伤害类型",lanes.map((s,i)=>[i,s]),0)+pick("col","原表取值",[[0,"第一列"],[1,"第二列"]],0)+
       pick("element","攻击属性",[[-2,"无属性"],[-1,"四属择优"],...elem.map((v,i)=>[i,v+"属性"])],-2))+
     '<div class="gc-tools">'+check("db_fx",overlays.length?"计入已识别词条":"计入常驻词条",true)+
       (hasSolo(p)||hasSolo(pinned)?check("db_solo","辅助职业单人附魔"):"")+check("db_compress","计算器缩放 ÷1000",true)+'</div>'+
     '<div aria-live="polite" id="db_summary"></div>'+
     '<div class="gc-tools">'+btn("db_pin","记住配置")+btn("db_clear","清除参照")+btn("db_reset","还原试算")+'</div>'+
     '<div id="db_changes"></div>'+inputs()+
     text("上方系数取决于职业类型、力量或智力、对应攻击力。使用同一列比较。下方只改试算，角色穿戴保持原样。")+
     '<div class="gc-tools">'+(hasSlot(12)?check("db_noWeapon","去掉武器"):"")+(hasSlot(26)?check("db_noPet","去掉宠物及宠装"):"")+
        (p.parts.some(x=>x.slot===26&&x.card)?check("db_noPetCard","去掉宠物附魔"):"")+
        (canRestore?check("db_native","临时卡换回原卡试算"):"")+
        (p.parts.some(x=>x.card)?check("db_noCards","去掉全部附魔"):"")+
        (hasDim?check("db_noDimension","去掉异次元属性"):"")+(hasPlus?check("db_noStrengthen","去掉强化收益"):"")+
        (hasForge?check("db_noForge","去掉锻造"):"")+'</div>'+
     (overlays.length?text("图内临时卡已含原附魔。技能等级区间仅列出供核对。"+
       (p.parts.some(x=>overlayFor(p,x)&&(x.enchant?.flags&32))?"计时增益按生效时试算，实际持续时间以游戏为准。":"")+
       (canRestore?"换回原卡只调整试算列的附魔，保留图内打造。":"原卡或临时卡资料不全，暂不能换回原卡试算。")):"")+
     grid(stats.map((s,i)=>field("adjust"+i,"试加"+s,1000000,-1000000,0)).join(""))+
     fold("技能、暴击与目标",grid(field("percent","技能等效百分比 %",100000000,0)+field("count","释放次数",10000,1,1,1)+
        field("passive","被动加成 %")+field("buff","主增益 %")+field("crit","暴击率 %",100)+field("critBonus","额外暴伤 %")+
        field("defense","目标防御",100000000)+field("breakFlat","固定减防",100000000)+field("breakPct","百分比减防 %",100)+
        field("elemBonus","额外全属强",100000,-100000)+elem.map((s,i)=>field("resist"+i,"目标"+s+"抗",100000,-100000,0)).join(""))+
        text("默认按 100 级公式、100% 等效技能、必暴、零防御和无属性比较。调整后的技能与目标同时作用于两列。"))+
     fold("额外词条与宠物技能",grid(field("increase","额外增伤 %")+field("final","额外最终伤害 %")+
        field("skillBonus","额外技能攻击 %")+field("white","额外附加 %")+field("attrWhite","属性附加 %")+field("support","队友增幅 %")+
        field("dot","持续伤害 %")+field("dotDuty","持续结算比例 %",100)+field("potion","药剂增伤 %")+
        field("rabbit","宠物全程加成 %")+field("petBoost","宠物技能增伤 %")+field("petCount","宠物覆盖次数",10000,0,0,1))+
        text("宠物技能默认覆盖 0 次。有出战宠物且手填次数时才计入，不能超过释放次数。已列出的常驻词条无需再填。"))+
     fold("逐件核对穿戴与附魔",text("取消勾选可看少一件时的变化。"+(p.skin?"外观宠物 "+itemName(p.skin)+" 只显示外观。":""))+
         (ordered.length?'<div class="gc-list">'+ordered.map(line).join("")+'</div>':text("本次没有可对照的穿戴。")),true)+
     fold("取值说明与客户端回报",'<div id="db_explain"></div>'+
       (hasDim||hasPlus||hasForge?text("同件增幅装备分两部分。异次元属性按类型和等级累计，强化收益单独计算。耳环加三攻，辅助装备和魔法石加四维，武器按职业和子类计物魔攻，锻造加独立。体力、精神单列。"):"")+
       text("同版原表的两列分别计算。套装组合未计入。品级浮动、技能等级和条件三攻等动态效果未完全折算。空手或攻击资料不足时不计算系数。")+
       text("公式参照 dnfcalc/dcalc · Lv100。系数乘以属强、增伤、技能与防御倍率后得到参考值。战斗中的命中、怪物扣血和判定由游戏处理。")+
       text("当前配置的客户端回报 · "+report(live)+"。回报仅供核对字段，不能直接得出命中伤害。"))+
     '</section>');
   const box=id=>by("db_"+id),yes=id=>box(id)?.checked===true;
   const ctrl=box("summary"),sourceKey=x=>"slot"+x.slot;
   const display=(name,a,b,prec=2)=>{
      const change=(b==null||a==null||!a)?null:(b/a-1)*100;
      const badge=change==null?"—":Math.abs(change)<.005?"持平":signs(change)+"%";
      return '<div class="battle-row"><span>'+esc(name)+'</span><b>'+format(a,prec)+'</b><b>'+format(b,prec)+'</b>'+
           '<em class="'+(change>0?"battle-up":change<0?"battle-down":"")+'">'+badge+'</em></div>';
   };
   function render(){
     const c=defaults();
     const lane=c.lane=Number(box("lane").value);
     c.col=Number(box("col").value);c.element=Number(box("element").value);
     for(const id of ["fx","solo","compress","native","noCards","noPetCard","noDimension","noStrengthen","noForge"])c[id]=yes(id);
     for(const x of p.parts){
       const key=sourceKey(x), el=box(key);
       if(!el.checked)c.off.add(x.slot);
       const petOff=x.slot>=27&&x.slot<=29&&yes("noPet");
       el.disabled=!!x.hold||petOff;
       box("attr"+x.slot).textContent=(petOff?"无出战宠物 · ":"")+ruleLine(x.gear,c.col,c.fx);
       if(x.tune){
          const t=tuning(x,c);
          box("tune"+x.slot).textContent=(x.hold||!el.checked?"本件未计入 · ":"")+
             (t.lines.length?t.lines.join(" · "):"已去掉本件打造收益");
       }
       if(x.card){
          const o=overlayFor(p,x), usingSource=o?.valid&&c.native;
          const off=x.hold||!el.checked||petOff||c.noCards||x.slot===26&&c.noPetCard;
          const mark=off?"已去掉 · ":o?(usingSource?(o.sourceCard?"试算用原卡 · ":"试算为空位 · "):"试算用临时卡 · "):"";
          const effective=ruleLine(selectRule(x,c.solo),c.col,c.fx);
          const card=o?sourceLabel(o)+(o.valid&&o.sourceCard?" · "+ruleLine(sourceRule(o,c.solo),c.col,c.fx):"")+
              " ｜ "+overlayLabel(o)+" · "+effective:itemName(x.card)+(x.stage?" · 阶段 "+x.stage:"")+" · "+effective;
          box("card"+x.slot).textContent=mark+(c.solo&&x.solo?"单人附魔 ":"附魔 ")+card;
       }
     }
     box("pin").textContent=pinned?"更新配置参照":"记住当前配置";
     box("clear").hidden=!pinned;
     if(box("noPetCard"))box("noPetCard").disabled=c.noCards||c.off.has(26);
     if(box("native"))box("native").disabled=c.noCards;
     const bad=numFields.find(({id})=>!by(id).validity.valid);
     for(const {id,key} of numFields){
        const m=/^(adjust|resist)(\d)$/.exec(key);
        if(m)c[m[1]][Number(m[2])]=by(id).valueAsNumber;
        else c[key]=by(id).valueAsNumber;
     }
     if(bad||c.petCount>c.count){
        ctrl.innerHTML=text(bad?"请检查数值范围和空白项。":"宠物覆盖次数不能超过技能释放次数。");box("explain").textContent="";return;
     }
     const ref=pinned||p, a=sum(ref,c,true), b=sum(p,c), A=estimate(a,c), B=estimate(b,c);
     const attack=2+Math.min(lane,2),attr=lane%2;
     const baseLabel=pinned?"已记住":"当前穿戴";
     const dim=b.dims.map((v,i)=>v?ampNames[i]+signs(v):"").filter(Boolean);
     const gain=b.craft.map((v,i)=>v?stats[i]+signs(v):"").filter(Boolean);
     const mismatched=pinned&&(ref.dungeon!==p.dungeon||ref.map!==p.map||ref.room!==p.room||ref.difficulty!==p.difficulty);
     const note=[!hasSlot(12)||c.off.has(12)?"空手仅对照属性，未套用武器倍率。":"",
       B.attr<=0?"目标抗性超出当前公式的适用范围。":"",
       mismatched?"两次读取的场景不同，进图状态也可能影响比较。":"",
       b.flags&8?"部分装备或附魔的资料不全，结果仅计已识别部分。":""].filter(Boolean).join(" ");
     ctrl.innerHTML='<div class="battle-compare"><div class="battle-row battle-labels"><span>参考项</span><span>'+baseLabel+
          '</span><span>当前试算</span><span>变化</span></div>'+
        display(stats[attr],a.values[attr],b.values[attr])+display(stats[attack],a.values[attack],b.values[attack])+
        display("面板系数",A.score,B.score)+display("参考指数",A.index,B.index,5)+display("技能单次",A.hit,B.hit,4)+
        display("合计参考",A.total,B.total,4)+'</div>'+text("本次试算 · "+lanes[lane]+" · "+
        (c.compress?"指数按计算器缩放":"指数未缩放")+" · 参考值不代表每击实际扣血。")+
        (hasDim?text("异次元合计 · "+(dim.join(" · ")||"未计入")):"")+
        (hasDim||hasPlus||hasForge?text("打造合计（含异次元，词条放大前） · "+(gain.join(" · ")||"无攻击属性加成")):"")+
        (pinned?text("参照来自 "+scene(ref)+" · "+
          ref.parts.filter(x=>[12,26].includes(x.slot)).map(x=>itemName(x.item)).join(" / ")+" · 换角色或关页清除。"):"")+
        (note?text(note):"");
     const extra=groups.map((s,i)=>b.rates[i]?s+signs(b.rates[i])+"%":"").filter(Boolean);
     box("explain").innerHTML=text("原始力量 "+format(p.str10/10)+" · 原始智力 "+format(p.int10/10))+
       text(stats.map((s,i)=>s+" "+format(b.values[i])).join(" · "))+text(elem.map((s,i)=>s+"强 "+format(b.elements[i])).join(" · "))+
       (extra.length?text(extra.join(" · ")):"")+text("装备技能攻击 ×"+format(b.skillFactor,5)+" · 属性 ×"+format(B.attr,4)+
        " · 防御后保留 "+format(B.mitigation*100)+"% · 综合增伤 ×"+format(B.bonus,4))+
       (b.flags?text("取值提示 · "+details(b.flags)):"");
   }
   function toggle(ctl,slot){
     if(!box(ctl))return;
     const target=box("slot"+slot);
     box(ctl).disabled=target.disabled;
     box(ctl).oninput=()=>{target.checked=!yes(ctl);};
     target.oninput=()=>{box(ctl).checked=!target.checked;};
   }
   toggle("noWeapon",12);toggle("noPet",26);
   function comparison(){
     const boxChanges=box("changes");
     boxChanges.hidden=!pinned;
     if(!pinned){boxChanges.replaceChildren();return;}
     const changes=differences(pinned,p,itemName);
     boxChanges.innerHTML=(changes.length?text("实际配置变化 · "+changes.length+" 项")+changes.map(text).join(""):
       text("当前与参照的已列配置一致。"))+
       text("参照回报 · "+report(pinned.reading))+text("当前回报 · "+report(live))+
       text("只比较刷新时的配置。手动试算不改变回报，系数持平也可能有未折算的差异。");
   }
   box("pin").onclick=()=>{pinned={...p,reading:live};comparison();render();};
   box("clear").onclick=()=>{pinned=null;comparison();render();};
   box("reset").onclick=()=>{
     for(const {id,value} of numFields)by(id).value=String(value);
     for(const x of p.parts)box(sourceKey(x)).checked=true;
     for(const id of ["fx","solo","compress","native","noCards","noPetCard","noDimension","noStrengthen","noForge","noWeapon","noPet"])if(box(id))box(id).checked=!!def[id];
     for(const id of ["lane","col","element"])box(id).value=String(def[id]);
     render();
   };
   by("gcBody").oninput=render;
   comparison();
   render();
 }
 return {defaults,sum,estimate,mount,selectRole};
})();

window.mountGmPanel=function(ctx){
 const {panel,role,data:d,names,editor,review,by,esc,num,val,fmt,valid,field,choice,pair,btn,table,
        showInfo,chooseItem,preview,editWarning,questName,gradeNames,setReview}=ctx;
 const selected=panelNames.get(panel);
 if(!selected)throw Error("请重新进入 GM 控制台。");
 const text=(s)=>'<p class="gc-note">'+esc(s)+'</p>';
 const check=(id,s,v=false)=>'<label class="gc-check"><input type="checkbox" id="'+id+'"'+(v?' checked':'')+'>'+esc(s)+'</label>';
 const checked=id=>by(id)?.checked===true;
 const select=(id,title,list,value)=>choice(id,title,list,value);
 const range=(a,b,step=1)=>Array.from({length:Math.max(0,Math.floor((b-a)/step)+1)},(_,i)=>a+i*step);
 const nums=(start,end,suffix="",step=1)=>range(start,end,step).map(n=>[n,n+suffix]);
 const asNum=id=>Number(val(id));
 const selectedText=id=>by(id)?.selectedOptions[0]?.textContent||"";
 const on=(id,fn)=>{by(id).oninput=fn;};
 const label=id=>names[id]?.name||"物品";
 const itemName=id=>label(id)+" #"+id;
 const icon=(row)=>row?.icon?'<img class="gc-icon" src="'+esc(row.icon)+'" alt="">':"";
 const small=(t)=>'<small>'+esc(t)+'</small>';
 const link=(target,title)=>'<a class="gc-link" href="#'+target+'">'+esc(title)+'</a>';
 const info=(s)=>{review.hidden=false;review.innerHTML='<h3>'+esc(selected)+'</h3>'+text(s);};
 const tools=(...links)=>'<div class="gc-links">'+links.map(([id,s])=>link(id,s)).join("")+'</div>';
 const time=n=>n?new Date(+n*1000).toLocaleString("zh-CN",{hour12:false}):"—";
 const attr=["强化","增幅 · 体力","增幅 · 精神","增幅 · 力量","增幅 · 智力"].map((t,i)=>[i,t]);
 const rows=(list)=>list.length?'<div class="gc-list">'+list.join("")+'</div>':text("当前没有符合条件的记录。");
 const kv=(a,b,c="")=>'<div class="gc-row"><span>'+esc(a)+small(c)+'</span><b>'+esc(b)+'</b></div>';
 const title=s=>'<h3 class="gc-heading">'+esc(s)+'</h3>';
 const find=(id,s)=>'<input id="'+id+'" type="search" class="control" autocomplete="off" placeholder="'+esc(s)+'" aria-label="'+esc(s)+'">';
 let update=()=>{};
 setReview(()=>update());
 const propose=(cmd,action,details,note="",error="")=>{
   const invalid=editor.querySelector("input:invalid,select:invalid");
   const msg=error||(panel!=="rates"&&editWarning())||(invalid?"请检查填写的数值和范围。":"");
   preview({op:"gm-panel-edit",args:cmd,action,rows:[["操作",action],...details],info:note,warning:msg});
 };
 const body=()=>by("gcBody");
 function view(html,fn){
   body().innerHTML=html; update=fn||(()=>{}); update();
 }
 function sub(html,fn){
   by("gcSub").innerHTML=html;update=fn||(()=>{});update();
 }
 function split(html,fn,ids=["gcMode"]){
   view(html+'<div id="gcSub"></div>');
   for(const id of ids)on(id,fn);
   fn();
 }
 function mode(list,fn){
   split(select("gcMode","操作",list),()=>fn(val("gcMode")));
 }
 function readOnly(html){
   view(html);review.hidden=true;by("workspace").classList.add("gm-single");
 }
 function gridPager(items,length,key,draw,onPage){
   let at=0;
   const dest=by(key);
   function show(){
     const list=items(),last=Math.max(0,Math.ceil(list.length/length)-1);
     at=Math.min(last,at);
     dest.innerHTML=rows(list.slice(at*length,(at+1)*length).map(draw))+
       '<div class="gc-page"><button class="textlink" type="button" data-step="-1" '+(!at?"disabled":"")+'>上一页</button>'+
       '<span>'+fmt(list.length)+' 条 · '+(at+1)+' / '+(last+1)+'</span><button class="textlink" type="button" data-step="1" '+(at===last?"disabled":"")+'>下一页</button></div>';
     dest.querySelectorAll("[data-step]").forEach(b=>b.onclick=()=>{at+=Number(b.dataset.step);onPage?.();show();update();});
   }
   show();
   return ()=>{at=0;show();};
 }
 editor.innerHTML='<div class="gc-head"><h1>'+esc(selected)+'</h1>'+
     '<span>'+esc(panel==="rates"?"本机全服":role.name+" · Lv."+role.level)+'</span></div><div class="fields" id="gcBody"></div>';
 const careers=code=>(code%16?"分支 "+(code%16):"本职")+" · "+["未觉醒","一觉","二觉","三觉"][code>>4];
 function damage(){gmBattle100.mount({d,role,by,esc,readOnly,select,check,title,text,btn,icon,label,itemName,time,small,names});}
 function profile(){
   const professions=["未学习","附魔师","炼金术师","分解师","控偶师"];
   const styles=d.styles, dual=styles?.current>0, unavailable=!styles||styles.unavailable;
   const styleText=unavailable?"无法核对备用技能页，不能降低技能点总额。":dual?
     "当前第 "+styles.current+" 页，两页共用加成，分别计算消耗。备用页已用 "+fmt(styles.otherSpent)+" SP，可用 "+fmt(styles.otherTp)+" TP。":"";
   const pageNote=styleText?text(styleText):"";
   const spWarning=free=>unavailable&&free<d.sp?"无法核对备用技能页，不能降低 SP 总额。":
     dual&&free+d.spent<styles.otherSpent?"备用页已用 "+fmt(styles.otherSpent)+" SP，请先切换并退还点数。":"";
   const tpWarning=bonus=>role.level<50?"角色还未到 50 级。":
     d.tp+bonus<d.tpBonus?"请先退还已消耗的 TP。":
     unavailable&&bonus<d.tpBonus?"无法核对备用技能页，不能降低 TP 加成。":
     dual&&styles.otherTp+bonus<d.tpBonus?"备用页已消耗这些 TP，请先切换并退还点数。":"";
   const contracts=[[22,"霸王契约"],[27,"达人契约"],[84,"成长契约"],[97,"晶之契约"]];
   const list=[["exp","累计经验"],["career","转职与觉醒"],["extras","开启特殊装备槽"],["sp","可用 SP"],["tp","TP 加成"],["reset","重置技能"],["expert","副职业"],["energy","恢复疲劳"],["contract","开通或续期契约"]];
   const header=tools(["money","金币与点券"],["grow","等级与疲劳"],["quest","一键任务"],["control/perks","网吧和黑钻"]);
   split(header+select("gcMode","调整项目",list),()=>{
     let a=val("gcMode"),caption=selectedText("gcMode");
     const submit=(data,values,note,error)=>propose({action:a,...data},caption,values,note,error);
     if(a==="exp")sub(field("gcExp","累计经验 · 满级 "+fmt(d.max),d.exp,0,d.max)+text("按本版经验表换算等级，调整不发升级奖励。"+(dual?"降低等级可能使备用方案恢复为初始技能。":"")),
       ()=>submit({exp:num("gcExp")},[["当前经验",fmt(d.exp)],["目标经验",fmt(num("gcExp"))]],"",num("gcExp")===d.exp?"请填写新经验。":""));
     if(a==="career")sub(select("gcCareer","职业分支与觉醒阶段",[["","请选择目标分支或阶段"],...d.careers.map(k=>[k,careers(k)])],d.career)+text("只显示本职业在该等级可用的阶段。新职业不兼容的装备、护石或任务会阻止转换。"),
       ()=>submit({value:asNum("gcCareer")},[["原职业",careers(d.career)],["目标",selectedText("gcCareer")]],"按新职业恢复初始技能，保留副职业和仍有的技能栏位。"+(dual?"转到其他分支会影响备用技能页，请核对两套方案。":"请确认职业分支。"),!val("gcCareer")||asNum("gcCareer")===d.career?"请选择其他分支或阶段。":""));
     if(a==="extras")sub(rows([[1,"辅助装备"],[2,"魔法石"],[16,"耳环"]].map(([v,t])=>kv(t,d.extras&v?"已开":"未开"))),
       ()=>submit({},[["开启","辅助装备、魔法石、耳环"]],"只开启槽位，不发装备。",d.extras===19?"三个槽位都已开启。":""));
     if(a==="sp")sub(field("gcSp","保存后可用 SP",d.sp,0,50000-d.spent)+text("等级基础 "+fmt(d.baseSp)+"，已使用 "+fmt(d.spent)+"。已学技能保留，之后随等级增加。")+pageNote,
       ()=>submit({value:num("gcSp")},[["当前页可用 SP",fmt(d.sp)+" → "+fmt(num("gcSp"))],
         ["总 SP",fmt(d.spent+num("gcSp"))]],styleText,spWarning(num("gcSp"))));
     if(a==="tp")sub(field("gcTp","额外 TP",d.tpBonus,0,200)+text("当前可用 "+d.tp+" 点，角色 50 级起开放。")+pageNote,
       ()=>submit({value:num("gcTp")},[["额外 TP",d.tpBonus+" → "+num("gcTp")]],styleText,tpWarning(num("gcTp"))));
     if(a==="reset")sub(text("恢复当前分支的初始技能，保留副职业与装备。"),()=>submit({},[["已用 SP",fmt(d.spent)],["职业",careers(d.career)]],"恢复当前技能页的初始技能等级，保留副职业和仍有的技能栏位。"));
     if(a==="energy")sub(text("今日剩余 "+d.fatigue+" / "+d.limit+"。"),()=>submit({},[["恢复至",d.limit]],"",d.limit===d.fatigue?"当前疲劳已满。":""));
     if(a==="expert")sub(pair(select("gcExpert","副职业",professions.map((t,i)=>[i,i?t:"清除副职业"]),d.expert),select("gcRank","级别",nums(1,d.maxRank," 级"),d.rank)),
       ()=>{const job=asNum("gcExpert");by("gcRank").disabled=!job;submit({job,rank:asNum("gcRank")},[["当前",professions[d.expert]+" "+d.rank],["修改为",job?professions[job]+" "+val("gcRank"):"清除"]],(job===d.expert?"经验改到所选级别起点，保留已学配方。":"更换或清除职业将重置职业任务和配方，不扣金币。")+(job===1?"按等级同步自动附魔配方。":"")+(dual?"副职业技能在两页共用。":""),!d.maxRank&&job?"20 级后开放副职业。":!job&&!d.expert?"尚未学习副职业。":"");});
     if(a==="contract")sub(pair(select("gcContract","账号契约",contracts),field("gcDays","续期天数",7,1,3650))+
       rows(contracts.map(([id,name])=>kv(name,time(d.contracts[id])))),()=>submit({type:asNum("gcContract"),days:num("gcDays")},[["契约",selectedText("gcContract")],["增加",num("gcDays")+" 天"]],"账号共享，未到期的契约会顺延。"));
   });
 }
 function rates(){
   const factors=[["equipment","普通装备"],["world","世界掉落"],["epic","深渊史诗"],["mythic","神话装备"]];
   const validRules=r=>r&&["enabled","freeTickets","unlimitedEntries"].every(k=>typeof r[k]==="boolean")&&
       factors.every(([k])=>valid(r[k],0,10000))&&valid(r.fatigue,0,10);
   if(!validRules(d)||!validRules(d.active)){
     readOnly(text("未能完整读取全服规则，不能保存。请核对启动器和本机服务版本后刷新。"));return;
   }
   const factor=([k,n])=>field("gc"+k,n+" %",d[k],0,10000);
   const summary=r=>[...factors.map(([k,n])=>n+" "+r[k]+"%"),"疲劳 ×"+r.fatigue,
       r.freeTickets?"免通用材料":"正常扣材料",r.unlimitedEntries?"部分周常不限入场":"正常限制入场"].join(" · ");
   view(title("读取时生效 · "+(d.active.enabled?"自定义":"原版"))+text(summary(d.active))+
    title("待保存设置")+check("gcEnabled","启用自定义规则",d.enabled)+pair(factor(factors[0]),factor(factors[1]))+
    pair(factor(factors[2]),factor(factors[3]))+field("gcFatigue","疲劳倍率 · 0 至 10",d.fatigue,0,10)+
    check("gcFree","免通用入场材料与攻坚门票",d.freeTickets)+check("gcMore","不限部分周常入场，奖励仍限次",d.unlimitedEntries)+
    text("掉率 100% 为原值，0 关闭对应随机掉落。世界掉落只调已接入的世界材料，史诗和神话作用于智慧、注视者等路线。疲劳为 0 时免扣，恢复后沿用已用值。")+
    text("不限入场适用于启示之夜、黑鸦周常、流放者山脉和洞察之眼。保留任务、等级、专用材料和玩法条件。")+btn("gcOriginal","填回原规则"),
    ()=>{
      let o={action:"set",enabled:checked("gcEnabled"),fatigue:num("gcFatigue"),freeTickets:checked("gcFree"),unlimitedEntries:checked("gcMore")};
      for(const [k] of factors)o[k]=num("gc"+k);
      const validInput=validRules(o);
      const note="影响本机所有角色，后续请求按新规则处理，已结算的结果不变。"+
         (o.enabled?"":"填写的自定义参数会一起保存，重新启用后才生效。");
      propose(o,o.enabled?"保存全服规则":"保存并使用原版规则",[["启用",o.enabled?"是":"否"],
       ...factors.map(([k,n])=>[n,(o.enabled?o[k]:100)+"%"]),["疲劳倍率",o.enabled?o.fatigue:1],
       ["免材料",o.enabled&&o.freeTickets?"是":"否"],["不限入场",o.enabled&&o.unlimitedEntries?"是":"否"],
       ...(!o.enabled&&validInput?[["停用期间保留",summary(o)]]:[])],note,
       validInput?"":"掉率须为 0 至 10000 的整数，疲劳倍率须为 0 至 10 的整数。");
    });
   by("gcOriginal").onclick=()=>{for(const [k] of factors)by("gc"+k).value=100;by("gcFatigue").value=1;
     for(const k of ["gcEnabled","gcFree","gcMore"])by(k).checked=false;update();};
 }
 function perks(){
   const grades=["关闭","传说","史诗","普通"];
   view(rows([kv("网吧档位",grades[d.pcRoom]),kv("黑钻",d.blackDiamond?"已开启":"未开启"),kv("登录礼盒",d.loginClaimed?"已领取":"未领取"),kv("租赁礼盒",d.rentalClaimed?"已领取":"未领取")])+
     field("gcExtra","账号各角色网吧额外每日疲劳",d.extraFatigue,0,156)+
     (d.loginClaimed?check("gcLogin","重置账号今日登录礼盒"):"")+(d.rentalClaimed?check("gcRental","重置当前角色租赁礼盒"):"")+
     text("切换档位或黑钻请到启动器首页的特权设置。传说、史诗属性加成相同，登录礼盒不同，史诗另有租赁。优享礼遇是单独的合同。")+tools(["event","全服活动"],["control/role","账号契约"]),
     ()=>propose({action:"set",extraFatigue:num("gcExtra"),resetLogin:checked("gcLogin"),resetRental:checked("gcRental")},"保存网吧设置",
       [["额外疲劳",d.extraFatigue+" → "+num("gcExtra")],["重置登录",checked("gcLogin")?"是":"否"],["重置租赁",checked("gcRental")?"是":"否"]],"网吧开启时额外疲劳对同账号各角色生效。重置额度不收回已领物品。"));
 }
function bag(){
    const cargo=panel==="cargo";
    const modes=cargo?[["deposit","存入物品"],["take","取出物品"],["expand","免费扩容"],["sort","整理仓库"],["gold","金币存取"]]:[["bag","背包物品"],["worn","已穿戴装备"],["medal","勋章卸下与删除"]];
    split((cargo?pair(select("gcBank","目的仓库",[[0,"个人仓库 · "+d.personal.length+"/"+d.size],[1,"账号金库 · "+d.shared.length+"/"+d.capacity]]),
       select("gcMode","操作",modes)):select("gcMode","查看范围",modes)),()=>{
       const op=val("gcMode"),shared=cargo&&!!asNum("gcBank"),size=shared?d.capacity:d.size,bank=shared?"账号金库":"个人仓库";
       const action=selectedText("gcMode");
       if(op==="medal"){
         const entries=d.medals||[],worn=x=>x.slot===65568,where=x=>worn(x)?"已穿戴 · 位置 32":"勋章栏 · 格 "+x.slot;
         if(!entries.length){
           sub(text("当前没有已穿戴或存放在勋章栏的勋章。"));
           info("勋章栏与普通背包分开管理，散装守护珠不在这里显示。");return;
         }
         sub(select("gcMedal","选择一枚勋章",entries.map((x,i)=>[i,where(x)+" · "+itemName(x.item)+" · +"+x.level+(x.hidden?" · 作品已停用":"")]))+
           '<div id="gcMedalAction"></div><div id="gcMedalConfirm"></div>');
         function chooseMedal(){
           const x=entries[asNum("gcMedal")],gems=x.gems.map(itemName).join("、")||"无";
           const actions=worn(x)?[["unequipMedal","卸下至勋章栏"]]:[["","请选择操作"]];
           by("gcMedalAction").innerHTML=select("gcMedalOp","操作",actions.concat([["deleteMedal","删除这枚勋章"]]))+
             text("强化 +"+x.level+" · 已镶嵌守护珠 "+gems);
           function chooseAction(){
             const action=val("gcMedalOp"),remove=action==="deleteMedal";
             by("gcMedalConfirm").innerHTML=remove?check("gcMedalDelete","确认删除所选勋章及其已镶嵌的守护珠"):"";
             update=()=>{
               if(!action){info("请核对物品和格位后再选择操作。");return;}
               const confirmed=remove&&checked("gcMedalDelete");
               propose({action,slot:x.slot,item:x.item,confirmed},remove?"删除这枚勋章":"卸下勋章",
                 [["来源",where(x)],["勋章",itemName(x.item)],["强化","+"+x.level],["守护珠",gems],
                  ...(!remove&&x.free>=0?[["移入","勋章栏 · 格 "+x.free]]:[])],
                 (remove?"只删除选中的一枚和它的镶嵌物。":"保留强化等级和镶嵌孔位。")+"有关格位无后续改动时可用快照撤销。",
                 x.blocked?"勋章有保护或格位冲突，无法操作。":!remove&&x.free<0?"勋章栏已满或格位冲突，不能卸下。":
                 remove&&!confirmed?"请核对格位并勾选删除确认。":"");
             };
             update();
           }
           on("gcMedalOp",chooseAction);chooseAction();
         }
         on("gcMedal",chooseMedal);chooseMedal();return;
       }

       if(op==="expand"){
         const list=(shared?[1,...range(8,240,8)]:range(8,264,16)).filter(n=>n>size);
         if(!list.length){sub(text("已扩至本版上限。"));info("当前容量 "+size+" 格。");return;}
         sub(select("gcExpand","目标容量",list.map(n=>[n,n+" 格"])),()=>propose({action:"expand",shared,size:asNum("gcExpand")},action,[[bank,size+" → "+val("gcExpand")+" 格"]],"扩容不消耗金币和材料，无法缩小。"));return;
       }
       if(op==="sort"){sub(text("按物品编号整理，保护已锁定格位，随装备迁移属性。"),()=>propose({action:"sort",shared},action,[["范围",bank],["数量",(shared?d.shared:d.personal).length+" 件"]]));return;}
       if(op==="gold"){
         if(!shared){sub(text("请把目的仓库切换为账号金库。"));info("个人仓库只存物品。");return;}
         sub(pair(select("gcDir","存取方向",[[1,"钱包 → 金库"],[0,"金库 → 钱包"]]),field("gcGold","金币数量",1))+
           text("钱包 "+fmt(d.gold)+" · 金库 "+fmt(d.saved)),()=>{
             const deposit=!!asNum("gcDir"),count=num("gcGold"),delta=deposit?count:-count;
             propose({action:"gold",shared,deposit,count},"确认存取",[["转移",fmt(count)],["钱包",fmt(d.gold-delta)],["账号金库",fmt(d.saved+delta)]],"按同一笔记录存取，金币总量不变。",!size?"请先开通金库。":!valid(d.gold-delta,0)||!valid(d.saved+delta,0)?"余额不足或超出上限。":"");
           });return;
       }
       const from=op==="take"?(shared?d.shared:d.personal):op==="worn"?d.worn:d.bag;
       let target=null;
       const clearTarget=()=>{target=null;by("gcCount").replaceChildren();};
       sub(pair(find("gcFind","名称、编号或格位"),select("gcLayout","显示",[[0,"列表"],[1,"网格"]]))+
         '<div id="gcItems"></div><div id="gcCount"></div>'+tools(["control/affix","调整装备词条"],["control/closet","装扮栏"],["control/jade","未央栏"]),()=>{
           if(op==="worn"){info("勋章可在上方切换到「勋章卸下与删除」单独处理。其他部位调整请前往词条自定义。");return;}
           if(!target){info(cargo?"点击物品，核对方向和数量。":"点选背包物品并核对格位。已锁定、融合和租赁装备不可删除。");return;}
           const x=target,n=num("gcQty"),accountWide=x.accountWide===true,registered=x.registered===true;
           const scope=(accountWide?"账号共用晶体与灵魂，影响同账号所有角色。":"")+
             (registered?"此件已登记增益强化，移出背包后需重新登记。":"");
           propose({action:cargo?"move":"delete",slot:x.slot,item:x.item,count:n,shared,deposit:op==="deposit",accountWide,registered},cargo?action:"删除背包物品",
             [["来源",op==="take"?bank:accountWide?"账号共用晶体与灵魂":"背包"],["格位",x.slot],["物品",itemName(x.item)],["数量",fmt(n)],...(cargo?[["移入",op==="deposit"?bank:accountWide?"账号共用晶体与灵魂":"背包"]]:[])],
             scope+(cargo?"按游戏的绑定与空间限制转移。":"删除后无法撤销。请核对名称、数量和格位。"),
             x.protect||(!cargo&&!x.canDelete)?"该格位不能这样操作。":cargo&&size===0?"请先扩容开通金库。":"");
         });
       const draw=gridPager(()=>from.filter(x=>(itemName(x.item)+" "+x.slot).toLowerCase().includes(val("gcFind").trim().toLowerCase())),16,"gcItems",
         x=>'<button type="button" data-slot="'+x.slot+'" class="gc-row" aria-pressed="'+(target===x)+'">'+icon(names[x.item])+'<span>'+esc(label(x.item))+
          small((x.registered===true?"此件已登记增益强化，移出背包后需重新登记。":"")+(x.accountWide?"账号共用 · ":"")+"格 "+x.slot+" · #"+x.item+(x.level?" · +"+x.level:""))+'</span><b>'+(x.protect?"锁定":op==="worn"?"穿戴":"× "+fmt(x.count))+'</b></button>',clearTarget);
       by("gcItems").addEventListener("click",ev=>{
         const b=ev.target.closest("[data-slot]");if(!b||op==="worn")return;
         target=from.find(x=>x.slot===Number(b.dataset.slot));
         by("gcItems").querySelectorAll("[data-slot]").forEach(v=>v.setAttribute("aria-pressed",v===b));
         by("gcCount").innerHTML=field("gcQty","格 "+target.slot+" · "+esc(itemName(target.item))+" · 数量",1,1,Math.min(2147483647,target.count));
         update();
       });
       on("gcFind",()=>{clearTarget();draw();});
       on("gcLayout",()=>by("gcItems").classList.toggle("gc-grid",asNum("gcLayout")===1));
    },cargo?["gcBank","gcMode"]:["gcMode"]);
 }
 function affix(){
    if(!d.gear.length){readOnly(text("请先准备可编辑的装备，租赁、临时和已锁定物品不列入。")+tools(["control/send","发放装备"]));return;}
    split(select("gcEquip","选择装备",d.gear.map((x,i)=>[i,(x.slot===65536+25?"副手光剑":x.slot>=65536?"穿戴 "+(x.slot-65536):"背包 "+x.slot)+" · "+itemName(x.item)])),()=>{
      const x=d.gear[asNum("gcEquip")],pick={item:x.item,slot:x.slot};
      const options=x.canEnhance?[["enhance",x.remodel?"智慧改造":x.weapon?"强化、增幅与锻造":"强化与增幅"]]:[];
      if(x.choices.length)options.push(["ability",x.remodel?"黑鸦改造遴选":"黑鸦圣者遴选"]);
      if(x.myth.length)options.push(["myth","神话词条"]);
      if(x.canLink||[1,3].includes(x.link))options.push(["echo","希洛克残香"]);
      if(x.ozma||x.link===4)options.push(["ozma","奥兹玛融合词条"]);
      const rank=x.remodel?"改造 +"+x.level:(attr[x.attribute]?.[1]||"打造")+" +"+x.level+(x.weapon?" · 锻造 "+x.forge:"");
      const light=grade=>x.lightValues.map((n,i)=>n+" 档"+(i&&grade<5+i?"（改造 +"+(5+i)+" 开启）":"")).join(" / ");
      const second=d.sirocco===3?(x.slot===65536+11?"穿戴三件希洛克装备，主武器残香第二行计入名望。":"三件齐全，作为主武器穿戴后残香第二行计入名望。"):
        "希洛克已穿戴 "+d.sirocco+" 件，需三件才计入主武器残香第二行名望。";
      let summary='<div class="gc-row">'+icon(names[x.item])+'<span>'+esc(itemName(x.item))+small(rank)+'</span></div>';
      if(!x.canEnhance)summary+=text(x.remodel&&x.material?"请先分离融合装备，再调整改造阶段。":"当前装备不支持调整打造或改造阶段。");
      if(x.echoHint)summary+=text(x.echoHint);
      if(x.light)summary+=text(x.lightValues.length?"光影词条 · "+light(x.level):"未读取到与本件匹配的光影词条。");
      if(x.material){
        const name=itemName(x.material);
        if(x.link===2)summary+=text("希洛克融合 · "+name+" · "+(!x.active?"未穿戴，不计羁绊名望。":x.partner?
            "名望羁绊已激活，配对材料 "+itemName(x.partner)+"，本件融合名望 116。":"名望羁绊未激活，本件融合名望 58。"));
        else if([1,3].includes(x.link))summary+=text("残香 · "+name+" · "+x.options.slice(0,2).join(" / ")+" 号。"+second);
        else if(x.link===4)summary+=text("奥兹玛融合 · "+name+" · "+x.options[0]+" 档。");
        else summary+=text("现有融合材料或词条与本件不符，不能在这里替换。");
      }
      if(!options.length){sub(summary);info("当前装备没有可修改的词条。");return;}
      sub(summary+select("gcMode","属性类型",options)+'<div id="gcDetail"></div>');
      function redraw(){
        let a=val("gcMode"),out=by("gcDetail");
        const commit=(extra,details,tip="",unchanged=false)=>propose({...pick,action:a,...extra},"保存"+selectedText("gcMode"),
          [["目标",selectedText("gcEquip")],...details],tip,unchanged?"当前选择与原值相同。":"");
        if(a==="enhance"){
          out.innerHTML=field("gcUpgrade",x.remodel?"改造阶段":"强化或增幅等级",x.level,0,x.maxLevel)+
             (x.remodel?"":select("gcAmp","属性",attr,x.attribute)+(x.weapon?field("gcForge","锻造",x.forge,0,8):""));
          update=()=>{
            const level=num("gcUpgrade"),type=x.remodel?0:asNum("gcAmp"),forge=x.weapon&&!x.remodel?num("gcForge"):0;
            const next=x.remodel?"改造 +"+level:selectedText("gcAmp")+" +"+level+(x.weapon?" · 锻造 "+forge:"");
            commit({level,type,forge},[["原打造",rank],["新打造",next],...(x.lightValues.length?[["光影词条",light(level)]]:[])],
              type!==x.attribute?"切换打造属性时，原属性附加值会清零。":"",level===x.level&&type===x.attribute&&(!x.weapon||forge===x.forge));
          };
        }else if(a==="ability"){
          const master=x.family==="Eternal"?"最高档":"同类最高档";
          out.innerHTML=select("gcLine","本版词条编号",[[0,"移除遴选"],...x.choices.map(o=>[o.id,"#"+o.id+(o.best?" · "+master+" #"+o.best:" · 最高档")])],x.ability)+btn("gcTop","升至"+master);
          by("gcTop").onclick=()=>{const v=x.choices.find(o=>o.id===asNum("gcLine"));if(v?.best)by("gcLine").value=v.best;update();};
          update=()=>commit({value:asNum("gcLine")},[["遴选",x.ability+" → "+selectedText("gcLine")]],"",x.ability===asNum("gcLine"));
        }else if(a==="myth"){
          out.innerHTML=x.myth.map((opts,i)=>select("gcMyth"+i,"词条 "+(i+1),opts.map(k=>[k,"档位 "+k]),x.values[i])).join("")+btn("gcTop","选各行最高编号");
          by("gcTop").onclick=()=>{x.myth.forEach((o,i)=>by("gcMyth"+i).value=Math.max(...o));update();};
          update=()=>{const rolls=x.myth.map((_,i)=>asNum("gcMyth"+i));commit({rolls},[["原编号",x.values.slice(0,rolls.length).join(" / ")||"未生成"],["新编号",rolls.join(" / ")]],"实际词条效果按客户端显示。",rolls.every((n,i)=>x.values[i]===n)&&x.values.slice(rolls.length).every(n=>!n));};
        }else if(a==="ozma"){
          const tier=(x.link===4?x.options:x.values)[0];
          out.innerHTML=select("gcTier","词条档位",nums(1,3," 档"),tier||1);
          update=()=>commit({tier:asNum("gcTier")},[["原档位",tier?tier+" 档":"未生成"],["目标档位",selectedText("gcTier")]],
            x.link===4?"同步修改拆分后材料的词条。":"修改本件的奥兹玛词条。",tier===asNum("gcTier"));
        }else{
          const mats=[[10316033,"无形残香"],[10319954,"协同残香"]].filter(([m])=>!x.material||m===x.material);
          out.innerHTML=select("gcMat","融合材料",mats,x.material)+pair(...[0,1].map(i=>select("gcEcho"+i,"第 "+(i+1)+" 行",nums(1,18," 号"),x.options[i])))+btn("gcTop","两行调至同类最高档");
          by("gcTop").onclick=()=>{for(let i=0;i<2;i++){let n=asNum("gcEcho"+i);by("gcEcho"+i).value=asNum("gcMat")===10316033?Math.ceil(n/3)*3:13+(n-1)%6;}update();};
          update=()=>commit({material:asNum("gcMat"),first:asNum("gcEcho0"),second:asNum("gcEcho1")},[["材料",selectedText("gcMat")],["双词条",val("gcEcho0")+" / "+val("gcEcho1")]],(x.material?"保留融合材料。":"GM 将直接添加融合，不扣除材料。")+
            second,x.material===asNum("gcMat")&&x.options[0]===asNum("gcEcho0")&&x.options[1]===asNum("gcEcho1"));
        }
        update();
      }
      on("gcMode",redraw);redraw();
    },["gcEquip"]);
 }
 function gift(){
   const outfit=panel==="closet",picked=[];
   const parts=["帽子","头发","脸部","上衣","下装","鞋子","胸部","腰部","皮肤","光环","武器","光环皮肤"];
   const part=n=>parts[n===24?11:n]||("部位 "+n);
   let query="";
   view((outfit?title("当前穿戴")+rows(d.worn.map(x=>kv(part(x.slot),itemName(x.itemId))))+
      text("装扮栏剩余 "+d.room+" 格。每个部位限一件，不改变当前穿戴。"):"")+
      '<div class="gc-tools">'+btn("gcPick",outfit?"选择装扮":"选择物品")+btn("gcClear","清空清单")+'</div>'+
      '<div id="gcGifts"></div>'+(outfit?select("gcDirect","发放方式",[[1,"装扮栏"],[0,"游戏邮箱"]]):text("最多九封邮件，装备、称号、勋章和装扮每件一封。称号、勋章和装扮不能附加普通强化、增幅或锻造。道具按填写数量发出。")),()=>{
         const items=picked.map(({item,hash},i)=>({itemId:item.id,kind:item.kind,count:outfit?1:num("cQty"+i),level:by("cLv"+i)?num("cLv"+i):0,
          attribute:by("cType"+i)?asNum("cType"+i):0,forge:by("cForge"+i)?num("cForge"+i):0,name:item.name,path:item.path,hash}));
         const total=picked.reduce((n,e,i)=>n+(e.item.kind==="道具"?1:items[i].count),0);
         const direct=outfit&&!!asNum("gcDirect");
         propose({action:"deliver",items,direct},direct?"发到装扮栏":"寄送物品",
          items.map(i=>[i.name+" #"+i.itemId,"× "+i.count+(i.level||i.attribute?" · "+attr[i.attribute][1]+" +"+i.level:"")+(i.forge?" · 锻 "+i.forge:"")]),
          (direct?"共 "+total+" 件。":"共 "+total+" 封邮件。")+"发放后不能通过快照撤销。",!items.length?"请先选择物品。":total>9?"每批最多 9 封邮件。":direct&&total>d.room?"装扮栏剩余空间不足，请减少物品或改用邮件。":"");
      });
   function refresh(){
     by("gcGifts").innerHTML=picked.map(({item:x},i)=>'<section class="gc-piece"><div class="gc-row">'+icon(x)+'<span>'+esc(x.name)+small(x.kind+" · #"+x.id)+'</span><button type="button" data-remove="'+i+'" class="textlink">移除</button></div>'+
       (outfit?"":x.kind==="装备"?pair(field("cQty"+i,"件数",1,1,9),field("cLv"+i,"强化 / 增幅 / 改造",0,0,31))+
       pair(select("cType"+i,"属性",attr),field("cForge"+i,"锻造 · 仅武器",0,0,8)):field("cQty"+i,"数量",1,1,x.kind==="道具"?1000000:1))+'</section>').join("");
     picked.forEach((p,i)=>{for(const [k,v] of Object.entries(p.fields||{}))if(by(k+i))by(k+i).value=v;});
     by("gcPick").disabled=picked.length>=9;update();
   }
   function save(){picked.forEach((p,i)=>{p.fields=Object.fromEntries(["cQty","cLv","cType","cForge"].filter(k=>by(k+i)).map(k=>[k,val(k+i)]));});}
   by("gcGifts").onclick=e=>{const b=e.target.closest("[data-remove]");if(!b)return;save();picked.splice(Number(b.dataset.remove),1);refresh();};
   by("gcPick").onclick=()=>chooseItem((item,hash,str)=>{query=str;save();picked.push({item,hash});refresh();},query);
   by("gcClear").onclick=()=>{picked.length=0;refresh();};refresh();
 }
function jade(){
    const namesCN=realJadeNames100;
    const terms=Object.fromEntries(d.real.map((o,i)=>[o.name,namesCN[i]]));
    const status="bleeding blind burn confuse curse freeze hold lightning poison sleep slow stone stun counter back_attack beast devil human organic spirit undead oddpower".split(" ");
    const cn="出血 失明 灼伤 混乱 诅咒 冰冻 束缚 感电 中毒 睡眠 减速 石化 眩晕 破招 背击 野兽 恶魔 人型 有机体 精灵 不死族 玉荣力".split(" ");
    status.forEach((k,i)=>{terms["add damage by "+k.replace("_"," ")]=cn[i]+"增伤";terms["add "+k+" resist"]=cn[i]+"抗性";terms["add "+k]="附加"+cn[i];terms["decrease "+k]="降低"+cn[i];});
    Object.assign(terms,{"super armor":"霸体","hold immune":"束缚免疫","dual hpmax physicaldefence":"HP 上限和物防","dual hpmax magicaldefence":"HP 上限和魔防","skill attack bonus":"技能攻击力","increase critical damage":"暴击伤害","increase damage":"伤害","all attack bonus":"所有攻击力","physical_magical attack":"物攻魔攻","equipment attack":"装备攻击力"});
    const colours={virtual_red:"红",virtual_blue:"蓝",virtual_green:"绿"};
    const tier=()=>select("gcFloor","来源阶",nums(1,18," 阶"),1);
    split(pair(select("gcMode","种类",[["ticket","司南"],["real","辟邪玉"],["other","玉荣"]]),tier()),()=>{
       const kind=val("gcMode"),ticket=kind==="ticket",floor=asNum("gcFloor");
       const list=ticket?d.tickets.filter(x=>x.floor===floor):d.jades.filter(x=>x.real===(kind==="real"));
       const name=x=>ticket?(x.party?"组队":"单人")+(x.special?" · 特殊":"")+(x.damaged?" · 破损":"")+(x.trade?" · 可交易":"")+" · "+itemName(x.itemId):x.name+" · "+itemName(x.itemId);
       if(!list.length){sub(text("该阶暂时没有可发放的票型。"));info("请切换来源阶。");return;}
       sub(select("gcJade","物品",list.map(x=>[x.itemId,name(x)]))+'<div id="gcRoll"></div>'+
         pair(select("gcDirect","发放方式",[[0,"发到邮箱"],[1,"放入专用栏"]]),field("gcQty","发放数量",1,1,9))+
         text("每份独立生成，专用栏已满时整批退回。当前未央物品共 "+d.owned.length+" 件。"));
       function draw(){
          const item=asNum("gcJade"),x=list.find(v=>v.itemId===item);
          by("gcRoll").innerHTML=ticket?text("司南各项附加属性按原表随机生成。"):
            pair(select("gcGen","词条方式",[[0,"按来源阶随机"],[1,"指定词条"]]),select("gcSeal","封装",x.seal?[[1,"初始封装"],[0,"不封装"]]:[[0,"不可封装"]]))+'<div id="gcLines"></div>';
          function options(){
            let custom=!ticket&&asNum("gcGen")===1;
            const pools=Array.from({length:ticket?0:x.rank},(_,i)=>x.real?d.real:d.other.filter(v=>v.mount===x.mounts[Math.min(i,x.mounts.length-1)]));
            if(!ticket)by("gcLines").innerHTML=custom?pools.map((pool,i)=>pair(
              select("gcId"+i,(colours[pool[0]?.mount]||"词条")+" "+(i+1),pool.map(o=>[o.id,"#"+o.id+" "+(terms[o.name]||o.name)]),pool[i%pool.length]?.id),
              '<div id="gcSlot'+i+'"></div>')).join("")+btn("gcMax","全部取上限")+text("输入整数档位，百分比效果以游戏显示为准。"):"";
            if(custom){
               function limits(i){
                 const o=pools[i].find(v=>v.id===asNum("gcId"+i));
                 by("gcSlot"+i).innerHTML=field("gcN"+i,o.minimum+" 至 "+o.maximum,o.maximum,o.minimum,o.maximum);
               }
               pools.forEach((_,i)=>{limits(i);on("gcId"+i,()=>limits(i));});
               by("gcMax").onclick=()=>{pools.forEach((_,i)=>limits(i));update();};
            }
            update=()=>{
               let args={action:"deliver",item,floor,quantity:num("gcQty"),direct:!!asNum("gcDirect"),seal:!ticket&&!!asNum("gcSeal")};
               if(custom)args.lines=pools.map((_,i)=>({id:asNum("gcId"+i),value:num("gcN"+i)}));
               const duplicate=custom&&!x.real&&new Set(args.lines.map(l=>l.id)).size!==args.lines.length;
               propose(args,"发放"+selectedText("gcMode"),[["物品",selectedText("gcJade")],["阶数",floor],["词条",custom?args.lines.map(l=>"#"+l.id+" × "+l.value).join("，"):"随机"],
                 ...(!ticket?[["封装",selectedText("gcSeal")]]:[]),["去向",selectedText("gcDirect")],["数量",args.quantity]],"发放后不能通过快照撤销。",duplicate?"同一件玉荣不能重复选择同一词条。":"");
            };
            update();
          }
          if(!ticket)on("gcGen",options);
          options();
       }
       on("gcJade",draw);draw();
    },["gcMode","gcFloor"]);
 }
 function post(){
    const chosen=new Set();
    const pending=d.messages.filter(m=>m.pending).length;
    view(text("最近 "+d.messages.length+" 封 · 待领 "+pending+" 封。收藏和待领附件不可删除。")+
         pair(select("gcFilter","状态",[["all","全部"],["open","待领取"],["done","无待领附件"]]),find("gcFind","邮件标题、编号、物品"))+
         '<div id="gcPosts"></div>',()=>{
       propose({action:"delete",ids:[...chosen]},"删除邮件",[["已选",chosen.size+" 封"],["邮件编号",[...chosen].join("、")||"—"]],"删除后不可恢复。",chosen.size?"":"请选择无待领附件的邮件。");
    });
    function describe(m){
      return [...m.items.map(x=>itemName(x.itemId)+" × "+fmt(x.count)),...(m.gold?["金币 "+fmt(m.gold)]:[]),...(m.cera?["点券 "+fmt(m.cera)]:[])].join("，");
    }
    const draw=gridPager(()=>d.messages.filter(m=>(val("gcFilter")==="all"||m.pending===(val("gcFilter")==="open"))&&
        (m.id+m.title+m.sender+describe(m)).includes(val("gcFind").trim())),8,"gcPosts",m=>
       '<label class="gc-row"><input type="checkbox" data-mail="'+esc(m.id)+'" '+(m.pending||m.saved?" disabled":"")+(chosen.has(m.id)?" checked":"")+'><span>'+
       esc(m.title||"无标题")+small("#"+m.id+" · "+m.sender+" · "+time(m.createdAt))+small(describe(m))+'</span><b>'+(m.saved?"收藏":m.pending?"待领":"可删")+'</b></label>');
    by("gcPosts").addEventListener("input",e=>{const id=e.target.dataset.mail;if(id)(e.target.checked?chosen.add(id):chosen.delete(id));});
    for(const k of ["gcFilter","gcFind"])on(k,()=>{chosen.clear();draw();});
 }
 function jobs(){
    const ids=new Set(),state=["未接取","进行中","已完成"];
    const kinds=Array.from(new Set(d.list.map(x=>x.grade))).sort();
    view(tools(["quest","等级范围完成与单项取消"])+find("gcFind","任务名、编号或前置")+
      pair(select("gcStatus","进度",[[3,"可管理"],[1,"进行中 / 可交付"],[0,"未接取"],[2,"已完成"],[4,"全部"]]),
           select("gcGrade","类型",[["","全部类型"],...kinds.map(g=>[g,gradeNames[g]||g])]))+
      select("gcCommand","批量操作",[["accept","批量接取"],["ready","标记可交付"],["complete","无奖励完成"]])+
      '<div class="gc-tools">'+btn("gcPage","选本页可操作项")+btn("gcNone","清空选择")+'</div><div id="gcJobs"></div>',()=>{
        const a=val("gcCommand");
        propose({action:a,ids:[...ids]},selectedText("gcCommand"),[["任务数",ids.size],["任务编号",[...ids].join("、")||"—"]],
          a==="complete"?"不发放任何任务奖励。":"服务端会重查前置、角色和互斥任务。需要实物或专用流程的任务保留原条件。",ids.size>64?"每批最多 64 项。":ids.size?"":"请选择任务。");
      });
    const filter=()=>d.list.filter(q=>{const s=asNum("gcStatus");return (s===4||s===3&&!q.why||s===q.state)&&(!val("gcGrade")||val("gcGrade")===q.grade)&&(questName(q.id)+" "+q.id+" "+q.prev.join(" ")).includes(val("gcFind").trim());});
    const draw=gridPager(filter,10,"gcJobs",q=>{
      const disabled=q.why||q.state===2||val("gcCommand")==="accept"&&q.state!==0||val("gcCommand")==="ready"&&(q.state!==1||q.left===0);
      return '<label class="gc-row"><input type="checkbox" data-quest="'+q.id+'" '+(disabled?"disabled":"")+(ids.has(q.id)?" checked":"")+'><span>'+
        esc(questName(q.id))+small("#"+q.id+" · Lv."+q.min+" · "+(gradeNames[q.grade]||q.grade)+(q.prev.length?" · 前置 "+q.prev.join(" / "):""))+
        small(q.why||(q.state===1?"剩余目标值 "+q.left:"提交时复核前置"))+'</span><b>'+(q.state===1&&!q.left?"可交付":state[q.state])+'</b></label>';
    });
    by("gcJobs").addEventListener("input",e=>{let n=Number(e.target.dataset.quest);if(n)(e.target.checked?ids.add(n):ids.delete(n));});
    for(const k of ["gcFind","gcStatus","gcGrade","gcCommand"])on(k,()=>{ids.clear();draw();});
    by("gcPage").onclick=()=>{by("gcJobs").querySelectorAll("input:not(:disabled)").forEach(i=>{if(ids.size<64){i.checked=true;ids.add(Number(i.dataset.quest));}});update();};
    by("gcNone").onclick=()=>{ids.clear();draw();update();};
 }
 function guild(){
   const groups=d.groups;
   if(!groups.length&&d.left<0){readOnly(text("本机还没有公会。请先在游戏内创建或加入公会。"));return;}
   split(select("gcGuild","选择公会",[...groups.map(g=>[g.id,g.name+" · "+g.rank+" Lv."+g.level]),...(d.left>=0&&!d.own?[[0,"当前角色退会冷却"]]:[])],d.own),()=>{
      const id=asNum("gcGuild"),g=groups.find(i=>i.id===id);
      if(!g){
        if(val("gcGuild")!=="0"||d.own||d.left<0){sub(text("当前没有可管理的公会。"));info("请刷新公会记录。");return;}
        sub(text("清除所选角色的退会等待时间。"),()=>propose({action:"cooldown"},"清除冷却",[["角色",role.name]]));return;
      }
      sub(select("gcAction","操作",[["update","修改公会数据"],...(g.promotion?[[ "finish","立即完成进行中的升级"]]:[])])+
       '<div id="gcGuildEdit"></div>'+title("公会成员")+rows(g.members.map(m=>kv(m.name+(m.leader?" · 会长":""),"Lv."+m.level,"本周 "+m.points+" · 本月 "+m.monthly))));
      function render(){
        const finish=val("gcAction")==="finish";
        by("gcGuildEdit").innerHTML=finish?text("原定完成时间 "+time(g.promotion)):pair(field("gcXP","经验",g.xp,0,g.maxXp),field("gcFunds","资金",g.funds,0,g.maxFunds))+
        field("gcCrystal","结晶体",g.crystals,0,5000)+select("gcMember","调整本周贡献",[[0,"不调整"],...g.members.map(m=>[m.id,m.name])])+'<div id="gcPoints"></div>';
        if(!finish)on("gcMember",()=>{
          const m=g.members.find(x=>x.id===asNum("gcMember"));
          by("gcPoints").innerHTML=m?field("gcPoint","本周贡献",m.points,0,1000000):"";
        });
        update=()=>{
           const args={action:val("gcAction"),id},details=[["公会",g.name]];
           if(!finish){
              Object.assign(args,{xp:num("gcXP"),funds:num("gcFunds"),crystals:num("gcCrystal")});
              details.push(["经验",fmt(args.xp)],["资金",fmt(args.funds)],["结晶体",fmt(args.crystals)]);
              if(by("gcPoint")){args.member=asNum("gcMember");args.points=num("gcPoint");details.push([selectedText("gcMember"),"周贡献 "+fmt(args.points)]);}
           }
           propose(args,selectedText("gcAction"),details,"公会改动影响全体成员，请核对操作范围。");
        };update();
      }
      on("gcAction",render);render();
   },["gcGuild"]);
 }
function challenges(){
    view(select("gcReset","刷新分组",[["raids","攻坚次数"],["week","周常次数"],["daily","今日特奖"],["all","全部三组"]])+
       title("攻坚 · 今日 / 本周已用")+rows(d.raids.map(r=>kv(r.label,r.daily+" / "+r.weekly,r.label==="希洛克"&&d.hard?"困难已通关":"")))+
       title("周常与特奖 · 已用 / 上限")+rows([kv("希洛克征战",d.run+" / "+d.week,"今日 / 本周"),
         kv("启示之夜 · 角色今日入场",d.daily[21]+" / 2"),kv("启示之夜 · 账号本周入场",d.weekly+" / 6"),
         kv("启示之夜 · 账号本周奖励",d.weeklyRewards+" / 6"),
         ...d.counts.map(x=>kv(x.label,x.value+" / "+x.limit)),
         ...[[28,"根特皇宫",6],[10,"无底坑道",3],[11,"记忆之地",3],[12,"痛苦地下室",2],[13,"暗黑神殿",2],[26,"永恒大陆困难首领",3]]
           .map(([n,name,limit])=>kv("每日特奖 · "+name,d.daily[n]+" / "+limit))])+tools(["counter","单项调整"]),
       ()=>{
         const action=val("gcReset"),details=[["范围",selectedText("gcReset")]];
         if(action==="week"||action==="all")details.push(["启示之夜 · 角色今日入场",d.daily[21]+" → 0"],
             ["账号本周入场",d.weekly+" → 0"],["账号本周奖励",d.weeklyRewards+" → 0"]);
         propose({action},"刷新"+selectedText("gcReset"),details,"清除所选组已用次数，保留历史成就及未领记录。",d.busy?"有未结算的副本，请先完成或放弃。":"");
       });
 }
 function maps(){
   readOnly(find("gcFind","输入副本、区域、地图或任务编号")+text("显示入场表的难度、最低疲劳和基础消耗。免疲劳时不检查最低疲劳。区域前置、名望、倍率和专用玩法费用按实际入场判定。")+
     '<div id="gcMaps"></div>'+tools(["control/jobs","查询前置任务"],["control/challenges","攻坚与周常"]));
   const draw=gridPager(()=>d.maps.filter(x=>[x.id,x.gate,...x.active,...x.required,x.locked,...(x.mazes||[]).flatMap(m=>[m.maze,m.first,m.boss])].some(v=>String(v).includes(val("gcFind").trim()))),12,"gcMaps",x=>{
     const diff=x.fixedDifficulty>=0?"固定 "+x.fixedDifficulty:"难度 "+range(0,7).filter(i=>x.difficultyMask&(1<<i)).join(" / ");
     const fee=(x.fatigue>0?"最低疲劳 "+x.fatigue+" · ":"")+
       (x.free?"通用入场免扣":"入场基础消耗 "+x.startCost+(x.linked?" · 关联入口按玩法结算":""));
     return kv("#"+x.id+" · 区域 "+x.gate,diff,"Lv."+x.level+" · "+fee+
       (x.required.length?" · 需完成 "+x.required.map(questName).join(" 或 "):"")+
       (x.locked?" · 需完成 "+questName(x.locked):"")+
       (!x.activeOk?" · 需接取并满足前置 "+x.active.map(questName).join(" 或 "):"")+
       (x.mazes||[]).map(m=>" · 迷宫 "+m.maze+" · "+m.rooms+" 房 · "+m.first+" → "+m.boss).join(""));
   });
   on("gcFind",draw);
 }
 function team(){
   const hasId=id=>id>0&&id!==4294967295;
   const seats=a=>a?.map(s=>hasId(s.character)?"角色 "+s.character:hasId(s.mercenary)?"佣兵 "+s.mercenary:"空位").join("、")||"未编队";
   readOnly(rows([kv(d.name||"未命名冒险团","Lv."+d.level,fmt(d.characterCount)+" 角色 · 登录 "+fmt(d.loginDays)+" 天"),
       kv("经验",fmt(d.experience),"成长胶囊 "+fmt(d.capsule)),kv("冒险硬币",fmt(d.coins),"点数 "+fmt(d.points)+" · 荣耀 "+fmt(d.glory))])+
       title("佣兵 · "+d.mercenaries.length)+rows(d.mercenaries.map(m=>kv("#"+m.id+" · 职业 "+m.job+" / "+m.grow,"品级 "+m.grade+" · 经验 "+fmt(m.exp),
        "已领奖至 "+m.rewardLevel+" 级 · 下次休整 "+(m.nextRest/60)+" 分钟 · "+(m.busy?"出战中":m.rest*1000>Date.now()?"休息至 "+time(m.rest):"可用"))))+
       title("编队")+rows([kv("当前编队",seats(d.current?.seats)),...d.presets.map(p=>kv(p.name||"队伍 "+p.index,seats(p.seats)))])+
       title("讨伐中")+rows(d.runs.map(r=>kv("副本 #"+r.dungeon,r.ready?"可结算":"进行中",seats(r.seats)+" · "+time(r.startedAt)+" 至 "+time(r.endsAt))))+
       title("已通关区域")+text(d.cleared.join("、")||"暂无记录")+tools(["control/guild","公会管理"]));
 }
 ({role:profile,bag,cargo:bag,affix,damage,send:gift,closet:gift,jade,post,jobs,guild,maps,team,challenges,rates,perks})[panel]();
};
