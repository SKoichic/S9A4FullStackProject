"use strict";
(() => {
  const get = id => document.getElementById(id);
  const all = selector => [...document.querySelectorAll(selector)];
  const art = [
    ["sirocco","无形之希洛克","50% 26%"],
    ["black-crow","黑鸦之境","50% 35%"],
    ["exile-mountain","流放者山脉","50% 40%"],
    ["swordsman","鬼剑士","50% 24%"]
  ];
  // 浏览器只保存原画偏好。作品目录及开关以本机启动器返回的结果为准。
  const storageKey="poe.100cn.desktop.v1";
  let picture=2;
  function save(){
    try{
      localStorage.setItem(storageKey,JSON.stringify({picture,wallEdition:3}));
    }catch{
      toast("无法保存原画偏好，本次选择仅在当前页面保留。");
    }
  }
  function restore(){
    try{
      const pref=JSON.parse(localStorage.getItem(storageKey));
      if(pref?.wallEdition===3&&Number.isInteger(pref.picture)&&art[pref.picture])picture=pref.picture;
      if(pref && Object.hasOwn(pref,"library"))
        localStorage.setItem(storageKey,JSON.stringify({picture,wallEdition:3}));
    }catch{ /* 无法使用本地偏好时，显示默认原画。 */ }
  }
  const imagePath = i => "Wallpapers/"+art[i][0]+".jpg";
  function pickImage(i){
    picture=i;
    hallNav.paint(i);
    const [,label,focus]=art[i];
    for(const image of all(".wallpaper")){
      if(image.getAttribute("src")!==imagePath(i))image.src=imagePath(i);
      image.alt="DNF 官方原画 · "+label;
      image.style.setProperty("--focus",focus);
    }
    for(const b of all("[data-image]"))b.setAttribute("aria-pressed",String(Number(b.dataset.image)===i));
  }
  for(const list of all(".filmstrip,.artgrid")){
    art.forEach(([,label],i)=>{
      const b=document.createElement("button");
      b.dataset.image=i;b.setAttribute("aria-label",label);b.title=label;
      const img=new Image();img.alt="";
      // 原画选择框使用的是全尺寸图片，首次打开再读，首页只请求当前原画。
      if(list.closest("#artDialog"))img.dataset.src=imagePath(i);
      else img.src=imagePath(i);
      b.append(img);
      if(list.classList.contains("artgrid"))b.append(label);
      b.onclick=()=>{
        pickImage(i);save();
        if(hallNav.fromLink!==null){
          const next=new URL(location.href);
          next.searchParams.delete("art");
          try{history.replaceState(null,"",next.href)}catch{}
        }
        if(get("artDialog").open)get("artDialog").close();
      };
      list.append(b);
    });
  }
  get("openArt").onclick=()=>{
    const dialog=get("artDialog");
    for(const img of dialog.querySelectorAll("img[data-src]")){
      img.src=img.dataset.src;
      delete img.dataset.src;
    }
    dialog.showModal();
  };
  for(const b of all("[data-close]"))b.onclick=()=>b.closest("dialog").close();
  function notice(title,message,confirm,proceed){
    get("dtitle").textContent=title;
    get("message").textContent=message;
    get("cancel").hidden=!proceed;
    get("ok").textContent=confirm||"知道了";
    get("ok").onclick=()=>{
      get("detail").close();
      if(proceed)proceed();
    };
    get("detail").showModal();
  }
  if(!hallNav.tile)restore();
  if(hallNav.fromLink!==null&&!hallNav.tile)picture=hallNav.fromLink;

  const bridge=window.chrome?.webview;
  let latest=null,backups=[],timer,view=null;
  function toast(text){
    clearTimeout(timer);
    get("notice").textContent=text;get("notice").hidden=false;
    timer=setTimeout(()=>{get("notice").hidden=true;},4600);
  }
  window.launchAction=action=>{
    if(!bridge){toast("请双击工作区里的 100CN 启动器。");return}
    bridge.postMessage(action);
  };
  const settings=get("openSettings"),perks=get("perkDialog"),perkHint=get("perkHint");
  const room=get("pcRoom"),diamond=get("blackDiamond"),savePerks=get("savePerks");
  let perkId=0,perkTimer,perkRevision,perkSaving=false;
  function showDiamond(enabled){
    diamond.setAttribute("aria-checked",String(enabled));
    get("diamondState").textContent=enabled?"开启":"关闭";
  }
  function setPerkState(text,enabled=false,error=false){
    perkHint.textContent=text;
    perkHint.classList.toggle("error",error);
    room.disabled=diamond.disabled=savePerks.disabled=!enabled;
    for(const button of perks.querySelectorAll("[data-close]"))button.disabled=perkSaving;
  }
  function requestPerks(action){
    const id=++perkId;
    perkSaving=action!=="read";
    setPerkState(perkSaving?"正在保存…":"正在读取设置…");
    perkTimer=setTimeout(()=>{
      if(id!==perkId||!perks.open)return;
      ++perkId;
      perkSaving=false;
      setPerkState("未收到启动器回复，请重新打开设置确认。",false,true);
    },5000);
    window.launchAction("perks:"+id+":"+action);
  }
  settings.onclick=()=>{
    room.selectedIndex=-1;
    get("diamondState").textContent="";
    diamond.setAttribute("aria-checked","false");
    perks.showModal();
    requestPerks("read");
  };
  const perkNotice="保存后，下次开始游戏生效。";
  room.onchange=()=>{perkHint.textContent=perkNotice};
  diamond.onclick=()=>{
    showDiamond(diamond.getAttribute("aria-checked")!=="true");
    perkHint.textContent=perkNotice;
  };
  get("perkForm").onsubmit=e=>{
    e.preventDefault();
    if(savePerks.disabled||settings.disabled||!perks.open)return;
    const on=diamond.getAttribute("aria-checked")==="true";
    requestPerks(["save",room.value,on?1:0,perkRevision].join(":"));
  };
  perks.oncancel=e=>{if(perkSaving)e.preventDefault()};
  perks.onclose=()=>{if(!perks.open){clearTimeout(perkTimer);++perkId}};
  function receivePerks(data){
    if(!perks.open||data.id!==perkId)return;
    clearTimeout(perkTimer);
    perkSaving=false;
    if(data.error){
      setPerkState(data.error,false,true);
      perks.querySelector("[data-close]").focus();
    }else if(data.saved){
      perks.close();
      toast("设置已保存，下次开始游戏生效。");
    }else{
      perkRevision=data.revision;
      room.value=String(data.pcRoom);
      showDiamond(data.blackDiamond);
      setPerkState((perkRevision==="new"?"当前为默认设置。":"")+perkNotice,true);
      room.focus();
    }
  }
  const mods=mountModPanel(notice);
  function route(){
    for(const d of all("dialog[open]"))d.close();
    const key=location.hash.slice(1);
    view=key==="saves"||key==="mods"?key:"home";
    get("stage").hidden=view!=="home";
    get("management").hidden=view==="home";
    get("mods").hidden=view!=="mods";
    get("saves").hidden=view!=="saves";
    document.body.classList.toggle("in-management",view!=="home");
    hallNav.update(view);
    if(view==="mods")mods.open();
    if(view==="saves"){
      window.refreshBackups(backups,latest?.canBackup===true);
      window.launchAction("list");
    }
    window.scrollTo(0,0);
  }
  const warmupBar=get("warmup");
  let warmupFrame;
  function showWarmup(warmup){
    cancelAnimationFrame(warmupFrame);
    if(!warmup){
      warmupBar.hidden=true;
      warmupBar.value=0;
      return;
    }
    // 每秒按启动器的剩余时间校准，进度条只展示进度，不能触发游戏启动。
    const {totalMs,remainingMs}=warmup;
    const deadline=performance.now()+remainingMs;
    warmupBar.hidden=false;
    function draw(){
      const remaining=Math.max(0,deadline-performance.now());
      warmupBar.value=Math.max(warmupBar.value,1-remaining/totalMs);
      if(remaining>0)warmupFrame=requestAnimationFrame(draw);
    }
    draw();
  }
  let idleBackupAllowed=null;
  function setState(data){
    const backupChanged=latest?.canBackup!==data.canBackup;
    // 进入页面已请求列表，备份完成由宿主直接送回新列表。查角色等短操作只刷新按钮。
    const becameAvailable=idleBackupAllowed===false&&data.canBackup===true;
    if(!data.busy)idleBackupAllowed=data.canBackup;
    latest=data;
    settings.disabled=!bridge||data.busy||data.launching||data.playing||!data.canNpk;
    settings.title=settings.disabled?"请在游戏退出、启动器空闲时调整特权。":"";
    if(settings.disabled&&perks.open&&!perkSaving){
      perks.close();
      toast(settings.title);
    }
    mods.state(data);
    get("serverText").textContent=data.label;
    get("service").dataset.phase=data.busy?"pending":data.phase;
    get("play").disabled=!data.canPlay;
    get("life").textContent=data.tip||"";
    get("life").hidden=!data.tip;
    showWarmup(data.warmup);
    get("play").title=data.canPlay?"启动独立单机游戏":data.tip;
    get("play").querySelector("span").textContent=data.launching?"正在启动":data.playing?"游戏运行中":"开始游戏";
    get("play").setAttribute("aria-busy",String(data.launching));
    if(view==="saves"&&backupChanged){
      window.refreshBackups(backups,data.canBackup);
      if(becameAvailable)window.launchAction("list");
    }
  }
  get("logs").onclick=()=>window.showLauncherLog("logs");
  get("serviceLogs").onclick=()=>window.showLauncherLog("serviceLogs");
  get("play").onclick=()=>{
    if(!latest?.canPlay||get("play").disabled)return;
    get("play").disabled=true;
    get("life").hidden=false;
    get("life").textContent="正在准备游戏…";
    window.launchAction("play");
  };
  bridge?.addEventListener("message",e=>{
    const data=e.data;
    if(data.type==="state")setState(data);
    if(data.type==="perks")receivePerks(data);
    if(data.type==="notice")toast(data.message);
    if(data.type==="mods")mods.receive(data);
    if(data.type==="backups"){
      backups=data.entries;
      if(view==="saves")window.refreshBackups(backups,latest?.canBackup===true);
    }
  });
  pickImage(picture);
  const cover=document.querySelector("#cinema .wallpaper");
  Promise.race([cover.decode().catch(()=>{}),new Promise(resolve=>setTimeout(resolve,700))])
    .then(()=>{window.launchAction("ready");route();});
  window.addEventListener("hashchange",route);
  window.addEventListener("pageshow",e=>{
    if(!e.persisted)return;
    // 导航已清空宿主预览和操作票据。按当前路径重新打开页面并等待新状态。
    latest=idleBackupAllowed=null;
    backups=[];
    settings.disabled=get("play").disabled=true;
    window.launchAction("ready");
    route();
  });
})();
