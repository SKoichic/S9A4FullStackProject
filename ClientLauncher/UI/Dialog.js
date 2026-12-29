"use strict";
(() => {
  const host=window.chrome?.webview;
  if(!host)return;
  const make=(node,cls,str)=>{
    const el=document.createElement(node);
    if(cls)el.className=cls;
    if(str!=null)el.textContent=str;
    return el;
  };
  function frame(title,message) {
    const panel=make("dialog","app-prompt");
    panel.setAttribute("aria-label",title);
    const head=make("div","dialoghead flex between");
    const dismiss=make("button","close","×");
    dismiss.setAttribute("aria-label","关闭");
    dismiss.onclick=()=>panel.close();
    head.append(make("h2","",title),dismiss);
    const body=make("div","app-body");
    body.append(make("p","",message));
    const foot=make("div","app-actions");
    panel.append(head,body,foot);
    document.body.append(panel);
    panel.addEventListener("close",()=>panel.remove(),{once:true});
    function button(name,action,primary=false) {
      const el=make("button",primary?"btn primary":"btn",name);
      el.onclick=action;foot.append(el);return el;
    }
    return {panel,body,button};
  }
  function failure(d) {
    const {panel,button}=frame("操作未完成",d.message);
    if(window.showLauncherLog)button("查看启动日志",()=>{panel.close();window.showLauncherLog("logs");});
    button("知道了",()=>panel.close(),true);
    panel.showModal();
  }
  function showDirectory(d){
    const {panel,body,button}=frame(d.title,d.folder);
    panel.classList.add("app-directory");
    const list=make("ul","dir-items");
    for(const name of d.items)list.append(make("li","",name));
    if(!list.childElementCount)list.append(make("li","empty","暂时没有内容"));
    body.append(list);
    if(d.clipped)body.append(make("p","","仅显示前 500 项。"));
    const copy=button("复制目录路径",async()=>{
      try{await navigator.clipboard.writeText(d.folder);copy.textContent="已复制";}
      catch{const r=document.createRange();r.selectNodeContents(body.firstChild);const s=getSelection();
        s.removeAllRanges();s.addRange(r);copy.textContent="按 Ctrl+C 复制";}
    });
    button("关闭",()=>panel.close(),true);
    panel.showModal();
  }
  host.addEventListener("message",e=>{
    const msg=e.data;
    if(msg?.type==="failure")failure(msg);
    else if(msg?.type==="directory")showDirectory(msg);
    else if(msg?.type==="notice"&&document.body.classList.contains("gm-page")){
      const el=make("output","app-toast",msg.message);document.body.append(el);
      setTimeout(()=>el.remove(),4500);
    }
  });
  if(document.body.classList.contains("gm-page")){
    host.postMessage("shellReady");
    window.addEventListener("pageshow",e=>{if(e.persisted)host.postMessage("shellReady");});
  }
})();
