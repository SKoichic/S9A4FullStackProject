#pragma once

// Included inside shortcuts.cpp's private namespace. All artwork uses a 100-unit square.
namespace CompanionGlyph {
namespace Art {

struct Enamel { COLORREF light, metal, shade; };
inline constexpr Enamel palette[] = {
    { RGB(255,244,195), RGB(235,200,136), RGB(152,100,53) },
    { RGB(255,225,206), RGB(255,152,137), RGB(187,76,75) },
    { RGB(224,250,255), RGB(137,205,255), RGB(62,123,205) },
    { RGB(212,255,239), RGB(113,231,195), RGB(30,148,137) }
};

inline COLORREF Tint(COLORREF a, COLORREF b, int amount)
{
    const int t = (std::clamp)(amount,0,256);
    const int u = 256-t;
    return RGB((GetRValue(a)*u+GetRValue(b)*t+128)>>8,
               (GetGValue(a)*u+GetGValue(b)*t+128)>>8,
               (GetBValue(a)*u+GetBValue(b)*t+128)>>8);
}

struct Canvas {
    HDC dc;
    int edge;
    DWORD* bits;
    int At(int n) const { return (n*edge+50)/100; }

    // The outer rim catches light from the upper left. The field is dark enough
    // to keep the silhouette distinct on both the panel and its raised controls.
    void Medallion(const Enamel& e, bool selected) const
    {
        const COLORREF gold = palette[0].metal;
        const COLORREF rim = selected ? gold : Tint(RGB(75,103,132),e.metal,110);
        const COLORREF rimTop = selected ? palette[0].light : Tint(rim,e.light,126);
        const COLORREF rimBottom = Tint(RGB(8,18,34),rim,selected ? 150 : 93);
        const COLORREF fieldTop = Tint(RGB(25,44,67),e.metal,selected ? 64 : 40);
        const COLORREF fieldBottom = RGB(11,22,38);
        const COLORREF hairline = Tint(fieldBottom,e.metal,selected ? 118 : 76);
        const COLORREF ink = RGB(7,15,27);
        GdiFlush();
        for (int j=0; j<edge; ++j) {
            const int v = (2000*j+1000)/edge-1000;
            for (int i=0; i<edge; ++i) {
                const int u = (2000*i+1000)/edge-1000;
                const int rr = u*u+v*v;
                if (rr>980*980) continue;
                COLORREF c;
                if (rr>944*944) c = ink;
                else if (rr>(selected ? 865*865 : 891*891))
                    c = Tint(rimBottom,rimTop,142-(u+v)/10);
                else if (rr>835*835) c = ink;
                else if (rr>809*809) c = hairline;
                else c = Tint(fieldBottom,fieldTop,218-v/9-u/18-rr/6700);
                bits[j*edge+i] = RGB(GetBValue(c),GetGValue(c),GetRValue(c));
            }
        }
    }

    template<size_t N>
    void Face(COLORREF color, const POINT (&path)[N], bool flip=false) const
    {
        POINT pts[N];
        for (size_t i=0; i<N; ++i)
            pts[i] = {At(flip ? 100-path[i].x : path[i].x),At(path[i].y)};
        SetDCBrushColor(dc,color);
        Polygon(dc,pts,static_cast<int>(N));
    }

    template<size_t N>
    void Stroke(COLORREF color, int width, const POINT (&path)[N]) const
    {
        POINT pts[N];
        for (size_t i=0; i<N; ++i) pts[i] = {At(path[i].x),At(path[i].y)};
        LOGBRUSH style{BS_SOLID,color,0};
        HPEN pen = ExtCreatePen(PS_GEOMETRIC|PS_ENDCAP_ROUND|PS_JOIN_ROUND|PS_SOLID,
                                static_cast<DWORD>((std::max)(1,At(width))),&style,0,nullptr);
        if (!pen) return;
        HGDIOBJ prior = SelectObject(dc,pen);
        if (prior && prior!=HGDI_ERROR) {
            Polyline(dc,pts,static_cast<int>(N));
            SelectObject(dc,prior);
        }
        DeleteObject(pen);
    }

    void Disc(int x, int y, int r, COLORREF color) const
    {
        SetDCBrushColor(dc,color);
        Ellipse(dc,At(x-r),At(y-r),At(x+r),At(y+r));
    }

    // Box filter in place. The destination square lies behind the source cursor.
    void Resolve(HDC target, int x, int y, int size) const
    {
        GdiFlush();
        for (int j=0; j<size; ++j) {
            for (int i=0; i<size; ++i) {
                DWORD rb=0x00080008u, green=0x00000800u;
                for (int v=0; v<4; ++v) {
                    const DWORD* row = bits+(j*4+v)*edge+i*4;
                    for (int u=0; u<4; ++u) {
                        rb += row[u]&0x00ff00ffu;
                        green += row[u]&0x0000ff00u;
                    }
                }
                bits[j*edge+i] = ((rb>>4)&0x00ff00ffu)|((green>>4)&0x0000ff00u);
            }
        }
        BitBlt(target,x,y,size,size,dc,0,0,SRCCOPY);
    }
};

template<class Paint>
inline void Draw(HDC target,int x,int y,int size,Paint paint)
{
    if (!target || size<1 || size>512) return;
    const int edge = 4*size;
    HDC layer = CreateCompatibleDC(target);
    if (!layer) return;
    BITMAPINFO info{};
    info.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    info.bmiHeader.biWidth = edge;
    info.bmiHeader.biHeight = -edge;
    info.bmiHeader.biPlanes = 1;
    info.bmiHeader.biBitCount = 32;
    info.bmiHeader.biCompression = BI_RGB;
    void* data = nullptr;
    HBITMAP image = CreateDIBSection(target,&info,DIB_RGB_COLORS,&data,nullptr,0);
    if (image && data) {
        HGDIOBJ old = SelectObject(layer,image);
        if (old && old!=HGDI_ERROR) {
            SelectObject(layer,GetStockObject(NULL_PEN));
            SelectObject(layer,GetStockObject(DC_BRUSH));
            SetStretchBltMode(layer,COLORONCOLOR);
            // Replicate each background pixel before painting. Only antialiased
            // edges change it, so a hover state never leaves a square matte.
            if (StretchBlt(layer,0,0,edge,edge,target,x,y,size,size,SRCCOPY)) {
                const Canvas canvas{layer,edge,static_cast<DWORD*>(data)};
                paint(canvas);
                canvas.Resolve(target,x,y,size);
            }
            SelectObject(layer,old);
        }
    }
    DeleteDC(layer);
    if (image) DeleteObject(image);
}

inline void Blade(const Canvas& c,const Enamel& e,bool flip)
{
    c.Face(RGB(15,24,39),{{21,19},{37,25},{67,57},{72,56},{78,60},{69,69},{81,77},
        {76,82},{64,71},{58,77},{53,72},{56,65},{25,35}},flip);
    c.Face(e.metal,{{24,22},{36,27},{66,58},{59,65},{28,34}},flip);
    c.Face(e.light,{{24,22},{36,27},{66,58},{62,61}},flip);
    c.Face(e.shade,{{60,65},{65,60},{78,74},{74,78}},flip);
    c.Face(e.light,{{74,70},{80,76},{75,80},{70,75}},flip);
    c.Face(e.metal,{{53,71},{57,64},{65,56},{72,53},{75,57},{67,62},{61,68},{57,75}},flip);
    c.Face(e.light,{{54,70},{57,64},{65,56},{72,53},{70,57},{58,69}},flip);
}

inline void Wing(const Canvas& c,const Enamel& e,bool flip)
{
    c.Face(e.shade,{{15,32},{33,39},{39,53},{27,51},{20,44}},flip);
    c.Face(e.light,{{15,32},{33,38},{37,45},{23,41}},flip);
    c.Face(e.metal,{{21,47},{38,53},{40,61},{29,57}},flip);
    c.Face(e.shade,{{28,60},{40,64},{43,72},{35,68}},flip);
}

} // namespace Art

inline void Crest(HDC dc,int x,int y,int size,int role,bool selected=false)
{
    Art::Draw(dc,x,y,size,[=](const Art::Canvas& c) {
        const int id = (role>=0 && role<=3) ? role : 0;
        const Art::Enamel& e = Art::palette[id];
        c.Medallion(e,selected);
        if (selected) {
            const COLORREF gleam = Art::palette[0].light;
            c.Face(gleam,{{1,50},{6,45},{11,50},{6,55}});
            c.Face(gleam,{{89,50},{94,45},{99,50},{94,55}});
            c.Face(gleam,{{44,6},{50,2},{56,6},{50,10}});
            c.Face(gleam,{{44,94},{50,90},{56,94},{50,98}});
        }
        if (id==0) {
            // Ridged escutcheon and a single upright blade.
            c.Face(e.metal,{{21,33},{40,26},{50,31},{60,26},{79,33},{76,54},
                {69,68},{50,83},{31,68},{24,54}});
            c.Face(e.light,{{21,33},{40,26},{40,31},{26,37},{29,56},{24,54}});
            c.Face(RGB(29,49,72),{{26,37},{40,31},{50,36},{60,31},{74,37},
                {71,53},{65,65},{50,77},{35,65},{29,53}});
            c.Face(RGB(58,78,97),{{26,37},{40,31},{50,36},{50,77},{35,65},{29,53}});
            c.Face(e.shade,{{50,14},{56,26},{55,51},{50,55},{45,51},{44,26}});
            c.Face(e.light,{{50,14},{50,55},{45,51},{44,26}});
            c.Face(e.metal,{{47,51},{53,51},{53,65},{50,70},{47,65}});
            c.Face(e.light,{{35,48},{50,51},{65,48},{61,55},{50,57},{39,55}});
        } else if (id==1) {
            Art::Blade(c,e,false);
            Art::Blade(c,e,true);
        } else if (id==2) {
            c.Disc(50,50,29,e.metal);
            c.Disc(50,50,24,RGB(16,37,62));
            c.Disc(50,50,14,e.shade);
            c.Disc(50,50,11,RGB(17,42,69));
            c.Face(e.light,{{50,42},{58,50},{50,58},{42,50}});
            for (bool flip : {false,true}) {
                c.Face(e.light,{{14,47},{30,47},{36,50},{30,53},{14,53}},flip);
            }
            c.Face(e.light,{{47,14},{53,14},{53,30},{50,36},{47,30}});
            c.Face(e.light,{{47,86},{53,86},{53,70},{50,64},{47,70}});
        } else {
            Art::Wing(c,e,false);
            Art::Wing(c,e,true);
            c.Face(e.metal,{{50,17},{57,25},{56,38},{62,38},{67,45},{62,51},
                {56,51},{56,69},{50,81},{44,69},{44,51},{38,51},{33,45},{38,38},{44,38},{43,25}});
            c.Face(e.light,{{50,17},{50,44},{33,45},{38,38},{44,38},{43,25}});
            c.Face(e.shade,{{50,45},{56,51},{56,69},{50,81}});
            c.Face(e.light,{{50,36},{57,44},{50,52},{43,44}});
        }
    });
}

inline void Mark(HDC dc,int x,int y,int size,int kind,COLORREF color)
{
    if (kind<0 || kind>11) return;
    Art::Draw(dc,x,y,size,[=](const Art::Canvas& c) {
        switch (kind) {
        case 0:
            c.Stroke(color,8,{{68,42},{66,32},{60,24},{52,18},{42,16},{32,18},{24,24},
                {18,32},{16,42},{18,52},{24,60},{32,66},{42,68},{52,66},{60,60},{66,52},{68,42}});
            c.Stroke(color,9,{{61,61},{84,84}});
            break;
        case 1:
            c.Stroke(color,8,{{23,23},{77,77}});
            c.Stroke(color,8,{{77,23},{23,77}});
            break;
        case 2:
            c.Stroke(color,8,{{82,38},{75,27},{64,20},{52,17},{39,19},{27,26},{19,37},
                {17,50},{19,63},{27,74},{39,81},{52,83},{65,80},{76,72},{81,64}});
            c.Stroke(color,8,{{62,40},{83,40},{83,19}});
            break;
        case 3:
            c.Stroke(color,8,{{18,50},{82,50}});
            c.Stroke(color,8,{{50,18},{50,82}});
            break;
        case 4:
            c.Stroke(color,8,{{32,43},{32,32},{34,23},{41,16},{50,14},{59,16},
                {66,23},{68,32},{68,43}});
            c.Stroke(color,8,{{25,43},{75,43},{79,48},{79,80},{75,85},{25,85},{21,80},
                {21,48},{25,43}});
            c.Stroke(color,9,{{50,59},{50,69}});
            break;
        case 5: c.Stroke(color,10,{{16,51},{40,74},{84,26}}); break;
        case 6: c.Stroke(color,9,{{38,20},{67,50},{38,80}}); break;
        case 7: c.Stroke(color,9,{{62,20},{33,50},{62,80}}); break;
        case 8: c.Stroke(color,9,{{20,38},{50,67},{80,38}}); break;
        case 9: c.Stroke(color,8,{{19,50},{81,50}}); break;
        case 10:
            c.Stroke(color,8,{{50,13},{80,25},{78,56},{69,73},{50,87},
                {31,73},{22,56},{20,25},{50,13}});
            break;
        case 11: c.Stroke(color,9,{{20,62},{50,33},{80,62}}); break;
        }
    });
}
} // namespace CompanionGlyph
