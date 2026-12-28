#pragma once
// Logical scene selection for 38.9.12.0. No graphics calls in this file.
// Included both by the V1 client module and by the isolated renderer tests.
#include <cstdint>
#include <cmath>
#include <climits>
#include <algorithm>
#include <string_view>
#include "wide_coverage.h"

namespace WideView {
enum class Option { Invalid, Original, Wide };

inline Option Parse(std::string_view bytes) {
    if (!bytes.empty() && bytes.back() == '\n') {
        bytes.remove_suffix(1);
        if (!bytes.empty() && bytes.back() == '\r') bytes.remove_suffix(1);
    }
    if (bytes == "WideMode=1") return Option::Wide;
    if (bytes == "WideMode=0") return Option::Original;
    return Option::Invalid;
}

constexpr int original = 850;
enum class Place { Other, Elven, Seria, Map };
struct View {
    int aspect, outputW, outputH, sceneW, sceneH, uiW, uiH;
    int roomW;
    uintptr_t room;
    Coverage art{};
    Place place = Place::Other;
    uintptr_t camera = 0, layout = 0;
    int rule = -1, topGap = 0;
    bool coveredLock = false;
    bool scripted = false;
    bool nativeZoom = false; // per-frame copy of the in-game preview, independent of script zoom
    // A script owns the camera. Use the unmodified wide scene, including
    // the original height when coming from a bottom-cropped room.
    static constexpr Size OriginalScene() { return {original,600}; }
    static constexpr int CenterX(int room,int ui) { return -(ui-room)/2; }
    Size Current() const { return {sceneW,sceneH}; }
    bool SameOutput(const View& v) const {
        return aspect == v.aspect && outputW == v.outputW && outputH == v.outputH &&
            uiW == v.uiW && uiH == v.uiH;
    }
    bool SameFrame(const View& v) const {
        return SameOutput(v) && Current()==v.Current() && roomW == v.roomW &&
            room == v.room && camera == v.camera && layout == v.layout &&
            place == v.place && rule==v.rule && scripted==v.scripted && nativeZoom==v.nativeZoom && Desired()==v.Desired();
    }
    bool Supported() const {
        const int basis = aspect == 1 ? 1067 : aspect == 2 ? 960 : 0;
        if (!basis || uiW != basis || uiH != 600 || sceneH<540 || sceneH>600 ||
            outputW < 800 || outputH < 450 || outputW > 16384 || outputH > 16384)
            return false;
        // Rounded display modes include 1366x768, 1700x956 and 1700x1062.
        const int denominator = aspect == 1 ? 9 : 10;
        const int error = outputW * denominator - outputH * 16;
        return error >= -3 * denominator && error <= 3 * denominator;
    }
    Size Desired() const {
        // The user selects a projection, not a maximum. All ordinary maps
        // share one MAIN size. Terrain limits affect the camera and artwork.
        if (scripted || nativeZoom) return OriginalScene();
        return {uiW,600};
    }
};

enum class Result { None, Changed, Restored, Failed, Superseded };
struct Controller {
    View pending{}, owned{};
    unsigned confirmations = 0;
    uint64_t lastFrame = 0, lastChange = 0, lastSample = 0;
    bool disabled = false;

    void Wait() { confirmations = 0; }

    // The host ticks at about 12 ms. Request the next distinct frame while
    // validating a transition. Inspect the room even at a steady resolution.
    unsigned SampleDelay(const View& v,bool town) const {
        if (disabled) return 100;
        if (confirmations && confirmations<3) return 12;
        if (town || v.scripted || owned.scripted) return 32;
        return 32;
    }

    // All reads and the whole transition take place between frames. Only
    // accept the native 850x600 or the last pair this instance actually set.
    template<class Renderer>
    Result Advance(Renderer& renderer, const View& v, uint64_t frame, uint64_t now) {
        if (disabled || frame == lastFrame) return Result::None;
        if (now - lastSample > 750) Wait();
        lastSample = now;
        lastFrame = frame;
        if (!v.Supported() || !v.room || v.roomW <= 0 || v.roomW > 1000000 ||
            (v.Current()!=Size{original,600} && (v.Current()!=owned.Current() || !v.SameOutput(owned))) ||
            (v.scripted && (!v.camera || !v.layout))) {
            Wait();
            return Result::None;
        }
        if (v.Current()==v.Desired()) {
            // Rooms can share a width. Keep the most recently recognized
            // owner for the next handoff, never claim a native resolution.
            if (v.Current()==owned.Current() && v.SameOutput(owned) &&
                (v.scripted || (v.rule>=0 && v.place!=Place::Other))) owned=v;
            Wait();
            return Result::None;
        }
        if (!confirmations || !v.SameFrame(pending)) {
            pending = v;
            confirmations = 1;
            return Result::None;
        }
        if (confirmations < 3) ++confirmations;
        const auto target = v.Desired();
        // Ordinary room changes never shrink MAIN. Preserve the script
        // handoff and the display/device transition debounce.
        const bool handoff = owned.rule >= 0 && v.rule >= 0 && owned.rule != v.rule &&
            v.place != Place::Other && owned.place != Place::Other && v.SameOutput(owned) &&
            (v.room != owned.room || v.layout != owned.layout);
        const bool sceneChange = owned.scripted!=v.scripted && v.SameOutput(owned) &&
            (v.scripted || (v.camera && v.layout && v.place!=Place::Other && v.rule>=0));
        // Switching the user's projection does not require changing rooms. Retain
        // debounce on device transitions. Coalesce fast clicks before reallocating.
        const bool toggle = !v.scripted && v.SameOutput(owned) && owned.nativeZoom!=v.nativeZoom;
        const unsigned delay=toggle?70u:(handoff || sceneChange ? 150u : 1200u);
        if (confirmations < ((toggle || v.scripted) ? 2u : 3u) ||
            (lastChange && now-lastChange<delay)) return Result::None;
        if (!renderer.Ready(v)) { Wait(); return Result::None; }
        Wait();
        lastChange = now;
        if (renderer.Resize(v, target)) {
            owned = v;
            owned.sceneW = target.w;
            owned.sceneH = target.h;
            return Result::Changed;
        }
        // Device recovery can dispatch a new resolution change. Never undo
        // that change or retry the same unsuccessful transition every frame.
        disabled = true;
        if (!renderer.StillOurs(v, target)) return Result::Superseded;
        return renderer.Resize(v, v.Current()) ? Result::Restored : Result::Failed;
    }
};
} // namespace WideView
