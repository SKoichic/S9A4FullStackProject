"use strict";
(() => {
  const get = id => document.getElementById(id);
  const make = (tag, cls, value) => {
    const node = document.createElement(tag);
    if (cls) node.className = cls;
    if (value != null) node.textContent = value;
    return node;
  };
  const icon = key => {
    const holder = document.createElement("span");
    holder.innerHTML = glyph(key);
    return holder.firstElementChild;
  };
  const titles = new Map([
    ["store.json", ["角色与背包", "user"]],
    ["auction.json", ["拍卖行与邮件", "box"]],
    ["activities.json", ["活动配置", "calendar"]],
    ["convenience.json", ["角色设置", "task"]],
    ["solo-profile.dat", ["本机身份", "user"]],
    ["shortcut-sale.json", ["快捷出售", "task"]],
    ["shortcut-disjoint.json", ["快捷分解", "task"]]
  ]);
  const list = get("saveList");
  const detail = get("saveInspector");
  const create = get("newSave");
  const tabs = [...get("saveTabs").querySelectorAll("button[data-filter]")];
  const transferButtons = ["exportTransfer", "importTransfer", "undoTransfer"].map(get);
  let rows = [], filter = "全部", selected = null, previousList = null;

  create.disabled = true;
  create.onclick = () => window.launchAction("backup");
  // 只发送固定动作。导出来源、路径、口令和确认均由桌面宿主处理。
  for (const button of transferButtons) button.onclick = () => window.launchAction(button.id);
  function folderButton() {
    const open = make("button", "gold", "打开备份目录");
    open.prepend(icon("external"));
    open.onclick = () => window.launchAction("openBackups");
    return open;
  }

  function showDetails(entry) {
    if (!entry) {
      const empty = make("div", "vacant");
      empty.append(icon("save"), make("h2", "", "备份详情"),
        make("p", "", "选中一份备份后，这里会列出包含的文件。"), folderButton());
      detail.replaceChildren(empty);
      return;
    }
    const banner = make("div", "save-landscape");
    const heading = make("div");
    const name = make("h2", "", entry.name);
    name.title = entry.name;
    heading.append(name, make("p", "", entry.time + "　·　" + entry.size));
    banner.append(heading);

    const info = make("div", "save-info");
    const files = make("div", "party");
    for (const file of entry.files) {
      const [label, key] = titles.get(file) || ["其他数据", "book"];
      const member = make("div", "member");
      const portrait = make("div", "portrait");
      portrait.append(icon(key));
      member.append(portrait, make("b", "", label), make("small", "", file));
      files.append(member);
    }
    const actions = make("div", "save-act");
    // 这里只看 ZIP 目录。是否能由当前用户打开、是否与主档配套，留到导出时校验。
    const hasIdentity = entry.files.includes("solo-profile.dat");
    const note = hasIdentity ? "换机需在原机导出" : "缺少本机身份，无法换机";
    actions.append(make("span", "", entry.kind + "备份 · " + note), folderButton());
    info.append(make("div", "file-title", "包含的文件"), files, actions);
    detail.replaceChildren(banner, info);
  }

  function render(resetPosition) {
    for (const tab of tabs) tab.setAttribute("aria-pressed", String(tab.dataset.filter === filter));
    const visible = rows.filter(x => filter === "全部" || x.kind === filter);
    const active = visible.find(x => x.name === selected) || visible[0];
    selected = active?.name || null;
    get("slotCount").textContent = visible.length + " 份" + (filter === "全部" ? "" : filter) + "备份";
    const scroll = resetPosition ? 0 : list.scrollTop;
    const items = document.createDocumentFragment();
    if (!visible.length) {
      const empty = make("div", "vacant");
      empty.append(icon("clock"),
        make("h2", "", rows.length ? "暂无" + filter + "备份" : "暂未找到可读取的备份"),
        make("p", "", rows.length ? "可以切换到「全部」查看其他备份。" :
          "创建角色并退出游戏后，点「立即备份」保存一份副本。"));
      items.append(empty);
    }
    for (const item of visible) {
      const button = make("button", "backup");
      button.setAttribute("aria-pressed", String(item === active));
      button.title = item.name;
      const summary = make("span");
      summary.append(make("b", "", item.time), make("small", "", item.size + "　·　" + item.files.length + " 个文件"));
      button.append(summary, make("em", "", item.kind), icon("next"));
      button.onclick = () => {
        selected = item.name;
        for (const row of list.children) row.setAttribute("aria-pressed", String(row === button));
        showDetails(item);
      };
      items.append(button);
    }
    list.replaceChildren(items);
    list.scrollTop = scroll;
    showDetails(active);
  }

  for (const tab of tabs) tab.onclick = () => {
    filter = tab.dataset.filter;
    render(true);
  };
  window.refreshBackups = function(entries, allowed) {
    create.disabled = !allowed;
    create.title = allowed ? "备份本机存档" : "请先退出游戏并等待当前操作完成";
    for (const button of transferButtons) {
      button.disabled = !allowed;
      button.title = allowed ? "" : create.title;
    }
    get("saveHint").textContent = allowed ?
      "这里显示最近 100 份可读取的本机 ZIP 备份。选中仅查看详情，导出时另选来源。" :
      "请退出游戏并等待当前操作结束，再备份或换机。";
    const next = Array.isArray(entries) ? entries : [];
    const signature = JSON.stringify(next);
    if (signature === previousList) return;
    previousList = signature;
    const mostRecent = next[0];
    const justCreated = mostRecent && !rows.some(x => x.name === mostRecent.name);
    if (justCreated) {
      selected = mostRecent.name;
      if (filter !== mostRecent.kind) filter = "全部";
    }
    rows = next;
    render(Boolean(justCreated));
  };
})();
