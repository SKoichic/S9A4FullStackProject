#pragma once
// 主次顺序：本次实际队伍与三个位置，当前选择与成长，再到辅助信息。
// 主操作只有组队或更新队伍。1040×700 基准，边距 28，间距 16/8，
// 正文 15、标题 19/23。墨蓝承载信息，浅金标示目标，青绿仅表示已生效。
// Included in shortcuts.cpp after the catalog and model, on the companion UI thread.
#include "shortcut_companion_window_art.h"

namespace CompanionWindow {
using CompanionModel::Action;
using CompanionModel::Op;
using CompanionModel::View;
using std::wstring;
using std::to_wstring;
using CompanionPanel::families;
using CompanionPanel::familyCount;
using CompanionPanel::profiles;
using CompanionPanel::totalJobs;

constexpr wchar_t WindowName[]=L"CN100CompanionWindowV12";
constexpr int BaseW=1040, BaseH=700, Rows=5;
constexpr COLORREF Base=RGB(14,25,41), Surface=RGB(20,37,59), Top=RGB(19,36,58),
    Line=RGB(49,70,94), Inner=RGB(12,25,42), Raised=RGB(28,51,77),
    Light=RGB(240,245,251), Muted=RGB(178,197,217), Quiet=RGB(143,168,193),
    Gold=RGB(235,200,136), Amber=RGB(254,222,165), GoldDark=RGB(144,119,78),
    Good=RGB(122,220,192), Warning=RGB(255,159,142), Sky=RGB(133,195,244);
enum Command {
    NoHit=0, Exit, Reload, Smaller, Larger, SearchBox, EraseQuery, FamilyMenu, ClearAll,
    Older, Newer, Assign, Write, Join, Leave, CancelDialog, ConfirmDialog,
    Slot=20, Remove=24, Role=28, Family=40, Person=100,
    NameOpen=200, NameField, NameReset, NameReview, NameBack, NameCommit
};
struct Area {int key; RECT rect;};
struct Face {int pixels,weight;HFONT font;};
struct NameForm {
    HWND field=nullptr;
    WNDPROC previous=nullptr;
    bool composing=false,review=false,invalidPaste=false;
    wchar_t text[32]{};
    int length=0,bytes=0;
    wstring error;
};
struct WindowData {
    NameForm nick;
    HWND hwnd=nullptr,edit=nullptr;
    WNDPROC standardEdit=nullptr;
    HBRUSH editBrush=nullptr;
    HDC surface=nullptr;
    HBITMAP backing=nullptr;
    HGDIOBJ previousBitmap=nullptr;
    View view{};
    Action pending{},ask{};
    Op sent=Op::None;
    bool sending=false,editing=false,composing=false,menu=false;
    unsigned pendingSerial=0;
    int w=BaseW,h=BaseH,slot=0,page=0,role=0,family=-1,hover=0,pressed=0,keyboard=0;
    unsigned pressSerial=0;
    int wheel=0;
    wchar_t query[49]{};
    std::vector<int> results;
    std::vector<Area> hits;
    std::vector<Face> fonts;
};
static WindowData ui;
inline bool Valid(int id){return id>=1 && id<=totalJobs;}
inline int X(int n){return MulDiv(n,ui.w,BaseW);}
inline int Y(int n){return MulDiv(n,ui.h,BaseH);}
inline int Size(int n){return (std::max)(1,(std::min)(X(n),Y(n)));}
inline RECT Box(int x,int y,int width,int height){return RECT{X(x),Y(y),X(x+width),Y(y+height)};}
inline int Count(const std::array<int,3>& a){return int(Valid(a[0]))+int(Valid(a[1]))+int(Valid(a[2]));}
inline int At(int id){
    for(int i=0;i<3;++i)if(Valid(id)&&ui.view.members[i]==id)return i;
    return -1;
}
inline int NextSlot(){
    for(int i=0;i<3 && i<ui.view.capacity;++i) if(!ui.view.members[i])return i;
    return 0;
}
inline wstring Num(int n){return to_wstring(n);}
inline wstring Name(int id){return Valid(id)?CompanionModel::Name(ui.view,id):L"空位";}
inline wstring Saved(int id){return Valid(id)?CompanionModel::SavedName(ui.view,id):L"空位";}
inline wstring DefaultFor(int id){return Valid(id)?CompanionModel::DefaultName(id):L"";}
inline wstring Fold(wstring text){
    for(auto& ch:text)if(ch>=L'A' && ch<=L'Z')ch=wchar_t(ch-L'A'+L'a');
    return text;
}
inline const wchar_t* RoleName(int n){return n==1?L"近战":n==2?L"远程":L"支援";}
inline COLORREF Tint(int n){return n==1?Warning:n==2?Sky:Good;}
inline wstring FamilyName(int id){return Valid(id)?families[profiles[id].job].name:L"";}
inline wstring ClockText(int sec){
    if(sec<60)return Num(sec)+L" 秒";
    return Num(sec/60)+L" 分"+(sec%60 ? L" "+Num(sec%60)+L" 秒":L"");
}
inline bool InParty(int id){
    const auto& v=ui.view;
    return Valid(id) && v.loaded && !v.blocked && v.formed &&
           std::find(v.party.begin(),v.party.end(),id)!=v.party.end();
}
inline wstring Distinct(int id,bool committed=false){
    wstring label=committed?Saved(id):Name(id);
    if(!Valid(id) || CompanionModel::Custom(ui.view,id))return label;
    for(int other=1;other<=totalJobs;++other){
        if(other!=id && label==CompanionModel::DefaultName(other)){
            wstring family=FamilyName(id);
            if(!family.empty() && (family.front()==L'男' || family.front()==L'女'))
                return label+L"（"+family.substr(0,1)+L"）";
            return label+L"（"+family+L"）";
        }
    }
    return label;
}
inline wstring Members(const std::array<int,3>& team,bool committed=false){
    wstring out;
    for(int id:team)if(Valid(id)){if(!out.empty())out+=L"、";out+=Distinct(id,committed);}
    return out.empty()?L"暂无成员":out;
}
inline bool Busy(){return ui.view.busy || ui.sending;}
inline bool Ready(){return ui.view.loaded && ui.view.editable && !ui.view.blocked && !Busy();}
inline int Pages(){return (std::max)(1,(int(ui.results.size())+Rows-1)/Rows);}
inline bool Asking(){return ui.ask.op!=Op::None;}
inline bool Naming(){return ui.ask.op==Op::Rename;}
inline bool Writing(){return ui.sent==Op::Rename || ui.sent==Op::Save || ui.sent==Op::Form || ui.sent==Op::Disband;}
// UI thread only. A background focus read must never replace an in-progress edit or prompt.
inline bool CanSync(){
    return ui.hwnd && ui.view.loaded && !ui.view.blocked && !Busy() && !ui.editing && !ui.composing &&
           !ui.nick.composing && !Asking() && !ui.menu && !ui.pressed && ui.pending.op==Op::None;
}
inline bool EditingTeam(){return ui.sent==Op::Put || ui.sent==Op::Move || ui.sent==Op::Remove;}
inline void NewLayer(){
    ui.pressed=0;ui.hover=0;ui.keyboard=0;
    ui.hits.clear();
    if(ui.hwnd&&GetCapture()==ui.hwnd)ReleaseCapture();
}
inline void Invalidate(){if(ui.hwnd)InvalidateRect(ui.hwnd,nullptr,FALSE);}
inline void Filter(bool reset=true){
    NewLayer();
    if(reset)ui.page=0;
    ui.results.clear();
    wstring key;
    for(wchar_t c:ui.query){if(!c)break;if(c!=L' ' && c!=L'　')key+=c;}
    key=Fold(key);
    for(int id=1;id<=totalJobs;++id){
        const auto& p=profiles[id];
        if(ui.family>=0 && p.job!=ui.family)continue;
        if(ui.role && ui.role!=p.role)continue;
        if(!key.empty()){
            wstring a=FamilyName(id)+p.profession+Fold(Name(id))+RoleName(p.role);
            wstring b=Fold(Name(id))+p.profession;
            wstring shortName;
            if(!a.empty() && (a[0]==L'男' || a[0]==L'女'))shortName=a.substr(0,1)+p.profession;
            if(a.find(key)==wstring::npos && b.find(key)==wstring::npos && shortName.find(key)==wstring::npos &&
               Fold(DefaultFor(id)).find(key)==wstring::npos && Fold(Saved(id)).find(key)==wstring::npos)continue;
        }
        ui.results.push_back(id);
    }
    ui.page=std::clamp(ui.page,0,Pages()-1);
    ui.hover=0;ui.keyboard=0;
    Invalidate();
}
inline void Reveal(int id){
    auto it=std::find(ui.results.begin(),ui.results.end(),id);
    if(it!=ui.results.end()){NewLayer();ui.page=int(it-ui.results.begin())/Rows;}
}
inline void ReleaseFonts(){
    for(auto& f:ui.fonts)if(f.font)DeleteObject(f.font);
    ui.fonts.clear();
}
inline HFONT Font(int size,bool strong=false){
    int pixels=Size(size),weight=strong?FW_SEMIBOLD:FW_NORMAL;
    for(const auto& f:ui.fonts)if(f.pixels==pixels && f.weight==weight)return f.font;
    HFONT face=CreateFontW(-pixels,0,0,0,weight,FALSE,FALSE,FALSE,DEFAULT_CHARSET,
        OUT_DEFAULT_PRECIS,CLIP_DEFAULT_PRECIS,CLEARTYPE_QUALITY,DEFAULT_PITCH|FF_DONTCARE,L"Microsoft YaHei UI");
    if(!face)return (HFONT)GetStockObject(DEFAULT_GUI_FONT);
    ui.fonts.push_back({pixels,weight,face});return face;
}
inline int Under(POINT at){
    for(auto it=ui.hits.rbegin();it!=ui.hits.rend();++it)if(PtInRect(&it->rect,at))return it->key;
    return NoHit;
}
inline bool Allowed(int key){
    if(!key)return false;
    for(auto& a:ui.hits)if(a.key==key)return true;
    return false;
}
inline bool CanPick(){
    if(!Ready() || !Valid(ui.view.focus) || ui.slot<0 || ui.slot>=3 ||
       !ui.view.detail || !CompanionModel::KnownName(ui.view,ui.view.focus))return false;
    int old=At(ui.view.focus);
    if(ui.slot>=ui.view.capacity)return false;
    if(ui.slot>Count(ui.view.members))return false;
    return old<0 || Valid(ui.view.members[ui.slot]);
}
inline Action Make(Op op,int id=0,int slot=0){return {op,id,slot,ui.view.owner,ui.view.serial};}

#include "shortcut_companion_window_paint.h"


inline void EndSearch(){
    if(ui.edit && ui.editing){
        ui.editing=false;
        if(GetFocus()==ui.edit)SetFocus(ui.hwnd);
        ShowWindow(ui.edit,SW_HIDE);
        ui.composing=false;
    }
}
inline void StartSearch(){
    if(!ui.edit || !ui.view.loaded || ui.view.blocked || Busy() || Asking())return;
    ui.menu=false;
    ui.editing=true;
    ui.keyboard=0;
    ShowWindow(ui.edit,SW_SHOWNOACTIVATE);
    SetFocus(ui.edit);
    SendMessageW(ui.edit,EM_SETSEL,0,-1);
    Invalidate();
}
inline void EndName(){
    auto& e=ui.nick;
    if(e.field){
        ui.keyboard=0;
        if(GetFocus()==e.field)SetFocus(ui.hwnd);
        ShowWindow(e.field,SW_HIDE);
    }
    e.review=e.composing=e.invalidPaste=false;e.error.clear();e.text[0]=0;e.length=e.bytes=0;
}
inline void QueueAction(Action a){
    bool closing=a.op==Op::Close;
    if(!closing && (Busy() || a.owner!=ui.view.owner || a.serial!=ui.view.serial))return;
    EndSearch();
    if(Naming())EndName();
    ui.ask={};ui.menu=false;ui.keyboard=0;
    NewLayer();
    ui.sent=a.op;ui.pending=a;ui.pendingSerial=a.serial;ui.sending=true;
    Invalidate();
}
inline void Confirm(Action a){
    EndSearch();
    NewLayer();
    ui.menu=false;ui.ask=a;ui.hover=0;ui.keyboard=CancelDialog;
    Invalidate();
}
inline void RequestClose(){
    if(ui.view.dirty || Writing() || EditingTeam())Confirm(Make(Op::Close));else QueueAction(Make(Op::Close));
}
inline void CancelLayer(){
    if(Naming())EndName();
    NewLayer();ui.ask={};ui.menu=false;
    Invalidate();
}
inline void StepPage(int amount){
    if(Busy()||!ui.view.loaded||ui.view.blocked||ui.menu||Asking())return;
    NewLayer();
    ui.page=std::clamp(ui.page+amount,0,Pages()-1);
    ui.keyboard=0;ui.hover=0;Invalidate();
}
inline RECT Workspace(HWND h){
    MONITORINFO mi{};mi.cbSize=sizeof mi;
    if(GetMonitorInfoW(MonitorFromWindow(h,MONITOR_DEFAULTTONEAREST),&mi))return mi.rcWork;
    RECT r{};
    if(!SystemParametersInfoW(SPI_GETWORKAREA,0,&r,0))r={0,0,GetSystemMetrics(SM_CXSCREEN),GetSystemMetrics(SM_CYSCREEN)};
    return r;
}
inline int Dpi(HWND window){
    using ReadDpi=UINT(WINAPI*)(HWND);
    static auto read=reinterpret_cast<ReadDpi>(GetProcAddress(GetModuleHandleW(L"user32.dll"),"GetDpiForWindow"));
    int value=read?int(read(window)):0;
    return value>0?value:96;
}
inline int HeightFor(int width){return MulDiv(width,BaseH,BaseW);}
inline int Fit(int width,RECT work){
    int available=(std::min)(int(work.right-work.left)-12,MulDiv(int(work.bottom-work.top)-12,BaseW,BaseH));
    int maxW=std::clamp(available,1,BaseW*3);
    return std::clamp(width,(std::min)(780,maxW),maxW);
}
inline RECT Centered(int width,RECT around,RECT work){
    width=Fit(width,work);
    int height=HeightFor(width);
    int x=std::clamp(int((around.left+around.right-width)/2),int(work.left),int(work.right)-width);
    int y=std::clamp(int((around.top+around.bottom-height)/2),int(work.top),int(work.bottom)-height);
    return {x,y,x+width,y+height};
}
inline void ScaleTo(int width,RECT around,RECT work){
    auto r=Centered(width,around,work);
    SetWindowPos(ui.hwnd,nullptr,r.left,r.top,r.right-r.left,r.bottom-r.top,
                 SWP_NOZORDER|SWP_NOOWNERZORDER|SWP_NOACTIVATE);
}
inline void Zoom(int delta){
    RECT r{};
    if(GetWindowRect(ui.hwnd,&r))ScaleTo(ui.w+delta*80,r,Workspace(ui.hwnd));
}
inline void ReleaseSurface(){
    if(ui.surface && ui.previousBitmap)SelectObject(ui.surface,ui.previousBitmap);
    if(ui.surface)DeleteDC(ui.surface);
    if(ui.backing)DeleteObject(ui.backing);
    ui.surface=nullptr;ui.backing=nullptr;ui.previousBitmap=nullptr;
}
inline void Layout(int w,int h){
    if(w<=0||h<=0)return;
    ReleaseSurface();
    ui.w=w;ui.h=h;
    ui.hits.clear();
    if(ui.nick.field)SendMessageW(ui.nick.field,WM_SETFONT,(WPARAM)GetStockObject(DEFAULT_GUI_FONT),FALSE);
    if(ui.edit)SendMessageW(ui.edit,WM_SETFONT,(WPARAM)GetStockObject(DEFAULT_GUI_FONT),FALSE);
    ReleaseFonts();
    if(ui.edit){
        RECT r=Box(293,246,244,24);
        SendMessageW(ui.edit,WM_SETFONT,(WPARAM)Font(14),FALSE);
        MoveWindow(ui.edit,r.left,r.top,r.right-r.left,r.bottom-r.top,TRUE);
    }
    if(ui.nick.field){
        RECT r=Box(301,310,342,29);
        SendMessageW(ui.nick.field,WM_SETFONT,(WPARAM)Font(18,true),FALSE);
        MoveWindow(ui.nick.field,r.left,r.top,r.right-r.left,r.bottom-r.top,TRUE);
    }
    Invalidate();
}
#include "shortcut_companion_window_name.h"

inline void Activate(int key){
    if(!Allowed(key))return;
    Action a=ui.ask;
    if(Naming()){NameAction(key);return;}
    if(Asking()){
        if(key==CancelDialog)CancelLayer();
        else if(key==ConfirmDialog)QueueAction(a);
        return;
    }
    if(ui.menu){
        if(key>=Family&&key<=Family+familyCount){ui.family=key-Family-1;ui.menu=false;Filter();}
        return;
    }
    auto& v=ui.view;
    if(key==Exit){RequestClose();return;}
    if(key==Smaller||key==Larger){Zoom(key==Smaller?-1:1);return;}
    if(Busy())return;
    if(key==Reload){
        if(v.dirty)Confirm(Make(Op::Refresh));else QueueAction(Make(Op::Refresh));
        return;
    }
    if(!v.loaded||v.blocked)return;
    if(key==NameOpen){BeginName();return;}
    if(key==SearchBox){StartSearch();return;}
    if(key==EraseQuery||key==ClearAll){
        if(key==ClearAll){ui.role=0;ui.family=-1;}
        ui.query[0]=0;
        if(ui.edit)SetWindowTextW(ui.edit,L"");
        Filter();return;
    }
    if(key==FamilyMenu){NewLayer();ui.menu=true;ui.keyboard=Family+1+ui.family;ui.hover=0;Invalidate();return;}
    if(key>=Role && key<Role+4){ui.role=key-Role;Filter();return;}
    if(key==Older||key==Newer){StepPage(key==Older?-1:1);return;}
    if(key>=Slot && key<Slot+3){
        int i=key-Slot,id=v.members[i];
        if(i<v.capacity && i<=Count(v.members))ui.slot=i;
        if(Valid(id)){
            Reveal(id);
            if(id!=v.focus || !v.detail)QueueAction(Make(Op::Focus,id));
        }
        Invalidate();return;
    }
    if(Valid(key-Person)){
        int id=key-Person;
        if(id!=v.focus||!v.detail)QueueAction(Make(Op::Focus,id));
        return;
    }
    if(!Ready())return;
    if(key>=Remove && key<Remove+3){
        int i=key-Remove;
        if(Valid(v.members[i]))QueueAction(Make(Op::Remove,v.members[i],i));
        return;
    }
    if(key==Assign && CanPick()){
        int id=v.focus,i=ui.slot, prior=At(id);
        if(prior==i)QueueAction(Make(Op::Remove,id,i));
        else if(prior>=0)QueueAction(Make(Op::Move,i,prior));
        else if(Valid(v.members[i]))Confirm(Make(Op::Put,id,i));
        else QueueAction(Make(Op::Put,id,i));
    }else if(key==Join&&v.canForm)Confirm(Make(Op::Form));
    else if(key==Leave&&v.canDisband)Confirm(Make(Op::Disband));
    else if(key==Write&&v.canSave){
        if(!Count(v.members))Confirm(Make(Op::Save));else QueueAction(Make(Op::Save));
    }
}
inline void Cycle(int delta){
    if(ui.hits.empty())return;
    int count=int(ui.hits.size()),i=0;
    for(;i<count && ui.hits[i].key!=ui.keyboard;++i){}
    if(i==count)i=delta>0?-1:0;
    ui.keyboard=ui.hits[(i+count+delta)%count].key;
    if(Naming() && ui.keyboard==NameField && !ui.nick.review)SetFocus(ui.nick.field);
    Invalidate();
}
inline bool Key(WPARAM key,LPARAM lparam){
    if(key==VK_TAB || key==VK_RIGHT || key==VK_DOWN || key==VK_LEFT || key==VK_UP){
        Cycle(key==VK_LEFT || key==VK_UP || (key==VK_TAB && GetKeyState(VK_SHIFT)<0)?-1:1);
        return true;
    }
    if(key==VK_NEXT||key==VK_PRIOR){StepPage(key==VK_NEXT?1:-1);return true;}
    if(lparam & (1LL<<30))return true;
    if(key==VK_ESCAPE){
        if(Naming() && ui.nick.review)NameAction(NameBack);
        else if(Asking()||ui.menu)CancelLayer();else RequestClose();
        return true;
    }
    if(key==VK_RETURN||key==VK_SPACE){Activate(ui.keyboard);return true;}
    if(key==L'F' && GetKeyState(VK_CONTROL)<0){StartSearch();return true;}
    if((key==VK_ADD||key==VK_SUBTRACT||key==VK_OEM_PLUS||key==VK_OEM_MINUS) && GetKeyState(VK_CONTROL)<0){
        Zoom(key==VK_ADD||key==VK_OEM_PLUS?1:-1);return true;
    }
    return false;
}
inline LRESULT CALLBACK EditProc(HWND h,UINT msg,WPARAM w,LPARAM l){
    if(msg==WM_IME_STARTCOMPOSITION)ui.composing=true;
    if(msg==WM_IME_ENDCOMPOSITION)ui.composing=false;
    if(!ui.composing && (w==VK_ESCAPE || w==VK_RETURN || w==VK_TAB)){
        if(msg==WM_CHAR)return 0;
        if(msg==WM_KEYDOWN){
            EndSearch();
            if(w==VK_RETURN && !ui.results.empty()) {
                int id=ui.results[ui.page*Rows];
                if(id!=ui.view.focus||!ui.view.detail)QueueAction(Make(Op::Focus,id));
            }else if(w==VK_TAB){ui.keyboard=SearchBox;Cycle(GetKeyState(VK_SHIFT)<0?-1:1);}
            Invalidate();
            return 0;
        }
    }
    return CallWindowProcW(ui.standardEdit,h,msg,w,l);
}
inline void Paint(HWND h){
    PAINTSTRUCT ps{};HDC client=BeginPaint(h,&ps);
    if(!client){EndPaint(h,&ps);return;}
    // Reuse one full-size 32-bit back buffer until the client size changes.
    if(!ui.surface){
        BITMAPINFO info{};
        info.bmiHeader.biSize=sizeof(BITMAPINFOHEADER);
        info.bmiHeader.biWidth=ui.w;info.bmiHeader.biHeight=-ui.h;
        info.bmiHeader.biPlanes=1;info.bmiHeader.biBitCount=32;
        void* data=nullptr;
        ui.surface=CreateCompatibleDC(client);
        if(ui.surface)ui.backing=CreateDIBSection(client,&info,DIB_RGB_COLORS,&data,nullptr,0);
        if(ui.backing && data)ui.previousBitmap=SelectObject(ui.surface,ui.backing);
        if(!ui.previousBitmap || ui.previousBitmap==HGDI_ERROR){
            ui.previousBitmap=nullptr;ReleaseSurface();
        }
    }
    if(ui.surface){
        Painter{ui.surface}.Draw();
        BitBlt(client,0,0,ui.w,ui.h,ui.surface,0,0,SRCCOPY);
    }else Painter{client}.Draw();
    EndPaint(h,&ps);
}
inline LRESULT AreaAt(HWND h,LPARAM lp){
    POINT pt{int(short(LOWORD(lp))),int(short(HIWORD(lp)))};
    ScreenToClient(h,&pt);
    int border=Size(6);
    bool left=pt.x<border,right=pt.x>=ui.w-border,top=pt.y<border,bottom=pt.y>=ui.h-border;
    if(top)return left?HTTOPLEFT:right?HTTOPRIGHT:HTTOP;
    if(bottom)return left?HTBOTTOMLEFT:right?HTBOTTOMRIGHT:HTBOTTOM;
    if(left)return HTLEFT;
    if(right)return HTRIGHT;
    if(pt.y<Y(65) && pt.x<X(820))return HTCAPTION;
    return HTCLIENT;
}
inline void ResizeFrame(WPARAM edge,RECT& r){
    bool vertical=edge==WMSZ_TOP || edge==WMSZ_BOTTOM;
    int width=Fit(vertical?MulDiv(r.bottom-r.top,BaseW,BaseH):r.right-r.left,Workspace(ui.hwnd));
    if(edge==WMSZ_TOPLEFT||edge==WMSZ_LEFT||edge==WMSZ_BOTTOMLEFT)r.left=r.right-width;
    else r.right=r.left+width;
    if(edge==WMSZ_TOPLEFT||edge==WMSZ_TOP||edge==WMSZ_TOPRIGHT)r.top=r.bottom-HeightFor(width);
    else r.bottom=r.top+HeightFor(width);
}

inline LRESULT CALLBACK Proc(HWND h,UINT msg,WPARAM w,LPARAM l){
    switch(msg){
    case WM_NCCREATE:ui.hwnd=h;break;
    case WM_NCCALCSIZE:return 0;
    case WM_NCHITTEST:return AreaAt(h,l);
    case WM_NCLBUTTONDBLCLK:if(w==HTCAPTION)return 0;break;
    case WM_GETMINMAXINFO:{
        auto& mm=*reinterpret_cast<MINMAXINFO*>(l);
        RECT work=Workspace(h);
        int low=Fit(780,work), high=Fit(BaseW*3,work);
        mm.ptMinTrackSize={low,HeightFor(low)};mm.ptMaxTrackSize={high,HeightFor(high)};
        return 0;
    }
    case WM_SIZING:ResizeFrame(w,*reinterpret_cast<RECT*>(l));return TRUE;
    case WM_SIZE:if(w!=SIZE_MINIMIZED)Layout(LOWORD(l),HIWORD(l));return 0;
    case WM_DPICHANGED:{
        RECT r=*reinterpret_cast<RECT*>(l);
        MONITORINFO info{};info.cbSize=sizeof info;
        if(!GetMonitorInfoW(MonitorFromRect(&r,MONITOR_DEFAULTTONEAREST),&info))info.rcWork=Workspace(h);
        ScaleTo(r.right-r.left,r,info.rcWork);return 0;
    }
    case WM_ERASEBKGND:return 1;
    case WM_PAINT:Paint(h);return 0;
    case WM_CTLCOLOREDIT:
        if(reinterpret_cast<HWND>(l)==ui.edit || reinterpret_cast<HWND>(l)==ui.nick.field){
            HDC ctx=reinterpret_cast<HDC>(w);SetTextColor(ctx,Light);SetBkColor(ctx,Inner);
            return reinterpret_cast<LRESULT>(ui.editBrush);
        }
        break;
    case WM_COMMAND:
        if(ui.nick.field && reinterpret_cast<HWND>(l)==ui.nick.field){
            if(Naming() && !ui.nick.review && HIWORD(w)==EN_CHANGE){
                ui.nick.invalidPaste=false;ReadNameInput();Invalidate();
            }
            if(HIWORD(w)==EN_MAXTEXT){ui.nick.invalidPaste=true;ReadNameInput();Invalidate();}
            if(HIWORD(w)==EN_SETFOCUS || HIWORD(w)==EN_KILLFOCUS)Invalidate();
            return 0;
        }
        if(ui.edit && reinterpret_cast<HWND>(l)==ui.edit){
            if(HIWORD(w)==EN_CHANGE){
                GetWindowTextW(ui.edit,ui.query,49);Filter();
            }else if(HIWORD(w)==EN_KILLFOCUS && ui.editing){
                ui.editing=false;ui.composing=false;ShowWindow(ui.edit,SW_HIDE);Invalidate();
            }
            return 0;
        }
        break;
    case WM_SETCURSOR:
        if(LOWORD(l)==HTCLIENT){
            POINT pt{};GetCursorPos(&pt);ScreenToClient(h,&pt);
            int hit=Under(pt);
            SetCursor(LoadCursorW(nullptr,(hit==SearchBox || hit==NameField)?IDC_IBEAM:hit?IDC_HAND:IDC_ARROW));
            return TRUE;
        }
        break;
    case WM_MOUSEMOVE:{
        POINT pt{int(short(LOWORD(l))),int(short(HIWORD(l)))};
        int hover=Under(pt);
        if(hover!=ui.hover){
            if(!ui.hover){
                TRACKMOUSEEVENT t{sizeof(TRACKMOUSEEVENT),TME_LEAVE,h,0};
                TrackMouseEvent(&t);
            }
            ui.hover=hover;Invalidate();
        }
        return 0;
    }
    case WM_MOUSELEAVE:ui.hover=0;Invalidate();return 0;
    case WM_MOUSEWHEEL:{
        POINT pt{int(short(LOWORD(l))),int(short(HIWORD(l)))};
        ScreenToClient(h,&pt);
        RECT list=Box(28,226,568,376);
        if(PtInRect(&list,pt) && !Asking() && !ui.menu){
            ui.wheel+=int(short(HIWORD(w)));
            if(ui.wheel>=WHEEL_DELTA || ui.wheel<=-WHEEL_DELTA){
                StepPage(-ui.wheel/WHEEL_DELTA);ui.wheel%=WHEEL_DELTA;
            }
        }
        return 0;
    }
    case WM_LBUTTONDBLCLK:
        // A second press at the same coordinates must not undo adding the last member.
        ui.pressed=0;return 0;
    case WM_LBUTTONDOWN:{
        POINT pt{int(short(LOWORD(l))),int(short(HIWORD(l)))};
        int hit=Under(pt);
        if(ui.menu && !hit){CancelLayer();return 0;}
        if(Naming() && ui.nick.composing && hit!=CancelDialog){SetFocus(h);return 0;}
        if(hit!=SearchBox)EndSearch();
        SetFocus(h);
        ui.keyboard=0;ui.pressed=hit;ui.pressSerial=ui.view.serial;
        if(hit)SetCapture(h);
        Invalidate();
        return 0;
    }
    case WM_LBUTTONUP:{
        POINT pt{int(short(LOWORD(l))),int(short(HIWORD(l)))};
        int key=ui.pressed;ui.pressed=0;
        if(GetCapture()==h)ReleaseCapture();
        RECT exitArea=Box(975,13,40,40);
        if(key==Exit && PtInRect(&exitArea,pt) && !Asking() && !ui.menu)RequestClose();
        else if(key && key==Under(pt) && ui.pressSerial==ui.view.serial)Activate(key);
        Invalidate();return 0;
    }
    case WM_CAPTURECHANGED:ui.pressed=0;Invalidate();return 0;
    case WM_CANCELMODE:ui.pressed=0;if(GetCapture()==h)ReleaseCapture();break;
    case WM_KEYDOWN:if(Key(w,l))return 0;break;
    case WM_CHAR:if(w==VK_TAB || w==VK_SPACE || w==VK_ESCAPE || w==VK_RETURN || w==6)return 0;break;
    case WM_CLOSE:
        if(Asking()||ui.menu)CancelLayer();else RequestClose();
        return 0;
    case WM_NCDESTROY:
        if(ui.hwnd==h){ui.hwnd=nullptr;ui.edit=nullptr;ui.nick.field=nullptr;}
        break;
    }
    return DefWindowProcW(h,msg,w,l);
}

inline void Close(){
    if(ui.hwnd && IsWindow(ui.hwnd))DestroyWindow(ui.hwnd);
    ReleaseSurface();
    if(ui.editBrush)DeleteObject(ui.editBrush);
    ReleaseFonts();
    UnregisterClassW(WindowName,module);
    ui=WindowData{};
}
inline HWND Create(HWND owner){
    if(ui.hwnd && IsWindow(ui.hwnd))return ui.hwnd;
    if(!owner || !IsWindow(owner) || !module)return nullptr;
    WNDCLASSEXW cls{};
    cls.cbSize=sizeof cls;cls.style=CS_DBLCLKS;
    cls.hInstance=module;cls.lpfnWndProc=Proc;cls.hCursor=LoadCursorW(nullptr,IDC_ARROW);
    cls.lpszClassName=WindowName;
    if(!RegisterClassExW(&cls)){
        WNDCLASSEXW existing{};existing.cbSize=sizeof existing;
        if(GetLastError()!=ERROR_CLASS_ALREADY_EXISTS || !GetClassInfoExW(module,WindowName,&existing) ||
           existing.hInstance!=module || existing.lpfnWndProc!=Proc)return nullptr;
    }
    RECT work=Workspace(owner),around=work;
    if(!GetWindowRect(owner,&around))around=work;
    int initialDpi=Dpi(owner);
    RECT initial=Centered(MulDiv(BaseW,initialDpi,96),around,work);
    HWND h=CreateWindowExW(WS_EX_TOOLWINDOW,WindowName,L"智能队友",
        WS_POPUP|WS_THICKFRAME|WS_SYSMENU|WS_CLIPCHILDREN,
        initial.left,initial.top,initial.right-initial.left,initial.bottom-initial.top,
        owner,nullptr,module,nullptr);
    if(!h){Close();return nullptr;}
    // The game owner may be DPI-unaware even though this thread is per-monitor aware.
    int actualDpi=Dpi(h);
    if(actualDpi!=initialDpi)ScaleTo(MulDiv(BaseW,actualDpi,96),around,Workspace(h));
    ui.editBrush=CreateSolidBrush(Inner);
    ui.edit=CreateWindowExW(0,L"EDIT",L"",WS_CHILD|ES_AUTOHSCROLL,
        0,0,1,1,h,nullptr,module,nullptr);
    if(!ui.edit || !ui.editBrush){Close();return nullptr;}
    ui.standardEdit=reinterpret_cast<WNDPROC>(SetWindowLongPtrW(ui.edit,GWLP_WNDPROC,reinterpret_cast<LONG_PTR>(EditProc)));
    if(!ui.standardEdit){Close();return nullptr;}
    SendMessageW(ui.edit,EM_SETLIMITTEXT,48,0);
    if(!CreateNameField(h)){Close();return nullptr;}
    RECT client{};GetClientRect(h,&client);Layout(client.right,client.bottom);
    Filter();
    if(GetForegroundWindow()==owner && !IsIconic(owner)){
        ShowWindow(h,SW_SHOWNORMAL);
        if(GetForegroundWindow()==owner)SetForegroundWindow(h);
    }
    return h;
}
inline void Update(const View& next){
    if(!ui.hwnd || !next.owner || (ui.view.owner && ui.view.owner!=next.owner))return;
    bool first=!ui.view.loaded && next.loaded;
    bool moved=ui.view.members!=next.members;
    bool changed=ui.view.serial!=next.serial;
    if(ui.sending && next.serial!=ui.pendingSerial)ui.sending=false;
    if(changed){
        // Never attach an earlier confirmation to a new server revision.
        if(Naming())EndName();
        ui.ask={};
        if(!next.busy)ui.sent=Op::None;
        if(ui.pressed!=Exit)ui.pressed=0;
        ui.keyboard=0;ui.hover=0;
    }
    ui.view=next;
    ui.view.message[159]=0;
    if(first || ui.slot>=next.capacity || ui.slot>Count(next.members) ||
       (moved && Count(next.members)<next.capacity))ui.slot=NextSlot();
    if(changed && ui.query[0])Filter(false);
    if(first)Reveal(next.focus);
    if(next.busy||next.blocked){EndSearch();ui.menu=false;}
    if(changed)ui.hits.clear();
    Invalidate();
}
inline bool Take(Action& out){
    if(ui.pending.op==Op::None)return false;
    out=ui.pending;ui.pending={};return true;
}

#ifdef CN100_COMPANION_STATIC_PREVIEW
inline void StaticPreview(HDC dc,int width,int height,const View& v,int slot,bool showingConfirm){
    ui.view=v;ui.w=width;ui.h=height;ui.slot=std::clamp(slot,0,2);Filter();Reveal(v.focus);
    if(showingConfirm)ui.ask=Make(Op::Form);
    Painter{dc}.Draw();
    ReleaseFonts();ui=WindowData{};
}
#endif
} // namespace CompanionWindow
