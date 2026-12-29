#pragma once
// 100CN native extension ABI v1. Windows x64, default MSVC packing.
// A plugin exports exactly this C entry point, with no work in DllMain:
// US100_PLUGIN_EXPORT const US100PluginV1* __cdecl US100Plugin_Query(uint32_t abi);
// Return NULL for an unsupported ABI. Keep the descriptor and its strings static.
#include <windows.h>
#include <stdint.h>

#define US100_PLUGIN_ABI            1u
#define US100_PLUGIN_QUERY_NAME     "US100Plugin_Query"
#ifdef __cplusplus
#define US100_PLUGIN_EXPORT extern "C" __declspec(dllexport)
extern "C" {
#else
#define US100_PLUGIN_EXPORT __declspec(dllexport)
#endif

#define US100_PLUGIN_OK             0
#define US100_PLUGIN_E_ARG         -1
#define US100_PLUGIN_E_THREAD      -2
#define US100_PLUGIN_E_NOTREADY    -3
#define US100_PLUGIN_E_FAILED      -4
#define US100_PLUGIN_E_STOPPED     -5

#define US100_PLUGIN_FRAME_READY    1u
#define US100_PLUGIN_FOREGROUND     2u
#define US100_PLUGIN_CHARACTER      4u

#pragma pack(push, 8)
// A borrowed snapshot for this call alone. Copy values, never retain the pointer.
typedef struct US100PluginStateV1 {
    uint32_t size, flags;
    uint64_t frameIndex, tickMs;
    uint32_t character, reserved;
    HWND foreground;
} US100PluginStateV1;

// Valid from on_load through on_unload. Pass context unchanged to each service.
// Services are synchronous and worker-only. No calls from on_frame, DllMain,
// plugin-created threads or timers. UTF-8 log text is one line, <= 512 bytes.
typedef struct US100PluginHostV1 {
    uint32_t size, apiVersion;
    void* context;
    const wchar_t* pluginPath;
    int32_t (__cdecl *log)(void* context, const char* text);
    // on_tick only. UTF-8 JSON <= 65535 bytes. Supply a writable reply buffer.
    // A zero return means transport success. Validate the reply separately.
    int32_t (__cdecl *request)(void* context, const char* json, char* reply, uint32_t bytes);
    // on_tick only, with FRAME_READY and CHARACTER. UTF-16, 1..120 code units.
    // Success means queued for that character. A scene change can discard it.
    int32_t (__cdecl *notice)(void* context, const wchar_t* text);
} US100PluginHostV1;

typedef struct US100PluginV1 {
    uint32_t size, apiVersion;
    const char* id;       // 1..63 ASCII, [A-Za-z0-9][A-Za-z0-9._-]*, case-insensitive
    const char* name;     // 1..127 UTF-8 bytes
    const char* version;  // 1..63 UTF-8 bytes
    // Optional. Return 0 to activate. Clean up on failure, no unload follows.
    // *user starts as NULL and is passed back to the remaining callbacks.
    int32_t (__cdecl *on_load)(const US100PluginHostV1* host, void** user);
    // At least one of these two callbacks is required. They can run concurrently.
    void (__cdecl *on_tick)(void* user, const US100PluginStateV1* state);
    // Game thread: bounded work only, no I/O, blocking, or calls to host services.
    void (__cdecl *on_frame)(void* user, const US100PluginStateV1* state);
    // Optional worker cleanup after an orderly stop or a callback failure.
    // No more ticks or frames. Process termination need not deliver this call.
    void (__cdecl *on_unload)(void* user);
} US100PluginV1;
typedef const US100PluginV1* (__cdecl *US100PluginQueryFn)(uint32_t apiVersion);
#pragma pack(pop)

#ifdef __cplusplus
}
static_assert(sizeof(void*) == 8 && sizeof(US100PluginStateV1) == 40 &&
              sizeof(US100PluginHostV1) == 48 && sizeof(US100PluginV1) == 64,
              "100CN plugins require the Windows x64 ABI");
#endif
