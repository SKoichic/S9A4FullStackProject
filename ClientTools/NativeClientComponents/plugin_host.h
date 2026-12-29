#pragma once
// Optional native extensions. Include in the runtime and the standalone test host.
// This is a cooperative in-process ABI. Validation and fault handling are not a
// sandbox. Only install DLLs from trusted authors.
#include "us100_plugin_api.h"
#include <atomic>
#include <algorithm>
#include <memory>
#include <new>
#include <string>
#include <vector>
#include <stdio.h>
#include <string.h>

namespace PluginHost {
struct Services {
    void (__cdecl *log)(const char*);
    bool (__cdecl *request)(const char*, char*, DWORD);
    bool (__cdecl *notice)(uint32_t character, const wchar_t*);
};
namespace Detail {

// Never unwind a plugin's C++ exception through the game. Keep objects with
// destructors outside the SEH function (/EHsc). Neither handles a hung DLL.
template<class Action>
__declspec(noinline) bool CatchCpp(const Action& action) {
    try { action(); return true; }
    catch (...) { return false; }
}
template<class Action>
__declspec(noinline) bool Try(const Action& action) {
    __try { return CatchCpp(action); }
    __except(EXCEPTION_EXECUTE_HANDLER) { return false; }
}

// Preflight the on-disk export table before LoadLibraryEx. A regular helper
// library that has no plugin entry point must never run its DLL initializer
// just because it is next to a plugin. No executable mapping is used here.
struct Image {
    const unsigned char* bytes;
    size_t length;
    IMAGE_SECTION_HEADER sections[96]{};
    unsigned count = 0;

    const unsigned char* raw(size_t offset, size_t size) const {
        if (offset > length || size > length - offset) return nullptr;
        return bytes + offset;
    }
    template<class T> bool read(size_t offset, T& value) const {
        const auto p = raw(offset, sizeof(T));
        if (!p) return false;
        memcpy(&value, p, sizeof(T));
        return true;
    }
    const unsigned char* rva(DWORD address, size_t size, bool code = false) const {
        for (unsigned i = 0; i < count; ++i) {
            const auto& s = sections[i];
            if (address < s.VirtualAddress) continue;
            const size_t delta = size_t(address) - s.VirtualAddress;
            if (delta >= s.SizeOfRawData || size > s.SizeOfRawData - delta) continue;
            if (code && !(s.Characteristics & IMAGE_SCN_MEM_EXECUTE)) return nullptr;
            return raw(size_t(s.PointerToRawData) + delta, size);
        }
        return nullptr;
    }
    const char* inspect() {
        constexpr const char* bad = "skip: invalid PE";
        constexpr const char* none = "skip: no export";
        IMAGE_DOS_HEADER dos{};
        if (!read(0, dos) || dos.e_magic != IMAGE_DOS_SIGNATURE || dos.e_lfanew < LONG(sizeof(dos))) return bad;
        size_t pos = size_t(dos.e_lfanew);
        DWORD signature = 0;
        IMAGE_FILE_HEADER file{};
        if (!read(pos, signature) || signature != IMAGE_NT_SIGNATURE ||
            !read(pos + sizeof(signature), file) || !(file.Characteristics & IMAGE_FILE_DLL)) return bad;
        if (file.Machine != IMAGE_FILE_MACHINE_AMD64) return "skip: not x64";
        pos += sizeof(signature) + sizeof(file);
        IMAGE_OPTIONAL_HEADER64 optional{};
        if (file.SizeOfOptionalHeader < sizeof(optional) || !read(pos, optional) ||
            optional.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC || file.NumberOfSections == 0 ||
            file.NumberOfSections > 96) return bad;
        if (!optional.NumberOfRvaAndSizes) return none;
        const auto& entry = optional.DataDirectory[IMAGE_DIRECTORY_ENTRY_EXPORT];
        if (!entry.VirtualAddress || !entry.Size) return none;
        if (entry.Size < sizeof(IMAGE_EXPORT_DIRECTORY)) return bad;
        pos += file.SizeOfOptionalHeader;
        count = file.NumberOfSections;
        if (!raw(pos, count * sizeof(sections[0]))) return bad;
        memcpy(sections, bytes + pos, count * sizeof(sections[0]));
        const auto directory = rva(entry.VirtualAddress, sizeof(IMAGE_EXPORT_DIRECTORY));
        if (!directory) return bad;
        IMAGE_EXPORT_DIRECTORY exports{};
        memcpy(&exports, directory, sizeof(exports));
        if (!exports.NumberOfNames) return none;
        if (exports.NumberOfNames > 65536 || !exports.NumberOfFunctions) return bad;
        const auto names = rva(exports.AddressOfNames, size_t(exports.NumberOfNames) * sizeof(DWORD));
        const auto ordinals = rva(exports.AddressOfNameOrdinals, size_t(exports.NumberOfNames) * sizeof(WORD));
        const auto functions = rva(exports.AddressOfFunctions, size_t(exports.NumberOfFunctions) * sizeof(DWORD));
        if (!names || !ordinals || !functions) return bad;
        for (DWORD i = 0; i < exports.NumberOfNames; ++i) {
            DWORD name = 0;
            memcpy(&name, names + i * sizeof(DWORD), sizeof(name));
            const auto value = rva(name, sizeof(US100_PLUGIN_QUERY_NAME));
            if (!value || memcmp(value, US100_PLUGIN_QUERY_NAME, sizeof(US100_PLUGIN_QUERY_NAME))) continue;
            WORD ordinal = 0;
            memcpy(&ordinal, ordinals + i * sizeof(WORD), sizeof(ordinal));
            if (ordinal >= exports.NumberOfFunctions) return bad;
            DWORD target = 0;
            memcpy(&target, functions + ordinal * sizeof(DWORD), sizeof(target));
            if (target >= entry.VirtualAddress && target - entry.VirtualAddress < entry.Size)
                return "skip: forwarded entry";
            return target && rva(target, 1, true) ? nullptr : bad;
        }
        return none;
    }
};

struct File {
    HANDLE handle = INVALID_HANDLE_VALUE;
    ~File() { if (handle != INVALID_HANDLE_VALUE) CloseHandle(handle); }
    const char* inspect(const wchar_t* path) {
        handle = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                             FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (handle == INVALID_HANDLE_VALUE) return "skip: cannot open";
        BY_HANDLE_FILE_INFORMATION info{};
        if (!GetFileInformationByHandle(handle, &info) || (info.dwFileAttributes &
            (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY))) return "skip: unsafe path";
        if (info.nFileSizeHigh || info.nFileSizeLow < sizeof(IMAGE_DOS_HEADER)) return "skip: invalid PE";
        HANDLE mapping = CreateFileMappingW(handle, nullptr, PAGE_READONLY, 0, 0, nullptr);
        if (!mapping) return "skip: cannot map";
        const auto view = static_cast<const unsigned char*>(MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, 0));
        CloseHandle(mapping);
        if (!view) return "skip: cannot map";
        const char* error = "skip: invalid PE";
        if (!Try([&] { Image image{view, info.nFileSizeLow}; error = image.inspect(); }))
            error = "skip: unreadable PE";
        UnmapViewOfFile(view);
        return error;
    }
};

inline bool Equal(const wchar_t* a, const wchar_t* b) {
    return CompareStringOrdinal(a, -1, b, -1, TRUE) == CSTR_EQUAL;
}
inline bool Candidate(const WIN32_FIND_DATAW& f) {
    if (f.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) return false;
    const wchar_t* name = f.cFileName;
    const auto ext = wcsrchr(name, L'.');
    if (!ext || !Equal(ext, L".dll")) return false;
    for (auto builtin : {L"100CN.dll", L"100CNPlugins.dll", L"us100_client.dll",
                         L"us100_shortcuts.dll"})
        if (Equal(name, builtin)) return false;
    return true;
}

enum : unsigned { InFrame = 1u, FailedTick = 2u, FailedFrame = 4u, Closed = 8u, Boot = 16u };
enum class Phase { None, Load, Tick, Unload };
struct Slot {
    std::wstring path, file;
    char id[64]{}, name[128]{}, version[64]{};
    US100PluginV1 api{};
    US100PluginHostV1 host{};
    void* user = nullptr;
    std::atomic<unsigned> flags{Closed};
};

// Slots are allocated before Load, published once, then kept stable for the
// process lifetime. In particular, a failed DLL is never hot-unloaded.
inline std::vector<std::unique_ptr<Slot>> slots;
inline std::atomic<size_t> published{0};
inline std::atomic<unsigned> gate{Boot};
inline std::atomic<bool> started{false}, stopping{false};
inline std::atomic<DWORD> worker{0};
inline Services services{};
inline Slot* calling = nullptr;                // worker-thread only
inline Phase phase = Phase::None;
inline bool workerBusy = false;
inline uint32_t noticeCharacter = 0;

inline void Write(const char* text) {
    if (services.log) Try([&] { services.log(text); });
}
inline void Report(const char* event, const Slot& slot, DWORD code = 0) {
    char file[1024]{}, line[1536]{};
    WideCharToMultiByte(CP_UTF8, 0, slot.file.c_str(), -1, file, int(sizeof(file)), nullptr, nullptr);
    _snprintf_s(line, sizeof(line), _TRUNCATE, "[plugins] %s file=%s id=%s code=%lu",
                event, file, slot.id[0] ? slot.id : "-", code);
    Write(line);
}
inline bool Alnum(char c) {
    return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
}
inline bool ValidUtf8(const char* s, size_t limit, bool oneLine) {
    if (!s) return false;
    size_t n = 0;
    while (n <= limit && s[n]) {
        const auto c = static_cast<unsigned char>(s[n]);
        if (oneLine && (c < 32 || c == 127)) return false;
        ++n;
    }
    return n && n <= limit && MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, s, int(n), nullptr, 0) > 0;
}
template<size_t N> inline bool Copy(char (&dest)[N], const char* source) {
    if (!ValidUtf8(source, N - 1, true)) return false;
    for (size_t i = 0; i + 1 < N && source[i]; ++i) dest[i] = source[i];
    return true;
}
inline const char* Describe(Slot& slot, const US100PluginV1* api) {
    if (!api || api->size != sizeof(*api) || api->apiVersion != US100_PLUGIN_ABI)
        return "skip: ABI mismatch";
    slot.api = *api;
    if (!slot.api.on_tick && !slot.api.on_frame) return "skip: no callbacks";
    char id[64]{};
    if (!Copy(id, slot.api.id) || !Alnum(id[0])) return "skip: invalid id";
    for (const char* p = id; *p; ++p)
        if (!Alnum(*p) && *p != '-' && *p != '_' && *p != '.') return "skip: invalid id";
    memcpy(slot.id, id, sizeof(id));
    if (!Copy(slot.name, slot.api.name) || !Copy(slot.version, slot.api.version)) return "skip: invalid metadata";
    slot.api.id = slot.id; slot.api.name = slot.name; slot.api.version = slot.version;
    for (const auto& prior : slots)
        if (!_stricmp(prior->id, slot.id)) return "skip: duplicate id";
    return nullptr;
}

inline int32_t Access(void* context, bool logging) {
    if (GetCurrentThreadId() != worker.load()) return US100_PLUGIN_E_THREAD;
    if (stopping.load() && !(logging && phase == Phase::Unload)) return US100_PLUGIN_E_STOPPED;
    if (!calling || calling != context || (!logging && phase != Phase::Tick))
        return US100_PLUGIN_E_THREAD;
    return US100_PLUGIN_OK;
}
inline int32_t __cdecl Log(void* context, const char* text) {
    if (auto error = Access(context, true)) return error;
    if (!services.log) return US100_PLUGIN_E_NOTREADY;
    if (!ValidUtf8(text, 512, true)) return US100_PLUGIN_E_ARG;
    char line[640]{};
    _snprintf_s(line, sizeof(line), _TRUNCATE, "[plugin %s] %.512s", calling->id, text);
    Write(line);
    return US100_PLUGIN_OK;
}
inline int32_t __cdecl Request(void* context, const char* json, char* reply, uint32_t bytes) {
    if (auto error = Access(context, false)) return error;
    if (!services.request) return US100_PLUGIN_E_NOTREADY;
    if (!reply || bytes < 2 || bytes > 8u * 1024u * 1024u || !ValidUtf8(json, 65535, false))
        return US100_PLUGIN_E_ARG;
    reply[0] = 0;
    const bool ok = services.request(json, reply, bytes);
    reply[bytes-1] = 0;
    return ok ? US100_PLUGIN_OK : US100_PLUGIN_E_FAILED;
}
inline int32_t __cdecl Notice(void* context, const wchar_t* text) {
    if (auto error = Access(context, false)) return error;
    if (!services.notice || !noticeCharacter) return US100_PLUGIN_E_NOTREADY;
    if (!text || !*text) return US100_PLUGIN_E_ARG;
    wchar_t copy[121]{};
    unsigned n = 0;
    while (text[n]) {
        if (n == 120 || text[n] < 32 || text[n] == 127) return US100_PLUGIN_E_ARG;
        copy[n] = text[n];
        ++n;
    }
    if (!WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, copy, int(n), nullptr, 0, nullptr, nullptr))
        return US100_PLUGIN_E_ARG;
    return services.notice(noticeCharacter, copy) ? US100_PLUGIN_OK : US100_PLUGIN_E_FAILED;
}
template<class Action>
bool WorkerCall(Slot& slot, Phase current, const Action& action) {
    calling = &slot;
    phase = current;
    const bool ok = Try(action);
    phase = Phase::None;
    calling = nullptr;
    return ok;
}

inline void Load(const std::wstring& folder, const std::wstring& file) {
    auto item = std::make_unique<Slot>();
    auto& slot = *item;
    slot.path = folder + file;
    slot.file = file;
    File source;
    if (const auto reason = source.inspect(slot.path.c_str())) { Report(reason, slot); return; }
    if (stopping.load()) return;
    HMODULE module = nullptr;
    if (!Try([&] {
        module = LoadLibraryExW(slot.path.c_str(), nullptr,
                               LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    }) || !module) { Report("failed: LoadLibrary", slot, GetLastError()); return; }
    auto query = reinterpret_cast<US100PluginQueryFn>(GetProcAddress(module, US100_PLUGIN_QUERY_NAME));
    if (!query) { Report("skip: no export", slot); return; }
    const char* error = nullptr;
    if (!Try([&] { error = Describe(slot, query(US100_PLUGIN_ABI)); })) {
        Report("failed: query", slot); return;
    }
    if (error) { Report(error, slot); return; }
    if (stopping.load()) return;
    slot.host = {sizeof(slot.host), US100_PLUGIN_ABI, &slot, slot.path.c_str(), Log, Request, Notice};
    int32_t result = US100_PLUGIN_OK;
    if (slot.api.on_load && (!WorkerCall(slot, Phase::Load, [&] {
            result = slot.api.on_load(&slot.host, &slot.user);
        }) || result != US100_PLUGIN_OK)) {
        Report("failed: on_load", slot, static_cast<DWORD>(result)); return;
    }
    slot.flags.store(0);
    slots.emplace_back(std::move(item)); // reserved for the full directory before loading any DLL
    Report("loaded", slot);
}

inline void Discover(const wchar_t* path) {
    if (!path || !*path || !((path[0] == L'\\' && path[1] == L'\\') ||
        (path[1] == L':' && (path[2] == L'\\' || path[2] == L'/')))) {
        Write("[plugins] absolute plugin directory required"); return;
    }
    const DWORD attrs = GetFileAttributesW(path);
    if (attrs == INVALID_FILE_ATTRIBUTES || !(attrs & FILE_ATTRIBUTE_DIRECTORY) ||
        (attrs & FILE_ATTRIBUTE_REPARSE_POINT)) {
        Write("[plugins] plugin directory missing or linked"); return;
    }
    std::wstring folder = path;
    if (folder.back() != L'\\' && folder.back() != L'/') folder += L'\\';
    std::vector<std::wstring> files;
    WIN32_FIND_DATAW entry{};
    struct Search {
        HANDLE handle;
        ~Search() { if (handle != INVALID_HANDLE_VALUE) FindClose(handle); }
    };
    {
        Search search{FindFirstFileW((folder + L"*.dll").c_str(), &entry)};
        if (search.handle == INVALID_HANDLE_VALUE) {
            if (GetLastError() != ERROR_FILE_NOT_FOUND) Write("[plugins] cannot list directory");
            return;
        }
        do { if (Candidate(entry)) files.emplace_back(entry.cFileName); }
        while (FindNextFileW(search.handle, &entry));
        if (GetLastError() != ERROR_NO_MORE_FILES) { Write("[plugins] incomplete directory listing"); return; }
    }
    std::sort(files.begin(), files.end(), [](const std::wstring& a, const std::wstring& b) {
        const int order = CompareStringOrdinal(a.c_str(), -1, b.c_str(), -1, TRUE);
        return order == CSTR_EQUAL ? a < b : order == CSTR_LESS_THAN;
    });
    slots.reserve(files.size());
    for (const auto& name : files) {
        if (stopping.load()) break;
        if (!Try([&] { Load(folder, name); })) Write("[plugins] failed to inspect candidate");
    }
}

inline void Retire(Slot& slot, bool shutdown) {
    const auto flags = slot.flags.load();
    if ((flags & (Closed | InFrame)) || (!shutdown && !(flags & (FailedFrame | FailedTick)))) return;
    // A faulted slot cannot win Frame's compare_exchange. On shutdown the
    // frame gate is closed and the one in-flight frame has already left.
    slot.flags.store(Closed);
    if (flags & FailedTick) Report("failed: on_tick", slot);
    if (flags & FailedFrame) Report("failed: on_frame", slot);
    if (slot.api.on_unload && !WorkerCall(slot, Phase::Unload, [&] { slot.api.on_unload(slot.user); }))
        Report("failed: on_unload", slot);
    Report("unloaded", slot);
}
} // namespace Detail

inline unsigned Count() {
    using namespace Detail;
    if (stopping.load()) return 0;
    const auto total = published.load();
    unsigned active = 0;
    for (size_t i = 0; i < total; ++i)
        if (!(slots[i]->flags.load() & ~InFrame)) ++active;
    return active;
}

// Start, Tick and Stop run on the same heartbeat worker, outside DllMain.
inline unsigned Start(const wchar_t* absolutePluginDirectory, const Services& svc) {
    using namespace Detail;
    if (stopping.load() || started.exchange(true)) return Count();
    worker.store(GetCurrentThreadId());
    workerBusy = true;
    services = svc;
    if (!Try([&] { Discover(absolutePluginDirectory); })) Write("[plugins] discovery failed");
    published.store(slots.size());
    workerBusy = false;
    unsigned boot = Boot;
    gate.compare_exchange_strong(boot, 0); // never reopen a concurrent stop
    return Count();
}
inline void Tick(const US100PluginStateV1& input) {
    using namespace Detail;
    if (worker.load() != GetCurrentThreadId() || workerBusy || stopping.load() ||
        input.size != sizeof(input)) return;
    workerBusy = true;
    constexpr unsigned required = US100_PLUGIN_FRAME_READY | US100_PLUGIN_CHARACTER;
    for (const auto& item : slots) {
        if (stopping.load()) break;
        auto& s = *item;
        if (!(s.flags.load() & ~InFrame) && s.api.on_tick) {
            const US100PluginStateV1 snapshot = input;
            noticeCharacter = (snapshot.flags & required) == required ? snapshot.character : 0;
            if (!WorkerCall(s, Phase::Tick, [&] { s.api.on_tick(s.user, &snapshot); }))
                s.flags.fetch_or(FailedTick);
            noticeCharacter = 0;
        }
        if (!stopping.load()) Retire(s, false);
    }
    workerBusy = false;
}

// A single nonblocking frame reader. It never logs, unloads or waits. An
// exception disables that one slot and leaves diagnostics to the worker.
inline void Frame(const US100PluginStateV1& input) {
    using namespace Detail;
    if (input.size != sizeof(input) || (worker.load() == GetCurrentThreadId() && workerBusy)) return;
    unsigned idle = 0;
    if (!gate.compare_exchange_strong(idle, InFrame)) return;
    for (const auto& item : slots) {
        if (stopping.load()) break;
        auto& s = *item;
        unsigned ready = 0;
        if (!s.api.on_frame || !s.flags.compare_exchange_strong(ready, InFrame)) continue;
        const US100PluginStateV1 snapshot = input;
        if (!stopping.load() && !Try([&] { s.api.on_frame(s.user, &snapshot); }))
            s.flags.fetch_or(FailedFrame);
        s.flags.fetch_and(~InFrame);
    }
    gate.fetch_and(~InFrame);
}
inline void RequestStop() {
    Detail::stopping.store(true);
    Detail::gate.fetch_or(Detail::Closed);
}
inline void Stop() {
    using namespace Detail;
    RequestStop();
    if (worker.load() != GetCurrentThreadId() || workerBusy) return;
    workerBusy = true;
    while (gate.load() & InFrame) Sleep(1);
    for (auto i = slots.rbegin(); i != slots.rend(); ++i) Retire(**i, true);
    workerBusy = false;
}
} // namespace PluginHost
