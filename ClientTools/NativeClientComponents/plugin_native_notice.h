#pragma once
// Worker produces bounded text values, the existing game frame consumes them.
// No windows, game commands, disk I/O or allocation are performed by Render.
#include <windows.h>
#include <bcrypt.h>
#include <stdint.h>
#include <atomic>
#include <cstring>
#pragma comment(lib, "bcrypt.lib")

namespace PluginNative {
struct Message {
    uint32_t character = 0;
    uint64_t expires = 0;
    wchar_t text[121]{};
};

// One producer (runtime worker), one consumer (existing game thread).
// Monotonic unsigned positions allow wraparound without a full/empty ambiguity.
class MessageQueue {
    static constexpr uint32_t Capacity = 32;
    Message slots[Capacity]{};
    std::atomic<uint32_t> written{0}, consumed{0};
public:
    bool Push(uint32_t character, const wchar_t* text, uint64_t now) {
        if (!character || !text) return false;
        const size_t n = wcsnlen_s(text,121);
        if (!n || n>120) return false;
        const auto w=written.load(std::memory_order_relaxed);
        if (uint32_t(w-consumed.load(std::memory_order_acquire))>=Capacity) return false;
        auto& slot=slots[w%Capacity];
        slot.character=character; slot.expires=now+2500;
        std::memcpy(slot.text,text,(n+1)*sizeof(wchar_t));
        written.store(w+1,std::memory_order_release);
        return true;
    }
    // 0 empty, -1 retired/expired, 1 copied. Stale entries never reach the UI.
    int Pop(uint32_t character, uint64_t now, Message& out) {
        const auto r=consumed.load(std::memory_order_relaxed);
        if (r==written.load(std::memory_order_acquire)) return 0;
        const auto& slot=slots[r%Capacity];
        const bool valid=character && slot.character==character && now<=slot.expires;
        if (valid) out=slot;
        consumed.store(r+1,std::memory_order_release);
        return valid ? 1 : -1;
    }
};

inline MessageQueue messages;
inline std::atomic<bool> ready{false};
inline uintptr_t image=0;

inline bool SupportedImage() {
    // Same supported executable as the existing built-in native message path.
    constexpr BYTE expected[32]={
        0xDA,0x5E,0x10,0x7A,0x3F,0xF2,0xB8,0xF5,0xD7,0x71,0x72,0xBA,0x19,0xB0,0xB0,0x71,
        0x93,0x98,0x74,0xC0,0x52,0x69,0x38,0x00,0x0C,0xA2,0xD2,0x48,0x39,0xDD,0x61,0xC6
    };
    wchar_t path[MAX_PATH]{};
    const DWORD n=GetModuleFileNameW(nullptr,path,MAX_PATH);
    if (!n || n>=MAX_PATH) return false;
    HANDLE file=CreateFileW(path,GENERIC_READ,FILE_SHARE_READ|FILE_SHARE_DELETE,nullptr,
                            OPEN_EXISTING,FILE_FLAG_SEQUENTIAL_SCAN,nullptr);
    if (file==INVALID_HANDLE_VALUE) return false;
    BCRYPT_ALG_HANDLE alg=nullptr;
    BCRYPT_HASH_HANDLE hash=nullptr;
    bool ok=BCryptOpenAlgorithmProvider(&alg,BCRYPT_SHA256_ALGORITHM,nullptr,0)>=0 &&
            BCryptCreateHash(alg,&hash,nullptr,0,nullptr,0,0)>=0;
    BYTE buffer[32768],digest[32];
    while (ok) {
        DWORD count=0;
        if (!ReadFile(file,buffer,sizeof(buffer),&count,nullptr)) { ok=false; break; }
        if (!count) break;
        ok=BCryptHashData(hash,buffer,count,0)>=0;
    }
    ok=ok && BCryptFinishHash(hash,digest,sizeof(digest),0)>=0 &&
        std::memcmp(digest,expected,sizeof(digest))==0;
    if (hash) BCryptDestroyHash(hash);
    if (alg) BCryptCloseAlgorithmProvider(alg,0);
    CloseHandle(file);
    return ok;
}
inline bool Initialize() {
    const bool supported=SupportedImage();
    if (supported) image=reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    ready.store(supported,std::memory_order_release);
    return supported;
}
inline void Stop() { ready.store(false,std::memory_order_release); }
inline bool __cdecl Post(uint32_t character,const wchar_t* text) {
    return ready.load(std::memory_order_acquire) && messages.Push(character,text,GetTickCount64());
}
// 0 means the native view is not ready yet. A fault (-1) retires the text.
inline int Display(const wchar_t* text) {
    using GetView=void*(__fastcall*)(void*);
    using Append=void(__fastcall*)(void*,const wchar_t*);
    __try {
        auto root=*reinterpret_cast<void* const*>(image+0x08D92028);
        auto view=root ? reinterpret_cast<GetView>(image+0x02F4CA40)(root) : nullptr;
        if (!view) return 0;
        reinterpret_cast<Append>(image+0x03B325E0)(view,text);
        return 1;
    } __except(EXCEPTION_EXECUTE_HANDLER) { return -1; }
}
inline void Render(uint32_t character) {
    if (!ready.load(std::memory_order_acquire)) return;
    // A scene transition can precede creation of its message view. Hold one
    // copied value until the view is ready, the character changes, or it expires.
    static Message pending{};
    static bool hasPending=false;
    const auto now=GetTickCount64();
    for (unsigned i=0;i<4;++i) {
        if (!hasPending) {
            const int result=messages.Pop(character,now,pending);
            if (!result) break;
            if (result<0) continue;
            hasPending=true;
        }
        if (!character || pending.character!=character || now>pending.expires) {
            hasPending=false;
            continue;
        }
        if (!ready.load(std::memory_order_acquire) || Display(pending.text)==0) break;
        hasPending=false;
    }
}
} // namespace PluginNative
