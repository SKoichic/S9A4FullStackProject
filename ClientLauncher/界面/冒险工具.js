"use strict";
(()=>{
  const get=id=>document.getElementById(id), panel=get("launchTools"), bridge=window.chrome?.webview;
  const tabs=[...panel.querySelectorAll("[data-page]")];
  const note=get("ltNote"),hint=get("ltHint"),bindings=get("ltBindings");
  const row=(tag,text,cls)=>{
    const e=document.createElement(tag);e.textContent=text;if(cls)e.className=cls;return e;
  };
  let state=null,report=null,pending="",waiting="",revision="",original="",editable=false;
  let scanTimer,keyTimer,scanId=0;
  const switches=()=>[...bindings.querySelectorAll("button")];
  const values=()=>switches().map(b=>b.getAttribute("aria-checked")==="true"?"1":"0").join("");
  function controls(){
    const blocked=!state||state.busy||!!pending;
    get("ltScan").disabled=blocked;
    get("ltVerify").disabled=blocked||!state.canApply;
    get("ltVerify").title=get("ltVerify").disabled?"请先退出游戏和本机服务，恢复未完成的 MOD 操作":"与部署记录对照合包、外观资源和作品规则";
    get("ltExport").disabled=blocked||!report;
    get("ltClose").disabled=waiting==="save";
    get("ltReload").disabled=blocked||!!waiting;
    const canChange=!blocked&&!waiting&&state.canNpk&&editable;
    get("ltSave").disabled=!canChange||original===values();
    for(const b of switches())b.disabled=!canChange;
    for(const tab of tabs)tab.disabled=waiting==="save";
  }
  function scan(action){
    if(pending||!bridge)return;
    pending=action;
    scanId=scanId>=999999999?1:scanId+1;
    const id=scanId;
    const deep=action==="verify", exporting=action.startsWith("export:");
    if(!exporting){
      report=null;
      get("ltResult").textContent=deep?"正在核验已装资源…":"正在检查启动环境…";
      get("ltUpdated").textContent="";
      get("ltRows").replaceChildren();
      note.textContent=deep?"核验只读取文件，较大的合包需要一些时间。":"正在核对程序、运行环境和 MOD 清单。";
    }else note.textContent="正在保存到本机…";
    controls();
    const fail=text=>{
      if(!pending||id!==scanId)return;
      clearTimeout(scanTimer);
      pending="";
      if(!exporting)get("ltResult").textContent="检查未完成";
      note.textContent=text;
      controls();
    };
    scanTimer=setTimeout(()=>fail(exporting?"保存结果未确认，请先核对本机启动诊断目录。":"等待回复超时，请稍后重试。"),deep?120000:15000);
    try{window.launchAction("tools:"+action+":"+id);}
    catch{fail("未连接到启动器，请稍后重试。");}
  }
  function showReport(data){
    report=data;
    const issues=data.rows.filter(r=>r.status==="异常"||r.status==="注意").length;
    const summary=get("ltResult");
    summary.textContent=(data.deep?"资源核验":"启动检查")+"完成 · "+(issues?issues+" 项需要处理":"未发现异常");
    summary.classList.toggle("lt-warn",issues>0);
    get("ltUpdated").textContent=data.time;
    const list=get("ltRows");list.replaceChildren();
    for(const r of data.rows){
      const item=row("div","","lt-row");
      item.dataset.status=r.status;
      item.append(row("span",r.name),row("span",r.text,"lt-description"),row("strong",r.status));
      list.append(item);
    }
    note.textContent=(data.deep?"已对照当前部署记录。":"核验资源可进一步检查已装合包和外观文件。")+"诊断只存到本机，不含账号、存档和日志原文。";
  }
  function requestKeys(save=false){
    if(waiting||!bridge)return;
    waiting=save?"save":"read";
    if(!save){revision=original="";editable=false;bindings.replaceChildren();}
    hint.textContent=save?"正在保存开关…":"正在读取当前键位…";
    controls();
    keyTimer=setTimeout(()=>{
      waiting="";editable=false;hint.textContent="未收到回复，请重新读取后确认。";controls();
    },12000);
    window.launchAction(save?"shortcuts:save:"+revision+":"+values():"shortcuts:load");
  }
  function readKeys(data){
    if(!waiting)return;
    clearTimeout(keyTimer);
    waiting="";
    if(data.error){
      editable=false;hint.textContent=data.error;controls();return;
    }
    revision=data.revision;
    editable=data.editable;
    bindings.replaceChildren();
    for(const entry of data.rows){
      const item=row("div","","lt-binding");
      item.append(row("span",entry.name),row("kbd",entry.combo));
      if(entry.id==="settings")item.append(row("span",entry.nativeMenu?"菜单入口":"始终开启","lt-fixed"));
      else{
        const b=row("button","","lt-toggle"),caption=row("span","");
        b.setAttribute("role","switch");b.setAttribute("aria-label",entry.name);
        b.append(caption,row("span","","wide-toggle"));
        function set(on){
          b.setAttribute("aria-checked",String(on));caption.textContent=on?"开启":"关闭";
        }
        set(entry.enabled);
        b.onclick=()=>{
          set(b.getAttribute("aria-checked")!=="true");
          controls();
          hint.textContent=values()===original?"当前开关与已保存配置相同。":"有未保存的更改。保存后下次进游戏生效。";
        };
        item.append(b);
      }
      bindings.append(item);
    }
    original=values();
    hint.textContent=data.saved?"已保存并核对。下次进入游戏生效。":editable?
      "出售和分解按角色选择的品质执行。关闭开关会保留键位和品质。":"游戏运行时仅可查看，退出后请重新读取。";
    controls();
  }
  function select(key){
    for(const tab of tabs){
      const on=tab.dataset.page===key;
      tab.setAttribute("aria-pressed",String(on));
      get(tab.getAttribute("aria-controls")).hidden=!on;
    }
    if(key==="keys"&&!revision&&!waiting)requestKeys();
    if(key==="check"&&!pending&&!report)scan("check");
  }
  for(const tab of tabs)tab.onclick=()=>select(tab.dataset.page);
  for(const b of panel.querySelectorAll("[data-reader]"))b.onclick=()=>{
    panel.close();window.showLauncherLog(b.dataset.reader);
  };
  get("openTools").onclick=()=>{
    panel.showModal();
    if(!pending)report=null;
    if(!waiting){revision=original="";bindings.replaceChildren();}
    select("check");
    tabs[0].focus();
  };
  get("ltCenter").onclick=()=>window.launchAction("tools:center");
  get("ltClose").onclick=()=>panel.close();
  panel.oncancel=e=>{if(waiting==="save")e.preventDefault();};
  get("ltScan").onclick=()=>scan("check");
  get("ltVerify").onclick=()=>scan("verify");
  get("ltExport").onclick=()=>{if(report)scan("export:"+report.stamp);};
  get("ltReload").onclick=()=>requestKeys();
  get("ltSave").onclick=()=>requestKeys(true);
  window.addEventListener("pageshow",event=>{
    if(!event.persisted)return;
    // 换页后宿主不再投递旧检查结果，旧导出凭据和开关版本也不能继续使用。
    clearTimeout(scanTimer);
    clearTimeout(keyTimer);
    state=report=null;
    pending=waiting=revision=original="";
    editable=false;
    bindings.replaceChildren();
    controls();
  });
  bridge?.addEventListener("message",({data})=>{
    if(data.type==="state"){
      state=data;
      get("ltVersion").textContent="v"+data.version;
      controls();return;
    }
    if(data.type==="shortcuts"){readKeys(data);return;}
    if(!pending||data.scanId!==scanId||!["toolError","toolReport","toolExport"].includes(data.type))return;
    clearTimeout(scanTimer);
    pending="";
    if(data.type==="toolReport")showReport(data.report);
    else if(data.type==="toolExport"){
      note.replaceChildren(row("span","已保存到本机　"),row("span",data.file,"lt-file"));
    }else{
      note.textContent=data.error;
      if(!report)get("ltResult").textContent="检查未完成";
    }
    controls();
  });
})();
