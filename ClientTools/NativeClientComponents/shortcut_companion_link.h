#pragma once
// Included by shortcuts.cpp after GameNotice and NowMs. This is the local
// endpoint for the service's companion-link exchange. The pipe never supplies
// addresses, executable data, a command or a player input.
namespace CompanionLink {
enum Step : LONG { Idle, Reading, Offer, Applying, Applied, Failed };
volatile LONG step=Idle;
struct View {
    uintptr_t team, channel, transport, actors[4];
    unsigned ids[4], scene, map, bind, sync;
};
struct Work {
    HWND window, focus;
    DWORD thread;
    ULONGLONG expires;
    unsigned character;
    View observed;
};
Work work{};
ULONGLONG nextRead=0;
unsigned serial=0, party=0, discovery=0;
bool reported=false;

using Object = void* (__fastcall*)();
using GetInt = int (__fastcall*)(void*);
using GetMember = void* (__fastcall*)(void*,int);
using LocalMember = void (__fastcall*)(void*,int,void*);
using DropAddress = void (__fastcall*)(void*,int);
using RoomReady = void (__fastcall*)(void*,int,unsigned,unsigned);
using SlotState = int (__fastcall*)(void*,int);
template<typename T> T Get(uintptr_t object,size_t offset) {
    return *reinterpret_cast<const T*>(object+offset);
}

bool SameActors(const View& a,const View& b) {
    if (a.team!=b.team || a.channel!=b.channel || a.transport!=b.transport ||
        a.scene!=b.scene || a.map!=b.map) return false;
    for (int i=0;i<4;++i)
        if (a.actors[i]!=b.actors[i] || a.ids[i]!=b.ids[i]) return false;
    return true;
}

// Game-thread only. N9 stores the member pointers at +60h. N26 selects
// the host independently. Never act on strangers, a spectator, a raid,
// the user's own slot or any slot carrying an actual N11 peer identity.
bool ReadView(uintptr_t base,View& v) {
    v={};
    v.team=Get<uintptr_t>(base,0x08D91FC8);
    v.channel=Get<uintptr_t>(base,0x08D92018);
    if (!v.team || !v.channel || Get<int>(v.team,0xA0)!=0 ||
        !Get<uintptr_t>(v.team,0x60) || !Get<uintptr_t>(v.team,0x68)) return false;
    // Exact client image already checked by GameNotice::Initialize. Require
    // both CN100 local and network registration entries on this object.
    const auto table=Get<uintptr_t>(v.channel,0);
    if (!table || Get<uintptr_t>(table,0x100)!=base+0x04343000 ||
        Get<uintptr_t>(table,0x108)!=base+0x043430E0) return false;
    void* scene=reinterpret_cast<Object>(base+0x02FE0AF0)();
    if (!scene) return false;
    v.scene=static_cast<unsigned>(reinterpret_cast<GetInt>(base+0x03601800)(scene));
    if ((v.scene!=1 && v.scene!=3) ||
        reinterpret_cast<GetInt>(base+0x03A8EBC0)(reinterpret_cast<void*>(v.team))!=0) return false;
    v.transport=reinterpret_cast<uintptr_t>(reinterpret_cast<Object>(base+0x04B86480)());
    if (!v.transport || Get<int>(v.transport,0x30)!=0) return false;

    if (v.scene==3) {
        // N30 -> 03A92830 writes the local scene/map after the owner loads.
        // The server must independently report this exact C37 room below.
        if (Get<unsigned>(v.team,0x180)!=3) return false;
        v.map=Get<unsigned>(v.team,0x184);
        if (!v.map) return false;
    }
    auto member=reinterpret_cast<GetMember>(base+0x03A8F270);
    for (int i=0;i<8;++i) {
        auto actor=reinterpret_cast<uintptr_t>(member(reinterpret_cast<void*>(v.team),i));
        if (!actor) continue;
        if (i>=4 || (i && !v.actors[i-1])) return false;
        v.actors[i]=actor;
        const unsigned id=Get<uint16_t>(actor,0x40); // 03A7F080
        if (!id || id==0xffff) return false;
        v.ids[i]=id;
        if (!i) {
            if (id!=work.character) return false;
            continue;
        }
        for (int j=0;j<i;++j)
            if (v.actors[j]==actor || v.ids[j]==id) return false;
        if (Get<unsigned>(actor,0x44)!=0) return false; // 00600640, N11 identity
        const int handle=Get<int>(v.transport,4*i);
        if (handle!=-1) {
            // 04B862D0 stores 04B88560's returned slot, never a guessed port.
            const auto port=Get<uintptr_t>(v.transport,0x20);
            if (handle!=i || !port || Get<int>(port,0x874)==i) return false;
        }
        if (handle!=-1 || Get<BYTE>(v.channel,0x20A5D0+i)!=1 ||
            Get<BYTE>(v.channel,0x20A5D8+i)!=1 || Get<BYTE>(v.channel,0x20A5E1+i)!=0 ||
            Get<int>(v.channel,0x20A5EC+4*i)!=0) v.bind|=1u<<i;
        if (v.scene==3 && (Get<unsigned>(v.team,0x180+8*i)!=v.scene ||
            Get<unsigned>(v.team,0x184+8*i)!=v.map)) v.sync|=1u<<i;
    }
    return v.actors[0] && v.actors[1];
}

LONG OnGameThread(bool apply) {
    const auto* api=GameNotice::runtime;
    Us100ClientObjects objects{};
    objects.size=sizeof(objects);
    if (!api || InterlockedCompareExchange(&GameNotice::stopping,0,0) ||
        GetTickCount64()>work.expires || GetCurrentThreadId()!=work.thread ||
        work.focus!=GetForegroundWindow() || GetWindowThreadProcessId(work.window,nullptr)!=work.thread ||
        api->objects(&objects)!=US100_OK ||
        objects.charId!=work.character || !objects.charId) return Idle;
    const auto base=reinterpret_cast<uintptr_t>(api->moduleBase());
    if (!base || base!=reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr))) return Idle;
    View v{};
    if (!ReadView(base,v) || !(v.bind|v.sync)) return Idle;
    if (!apply) { work.observed=v; return Offer; }
    if (!SameActors(v,work.observed) || v.bind!=work.observed.bind ||
        v.sync!=work.observed.sync) return Idle;

    for (int i=1;i<4 && v.actors[i];++i) {
        const unsigned bit=1u<<i;
        if (!((v.bind|v.sync)&bit)) continue;
        View live{};
        if (!ReadView(base,live) || !SameActors(v,live)) return Idle;
        void* channel=reinterpret_cast<void*>(live.channel);
        if (live.bind&bit) {
            // Vtable +100 is the local member path. It registers this
            // character number without opening a peer socket or changing
            // the user, host or party. Release only the same zero-identity
            // slot's provisional transport created earlier by N9 (+108).
            reinterpret_cast<LocalMember>(base+0x04343000)(
                channel,i,reinterpret_cast<void*>(live.actors[i]));
            // Verify registration before retiring the provisional mapping.
            // With no transport handle the public query already returns zero.
            if (reinterpret_cast<SlotState>(base+0x043445D0)(channel,i)!=0 ||
                Get<BYTE>(live.channel,0x20A5D0+i)!=1 ||
                Get<BYTE>(live.channel,0x20A5D8+i)!=1 ||
                Get<int>(live.channel,0x20A5EC+4*i)!=0) return Failed;
            if (!ReadView(base,live) || !SameActors(v,live)) return Idle;
            if (Get<int>(live.transport,4*i)==i)
                reinterpret_cast<DropAddress>(base+0x04B868F0)(reinterpret_cast<void*>(live.transport),i);
            if (reinterpret_cast<SlotState>(base+0x043445D0)(channel,i)!=0) return Failed;
        }
        if (live.sync&bit) {
            // Same recipient as local B4 handling, with the two values
            // independently confirmed by the service. No C37 on behalf of AI.
            if (!ReadView(base,live) || !SameActors(v,live) || (live.bind&bit)) return Idle;
            reinterpret_cast<RoomReady>(base+0x03A92BF0)(
                reinterpret_cast<void*>(live.team),i,live.scene,live.map);
        }
    }
    View check{};
    if (!ReadView(base,check) || !SameActors(v,check)) return Idle;
    return (check.bind|check.sync) ? Failed : Applied;
}

void __cdecl Frame(const void*,void*) {
    const LONG current=InterlockedCompareExchange(&step,0,0);
    if (current!=Reading && current!=Applying) return;
    LONG result=Failed;
    __try { result=OnGameThread(current==Applying); }
    __except (EXCEPTION_EXECUTE_HANDLER) { result=Failed; }
    InterlockedExchange(&step,result);
}

bool Exchange(const ShortcutHostV1& host) {
    const View& v=work.observed;
    if (!++serial) ++serial;
    char query[360]{}, reply[768]{};
    if (sprintf_s(query,"{\"operation\":\"convenience-shortcut\",\"payload\":{"
        "\"action\":\"companion-link\",\"pressed\":%llu,\"request\":%u,\"cid\":%u,"
        "\"first\":%u,\"second\":%u,\"third\":%u,\"scene\":%u,\"map\":%u}}",
        NowMs(),serial,v.ids[0],v.ids[1],v.ids[2],v.ids[3],v.scene,v.map)<0 ||
        !host.request(query,reply,DWORD(sizeof(reply))) || !strstr(reply,"\"success\":true") ||
        !strstr(reply,"\"status\":\"local\"")) return false;
    // Number() treats an absent field as zero. Empty slots and a town map
    // really are zero, so require every numeric field explicitly.
    const auto matches=[&](const char* name,unsigned expected) {
        unsigned long long value=0;
        return PickupTotal(reply,name,value) && value==expected;
    };
    party=Number(reply,"\"party\":");
    discovery=Number(reply,"\"discovery\":");
    return party && party<9999 && discovery<=1 &&
        matches("\"party\":",party) && matches("\"discovery\":",discovery) &&
        matches("\"request\":",serial) && matches("\"cid\":",v.ids[0]) &&
        matches("\"first\":",v.ids[1]) && matches("\"second\":",v.ids[2]) &&
        matches("\"third\":",v.ids[3]) && matches("\"scene\":",v.scene) && matches("\"map\":",v.map);
}

// Single producer (runtime worker) and one queued game-thread callback.
// Never wait on IPC on the game thread. No IPC for ungrouped or settled slots.
void Poll(const ShortcutHostV1& host) {
    const auto* api=GameNotice::runtime;
    if (!api || InterlockedCompareExchange(&GameNotice::stopping,0,0)) return;
    const LONG current=InterlockedCompareExchange(&step,0,0);
    if (current==Reading || current==Applying || current==Failed) {
        if (current==Failed && !reported) {
            reported=true;
            host.log("[companions] local member check failed, link suspended for this process");
        }
        return;
    }
    const auto now=GetTickCount64();
    if (current==Applied) {
        char message[180]{};
        sprintf_s(message,"[companions] local-link party=%u bind=%u sync=%u map=%u discovery=%u",
            party,work.observed.bind,work.observed.sync,work.observed.map,discovery);
        host.log(message);
        InterlockedExchange(&step,Idle);
        return;
    }
    if (current==Idle && now<nextRead) return;
    // The modeless companion editor deliberately clears host.foreground
    // for the input modules. The link needs only the game thread identity.
    // Never hand the editor HWND to a game callback as its owner.
    const HWND focus=GetForegroundWindow();
    HWND game=host.foreground;
    if (!game && focus && CompanionHost::workerUi) {
        CompanionHost::Guard guard;
        const auto& editor=CompanionHost::channel;
        if (!editor.closing && focus==editor.window && host.character==editor.character &&
            CompanionHost::OwnerAlive()) game=editor.game;
    }
    if (!host.character || !game || !focus || (host.foreground && game!=focus)) {
        if (current==Offer) InterlockedExchange(&step,Idle);
        return;
    }
    if (current==Offer) {
        if (host.character!=work.character || game!=work.window || focus!=work.focus || now>work.expires ||
            !Exchange(host) || GetTickCount64()>work.expires) {
            nextRead=now+300;
            InterlockedExchange(&step,Idle);
            return;
        }
        InterlockedExchange(&step,Applying);
    } else {
        nextRead=now+300;
        DWORD pid=0;
        const DWORD tid=GetWindowThreadProcessId(game,&pid);
        if (!tid || pid!=GetCurrentProcessId()) return;
        work={game,focus,tid,now+500,host.character,{}};
        InterlockedExchange(&step,Reading);
    }
    if (api->enqueue(Frame,nullptr)!=US100_OK) InterlockedExchange(&step,Idle);
}
} // namespace CompanionLink
