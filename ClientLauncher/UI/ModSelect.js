"use strict";
(()=>{
  const bridge=window.chrome?.webview;
  if(!bridge)return;
  const box=document.createElement("dialog");
  box.id="workPicker";box.setAttribute("aria-labelledby","wpTitle");
  const icon=d=>'<svg aria-hidden="true" viewBox="0 0 24 24" class="icon"><path d="'+d+'"/></svg>';
  const folderIcon=icon("M3 6V4h7l2 3h9v13H3ZM3 10h18");
  box.innerHTML='<div class="dialoghead flex between"><h2 id="wpTitle"></h2><button class="close" aria-label="关闭">'+icon("M6 6l12 12M6 18 18 6")+'</button></div>'+
    '<div class="wpBody"><nav aria-label="常用位置和磁盘"></nav><div class="wpMain">'+
    '<div class="wpTop"><button id="wpUp" title="上一级" aria-label="上一级">'+icon("M12 20V4M5 11l7-7 7 7")+'</button><bdi></bdi>'+
    '<button id="wpRefresh" title="刷新" aria-label="刷新">'+icon("M20 10a8 8 0 1 0 0 5M20 4v6h-6")+'</button></div>'+
    '<input id="wpSearch" type="search" placeholder="筛选当前目录" aria-label="筛选当前目录">'+
    '<div id="wpList"></div></div></div>'+
    '<footer><p role="status"></p><button class="btn" id="wpCancel">取消</button><button class="btn primary" id="wpChoose">添加</button></footer>';
  document.body.append(box);
  const q=s=>box.querySelector(s),list=q("#wpList"),search=q("#wpSearch"),choose=q("#wpChoose");
  let page=null,selected=new Set(),waiting=false,done=false;
  function send(op,arg=""){
    window.launchAction("picker:"+page.view+":"+op+":"+arg);
  }
  function request(op,arg){
    if(!page||waiting)return;
    waiting=true;send(op,arg);
    q(".wpBody").inert=true;
    choose.disabled=true;
    q("footer p").textContent=op==="pick"?"正在核对选择…":"正在读取目录…";
  }
  function status(){
    choose.disabled=waiting||(!page.up&&!selected.size);
    choose.textContent=selected.size?"添加所选 ("+selected.size+")":page.up?"添加当前目录":"添加";
    const note=q("footer p");
    note.classList.toggle("wpError",!!page.error);
    note.textContent=page.error||(selected.size?"已选 "+selected.size+" 个文件，添加后默认停用。":"打开作品目录，或勾选文件。自动识别 NPK、PVF 脚本和混合作品。");
  }
  function render(){
    const find=search.value.toLowerCase().trim();
    list.replaceChildren(); list.scrollTop=0;
    const ids=[];
    page.items.forEach((item,i)=>{if(!find||item.name.toLowerCase().includes(find))ids.push(i)});
    if(!ids.length){
      const empty=document.createElement("p");
      empty.textContent=!page.current?"先选择常用位置或本机磁盘。":find?"没有找到匹配项。":
        "这里没有子目录或支持的文件。";
      list.append(empty);
    }
    let offset=0;
    function more(){
      const limit=Math.min(offset+150,ids.length);
      const fragment=document.createDocumentFragment();
      for(;offset<limit;offset++){
        const i=ids[offset],item=page.items[i];
        const row=document.createElement(item.dir?"button":"label");
        if(item.dir){
          row.innerHTML=folderIcon;row.onclick=()=>request("open",i);
        }else{
          const input=document.createElement("input");
          input.type="checkbox";input.checked=selected.has(i);
          input.onchange=()=>{if(input.checked)selected.add(i);else selected.delete(i);page.error="";status()};
          row.append(input);
        }
        const label=document.createElement("bdi");label.textContent=item.name;row.title=item.name;row.append(label);
        fragment.append(row);
      }
      if(offset<ids.length){
        const next=document.createElement("button");
        next.className="wpMore";next.textContent="显示更多（还剩 "+(ids.length-offset)+" 项）";
        next.onclick=()=>{next.remove();more()};
        fragment.append(next);
      }
      list.append(fragment);
    }
    more();status();
  }
  function close(){
    if(!page)return;
    if(!done)send("cancel");
    page=null;selected.clear();list.replaceChildren();search.value="";
  }
  q(".close").onclick=q("#wpCancel").onclick=()=>box.close();
  box.addEventListener("close",close);
  q("#wpUp").onclick=()=>request("up");
  q("#wpRefresh").onclick=()=>request("refresh");
  search.oninput=render;
  choose.onclick=()=>request("pick",[...selected].join(","));
  bridge.addEventListener("message",e=>{
    const data=e.data;
    if(data?.type==="modPickerDone"&&page?.view===data.view){done=true;box.close();return}
    if(data?.type!=="modPicker")return;
    if(!box.open&&data.reply){window.launchAction("picker:"+data.view+":cancel");return}
    page=data;done=false;waiting=false;selected.clear();search.value="";
    q(".wpBody").inert=false;
    q("#wpTitle").textContent="添加 MOD";
    const nav=q("nav");
    nav.replaceChildren();
    data.places.forEach((name,i)=>{
      const b=document.createElement("button");b.textContent=name;
      b.onclick=()=>request("place",i);
      nav.append(b);
    });
    const location=q(".wpTop bdi");
    location.textContent=data.current||"选择位置";location.title=data.current;
    location.scrollLeft=location.scrollWidth;
    q("#wpUp").disabled=!data.up;
    q("#wpRefresh").disabled=search.disabled=!data.current;
    render();
    if(!box.open)box.showModal();
    if(data.current)search.focus();else nav.firstElementChild?.focus();
  });
})();
