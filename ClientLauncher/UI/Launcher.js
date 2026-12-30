"use strict";
(() => {
  const get = id => document.getElementById(id);
  const bridge = window.chrome?.webview;
  let timer;
  function toast(text){
    clearTimeout(timer);
    get("notice").textContent=text;
    get("notice").hidden=false;
    timer=setTimeout(()=>{get("notice").hidden=true;},4600);
  }
  window.launchAction=action=>{
    if(!bridge){toast("请通过 DNFLocalLauncher.exe 打开登录器。");return;}
    bridge.postMessage(action);
  };
  for(const b of document.querySelectorAll("[data-close]"))b.onclick=()=>b.closest("dialog").close();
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
  get("gmInfo").onclick=()=>notice("GM 管理暂未开放","当前版本仅保留入口。MySQL 服务端完成迁移后再接入 GM 管理功能。");
  get("logs").onclick=()=>window.showLauncherLog("logs");
  get("serviceLogs").onclick=()=>window.showLauncherLog("serviceLogs");

  // 原画与图库分开加载。首屏只读当前背景，图库打开时才创建缩略图按钮。
  const art=[...Array.from({length:18},(_,i)=>`bg${i+1}.webp`),
    "sirocco.jpg","black-crow.jpg","exile-mountain.jpg","swordsman.jpg"];
  const storageKey="dnf100cn.launcher.wallpaper";
  let picture=17;
  try{
    const saved=art.indexOf(localStorage.getItem(storageKey));
    if(saved>=0)picture=saved;
    else{
      const old=JSON.parse(localStorage.getItem("poe.100cn.desktop.v1"));
      if(old?.wallEdition===3&&Number.isInteger(old.picture)&&old.picture>=0&&old.picture<4)picture=18+old.picture;
    }
  }catch{ /* 本地偏好不可读时仍应正常启动。 */ }
  const cover=document.querySelector(".wallpaper"), grid=document.querySelector(".artgrid");
  const artDialog=get("artDialog");
  const number=i=>String(i+1).padStart(2,"0");
  function markPicture(){
    for(const b of grid.children)b.setAttribute("aria-pressed",String(Number(b.dataset.image)===picture));
  }
  function pickImage(index,save=true){
    picture=(index+art.length)%art.length;
    const path="Wallpapers/"+art[picture];
    cover.src=path;
    get("management").style.setProperty("--scenery",`url("${path}")`);
    get("artNumber").textContent=`${number(picture)} / ${art.length}`;
    markPicture();
    if(save){
      try{localStorage.setItem(storageKey,art[picture]);}
      catch{toast("无法保存原画偏好，本次选择仅在当前页面保留。");}
    }
  }
  cover.onerror=()=>{
    if(picture!==20)pickImage(20,false);
    else cover.hidden=true;
  };
  cover.onload=()=>{cover.hidden=false;};
  get("prevArt").onclick=()=>pickImage(picture-1);
  get("nextArt").onclick=()=>pickImage(picture+1);
  get("openArt").onclick=()=>{
    if(!grid.childElementCount){
      art.forEach((_,i)=>{
        const b=document.createElement("button");
        b.dataset.image=i;
        b.setAttribute("aria-label","原画 "+number(i));
        b.style.backgroundPosition=`${(i%6)*20}% ${Math.floor(i/6)*100/3}%`;
        b.onclick=()=>{pickImage(i);artDialog.close();};
        const label=document.createElement("span");
        label.textContent=number(i);
        b.append(label);
        grid.append(b);
      });
    }
    markPicture();
    artDialog.showModal();
    grid.children[picture].focus();
  };

  const mods=mountModPanel(notice);
  get("modInfo").onclick=()=>notice("MOD 功能重构中","当前版本暂时关闭 MOD 管理、检测、校验与合并，恢复后另行开放。");
  function route(){
    for(const d of document.querySelectorAll("dialog[open]"))d.close();
    // MOD 功能重构期间不开放管理页，旧的 #mods 入口直接留在首页。
    const managing=false;
    get("stage").hidden=managing;
    get("management").hidden=get("mods").hidden=!managing;
    document.body.classList.toggle("in-management",managing);
    if(managing)mods.open();
    window.scrollTo(0,0);
  }
  const play=get("play"), choose=get("chooseClient"), auto=get("autoClient");
  const start=get("startService"), stop=get("stopService"), path=get("clientPath");
  let client="";
  function lockActions(){
    play.disabled=choose.disabled=auto.disabled=start.disabled=stop.disabled=true;
  }
  function send(button,action){
    if(!bridge||button.disabled)return;
    lockActions();
    window.launchAction(action);
  }
  choose.onclick=()=>send(choose,"chooseClient");
  auto.onclick=()=>{
    if(!client)send(auto,"autoClient");
    else notice("恢复自动查找？","将改为在登录器旁的 Client 目录中查找 DNF.exe，不会移动客户端文件。","自动查找",()=>send(auto,"autoClient"));
  };
  start.onclick=()=>send(start,"startService");
  stop.onclick=()=>send(stop,"stopService");
  play.onclick=()=>send(play,client?"play":"chooseClient");
  function setState(data){
    mods.state(data);
    get("serverText").textContent=data.label;
    get("service").dataset.phase=data.busy?"pending":data.phase;
    const running=data.canStopService||data.phase==="ready"||data.phase==="stopping";
    start.hidden=Boolean(running);
    stop.hidden=!running;
    start.disabled=!data.canStartService;
    stop.disabled=!data.canStopService;
    client=data.clientPath||"";
    path.textContent=client||"未找到 DNF.exe";
    path.title=client;
    choose.disabled=auto.disabled=!data.canChooseClient;
    choose.title=choose.disabled?"请在客户端和服务退出、登录器空闲后选择目录。":"选择 DNF.exe 所在目录";
    const selecting=!client&&!data.launching&&!data.playing;
    play.disabled=selecting?!data.canChooseClient:!data.canPlay;
    play.querySelector("span").textContent=data.launching?"正在启动":data.playing?"客户端运行中":selecting?"选择客户端":"启动客户端";
    play.setAttribute("aria-busy",String(Boolean(data.launching)));
    get("life").textContent=selecting&&data.canStopService?"请先停止本机服务，再选择客户端目录。":
      data.tip||(selecting?"请选择 DNF.exe 所在目录，或使用自动查找。":"");
  }
  bridge?.addEventListener("message",({data})=>{
    if(data.type==="state")setState(data);
    if(data.type==="notice")toast(data.message);
    if(data.type==="mods")mods.receive(data);
  });
  function initialize(){
    lockActions();
    window.launchAction("ready");
    route();
  }
  pickImage(picture,false);
  // 不再等待壁纸解码或定时器，宿主可立即返回服务状态。
  initialize();
  window.addEventListener("hashchange",route);
  window.addEventListener("pageshow",e=>{if(e.persisted)initialize();});
})();
