"use strict";
(() => {
  const bridge = window.chrome?.webview;
  const panel = document.createElement("dialog");
  panel.id = "shortcutSettings";
  panel.setAttribute("aria-labelledby", "shortcutHeading");
  panel.innerHTML = [
    '<header><h2 id="shortcutHeading">框架设置</h2><span>典藏内辅</span>',
    '<button type="button" class="shortcut-close" aria-label="关闭框架设置">',
    '<svg aria-hidden="true" viewBox="0 0 24 24"><path d="M5 5l14 14M19 5 5 19"/></svg></button></header>',
    '<div class="shortcut-body">',
    '<div class="shortcut-list"></div>',
    '<div class="shortcut-notes" hidden>',
    '<p>所有角色共用开关。进入游戏后按 <kbd>Esc</kbd>，在系统菜单里打开「典藏内辅」设置按键和出售品质。</p>',
    '<p class="shortcut-risk">一键出售会直接卖出所选品质的装备，按键时不会再次询问。</p>',
    '</div></div>',
    '<footer><span class="shortcut-feedback" role="status" aria-live="polite"></span>',
    '<button type="button" class="shortcut-secondary">取消</button>',
    '<button type="button" class="gold shortcut-save">保存开关</button></footer>'
  ].join("");
  document.body.append(panel);
  const find = selector => panel.querySelector(selector);
  const list = find(".shortcut-list"), feedback = find(".shortcut-feedback");
  const save = find(".shortcut-save"), secondary = find(".shortcut-secondary");
  const close = find(".shortcut-close"), notes = find(".shortcut-notes");
  let rows = [], switches = [], revision = "", state, pending = "", timer;
  let frozen = false, discard = false, error = "", saved = false;
  const value = () => switches.map(b => b.getAttribute("aria-checked") === "true" ? "1" : "0").join("");
  const dirty = () => value() !== rows.slice(1).map(r => r.enabled ? "1" : "0").join("");

  function conflict() {
    const active = new Map();
    const bits = value();
    for (let i=0; i<rows.length; i++) {
      if (i && bits[i-1] === "0") continue;
      const {name,combo} = rows[i];
      if (active.has(combo)) return active.get(combo) + "和" + name + "的按键冲突，请在游戏里先改键。";
      active.set(combo,name);
    }
    return "";
  }
  function update() {
    const unavailable = state && !state.canNpk;
    const lock = !!pending || frozen || !!unavailable || discard;
    const clash = conflict();
    for (const b of switches) b.disabled = !!lock;
    close.disabled = pending === "save";
    save.disabled = !!pending || (!discard && (!!lock || !dirty() || !!clash));
    save.hidden = !rows.length || (frozen && !discard);
    save.textContent = discard ? "放弃修改" : pending === "save" ? "正在保存" : "保存开关";
    secondary.disabled = pending === "save";
    secondary.textContent = discard ? "继续编辑" : frozen ? "重新读取" : dirty() ? "取消" : "关闭";
    feedback.classList.toggle("warning", !!error || !!clash || discard);
    feedback.textContent = discard ? "开关还没保存，确定放弃修改吗？" :
      pending ? (pending === "save" ? "正在保存开关…" : "正在读取典藏内辅设置…") :
      error || (unavailable ? (state.busy ? "操作进行中，请稍候。" : "当前仅可查看，退出游戏后可修改。") :
      frozen ? "退出游戏后请重新读取设置。" : clash || (saved ? "已保存，下次进入游戏生效。" :
      dirty() ? "更改将在下次进入游戏时生效。" : "开关将在下次进入游戏时生效。"));
  }
  function draw() {
    list.replaceChildren();
    switches = [];
    notes.hidden = !rows.length;
    find(".shortcut-risk").textContent=rows.some(r=>r.id==="disjoint") ? "一键出售和分解会处理选中品质的装备。分解无法撤销，请先在游戏内确认品质设置。" : "一键出售会直接卖出所选品质的装备，按键时不会再次询问。";
    for (const row of rows) {
      const line = document.createElement("div");
      line.className = "shortcut-row";
      const title = document.createElement("span");
      title.textContent = row.name;
      const key = document.createElement("kbd");
      key.textContent = row.combo;
      line.append(title,key);
      if (row.id === "settings") {
        const fixed = document.createElement("span");
        fixed.className = "shortcut-fixed";
        fixed.textContent = "常开";
        line.append(fixed);
      } else {
        const b = document.createElement("button");
        b.type = "button";
        b.setAttribute("role","switch");
        b.setAttribute("aria-label",row.name);
        b.setAttribute("aria-checked",String(row.enabled));
        b.onclick = () => {
          b.setAttribute("aria-checked",String(b.getAttribute("aria-checked") !== "true"));
          saved = false;
          update();
        };
        switches.push(b);
        line.append(b);
      }
      list.append(line);
    }
  }
  function request(mode) {
    if (pending) return;
    pending = mode;
    error = "";
    saved = discard = false;
    if (mode === "load") {
      rows = [];
      draw();
    }
    update();
    timer = setTimeout(() => {
      pending = "";
      frozen = true;
      error = "未收到设置结果，请重新读取。";
      update();
    }, 8000);
    window.launchAction(mode === "load" ? "shortcuts:load" : "shortcuts:save:" + revision + ":" + value());
  }
  bridge?.addEventListener("message", ({data}) => {
    if (data?.type === "state") {
      state = data;
      if (panel.open) {
        if (!data.canNpk && !data.busy) frozen = true;
        update();
      }
      return;
    }
    if (!panel.open || data?.type !== "shortcuts" || !pending) return;
    clearTimeout(timer);
    pending = "";
    error = data.error || "";
    frozen = !!error || !data.editable;
    if (!error) {
      revision = data.revision;
      rows = data.rows;
      saved = data.saved;
      draw();
    }
    update();
  });
  function dismiss() {
    if (pending === "save") return;
    if (!dirty()) panel.close();
    else {
      discard = !discard;
      update();
      secondary.focus();
    }
  }
  panel.addEventListener("cancel", e => { e.preventDefault(); dismiss(); });
  panel.addEventListener("close", () => { clearTimeout(timer); pending = ""; });
  close.onclick = dismiss;
  secondary.onclick = () => {
    if (discard) { discard = false; update(); }
    else if (frozen) request("load");
    else dismiss();
  };
  save.onclick = () => discard ? panel.close() : request("save");
  window.showShortcutSettings = () => {
    if (panel.open) return;
    frozen = false;
    request("load");
    panel.showModal();
  };
})();
