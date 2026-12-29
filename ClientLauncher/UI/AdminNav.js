"use strict";
const hallNav=(()=>{
  const header=document.querySelector("[data-hall]");
  const shell=header.closest(".hall");
  const standalone=header.dataset.hall==="gm";
  const params=new URLSearchParams(location.search);
  const tile=window.self!==window.top?params.get("panel"):null;
  const wallpapers=["sirocco","black-crow","exile-mountain","swordsman"];
  const chosen=params.get("art");
  const fromLink=/^[0-3]$/.test(chosen)?Number(chosen):null;
  const navItems=[["mods","box","MOD 管理"],["saves","save","存档管理"],["gm","gm","GM 管理"]];
  header.innerHTML='<a class="hall-home" href="#home">'+glyph("back")+'返回首页</a><nav aria-label="管理界面">'+
    navItems.map(([key,icon,title])=>'<a data-panel="'+key+'">'+glyph(icon)+title+'</a>').join("")+'</nav>';
  if(tile)document.body.classList.add("panel-tile");
  let art=tile?2:(fromLink??2);
  function pageSuffix(){
    const query=new URLSearchParams({art:String(art)});
    for(const key of ["v","ui"]){
      const version=params.get(key);
      if(version&&/^[A-Za-z0-9._-]{1,64}$/.test(version))query.set(key,version);
    }
    return "?"+query;
  }
  function update(name){
    const suffix=pageSuffix();
    const launcher=standalone?"Launcher.html"+suffix:"";
    header.querySelector(".hall-home").href=launcher+"#home";
    for(const a of header.querySelectorAll("[data-panel]")){
      const id=a.dataset.panel;
      a.href=id==="gm"?(standalone?"#mail":"GmAdmin.html"+suffix+"#mail"):launcher+"#"+id;
      a.setAttribute("aria-current",id===name?"page":"false");
    }
  }
  function paint(index){
    art=tile?2:index;
    shell.classList.toggle("mountains",art===2);
    shell.style.setProperty("--scenery",'url("Wallpapers/'+wallpapers[art]+'.jpg")');
    if(!standalone){
      for(const a of document.querySelectorAll('#stage a[href^="GmAdmin.html"]'))a.href="GmAdmin.html"+pageSuffix()+"#mail";
      document.querySelector("#cinema").classList.toggle("mountains",art===2);
    }
  }
  if(standalone){paint(art);update("gm")}
  return {paint,update,tile,fromLink};
})();
