#pragma once
// Custom non-zooming story cinematic & scripted camera-pan detection for 38.9.12.0.
// Prevents WideTown::Framing 32ms camera tug-of-war (-85 <-> 0) and right-edge
// void during zoom==1.0f .cmt cutscenes, op191 cinematic modes, and foreign pans.
#include "wide_town.h"

namespace WideCinematic {
using namespace WideView;

inline constexpr uint64_t HoldTailMs = 750;

// Mirrors CCinematicMgr::IsTopMode(mgr, mode) at 0x142C70600 (singleton RVA 0x08D6C1B0).
// 0x142C707B0 does not clear byte[mgr+0] when disabling one mode, so always scan mgr[1..8].
inline int TopCinematicMgrMode(uintptr_t mgr) {
    // The client scans the mode bytes directly, even after a partial reset.
    if (!mgr) return -1;
    for (int i = 0; i < 8; ++i) {
        if (At<uint8_t>(mgr, 1 + i) != 0) return i;
    }
    return -1;
}

// Mirrors CCinematic::IsPlaying at 0x141B24B40 / 0x141B25280 (singleton RVA 0x08D54F68),
// CRoom::IsCinematicCamera at 0x142A895D0 (room+0x2C54), and CRoom::IsInCinematicMode
// at 0x142A895E0 (room+0x1DC0, layout+0x1B85, and CCinematicMgr modes 1/2/3/4/6/7).
inline bool NativeStoryActive(uintptr_t image, uintptr_t room, uintptr_t layout) {
    if (!image || !room) return false;
    if (const auto cin = At<uintptr_t>(image, 0x08D54F68)) {
        if (const auto clip = At<uintptr_t>(cin, 0x40)) {
            if (At<uint8_t>(clip, 0x6D) == 0) return true;
        }
    }
    if (At<uint8_t>(room, 0x2C54) != 0) return true;
    if (const auto seq = At<uintptr_t>(room, 0x1DC0)) {
        if (At<uint8_t>(seq, 0) != 0 && At<int>(seq, 4) != 5) return true;
    }
    if (layout && At<uint8_t>(layout, 0x1B85) != 0) return true;
    const auto mgr = At<uintptr_t>(image, 0x08D6C1B0);
    const int mode = TopCinematicMgrMode(mgr);
    if (mode == 2 || mode == 3 || mode == 4 || mode == 7) return true;
    if (mode == 1) {
        if (const auto sub = At<uintptr_t>(room, 0x1DE0)) {
            if (At<uint8_t>(sub, 1) != 0) return true;
        }
    } else if (mode == 6) {
        if (At<uint8_t>(mgr, 0xA4) == 0) return true;
    }
    return false;
}

enum class PanKind { None, LocalActor, ForeignScript };

// Inspects g_CameraActions (RVA 0x08D41730, RB-tree head at +0x48) for an active
// pan node (+0xAD != 0 && +0xAC == 0, matching 0x140B94600) targeting camera `index`.
inline PanKind InspectCameraPan(uintptr_t image, unsigned index) {
    if (!image || index >= 64) return PanKind::None;
    const auto actions = At<uintptr_t>(image, 0x08D41730);
    if (!actions) return PanKind::None;
    const auto head = At<uintptr_t>(actions, 0x48);
    if (!head || !At<uint8_t>(head, 0x19)) return PanKind::None;
    auto actor = At<uintptr_t>(image, 0x0903EF70);
    if (!actor) actor = At<uintptr_t>(image, 0x0903EF20);
    uintptr_t stack[32]{At<uintptr_t>(head, 8)};
    unsigned count = 1;
    bool sawLocal = false;
    for (unsigned visited = 0; count && visited < 64; ++visited) {
        const auto node = stack[--count];
        if (!node || node == head || At<uint8_t>(node, 0x19)) continue;
        if (At<uint8_t>(node, 0xAD) != 0 && At<uint8_t>(node, 0xAC) == 0) {
            const int target = At<int>(node, 0xF0);
            if (target == static_cast<int>(index) || (target == -1 && index == 0)) {
                const bool localOwned = actor && At<uintptr_t>(node, 0x30) == actor &&
                    At<uintptr_t>(node, 0x28) != 0;
                if (!localOwned) return PanKind::ForeignScript;
                sawLocal = true;
            }
        }
        if (count > 30) break;
        const auto left = At<uintptr_t>(node), right = At<uintptr_t>(node, 0x10);
        if (left && left != head) stack[count++] = left;
        if (right && right != head) stack[count++] = right;
    }
    return sawLocal ? PanKind::LocalActor : PanKind::None;
}

struct ProbeResult {
    bool storyScripted;
    bool localPan;
};

inline ProbeResult Probe(uintptr_t image, unsigned index, uintptr_t room, uintptr_t layout) {
    ProbeResult out{false, false};
#if defined(_MSC_VER) && defined(_WIN32)
    __try {
#endif
        if (NativeStoryActive(image, room, layout)) {
            out.storyScripted = true;
        } else {
            const PanKind pan = InspectCameraPan(image, index);
            if (pan == PanKind::ForeignScript) out.storyScripted = true;
            else if (pan == PanKind::LocalActor) out.localPan = true;
        }
#if defined(_MSC_VER) && defined(_WIN32)
    } __except (1) {
        out = {false, false};
    }
#endif
    return out;
}

struct Tracker {
    uintptr_t heldRoom = 0, heldLayout = 0;
    uint64_t holdUntil = 0;
    bool localPan = false;

    // Local skill zoom may coexist with a real clip or a transition between two clips.
    bool HasStoryCamera() const { return heldRoom != 0 && heldLayout != 0; }

    void Reset() {
        heldRoom = 0;
        heldLayout = 0;
        holdUntil = 0;
        localPan = false;
    }

    void Observe(uintptr_t image, unsigned index, bool managerBusy, View& v, uint64_t nowMs) {
        localPan = false;
        if (managerBusy || v.aspect == 0 || !v.room || !v.layout) {
            Reset();
            return;
        }
        if (v.room != heldRoom || v.layout != heldLayout) {
            heldRoom = 0;
            heldLayout = 0;
            holdUntil = 0;
        }
        const ProbeResult probe = Probe(image, index, v.room, v.layout);
        if (probe.storyScripted) {
            heldRoom = v.room;
            heldLayout = v.layout;
            holdUntil = nowMs + HoldTailMs;
            v.scripted = true;
            return;
        }
        if (holdUntil && v.room == heldRoom && v.layout == heldLayout && nowMs < holdUntil) {
            v.scripted = true;
            return;
        }
        heldRoom = 0;
        heldLayout = 0;
        holdUntil = 0;
        if (!v.scripted && probe.localPan) {
            localPan = true;
        }
    }

    // One-shot native layout bound restoration when a previously widened room enters
    // a scripted 850x600 sequence, leaving zero WideTown ownership during playback.
    template<class Engine>
    WideTown::Change Release(uintptr_t image, WideTown::Framing& framing, const View& liveDisplay,
                             const View& sample, const Controller& controller, Result result) {
        if (controller.disabled || !sample.scripted || !sample.Supported() ||
            !sample.room || !sample.camera || !sample.layout) return {};
        if ((result != Result::Changed && result != Result::None) ||
            liveDisplay.Current() != View::OriginalScene() || !liveDisplay.SameOutput(sample)) return {};
        // Resize can switch the active camera before the current frame returns.
        const auto manager = At<uintptr_t>(image, 0x08D60998);
        if (!manager || At<uint8_t>(manager, 0x30) || At<int>(manager, 0x34) != sample.aspect) return {};
        const auto index = At<unsigned>(manager, 0x44);
        const auto first = At<uintptr_t>(manager, 0x50), end = At<uintptr_t>(manager, 0x58);
        if (!first || end <= first || (end - first) % 8 || index >= 64 ||
            index >= (end - first) / 8 || At<uintptr_t>(first, index * 8) != sample.camera) return {};
        if (Engine::FindRoom(image, sample.camera) != sample.room ||
            At<uintptr_t>(sample.room, 0x2B88) != sample.layout) return {};
        const int key = WideTown::Framing::Key(image, sample);
        if (!key) return {};
        int low = 0, high = WideTown::ruleCount;
        while (low < high) {
            const int mid = low + (high - low) / 2;
            if (WideTown::rules[mid].key < key) low = mid + 1;
            else high = mid;
        }
        const auto now = WideTown::Bounds::Read(sample.layout);
        for (int i = low; i < WideTown::ruleCount && WideTown::rules[i].key == key; ++i) {
            if (WideTown::rules[i].width != sample.roomW) continue;
            auto& stamp = framing.saved[i];
            if (!stamp.Owns(sample.layout, now)) continue;
            const WideTown::Bounds before = stamp.before;
            const WideTown::Bounds after = stamp.after;
            const bool centered = after.useX && !before.useX;
            const bool changedY = after.useY != before.useY || after.wide9 != before.wide9 ||
                after.wide10 != before.wide10 || after.top != before.top || after.bottom != before.bottom;
            before.Write(sample.layout);
            if (!(WideTown::Bounds::Read(sample.layout) == before)) return {};
            stamp = {};
            framing.currentData = 0;
            framing.currentCamera = 0;
            framing.currentRule = -1;
            int x = At<int>(sample.camera), y = At<int>(sample.camera, 4);
            const int prevX = x, prevY = y;
            if (centered && x < 0)
                x = std::clamp(x, 0, (std::max)(0, sample.roomW - WideView::original));
            if (changedY) {
                const int end = Engine::VerticalLimit(image, sample.camera, sample.room);
                const int correction = !before.hasCorrection ? 0 :
                    (sample.aspect == 1 ? before.wide9 : before.wide10);
                const int top = (before.useY ? before.top + 40 : 0) + correction;
                y = std::clamp(y, (std::min)(end, top), end);
            }
            if (x != prevX || y != prevY)
                Engine::Position(image, sample.camera, x, y);
            return {WideTown::rules[i].Where(), x, y, true, WideTown::rules[i].key};
        }
        return {};
    }
};
} // namespace WideCinematic
