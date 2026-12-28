#pragma once
// The existing V1 host validates the exact 38.9.12.0 image. Native XUI owns layout,
// scrolling, focus and input. Only the value of the additional checkbox is initialized.
// Never route clicks, invoke open/close handlers or hold controls alive.
namespace WideOption {
using WideView::At;
using WideView::Option;
constexpr int id=17107, syncId=107;

struct Snapshot {
    uintptr_t window=0, state=0, layout=0, check=0;
    bool closing=false, accepted=false, value=false, flagged=false;
};
enum class Action { Ignore, Initialize, Commit };
struct Edit {
    uintptr_t window=0, state=0, layout=0, check=0;
    // Arm persistence only after the native opening reset has been seen.
    // A stale success bit must neither prevent editing nor count as a new Save.
    bool armed=false;
    Action Advance(const Snapshot& v) {
        if (!v.window || !v.state || !v.layout || !v.check) { *this={}; return Action::Ignore; }
        bool same=window==v.window && state==v.state && layout==v.layout && check==v.check;
        if (v.closing) {
            const bool commit=same && armed && v.accepted;
            *this={};
            return commit ? Action::Commit : Action::Ignore;
        }
        if (same) {
            if (!v.accepted) armed=true;
            return Action::Ignore;
        }
        *this={v.window,v.state,v.layout,v.check,!v.accepted};
        return Action::Initialize;
    }
};

// Borrow a control only for the duration of this game-frame callback.
// Look up the native ID map without creating a control or taking a shared reference.
uintptr_t CachedControl(uintptr_t table,int key) {
    if (!table) return 0;
    const auto head=At<uintptr_t>(table,0x58), buckets=At<uintptr_t>(table,0x70);
    const auto mask=At<uintptr_t>(table,0x88);
    if (!head || !buckets || mask>0xffff || (mask&(mask+1))) return 0;
    uint64_t h=14695981039346656037ull;
    for (unsigned n=0;n<32;n+=8) h=(h^((unsigned(key)>>n)&255u))*1099511628211ull;
    const auto slot=buckets+16*(h&mask);
    const auto first=At<uintptr_t>(slot);
    auto node=At<uintptr_t>(slot,8);
    for (int n=0;n<64 && node && node!=head;++n) {
        if (At<int>(node,0x10)==key) {
            const auto ref=At<uintptr_t>(node,0x20), control=At<uintptr_t>(node,0x18);
            if (!ref || At<LONG>(ref,8)<=0 || !control || At<int>(control,0x110)!=key) return 0;
            return control;
        }
        if (node==first) break;
        node=At<uintptr_t>(node,8);
    }
    return 0;
}

// 38.9.12.0: 03ADD80B walks the layout's control list on a cache miss.
// Only a successful native query (03ADD89D) puts a weak reference into the
// numeric ID cache. The game itself does not request our additional 17107.
// Borrow a live node for this frame. Never insert, erase or retain a reference.
uintptr_t Lookup(uintptr_t table,int key,bool* listed=nullptr) {
    if (listed) *listed=false;
    if (!table) return 0;
    if (auto p=CachedControl(table,key)) return p;
    if (!At<uintptr_t>(table,0x28)) return 0;
    const auto index=At<uintptr_t>(table,0x20), slots=At<uintptr_t>(table,0x40);
    if (!slots || index>0xffff) return 0;
    auto node=At<uintptr_t>(slots,index*sizeof(uintptr_t));
    for (int n=0;node && n<4096;++n) {
        const auto control=At<uintptr_t>(node,0x10),ref=At<uintptr_t>(node,0x18);
        if (control && ref && At<LONG>(ref,8)>0 && At<int>(control,0x110)==key) {
            if (listed) *listed=true;
            return control;
        }
        const auto link=At<uintptr_t>(node);
        if (link==node) break;
        node=link;
    }
    return 0;
}

uintptr_t First(uintptr_t manager,uintptr_t offset) {
    const auto first=At<uintptr_t>(manager,offset),end=At<uintptr_t>(manager,offset+8);
    if (!first || first>=end || (first%8) || (end-first)%8 || end-first>8*16) return 0;
    return At<uintptr_t>(first);
}

// 0435E1B0 considers an entry on the live list open. The close request
// flag at W->data+3C is not a membership test. 0436F0C0 places the actual
// window pointer on this queue. 04352740 drains it before moving the window
// from the live list to the cache. Query only, on the frame thread.
bool QueuedClose(uintptr_t manager,uintptr_t window) {
    const auto first=At<uintptr_t>(manager,0x226B0),end=At<uintptr_t>(manager,0x226B8);
    if (!first || end<=first || first%sizeof(uintptr_t) ||
        (end-first)%sizeof(uintptr_t) || end-first>sizeof(uintptr_t)*256) return false;
    for (auto item=first;item<end;item+=sizeof(uintptr_t))
        if (At<uintptr_t>(item)==window) return true;
    return false;
}

enum class Probe { Closed, Window, Layout, Sync, Box, Value, CachedId, LayoutList };
Snapshot Read(uintptr_t image,const Edit& edit,Probe& probe) {
    probe=Probe::Closed;
    const auto root=At<uintptr_t>(image,GameNotice::uiRootRva);
    if (!root) return {};
    // Window 723 is cached on close. Look it up again there, using the old address
    // only as an identity check. A cached window alone cannot start a transaction.
    auto w=First(root,0x5C50);
    const bool cached=!w;
    if (cached) {
        if (!edit.window) return {};
        w=First(root,0x16EB0);
        if (!w || w!=edit.window) return {};
    }
    if (!w) return {};
    probe=Probe::Window;
    if (At<uintptr_t>(w)!=image+0x06659E38 || At<uintptr_t>(w,0x360)!=image+0x0665A0C8) return {};
    probe=Probe::Layout;
    const auto state=At<uintptr_t>(w,0x430),layout=At<uintptr_t>(w,0x370),flags=At<uintptr_t>(w,8);
    if (!state || !layout || !flags) return {};
    const auto table=At<uintptr_t>(layout,0x40);
    probe=Probe::Sync;
    const auto sync=Lookup(table,syncId);
    if (!sync || At<uintptr_t>(sync)!=image+0x073FA548) return {};
    probe=Probe::Box;
    bool listed=false;
    const auto box=Lookup(table,id,&listed);
    if (!box || sync==box || At<uintptr_t>(box)!=At<uintptr_t>(sync)) return {};
    probe=Probe::Value;
    const auto yes=At<BYTE>(state,1),value=At<BYTE>(box,0x840);
    if (yes>1 || value>1) return {};
    probe=listed?Probe::LayoutList:Probe::CachedId;
    return {w,state,layout,box,cached || QueuedClose(root,w),yes==1,value==1,
        At<BYTE>(flags,0x3C)!=0};
}

// Replacing the file commits the setting. Readback may be unavailable
// or may already contain a different, valid edit by another writer.
enum class Receipt { NotReplaced, Unverified, Invalid, Wide, Original };
bool StoreChecked(const wchar_t* path,bool value,Receipt& result) {
    result=Receipt::NotReplaced;
    if (!path || !*path) return false;
    const auto attr=GetFileAttributesW(path);
    if (attr==INVALID_FILE_ATTRIBUTES ? GetLastError()!=ERROR_FILE_NOT_FOUND :
        (attr&(FILE_ATTRIBUTE_DIRECTORY|FILE_ATTRIBUTE_REPARSE_POINT|FILE_ATTRIBUTE_READONLY))!=0) return false;
    wchar_t temp[MAX_PATH]{};
    if (_snwprintf_s(temp,_countof(temp),_TRUNCATE,L"%s.%lu.%llu.tmp",path,
        GetCurrentProcessId(),GetTickCount64())<0) return false;
    const char* bytes=value?"WideMode=1\n":"WideMode=0\n";
    HANDLE file=CreateFileW(temp,GENERIC_WRITE,0,nullptr,CREATE_NEW,FILE_ATTRIBUTE_NORMAL,nullptr);
    if (file==INVALID_HANDLE_VALUE) return false;
    DWORD count=0;
    bool ok=WriteFile(file,bytes,11,&count,nullptr) && count==11 && FlushFileBuffers(file);
    CloseHandle(file);
    if (!ok || !MoveFileExW(temp,path,MOVEFILE_REPLACE_EXISTING|MOVEFILE_WRITE_THROUGH)) {
        DeleteFileW(temp); // only the temporary file created by this call
        return false;
    }
    result=Receipt::Unverified;
    file=CreateFileW(path,GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,FILE_ATTRIBUTE_NORMAL,nullptr);
    if (file==INVALID_HANDLE_VALUE) return false;
    char actual[16]{};
    count=0;
    ok=ReadFile(file,actual,sizeof(actual),&count,nullptr)!=FALSE;
    CloseHandle(file);
    if (!ok) return false;
    const auto read=WideView::Parse({actual,count});
    if (read==Option::Invalid) {
        result=Receipt::Invalid;
        return false;
    }
    result=read==Option::Wide ? Receipt::Wide : Receipt::Original;
    return (read==Option::Wide)==value;
}

bool Store(const wchar_t* path,bool value) {
    Receipt result;
    return StoreChecked(path,value,result);
}

bool SaveChecked(bool value,Receipt& result) {
    result=Receipt::NotReplaced;
    wchar_t path[MAX_PATH]{};
    const DWORD n=GetModuleFileNameW(module,path,MAX_PATH);
    if (!n || n>=MAX_PATH) return false;
    auto slash=wcsrchr(path,L'\\');
    constexpr wchar_t name[]=L"us100_widescreen.ini";
    if (!slash || slash+1-path+_countof(name)>MAX_PATH) return false;
    *slash=0;
    auto dir=GetFileAttributesW(path);
    if (dir==INVALID_FILE_ATTRIBUTES || (dir&FILE_ATTRIBUTE_REPARSE_POINT)) return false;
    *slash=L'\\';
    memcpy(slash+1,name,sizeof(name));
    return StoreChecked(path,value,result);
}

bool Save(bool value) {
    Receipt result;
    return SaveChecked(value,result);
}

Edit edit; // used only by the frame thread
struct Job {
    HWND window=nullptr;
    DWORD owner=0;
    bool saved=false,active=false,commit=false,choice=false,fault=false;
    bool sampled=false,flagged=false,accepted=false,closing=false;
    Probe probe=Probe::Closed;
};
enum Phase:LONG { Idle,Queued,Running,Done };
volatile LONG phase=Idle;
Job job;
bool saved=false;
ULONGLONG next=0;
void Initialize() {
    // Remain available when the renderer itself is turned off.
    saved=WideClient::ReadOption(module)==Option::Wide;
}
void Visit(uintptr_t image,Edit& session,Job& work) {
    auto v=Read(image,session,work.probe);
    work.sampled=true;
    work.flagged=v.flagged;
    work.accepted=v.accepted;
    work.closing=v.closing;
    switch(session.Advance(v)) {
        case Action::Initialize:
            // The new XUI checkbox uses the same one-byte setter as the client.
            // No option flags, input coordinates or other controls are changed.
            *reinterpret_cast<volatile BYTE*>(v.check+0x840)=work.saved?1:0;
            break;
        case Action::Commit:
            work.choice=v.value;
            work.commit=v.value!=work.saved;
            break;
        default:break;
    }
    work.active=session.window!=0;
    if (work.active) work.choice=At<BYTE>(v.check,0x840)!=0;
}
void __cdecl OnFrame(const void*,void*) {
    if (InterlockedCompareExchange(&phase,Running,Queued)!=Queued) return;
    __try {
        if (GameNotice::runtime && !InterlockedCompareExchange(&GameNotice::stopping,0,0) &&
            GetCurrentThreadId()==job.owner && GetForegroundWindow()==job.window) {
            auto image=reinterpret_cast<uintptr_t>(GameNotice::runtime->moduleBase());
            if (image && image==reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr)))
                Visit(image,edit,job);
        }
    } __except(EXCEPTION_EXECUTE_HANDLER) {
        edit={}; job.commit=false; job.fault=true;
    }
    InterlockedExchange(&phase,Done);
}
// Log transitions only. No handles, control addresses or character data.
void Report(const ShortcutHostV1& host,const Job& result) {
    static auto last=Probe::Closed;
    static bool active=false,choice=false;
    if (result.probe!=last) {
        switch (result.probe) {
            case Probe::Window:host.log("[wide-option] waiting for settings identity");break;
            case Probe::Layout:host.log("[wide-option] waiting for layout");break;
            case Probe::Sync:host.log("[wide-option] waiting for 107");break;
            case Probe::Box:host.log("[wide-option] waiting for 17107");break;
            case Probe::Value:host.log("[wide-option] waiting for checkbox state");break;
            case Probe::LayoutList:host.log("[wide-option] 17107 from layout");break;
            case Probe::CachedId:host.log("[wide-option] 17107 from ID cache");break;
            default:break;
        }
        last=result.probe;
    }
    if (result.active && !active) {
        char entry[104]{};
        sprintf_s(entry,"[wide-option] active flag=%d accepted=%d",int(result.flagged),int(result.accepted));
        host.log(entry);
    }
    if (active && !result.active && result.closing)
        host.log(result.accepted?"[wide-option] native confirm":"[wide-option] native cancel");
    if (result.active && (!active || result.choice!=choice))
        host.log(result.choice?"[wide-option] preview on":"[wide-option] preview off");
    if (active && !result.active && !result.commit) host.log("[wide-option] end preview, retain saved value");
    active=result.active;
    choice=result.choice;
}
void Poll(const ShortcutHostV1& host) {
    if (!GameNotice::runtime) return;
    auto state=InterlockedCompareExchange(&phase,Idle,Done);
    auto now=GetTickCount64();
    if (state==Done) {
        if (job.sampled && !job.fault) Report(host,job);
        if (job.fault) {
            host.log("[wide-option] unexpected layout, option monitor paused");
            next=now+30000;
        } else if (job.commit) {
            // Only native confirmation persists the preview. A failure before
            // replacement retains the prior choice. Never roll back another edit.
            Receipt result;
            if (SaveChecked(job.choice,result)) {
                saved=job.choice;
                host.log(saved?"[wide-option] saved on":"[wide-option] saved off");
                GameNotice::Post(host,saved?L"已保存真宽屏设置，适用于 16:9 和 16:10。":L"已保存原版取景设置。",false);
            } else if (result==Receipt::NotReplaced) {
                host.log("[wide-option] preference not replaced");
                GameNotice::Post(host,L"真宽屏未能写入，保留上次设置。请检查文件是否被占用。",true);
            } else if (result==Receipt::Unverified) {
                saved=job.choice;
                host.log("[wide-option] preference replaced, readback unavailable");
                GameNotice::Post(host,L"真宽屏设置已写入，暂时无法核对。",true);
            } else if (result==Receipt::Invalid) {
                // Match the next launch without rewriting an unexpected file.
                saved=false;
                host.log("[wide-option] invalid preference after replacement, original view");
                GameNotice::Post(host,L"读到的真宽屏设置格式有误，将按原版取景设置处理。",true);
            } else {
                saved=result==Receipt::Wide;
                host.log("[wide-option] preference changed after replacement, using current value");
                GameNotice::Post(host,saved?L"设置已有其他改动，文件当前为真宽屏。":
                    L"设置已有其他改动，文件当前为原版取景。",true);
            }
        }
        // Preview on check, revert on cancel, disappearing window or failed save.
        // Resolution changes remain on the frame thread behind Ready and StillOurs.
        // A skipped frame (e.g. switching focus) carries no evidence of a close.
        if (job.sampled || job.fault)
            WideClient::Request(job.active && !job.fault ? job.choice : saved);
        if (!job.fault && (job.active || job.commit)) next=0;
    } else if (state!=Idle) return;
    if (now<next || !host.foreground || IsIconic(host.foreground)) return;
    DWORD pid=0;
    auto owner=GetWindowThreadProcessId(host.foreground,&pid);
    if (!owner || pid!=GetCurrentProcessId()) return;
    next=now+60;
    job={host.foreground,owner,saved};
    InterlockedExchange(&phase,Queued);
    if (GameNotice::runtime->enqueue(OnFrame,nullptr)!=US100_OK) InterlockedExchange(&phase,Idle);
}
} // namespace WideOption
