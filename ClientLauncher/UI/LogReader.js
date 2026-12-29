"use strict";
(() => {
  const bridge=window.chrome?.webview;
  const panel=document.createElement("dialog");
  panel.id="logReader";
  panel.setAttribute("aria-labelledby","readerTitle");
  // 这里只创建固定控件。日志、检索词和错误信息均作为纯文本显示。
  panel.innerHTML=`
    <div class="lr-head">
      <h2 id="readerTitle">运行日志</h2>
      <button type="button" data-bug-collect aria-haspopup="dialog" aria-controls="bugReport" title="在本机生成日志包，不会上传">
        <i data-i="box"></i><span>一键收集 BUG 日志</span>
      </button>
      <button class="close" aria-label="关闭日志" title="关闭日志 (Esc)"><i data-i="close"></i></button>
    </div>
    <div class="lr-tools">
      <div class="lr-switch" role="group" aria-label="选择日志">
        <button data-log="logs"><i data-i="book"></i>启动日志</button>
        <button data-log="serviceLogs"><i data-i="server"></i>服务日志</button>
      </div>
      <label class="lr-search"><i data-i="search"></i>
        <input type="search" placeholder="筛选关键词" aria-label="按关键词筛选日志" autocomplete="off" spellcheck="false" maxlength="120">
      </label>
      <button class="lr-filter" aria-pressed="false" title="只看警告和错误">仅看异常</button>
      <button class="lr-sync" title="立即刷新">
        <svg class="icon" viewBox="0 0 24 24" aria-hidden="true"><path d="M20 10a8 8 0 1 0 0 5M20 4v6h-6"/></svg>刷新
      </button>
      <button class="lr-pause"></button>
    </div>
    <div class="lr-content" tabindex="0" role="region" aria-label="日志内容"></div>
    <div class="lr-foot">
      <span class="lr-count" role="status"></span>
      <span class="lr-time"></span>
      <button class="lr-latest" hidden><i data-i="down"></i>回到最新</button>
    </div>`;
  document.body.append(panel);
  icons(panel);
  const pick=selector=>panel.querySelector(selector);
  const view=pick(".lr-content"),input=pick("input"),count=pick(".lr-count");
  const time=pick(".lr-time"),pause=pick(".lr-pause"),refresh=pick(".lr-sync"),latest=pick(".lr-latest");
  const tabs=Array.from(panel.querySelectorAll("[data-log]"));
  let kind="",rows=[],loaded=false,paused=false,pending=false,clipped=false;
  let timer,timeout,problem="";
  const filter=pick(".lr-filter");
  const severity=line=>/失败|异常|错误|超时|未能|\b(?:error|fatal|exception|failed)\b/i.test(line)?"lr-danger":
    /警告|提醒|\bwarn(?:ing)?\b/i.test(line)?"lr-warning":"";
  filter.onclick=()=>{
    filter.setAttribute("aria-pressed",String(filter.getAttribute("aria-pressed")!=="true"));
    render();
  };

  function resetRequest(){
    clearTimeout(timer);
    clearTimeout(timeout);
    pending=false;
    refresh.disabled=false;
    view.setAttribute("aria-busy","false");
  }
  const bugReport=document.getElementById("bugReport");
  const following=()=>panel.open&&!document.hidden&&!bugReport?.open&&!paused&&!pending&&!problem;
  function updateIfVisible(){
    clearTimeout(timer);
    if(following())read();
  }
  // 隐藏页面或查看收集结果时停读，返回只补一次。手动暂停、上翻和报错状态保持不变。
  document.addEventListener("visibilitychange",updateIfVisible);
  bugReport?.addEventListener("close",updateIfVisible);
  function schedule(){
    clearTimeout(timer);
    if(following())timer=setTimeout(updateIfVisible,2500);
  }
  function read(){
    if(!panel.open||pending)return;
    resetRequest();
    if(!bridge||typeof window.launchAction!=="function"){
      showError("请从工作区的 100CN 启动器打开日志。");return;
    }
    pending=true;
    refresh.disabled=true;
    view.setAttribute("aria-busy","true");
    timeout=setTimeout(()=>showError("读取超时，请点击刷新。"),10000);
    try{window.launchAction(kind);}
    catch{showError("无法连接启动器，请稍后刷新。");}
  }
  function showError(message){
    resetRequest();
    problem=message;
    time.textContent="";
    render();
  }
  function setPaused(value){
    paused=value;
    pause.textContent=paused?"继续更新":"暂停更新";
    pause.title=paused?"继续自动刷新并显示最新记录":"暂停自动刷新";
    pause.classList.toggle("lr-paused",paused);
    if(paused)resetRequest();
  }
  function atBottom(){
    return view.scrollHeight-view.scrollTop-view.clientHeight<5;
  }
  function follow(){
    view.scrollTop=view.scrollHeight;
    latest.hidden=true;
  }
  function requestLatest(){
    const selection=window.getSelection();
    if(selection&&view.contains(selection.anchorNode))selection.removeAllRanges();
    follow();read();
  }
  function message(text){
    const empty=document.createElement("p");
    empty.className="lr-empty";
    empty.textContent=text;
    view.replaceChildren(empty);
    latest.hidden=true;
  }
  function render(){
    view.classList.toggle("lr-error",!!problem);
    if(problem){count.textContent="读取失败";message(problem);return;}
    if(!loaded){count.textContent="正在读取";message("正在读取日志…");return;}
    const query=input.value.trim().toLowerCase();
    const issues=filter.getAttribute("aria-pressed")==="true";
    const fragment=document.createDocumentFragment();
    let found=0;
    for(const line of rows){
      const level=severity(line);
      if(issues&&!level)continue;
      const index=query?line.toLowerCase().indexOf(query):-1;
      if(query&&index===-1)continue;
      found++;
      const item=document.createElement("div");
      item.className="lr-row";
      if(level)item.classList.add(level);
      if(issues)item.dataset.level=level==="lr-danger"?"错误":"提醒";
      if(query){
        const mark=document.createElement("mark");
        mark.textContent=line.slice(index,index+query.length);
        item.append(line.slice(0,index),mark,line.slice(index+query.length));
      }else{
        const date=/^\[?(?:\d{4}[-/]\d{2}[-/]\d{2}[ T])?\d{2}:\d{2}:\d{2}(?:[.,]\d+)?\]?/.exec(line);
        if(date){
          const stamp=document.createElement("span");
          stamp.textContent=date[0];
          item.append(stamp,line.slice(date[0].length));
        }else item.textContent=line;
      }
      fragment.append(item);
    }
    count.textContent=(clipped?"最近 ":"共 ")+rows.length+" 行"+(query||issues?" · 匹配 "+found+" 行":"");
    if(!rows.length){
      message(kind==="logs"?"还没有启动记录。":"还没有服务记录。点击「开始游戏」后可在这里查看。");
    }else if(!found)message(query?"没有匹配项，请更换关键词或关闭筛选。":"当前日志中没有警告或错误。");
    else{view.replaceChildren(fragment);follow();}
  }
  function select(next){
    resetRequest();
    kind=next;
    rows=[];loaded=false;clipped=false;problem="";
    input.value="";time.textContent="";
    setPaused(false);
    for(const tab of tabs)tab.setAttribute("aria-pressed",String(tab.dataset.log===kind));
    view.setAttribute("aria-label",kind==="logs"?"启动日志内容":"服务日志内容");
    render();read();
  }
  bridge?.addEventListener("message",event=>{
    const data=event.data;
    if(!panel.open||!pending||data?.type!=="logView"||data.kind!==kind)return;
    resetRequest();
    if(data.error||!Array.isArray(data.lines)){
      showError(data.error||"没有收到日志，请点击刷新。");return;
    }
    const incoming=data.lines.map(String);
    const changed=!loaded||problem||clipped!==data.clipped||rows.length!==incoming.length||
      rows.some((value,i)=>value!==incoming[i]);
    // 选中文字或向上翻阅时，保持当前行和选区，避免新记录把阅读位置推走。
    const selection=window.getSelection();
    if(loaded&&!problem&&(!atBottom()||(selection&&!selection.isCollapsed&&view.contains(selection.anchorNode)))){
      setPaused(true);return;
    }
    loaded=true;problem="";rows=incoming;clipped=data.clipped;
    time.textContent=data.updated?"更新于 "+data.updated:"";
    if(changed)render();
    schedule();
  });
  for(const tab of tabs)tab.onclick=()=>{if(kind!==tab.dataset.log)select(tab.dataset.log);};
  input.oninput=render;
  refresh.onclick=requestLatest;
  pause.onclick=()=>{
    setPaused(!paused);
    if(!paused)requestLatest();
  };
  view.onscroll=()=>{
    if(!panel.open)return;
    latest.hidden=atBottom();
    if(!latest.hidden)setPaused(true);
  };
  latest.onclick=()=>{setPaused(false);requestLatest();};
  panel.addEventListener("keydown",event=>{
    if(event.ctrlKey&&event.key.toLowerCase()==="f"){
      event.preventDefault();input.focus();input.select();
    }
  });
  pick(".close").onclick=()=>panel.close();
  panel.addEventListener("close",()=>{
    if(panel.open)return;
    resetRequest();
    rows=[];kind="";problem="";input.value="";
    filter.setAttribute("aria-pressed","false");
    view.replaceChildren();
  });
  window.showLauncherLog=next=>{
    if(next!=="logs"&&next!=="serviceLogs")return;
    if(!panel.open)panel.showModal();
    select(next);
    tabs.find(tab=>tab.dataset.log===kind).focus({preventScroll:true});
  };
})();

// 两个入口共用一次请求。收集与日志阅读分开，关闭结果窗不打断宿主写包。
(() => {
  const bridge=window.chrome?.webview;
  const dialog=document.getElementById("bugReport");
  if(!dialog)return;
  const get=id=>dialog.querySelector("#"+id);
  const status=get("bugStatus"),detail=get("bugDetail"),message=get("bugMessage");
  const locationBox=get("bugLocation"),file=get("bugFile"),openStatus=get("bugOpenStatus");
  const retry=get("bugRetry"),reveal=get("bugReveal");
  const entries=document.querySelectorAll("[data-bug-collect]");
  let pending="",timeout,unread=false,requestId=0;
  let hostBusy=false,delayed=false,idleTimer,late="";
  function label(text){
    for(const button of entries)button.querySelector("span").textContent=text;
  }
  function note(element,text){
    element.textContent=typeof text==="string"?text:"";
    element.hidden=!element.textContent;
  }
  function amount(value){
    return Number.isSafeInteger(value)&&value>0?value:0;
  }
  function size(bytes){
    if(bytes>=1048576)return (bytes/1048576).toFixed(1)+" MB";
    if(bytes>=1024)return Math.ceil(bytes/1024)+" KB";
    return bytes+" 字节";
  }
  function offerRetry(){
    if(!pending)return;
    const type=pending;
    receive({type,id:requestId,ok:false,message:hostBusy?"长时间未收到结果，请确认启动器空闲后再重试。":"未收到启动器返回的结果，请重试。"});
    // 直到用户主动发起下一次操作，仍可接收本次迟到的结果。
    late=type;
  }
  function waitForIdle(){
    clearTimeout(idleTimer);
    if(delayed&&!hostBusy)idleTimer=setTimeout(offerRetry,2000);
  }
  function onTimeout(){
    if(!pending)return;
    delayed=true;
    if(hostBusy)note(pending==="bugReport"?message:openStatus,"启动器仍在处理，可先关闭此窗口，稍后查看结果。");
    waitForIdle();
    // 忙状态也可能是最后一条消息。两分钟后允许手动重试，不主动补发请求。
    timeout=setTimeout(offerRetry,120000);
  }
  function receive(data){
    if(data?.type==="state"){
      if(typeof data.busy==="boolean"&&hostBusy!==data.busy){
        hostBusy=data.busy;
        waitForIdle();
      }
      return;
    }
    const expected=pending||late;
    if(!expected||data?.type!==expected||data.id!==requestId)return;
    clearTimeout(timeout);
    clearTimeout(idleTimer);
    delayed=false;
    pending=late="";
    retry.disabled=reveal.disabled=false;
    dialog.removeAttribute("aria-busy");
    if(data.type==="bugReveal"){
      openStatus.classList.toggle("bug-error",data.ok!==true);
      note(openStatus,data.message||(data.ok===true?"已请求在资源管理器中定位日志包。":"无法打开所在位置，请重试或复制上方路径。"));
    }else{
      const ok=data.ok===true&&typeof data.file==="string"&&data.file.trim().length>0;
      const sources=amount(data.sources),events=amount(data.entries),bytes=amount(data.bytes);
      status.classList.toggle("bug-error",!ok);
      status.textContent=!ok?"未能确认日志包已生成":events?"日志包已保存":"已保存环境摘要";
      const summary=events?"已读取 "+sources+" 份日志，共提取 "+events+" 条事件":
        sources?"已读取 "+sources+" 份日志，未找到可收集的事件":"未读到完整的日志行";
      if(ok){
        detail.textContent=summary+(bytes?" · "+size(bytes):"");
        note(message,data.message);
      }else{
        detail.textContent=typeof data.message==="string"&&data.message.trim()?data.message:
          "请检查保存位置是否可写、磁盘空间是否充足，然后重试。";
        note(message,"");
      }
      file.value=ok?data.file:"";
      locationBox.hidden=reveal.hidden=!ok;
      retry.classList.toggle("primary",!ok);
      retry.textContent=ok?"重新收集":"重试";
      retry.hidden=false;
    }
    unread=!dialog.open;
    label(unread?"查看收集结果":"一键收集 BUG 日志");
  }
  function request(type){
    if(pending)return;
    late="";
    pending=type;
    requestId=requestId>=999999999?1:requestId+1;
    const collecting=type==="bugReport";
    retry.disabled=reveal.disabled=true;
    dialog.setAttribute("aria-busy","true");
    if(collecting){
      status.classList.remove("bug-error");
      status.textContent="正在收集 BUG 日志…";
      detail.textContent="正在整理版本、运行状态和日志中的关键事件与错误摘要。";
      file.value="";
      locationBox.hidden=retry.hidden=reveal.hidden=true;
      note(message,"");
    }
    openStatus.classList.remove("bug-error");
    note(openStatus,collecting?"":"正在打开所在位置…");
    label(collecting?"收集中…":"查看收集结果");
    const fail=text=>receive({type,id:requestId,ok:false,message:text});
    if(!bridge||typeof window.launchAction!=="function"){
      fail("请从 100CN 启动器使用此功能。");
      return;
    }
    timeout=setTimeout(onTimeout,collecting?90000:15000);
    // 文件路径只供本地查看，宿主自行定位最近一次成功生成的日志包。
    try{window.launchAction((collecting?"tools:bugCollect:":"tools:bugReveal:")+requestId);}
    catch{fail("无法连接启动器，请稍后重试。");}
  }
  for(const button of entries)button.onclick=()=>{
    if(!dialog.open)dialog.showModal();
    if(unread){unread=false;label("一键收集 BUG 日志");return;}
    if(!pending)request("bugReport");
  };
  retry.onclick=()=>request("bugReport");
  reveal.onclick=()=>request("bugReveal");
  file.onfocus=()=>file.select();
  window.addEventListener("pageshow",event=>{
    if(!event.persisted)return;
    // 宿主仅向原页面回复，之前的定位票据也已经过期。允许核对后手动重试。
    const type=pending||late;
    if(type){
      receive({type,id:requestId,ok:false,message:"页面已切换，无法确认上次操作结果。请先核对本机日志目录。"});
      unread=true;
      label("查看收集结果");
    }
    reveal.hidden=true;
    hostBusy=false;
  });
  bridge?.addEventListener("message",event=>receive(event.data));
})();
