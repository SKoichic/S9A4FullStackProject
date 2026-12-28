"use strict";
(() => {
  const bridge=window.chrome?.webview;
  const get=id=>document.getElementById("se"+id);
  const dialog=document.getElementById("saveEditDialog");
  const select=get("Role"), status=get("Status"), open=get("Open");
  const integer=Number.isSafeInteger;
  const named=s=>typeof s==="string" && s.trim().length>0;
  const identifier=s=>typeof s==="string" && /^[0-9a-f]{32}$/i.test(s);
  const writing=action=>action==="apply" || action==="restore";
  const prompts={
    list:"正在读取角色列表…", read:"正在读取所选角色…",
    preview:"正在核对修改内容…", restorePreview:"正在查找可以还原的操作…",
    apply:"请在启动器确认窗口中核对修改。", restore:"请在启动器确认窗口中核对还原。"
  };
  let allowed=false, sequence=0, request=null, review=null, ticker, interrupted=false;
  let revision="", roles=[], current=null, inputs=[];
  const node=(name,text)=>{
    const el=document.createElement(name);
    if(text!=null)el.textContent=String(text);
    return el;
  };
  function tell(text,kind=""){
    status.textContent=text;
    status.dataset.kind=kind;
  }
  function controls(){
    const blocked=!allowed || !!request;
    const dirty=inputs.some(({input})=>input.value!=="");
    const ready=current && !review && !blocked;
    open.disabled=!allowed;
    get("Close").disabled=writing(request?.action);
    get("Reload").disabled=blocked || !!review || dirty;
    select.disabled=blocked || !roles.length || !!review || dirty;
    for(const {input} of inputs)input.disabled=!ready;
    get("Fields").hidden=get("Draft").hidden=!current || !!review;
    get("Confirm").hidden=get("Review").hidden=!review;
    get("Restore").disabled=!ready || dirty;
    get("Clear").disabled=!ready || !dirty;
    get("Preview").disabled=!ready || !inputs.some(({field,input})=>input.value!=="" && Number(input.value)!==field.value) ||
      inputs.some(({input})=>input.getAttribute("aria-invalid")==="true");
    get("Cancel").disabled=!review || !!request;
    get("Submit").disabled=blocked || !review;
    get("Body").setAttribute("aria-busy",String(!!request));
  }
  function post(action,args={}){
    const id=++sequence;
    bridge.postMessage("saveEdit:"+JSON.stringify({id,action,...args}));
    return id;
  }
  function cancelToken(){
    try{post("cancel")}catch{ /* 未交付的令牌仍由启动器按时作废。 */ }
  }
  // 宿主先发结果，再恢复按钮。只在这次回复后补一次焦点。
  let pendingFocus=null;
  function focusOnReady(target){
    pendingFocus=null;
    if(!dialog.open || request || !target)return;
    if(!allowed){pendingFocus=target;return}
    if(!target.disabled && target.isConnected)target.focus();
  }
  function clearPreview(){
    clearInterval(ticker);
    review=null;
    get("Clock").textContent=get("Summary").textContent="";
    get("Diffs").replaceChildren();
  }
  function clearRole(){
    clearPreview();
    inputs=[];
    current=null;
    get("Inputs").replaceChildren();
  }
  function reset(){
    pendingFocus=null;
    clearTimeout(request?.timer);
    request=null;
    clearRole();
    roles=[];
    revision="";
    select.replaceChildren(new Option("请选择本机角色",""));
    controls();
  }
  function finish(text,kind="error"){
    reset();
    tell(text+" 如需继续，请点「重新读取」。",kind);
    focusOnReady(get("Reload"));
  }
  // 宿主先发写入结果，再报告空闲。空闲只表示操作结束，不能替代结果。
  function releaseUnknownWrite(){
    if(!writing(request?.action) || !request.timedOut || !request.released)return;
    reset();
    tell("上次写入结果未知，请勿重复提交。可关闭窗口，或在启动器空闲时点「重新读取」核对角色数值。","error");
    get("Close").focus();
  }
  function send(action,args={}){
    if(request || !allowed || !dialog.open)return;
    pendingFocus=null;
    const start=Date.now();
    try{
      const id=post(action,args);
      request={id,action,start};
      request.timer=setTimeout(()=>{
        if(request?.id!==id)return;
        if(writing(action)){
          request.timedOut=true;
          tell("仍在等待启动器回复，请检查确认窗口。请勿重复提交。");
          releaseUnknownWrite();
          return;
        }
        cancelToken();
        finish("读取或预览超时，未提交任何修改。");
      },30000);
      tell(prompts[action]);
      controls();
    }catch{
      cancelToken();
      finish("无法与启动器通信，请先核对存档状态。");
    }
  }
  function reload(){
    if(request || !allowed || !dialog.open)return;
    reset();
    send("list");
  }
  function check(test){
    if(!test)throw new Error("invalid response");
  }
  function showList(data){
    check(identifier(data.revision) && Array.isArray(data.roles));
    const keys=new Set();
    for(const role of data.roles){
      check(identifier(role.key) && named(role.label) && !keys.has(role.key));
      keys.add(role.key);
      select.add(new Option(role.label,role.key));
    }
    roles=data.roles;
    revision=data.revision;
    select.value="";
    tell(roles.length ? "请选择要查看的角色。" : "未找到本机角色。请先创建角色并退出游戏。");
    controls();
    focusOnReady(roles.length?select:get("Reload"));
  }
  function readRole(){
    if(select.disabled)return;
    clearRole();
    const role=roles.find(x=>x.key===select.value);
    if(role)send("read",{key:role.key,revision});
    else{
      controls();
      tell("请选择要查看的角色。");
    }
  }
  // 只发玩家明确填入的变化。空白框保留原值，禁止舍入、夹值和指数写法。
  function collect(){
    const changes=Object.create(null);
    let dirty=false, invalid="";
    for(const {field,input} of inputs){
      const raw=input.value, value=Number(raw);
      const valid=raw==="" || (/^-?[0-9]+$/.test(raw) && integer(value) && value>=field.min && value<=field.max);
      input.setAttribute("aria-invalid",String(!valid));
      if(raw==="")continue;
      dirty=true;
      if(!valid){
        if(!invalid)invalid=field.label+"请输入 "+field.min+" 至 "+field.max+" 的整数。";
      }else if(value!==field.value)changes[field.key]=value;
    }
    controls();
    const count=Object.keys(changes).length;
    if(invalid)tell(invalid,"error");
    else if(count)tell("将修改 "+count+" 项。清空输入后可切换角色或预览还原。");
    else if(dirty)tell("输入与原值相同。清空输入后可切换角色或预览还原。");
    else tell(inputs.length?"可修改的项目请填写整数。":"此角色的项目均为只读。");
    return count && !invalid ? changes : null;
  }
  function showFields(data,role){
    check(Array.isArray(data.fields) && data.fields.length);
    current=role;
    const keys=new Set();
    for(const field of data.fields){
      check(named(field.key) && !keys.has(field.key) && named(field.label) && integer(field.value) &&
        integer(field.min) && integer(field.max) && typeof field.editable==="boolean" &&
        (!field.editable || field.min<=field.max));
      keys.add(field.key);
      const row=node("tr"), title=node("th",field.label), entry=node("td");
      title.scope="row";
      const info=node("small");
      info.id="seRange"+keys.size;
      if(field.min<=field.max)info.textContent=field.min+" 至 "+field.max;
      if(named(field.hint))info.append(node("span",field.hint));
      title.append(info);
      if(field.editable){
        const input=node("input");
        input.className="control";
        input.type="text";
        input.autocomplete="off";
        input.inputMode="numeric";
        input.placeholder="不修改";
        input.setAttribute("aria-label",field.label+"新值，原值 "+field.value);
        input.setAttribute("aria-describedby",info.id);
        input.oninput=collect;
        inputs.push({field,input});
        entry.append(input);
      }else entry.append(node("span","只读"));
      row.append(title,node("td",field.value),entry);
      get("Inputs").append(row);
    }
    collect();
    get("Body").scrollTop=0;
    focusOnReady(inputs[0]?.input??get("Restore"));
  }
  function preview(restore){
    if(!current || review || request || !allowed || !dialog.open)return;
    const key=current.key;
    if(restore){
      if(!get("Restore").disabled)send("restorePreview",{key,revision});
    }else{
      const changes=collect();
      if(changes)send("preview",{key,revision,changes});
    }
  }
  function updateClock(){
    if(!review || request)return;
    const seconds=Math.ceil((review.until-Date.now())/1000);
    if(seconds<=0){
      cancelToken();
      finish("预览已过期，未提交任何修改。");
    }else get("Clock").textContent=seconds+" 秒后过期";
  }
  function showPreview(data,action,start){
    check(identifier(data.token) && Array.isArray(data.diffs) && data.diffs.length);
    const restore=action==="restorePreview";
    for(const diff of data.diffs){
      check(named(diff.label) && integer(diff.before) && integer(diff.after));
      const row=node("tr"), title=node("th",diff.label);
      title.scope="row";
      row.append(title,node("td",diff.before),node("td",diff.after));
      get("Diffs").append(row);
    }
    get("Summary").textContent=(restore?"还原预览":"修改预览")+" · "+current.label+" · "+data.diffs.length+" 项";
    get("After").textContent=restore?"还原后":"修改后";
    get("Submit").textContent=restore?"确认还原":"确认修改";
    review={token:data.token,action:restore?"restore":"apply",until:start+120000};
    get("Body").scrollTop=0;
    tell("请核对角色和全部变化。下一步还需在启动器弹窗确认。");
    controls();
    get("Cancel").focus();
    ticker=setInterval(updateClock,1000);
    updateClock();
  }
  function submit(){
    if(!dialog.open || request || !allowed || !review || !current)return;
    updateClock();
    if(!review)return;
    clearInterval(ticker);
    get("Clock").textContent="";
    send(review.action,{key:current.key,revision,token:review.token});
  }
  function receive(data){
    if(!request || data.id!==request.id || data.action!==request.action)return;
    const {action,start}=request;
    clearTimeout(request.timer);
    request=null;
    if(data.ok!==true){
      cancelToken();
      finish(named(data.error)?data.error:"操作未完成，请核对存档状态。");
      return;
    }
    try{
      if(writing(action)){
        check(named(data.message));
        finish(data.message,"done");
      }else if(action==="list")showList(data);
      else{
        const role=roles.find(x=>x.key===select.value);
        check(role && role.key===data.key && role.label===data.label && revision===data.revision);
        if(action==="read")showFields(data,role);
        else{
          check(current===role);
          showPreview(data,action,start);
        }
      }
    }catch{
      cancelToken();
      finish(writing(action)?"未能核对写入结果，请先检查存档状态。":"角色、存档版本或数据格式不匹配，未提交任何修改。");
    }
  }
  function state(data){
    allowed=!!bridge && data.canSaveEdit===true;
    const hint=data.playing || data.launching ? "请先退出游戏" :
      data.phase==="ready" && data.canBackup ? "可先点「立即备份」，等服务退出后再修改" :
      data.busy ? "请等待当前操作结束" : "请等待游戏和本机服务退出";
    open.title=allowed?"查看并修改本机角色":hint;
    get("Gate").hidden=allowed;
    get("Gate").textContent=allowed?"":hint;
    // 读写期间宿主也会报告 busy，不能据此丢弃请求、确认窗口或结果。
    if(writing(request?.action)){
      if(data.busy===true){
        request.sawBusy=true;
        request.released=false;
      }else if(data.busy===false && request.sawBusy){
        request.released=true;
        releaseUnknownWrite();
      }
    }
    if(!allowed && !request && dialog.open && roles.length && !data.busy){
      cancelToken();
      finish(hint+"。");
    }
    controls();
    if(pendingFocus && !data.busy){
      if(allowed)focusOnReady(pendingFocus);
      else pendingFocus=null;
    }
  }
  open.onclick=()=>{
    if(!allowed || dialog.open || request || location.hash!=="#saves" || document.getElementById("saves").hidden)return;
    dialog.showModal();
    if(interrupted){
      interrupted=false;
      finish("上次写入结果未知，请核对角色数值，避免重复提交。");
      return;
    }
    reload();
  };
  get("Reload").onclick=reload;
  select.onchange=readRole;
  get("Clear").onclick=()=>{
    for(const {input} of inputs)input.value="";
    collect();
  };
  get("Preview").onclick=()=>preview(false);
  get("Restore").onclick=()=>preview(true);
  get("Submit").onclick=submit;
  get("Cancel").onclick=()=>{
    if(!review || request)return;
    // 只撤销这一次预览，角色和版本仍供草稿再次预览。
    try{post("discard")}catch{
      cancelToken();
      finish("无法撤销预览，未提交任何修改。");
      return;
    }
    const back=review.action==="restore" ? get("Restore") :
      (inputs.find(({input})=>input.value!=="")?.input??inputs[0]?.input??get("Restore"));
    clearPreview();
    collect();
    tell("已取消预览，未提交任何修改。");
    focusOnReady(back);
  };
  get("Close").onclick=()=>dialog.close();
  dialog.oncancel=e=>{if(writing(request?.action))e.preventDefault()};
  dialog.onclose=()=>{
    if(dialog.open)return;
    // 首页切换会关闭全部 dialog，写入期间仍需展示最终回执。
    if(writing(request?.action)){dialog.showModal();return}
    if(revision || review || request)cancelToken();
    reset();
    tell("");
  };
  window.addEventListener("pageshow",event=>{
    if(!event.persisted)return;
    // 恢复的是旧页面，宿主已失效旧预览。只保留未确认写入的提示，不补发任何修改。
    interrupted=interrupted||writing(request?.action);
    allowed=false;
    reset();
  });
  bridge?.addEventListener("message",e=>{
    if(e.data?.type==="state")state(e.data);
    else if(e.data?.type==="saveEdit")receive(e.data);
  });
})();
