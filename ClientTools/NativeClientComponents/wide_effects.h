#pragma once
// 38.9.12.0, MAIN pass only. All positions below are in 600-high scene units.
// A sprite or a colour fill is four XYZRHW / diffuse / UV vertices.
// Keep the vertex order, Z, colour, alpha and UVs (including reversed UVs).
namespace WideEffects {
using namespace WideView;

struct Vertex { float x,y,z,rhw; DWORD colour; float u,v; };
struct Quad { Vertex p[4]; };
static_assert(sizeof(Quad)==0x70 && offsetof(Vertex,u)==20);
inline constexpr Size backgrounds[]={
#include "wide_backdrops.inc"
};
enum class Layer { Other, Plate, Shade, MoonSky, Side, Sequence };
struct Bounds { float left,top,right,bottom; };
struct Plan {
    Layer layer=Layer::Other;
    float left=0,right=0;
    float origin=0;
    void Apply(const Quad& from,Quad& out) const {
        if (layer==Layer::Other) return;
        for (int i=0;i<4;++i)
            out.p[i].x=(from.p[i].x<origin ? left : right)-0.5f;
    }
};
inline bool Near(float a,float b,float eps=1.3f) { return std::fabs(a-b)<=eps; }
inline bool Rectangle(const Quad& q,Bounds& box) {
    float x0=q.p[0].x,y0=q.p[0].y,x1=x0,y1=y0;
    for (const auto& v:q.p) {
        if (!(v.x>=-4096 && v.x<=4096 && v.y>=-4096 && v.y<=4096 &&
            v.rhw==1.f && v.z==q.p[0].z)) return false;
        x0=(std::min)(x0,v.x);x1=(std::max)(x1,v.x);
        y0=(std::min)(y0,v.y);y1=(std::max)(y1,v.y);
    }
    if (x1-x0<345 || y1-y0<58) return false;
    unsigned corners=0;
    for (const auto& v:q.p) {
        if ((v.x!=x0 && v.x!=x1) || (v.y!=y0 && v.y!=y1)) return false;
        corners|=1u<<((v.x==x1)+2*(v.y==y1));
    }
    box={x0+.5f,y0+.5f,x1+.5f,y1+.5f};
    return corners==15;
}
bool PlateSize(float w,float h) {
    if (w<780 || w>1068 || h<530) return false;
    for (auto s:backgrounds) {
        if (s.w>w+1.4f) break;
        if (Near(w,float(s.w)) && Near(h,float(s.h))) return true;
    }
    // Horizontal sweeps and full-bleed variants on the same logical canvases.
    if (h>=590 && h<=820) {
        for (int span:{800,850,890,900,930,950,960,1000,1024,1050})
            if (Near(w,float(span))) return true;
    }
    return false;
}
#include "wide_sequences.h"

// The square NeverMore additive plate shares its bounds with the tinted
// Circle used by FinaleOfTheQueen. BGA rocks also have near-size smoke
// sprites. Require a local camera sample and the original untinted diffuse.
inline Plan UntintedArt(const Quad& q,const Bounds& b,float limit,float zoom) {
    if (!(zoom>=.06f && zoom<=8.f) || b.bottom<0 || b.top>600) return {};
    const float center=limit*.5f,mid=(b.left+b.right)*.5f;
    const float w=b.right-b.left,h=b.bottom-b.top,drift=std::fabs(mid-center);
    const float outer=drift+w*.5f,inner=drift-w*.5f;
    // A completed plate or panel must remain unchanged on a second pass.
    if (inner<=-center || w<345 || h<85 || q.p[0].colour!=0xffffffffu) return {};
    for (const auto& v:q.p) if (v.colour!=0xffffffffu) return {};
    // Local-only plates: compare with the measured camera scale, never
    // with the final size of a different zoomed sprite. The NeverMore
    // square shares its geometry with a coloured Circle. Keep both gates.
    if (w>=700 && inner<=-195.f && drift<=w*.25f && !Sequence::GroundGrid(w,h) &&
        Sequence::Footprint(Sequence::localScenes,w,h,drift,zoom,1.28f,.55f)) {
        const float k=(std::max)((limit+6.f)/850.f,(center+1.f)/(-inner));
        return {Layer::Sequence,center+(b.left-center)*k,center+(b.right-center)*k,mid-.5f};
    }
    if (outer>=center || drift<=w*.25f || inner < -114.f || inner>36.f) return {};
    // HuntingOfRedMoonAttack1Cover 13,14,15. Measure both signed endpoints
    // from the camera axis. The inner edge of panel 14 crosses that axis.
    struct Ridge { float inner,outer,height,rates[25]; };
    static constexpr Ridge ridges[]={
        {0.f,518.f,553.f,{ // BGA[6]
            1.0000f,1.0024f,1.0046f,1.0074f,1.0096f,
            1.0124f,1.0147f,1.0174f,1.0197f,1.0224f,
            1.0247f,1.0274f,1.0298f,1.0324f,1.0348f,
            1.0374f,1.0398f,1.0424f,1.0448f,1.0470f,
            1.0499f,1.0520f,1.0549f,1.0571f,1.0599f,
        }},
        {-104.f,549.f,552.f,{ // BGA[7]
            1.0000f,1.0032f,1.0066f,1.0096f,1.0132f,
            1.0166f,1.0197f,1.0233f,1.0266f,1.0298f,
            1.0333f,1.0362f,1.0398f,1.0433f,1.0463f,
            1.0499f,1.0533f,1.0563f,1.0599f,1.0633f,
            1.0664f,1.0700f,1.0733f,1.0765f,1.0800f,
        }},
        {31.f,499.f,584.f,{ // BGA[8]
            1.0000f,1.0039f,1.0082f,1.0125f,1.0166f,
            1.0204f,1.0247f,1.0290f,1.0333f,1.0375f,
            1.0413f,1.0456f,1.0499f,1.0541f,1.0583f,
            1.0625f,1.0664f,1.0707f,1.0750f,1.0791f,
            1.0829f,1.0872f,1.0915f,1.0958f,1.1000f,
        }},
    };
    for (const auto& r:ridges) {
        const float end=r.outer*zoom;
        if (outer<end-.55f || outer>r.rates[24]*end+.55f ||
            !Near(inner,outer*r.inner/r.outer,.72f)) continue;
        for (float rate:r.rates) {
            const float scale=rate*zoom;
            if (!Near(outer,r.outer*scale,.55f) || !Near(inner,r.inner*scale,.55f) ||
                !Near(h,r.height*scale,1.05f)) continue;
            if (mid<center) return {Layer::Sequence,-1.f,b.right,mid-.5f};
            return {Layer::Sequence,b.left,limit+1.f,mid-.5f};
        }
    }
    return {};
}

// At a particular projection, GX Stardust BG[2] and the unscaled
// Nevermore AddSmashB05[1] round to the same bounds. Only the local
// mechanic's three measured projections may resolve a foreground tie.
inline bool StardustProjection(float w,float h,float drift,float zoom) {
    if (!(zoom>0.f && zoom<1.f) || !Near(w,874.3266f,1.4f) ||
        !Near(h,490.7307f,1.4f) || !Near(drift,16.8952f,1.15f)) return false;
    // 1280x720 with x=-615, rates .8, .8999 and 2.0.
    for (float rate:{.8f,.8999f,2.f}) {
        const float k=rate*zoom;
        if (Near(w,1280.f*k,1.001f) && Near(h,720.f*k,1.001f) &&
            Near(drift,25.f*k,1.001f)) return true;
    }
    return false;
}
// FinaleOfTheQueen Start_53 and StartAir_53 share the same local impact
// ring. GroundEffectA[2] is one pixel shorter than a gunner's actual sky.
// Keep these signatures out of the global subject table.
inline bool GrapplerRing(const Quad& q,float w,float h,float drift,float zoom) {
    if (!(zoom>=.06f && zoom<=8.f) || w<700 || drift>14.f) return false;
    // A camera-independent Stage[5] can coincide with projected ring[11].
    if (Near(w,1009.8f,1.7f) && Near(h,333.3f,1.7f)) return false;
    for (const auto& v:q.p) if (v.colour!=0xffffffffu) return false;
    // Half-pixel width, height and absolute axis offset, sorted by width.
    // Original frame order here: 2, 3, 4, 10, 11, 5, 8, 9, 6, 7.
    static constexpr Sequence::Trace rings[]={
        {1748,652,2},{1960,764,24},{2032,744,0},{2048,816,12},{2072,684,8},
        {2104,764,4},{2116,688,2},{2124,740,2},{2132,724,2},{2196,740,2}
    };
    return Sequence::Footprint(rings,w,h,drift,zoom,1.001f,.501f);
}
Plan Fit(const Quad& q,int width,bool solid,bool moon=false,float zoom=0.f,
         bool stardust=false,bool grappler=false) {
    if (width!=1067 && width!=960) return {};
    Bounds b{};
    if (!Rectangle(q,b)) return {};
    const float w=b.right-b.left,h=b.bottom-b.top,mid=(b.left+b.right)*.5f;
    const float limit=float(width),center=limit*.5f;
    const bool tall=b.top<=6 && b.bottom>=594;
    const bool centered=Near(mid,center,5.f);
    const bool edge=Near(b.left,0,2) || Near(b.right,limit,2);
    const bool full=b.left<=0 && b.right>=limit;
    const bool cut=tall && ((Near(b.right,890,2.f) && b.left<=2) ||
        (Near(limit-b.left,890,2.f) && b.right>=limit-2));
    if (solid) {
        // The colour pass can start off-screen. Extend only missing edges.
        const bool translated=zoom>0.f && Near(mid,center,80) &&
            (Near(w,800) || Near(w,850) || Near(w,890) || Near(w,950));
        if (full || !tall || w<780 || !(edge || centered || cut || translated ||
            (b.left<=0 && b.right>=799) || (b.right>=limit && b.left<=limit-799))) return {};
        if (!(q.p[0].colour>>24) && !(q.p[1].colour>>24) &&
            !(q.p[2].colour>>24) && !(q.p[3].colour>>24)) return {};
        return {Layer::Shade,(std::min)(0.f,b.left),(std::max)(limit,b.right),mid-.5f};
    }
    // Cropped water may be queued before its sky in the same batch.
    // Let only the sky-aware pass handle it, even at a common aspect ratio.
    const bool water=centered && ((Near(w,988) && (Near(h,237) || (h>=134 && h<=154))) ||
        (Near(w,982) && h>=267 && h<=279));
    if (water && !moon) return {};
    if (moon) {
        // The moon is a separate 358 x 342 layer. Its left/right clouds and
        // cropped water frames use the same axis as the 475 x 2 sky.
        const bool side=w>=350 && w<=469 && h>=375 && h<=492 &&
            (Near(center-b.left,483,4.f) || Near(b.right-center,472,4.f) ||
             Near(b.right-center,483,4.f) || Near(center-b.left,472,4.f));
        if (side || water) {
            // These panels are trimmed asymmetrically. Keep the original
            // 850-unit crop of the sky (including its baked edge fade) and
            // extend each cloud using its own outer edge, away from the moon.
            const float outer=(std::max)(center-b.left,b.right-center);
            const float k=side ? (std::max)(limit/850.f,(center+50.f)/outer) : limit/850.f;
            return {Layer::Side,center+(b.left-center)*k,center+(b.right-center)*k,mid-.5f};
        }
    }
    if (grappler && !full && GrapplerRing(q,w,h,std::fabs(mid-center),zoom)) return {};
    if (Sequence::Subject(w,h,std::fabs(mid-center),zoom)) {
        if (stardust && StardustProjection(w,h,std::fabs(mid-center),zoom))
            return Sequence::Authored(b,limit,zoom);
        return {};
    }
    if (!full) {
        const auto special=UntintedArt(q,b,limit,zoom);
        if (special.layer!=Layer::Other) return special;
    }
    // Matching screen halves meet at the original centre. Extend only
    // their outside edge, even if an animation submits each in a separate batch.
    if (tall && w>=395 && w<=525 && (Near(b.right,center,1.6f) || Near(b.left,center,1.6f)) &&
        PlateSize(w*2,h)) {
        if (Near(b.right,center,1.6f) && b.left>0) return {Layer::Side,-1.f,b.right,mid-.5f};
        if (Near(b.left,center,1.6f) && b.right<limit) return {Layer::Side,b.left,limit+1,mid-.5f};
    }
    // Keep the existing sky, water and edge rules as the first choice.
    // Trimmed or camera-scaled layers can lack a full 600-unit silhouette.
    if (full) return {};
    if (h<530 || w<780) return Sequence::Expand(b,limit,zoom);
    const bool sky=Near(w,950) && Near(h,700) && centered;
    if (!cut && !(PlateSize(w,h) && (centered || (tall && edge) ||
        (Near(mid,center,14) && tall && w>=895)))) return Sequence::Expand(b,limit,zoom);
    if (!cut && (b.top>48 || b.bottom<552)) return Sequence::Expand(b,limit,zoom);
    if (sky || (Near(w,950) && Near(h,676) && centered)) {
        const float k=limit/850.f;
        return {sky?Layer::MoonSky:Layer::Plate,center+(b.left-center)*k,
            center+(b.right-center)*k,mid-.5f};
    }
    // Preserve translated frames. Only the two x positions are changed.
    const float l=(std::min)(-1.f,b.left),r=(std::max)(limit+1,b.right);
    return {Layer::Plate,l,r,mid-.5f};
}

// The game retains one dynamic sprite buffer. Use that object's COM
// interface only, never change a shared method table or executable bytes.
// A reset drops the binding before Release. No device/resource refs are held.
using VB=IDirect3DVertexBuffer9;
using LockFn=HRESULT(STDMETHODCALLTYPE*)(VB*,UINT,UINT,void**,DWORD);
using UnlockFn=HRESULT(STDMETHODCALLTYPE*)(VB*);
using ReleaseFn=ULONG(STDMETHODCALLTYPE*)(VB*);
constexpr uintptr_t stream=0x09AE3560,device=0x0915C168;
constexpr UINT capacity=50000*sizeof(Quad);
constexpr uintptr_t batch=0x04AEEB7D,sprite=0x04AE9CFE,fill=0x04AF022B;
struct Binding {
    void** original=nullptr;
    void* entries[14]{};
    uintptr_t image=0;
    DWORD owner=0;
    int width=0;
    uintptr_t active=0;
    // Poll owns the output size. Submit owns the per-render-frame zoom.
    // Keep the camera value only as an identity until the current manager
    // confirms it. Never dereference a retained room/layout during upload.
    struct Sample {
        HWND window=nullptr;
        uintptr_t camera=0;
        uint64_t armed=0,frame=0;
        bool sampled=false;
        float zoom=0.f;
        bool stardust=false;
        bool grappler=false;
    } sample{};
    uint64_t lastSky=0;
    bool hasSky=false;
    // A sky may precede its clouds by one frame, but never by a room change.
    // These are identity tokens only. No old scene object is dereferenced.
    uint32_t skyCharacter=0;
    int skyKey=0;
    uintptr_t skyRoom=0,skyLayout=0;
    struct Transfer {
        uintptr_t source=0;
        Quad* mapped=nullptr;
        UINT offset=0,bytes=0;
        Quad single{};
    } transfer{};
};
Binding bind{};
volatile LONG reports=0;
enum : LONG { Bound=1, PatchedSky=2, PatchedShade=4, PatchedSides=8, Paused=16, PatchedSequence=32, PatchedMotion=64 };
inline void Mark(LONG flag) {
    if (!(reports&flag)) InterlockedOr(&reports,flag);
}
inline bool Supported(UINT size,DWORD usage,DWORD fvf) {
    return size==capacity && usage==(D3DUSAGE_DYNAMIC|D3DUSAGE_WRITEONLY) &&
        fvf==(D3DFVF_XYZRHW|D3DFVF_DIFFUSE|D3DFVF_TEX1);
}
inline bool Eligible(const View& v,bool owned,int key) {
    return owned && key>0 && !v.nativeZoom && !v.scripted && v.Supported() &&
        v.Current()==v.Desired() && v.room && v.camera && v.layout;
}

// Keep an already widened MAIN only while this character owns this room's
// camera action. Map/cutscene zoom, a stale scene or a foreign action is
// still handled by the original scripted handoff in View::Desired().
namespace Motion {
struct Room {
    uintptr_t active=0,room=0,layout=0;
    int key=0;
    uint32_t character=0;
    uint64_t localTick=0,gapTick=0;
};
Room confirmed{};
inline bool Same(const View& v,const View& owned,const Room& ref,
                 uintptr_t active,int key,uint32_t character) {
    return key>0 && key==ref.key && active && active==ref.active &&
        character && character==ref.character && v.room && v.room==ref.room &&
        v.layout && v.layout==ref.layout && v.camera && v.roomW>0 && v.roomW<=1000000 &&
        !v.nativeZoom && v.Supported() && v.Current()==Size{v.uiW,600} &&
        v.SameOutput(owned) && v.Current()==owned.Current() && !owned.nativeZoom;
}
// 38.9.12.0, read-only. 03A3030E -> 00B953C0 steps the action tree.
// 00B91B29 filters the owner via 03A779A0. 00B94D87 / 021E6A30
// select the zoom channel and target index. Never call an actor vtable.
bool Owner(uintptr_t head,uintptr_t actor,int index,bool zooming) {
    if (!actor || !head || !At<BYTE>(head,0x19)) return false;
    uintptr_t stack[32]{At<uintptr_t>(head,8)};
    unsigned count=1;
    for (unsigned visited=0;count && visited<64;++visited) {
        const auto node=stack[--count];
        if (!node || node==head || At<BYTE>(node,0x19)) continue;
        if (At<uintptr_t>(node,0x30)==actor && At<uintptr_t>(node,0x28)) {
            const int target=At<int>(node,0xF0);
            if (At<BYTE>(node,0xD5) && (target==-1 || target==index)) return true;
            if (!zooming && At<BYTE>(node,0xAD)) {
                // 00B96406 selects +F0 for pan too. +EC is the old camera,
                // restored at 00B917F8. 021E7BC0 treats -1 as the default.
                if (target==index || (target==-1 && index==0)) return true;
            }
        }
        if (count>30) return false;
        const auto left=At<uintptr_t>(node),right=At<uintptr_t>(node,0x10);
        if (left && left!=head) stack[count++]=left;
        if (right && right!=head) stack[count++]=right;
    }
    return false;
}
// Same-build class record used by 0335A664..0335A68E (C778).
// Confirm both accessors without calling them. An unrecognised type or
// missing record must leave the foreground priority and zoom untouched.
enum class LocalRole { Other, Mechanic, Grappler };
LocalRole ReadLocalRole(uintptr_t image,uintptr_t actor) {
    __try {
        const auto table=At<uintptr_t>(actor);
        if (!table || At<uintptr_t>(table,0xFA0)!=image+0x038928A0 ||
            At<uintptr_t>(table,0x19B0)!=image+0x0388BD80) return LocalRole::Other;
        const int job=At<int>(actor,0x5880),branch=At<int>(actor,0x588C);
        if (job==5 && branch==3) return LocalRole::Mechanic;
        if (job==1 && branch==4) return LocalRole::Grappler;
        return LocalRole::Other;
    } __except(EXCEPTION_EXECUTE_HANDLER) { return LocalRole::Other; }
}
inline bool LocalMechanic(uintptr_t image,uintptr_t actor) {
    return ReadLocalRole(image,actor)==LocalRole::Mechanic;
}
// Zero means "unconfirmed", including ordinary scripts. This lookup is
// optional, so an unreadable action must not disable the view controller.
float CameraZoom(uintptr_t image,uintptr_t camera,const bool* expectedScripted,
                 bool* stardust=nullptr,bool* grappler=nullptr) {
    if (stardust) *stardust=false;
    if (grappler) *grappler=false;
    __try {
        if (!image || !camera || !confirmed.active ||
            At<uintptr_t>(image,0x08D91C50)!=confirmed.active) return 0.f;
        const auto game=At<uintptr_t>(image,0x08D91BB8);
        const auto cams=At<uintptr_t>(image,0x08D60998);
        const auto actions=At<uintptr_t>(image,0x08D41730);
        if (!game || !cams || !actions || At<BYTE>(cams,0x30)) return 0;
        const auto transition=At<uintptr_t>(game,0x138);
        if (transition) {
            const int next=At<int>(transition,0x85C);
            if (next < -1 || next>36 ||
                (next>=0 && At<uintptr_t>(game,0x128+8*next)!=confirmed.active)) return 0;
        }
        const int index=At<int>(cams,0x44);
        const auto first=At<uintptr_t>(cams,0x50),last=At<uintptr_t>(cams,0x58);
        if (index<0 || index>=64 || !first || last<=first || (last-first)%8 ||
            uintptr_t(index)>=(last-first)/8 || At<uintptr_t>(first,8*index)!=camera) return 0;
        auto actor=At<uintptr_t>(image,0x0903EF70);
        if (!actor) actor=At<uintptr_t>(image,0x0903EF20);
        const float zoom=At<float>(camera,0x120);
        if (!std::isfinite(zoom) || zoom<=0.f) return 0.f;
        const bool scripted=zoom!=1.f;
        if (expectedScripted && *expectedScripted!=scripted) return 0.f;
        if (!Owner(At<uintptr_t>(actions,0x48),actor,index,scripted)) return 0.f;
        if (grappler || (stardust && zoom<1.f)) {
            const auto role=ReadLocalRole(image,actor);
            if (stardust) *stardust=zoom<1.f && role==LocalRole::Mechanic;
            if (grappler) *grappler=role==LocalRole::Grappler;
        }
        return zoom;
    } __except(EXCEPTION_EXECUTE_HANDLER) { return 0.f; }
}
float Local(uintptr_t image,const View& v,const View& owned,int key,uint32_t character) {
    __try {
        if (!image || !Same(v,owned,confirmed,At<uintptr_t>(image,0x08D91C50),key,character)) return 0;
        return CameraZoom(image,v.camera,&v.scripted);
    } __except(EXCEPTION_EXECUTE_HANDLER) { return 0.f; }
}
// The host samples rooms roughly every 12-32 ms. Several draws can occur
// between two samples. Reject expired/focus-lost snapshots until a new Sync.
inline constexpr uint64_t maxDrawAgeMs=80;
struct Desktop {
    uint64_t Now() const { return GetTickCount64(); }
    bool Foreground(HWND window) const {
        return GetForegroundWindow()==window && !IsIconic(window);
    }
};
template<class Gate>
float DrawZoom(const Us100ClientObjects& now,const Gate& allowed) {
    auto& s=bind.sample;
    if (!s.window || !s.camera) return 0.f;
    if (!now.charId || now.charId!=confirmed.character || confirmed.key<=0 ||
        !confirmed.room || !confirmed.layout || confirmed.active!=bind.active) {
        s={};
        return 0.f;
    }
    if (s.sampled && s.frame==now.frameIndex) return s.zoom;
    if (allowed.Now()-s.armed>maxDrawAgeMs || !allowed.Foreground(s.window)) {
        s={};
        return 0.f;
    }
    s.sampled=true;
    s.frame=now.frameIndex;
    // Only inspect the current manager and owner tree once per distinct
    // frame. A previous actor's zoom is never a fallback on lookup failure.
    s.zoom=CameraZoom(bind.image,s.camera,nullptr,&s.stardust,&s.grappler);
    return s.zoom;
}
// 00B95F67 can clear both ownership flags before 00B9676D starts
// the next local zoom. Allow a single unconfirmed observation between
// shots. This does not keep drawing or cancel the first script sample.
// A second negative sample takes the normal handoff, even if very close.
inline constexpr uint64_t handoffMs=80;
bool Gap(uintptr_t image,const View& v,const Controller& state,int key,uint32_t character,uint64_t now) {
    if (!image || !now || state.disabled || !v.scripted || v.nativeZoom ||
        state.confirmations!=1 || !confirmed.localTick || confirmed.gapTick ||
        now-confirmed.localTick>handoffMs || !v.SameFrame(state.pending) ||
        !Same(v,state.owned,confirmed,At<uintptr_t>(image,0x08D91C50),key,character)) return false;
    confirmed.gapTick=now;
    return true;
}
bool Keep(uintptr_t image,const View& v,Controller& state,int key,uint32_t character,
          float& scale,uint64_t now=GetTickCount64()) {
    scale=0.f;
    if (state.disabled || !v.scripted || v.nativeZoom || key<=0 ||
        (confirmed.gapTick && now-confirmed.localTick>handoffMs)) return false;
    scale=Local(image,v,state.owned,key,character);
    if (!(scale>0.f)) return false;
    confirmed.localTick=now;confirmed.gapTick=0;
    state.Wait();
    return true;
}
} // namespace Motion
inline bool Range(uintptr_t site,UINT offset,UINT size,DWORD flags) {
    if (offset>=capacity || size>capacity-offset ||
        (flags!=D3DLOCK_DISCARD && flags!=D3DLOCK_NOOVERWRITE)) return false;
    if (site==fill) return !offset && size==56 && flags==D3DLOCK_DISCARD;
    return !(offset%sizeof(Quad)) && size && !(size%sizeof(Quad)) &&
        (site==batch || (site==sprite && size==sizeof(Quad)));
}
inline bool Pair(uintptr_t start,uintptr_t end) {
    return (start==fill && end==0x04AF04CE) || (start==sprite && end==0x04AE9F3D) ||
        (start==batch && end==0x04AEEBBF);
}
bool Main(uintptr_t image,IDirect3DDevice9* d,int width,uintptr_t active) {
    if (!d || (width!=1067 && width!=960) || !active ||
        active!=At<uintptr_t>(image,0x08D91C50) ||
        At<int>(image,0x08AAAEC0)!=width || At<int>(image,0x08AAAEC4)!=600 ||
        At<int>(image,0x08AAAEC8)!=width || At<int>(image,0x08AAAECC)!=600 ||
        At<int>(image,0x09C438B8)!=(width==1067?1:2)) return false;
    const auto renderer=At<uintptr_t>(image,0x0915C7B8);
    if (!renderer) return false;
    const auto tree=At<uintptr_t>(renderer,0x140);
    const auto target=Existing(tree,1);
    if (!target) return false;
    auto main=At<IDirect3DSurface9*>(target);
    IDirect3DSurface9* current=nullptr;
    if (!main || FAILED(d->GetRenderTarget(0,&current)) || !current) return false;
    const bool use=current==main;
    current->Release();
    return use;
}
struct Pass {
    int width;
    bool solid,moon,seenSky=false;
    float zoom=0.f;
    bool stardust=false;
    bool grappler=false;
    // The sky and secondary layers may be submitted together, in either order.
    // A second pass is only necessary for a batch containing a matching sky.
    template<class Check> LONG Adapt(const Quad* src,Quad* dst,UINT n,Check accept) {
        LONG flags=0;
        bool verified=false;
        UINT skyAt=0;
        for (UINT i=0;i<n;++i) {
            auto plan=Fit(src[i],width,solid,moon,zoom,stardust,grappler);
            if (plan.layer==Layer::Other) continue;
            if (!verified && !accept()) return 0;
            verified=true;
            if (plan.layer==Layer::MoonSky) { seenSky=true; if (!moon) { moon=true;skyAt=i; } }
            plan.Apply(src[i],dst[i]);
            flags|=plan.layer==Layer::Sequence ? PatchedSequence :
                plan.layer==Layer::Shade ? PatchedShade :
                plan.layer==Layer::Side ? PatchedSides : PatchedSky;
        }
        for (UINT i=0;i<skyAt;++i) {
            const auto plan=Fit(src[i],width,false,true,zoom,false,grappler);
            if (plan.layer==Layer::Side) { plan.Apply(src[i],dst[i]); flags|=PatchedSides; }
        }
        return flags;
    }
};
template<class Gate>
void Submit(const Binding::Transfer& t,const Gate& allowed) {
    const auto image=bind.image;
    if (!bind.width || GameNotice::stopping || !GameNotice::runtime ||
        !image || At<uintptr_t>(image,0x0939FB78)!=At<uintptr_t>(image,device)) return;
    const bool many=t.source==batch;
    if (many) {
        const UINT first=At<UINT>(image,0x09AE3550),end=At<UINT>(image,0x09AE3554);
        if (end>50000 || first>end || first*sizeof(Quad)!=t.offset ||
            (end-first)*sizeof(Quad)!=t.bytes) return;
    }
    // Do not read from WRITEONLY video memory. The original batch upload
    // copies this range of the CPU sprite list verbatim before Unlock.
    const auto src=many?reinterpret_cast<const Quad*>(image+0x0939FB90+t.offset):&t.single;
    const UINT count=many?t.bytes/sizeof(Quad):1;
    Us100ClientObjects now{};now.size=sizeof(now);
    const auto& scene=Motion::confirmed;
    // Poll and the character watcher run independently. A zero zoom alone
    // would still let the unscaled backdrop and fill paths edit the next actor.
    if (GameNotice::runtime->objects(&now)!=US100_OK || !now.charId ||
        (scene.character && scene.character!=now.charId)) {
        bind.sample={};
        bind.hasSky=false;
        return;
    }
    if (bind.hasSky && (now.charId!=bind.skyCharacter || scene.key!=bind.skyKey ||
        scene.room!=bind.skyRoom || scene.layout!=bind.skyLayout)) bind.hasSky=false;
    const bool nearSky=bind.hasSky && now.frameIndex-bind.lastSky<=1;
    const float zoom=Motion::DrawZoom(now,allowed);
    Pass pass{bind.width,t.source==fill,nearSky,false,zoom,zoom>0.f && bind.sample.stardust,
              zoom>0.f && bind.sample.grappler};
    const auto mask=pass.Adapt(src,t.mapped,count,[&](){
        return Main(image,At<IDirect3DDevice9*>(image,device),bind.width,bind.active);
    });
    if (mask) {
        if (pass.seenSky) {
            bind.hasSky=true;
            bind.lastSky=now.frameIndex;
            bind.skyCharacter=now.charId;
            bind.skyKey=scene.key;
            bind.skyRoom=scene.room;
            bind.skyLayout=scene.layout;
        }
        Mark(mask);
    }
}

inline void** Methods(VB* buffer) { return *reinterpret_cast<void***>(buffer); }
inline bool Switch(VB* buffer,void** from,void** to) {
    return InterlockedCompareExchangePointer(reinterpret_cast<void* volatile*>(buffer),to,from)==from;
}
inline bool Owned(VB* v) {
    return GetCurrentThreadId()==bind.owner && bind.image && At<VB*>(bind.image,stream)==v;
}
HRESULT Begin(VB* v,UINT off,UINT bytes,void** out,DWORD flags,uintptr_t site) {
    const auto original=reinterpret_cast<LockFn>(bind.original[11]);
    auto& t=bind.transfer;
    if (!bind.width || t.mapped || !Range(site,off,bytes,flags) || !Owned(v) ||
        reinterpret_cast<uintptr_t>(out)!=bind.image+0x0939FB88 || GameNotice::stopping)
        return original(v,off,bytes,out,flags);
    // 04AF0228 requests two vertices, but writes four through +0x6c.
    // Reserve the entire quad before letting that routine produce its fill.
    const auto hr=original(v,off,site==fill?UINT(sizeof(Quad)):bytes,out,flags);
    if (hr==D3D_OK && *out) {
        t.source=site;t.offset=off;t.bytes=bytes;
        t.mapped=static_cast<Quad*>(*out);
        if (site!=batch) {
            t.single={};
            *out=&t.single;
        }
    }
    return hr;
}
HRESULT End(VB* v,uintptr_t ret) {
    auto& t=bind.transfer;
    if (t.mapped && GetCurrentThreadId()==bind.owner) {
        if (t.source!=batch) memcpy(t.mapped,&t.single,sizeof(Quad));
        __try {
            if (Pair(t.source,ret) && Owned(v)) Submit(t,Motion::Desktop{});
        } __except(EXCEPTION_EXECUTE_HANDLER) {
            bind.width=0;Mark(Paused);
        }
        t.mapped=nullptr;
    }
    return reinterpret_cast<UnlockFn>(bind.original[12])(v);
}
ULONG Drop(VB* v,uintptr_t ret) {
    const auto original=reinterpret_cast<ReleaseFn>(bind.original[2]);
    if (ret==0x04AEF6CA && Owned(v)) {
        Switch(v,bind.entries,bind.original);
        bind.width=0;bind.hasSky=false;bind.transfer.mapped=nullptr;bind.sample={};
    }
    return original(v);
}
__declspec(noinline) HRESULT STDMETHODCALLTYPE Lock(VB* v,UINT off,UINT bytes,void** out,DWORD flags) {
    return Begin(v,off,bytes,out,flags,reinterpret_cast<uintptr_t>(_ReturnAddress())-bind.image);
}
__declspec(noinline) HRESULT STDMETHODCALLTYPE Unlock(VB* v) {
    return End(v,reinterpret_cast<uintptr_t>(_ReturnAddress())-bind.image);
}
__declspec(noinline) ULONG STDMETHODCALLTYPE Release(VB* v) {
    return Drop(v,reinterpret_cast<uintptr_t>(_ReturnAddress())-bind.image);
}
void Observe(uintptr_t image,int width) {
    if (bind.transfer.mapped) return;
    const auto buffer=At<VB*>(image,stream);
    const auto active=At<uintptr_t>(image,0x08D91C50);
    if (active!=bind.active || bind.width!=width) bind.hasSky=false;
    bind.active=active;
    bind.width=0;
    if (!buffer) return;
    auto current=Methods(buffer);
    if (!width || !active || (reports&Paused) || GameNotice::stopping) {
        if (current==bind.entries) Switch(buffer,current,bind.original);
        return;
    }
    if (current==bind.entries) { bind.width=width;return; }
    if (!current || (bind.original && current!=bind.original)) return;
    D3DVERTEXBUFFER_DESC desc{};
    if (FAILED(buffer->GetDesc(&desc)) || desc.Type!=D3DRTYPE_VERTEXBUFFER ||
        desc.Pool!=D3DPOOL_DEFAULT || !Supported(desc.Size,desc.Usage,desc.FVF)) return;
    IDirect3DDevice9* parent=nullptr;
    if (FAILED(buffer->GetDevice(&parent)) || !parent) return;
    const bool ok=parent==At<IDirect3DDevice9*>(image,device);
    parent->Release();
    if (!ok) return;
    if (!bind.original) {
        bind.image=image;
        bind.owner=GetCurrentThreadId();
        bind.original=current;
        memcpy(bind.entries,current,sizeof(bind.entries));
        bind.entries[2]=reinterpret_cast<void*>(&Release);
        bind.entries[11]=reinterpret_cast<void*>(&Lock);
        bind.entries[12]=reinterpret_cast<void*>(&Unlock);
    }
    if (Owned(buffer) && Switch(buffer,current,bind.entries)) {
        bind.width=width;Mark(Bound);
    }
}
void Sync(uintptr_t image,int width,HWND window=nullptr,uintptr_t camera=0) {
    bind.sample={};
    if (!image || (!width && !bind.width && !(reports&Paused))) return;
    __try {
        Observe(image,width);
        if (width && width==bind.width && window && camera && !bind.transfer.mapped)
            bind.sample={window,camera,GetTickCount64()};
    }
    __except(EXCEPTION_EXECUTE_HANDLER) { bind.width=0;Mark(Paused); }
}
void Report(const ShortcutHostV1& host) {
    static LONG last=0;
    const auto flags=InterlockedCompareExchange(&reports,0,0);
    const auto changes=flags & ~last;
    if (changes&Bound) host.log("[wide-fx] dungeon sprite buffer ready");
    if (changes&PatchedSky) host.log("[wide-fx] scene backdrop extended");
    if (changes&PatchedShade) host.log("[wide-fx] scene shade extended");
    if (changes&PatchedSides) host.log("[wide-fx] side layers aligned");
    if (changes&PatchedSequence) host.log("[wide-fx] third awakening plates aligned");
    if (changes&PatchedMotion) host.log("[wide-fx] local camera action kept wide");
    if (changes&Paused) host.log("[wide-fx] effect adaptation paused, retaining native drawing");
    last=flags;
}
} // namespace WideEffects
