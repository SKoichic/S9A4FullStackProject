"use strict";
// 桌面端负责连接本区服务，网页只发送明确的管理动作。所有回传文本按纯文本显示。
(() => {
  const host=window.chrome?.webview, by=id=>document.getElementById(id);
  const editor=by("editor"), review=by("review");
  const esc=v=>String(v??"").replace(/[&<>"']/g,c=>({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;","'":"&#39;"}[c]));
  const fmt=n=>Number(n).toLocaleString("zh-CN");
  const max=2147483647, num=id=>by(id).valueAsNumber, val=id=>by(id).value;
  const valid=(n,min=1,top=max)=>Number.isSafeInteger(n)&&n>=min&&n<=top;
  const pair=(a,b)=>'<div class="two">'+a+b+'</div>';
  const field=(id,label,value="",min=1,upper=max)=>'<label>'+label+'<input id="'+id+'" type="number" inputmode="numeric" min="'+min+'" max="'+upper+'" step="1" required class="control" value="'+esc(value)+'"></label>';
  const choice=(id,label,rows,active)=>'<label>'+label+'<select id="'+id+'" class="control">'+rows.map(([key,name])=>'<option value="'+esc(key)+'"'+(String(active)===String(key)?' selected':'')+'>'+esc(name)+'</option>').join("")+'</select></label>';
  const table=rows=>'<dl>'+rows.map(([key,value])=>'<div><dt>'+esc(key)+'</dt><dd>'+esc(value)+'</dd></div>').join("")+'</dl>';
  const btn=(id,text)=>'<button type="button" id="'+id+'" class="btn">'+esc(text)+'</button>';
  const time=iso=>new Date(iso).toLocaleString("zh-CN",{hour12:false});
  const who=()=>role?role.name+" · #"+role.characterId:"";
  const tabs=new Set(["control",...Array.from(by("links").querySelectorAll("a"),a=>a.hash.slice(1))]);
  let panel="role",tab="mail",selected=0,snapshot=null,role=null,data=null,task=null,queued=false,writing=false,mode=null;
  let activeHash="#mail",reselect=false,selectedKey="";
  const roleKey=c=>JSON.stringify([c.characterId,c.accountId,c.name,c.job,c.Created??c.created]);
  const routeHash=()=>location.hash||"#mail";
  const rates=()=>tab==="control"&&panel==="rates";
  const globalScope=()=>tab==="event"||rates();
  const targetId=()=>globalScope()?0:role?.characterId;
  const canSearchItems=()=>!!role&&["mail","batch","control"].includes(tab);
  let serial=0,buildReview=null;
  let questOptions={awaken:false,faction:0},questDraft=null,lastBatch=null,batchNotices=null;
  const attrs=["强化","增幅 · 体力","增幅 · 精神","增幅 · 力量","增幅 · 智力"];
  const attrChoices=attrs.map((s,i)=>[i,s]);
  function editWarning(){
    if(role?.online&&!role.inTown)return "请结束副本或攻坚，回到城镇后刷新。";
    if(role&&tab==="control"&&!rates()){
      const other=snapshot.people.find(c=>c.online&&c.characterId!==selected&&(panel==="guild"||c.accountId===role.accountId));
      if(other)return "相关角色 #"+other.characterId+" 在线，请等该角色离线后刷新。";
    }
    return "";
  }
  const gradeNames={epic:"主线",achievement:"成就",side:"外传",title:"称号",sub:"子任务",episode:"剧情",mission:"使命",
    daily:"日常","daily mission":"每日任务",automission:"自动任务","auto daily mission":"自动日常","common unique":"普通",
    "normaly repeat":"重复",special:"特殊",realization:"觉醒","op hope mission":"代号希望",urgent:"紧急",wedding:"婚礼",
    "special daily schedule":"活动日常",system:"系统",invisible:"隐藏"};
  const questName=id=>window.cnQuestNames[id]||("任务 #"+id);
  const eventView={id:null,query:"",filter:"all"};
  let eventPanel=null;
  function showInfo(text,error=false) {
    by("feedback").hidden=!text;
    by("feedback").textContent=text;
    by("feedback").classList.toggle("gm-problem",error);
  }
  function lock(value) {
    by("workspace").setAttribute("aria-busy",String(value));
    by("reloadGm").disabled=value;
    by("person").disabled=value||!snapshot?.people?.length||globalScope()||tab==="records";
    editor.inert=review.inert=value;
    if(by("eventEdit"))by("eventEdit").inert=value;
    document.querySelector(".sidebar").inert=writing;
    document.querySelector(".gm-chapter .tabs").inert=writing;
    document.querySelector(".hall-nav").inert=writing;
  }
  function prepare(content) {
    const id=Date.now()+"-"+(++serial),json=JSON.stringify({...content,id});
    // LauncherWindow 去掉 gm: 前缀后，LauncherGm 按 UTF-16 长度判定。
    if(json.length>16000)throw new Error("请求内容太长，尚未提交。请减少本次操作的内容。");
    return {id,json};
  }
  function request(content,packet=prepare(content)) {
    if(!host)return Promise.reject(new Error("请从工作区的 100CN 启动器打开 GM 管理。"));
    if(task)return Promise.reject(new Error("上次操作尚未完成。"));
    const {id,json}=packet;
    return new Promise((resolve,reject)=>{
      // 第一次读取可能要先补齐合包。写入和单次核对仍用原时限，均不重发。
      const timer=setTimeout(()=>{
        if(task?.id!==id)return;
        task=null;
        reject(new Error("未收到服务回复。请点击刷新核对实际结果，避免重复操作。"));
      },(content.kind==="search"||content.kind==="load")?600000:120000);
      task={id,kind:content.kind,resolve,reject,timer};
      try{
        host.postMessage("gm:"+json);
        // full-prepare 用一次性票据作批号。丢回执后刷新也先查询原批次，绝不重用旧票写入。
        if(content.kind==="write"&&content.op==="full-prepare")lastBatch=content.ticket;
      }
      catch(e){clearTimeout(timer);task=null;reject(e);}
    });
  }
  host?.addEventListener("message",event=>{
    const msg=event.data;
    if(msg?.type==="gmReady"){
      if(!task&&!writing&&!snapshot&&tabs.has(tab)&&routeHash()===activeHash)void load();
      return;
    }
    if(msg?.type!=="gm"||!task||task.id!==msg.id)return;
    const t=task;task=null;clearTimeout(t.timer);
    if(msg.error)t.reject(new Error(msg.error));else t.resolve(msg.data);
  });
  function dialog(title,html) {
    if(by("pop").open)by("pop").close();
    by("ptitle").textContent=title;
    by("pbody").innerHTML=html;
    by("pop").showModal();
  }
  function screen(title,subtitle,html) {
    editor.innerHTML="<h1>"+esc(title)+"</h1><p>"+esc(subtitle)+'</p><div class="fields">'+html+"</div>";
  }
  function full(title,message) {
    review.hidden=true;by("workspace").classList.add("gm-single");
    screen(title,message,"");
  }
  function preview({op,args,rows,warning="",action,info="",stillCurrent,accountScope=false}) {
    const ticket=snapshot?.ticket,characterId=targetId();
    if(!ticket||characterId==null)warning="请刷新数据后再操作。";
    const target=globalScope()?"本机全部角色":(accountScope||tab==="control"&&args?.accountWide)?who()+" 所在账号":who();
    const details=[["操作对象",target],...rows];
    review.innerHTML="<h3>"+glyph("eye")+"操作核对</h3>"+table(details)+
      '<p class="'+(warning?"amber":"gm-note")+'" role="status">'+esc(warning||info)+'</p>'+
      '<button type="button" class="btn primary" id="applyGm" '+(warning?"disabled":"")+'>'+esc(action)+'</button>';
    const apply=by("applyGm");
    const current=()=>!warning&&!task&&!writing&&ticket&&snapshot?.ticket===ticket&&
      characterId===targetId()&&routeHash()===activeHash&&apply===by("applyGm")&&(!stillCurrent||stillCurrent());
    apply.onclick=()=>{
      if(!current())return;
      const command={kind:"write",ticket,op,args,characterId};
      dialog("确认"+action+"？",table(details)+'<p class="amber">'+esc(info||"本次操作会保存到本机存档。")+
        '</p><div class="gm-actions">'+btn("goBack","返回修改")+'<button class="btn primary" type="button" id="confirmGm">确认'+esc(action)+'</button></div>');
      by("goBack").onclick=()=>by("pop").close();
      by("goBack").focus();
      by("confirmGm").onclick=()=>{
        by("confirmGm").disabled=true;by("pop").close();
        if(!current())return;
        void submit(command,target);
      };
    };
  }
  async function submit(command,owner=who()) {
    if(task||writing||!command.ticket||command.ticket!==snapshot?.ticket||
       command.characterId!==targetId()||routeHash()!==activeHash)return;
    let packet,notice="";
    try{packet=prepare(command);}catch(e){showInfo(e.message,true);return;}
    writing=true;lock(true);showInfo("正在提交，请稍候…");
    snapshot.ticket=null;
    try{
      const result=await request(command,packet);
      writing=false;
      if(typeof result?.message!=="string"||!result.message.trim())throw Error("未收到有效的操作回执。");
      notice=owner+"　"+result.message;
      if(result.batch)lastBatch=result.batch;
      if(command.op==="full-mail")batchNotices={batch:result.batch,rows:new Map((result.notices||[]).map(x=>[x.characterId,x]))};
      if(command.op==="quest-level")questOptions={awaken:false,faction:0};
      if(tab==="quest")questDraft=null;
      await load(notice,result.eventRevision,result.refreshInterrupted===true||result.partial===true);
    }catch(e){
      // 保存回执已到达后，页面重绘或解锁失败都不能改写投递结果。
      writing=false;
      if(snapshot)snapshot.ticket=null;
      if(by("applyGm"))by("applyGm").disabled=true;
      const reason=String(e?.message||"未收到有效的操作回执。");
      showInfo(notice?notice+"　页面更新中断，请刷新核对，勿重复提交。":
        reason+(reason.includes("避免重复")?"":"　请先刷新核对结果，避免重复提交。"),true);
      lock(false);
      by("reloadGm").focus();
    }
  }
  async function load(success="",eventRevision=null,alert=false) {
    if(writing||!tabs.has(tab))return;
    if(task){queued=true;return;}
    queued=false;buildReview=null;clearEventPanel();
    snapshot=role=data=null;
    review.replaceChildren();
    if(by("pop").open)by("pop").close();
    by("pbody").replaceChildren();
    const view=tab,section=panel,wanted=globalScope()?0:selected;
    lock(true);
    showInfo(success,alert);
    by("workspace").scrollTop=review.scrollTop=0;
    by("connection").textContent="正在读取";
    by("connection").title="";
    if(view==="event")by("eventVersion").textContent="读取活动中…";
    full("正在读取"+(view==="records"?"操作记录":"本机数据"),view==="records"?"":"首次打开会自动准备本机服务。");
    try{
      const result=await request({kind:"load",tab:view,characterId:wanted,...(view==="quest"?questOptions:view==="control"?{panel:section}:{})});
      if(queued||tab!==view||panel!==section||routeHash()!==activeHash)return;
      if(view==="records"){
        by("connection").textContent="本次会话";
        by("person").replaceChildren(new Option("全部角色","0"));by("who").textContent="";
        records(result.records);return;
      }
      snapshot=result;data=result.data;
      if(view==="event"){
        role=null;
        by("person").replaceChildren(new Option("全部角色","0"));
        by("who").textContent="";
        by("connection").textContent="本地单机 · 全服";
        by("connection").title="活动设置对本机全部角色生效";
        const revision=data.revisionText??String(data.revision);
        by("eventVersion").textContent="配置版本 "+revision;
        if(eventRevision!=null){
          if(revision===eventRevision)showInfo(success+" 已重新读取。");
          else showInfo(success+" 当前已变为版本 "+revision+"，请核对最新设置。",true);
        }
        by("workspace").classList.remove("gm-single");review.hidden=false;
        eventPanel=mountGmEvents({data,view:eventView,by,esc,btn,screen,preview,review,dialog,showInfo});
        return;
      }
      if(rates()){
        if(data?.panel!=="rates"||result.selected!==0)throw Error("全服设置数据不符，请刷新。");
        by("person").replaceChildren(new Option("全部角色","0"));
        by("who").textContent="";
        by("connection").textContent="本地单机 · 全服";
        by("connection").title=result.backend;
      }else{
        // 刷新或切页后不能把失效的目标改成另一人，必须主动选角。
        const people=result.people,person=by("person");
        role=!reselect&&(!wanted||wanted===result.selected)?people.find(c=>c.characterId===result.selected):null;
        if(role&&selectedKey&&roleKey(role)!==selectedKey)role=null;
        gmBattle100.selectRole(role?.characterId);
        person.replaceChildren(...people.map(c=>new Option(c.name+" · #"+c.characterId+" · Lv."+c.level,String(c.characterId))));
        by("connection").textContent="本地单机 · "+people.length+" 个角色";
        by("connection").title="当前存储方式　"+result.backend;
        if(!role){
          snapshot.ticket=null;data=null;mode=null;lastBatch=null;questOptions={awaken:false,faction:0};
          reselect=reselect||!!wanted||people.length>0;
          const label=people.length?(wanted?"请重新选择角色":"请选择角色"):"暂无角色";
          const blank=new Option(label,"0");blank.disabled=true;
          person.prepend(blank);person.value="0";
          by("who").textContent=label;
          full(label,people.length?(wanted?"原角色已失效，请在上方重新选择角色。":"请在上方按名称与编号选择操作对象。"):
            "从首页进入游戏，创建角色后再回到这里刷新。");
          return;
        }
        selected=role.characterId;selectedKey=roleKey(role);person.value=String(selected);
        by("who").innerHTML='<span>#'+role.characterId+'</span><span class="'+(role.online?"gm-online":"")+'">'+(role.online?(role.inTown?"城镇在线":"副本或切换中"):"角色离线")+'</span>';
      }
      by("workspace").classList.remove("gm-single");review.hidden=false;
      if(tab==="control"){
        by("workspace").scrollTop=0;
        if(data?.panel!==section)throw Error("控制台项目已变化，请刷新。");
        mountGmPanel({role,panel:data.panel,data:data.data,names:result.names||{},editor,review,by,esc,num,val,fmt,valid,
          field,choice,pair,btn,screen,dialog,table,showInfo,chooseItem,preview,editWarning,questName,gradeNames,setReview:fn=>{buildReview=fn;}});
      }else ({mail,money,grow,quest,counter,gear,undo,batch,debug})[tab]();
      buildReview?.();
    }catch(e){
      if(queued||tab!==view||panel!==section||routeHash()!==activeHash)return;
      snapshot=role=data=buildReview=null;
      review.replaceChildren();
      if(view==="event"){clearEventPanel();by("eventVersion").textContent="等待读取";}
      by("connection").textContent="读取未完成";
      by("person").replaceChildren(new Option("等待读取","0"));
      by("who").textContent="";
      full("暂时无法读取本机数据",e.message);
      if(success)showInfo(success+"　最新数据尚未读取，请点刷新核对。",true);
    }finally{
      lock(false);
      // 写入已返回时允许切页。后续读取若被切页替换，仍保留带原对象的回执。
      if(queued){queued=false;void load(success,eventRevision,alert);}
      else if(document.activeElement===by("toolQuery")&&!val("toolQuery")){
        editor.querySelector("input:not(:disabled):not([type=checkbox]),select:not(:disabled)")?.focus({preventScroll:true});
      }
    }
  }
  by("person").onchange=()=>{
    const id=Number(val("person"));
    const choice=snapshot?.people.find(c=>c.characterId===id);
    if(task||writing||globalScope()||!choice)return;
    selectedKey=roleKey(choice);
    selected=id;reselect=false;mode=directMode();questOptions={awaken:false,faction:0};questDraft=null;lastBatch=null;batchNotices=null;void load();
  };
  by("reloadGm").onclick=()=>{
    if(task||writing)return;
    if(eventPanel?.dirty())eventPanel.discard("刷新",()=>void load());
    else void load();
  };
  editor.addEventListener("input",()=>{if(tab!=="event")buildReview?.();});

  function chooseItem(onPick,firstText){
    if(task||writing||!canSearchItems())return;
    if(!snapshot?.ticket){showInfo("请刷新数据后再查找物品。",true);return;}
    dialog("从当前 PVF 选择物品",'<div class="gm-finder">'+
      '<div class="gm-filter"><input class="control" id="itemQuery" type="search" autocomplete="off" aria-label="物品名称、首字母或编号" maxlength="60" placeholder="名称、编号或首字母，如 ds 搜斗神" value="'+esc(firstText)+'">'+
      '<select class="control" id="itemType" aria-label="物品类别"><option value="">全部类别</option><option>装备</option><option>道具</option><option>宠物</option><option>皮肤</option></select>'+
      btn("itemSearch","搜索")+'</div><div class="gm-source" role="status" id="itemStatus">按回车搜索。输入两个以上字母可匹配常用汉字首拼和英文单词首字母。</div>'+
      '<div class="gm-items" id="items"></div><div class="gm-paging" hidden id="itemPages">'+btn("itemPrev","上一页")+
      '<span id="itemCount"></span>'+btn("itemNext","下一页")+'</div></div>');
    const popup=by("pop"),input=by("itemQuery"),kind=by("itemType"),find=by("itemSearch");
    const out=by("items"),status=by("itemStatus"),pager=by("itemPages"),ticket=snapshot.ticket;
    let page=null,searchId=null;
    const waiting="正在完成物品索引，完成后可以继续操作。";
    const activeSearch=()=>input.isConnected&&snapshot?.ticket===ticket&&canSearchItems()&&routeHash()===activeHash;
    const clear=()=>{page=null;out.replaceChildren();pager.hidden=true;status.removeAttribute("title");status.textContent="按回车或点击搜索。";};
    async function search(offset=0){
      if(task||writing||queued||!input.isConnected||!popup.open||snapshot?.ticket!==ticket)return;
      clear();
      const query=input.value.trim();
      if(!query){input.focus();status.textContent="请输入名称、首字母或编号。";return;}
      input.disabled=kind.disabled=find.disabled=true;
      lock(true);
      status.textContent="正在读取当前 PVF，首次建立索引需要一些时间…";
      status.setAttribute("aria-busy","true");
      try{
        const resultTask=request({kind:"search",ticket,query,category:kind.value,offset});
        searchId=task?.id;
        const result=await resultTask;
        if(queued||!activeSearch()||!popup.open)return;
        page=result;
        status.textContent=result.origin+" · 已收录 "+fmt(result.size)+" 项 · 匹配 "+fmt(result.total)+" 项";
        status.title="PVF SHA-256 "+result.hash;
        if(!result.items.length){
          out.innerHTML="<p>没有找到。可改用中文名或编号，核对物品类别和 MOD 启用状态。</p>";
          return;
        }
        out.innerHTML=result.items.map((x,i)=>'<button class="gm-item" type="button" data-index="'+i+'" title="'+esc(x.path)+'">'+
          (x.icon?'<img class="gm-icon" alt="'+esc(x.kind)+'" src="'+esc(x.icon)+'">':'<span class="gm-kind">'+esc(x.kind)+'</span>')+'<span class="gm-item-name">'+esc(x.name)+(x.mod?'<small>'+esc(x.mod)+'</small>':'')+
          '</span><span class="gm-number">#'+x.id+'</span><span class="gm-choose">选用</span></button>').join("");
        out.scrollTop=0;
        const end=offset+result.items.length;
        pager.hidden=result.total<=result.pageSize;
        by("itemPrev").disabled=!offset;
        by("itemNext").disabled=end>=result.total;
        by("itemCount").textContent=fmt(offset+1)+" – "+fmt(end)+" / "+fmt(result.total);
      }catch(e){status.textContent=e.message;}
      finally{
        status.removeAttribute("aria-busy");
        input.disabled=kind.disabled=find.disabled=false;
        lock(false);
        if(queued){queued=false;void load();}
        else if(input.isConnected&&popup.open)input.focus();
        else if(!popup.open&&activeSearch()&&by("feedback").textContent===waiting)showInfo("");
        searchId=null;
      }
    }
    out.onclick=e=>{
      const b=e.target.closest("button[data-index]"),item=b&&page?.items[Number(b.dataset.index)];
      if(!item||!page||task||writing||queued||!input.isConnected||!popup.open||snapshot?.ticket!==ticket)return;
      popup.close();
      onPick(item,page.hash,input.value);
    };
    popup.addEventListener("close",()=>{
      if(searchId&&task?.id===searchId&&task.kind==="search"&&activeSearch())showInfo(waiting);
    },{once:true});
    by("itemPrev").onclick=()=>page&&search(Math.max(0,page.offset-page.pageSize));
    by("itemNext").onclick=()=>page&&search(page.offset+page.pageSize);
    find.onclick=()=>search();
    input.oninput=clear;
    input.onkeydown=e=>{if(e.key==="Enter"&&!e.isComposing){e.preventDefault();void search();}};
    kind.onchange=()=>{if(input.value.trim())void search();};
    input.focus();
    if(firstText.trim())void search();
  }
  const itemLimit=o=>o?.maxCount??(o?.canEdit?1:max);
  const itemHint=o=>o?.unavailable?"租赁、临时或已停用装备不能发放。":
    itemLimit(o)<max?"每项限 "+fmt(itemLimit(o))+" 件。":"";
  function mail(){
    let chosen=null,options=null;
    screen("单件入包","搜索物品或填写编号。角色在城镇时直接刷新，离线时下次进入角色可见。",
      '<div class="gm-lookup"><input class="control" type="search" id="mailQuery" maxlength="60" autocomplete="off" aria-label="物品名称" placeholder="名称、首字母或编号，含已启用的 MOD 物品">'+btn("searchItem","查找物品")+'</div>'+
      '<div id="mailPicked" role="status" hidden></div>'+
      pair(field("itemId","物品编号"),field("count","数量",1))+
      field("mailGold","附带金币",0,0)+
      '<button class="textlink" id="inbox" type="button">'+glyph("mail")+'查看历史收件箱'+glyph("next")+'</button>'+
      '<div class="gc-links"><a class="gc-link" href="#batch">批量入包</a><a class="gc-link" href="#control/send">多件入包</a><a class="gc-link" href="#control/post">邮件管理</a></div>');
    const inspectItem=(id,focus=false)=>{
      if(!valid(id))return;
      void inspect("item-options",{itemId:id},o=>{
        if(o.itemId!==id||num("itemId")!==id)return;
        options=o;by("count").max=itemLimit(o);buildReview();
        if(focus)queueMicrotask(()=>{if(tab==="mail"&&options===o&&by("itemId")&&num("itemId")===id){by("count").focus();by("count").select();}});
      });
    };
    by("searchItem").onclick=()=>chooseItem((item,hash,query)=>{
      chosen={hash,name:item.name,path:item.path};
      const picked=by("mailPicked");
      picked.hidden=false;
      picked.innerHTML=(item.icon?'<img class="gm-icon" alt="" src="'+esc(item.icon)+'">':glyph("box"))+
        '<b>'+esc(item.name)+'</b><span>'+esc(item.kind)+' · #'+esc(item.id)+'</span>';
      by("mailQuery").value=query;by("itemId").value=item.id;
      options=null;by("count").max=max;buildReview();inspectItem(item.id,true);
    },val("mailQuery"));
    by("mailQuery").onkeydown=e=>{if(e.key==="Enter"&&!e.isComposing){e.preventDefault();by("searchItem").click();}};
    by("itemId").oninput=()=>{chosen=options=null;by("count").max=max;by("mailPicked").hidden=true;};
    by("itemId").onchange=()=>inspectItem(num("itemId"));
    by("inbox").onclick=()=>inspect("inbox",{},data=>{
      const html=data.mails.map(m=>{
        const state=m.claimed?"已领取":m.expired?"已过期":m.read?"已读":"未读";
        const items=m.items.map(i=>"物品 #"+i.itemId+" × "+fmt(i.count)+(i.claimed?"（已领取）":""));
        if(m.gold)items.push("金币 "+fmt(m.gold));
        if(m.cera)items.push("点券 "+fmt(m.cera));
        const number=Number.isSafeInteger(m.mailId)?"#"+m.mailId+" · ":"";
        return '<details><summary>'+number+esc(m.title||"无标题")+'　<small>'+state+'</small></summary>'+
          '<p>'+esc(m.sender)+' · '+esc(time(m.createdAt*1000))+'</p><p>'+esc(m.body)+'</p><b>'+esc(items.join("　"))+'</b></details>';
      }).join("");
      dialog("收件箱 · "+role.name,'<p>共 '+data.total+' 封，最多显示最近 200 封。</p><div class="gm-scroll">'+(html||"<p>还没有邮件。</p>")+"</div>");
    });
    buildReview=()=>{
      const itemId=num("itemId"),count=num("count"),gold=num("mailGold");
      const warning=editWarning()||(!valid(itemId)?"请查找物品或填写编号。":options?.unavailable?itemHint(options):
        !valid(count,1,itemLimit(options))?"数量必须是正整数。"+itemHint(options):!valid(gold,0)?"请填写有效的附带金币。":"");
      preview({op:"mail",args:{itemId,count,gold,...(chosen?{selection:chosen}:{})},action:"直接入包",warning,
        rows:[...(chosen?[["已选名称",chosen.name]]:[]),["物品",valid(itemId)?"#"+itemId+" × "+(valid(count)?fmt(count):"—"):"待填写"],["附带金币",valid(gold,0)?fmt(gold):"—"]],
        info:itemHint(options)+"装备无强化或增幅。物品和金币一起入账，空间不足或余额超限时整单不发。发放后不能撤销。"});
    };
  }
  function walletWarning(){
    const other=snapshot.people.find(c=>c.accountId===role.accountId&&c.characterId!==selected&&c.online);
    return other?"同账号角色 #"+other.characterId+" 在线。请先切换到该角色或等其离线后刷新。":"";
  }
  function money(){
    screen("金币与点券","金币归当前角色，点券由同账号所有角色共用。城镇或离线时可修改。",
      '<div class="gm-balances"><span>金币<b>'+fmt(data.gold)+'</b></span><span>账号点券<b>'+fmt(data.cera)+'</b></span></div>'+
      pair(choice("currency","类型",[["gold","角色金币"],["cera","账号点券"]],mode),choice("method","调整方式",[["add","增加"],["set","设置余额"]]))+
      field("balance","数量","",0));
    buildReview=()=>{
      const op=val("currency"),set=val("method")==="set",amount=num("balance"),before=data[op],after=set?amount:before+amount;
      mode=op;
      const shared=op==="cera";
      const warning=editWarning()||(shared&&walletWarning())||(!valid(amount,set?0:1)?(set?"请填写目标余额，可以为 0。":"请填写增加的正整数。"):!valid(after,0)?"余额不能超过 2,147,483,647。":before===after?"余额没有变化。":"");
      preview({op,args:{amount,set},action:set?"设置余额":"增加余额",warning,accountScope:shared,
        rows:[["类型",shared?"账号点券":"角色金币"],["当前余额",fmt(before)],["调整后",valid(after,0)?fmt(after):"—"]],
        info:shared?(set?"将覆盖同账号所有角色的共用点券余额。":"将增加同账号所有角色的共用点券余额。"):
          (set?"将覆盖该角色原有金币余额。":"将增加当前角色的金币余额。")});
    };
  }
  function grow(){
    screen("疲劳与等级","可在城镇或离线时修改，副本内请先回城。",
      '<div class="gm-balances"><span>剩余疲劳<b>'+data.remaining+' / '+data.maximum+'</b></span><span>当前等级<b>Lv.'+role.level+'</b></span></div>'+
      choice("growth","操作",[["full","补满疲劳"],["amount","恢复指定点数"],["level","设置等级"]],mode)+
      '<div id="points">'+field("amount","恢复点数",1)+'</div><div id="levels">'+field("level","目标等级",role.level,1,100)+'</div>');
    buildReview=()=>{
      mode=val("growth");
      const levelMode=mode==="level",full=mode==="full";
      by("levels").hidden=!levelMode;by("points").hidden=mode!=="amount";
      if(levelMode){
        const level=num("level");
        preview({op:"level",args:{level},action:"设置等级",rows:[["等级变化",role.level+" → "+(valid(level,1,100)?level:"—")]],
          warning:editWarning()?editWarning():!valid(level,1,100)?"等级范围为 1 至 100。":level===role.level?"请选择不同的目标等级。":"",
          info:"本级经验会重置为目标等级起点，SP 随等级调整。"});
      }else{
        const amount=num("amount"),after=full?data.maximum:Math.min(data.maximum,data.remaining+amount);
        preview({op:"fatigue",args:full?{full}:{full,amount},action:"恢复疲劳",rows:[["剩余疲劳",data.remaining+" → "+(full||valid(amount)?after:"—")]],
          warning:editWarning()?editWarning():data.remaining>=data.maximum?"疲劳已满。":!full&&!valid(amount)?"恢复点数必须是正整数。":"",
          info:"回城后可恢复并同步疲劳。"});
      }
    };
  }
  // 与「按等级完成」分开，副本前置使用后台按当前职业生成的固定清单。
  function dungeonAccess(){
    const plan=data.dungeons,open=by("openDungeons"),summary=by("dungeonSummary");
    if(!plan||!Array.isArray(plan.ids)||!plan.token){
      open.disabled=true;
      summary.textContent="请同步更新本机服务后再使用。";
      return;
    }
    const count=plan.ids.length,shared=new Set(plan.sharedIds),active=new Set(plan.activeIds);
    summary.textContent=count?"待补 "+count+" 项，含 "+shared.size+" 项账号共用。确认前可查看清单。":
      "本角色适用的 "+plan.total+" 项前置均已完成。";
    open.disabled=!count;
    open.onclick=()=>{
      if(!count||task||writing||!snapshot?.ticket)return;
      const ticket=snapshot.ticket,characterId=selected,blocked=editWarning();
      const command={kind:"write",ticket,op:"quest-dungeons",characterId,args:{token:plan.token}};
      const labels={
        3155:"艾尔文防线",3159:"西海岸",8664:"超时空",6335:"魔界大战",12124:"切斯特小镇",12350:"切斯特小镇教堂",
        6880:"海上列车深渊",4391:"时空之门深渊",4539:"能源中心深渊",2002:"寂静城深渊",
        2900:"地轨中心深渊",6080:"哈林深渊",6081:"星空裂缝",
        12121:"根特皇宫",12126:"德洛斯矿山",12143:"记忆之地、无底坑道、暗黑神殿、痛苦地下室",
        12185:"暗黑神殿、痛苦地下室",12167:"洞察之眼",6229:"洞察之眼深渊",12312:"希洛克",
        12353:"流放者山脉",12363:"流放者山脉",12361:"流放者山脉",12385:"黑鸦之境",12395:"黑鸦之境",
        12392:"黑鸦之境",12422:"奥兹玛",12483:"终末的引导",8751:"永恒大陆",8891:"魂·异界",
        8895:"成长支援司令部",17001:"圣域",17002:"圣域",17003:"圣域"
      };
      dialog("一键解锁全部副本前置",table([["角色",who()+" · Lv."+role.level],
        ["本次补齐",count+" 项，含 "+active.size+" 项已接任务"],["账号共用",shared.size+" 项"]])+
        '<p class="amber">只标记任务完成，不发任务奖励。共用进度会同步给同账号角色。等级、名望、门票、次数、疲劳和活动开关保持不变。</p>'+
        '<label>待补任务<input type="search" class="control" id="dungeonFilter" placeholder="查编号、任务名或副本名"></label>'+
        '<div id="dungeonList" class="gm-scroll" role="list" aria-label="待补的副本前置"></div>'+
        (blocked?'<p class="amber">'+esc(blocked)+'</p>':'')+
        '<div class="gm-actions">'+btn("cancelDungeons","取消")+
        '<button type="button" class="btn primary" id="confirmDungeons" '+(blocked?"disabled":"")+'>确认解锁全部 '+count+' 项</button></div>');
      const entries=plan.ids.map(id=>{
        const name=id===8891?"魂·异界":questName(id);
        const label=labels[id]&&!name.includes(labels[id])?labels[id]+" · "+name:name;
        return {id,label,tag:[shared.has(id)?"账号共用":"",active.has(id)?"已接取":""].filter(Boolean).join(" · ")};
      });
      const draw=()=>{
        const needle=val("dungeonFilter").trim().toLowerCase();
        const visible=entries.filter(x=>("#"+x.id+" "+x.label+" "+x.tag).toLowerCase().includes(needle));
        const list=by("dungeonList");
        list.innerHTML=visible.map(x=>'<div role="listitem"><code>#'+esc(x.id)+'</code><span>'+esc(x.label)+'</span><small>'+esc(x.tag)+'</small></div>').join("")||
          "<p>没有匹配项。搜索只筛选预览，确认时仍会补齐全部。</p>";
        list.scrollTop=0;
      };
      draw();
      by("dungeonFilter").oninput=draw;
      by("cancelDungeons").onclick=()=>by("pop").close();
      by("cancelDungeons").focus({preventScroll:true});
      by("confirmDungeons").onclick=()=>{
        if(blocked||writing||task||ticket!==snapshot?.ticket||tab!=="quest"||selected!==characterId)return;
        by("confirmDungeons").disabled=true;
        by("pop").close();
        void submit(command);
      };
    };
  }
  function quest(){
    const active=data.active.map(q=>q.questId),done=data.completed;
    screen("任务进度","在城镇或离线时修改。可用空格、换行或逗号分隔多个编号。",
      '<section class="gm-dungeon-access" aria-label="副本前置">'+btn("openDungeons","一键解锁全部副本前置")+
      '<span id="dungeonSummary"></span></section>'+
      '<div class="gm-summary" id="planSummary"></div>'+
      '<button type="button" class="btn" id="browsePlan">查看完整清单与例外</button>'+
      '<label class="gm-check"><input type="checkbox" id="awaken" '+(data.awaken?"checked":"")+'>允许沿当前转职推进觉醒并学习对应技能</label>'+
      choice("faction","阵营选择",[[0,"不代选，保留原路线"],...(role.job===11?[[3872,"冒险家联盟"],[3874,"暴戾搜捕团"]]:[[3870,"联合调查团"],[3871,"冒险家联盟"],[3873,"暴戾搜捕团"]])],data.faction)+
      pair(btn("activeList","已接取 · "+active.length),btn("doneList","已完成 · "+data.completedCount))+
      choice("questType","调整方式",[["level","一键完成当前等级适用任务"],["finish","手动标记完成"],["undo","取消完成"]],mode||"level")+
      '<label>任务编号<textarea class="control" id="questIds" rows="3" maxlength="900" placeholder="填写编号，或从上方任务列表选择"></textarea></label>');
    if(questDraft?.key===selectedKey)by("questIds").value=questDraft.text;
    dungeonAccess();
    const plan=data.plan;
    const after=new Set([...done,...plan.ids]),tips=[];
    const path=role.job===9||role.job===10?"外传职业自我觉醒":"当前职业觉醒";
    if(role.level<50)tips.push("未满 50 级，保留原觉醒进度。");
    else if(!data.awaken){
      tips.push("保留"+path+"进度。");
      if(after.has(3356)&&!after.has(3427))tips.push("50 级主线需先觉醒，可在游戏内完成或勾选后重看范围。");
      else if(role.level>=100&&!done.includes(6423))tips.push("三觉任务可在游戏内继续，卷轴和试炼进度不变。");
    }else if(plan.ids.includes(6423))tips.push(path+"将推进到三觉并更新技能，不发卷轴。");
    else if(role.level<100)tips.push(path+"按前置推进，当前等级最高可到"+(role.level<75?"一觉":"二觉")+"。");
    else if(!done.includes(6423))tips.push("本次未包含三觉，请在完整清单中查看未满足的前置。");
    if(role.level>=85&&!after.has(3875)&&!data.faction&&![3870,3871,3872,3873,3874].some(id=>after.has(id)))
      tips.push("85 级主线需本人选择阵营。可在下方选择或进游戏决定。");
    if(data.dungeons?.ids?.some(id=>!after.has(id)))
      tips.push("还有副本前置未包含在本次范围。需要时可单独查看上方的副本前置清单。");
    by("planSummary").textContent="Lv."+role.level+" · 本次可完成 "+plan.ids.length+" 项，目录共 "+plan.rows.length+" 项。"+tips.join("");
    by("browsePlan").onclick=()=>browsePlan(plan);
    by("awaken").onchange=by("faction").onchange=()=>{
      questOptions={awaken:by("awaken").checked,faction:Number(val("faction"))};
      void load();
    };
    function choose(ids,undo){
      dialog(undo?"已完成任务":"已接取任务",'<label>筛选编号<input type="search" class="control" id="findQuest" inputmode="numeric" autocomplete="off"></label><div class="gm-scroll gm-ids" id="idList"></div>');
      const draw=()=>{
        const matches=ids.filter(id=>String(id).includes(val("findQuest").trim()));
        const list=by("idList");
        list.replaceChildren();
        for(const id of matches.slice(0,200)){
          const b=document.createElement("button");
          b.type="button";b.className="btn";b.textContent="#"+id;
          b.onclick=()=>{
            const extra=!undo&&val("questType")==="finish"&&val("questIds").trim();
            by("questIds").value=extra?extra+" "+id:String(id);
            by("questType").value=undo?"undo":"finish";
            by("pop").close();buildReview();
          };
          list.append(b);
        }
        if(!matches.length)list.textContent="没有对应的任务记录。";
        if(matches.length>200)list.append("仅显示前 200 条，请输入编号缩小范围。");
      };
      by("findQuest").oninput=draw;draw();by("findQuest").focus();
    }
    by("activeList").onclick=()=>choose(active,false);
    by("doneList").onclick=()=>choose(done,true);
    buildReview=()=>{
      mode=val("questType");
      // 预览选项也会整页重读，只带回同一角色手填的文字。计划、令牌和完成状态始终取新值。
      questDraft={key:selectedKey,text:val("questIds")};
      by("questIds").parentElement.hidden=mode==="level";
      if(mode==="level"){
        const daily=plan.rows.filter(q=>q.daily&&q.reason==="本次完成").length;
        // 已接取的路线或既有阵营优先，预览中选中的阵营未必进入本次清单。
        const branch=plan.ids.find(id=>id>=3870&&id<=3874);
        const choiceName=id=>Array.from(by("faction").options).find(x=>Number(x.value)===id)?.text||questName(id);
        const faction=branch?choiceName(branch)+" · #"+branch:"本次不变";
        const omitted=data.faction&&data.faction!==branch?"所选 "+choiceName(data.faction)+" 未列入本次清单。":"";
        return preview({op:"quest-level",args:{token:plan.token},action:"完成当前等级任务",
          rows:[["角色等级",role.level],["可完成",plan.ids.length+" 项，含日常 "+daily+" 项"],["跳过",plan.rows.length-plan.ids.length+" 项"],
            ["现职业觉醒",data.awaken?"按前置条件推进":"保留"],["实际推进阵营",faction]],
          warning:editWarning()||(!plan.ids.length?"没有可完成的项目。":""),
          info:omitted+"保留称号簿的进度和领奖。按清单更新任务进度和关联槽位，占用对应日常次数，不发奖励，不转职，不更改其他角色。未领任务奖励可能失去。"+(data.awaken?"已允许推进当前职业觉醒。":"")+tips.join("")});
      }
      const undo=mode==="undo";
      const tokens=val("questIds").trim().split(/[\s,，、;；]+/).filter(Boolean);
      const ids=[...new Set(tokens.map(Number))];
      const warning=editWarning()?editWarning():
        !ids.length?"请选择任务或填写编号。":
        tokens.some(t=>!/^\d+$/.test(t))||ids.some(id=>!valid(id,1,65535))?"任务编号须在 1 至 65535 之间。":
        ids.length>(undo?1:100)?(undo?"一次只可取消一项。":"一次最多标记 100 项任务。"):
        undo&&!done.includes(ids[0])?"该任务还没有完成标记。":
        !undo&&ids.every(id=>done.includes(id))?"所选任务均已完成。":"";
      preview({op:undo?"quest-uncomplete":"quest-complete",args:undo?{questId:ids[0]}:{questIds:ids},
        action:undo?"取消完成":"标记完成",warning,
        rows:[["任务数量",ids.length],["任务编号",ids.join("、")||"待填写"]],
        info:undo?"只移除完成标记，不会自动重新接取任务。":"新标记完成的任务会从已接取列表移除。不发放奖励，也不执行转职或觉醒。"});
    };
  }
  function browsePlan(plan){
    const grade=q=>gradeNames[q.grade]||q.grade||"其他", reasons=[...new Set(plan.rows.map(q=>q.reason))];
    dialog("全部任务 · "+who(),'<div class="gm-plan-filter"><label>任务名或编号<input id="findPlan" class="control" type="search" autocomplete="off"></label>'+
      choice("planGrade","分类",[["","所有分类"],...Array.from(new Set(plan.rows.map(grade)),g=>[g,g])])+
      choice("planReason","适用情况",[["","全部情况"],...reasons.map(r=>[r,r])])+'</div>'+
      '<div id="planList" class="gm-scroll"></div><div class="gm-paging">'+btn("planPrev","上一页")+
      '<span id="planCount"></span>'+btn("planNext","下一页")+'</div>');
    let page=0;
    const draw=()=>{
      const needle=val("findPlan").toLowerCase().trim(),kind=val("planGrade"),reason=val("planReason");
      const matches=plan.rows.filter(q=>(!kind||grade(q)===kind)&&(!reason||reason===q.reason)&&
        (q.id+" "+questName(q.id)+" "+grade(q)+" "+q.reason).toLowerCase().includes(needle));
      const start=page*50,end=Math.min(matches.length,start+50);
      by("planCount").textContent=matches.length?(start+1)+" – "+end+" / "+matches.length:"0 项";
      by("planPrev").disabled=!start;by("planNext").disabled=end===matches.length;
      by("planList").innerHTML=matches.slice(start,end).map(q=>'<button class="gm-taskline" type="button" data-quest="'+q.id+'" title="填入手动操作区">'+
        '<span>#'+q.id+'　'+esc(questName(q.id))+'</span><small>'+esc(grade(q))+' · Lv.'+q.min+(q.max>0&&q.max<100?"–"+q.max:"")+
        (q.event?' · 活动 #'+q.event:'')+'</small><span class="'+(q.reason==="本次完成"?"gm-ok":"")+'">'+esc(q.reason)+'</span></button>').join("")||"<p>没有匹配的任务。</p>";
      by("planList").scrollTop=0;
    };
    by("planList").onclick=e=>{
      const id=Number(e.target.closest("[data-quest]")?.dataset.quest);
      if(!id)return;
      by("questIds").value=String(id);
      by("questType").value=data.completed.includes(id)?"undo":"finish";
      by("pop").close();buildReview();by("questIds").focus();
    };
    for(const el of ["findPlan","planGrade","planReason"])by(el).oninput=()=>{page=0;draw();};
    by("planPrev").onclick=()=>{page--;draw();};
    by("planNext").onclick=()=>{page++;draw();};
    draw();by("findPlan").focus();
  }
  function counter(){
    const entries=data.counts;
    if(!entries.length){full("副本次数","当前版本尚未提供可用计数。");return;}
    screen("副本次数","只改所选角色这一项已用次数。设为 0 可恢复该项次数，每日和每周限制分别计算。",
      choice("counterId","副本与限制",entries.map(x=>[x.key,x.label+"　"+x.value+" / "+x.limit]))+
      field("counterUsed","调整后已用次数",0,0,entries[0].limit)+
      '<p id="counterHint" class="gm-summary"></p>');
    const current=()=>entries.find(c=>c.key===val("counterId"));
    by("counterId").oninput=()=>{by("counterUsed").value=0;};
    buildReview=()=>{
      const c=current(),value=num("counterUsed"),ok=valid(value,0,c.limit);
      by("counterUsed").max=c.limit;
      by("counterHint").textContent="当前已用 "+c.value+" 次，可用 "+Math.max(0,c.limit-c.value)+" 次，上限 "+c.limit+" 次。";
      preview({op:"gm-count-set",args:{key:c.key,value},action:"调整次数",
        rows:[["限制",c.label],["已用",c.value+" → "+(ok?value:"—")],["调整后可用",ok?c.limit-value:"—"]],
        warning:editWarning()||(!ok?"请填 0 到 "+c.limit+" 的整数。":value===c.value?"次数没有变化。":""),
        info:"不会补发奖励，不影响其他入场条件。"});
    };
  }
  const gearSlot=slot=>slot>=65536?"穿戴位 "+(slot-65536):"背包格 "+slot;
  const enhancement=(level,attr)=>attrs[attr]+" +"+level;
  function gear(){
    const entries=data.items;
    if(!entries.length){full("装备属性","没有可编辑的装备。请检查背包、装备栏和锁定状态。");return;}
    const describe=(x,level=x.level,attribute=x.attribute)=>x.remodel?"改造 +"+level:enhancement(level,attribute);
    screen("单件装备属性","按位置区分同名装备。仅显示允许打造且未锁定的装备。",
      choice("gearSlot","选择一件装备",entries.map(x=>[x.slot,gearSlot(x.slot)+" · #"+x.item+" · "+describe(x)]))+
      '<div id="gearSettings"></div>'+
      '<p class="gm-summary">保留锻造和其他打造信息。切换增幅属性会重置原属性的附加值。</p>');
    const current=()=>entries.find(c=>c.slot===Number(val("gearSlot")));
    by("gearSlot").oninput=()=>{
      const c=current();
      by("gearSettings").innerHTML=c.remodel?field("gearLevel","改造阶段",c.level,0,c.maxLevel):
        pair(choice("gearAttr","强化或增幅",attrChoices,c.attribute),field("gearLevel","等级",c.level,0,c.maxLevel??31));
    };
    by("gearSlot").oninput();
    buildReview=()=>{
      const c=current(),level=num("gearLevel"),attribute=c.remodel?0:Number(val("gearAttr")),top=c.maxLevel??31,ok=valid(level,0,top);
      preview({op:"gm-gear-set",args:{slot:c.slot,level,attribute},action:"修改这件装备",
        rows:[["装备",gearSlot(c.slot)+" · #"+c.item],["当前",describe(c)],["修改后",ok?describe(c,level,attribute):"—"],["锻造","+"+c.forge+" 不变"]],
        warning:editWarning()||(!ok?"请输入 0 到 "+top+" 的整数。":c.level===level&&c.attribute===attribute?"请选择要调整的属性或等级。":""),
        info:"修改后可重新打开装备栏查看。请核对装备编号和位置。"});
    };
  }
  function undo(){
    const names={gold:"角色金币",cera:"账号点券",equipment_craft:"装备打造",equipment:"已穿戴装备",medal_inventory:"勋章栏",level:"等级",exp:"经验",fatigue:"疲劳",
      completed_quests:"已完成任务",accepted_quests:"接取任务",faction_choice:"阵营",grow_type:"职业阶段",skills:"技能"};
    if(!data.items.length){full("快照撤销","此角色还没有可撤销的记录。物品发放、邮件、全服活动和调试操作不支持撤销。");return;}
    screen("快照撤销","只还原该次改动的内容。最多保留 30 条，后续已变化的项目不能覆盖。",
      choice("undoId","操作记录",data.items.map(x=>[x.id,x.time+" · "+x.label+(x.conflict?"（有冲突）":"")]))+
      '<div id="undoChanges" class="gm-change-list"></div>');
    buildReview=()=>{
      const c=data.items.find(x=>x.id===val("undoId"));
      by("undoChanges").innerHTML=c.changes.map(k=>'<p>'+esc(names[k.key]||k.key)+'<b>'+esc(k.after)+' → '+esc(k.before)+'</b></p>').join("");
      const wallet=c.changes.find(k=>k.key==="cera");
      preview({op:"gm-undo",args:{snapshot:c.id},action:"撤销这次操作",accountScope:!!wallet,
        rows:[["操作",c.label],["时间",c.time],["还原字段",c.changes.length+" 项"],...(wallet?[["账号点券",wallet.after+" → "+wallet.before]]:[]),...(c.slot!=null?[["位置",gearSlot(c.slot)]]:[])],
        warning:editWarning()||c.conflict||(wallet?walletWarning():""),
        info:(wallet?"本次将还原同账号所有角色的共用点券余额。":"")+"确认后按左侧所列值还原这次修改，记录随即移除。"});
    };
  }
  function debug(){
    screen("开发调试","请仅用于测试角色。每次确认仅在当前副本房间生效一次。",
      '<label class="gm-check"><input type="checkbox" id="developer">我确认对当前测试角色执行一次清房</label>');
    buildReview=()=>{
      const developer=by("developer").checked;
      preview({op:"test-clear-room-now",args:{developer},action:"执行一次清房",
        rows:[["范围","角色当前所在房间"],["状态",role.online?"角色在线":"角色离线"]],
        warning:!role.online?"请用测试角色进入副本并刷新。":!developer?"请先确认开发调试用途。":"",
        info:"清理当前房间的怪物。会影响击杀记录、掉落和任务进度，无法撤销。"});
    };
  }
  async function inspect(op,args,receive){
    if(task||writing||!snapshot?.ticket||!(tab==="batch"||tab==="mail"&&(op==="item-options"||op==="inbox")))return;
    const ticket=snapshot.ticket,view=tab;
    lock(true);showInfo("");
    try{
      const result=await request({kind:"inspect",op,...args,ticket});
      if(!queued&&ticket===snapshot?.ticket&&tab===view&&routeHash()===activeHash)receive(result);
    }catch(e){if(!queued&&ticket===snapshot?.ticket&&tab===view)showInfo(e.message,true);}
    finally{lock(false);if(queued){queued=false;void load();}}
  }
  function batch(){
    const batches=data.batches;
    const selectedBatch=batches.find(x=>x.batch===lastBatch);
    const options=[["","新建清单"],...batches.map(x=>[x.batch,time(x.at*1000)+" · #"+x.itemId+" · "+x.delivered+"/"+x.total+" 人 · "+x.batch.slice(-6)])];
    if(lastBatch&&!selectedBatch)options.splice(1,0,[lastBatch,"上次请求未查到清单 · "+lastBatch.slice(-6)]);
    screen("批量入包","先保存发放清单，核对后直接入包。补发时选择原批次，每人每批只发一次。",
      choice("batchId","发放批次",options,lastBatch||"")+'<div class="gm-batch" id="batchFields"></div>');
    const refresh=()=>{
      const plan=batches.find(x=>x.batch===val("batchId"));
      lastBatch=val("batchId");
      if(lastBatch&&!plan){
        by("batchFields").textContent="未找到批次 "+lastBatch+"。请先刷新或核对操作记录。";
        buildReview=()=>{review.innerHTML='<p class="amber">尚未核实原批次。新建清单会另建批次，无法防止跨批重复发放。</p>';};
        buildReview();return;
      }
      if(plan)batchReceipts(plan);else batchPrepare();
      buildReview();
    };
    by("batchId").oninput=refresh;
    refresh();
  }
  function batchPrepare(){
    let selection=null,options=null;
    by("batchFields").innerHTML=
      '<div class="gm-lookup"><input class="control" type="search" id="batchQuery" maxlength="60" autocomplete="off" aria-label="物品名称" placeholder="按名称、首字母或编号搜索">'+btn("searchItem","查找物品")+'</div>'+
      pair(field("itemId","物品编号"),pair(field("count","每人数量",1),field("mailGold","附带金币",0,0)))+
      '<div class="gm-lookup"><input class="control" type="text" id="subject" maxlength="40" aria-label="批次备注" placeholder="批次备注 · GM发放">'+btn("getOptions","查询装备选项")+'</div>'+
      '<div id="gearOptions" hidden></div><div class="gm-targets"><b>同账号目标角色</b>'+snapshot.people.filter(c=>c.accountId===role.accountId).map(c=>
        '<label class="gm-check"><input type="checkbox" name="target" value="'+c.characterId+'" '+(c.characterId===selected?"checked":"")+'>'+esc(c.name)+' · #'+c.characterId+'</label>').join("")+'</div>';
    const reset=()=>{options=null;selection=null;by("count").max=max;by("gearOptions").hidden=true;by("gearOptions").replaceChildren();};
    by("itemId").oninput=reset;
    by("itemId").onchange=()=>{if(valid(num("itemId")))by("getOptions").click();};
    by("getOptions").onclick=()=>{
      const itemId=num("itemId");
      if(!valid(itemId)){by("itemId").focus();return;}
      void inspect("item-options",{itemId},x=>{
        if(itemId!==num("itemId")||x.itemId!==itemId)return;
        const keep=options?.itemId===itemId&&options.canEdit&&!options.unavailable&&x.remodel===options.remodel;
        const level=keep?val("batchLevel"):0,attr=keep&&!x.remodel?val("batchAttr"):0;
        options=x;by("count").max=itemLimit(x);
        by("gearOptions").hidden=false;
        by("gearOptions").innerHTML=(x.canEdit&&!x.unavailable?
          (x.remodel?field("batchLevel","改造阶段",level,0,x.maxLevel):
            pair(choice("batchAttr","打造属性",x.attributes.map((name,n)=>[n,n?"增幅 · "+name:name]),attr),field("batchLevel","等级",level,0,x.maxLevel))):
          (x.unavailable?"":'<p class="gm-summary">普通物品，无强化或增幅选项。</p>'))+
          (itemHint(x)?'<p class="gm-summary">'+esc(itemHint(x))+'</p>':"");
        buildReview();
      });
    };
    by("searchItem").onclick=()=>chooseItem((item,hash,query)=>{
      reset();selection={hash,name:item.name,path:item.path};
      by("batchQuery").value=query;by("itemId").value=item.id;buildReview();by("getOptions").click();
    },val("batchQuery"));
    by("batchQuery").onkeydown=e=>{if(e.key==="Enter"&&!e.isComposing){e.preventDefault();by("searchItem").click();}};
    buildReview=()=>{
      const itemId=num("itemId"),count=num("count"),gold=num("mailGold"),text=val("subject").trim();
      const canEdit=options?.canEdit&&!options.unavailable;
      const level=canEdit?num("batchLevel"):0,attribute=canEdit&&!options.remodel?Number(val("batchAttr")):0;
      const targets=Array.from(editor.querySelectorAll('input[name="target"]:checked'),el=>Number(el.value));
      const whoNames=snapshot.people.filter(c=>targets.includes(c.characterId)).map(c=>c.name+" · #"+c.characterId).join("、");
      const warning=!valid(itemId)?"请先指定物品。":options?.unavailable?itemHint(options):
        !valid(count,1,itemLimit(options))?"数量须为正整数。"+itemHint(options):
        !valid(gold,0)?"请核对金币。":!valid(level,0,options?.maxLevel||31)?"请核对打造等级。":!valid(targets.length,1,128)?"请勾选 1 至 128 名目标角色。":"";
      preview({op:"full-prepare",args:{itemId,count,gold,text,level,attribute,targets,...(selection?{selection}:{})},action:"保存发放清单",warning,
        rows:[["目标角色",targets.length+" 人 · "+whoNames],["每人",valid(itemId)?(selection?.name||"")+" #"+itemId+" × "+count:"待选择"],
          ["每人金币",valid(gold,0)?fmt(gold):"—"],["备注",text||"GM发放"],...(canEdit?[["属性",options.remodel?"改造 +"+level:enhancement(level,attribute)]]:[])],
        info:"这一步只保存清单。之后选中原批次，核对目标再直接入包。"});
    };
  }
  function batchReceipts(plan){
    // 与 DeliveryAsync 的角色校验一致。已投递的回执永远优先，旧服务缺少创建时间时仍交由服务端复核。
    const people=new Map(snapshot.people.map(c=>[c.characterId,c]));
    const eligible=x=>{
      const c=people.get(x.characterId),created=c?.Created??c?.created;
      return x.suitable!==false&&!!c&&(!c.online||c.inTown)&&c.accountId===role.accountId&&c.name===x.name&&
        (x.created==null||created==null||x.created===created);
    };
    const unsent=plan.targets.filter(x=>!x.delivered);
    const pending=unsent.filter(eligible),unavailable=unsent.filter(x=>!eligible(x));
    const names=list=>list.map(x=>x.name+" · #"+x.characterId).join("、");
    const status=x=>{
      const last=batchNotices?.batch===plan.batch?batchNotices.rows.get(x.characterId):null;
      if(x.direct)return last?.refreshInterrupted?"已入包 · 请重新进入角色核对":"已直接入包";
      if(x.mailId!=="0")return "历史邮件 #"+x.mailId+" 已送达";
      if(!eligible(x))return "暂不可发 · "+(x.reason||"请核对角色状态");
      return last?.reason?"上次未发 · "+last.reason:"待入包";
    };
    by("batchFields").innerHTML='<p class="gm-summary">每人 #'+plan.itemId+' × '+plan.count+' · 金币 '+fmt(plan.gold)+
      ' · 备注 '+esc(plan.text)+'</p><div class="gm-change-list" id="receipts">'+plan.targets.map(x=>
      '<button class="gm-receipt" type="button" data-target="'+x.characterId+'" title="查看个人回执">'+esc(x.name)+' · #'+x.characterId+'<b>'+esc(status(x))+'</b></button>').join("")+'</div>';
    const receipts=by("receipts");
    receipts.onclick=e=>{
      const target=Number(e.target.closest("[data-target]")?.dataset.target);
      if(!target)return;
      void inspect("receipt",{batch:plan.batch,target},x=>{
        const r=x.targets[0],previous=plan.targets.find(t=>t.characterId===target);
        if(x.batch!==plan.batch||r?.characterId!==target||!previous)throw Error("个人回执与当前批次不符，请刷新。");
        const changed=x.total!==plan.total||x.delivered!==plan.delivered||r.mailId!==previous.mailId||r.direct!==previous.direct||r.reason!==previous.reason||
          (r.suitable===false)!==(previous.suitable===false);
        dialog("个人回执",table([["批次",x.batch],["目标角色",r.name+" · #"+r.characterId],["状态",status(r)],["物品","#"+x.itemId+" × "+x.count],["金币",fmt(x.gold)]])+
          (changed?'<p class="amber">发放记录已有变化，关闭后将重新读取整批回执。</p>':""));
        if(changed){
          by("applyGm").disabled=true;
          by("pop").addEventListener("close",()=>{
            if(receipts.isConnected&&!task&&!writing&&tab==="batch"&&routeHash()===activeHash)void load();
          },{once:true});
        }
      });
    };
    buildReview=()=>preview({op:"full-mail",args:{batch:plan.batch},action:plan.delivered?"补发未到账项":"批量入包",
      rows:[["批次",plan.batch.slice(-6)],["备注",plan.text],["本批送达",plan.delivered+" / "+plan.total],["当前可发",names(pending)||"无人待发"],
        ...(unavailable.length?[["暂不可发",names(unavailable)]]:[]),
        ["每人","#"+plan.itemId+" × "+plan.count],["金币",fmt(plan.gold)],...(plan.level||plan.attribute?[["属性",plan.remodel?"改造 +"+plan.level:enhancement(plan.level,plan.attribute)]]:[])],
      warning:pending.length?"":unavailable.length?"请按各角色的提示处理后刷新。":"已全部送达。点击角色可查个人回执。",
      info:"按角色分别入包，每人的物品与金币一起保存。空间不足或角色状态变化时跳过该角色。已送达项不会重发，发放后不能撤销。"});
  }
  function clearEventPanel(){
    eventPanel?.dispose();eventPanel=null;by("eventEdit")?.remove();
  }
  // 离开整个 GM 页面时也保留一次放弃确认。分区内的返回键由 route 处理。
  document.addEventListener("click",e=>{
    if(writing&&e.target.closest("a[href]")){e.preventDefault();e.stopImmediatePropagation();}
  },true);
  document.addEventListener("click",e=>{
    const link=e.target.closest("a[href]");
    if(!link||tab!=="event"||!eventPanel?.dirty()||link.pathname===location.pathname&&link.search===location.search)return;
    e.preventDefault();
    if(!writing)eventPanel.discard("离开",()=>{location.href=link.href;});
  });
  function records(list){
    full("操作记录","本次打开启动器以来最近 100 条 GM 写入回执。查询和提交前拦截不计入。关闭后可回查已写入启动日志的记录。");
    const out=editor.querySelector(".fields");
    out.classList.add("gm-history");
    out.innerHTML=list.length?list.map(r=>'<article><div><b>'+esc(r.who)+'</b><time>'+esc(r.time)+'</time></div><p>'+esc(r.description)+'</p><p>'+esc(r.result)+'</p></article>').join(""):"暂无操作记录。";
  }
  function directMode(){
    const option=routeHash().split("/")[1];
    return (tab==="money"&&["cera","gold"].includes(option))||(tab==="grow"&&["level","full"].includes(option))?option:null;
  }
  function route(){
    if(writing){
      if(routeHash()!==activeHash)history.replaceState(null,"",activeHash||"#mail");
      return;
    }
    if(by("pop").open)by("pop").close();
    const hash=location.hash.slice(1)||"mail";
    const [routeName,option]=hash.split("/");
    if(tab==="event"&&routeName!=="event"&&eventPanel?.dirty()){
      history.replaceState(null,"","#event");
      eventPanel.discard("离开",()=>{clearEventPanel();location.hash=hash;});
      return;
    }
    activeHash=routeHash();
    clearEventPanel();
    snapshot=role=data=buildReview=null;
    editor.replaceChildren();review.replaceChildren();by("pbody").replaceChildren();
    if(routeName==="control")panel=panelNames.has(option)?option:"role";
    const desk=tabs.has(routeName);
    tab=desk||routeName==="ideas"?routeName:"index";
    by("index").hidden=tab!=="index";by("desk").hidden=!desk;by("ideas").hidden=tab!=="ideas";
    by("gmContext").hidden=!desk;
    for(const a of document.querySelectorAll(".gm-chapter .tabs a")){
      const active=a.id==="toolsLink"?desk&&tab!=="control":a.id==="consoleLink"?tab==="control":a.hash==="#"+tab;
      a.setAttribute("aria-current",active?"page":"false");
    }
    const chapter=document.querySelector(".gm-chapter");
    chapter.dataset.area=tab;
    chapter.classList.toggle("gm-global",tab==="control"&&panel==="rates");
    if(desk)gmNavigation.select(tab,panel);
    if(tab==="ideas")presentIdea();
    if(tab!=="quest"){questOptions={awaken:false,faction:0};questDraft=null;}
    mode=directMode();
    by("reloadGm").title=tab==="records"?"刷新记录":tab==="event"?"刷新活动":rates()?"刷新全服设置":"刷新角色与数据";
    by("reloadGm").setAttribute("aria-label",by("reloadGm").title);
    if(desk)void load();
    else if(tab==="index")by("query").focus();
    window.scrollTo(0,0);
  }
  window.addEventListener("hashchange",route);
  window.addEventListener("pageshow",e=>{
    if(!e.persisted)return;
    // 旧页的请求已被宿主按导航序号隔离。先结束旧等待，再按当前路径重新读取。
    lastBatch=null;
    gmBattle100.selectRole(null);
    const old=task;
    if(!old){route();return;}
    task=null;queued=false;
    clearTimeout(old.timer);
    old.reject(new Error("页面已切换，旧请求结果未确认。"));
    queueMicrotask(()=>{
      route();
      if(old.kind==="write")showInfo("上次提交结果未知，请核对数据，避免重复操作。",true);
    });
  });
  renderCatalog();route();
})();
