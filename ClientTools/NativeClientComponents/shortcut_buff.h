#pragma once
// Client-side, opt in separately for each local character. Do not extend the
// legacy v4 key format or write an enabled default just by viewing the page.
namespace HelperBuff {
using WideView::At;
unsigned role=0;
constexpr unsigned goldBit=1u<<8,otherBit=1u<<9,allDrops=255u|goldBit|otherBit;
struct Options {
    bool buff=false, pickup=false;
    unsigned skill=0, job=0, branch=0;
    unsigned pickMask=allDrops;
    bool operator==(const Options& other) const {
        return pickMask==other.pickMask && buff==other.buff && pickup==other.pickup && skill==other.skill &&
            job==other.job && branch==other.branch;
    }
};
Options saved{};
struct Support { unsigned job,branch,id; const wchar_t* name; };
constexpr Support skills[] = {
    {0,1,38,L"破极兵刃"},
    {0,2,18,L"残影之凯贾"},
    {0,3,40,L"暴走"},
    {0,4,52,L"杀意波动"},
    {0,5,290,L"双魂共鸣"},
    {1,1,30,L"光之兵刃"},
    {1,2,37,L"强拳"},
    {1,3,38,L"涂毒"},
    {1,4,50,L"暴力抓取"},
    {2,1,60,L"死亡左轮"},
    {2,2,62,L"潜能爆发"},
    {2,3,46,L"机械改良"},
    {2,4,261,L"超负荷装填"},
    {2,5,365,L"心脏驱动"},
    {3,1,29,L"元素点燃"},
    {3,2,81,L"召唤兽狂化"},
    {3,3,306,L"战斗本能"},
    {3,4,41,L"远古魔法书"},
    {3,5,335,L"禁忌诅咒"},
    {4,1,45,L"荣誉祝福"},
    {4,1,258,L"圣灵之槌"},
    {4,2,35,L"幻影化身"},
    {4,3,47,L"脉轮 : 烈焰"},
    {4,3,48,L"脉轮 : 圣光"},
    {4,4,131,L"堕落之魂"},
    {5,1,60,L"死亡左轮"},
    {5,2,62,L"潜能爆发"},
    {5,3,46,L"机械改良"},
    {5,4,261,L"超负荷装填"},
    {6,1,235,L"劫掠"},
    {6,2,50,L"暗黑仪式"},
    {6,3,85,L"火遁·红莲"},
    {6,4,101,L"暗杀信条"},
    {7,1,36,L"念气流转"},
    {7,2,37,L"强拳"},
    {7,3,43,L"后街战术"},
    {7,4,50,L"暴力抓取"},
    {8,1,28,L"魔力燃烧"},
    {8,2,31,L"寒冰之境"},
    {8,3,119,L"鲜血燃烧"},
    {8,4,75,L"流风诀"},
    {8,5,98,L"时空壁障"},
    {9,0,262,L"黑暗释放"},
    {10,0,267,L"时空增幅"},
    {11,1,14,L"人剑合一"},
    {11,2,76,L"暗影蓄能"},
    {11,3,32,L"唤魔 : 狂暴"},
    {11,4,84,L"五气朝元"},
    {11,5,281,L"追踪术"},
    {12,1,41,L"战吼"},
    {12,2,80,L"思维风暴"},
    {12,3,114,L"信仰之念"},
    {12,4,137,L"肉食主义"},
    {13,1,56,L"不灭战戟"},
    {13,2,11,L"无双枪术"},
    {13,3,72,L"能量萃取"},
    {13,4,94,L"黑暗化身"},
    {14,1,14,L"勇气祝福"},
    {14,2,44,L"狂热信仰"},
    {14,3,57,L"神谕之祈愿"},
    {14,4,82,L"七宗罪"},
    {15,1,62,L"战术指示"},
    {15,2,46,L"特工使命"},
    {15,3,24,L"充能特饮"},
    {15,4,88,L"源能应用"},
    {5,5,422,L"军械强化"},
    {14,5,299,L"神体合一"},
};
struct Choices {
    unsigned job=0,branch=0,first=0,second=0,follow=0;
    bool loaded=false;
    bool Learned(unsigned id) const { return loaded && id && (id==first || id==second); }
    const Support* AtIndex(unsigned index) const {
        if (loaded) for (const auto& item:skills) if (item.job==job && item.branch==branch) {
            if (!index) return &item;
            --index;
        }
        return nullptr;
    }
    bool CanUse(const Options& v) const {
        if (!v.skill) return Learned(follow);
        return v.job==job && v.branch==branch && Learned(v.skill);
    }
};
Choices List(const ShortcutHostV1& host) {
    char request[256]{},reply[768]{};
    sprintf_s(request,"{\"operation\":\"convenience-shortcut\",\"payload\":{\"action\":\"bufflist\","
        "\"v\":7,\"pressed\":%llu,\"cid\":%u}}",NowMs(),host.character);
    if (!host.character || !host.request(request,reply,sizeof(reply)) || !strstr(reply,"\"success\":true") ||
        !strstr(reply,"\"status\":\"bufflist\"") || Number(reply,"\"cid\":")!=host.character ||
        Number(reply,"\"v\":")!=7 || !strstr(reply,"\"job\":") || !strstr(reply,"\"branch\":")) return {};
    return { Number(reply,"\"job\":"),Number(reply,"\"branch\":"),Number(reply,"\"first\":"),
        Number(reply,"\"second\":"),Number(reply,"\"follow\":"),true };
}
std::wstring File() {
    auto path=KeyFile();
    const auto slash=path.find_last_of(L"\\/");
    return slash==std::wstring::npos ? std::wstring{} : path.substr(0,slash+1)+L"us100_buff.ini";
}
Options Read(unsigned cid) {
    if (!cid) return {};
    const auto file=File();
    if (file.empty()) return {};
    const auto key=std::to_wstring(cid);
    wchar_t raw[96]{};
    // Keep the old value intact until a player explicitly saves this role.
    if (GetPrivateProfileStringW(L"CharacterV8",key.c_str(),L"",raw,96,file.c_str())) {
        unsigned b,p,id,j,g,mask; wchar_t extra[2]{};
        if (swscanf_s(raw,L"%u,%u,%u,%u,%u,%u%1lc",&b,&p,&id,&j,&g,&mask,extra,2u)==6 &&
            b<=1 && p<=1 && id<=65535 && j<256 && g<16 && mask<=allDrops)
            return {b!=0,p!=0,id,j,g,mask};
        return {false,false,0,0,0,0};
    }
    if (GetPrivateProfileStringW(L"CharacterV7",key.c_str(),L"",raw,96,file.c_str())) {
        unsigned b,p,id,j,g; wchar_t extra[2]{};
        if (swscanf_s(raw,L"%u,%u,%u,%u,%u%1lc",&b,&p,&id,&j,&g,extra,2u)==5 &&
            b<=1 && p<=1 && id<=65535 && j<256 && g<16) return {b!=0,p!=0,id,j,g};
        return {};
    }
    const bool legacy=GetPrivateProfileStringW(L"AutoBuff",key.c_str(),L"",raw,96,file.c_str())==1 && raw[0]==L'1';
    return {legacy,false};
}
void Select(unsigned cid) {
    if (role!=cid) { role=cid; saved=Read(cid); }
}
bool Store(unsigned cid,const Options& value) {
    const auto file=File();
    const auto key=std::to_wstring(cid);
    wchar_t raw[96]{};
    swprintf_s(raw,L"%u,%u,%u,%u,%u,%u",unsigned(value.buff),unsigned(value.pickup),
        value.skill,value.job,value.branch,value.pickMask);
    if (!cid || cid!=role || file.empty() || !(Read(cid)==saved) ||
        value.pickMask>allDrops || !WritePrivateProfileStringW(L"CharacterV8",key.c_str(),raw,file.c_str()) || !(Read(cid)==value)) return false;
    saved=value;
    return true;
}
enum Phase:LONG { Idle,Queued,Running,Prepared,Deferred,Consumed,Expired,Skipped,Fault };
volatile LONG phase=Idle;
struct Request {
    unsigned cid;
    int skill;
    HWND window;
    DWORD thread;
    ULONGLONG deadline;
    uintptr_t identity; // comparison only, never dereferenced on a later frame
    uintptr_t checkedManager;
    bool approved;
};
Request job{};
using Self=uintptr_t(__fastcall*)();
using GetSkills=uintptr_t(__fastcall*)(uintptr_t);
using GetSlot=int(__fastcall*)(uintptr_t,int);
using RequestSkill=void(__fastcall*)(uintptr_t,int);
void __cdecl Frame(const void*,void*);
bool Again() {
    InterlockedExchange(&phase,Queued);
    if (GameNotice::runtime->enqueue(Frame,nullptr)==US100_OK) return true;
    InterlockedExchange(&phase,Running);
    return false;
}
// No process-wide input. Ask the normal local skill controller once. The
// profession's handler still owns targeting, command checks, cost and cooldown.
LONG Visit() {
    const auto api=GameNotice::runtime;
    if (!api || GetCurrentThreadId()!=job.thread) return Skipped;
    const auto base=reinterpret_cast<uintptr_t>(api->moduleBase());
    if (!base || base!=reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr))) return Skipped;
    Us100ClientObjects player{};
    player.size=sizeof(player);
    if (api->objects(&player)!=US100_OK || player.charId!=job.cid) return Skipped;
    const bool ready=GetTickCount64()<=job.deadline && !InterlockedCompareExchange(&GameNotice::stopping,0,0) &&
        GetForegroundWindow()==job.window && !IsIconic(job.window) && !HelperMenu::Menu(base);
    if (!job.identity && !ready) return job.approved ? Skipped : Deferred;
    const auto actor=reinterpret_cast<Self>(base+0x03a779a0)();
    if (!actor) return Skipped;
    const auto manager=reinterpret_cast<GetSkills>(At<uintptr_t>(At<uintptr_t>(actor),0x1ea0))(actor);
    if (!manager || At<uintptr_t>(manager,0x110)!=actor ||
        (job.checkedManager && job.checkedManager!=manager)) return Skipped;
    const int pending=At<int>(manager,0x124);
    auto submit=reinterpret_cast<RequestSkill>(base+0x03a76580);
    if (job.identity) {
        if (job.identity!=manager) return Skipped;
        if (pending!=job.skill) return pending==-1 ? Consumed : Skipped;
        if (ready && Again()) return Queued;
        // Only withdraw our own still-unconsumed request. Never clear another skill.
        submit(manager,-1);
        return Expired;
    }
    if (pending!=-1 || !At<uintptr_t>(manager,0x118) ||
        reinterpret_cast<GetSlot>(base+0x03a733e0)(manager,job.skill)<0) return job.approved ? Skipped : Deferred;
    if (!job.approved) {
        job.checkedManager=manager;
        return Prepared; // no skill request yet; only the worker contacts the server
    }
    job.identity=manager;
    // No cast if we cannot schedule its expiry check.
    if (!Again()) return Skipped;
    submit(manager,job.skill);
    return Queued;
}
void __cdecl Frame(const void*,void*) {
    if (InterlockedCompareExchange(&phase,Running,Queued)!=Queued) return;
    LONG result=Fault;
    __try { result=Visit(); }
    __except(EXCEPTION_EXECUTE_HANDLER) { result=Fault; }
    if (result!=Queued) InterlockedExchange(&phase,result);
}
int Skill(const char* reply,unsigned cid,unsigned version=5,bool preview=false) {
    if (!cid || !strstr(reply,"\"success\":true") ||
        !strstr(reply,preview ? "\"status\":\"ready\"" : "\"status\":\"cast\"") ||
        Number(reply,"\"cid\":")!=cid || Number(reply,"\"v\":")!=version) return 0;
    const auto skill=Number(reply,"\"skill\":");
    return skill && skill<=65535 ? int(skill) : 0;
}
void Poll(const ShortcutHostV1& host) {
    static ULONGLONG next=0;
    static char ticket[33]{};
    const auto state=InterlockedCompareExchange(&phase,Idle,Idle);
    if (state==Running || state==Queued || state==Fault) return;
    const bool claim=state==Prepared;
    if (state!=Idle) {
        if (!claim && state!=Deferred)
            host.log(state==Consumed ? "[auto-buff] request consumed by skill controller" :
                state==Expired ? "[auto-buff] unused request withdrawn" : "[auto-buff] unavailable or busy");
        InterlockedExchange(&phase,Idle);
    }
    if (!GameNotice::runtime || !saved.buff || !role || host.character!=role) return;
    const auto now=GetTickCount64();
    if (claim) {
        if (job.cid!=role || job.window!=host.foreground || now>job.deadline ||
            GetWindowThreadProcessId(host.foreground,nullptr)!=job.thread || !GameReady(host.foreground)) return;
    } else {
        if (now<next) return;
        next=now+350;
    }
    // No reply buffers are needed on the worker ticks between skill checks.
    char confirmation[96]{},request[320]{},reply[512]{};
    if (claim) sprintf_s(confirmation,",\"ticket\":\"%s\",\"skill\":%d",ticket,job.skill);
    sprintf_s(request,"{\"operation\":\"convenience-shortcut\",\"payload\":{\"action\":\"buffcheck\","
        "\"v\":7,\"pressed\":%llu,\"cid\":%u,\"preferred\":%u,\"job\":%u,\"branch\":%u%s}}",
        NowMs(),role,saved.skill,saved.job,saved.branch,confirmation);
    if (!host.request(request,reply,sizeof(reply)) || !GameReady(host.foreground) || GetTickCount64()>now+350) return;
    const int skill=Skill(reply,role,7,!claim);
    if (!skill) {
        if (strstr(reply,"\"status\":\"choose\""))
            GameNotice::Post(host,L"自动 BUFF 未施放。请在 Esc → 典藏内辅 → 自动 BUFF 中选择已学技能。",true);
        return;
    }
    if (saved.skill && skill!=int(saved.skill)) return;
    if (claim) {
        if (job.skill!=skill || !job.checkedManager) return;
        job.approved=true;
        job.deadline=GetTickCount64()+550;
    } else {
        if (!Field(reply,"\"ticket\":\"",ticket,sizeof(ticket)) ||
            strspn(ticket,"0123456789abcdef")!=32) return;
        job={role,skill,host.foreground,GetWindowThreadProcessId(host.foreground,nullptr),now+350,0,0,false};
    }
    if (!Again()) InterlockedExchange(&phase,Idle);
}
}
