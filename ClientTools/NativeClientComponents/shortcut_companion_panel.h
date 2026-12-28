#pragma once
// Owned by the existing helper worker. The frame task only receives a View value.
namespace CompanionPanel {
namespace UI=HelperMenu::TeamUI;
using std::wstring;
using std::to_wstring;
enum class Page { Team, Jobs, Branches, Record };
enum class Ask { None, Close, Refresh };
struct Draft {
    unsigned owner=0;
    bool loaded=false,blocked=false,fromJobs=false;
    int enabled=0,position=0,group=0;
    Page page=Page::Team;
    Ask prompt=Ask::None;
    CompanionWire::Data saved{};
    std::array<int,3> members{};
    std::array<int,totalJobs+1> level{};
    wstring message;
};
Draft d{};
bool Active() { return d.owner!=0; }
void Close() { d=Draft{}; }
bool Dirty() {
    return d.loaded && (d.enabled!=d.saved.enabled || d.members!=d.saved.members);
}
bool Editable() { return d.loaded && !d.blocked && d.saved.editable==1; }
int Used() {
    for (int i=0;i<3;++i) if (!d.members[i]) return i;
    return 3;
}
int Position(int id) {
    for (int i=0;i<3;++i) if (id>0 && d.members[i]==id) return i;
    return -1;
}
int Available() {
    if (Used()<d.saved.capacity) return Used();
    return d.position<d.saved.capacity ? d.position : 0;
}
const wchar_t* Role(int id) {
    return profiles[id].role==1 ? L"近战" : profiles[id].role==2 ? L"远程" : L"支援";
}
wstring Slot(int index) { return L"第"+to_wstring(index+1)+L"位"; }
wstring Name(int id) { return wstring(profiles[id].name)+L" · "+profiles[id].profession; }
wstring Limit() {
    return d.saved.capacity==1 ? L"30级解锁第2位" :
           d.saved.capacity==2 ? L"60级解锁第3位" : L"已解锁全部位置";
}
wstring Locked(int index) { return Slot(index)+(index==1 ? L"  30级解锁" : L"  60级解锁"); }
void Accept(const CompanionWire::Data& data,bool replace) {
    if (replace) {
        d.members=data.members;
        d.enabled=data.enabled;
        d.level.fill(0);
        d.blocked=false;
    }
    for (int i=0;i<3;++i) if (data.members[i]) d.level[data.members[i]]=data.levels[i];
    d.level[data.focus]=data.lv;
    d.saved=data;
    d.loaded=true;
    d.message.clear();
}
bool ReadFocus(const ShortcutHostV1& host,int id,bool replace) {
    if (!Active() || d.owner!=host.character || id<1 || id>totalJobs) return false;
    CompanionWire::Data data;
    if (!CompanionWire::Load(host,totalJobs,id,data,d.message)) {
        d.blocked=true;
        return false;
    }
    // Browsing must never attach an old draft to a new revision.
    if (!replace && Dirty() && (data.rev!=d.saved.rev || data.members!=d.saved.members ||
                               data.enabled!=d.saved.enabled)) {
        d.blocked=true;
        d.message=L"阵容已有更新，请先刷新阵容";
        return false;
    }
    Accept(data,replace || !Dirty());
    return true;
}
void Begin(const ShortcutHostV1& host) {
    Close();
    d.owner=host.character;
    ReadFocus(host,1,true);
}
void Submit(const ShortcutHostV1& host) {
    if (!Active() || d.owner!=host.character) return;
    if (!Editable()) { d.message=d.blocked ? L"请先刷新阵容" : L"请回到城镇并保持单人状态";return; }
    if (Used()>d.saved.capacity) { d.message=L"请先让超出解锁数量的队友休息";return; }
    if (!Dirty()) { d.message=L"阵容没有变更";return; }
    CompanionWire::Data result;
    if (!CompanionWire::Save(host,totalJobs,d.saved.focus,d.saved.rev,d.members,d.enabled,result,d.message)) {
        // The request may already have reached the server. Only an explicit refresh can reconcile it.
        d.blocked=true;
        return;
    }
    Accept(result,true);
    d.message=d.enabled ? L"阵容已保存，可在支持的副本同行" :
        (Used() ? L"已关闭同行，阵容与成长保留" : L"队友已休息，成长记录保留");
}
void Record(const ShortcutHostV1& host,int id,bool fromJobs) {
    if (!ReadFocus(host,id,false)) { d.page=Page::Team;return; }
    d.page=Page::Record;
    d.fromJobs=fromJobs;
    d.group=profiles[id].job;
}
void ChooseFor(int index) {
    if (index<0 || index>=d.saved.capacity) { d.message=Limit();return; }
    if (index>Used()) { d.message=L"请先选择"+Slot(Used())+L"队友";return; }
    d.position=index;
    d.group=d.members[index] ? profiles[d.members[index]].job : 0;
    d.page=Page::Jobs;
}
void ChangeMember() {
    if (!Editable()) { d.message=L"当前仅可查看，单人回城后请刷新";return; }
    const int id=d.saved.focus;
    int at=Position(id);
    if (at>=0) {
        for (int i=at;i<2;++i) d.members[i]=d.members[i+1];
        d.members[2]=0;
        if (!Used()) d.enabled=0;
        d.position=Available();
        d.message=wstring(profiles[id].name)+L"将休息，保存后生效";
    } else {
        if (d.position>=d.saved.capacity || d.position>Used()) {
            d.message=L"可用位置已变化，请返回阵容重新选择";
            return;
        }
        d.members[d.position]=id;
        d.message=Slot(d.position)+L"已选"+profiles[id].name+
            (d.enabled ? L"，请保存阵容" : L"，可开启同行后保存");
    }
    d.page=Page::Team;
}
void Refresh(const ShortcutHostV1& host) {
    d.page=Page::Team;
    d.prompt=Ask::None;
    int focus=d.loaded ? d.saved.focus : 1;
    if (ReadFocus(host,focus,true)) {
        d.position=Available();
        d.message=L"已刷新  ·  "+Limit();
    }
}
// Only scene-verified, same-serial, visible buttons are routed here by Settings.
bool Click(const ShortcutHostV1& host,int event) {
    if (!Active() || d.owner!=host.character) return false;
    if (d.prompt!=Ask::None) {
        if (event==UI::BackOut) d.prompt=Ask::None;
        else if (event==UI::Commit) {
            if (d.prompt==Ask::Close) return false;
            Refresh(host);
        }
        return true;
    }
    if (event==UI::RosterActive) {
        if (Dirty()) d.prompt=Ask::Refresh;
        else Refresh(host);
        return true;
    }
    if (event==UI::Roster) { d.page=Page::Team;return true; }
    if (event==UI::BackOut && d.page==Page::Team) {
        if (!Dirty()) return false;
        d.prompt=Ask::Close;
        return true;
    }
    if (!d.loaded || d.blocked) return true;
    d.message.clear();
    if (event==UI::PickTab) { ChooseFor(Available());return true; }
    if (event==UI::GrowthActive || event==UI::RecordTab) {
        int id=d.page==Page::Record || !d.members[0] ? d.saved.focus : d.members[0];
        Record(host,id,d.page==Page::Record && d.fromJobs);
        return true;
    }
    if (event==UI::PickActive) { d.page=Page::Jobs;return true; }
    int cell=event>=UI::Member && event<UI::Details ? (event-UI::Member)%6 : -1;
    switch (d.page) {
    case Page::Team:
        if (event==UI::Commit) Submit(host);
        else if (event==UI::Rest) {
            if (!Editable()) d.message=L"请在城镇单人状态下编辑";
            else if (!Used()) d.message=L"请先选择一名队友";
            else {
                d.enabled=1-d.enabled;
                d.message=d.enabled ? L"将开启同行，请保存阵容" : L"将暂停同行，保留队友和成长，请保存";
            }
        } else if (cell>=0) {
            int pos=cell/2;
            if (cell%2==0 && d.members[pos]) Record(host,d.members[pos],false);
            else ChooseFor(pos);
        }
        break;
    case Page::Jobs:
        if (event==UI::BackOut) d.page=Page::Team;
        else if (event==UI::Rest || event==UI::Commit)
            d.group=((d.group/6+(event==UI::Rest ? familyPages-1 : 1))%familyPages)*6;
        else if (cell>=0 && d.group/6*6+cell<familyCount) {
            d.group=d.group/6*6+cell;
            d.page=Page::Branches;
        }
        break;
    case Page::Branches:
        if (event==UI::BackOut) d.page=Page::Jobs;
        else if (event==UI::Rest || event==UI::Commit)
            d.group=(d.group+(event==UI::Rest ? familyCount-1 : 1))%familyCount;
        else if (cell>=0 && cell<families[d.group].count)
            Record(host,families[d.group].ids[cell],true);
        break;
    case Page::Record:
        if (event==UI::BackOut) d.page=d.fromJobs ? Page::Branches : Page::Team;
        else if (event==UI::Rest) ChangeMember();
        else if (event==UI::Commit) {
            if (d.fromJobs || Used()<2) d.page=Page::Branches;
            else Record(host,d.members[(Position(d.saved.focus)+1)%Used()],false);
        }
        break;
    }
    return true;
}

void Build(HelperMenu::View& view) {
    view.companions=true;
    auto show=[&](int code,const wstring& label=wstring{}) {
        auto& cell=view.widget[code];
        cell.show=true;
        if (!label.empty()) wcsncpy_s(cell.text,label.c_str(),_TRUNCATE);
    };
    auto card=[&](int index,const wstring& title,const wstring& detail,bool selected=false,int badge=0) {
        show((selected ? UI::Selected : UI::Member)+index,title);
        if (!detail.empty()) {
            show(UI::Plate+index);
            show(UI::Details+index,badge ? L"    "+detail : detail);
            view.badges[index]=badge;
        }
    };
    auto footer=[&](const wchar_t* left,const wstring& middle,const wstring& right) {
        show(UI::BackOut,left);
        if (!middle.empty()) show(UI::Rest,middle);
        if (!right.empty()) show(UI::Commit,right);
    };
    show(UI::Title);
    for (int i=UI::LineTop;i<UI::Plate;++i) show(i);
    if (d.prompt!=Ask::None) {
        for (int k=0;k<3;++k) if (int id=d.members[k]) {
            card(k*2,Slot(k)+L"   "+Name(id),families[profiles[id].job].name,true,id);
            card(k*2+1,L"Lv."+to_wstring(d.level[id]),Role(id));
        }
        show(UI::Status,L"尚未保存，是否放弃本次修改？");
        footer(L"继续编辑",L"",d.prompt==Ask::Close ? L"放弃并返回" : L"放弃并刷新");
        return;
    }
    const bool home=d.page==Page::Team;
    const bool browser=d.page==Page::Jobs || d.page==Page::Branches;
    show(home ? UI::RosterActive : UI::Roster,home ? L"刷新阵容" : L"我的阵容");
    if (!d.loaded) {
        show(UI::Status,d.message);
        footer(L"返回菜单",L"",L"");
        return;
    }
    if (!d.blocked) {
        show(browser ? UI::PickActive : UI::PickTab,L"职业选择");
        show(d.page==Page::Record ? UI::GrowthActive : UI::RecordTab,
             d.page==Page::Record ? L"刷新成长" : L"成长记录");
    }
    wstring status=d.message;
    if (home) {
        for (int i=0;i<3;++i) {
            int id=d.members[i];
            if (id) {
                card(i*2,Slot(i)+L"   "+Name(id),wstring(families[profiles[id].job].name)+
                     L"   Lv."+to_wstring(d.level[id]),true,id);
                card(i*2+1,i<d.saved.capacity ? L"更换队友" : L"超出当前等级",L"点左侧查看成长或下阵");
            } else if (i<d.saved.capacity) {
                card(i*2,Slot(i)+L"   空位",L"选择基础职业和分支");
                card(i*2+1,L"选择队友  +",L"可自由组合不同职业");
            } else {
                card(i*2,Slot(i)+L"   未解锁",L"随角色等级开放");
                card(i*2+1,Locked(i),L"可先查看职业与成长");
            }
        }
        if (status.empty()) {
            if (d.blocked) status=L"请先刷新阵容";
            else if (!Editable()) status=L"当前只读  ·  单人回城后请刷新  ·  "+Limit();
            else if (Used()>d.saved.capacity) status=L"点击左侧的超额队友，在成长页下阵";
            else status=wstring(d.enabled ? L"同行开启" : L"同行关闭")+L"   "+to_wstring(Used())+
                L" / "+to_wstring(d.saved.capacity)+L"   ·   "+Limit()+(Dirty() ? L"   ·   未保存" : L"");
        }
        footer(L"返回菜单",Editable() ? (d.enabled ? L"关闭同行" : L"开启同行") : L"",
               Editable() ? (Dirty() ? L"保存阵容 *" : L"保存阵容") : L"");
    } else if (d.page==Page::Jobs) {
        int start=d.group/6*6;
        for (int i=0;i<6 && start+i<familyCount;++i) {
            const auto& job=families[start+i];
            bool selected=false;
            for (int k=0;k<job.count;++k) if (Position(job.ids[k])>=0) selected=true;
            // The first branches of the two gunner families share one sprite.
            // Use the female launcher's own skill on the family page only.
            int badge=(start+i==5 && job.count>1) ? job.ids[1] : job.ids[0];
            card(i,job.name,to_wstring(job.count)+L" 种职业",selected,badge);
        }
        status=Slot(d.position)+L"  ·  选择基础职业     "+to_wstring(start/6+1)+L" / "+to_wstring(familyPages);
        footer(L"返回阵容",L"上一页",L"下一页");
    } else if (d.page==Page::Branches) {
        const auto& job=families[d.group];
        for (int i=0;i<job.count;++i) {
            int id=job.ids[i],at=Position(id);
            card(i,Name(id),wstring(Role(id))+(at>=0 ? L"  ·  "+Slot(at) : L"  ·  查看成长"),at>=0,id);
        }
        status=Slot(d.position)+L"  ·  "+job.name+L"   ·   选择职业后查看成长";
        footer(L"职业列表",L"上一职业系",L"下一职业系");
    } else {
        int id=d.saved.focus,at=Position(id);
        const auto& profile=profiles[id];
        card(0,Name(id),families[profile.job].name,true,id);
        card(1,wstring(families[profile.job].name)+L" · "+Role(id),
             at>=0 ? Slot(at)+L"  已入选" : L"当前未入选");
        card(2,L"等级   Lv."+to_wstring(d.saved.lv),L"等级不超过主人");
        card(3,d.saved.lv==100 ? L"成长   已满级" : L"成长   "+to_wstring(d.saved.xp)+L" / 100",L"有效参战获得成长");
        card(4,L"装备   "+to_wstring(d.saved.tier)+L" 阶",L"按等级与参战时间换装");
        card(5,L"参战   "+to_wstring(d.saved.runs)+L" 次",L"有效时长  "+to_wstring(d.saved.mins)+L" 分钟");
        if (status.empty()) status=wstring(Editable() ? L"有效参战 " : L"仅查看  ·  有效参战 ")+
            to_wstring(d.saved.mins)+L" 分钟   ·   "+(at>=0 ? Slot(at)+L"  已选" : L"未入选");
        wstring action;
        if (Editable()) {
            if (at>=0) action=L"下阵休息";
            else if (d.position<d.saved.capacity && d.position<=Used())
                action=(d.members[d.position] ? L"替换" : L"选入")+Slot(d.position);
        }
        footer(d.fromJobs ? L"返回分支" : L"返回阵容",action,
            d.fromJobs || Used()<2 ? L"查看同系" : L"下一名队友");
    }
    show(UI::Status,status);
}
} // namespace CompanionPanel
