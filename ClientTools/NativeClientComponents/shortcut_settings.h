#pragma once
// Game-window UI only. The background worker owns drafts, disk I/O and requests.
// The game thread receives a value copy of one XUI presentation at a time.
namespace Settings {
using namespace HelperMenu;
constexpr int KeyTab=Keys,SaleTab=Sale,DisjointTab=HelperMenu::Disjoint;
constexpr bool QualityTab(int tab) { return tab==SaleTab || tab==DisjointTab; }
struct GradeInfo { int rarity; const wchar_t* name; };
constexpr GradeInfo grades[] = {
    {0,L"普通"},{1,L"高级"},{2,L"稀有"},{5,L"勇者"},
    {3,L"神器"},{6,L"传说"},{4,L"史诗"},{7,L"神话"}
};
struct Selection {
    int saved=-1,draft=-1;
    bool first=false;
    bool Changed() const { return saved!=draft; }
};
Selection sale,disassembly;
Selection& Options(int tab) { return tab==DisjointTab ? disassembly : sale; }
KeySet draft{};
HelperBuff::Options autoDraft{};
HelperBuff::Choices choices{};
ShortcutHostV1 current{};
unsigned role=0,requested=0;
int page=Keys,editing=-1,confirm=0;
bool heldKeys[256]{};
bool dirtyView=true;
View view{};
std::wstring hint;
bool KeyDirty() { return keys!=draft; }
bool AutoDirty() { return !(autoDraft==HelperBuff::saved); }
bool Dirty() { return AutoDirty() || KeyDirty() || sale.Changed() || disassembly.Changed(); }
bool SaveDisjoint() { return disassembly.Changed() || (page==DisjointTab && disassembly.first); }
bool CanSave() { return Dirty() || SaveDisjoint(); }
constexpr int amber=1, good=0;
void Say(const std::wstring& text={},int warning=0) {
    dirtyView=true;
    if (!text.empty() && current.character==role) GameNotice::Post(current,text.c_str(),warning!=0);
}
bool RequestMask(int tab, bool saving) {
    if (!role || current.character != role) {
        Say(L"进入角色后，稍等片刻再读取装备品质。",amber);
        return false;
    }
    bool disjoint = tab == DisjointTab;
    auto& options = Options(tab);
    char update[80]{}, request[320]{}, reply[1024]{}, result[32]{};
    if (saving) sprintf_s(update, ",\"previous\":%d,\"mask\":%d", options.first ? -1 : options.saved, options.draft);
    sprintf_s(request, "{\"operation\":\"convenience-shortcut\",\"payload\":"
        "{\"action\":\"%s\",\"v\":%d,\"pressed\":%llu,\"cid\":%u%s}}",
        disjoint ? "disjointsettings" : "settings", disjoint ? 3 : 2, NowMs(), role, update);
    bool received = current.request(request, reply, sizeof(reply)) && strstr(reply,"\"success\":true")
        && Field(reply, "\"status\":\"", result, sizeof(result));
    auto value = Number(reply, "\"mask\":");
    bool first = disjoint && !saving && !strcmp(result,"defaults");
    if (!received || (!first && strcmp(result, saving ? "saved" : "settings")) || !strstr(reply,"\"mask\":") ||
        value > 255 || Number(reply,"\"cid\":") != role || (saving && int(value) != options.draft)) {
        if (!strcmp(result,"character")) Say(L"角色已变化，请重新打开内辅。",amber);
        else if (!strcmp(result,"stale")) Say(L"品质设置已变化，重新打开内辅后再编辑。",amber);
        else if (!strcmp(result,"preferences")) Say(L"无法读写角色的品质设置，操作已取消。",amber);
        else if (!strcmp(result,"busy")) Say(L"服务端忙，请稍后重试。",amber);
        else if (!strcmp(result,"invalid") || !strcmp(result,"version")) Say(L"请更新典藏内辅配套服务端。",amber);
        else Say(saving ? L"未确认品质已保存，请重新打开内辅核对。" : L"无法读取装备品质，请检查角色和服务端。",amber);
        return false;
    }
    options.saved = options.draft = int(value);
    options.first = first;
    Say();
    return true;
}

std::wstring AddedQualityNames(const Selection& options) {
    int added = options.draft & ~(options.first ? 0 : options.saved) & ~3;
    std::wstring names;
    for (auto& q : grades) if (added & (1 << q.rarity)) {
        if (!names.empty()) names += L"、";
        names += q.name;
    }
    return names;
}


void SnapshotKeys() {
    for (int k=8;k<256;k++) heldKeys[k]=Down(k);
}
void End() {
    role=0;view.open=false;editing=-1;confirm=0;hint.clear();
    dirtyView=true;previous=nullptr;
}
void Begin() {
    role=current.character;
    // A failed save can mean this character's on-disk choices changed.
    // Reopening starts a new draft, even without a character switch.
    if (role && role==HelperBuff::role) HelperBuff::saved=HelperBuff::Read(role);
    draft=keys; autoDraft=HelperBuff::saved; sale={};disassembly={};choices={};
    editing=-1;confirm=0;hint.clear();SnapshotKeys();
    page=requested==role?DisjointTab:KeyTab;
    requested=0;dirtyView=true;view.open=true;previous=nullptr;
    if (keyFileError) Say(L"键位读取失败，出售、分解和清图已关闭。改键保存会重写键位文件。",amber);
    if (QualityTab(page)) RequestMask(page,false);
}
void Guide(const ShortcutHostV1& host) {
    requested=host.character;
    GameNotice::Post(host,L"请按 Esc 打开典藏内辅，先确认分解品质并保存。",true);
}
void SaveDraft(bool acknowledged=false) {
    if (!CanSave() || role!=current.character || role!=HelperBuff::role || !role) return;
    if (!acknowledged && ((sale.Changed() && !AddedQualityNames(sale).empty()) ||
        (SaveDisjoint() && !AddedQualityNames(disassembly).empty()))) {
        confirm=1;dirtyView=true;return;
    }
    if (AutoDirty() && autoDraft.buff && (!HelperBuff::saved.buff ||
        autoDraft.skill!=HelperBuff::saved.skill || autoDraft.job!=HelperBuff::saved.job ||
        autoDraft.branch!=HelperBuff::saved.branch)) {
        choices=HelperBuff::List(current);
        if (!choices.CanUse(autoDraft)) {
            page=Buff;Say(L"没有可用的增益，请先学习或选定一项已学技能。",amber);return;
        }
    }
    bool wrote=false;
    // A failed read can be temporary. Saving another tab must not replace
    // a custom key file with the fallback bindings.
    if (KeyDirty()) {
        if (!SaveKeys(draft)) { Say(L"键位保存失败，请检查 100Plugins 目录。",amber);return; }
        keys=draft;
        keyFileError=false;
        wrote=true;
    }
    for (int tab : {SaleTab,DisjointTab}) {
        if (!(tab==SaleTab?sale.Changed():SaveDisjoint())) continue;
        if (!RequestMask(tab,true)) {
            page=tab;
            if (wrote) hint=L"部分已保存";
            return;
        }
        wrote=true;
    }
    if (AutoDirty() && !HelperBuff::Store(role,autoDraft)) {
        hint=wrote?L"部分已保存":L"保存失败";
        Say(L"本角色自动设置保存失败，请重新打开内辅核对。",amber);return;
    }
    hint=L"已保存";dirtyView=true;
}
void Change(int index,Binding b) {
    if (!Allowed(b)) { Say(L"不支持此按键组合。",amber);return; }
    int duplicate=Conflict(draft,index,b);
    if (duplicate>=0) { Say(std::wstring(L"按键与「")+labels[duplicate]+L"」冲突。",amber);return; }
    draft[index]=b;editing=-1;
    dirtyView=true;
    if (!b.enabled) Say(L"本行已关闭，勾选并保存后生效。");
}
void ClickItem(int i) {
    int was=editing;
    editing=-1;dirtyView=true;hint.clear();
    if (confirm) {
        int dialog=confirm;confirm=0;
        if (i==Discard && dialog==2) End();
        else if (i==Yes && dialog==1) SaveDraft(true);
        return;
    }
    if (i==Back) {
        if (Dirty()) confirm=2;
        else End();
        return;
    }
    if (i>=Keys && i<=Buff) {
        page=i;
        if (QualityTab(page) && Options(page).saved<0) RequestMask(page,false);
        if (page==Buff) choices=HelperBuff::List(current);
        return;
    }
    if (i==Reset) {
        if (page==Keys) draft=defaults;
        else if (page==PickupPage) { autoDraft.pickup=false;autoDraft.pickMask=HelperBuff::allDrops; }
        else if (page==Buff) { autoDraft.buff=false; autoDraft.skill=autoDraft.job=autoDraft.branch=0; }
        else if (QualityTab(page) && Options(page).saved>=0) Options(page).draft=page==DisjointTab?15:3;
    } else if (i==Save) SaveDraft();
    else if (page==Keys) {
        if (i>=Bind && i<Enable && was!=i-Bind+1) { editing=i-Bind+1;SnapshotKeys(); }
        if (i>=Enable && i<Grade) {
            int n=i-Enable+1;
            Binding b=draft[n];b.enabled=!b.enabled;Change(n,b);
        }
    } else if (QualityTab(page)) {
        auto& o=Options(page);
        if (i==Retry) RequestMask(page,false);
        else if (o.saved>=0) {
            if (i>=Grade && i<All) o.draft ^= 1<<grades[i-Grade].rarity;
            else if (i==All) o.draft=255;
            else if (i==Clear) o.draft=0;
        }
    } else if (page==PickupPage) {
        if (i==AutoPick) autoDraft.pickup=!autoDraft.pickup;
        else if (i>=Grade && i<All) autoDraft.pickMask ^= 1u<<grades[i-Grade].rarity;
        else if (i==GoldBox) autoDraft.pickMask ^= HelperBuff::goldBit;
        else if (i==OtherBox) autoDraft.pickMask ^= HelperBuff::otherBit;
        else if (i==All) autoDraft.pickMask=HelperBuff::allDrops;
        else if (i==Clear) autoDraft.pickMask=0;
    } else if (page==Buff) {
        if (i==Reload) choices=HelperBuff::List(current);
        if (i==AutoBuff) autoDraft.buff=!autoDraft.buff;
        if (i==Follow) autoDraft.skill=autoDraft.job=autoDraft.branch=0;
        if (i==SkillA || i==SkillB) {
            auto skill=choices.AtIndex(i-SkillA);
            if (!skill || !choices.Learned(skill->id)) { Say(L"请先学习该技能，再点击刷新技能。",amber);return; }
            autoDraft.job=skill->job;autoDraft.branch=skill->branch;autoDraft.skill=skill->id;
        }
    }
}
void Keyboard() {
    if (confirm) return;
    const int mods=(Down(VK_CONTROL)?CtrlKey:0)|(Down(VK_MENU)?AltKey:0)|(Down(VK_SHIFT)?ShiftKey:0);
    // Outside key capture only Ctrl+S is handled. Keep the same edge checks.
    const int firstKey=editing<0?'S':8, lastKey=editing<0?'S':255;
    for (int k=firstKey;k<=lastKey;k++) {
        const bool heldNow=Down(k),edge=heldNow && !heldKeys[k];
        heldKeys[k]=heldNow;
        if (!edge || Down(VK_LWIN) || Down(VK_RWIN)) continue;
        if (editing<0) {
            if (k=='S' && mods==CtrlKey) ClickItem(Save);
        } else if (!KeyLabel(k).empty()) {
            hint.clear();Change(editing,{k,mods,draft[editing].enabled});break;
        }
    }
}
void BuildView() {
    dirtyView=false;
    unsigned sequence=view.serial+1;
    view={};view.open=role!=0;view.serial=sequence;
    if (!role) return;
    auto show=[](int id,const std::wstring& text={},bool tick=false) {
        auto& item=view.widget[id];
        item.show=true;item.checked=tick;
        if (!text.empty()) wcsncpy_s(item.text,text.c_str(),_TRUNCATE);
    };
    show(Heading);
    if (confirm) {
        if (confirm==1) {
            show(Danger);
            const auto addedSale=AddedQualityNames(sale);
            const auto addedBreak=AddedQualityNames(disassembly);
            if (sale.Changed() && !addedSale.empty()) show(RiskSale,L"出售新增　"+addedSale);
            if (SaveDisjoint() && !addedBreak.empty()) show(RiskBreak,L"分解新增　"+addedBreak);
            show(Yes);
        } else { show(DiscardNote);show(Discard); }
        show(No);
        return;
    }
    constexpr const wchar_t* names[]={L"快捷键",L"出售品质",L"分解品质",L"自动拾取",L"自动 BUFF"};
    view.tab=page;
    for(int i=Keys;i<=Buff;i++) if (i!=page) show(i,names[i]);
    show(ActiveTab,names[page]);
    for (int j=0;j<2;++j) { show(TopRule+j);show(BottomRule+j); }
    show(Back);show(Reset);
    show(Save,hint.empty()?(CanSave()?L"保存设置 *":L"保存设置"):hint);
    if (page==PickupPage || QualityTab(page)) {
        const int mask=page==PickupPage?static_cast<int>(autoDraft.pickMask):Options(page).draft;
        if (mask<0) { show(Retry);return; }
        for (int i=0;i<8;i++) {
            show(Grade+i,L"",(mask & (1<<grades[i].rarity))!=0);
            show(GradeLabel+i);show(RowPlate+i);
        }
        show(All);show(Clear);
    }
    if (page==Keys) {
        for(int i=0;i<6;i++) show(ColumnTitle+i);
        show(KeyNote);
        for(int i=0;i<8;i++) {
            show(RowPlate+i);show(KeyLabelStart+i);
            auto combo=Combo(draft[i+1]);
            for (auto at=combo.find(L" + ");at!=std::wstring::npos;at=combo.find(L" + ")) combo.replace(at,3,L"+");
            // Keep common bindings spelled out. Compact only combinations
            // that would overflow the native key column on this menu.
            if (combo.size()>12) {
                const auto& key=draft[i+1];
                auto name=KeyLabel(key.key);
                if (key.key==VK_INSERT) name=L"Ins";
                if (key.key==VK_DELETE) name=L"Del";
                if (name.rfind(L"Num ",0)==0) name.erase(3,1);
                combo.clear();
                if (key.mods & CtrlKey) combo+=L"C+";
                if (key.mods & AltKey) combo+=L"A+";
                if (key.mods & ShiftKey) combo+=L"S+";
                combo+=name;
            }
            show(Bind+i,editing==i+1?L"请按新键":combo);
            show(Enable+i,L"",draft[i+1].enabled);
        }
    } else if (QualityTab(page)) {
        show(GearNote);show(page==DisjointTab?BreakNote:SaleNote);
    } else if (page==PickupPage) {
        show(AutoPick,L"",autoDraft.pickup);show(PickNote);show(PickMore);
        show(GoldBox,L"",(autoDraft.pickMask&HelperBuff::goldBit)!=0);
        show(OtherBox,L"",(autoDraft.pickMask&HelperBuff::otherBit)!=0);
    } else if (page==Buff) {
        show(AutoBuff,L"",autoDraft.buff);show(Reload);
        if (!choices.loaded) { show(Offline);return; }
        std::wstring follow=autoDraft.skill?L"跟随增益强化":L"已选 · 跟随增益强化";
        show(BuffRule);
        static_assert(sizeof(HelperBuff::skills)/sizeof(HelperBuff::skills[0])*2==iconCount);
        bool any=false,learnedAny=false;
        for(int i=0;i<2;i++) if (auto s=choices.AtIndex(i)) {
            const bool selected=autoDraft.skill==s->id && autoDraft.job==s->job && autoDraft.branch==s->branch;
            const bool learned=choices.Learned(s->id);
            if (choices.follow==s->id) follow+=std::wstring(L"  /  ")+s->name;
            std::wstring title=learned?(selected?L"已选 · ":L"选择 · "):L"未学习 · ";
            const int number=static_cast<int>(s-HelperBuff::skills);
            view.icon[i]=number*2+(learned?0:1);
            show(SkillPlate+i);show(SkillA+i,title+s->name);
            learnedAny|=learned;
            any=true;
        }
        if (!choices.follow) follow+=L"  /  未指定";
        show(Follow,follow);
        if (any) show(SkillTitle);
        show(!learnedAny?Learn:autoDraft.skill && !choices.CanUse(autoDraft)?Unavailable:BuffNote);
    }
}
bool Pump(const ShortcutHostV1& host) {
    static ULONGLONG next=0;
    current=host;
    const auto now=GetTickCount64();
    if (role && role!=host.character) End();
    if (!host.character) InterlockedExchange(&inMenu,0);
    if (requested && requested!=host.character) requested=0;
    const bool ready=GameReady(host.foreground);
    static bool resumeKeys=false;
    const bool wasConfirm=confirm!=0;
    const LONG state=InterlockedCompareExchange(&phase,Idle,Done);
    if (state==Done) {
        if (!task.seen || task.role!=host.character || task.fault) {
            if (role) End();
            if (task.fault) { host.log("[helper-menu] incompatible native controls");next=now+30000; }
        } else if (ready && task.window==host.foreground && now<=task.until+300) {
            if (task.event==Open && !role && !task.view.open) Begin();
            else if (task.event==OpenTeam && !role && !task.view.open &&
                     task.owner==GetWindowThreadProcessId(host.foreground,nullptr)) {
                // The icon launches an independent window. Leave role, the pending
                // disassembly guide and all five helper pages untouched.
                previous=nullptr;
                CompanionHost::Open(host);
                return true;
            } else if (role && task.view.serial==view.serial && task.event>=0 && task.event<Count &&
                (task.view.widget[task.event].show ||
                 (task.event==task.view.tab && task.view.widget[ActiveTab].show))) ClickItem(task.event);
        }
    }
    // A held key from a modal dialog or another window is not a new press.
    if (ready && role && !confirm) {
        if (wasConfirm || resumeKeys) heldKeys['S']=Down('S');
        else Keyboard();
    }
    resumeKeys=role && !ready;
    if (resumeKeys && editing>=0) { editing=-1;dirtyView=true; }
    if ((state==Done || state==Idle) && ready && host.character && now>=next) {
        // Idle owns the task here and the preceding event has been consumed.
        // Keep a value copy even if Schedule loses focus or enqueue fails.
        if (dirtyView) {
            BuildView();
            task.view=view;
        }
        next=now+(role || Blocked()?0:42);
        Schedule(host);
    }
    if (role || Blocked()) { previous=nullptr;return true; }
    return false;
}
void Shutdown() { End(); }
} // namespace Settings
