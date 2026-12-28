#pragma once
// Included inside shortcuts.cpp's unnamed namespace after the catalog and wire.
// This model lives exclusively on the runtime worker. Only View and Action
// values are passed through the host's UI queue. No HWND or callback is kept.
namespace CompanionModel {
enum class Op { None, Focus, Put, Remove, Move, Save, Form, Disband, Refresh, Close, Rename };
struct Action {
    Op op=Op::None;
    int id=0, slot=0;
    unsigned owner=0, serial=0;
    wchar_t name[32]{}; // Rename only. Blank explicitly restores the catalog name.
};
struct View {
    unsigned owner=0, serial=0;
    int rev=0, ownerlv=0, capacity=0, total=0, focus=0;
    bool loaded=false, busy=false, blocked=false, editable=false, dirty=false;
    bool enabled=false, formed=false, canSave=false, canForm=false, canDisband=false;
    bool detail=false, warning=false;
    std::array<int,3> members{}, saved{}, party{};
    std::array<int,CompanionPanel::totalJobs+1> level{};
    int lv=0, xp=0, tier=0, runs=0, mins=0, secs=0, nextlv=0, nextsec=0;
    wchar_t message[160]{};
    // Cache only IDs known to the current character. Never index by label:
    // several male/female profiles share the same third awakening name.
    std::array<bool,CompanionPanel::totalJobs+1> known{};
    std::array<std::array<wchar_t,13>,CompanionPanel::totalJobs+1> aliases{};
};

inline const wchar_t* DefaultName(int id) {
    return id>0 && id<=CompanionPanel::totalJobs ? CompanionPanel::profiles[id].name : L"";
}
inline bool KnownName(const View& v,int id) {
    return v.loaded && id>0 && id<=CompanionPanel::totalJobs && v.known[id];
}
inline bool Custom(const View& v,int id) {
    return KnownName(v,id) && v.aliases[id][0]!=0;
}
inline const wchar_t* SavedName(const View& v,int id) {
    return Custom(v,id) ? v.aliases[id].data() : DefaultName(id);
}
inline const wchar_t* Name(const View& v,int id) {
    // Unconfirmed edit text belongs to the UI. A rejected rename must not
    // change the party, search results or lineup confirmation.
    return SavedName(v,id);
}
inline bool CanRename(const View& v,int id) {
    return v.editable && !v.busy && !v.blocked && v.detail && id==v.focus && KnownName(v,id);
}
inline const wchar_t* CheckName(const wchar_t* text) {
    return CompanionWire::Detail::CheckName(text);
}

namespace Detail {
constexpr int total=CompanionPanel::totalJobs;
using Slots=std::array<int,3>;
struct State {
    View view{};
    bool permitted=false;
    Op pending=Op::None;
    wchar_t rename[32]{};
    ULONGLONG queuedAt=0;
};
State state{};
// Keep the serial across close/reopen, even for the same character.
unsigned sequence=0;

inline bool Job(int id) { return id>=1 && id<=total; }
inline int Used(const Slots& slots) {
    int n=0;
    while (n<3 && slots[n]) ++n;
    return n;
}

inline void Publish(const wchar_t* text,bool warning=false) {
    View& v=state.view;
    v.busy=state.pending!=Op::None;
    v.dirty=v.loaded && v.members!=v.saved;
    v.editable=v.loaded && state.permitted && !v.blocked && v.rev<2147483647;
    const bool valid=v.editable && !v.busy && Used(v.members)<=v.capacity;
    // Saving with enabled=0 also disbands. Never hide this side effect
    // behind "Save" when an actual party is present.
    v.canSave=valid && !v.formed && (v.dirty || v.enabled);
    v.canForm=valid && v.members[0]>0 && (!v.formed || v.dirty);
    v.canDisband=v.editable && !v.busy && v.formed;
    v.warning=warning;
    wcsncpy_s(v.message,text,_TRUNCATE);
    if (++sequence==0) ++sequence;
    v.serial=sequence;
}

inline void Queue(Op op,int focus,const wchar_t* text) {
    View& v=state.view;
    if (focus!=v.focus) {
        v.focus=focus;
        v.detail=false;
        v.lv=v.xp=v.tier=v.runs=v.mins=v.secs=v.nextlv=v.nextsec=0;
    }
    state.pending=op;
    state.queuedAt=GetTickCount64();
    Publish(text);
}

inline void Fail(CompanionWire::Failure failure,const wchar_t* error) {
    using F=CompanionWire::Failure;
    View& v=state.view;
    if (failure==F::ChangedOwner || failure==F::Disabled || failure==F::Version) {
        // Hide a previous character's data immediately, even before the
        // runtime's next character poll catches up.
        const unsigned owner=v.owner;
        state=State{};
        v.owner=owner;
        v.total=total;
        v.focus=1;
    }
    if (failure==F::ReadOnly) state.permitted=false;
    if (!v.loaded || failure!=F::Refused) {
        // A lost save response may mean the change was committed. Only an
        // explicit refresh can replace this draft or authorize another write.
        v.blocked=true;
        v.detail=false;
        v.formed=false;
        v.party={};
    }
    Publish(error,true);
}

// Only four names are returned. Validate all of them before replacing any
// cache entry. Long official names are not subject to the custom-name limit.
inline bool ValidNames(const CompanionWire::Data& data) {
    for (int i=0;i<4;++i) {
        const int id=i==0 ? data.focus : data.members[i-1];
        if (!id) continue;
        const auto* name=data.display[i].data();
        const bool custom=wcscmp(name,DefaultName(id))!=0;
        if (!Job(id) || !*name || (!i && custom!=bool(data.custom))) return false;
        if (!custom) continue; // shared official names are legitimate
        if (CheckName(name)) return false;
        for (int other=1;other<=total;++other)
            if (!wcscmp(name,DefaultName(other))) return false;
        for (int previous=0;previous<i;++previous) {
            const int other=previous==0 ? data.focus : data.members[previous-1];
            if (other && other!=id &&
                CompareStringOrdinal(name,-1,data.display[previous].data(),-1,TRUE)==CSTR_EQUAL)
                return false;
        }
    }
    return true;
}

inline void Remember(View& v,const CompanionWire::Data& data) {
    for (int i=0;i<4;++i) {
        const int id=i==0 ? data.focus : data.members[i-1];
        if (!id) continue;
        const auto* name=data.display[i].data();
        v.known[id]=true;
        auto& alias=v.aliases[id];
        alias.fill(0);
        if (wcscmp(name,DefaultName(id))!=0)
            wcscpy_s(alias.data(),alias.size(),name); // bounded by ValidNames
    }
}

inline void Accept(Op op,const CompanionWire::Data& data) {
    View& v=state.view;
    if (!ValidNames(data)) {
        Fail(CompanionWire::Failure::Unconfirmed,L"队友名字与职业资料不符，请刷新并核对版本");
        return;
    }
    const bool changed=v.loaded && (data.rev!=v.rev || data.members!=v.saved ||
                                    bool(data.enabled)!=v.enabled);
    if (op==Op::Focus && changed && v.dirty) {
        Fail(CompanionWire::Failure::Conflict,L"阵容已更新，草稿仍在。请刷新核对后再编辑");
        return;
    }
    // A rename and a disband both target saved slots; leave any lineup draft intact.
    const bool keep=v.dirty && (op==Op::Focus || op==Op::Disband || op==Op::Rename);
    if (op==Op::Refresh || (op==Op::Focus && changed)) {
        v.known={};
        v.aliases={};
    }
    Remember(v,data);
    if (!keep) v.members=data.members;
    if (op==Op::Refresh || data.ownerlv!=v.ownerlv || (changed && op==Op::Focus))
        v.level.fill(0);
    v.saved=data.members;
    v.enabled=data.enabled==1;
    v.formed=data.formed==1;
    v.party=v.formed ? v.saved : Slots{};
    v.rev=data.rev;
    v.ownerlv=data.ownerlv;
    v.capacity=data.capacity;
    v.total=data.total;
    v.focus=data.focus;
    v.lv=data.lv;
    v.xp=data.xp;
    v.tier=data.tier;
    v.runs=data.runs;
    v.mins=data.mins;
    v.secs=data.secs;
    v.nextlv=data.nextlv;
    v.nextsec=data.nextsec;
    for (int i=0;i<3;++i) if (data.members[i]) v.level[data.members[i]]=data.levels[i];
    v.level[v.focus]=v.lv;
    v.loaded=v.detail=true;
    v.blocked=false;
    state.permitted=data.editable==1;
    if (v.rev==2147483647) Publish(L"阵容版本已达上限，暂时只能查看",true);
    else if (!state.permitted) Publish(L"当前仅可查看，请回城并退出其他队伍后刷新",true);
    else if (op==Op::Rename) Publish(data.custom ?
        (keep ? L"新名字已保存，阵容草稿仍未提交" : L"队友名字已保存") :
        (keep ? L"已恢复三觉名，阵容草稿仍未提交" : L"已恢复三觉默认名"));
    else if (op==Op::Form) Publish(L"已组队，关闭窗口或回城后仍会同行");
    else if (op==Op::Disband) Publish(keep ? L"已解散，原阵容和成长保留。草稿尚未保存" :
                                               L"已解散，保留原阵容和成长");
    else if (op==Op::Save) Publish(v.saved[0] ? L"已保存阵容，点击组队后同行" :
                                               L"已保存空阵容，保留各职业成长");
    else if (Used(v.members)>v.capacity) Publish(L"人数超过当前上限，请移除超出的位置",true);
    else if (keep) Publish(L"已保留草稿，组队或保存后生效");
    else if (v.formed) Publish(L"队伍已组好，关闭窗口不会解散");
    else if (v.saved[0]) Publish(L"阵容已保存，请在城镇点击组队");
    else Publish(L"选择职业加入阵容，1、30、60 级各开放一个位置");
}

inline void Edit(const Action& action) {
    View& v=state.view;
    if (!v.editable) { Publish(L"当前无法编辑，请回到城镇后刷新",true); return; }
    const int pos=action.slot, id=action.id, used=Used(v.members);
    if (pos<0 || pos>=3) { Publish(L"请选择要调整的位置",true); return; }
    if (action.op==Op::Put) {
        if (!Job(id)) { Publish(L"请选择有效职业",true); return; }
        if (pos>=v.capacity) {
            Publish(pos==2 ? L"角色达到 60 级后解锁第三位" : L"角色达到 30 级后解锁第二位",true);
            return;
        }
        if (pos>used) { Publish(L"请先填满前面的空位",true); return; }
        int other=0;
        while (other<used && v.members[other]!=id) ++other;
        if (other<used) {
            if (pos==other || pos==used) { Publish(L"该职业已在阵容中，可直接调整顺序",true); return; }
            std::swap(v.members[pos],v.members[other]);
        } else v.members[pos]=id;
        if (v.focus!=id || !v.detail) {
            Queue(Op::Focus,id,L"已修改草稿，正在读取所选队友的成长");
            return;
        }
    } else if (action.op==Op::Remove) {
        if (pos>=used || id!=v.members[pos]) { Publish(L"位置已变化，请重新选择",true); return; }
        for (int i=pos;i+1<3;++i) v.members[i]=v.members[i+1];
        v.members[2]=0;
    } else {
        if (pos>=used || id<0 || id>=used || id==pos) {
            Publish(L"请选择两个已有队友的位置",true);
            return;
        }
        std::swap(v.members[pos],v.members[id]);
    }
    Publish(v.members==v.saved ? L"已恢复保存的阵容" :
            v.formed ? L"草稿已修改，更新队伍后生效" : L"草稿已修改，尚未保存");
}
} // namespace Detail

inline const View& Current() { return Detail::state.view; }
inline bool Active() { return Current().owner!=0; }
inline void Close() { Detail::state=Detail::State{}; }

inline void Begin(unsigned owner) {
    Close();
    if (!owner || owner>2147483647u) return;
    Detail::state.view.owner=owner;
    Detail::state.view.total=Detail::total;
    Detail::Queue(Op::Refresh,1,L"正在读取当前角色的阵容与在队状态");
}

inline void Apply(const Action& a) {
    const auto& v=Current();
    if (!Active() || a.owner!=v.owner || a.serial!=v.serial || a.op==Op::None) return;
    if (a.op==Op::Close) { Close(); return; }
    if (v.busy) return;
    if (a.op==Op::Refresh) {
        Detail::Queue(a.op,v.focus,L"正在核对阵容和在队状态");
        return;
    }
    if (!v.loaded || v.blocked) { Detail::Publish(L"请先刷新核对阵容和在队状态",true); return; }
    switch (a.op) {
    case Op::Focus:
        if (!Detail::Job(a.id)) { Detail::Publish(L"请选择有效职业",true); return; }
        Detail::Queue(a.op,a.id,L"正在读取队友成长");
        break;
    case Op::Put:
    case Op::Remove:
    case Op::Move:
        Detail::Edit(a);
        break;
    case Op::Rename:
        if (!CanRename(v,a.id)) { Detail::Publish(L"请在城镇重新选择需要改名的队员",true); return; }
        if (auto error=CheckName(a.name)) { Detail::Publish(error,true); return; }
        if (!*a.name && !Custom(v,a.id)) { Detail::Publish(L"已使用三觉默认名"); return; }
        if (*a.name && !wcscmp(a.name,SavedName(v,a.id))) {
            Detail::Publish(L"名字没有变化"); return;
        }
        wcscpy_s(Detail::state.rename,a.name);
        Detail::Queue(a.op,a.id,*a.name ? L"正在保存队友名字" : L"正在恢复三觉默认名");
        break;
    case Op::Save:
        if (!v.canSave) {
            Detail::Publish(v.formed ? L"当前已在队，请更新队伍，或先解散再单独保存" :
                                       L"请检查可用位置与阵容变更",true);
            return;
        }
        Detail::Queue(a.op,v.focus,L"正在保存阵容");
        break;
    case Op::Form:
        if (!v.canForm) {
            Detail::Publish(v.formed ? L"请先调整要更新的阵容" :
                                       L"请回城并选择已解锁位置内的队友",true);
            return;
        }
        Detail::Queue(a.op,v.focus,v.formed ? L"正在更新队伍" : L"正在城镇组队");
        break;
    case Op::Disband:
        if (!v.canDisband) { Detail::Publish(L"请先确认当前在队状态",true); return; }
        Detail::Queue(a.op,v.focus,L"正在解散队伍，保留阵容和成长");
        break;
    default: break;
    }
}

// The host owns the synchronous callback. The UI thread remains independent:
// publish the busy view before Poll, never hold the transport lock here.
inline void Poll(const ShortcutHostV1& host) {
    if (!Active()) return;
    if (host.size!=sizeof(host) || host.character!=Current().owner) { Close(); return; }
    const Op op=Detail::state.pending;
    if (op==Op::None) return;
    Detail::state.pending=Op::None;
    if (GetTickCount64()-Detail::state.queuedAt>1400) {
        Detail::Fail(CompanionWire::Failure::Refused,L"操作等待过久，未发送。请刷新后再试");
        return;
    }
    const auto& v=Current();
    CompanionWire::Data result;
    CompanionWire::Failure failure{};
    std::wstring error;
    const bool read=op==Op::Refresh || op==Op::Focus;
    const bool rename=op==Op::Rename;
    // The saved preference can be on after a relog while no party exists.
    // Rename sends actual membership and requires the old preference in reply.
    const bool ok=read ?
        CompanionWire::Load(host,Detail::total,v.focus,result,error,failure) :
        CompanionWire::Save(host,Detail::total,v.focus,v.rev,
            (op==Op::Disband || rename) ? v.saved : v.members,
            rename ? int(v.formed) : int(op==Op::Form),result,error,failure,
            rename ? Detail::state.rename : nullptr,int(v.enabled));
    Detail::state.rename[0]=0;
    if (ok) Detail::Accept(op,result);
    else if (op==Op::Focus && v.dirty && failure==CompanionWire::Failure::Unconfirmed) {
        // This request was read-only. Keep the draft and let the user select
        // a profile again; Accept checks the revision before restoring edits.
        Detail::state.permitted=false;
        Detail::state.view.detail=false;
        Detail::Publish(L"读取失败，保留草稿和上次队伍。请重新选择队员核对",true);
    } else Detail::Fail(failure,error.c_str());
}
} // namespace CompanionModel
