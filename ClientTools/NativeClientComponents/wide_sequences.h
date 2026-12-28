#pragma once
// Included by WideEffects only. Whole layers, pairs and aspect ratios are
// taken from the third-awakening ANI references and their actual IMG frames.
// The ratio table covers backgrounds drawn at a second, animated scale.
namespace Sequence {
#include "wide_sequences.inc"

template<size_t N> inline bool Member(const int (&values)[N],int lo,int hi) {
    const auto p=std::lower_bound(values,values+N,lo);
    return p!=values+N && *p<=hi;
}
template<size_t N> bool Nominal(const int (&values)[N],float w,float h) {
    const int x=int(w+.5f),y=int(h+.5f);
    for (int i=x-1;i<=x+1;++i) {
        const int code=i*4096+y;
        if (Member(values,code-1,code+1)) return true;
    }
    return false;
}
bool Rescaled(float w,float h) {
    // Scale is applied after cropping in the sprite renderer. In particular
    // OrbitalDisaster uses several sources (300x280, 1000x800/600/240/472).
    // The common camera multiplier cancels out of the height/width ratio.
    if (w<775 || w>1220 || h<83 || h>w*1.16f) return false;
    // When the camera rounds each edge to a pixel, allow the rounding
    // error for the five identified layers, not for arbitrary sprites.
    for (float r:{1400.f/2160.f,.8f,.6f,.24f,.472f})
        if (Near(h,w*r,1.6f)) return true;
    const int ratio=int(h*10000.f/w+.5f);
    return Member(scales,ratio-3,ratio+3);
}
bool GroundGrid(float w,float h) {
    return Near(w,224.f*std::round(w/224.f),.3f) &&
           Near(h,120.f*std::round(h/120.f),.3f);
}

// All three columns use half-pixels: cropped width, cropped height, absolute
// x offset relative to the authoring axis. Reflected playback is equivalent.
// A size alone cannot distinguish a character close-up from a backdrop.
template<size_t N>
bool Footprint(const Trace (&table)[N],float w,float h,float delta,float scale,
               float edgeTolerance,float axisTolerance) {
    if (!(scale>=.06f && scale<=8.f)) return false;
    const float low=2.f*(w-edgeTolerance)/scale,high=2.f*(w+edgeTolerance)/scale;
    auto i=std::lower_bound(table,table+N,low,[](const Trace& t,float x){return t.width<x;});
    for (;i!=table+N && i->width<=high;++i) {
        if (Near(i->height*scale*.5f,h,edgeTolerance) &&
            Near(i->delta*scale*.5f,delta,axisTolerance)) return true;
    }
    return false;
}
bool Subject(float w,float h,float drift,float zoom) {
    // Foreground actors, weapons, close-ups and slashes from the same
    // animations. Do this before the historical size/ratio fallbacks.
    // After a pixel snap, an edge pair may differ by one whole unit
    // from its half-unit signature. Leave unsnapped artwork unchanged.
    const float twice=2.f*drift;
    const bool pixels=w==float(int(w)) && h==float(int(h)) && twice==float(int(twice));
    const float tolerance=pixels ? 1.f : .85f;
    if (Footprint(subjects,w,h,drift,1.f,tolerance,tolerance)) return true;
    return zoom>0 && zoom!=1 && Footprint(subjects,w,h,drift,zoom,1.25f,1.25f);
}
template<size_t N>
bool ScreenArt(const Trace (&table)[N],float w,float h,float drift,float zoom) {
    if (Footprint(table,w,h,drift,1.f,1.45f,zoom>0 ? 9.f : 1.7f)) return true;
    // Independently rounded edges can change width/height by one unit.
    // Only accept a second projection when the owning local shot is live.
    return zoom>0 && zoom!=1 && Footprint(table,w,h,drift,zoom,1.7f,19.f);
}
Plan Authored(const Bounds& b,float limit,float zoom) {
    const float c=limit*.5f,mid=(b.left+b.right)*.5f,w=b.right-b.left,h=b.bottom-b.top;
    if (b.bottom<0 || b.top>600 || (b.left<=0 && b.right>=limit) ||
        (h<128 && b.top>475 && b.bottom>=596) || GroundGrid(w,h)) return {};
    const float drift=std::fabs(mid-c);
    // A real split, including overlapping and asymmetrically trimmed halves.
    // Decide by its *inner* endpoint, not by assuming width < half the view.
    if (drift>w*.25f && w>=345 && h>=85 && std::fabs(drift-w*.5f)<=100 &&
        ScreenArt(panels,w,h,drift,zoom)) {
        if (mid<c && b.left>0) return {Layer::Sequence,-1.f,b.right,mid-.5f};
        if (mid>c && b.right<limit) return {Layer::Sequence,b.left,limit+1.f,mid-.5f};
        return {};
    }
    // Only verified background silhouettes can use the wider offset bound.
    // Keep a common origin, including a translated, partly off-screen layer.
    const float inset=w*.5f-drift;
    if (w<700 || drift>w*.25f || inset<195 || !ScreenArt(scenes,w,h,drift,zoom)) return {};
    const float k=(std::max)((limit+6.f)/850.f,(c+1.f)/inset);
    return {Layer::Sequence,c+(b.left-c)*k,c+(b.right-c)*k,mid-.5f};
}
Plan Expand(const Bounds& b,float limit,float zoom=0.f) {
    const auto anchored=Authored(b,limit,zoom);
    if (anchored.layer!=Layer::Other) return anchored;
    const float c=limit*.5f,mid=(b.left+b.right)*.5f,w=b.right-b.left,h=b.bottom-b.top;
    if (b.bottom<0 || b.top>600 || (b.left<=0 && b.right>=limit) ||
        w>1432 || h>1800 || (h<128 && b.top>475 && b.bottom>=596) || GroundGrid(w,h)) return {};
    if (w<733) {
        // A split background has an internal seam. Never move that seam.
        // Require a matching panel size as well as a central inner edge.
        if (w<372 || w>608 || h<132 || !Nominal(halves,w,h)) return {};
        if (b.left>0 && Near(b.right,c,4)) return {Layer::Sequence,-1.f,b.right,mid-.5f};
        if (b.right<limit && Near(b.left,c,4)) return {Layer::Sequence,b.left,limit+1,mid-.5f};
        return {};
    }
    // Require coverage of the original field, including overscan for moving
    // shots. A strip can be low on the ground, at the horizon or high in the sky.
    const float inset=(std::min)(c-b.left,b.right-c);
    const float drift=std::fabs(mid-c);
    if (inset<366 || drift>96 || h<58) return {};
    const bool authored=Nominal(stages,w,h);
    if (!authored && !(inset>=392 && drift<=56 && Rescaled(w,h))) return {};
    // A single camera transform for all the plates. Independent stretching
    // to the two nearest edges would shift foreground rock relative to terrain.
    // The extra samples keep a fractional viewport edge outside the screen.
    const float k=(limit+6.f)/850.f;
    const float left=(std::min)(-1.f,c+(b.left-c)*k);
    const float right=(std::max)(limit+1.f,c+(b.right-c)*k);
    return {Layer::Sequence,left,right,mid-.5f};
}
} // namespace Sequence

