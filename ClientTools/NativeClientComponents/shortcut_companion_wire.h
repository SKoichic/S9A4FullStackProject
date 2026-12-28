#pragma once
// Included by shortcuts.cpp inside its unnamed namespace, after NowMs().
// Use only on the runtime worker. The host is borrowed for one synchronous call.
namespace CompanionWire {
enum class Failure { None, Unconfirmed, Refused, ReadOnly, ChangedOwner, Conflict, Disabled, Version };
using Text=std::array<wchar_t,129>; // up to 256 hex digits per display name
struct Data {
    int custom=0;
    std::array<Text,4> display{}; // focus, a, b, c
    int rev=0, editable=0, capacity=0, total=0, focus=0, enabled=0;
    int lv=0, xp=0, tier=0, runs=0, mins=0;
    int formed=0, ownerlv=0, secs=0, nextlv=0, nextsec=0;
    std::array<int,3> members{}, levels{};
};

namespace Detail {
// The local host transports ASCII JSON. Encode UTF-8 as hex, never insert
// player input directly into JSON. The 12-byte limit is GB18030, not UTF-8.
inline const wchar_t* CheckName(const wchar_t* name) {
    if (!name) return L"请输入队友名字";
    if (!*name) return nullptr; // explicit reset only
    int n=0;
    for (; name[n]; ++n) {
        if (n>=12) return L"名字不能超过 12 个字节，请缩短后重试";
        const wchar_t c=name[n];
        if (c==0x00B7) {
            if (!n || name[n-1]==c || !name[n+1]) return L"中点不能连用或放在首尾";
        } else if (!((c>=L'0' && c<=L'9') || (c>=L'A' && c<=L'Z') ||
                     (c>=L'a' && c<=L'z') || (c>=0x3400 && c<=0x4DBF) ||
                     (c>=0x4E00 && c<=0x9FFF))) {
            return L"只可使用汉字、英文字母、数字和中点“·”";
        }
    }
    char bytes[48]{};
    int count=WideCharToMultiByte(54936,0,name,n,bytes,int(sizeof(bytes)),nullptr,nullptr);
    if (count>12) return L"名字超过 12 个字节，请缩短后重试";
    wchar_t back[13]{};
    if (count<=0 || MultiByteToWideChar(54936,0,bytes,count,back,12)!=n ||
        wmemcmp(name,back,n)!=0) return L"名字含有游戏无法显示的文字";
    return nullptr;
}

inline bool ToHex(const wchar_t* name,char (&hex)[73]) {
    if (CheckName(name)) return false;
    hex[0]=0;
    if (!*name) return true;
    // At most twelve permitted BMP characters, at most three UTF-8 bytes each.
    char bytes[36]{};
    int size=WideCharToMultiByte(CP_UTF8,WC_ERR_INVALID_CHARS,name,int(wcslen(name)),
                                 bytes,int(sizeof(bytes)),nullptr,nullptr);
    if (size<=0) return false;
    constexpr char digits[]="0123456789ABCDEF";
    for (int i=0;i<size;++i) {
        const auto byte=static_cast<unsigned char>(bytes[i]);
        hex[2*i]=digits[byte>>4];
        hex[2*i+1]=digits[byte&15];
    }
    hex[2*size]=0;
    return true;
}

inline int HexIndex(const char* key) {
    constexpr const char* fields[]={"namehex","nahex","nbhex","nchex"};
    for (int i=0;i<4;++i) if (!strcmp(key,fields[i])) return i;
    return -1;
}
inline int Digit(char c) {
    if (c>='0' && c<='9') return c-'0';
    if (c>='A' && c<='F') return c-'A'+10;
    if (c>='a' && c<='f') return c-'a'+10;
    return -1;
}

inline bool ValidMembers(int total, const std::array<int,3>& members, int enabled) {
    if (enabled<0 || enabled>1 || (enabled && members[0]==0)) return false;
    for (int i=0; i<3; ++i) {
        const int id=members[i];
        if (id<0 || id>total) return false;
        if (!id) continue;
        for (int j=0; j<i; ++j)
            if (!members[j] || members[j]==id) return false;
    }
    return true;
}

// v12 adds four UTF-8 hex strings to the flat response. No raw JSON names.
// Keep the envelope separate from data. Missing values are never interpreted as zero.
struct Response {
    char status[24]{};
    enum { Version, Character, Revision, A, B, C, Enabled, Editable, Capacity, Total, Focus,
           Level, Xp, Tier, Runs, Mins, LevelA, LevelB, LevelC,
           Formed, OwnerLevel, Seconds, NextLevel, NextSeconds, Custom, Count };
    std::array<Text,4> display{};
    std::array<bool,4> seen{};
    std::array<int,Count> values{};
    Response() { values.fill(-1); }

    static int Index(const char* key) {
        constexpr const char* names[] = {"v","cid","rev","a","b","c","enabled","editable",
            "capacity","total","focus","lv","xp","tier","runs","mins","la","lb","lc",
            "formed","ownerlv","secs","nextlv","nextsec","custom"};
        static_assert(sizeof(names)/sizeof(names[0])==Count);
        for (int i=0; i<Count; ++i) if (!strcmp(key,names[i])) return i;
        return -1;
    }

    bool ReadData(int cid, int total, int focus, Data& out) const {
        for (int n : values) if (n<0) return false;
        for (bool present : seen) if (!present) return false;
        if (values[Custom]>1 || !display[0][0] ||
            (values[Custom] && CheckName(display[0].data()))) return false;
        out.custom=values[Custom];
        out.display=display;
        if (values[Version]!=12 || values[Character]!=cid || values[Total]!=total ||
            values[Focus]!=focus || values[Editable]>1 || values[Capacity]<1 ||
            values[Formed]>1 || values[OwnerLevel]<1 || values[OwnerLevel]>100 ||
            values[Capacity]!=(values[OwnerLevel]>=60 ? 3 : values[OwnerLevel]>=30 ? 2 : 1))
            return false;
        out.rev=values[Revision];
        out.editable=values[Editable];
        out.capacity=values[Capacity];
        out.total=total;
        out.focus=focus;
        out.enabled=values[Enabled];
        out.members={values[A],values[B],values[C]};
        out.levels={values[LevelA],values[LevelB],values[LevelC]};
        out.lv=values[Level];
        out.xp=values[Xp];
        out.tier=values[Tier];
        out.runs=values[Runs];
        out.mins=values[Mins];
        out.formed=values[Formed];
        out.ownerlv=values[OwnerLevel];
        out.secs=values[Seconds];
        out.nextlv=values[NextLevel];
        out.nextsec=values[NextSeconds];
        // A previously saved roster can exceed today's capacity after a downgrade.
        // It must still load intact so the player can remove excess members.
        if (!ValidMembers(total,out.members,out.enabled) || out.lv<1 || out.lv>out.ownerlv ||
            out.xp>99 || (out.lv==out.ownerlv && out.xp!=0) || out.tier<1 || out.tier>9 ||
            out.mins!=out.secs/60 || (out.formed && !out.enabled)) return false;
        // The next thresholds are cumulative, not progress remaining. A level
        // catch-up tier may already exceed the tier earned by time alone.
        constexpr int nextLevel[]={0,15,30,45,60,75,90,100,100,0};
        constexpr int nextSeconds[]={0,60,180,300,420,540,720,900,3600,0};
        if (out.nextlv!=nextLevel[out.tier] || out.nextsec!=nextSeconds[out.tier]) return false;
        for (int i=0; i<3; ++i) {
            if (out.members[i]==0 ? out.levels[i]!=0 : (out.levels[i]<1 || out.levels[i]>out.ownerlv))
                return false;
            if (out.formed && i>=out.capacity && out.members[i]) return false;
            if (bool(out.members[i])!=bool(display[i+1][0])) return false;
            if (out.members[i]==focus && (out.levels[i]!=out.lv || display[i+1]!=display[0])) return false;
        }
        return true;
    }
};

struct Reader {
    const char* p;
    const char* end;
    void Space() {
        while (p<end && (*p==' ' || *p=='\t' || *p=='\r' || *p=='\n')) ++p;
    }
    bool Take(char c) {
        Space();
        if (p==end || *p!=c) return false;
        ++p;
        return true;
    }
    bool Literal(const char* word) {
        Space();
        size_t n=strlen(word);
        if (size_t(end-p)<n || memcmp(p,word,n)) return false;
        p+=n;
        return true;
    }
    bool Name(char (&out)[24]) {
        if (!Take('"')) return false;
        size_t n=0;
        while (p<end && *p!='"') {
            if (n+1>=sizeof(out) || !((*p>='a' && *p<='z') || (*p>='0' && *p<='9'))) return false;
            out[n++]=*p++;
        }
        if (!n || p==end) return false;
        ++p;
        out[n]=0;
        return true;
    }
    bool Integer(int& out) {
        Space();
        if (p==end || *p<'0' || *p>'9') return false;
        auto parsed=std::from_chars(p,end,out);
        if (parsed.ec!=std::errc() || (*p=='0' && parsed.ptr!=p+1)) return false;
        p=parsed.ptr;
        return true;
    }
    bool HexText(Text& out) {
        if (!Take('"')) return false;
        char bytes[128]{};
        int count=0;
        while (p<end && *p!='"') {
            if (end-p<2 || count==int(sizeof(bytes))) return false;
            int hi=Digit(p[0]), lo=Digit(p[1]);
            if (hi<0 || lo<0 || (!hi && !lo)) return false;
            bytes[count++]=static_cast<char>((hi<<4)|lo);
            p+=2;
        }
        if (p==end) return false;
        ++p;
        if (!count) { out[0]=0; return true; }
        int n=MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,bytes,count,out.data(),int(out.size())-1);
        if (!n) return false;
        out[n]=0;
        for (int i=0;i<n;++i) if (out[i]<0x20 || out[i]==0x7F) return false;
        return true;
    }
    bool Payload(Response& data) {
        if (!Take('{')) return false;
        do {
            char key[24]{};
            if (!Name(key) || !Take(':')) return false;
            if (!strcmp(key,"status")) {
                if (*data.status || !Name(data.status)) return false;
            } else if (int field=HexIndex(key); field>=0) {
                if (data.seen[field] || !HexText(data.display[field])) return false;
                data.seen[field]=true;
            } else {
                int i=Response::Index(key);
                if (i<0 || data.values[i]!=-1 || !Integer(data.values[i])) return false;
            }
        } while (Take(','));
        return Take('}') && *data.status;
    }
    bool Envelope(Response& data) {
        if (!Take('{')) return false;
        bool success=false, payload=false, error=false;
        do {
            char key[24]{};
            if (!Name(key) || !Take(':')) return false;
            if (!strcmp(key,"success")) {
                if (success || !Literal("true")) return false;
                success=true;
            } else if (!strcmp(key,"data")) {
                if (payload || !Payload(data)) return false;
                payload=true;
            } else if (!strcmp(key,"error")) {
                if (error || !Literal("null")) return false;
                error=true;
            } else return false;
        } while (Take(','));
        if (!Take('}')) return false;
        Space();
        return p==end && success && payload && error;
    }
};

inline const wchar_t* Refusal(const char* status) {
    if (!strcmp(status,"character")) return L"角色已变化，请重新打开智能队友";
    if (!strcmp(status,"changed")) return L"请求已过期，请刷新";
    if (!strcmp(status,"disabled")) return L"请先启用典藏MOD";
    if (!strcmp(status,"busy")) return L"服务端忙，请稍后再试";
    if (!strcmp(status,"invalid")) return L"队伍请求无效，请刷新";
    if (!strcmp(status,"version")) return L"请更新配套服务端和内辅";
    if (!strcmp(status,"town")) return L"当前无法编辑，请回到城镇并退出其他队伍后刷新";
    if (!strcmp(status,"conflict")) return L"保存未确认，请刷新核对阵容后再操作";
    if (!strcmp(status,"nameinvalid")) return L"名字不符合要求，请检查文字和字节长度";
    if (!strcmp(status,"nametaken")) return L"该名字已被角色或其他队友使用，请换一个名字";
    if (!strcmp(status,"party")) return L"暂时无法组成随行队伍，请在普通城镇刷新后再试";
    return nullptr;
}

inline bool Exchange(const ShortcutHostV1& host, int total, int focus, int rev,
                     const std::array<int,3>* members, int enabled, Data& result, std::wstring& error,
                     Failure& failure,const wchar_t* rename=nullptr,int keptEnabled=-1) {
    failure=Failure::ChangedOwner;
    error=L"请进入角色后再打开智能队友";
    if (host.size!=sizeof(host) || !host.request || !host.character || host.character>2147483647u)
        return false;
    failure=Failure::Refused;
    error=L"职业编号无效，请刷新";
    if (total<1 || focus<1 || focus>total) return false;
    const auto cid=host.character;
    char extra[256]{}, query[512]{}, reply[4096]{};
    char alias[100]{};
    if (rename) {
        error=L"改名请求无效，请重新输入";
        char hex[73]{};
        if (!members || keptEnabled<0 || keptEnabled>1 || !ToHex(rename,hex) ||
            sprintf_s(alias,",\"namehex\":\"%s\"",hex)<0) return false;
    }
    if (members) {
        error=L"阵容无效，请刷新后再编辑";
        if (rev<0 || rev==2147483647 || !ValidMembers(total,*members,enabled)) return false;
        if (sprintf_s(extra,",\"rev\":%d,\"a\":%d,\"b\":%d,\"c\":%d,\"enabled\":%d",
                      rev,(*members)[0],(*members)[1],(*members)[2],enabled)<0) return false;
    }
    failure=Failure::Unconfirmed;
    error=rename ? L"改名结果未确认，请刷新查看名字，勿重复提交" :
          members ? L"操作结果未确认，请刷新核对在队状态，勿重复提交" : L"未能读取队友资料，请刷新";
    if (sprintf_s(query,"{\"operation\":\"convenience-shortcut\",\"payload\":"
                 "{\"action\":\"%s\",\"v\":12,\"pressed\":%llu,\"cid\":%u,\"focus\":%d%s%s}}",
                 members ? "companionsave" : "companionlist", NowMs(), unsigned(cid), focus, extra, alias)<0)
        return false;
    if (!host.request(query,reply,DWORD(sizeof(reply))) || host.character!=cid) return false;
    const char* end=static_cast<const char*>(memchr(reply,0,sizeof(reply)));
    if (!end) return false;
    for (auto q=end+1; q<reply+sizeof(reply); ++q) if (*q) return false;
    Reader reader{reply,end};
    Response data;
    if (!reader.Envelope(data)) return false;
    if (strcmp(data.status,"companions")) {
        if (auto message=Refusal(data.status)) {
            error=message;
            failure=Failure::Refused;
            if (!strcmp(data.status,"character")) failure=Failure::ChangedOwner;
            else if (!strcmp(data.status,"town")) failure=Failure::ReadOnly;
            else if (!strcmp(data.status,"conflict")) failure=Failure::Conflict;
            else if (members && !strcmp(data.status,"invalid")) failure=Failure::Unconfirmed;
            else if (!strcmp(data.status,"disabled")) failure=Failure::Disabled;
            else if (!strcmp(data.status,"version")) failure=Failure::Version;
        }
        return false;
    }
    if (data.values[Response::Character]!=int(cid)) {
        failure=Failure::ChangedOwner;
        error=L"当前角色已改变，请重新打开智能队友";
        return false;
    }
    Data next;
    if (!data.ReadData(int(cid),total,focus,next)) return false;
    if (members) {
        if (!next.editable || next.rev!=rev+1 || next.members!=*members ||
            next.enabled!=(rename ? keptEnabled : enabled) || next.formed!=enabled)
            return false;
        if (rename && (*rename ? (!next.custom || wcscmp(rename,next.display[0].data())!=0)
                               : next.custom!=0)) return false;
        // A rename may keep old over-capacity slots only while unformed.
        // ReadData already rejects them in an active party.
        if (!rename) {
            for (int i=next.capacity; i<3; ++i) if (next.members[i]) return false;
        }
    }
    failure=Failure::None;
    result=next;
    error.clear();
    return true;
}
} // namespace Detail

inline bool Load(const ShortcutHostV1& host, int total, int focus, Data& result, std::wstring& error,
                 Failure& failure) {
    return Detail::Exchange(host,total,focus,0,nullptr,0,result,error,failure);
}
inline bool Save(const ShortcutHostV1& host, int total, int focus, int rev,
                 const std::array<int,3>& members, int enabled, Data& result, std::wstring& error,
                 Failure& failure,const wchar_t* rename=nullptr,int keptEnabled=-1) {
    return Detail::Exchange(host,total,focus,rev,&members,enabled,result,error,failure,rename,keptEnabled);
}
} // namespace CompanionWire
