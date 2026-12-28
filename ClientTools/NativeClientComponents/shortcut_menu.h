#pragma once
// The user's editable entries are left in the client's 1000..1051 table.
// The entry and all five pages are UI controls in the collection MOD XUI.
namespace HelperMenu {
using WideView::At;
constexpr int menuId = 0x734, titleId = 17181, buttonId = 17182;
constexpr uintptr_t offset = 0x1f0 + 32*menuId;
constexpr int firstButton=1000, buttonCount=1051-firstButton+1;
constexpr int columns=8, rows=(buttonCount+columns-1)/columns, headerPlace=buttonCount;
static_assert(buttonCount<64);
int Choose(unsigned long long used) {
    used &= (1ull<<buttonCount)-1;
    if (!used) return -1; // hidden during menu editing
    int limit=columns;
    while (limit<buttonCount && (used>>limit)) limit=std::min(limit+columns,buttonCount);
    for (int j=0; j<limit; ++j) {
        int slot = (30+j)%limit;
        if (!(used & (1ull<<slot))) return slot;
    }
    return headerPlace; // full rows: unused part of the header left of the title
}
int Cell(int x, int y) {
    if (x<20 || x>20+53*(columns-1) || y<54 || y>54*rows || (x-20)%53 || y%54) return -1;
    const int slot=(y/54-1)*columns+(x-20)/53;
    return slot<buttonCount ? slot : -1;
}
uintptr_t Menu(uintptr_t image) {
    const auto root=At<uintptr_t>(image,GameNotice::uiRootRva);
    if (!root) return 0;
    const auto w=WideOption::First(root,offset);
    if (!w || At<uintptr_t>(w)!=image+0x0664bf20 || At<uintptr_t>(w,0x360)!=image+0x0664c1b0 ||
        WideOption::QueuedClose(root,w)) return 0;
    return w;
}

// A page of the original 0x734 menu. Only request controls that belong to the
// installed XUI. All pointers are borrowed on this game frame, never on the worker.
enum Id : int {
    Keys, Sale, Disjoint, PickupPage, Buff, Back, Reset, Save,
    Bind=8, Enable=16, Grade=24, All=32, Clear, Retry, AutoPick, AutoBuff,
    Follow, SkillA, SkillB, Reload, PickNote, PickMore, BuffNote, Danger, Yes, No,
    RiskSale, RiskBreak, Learn, Heading, GearNote, DiscardNote, Discard, Offline, Unavailable,
    GoldBox, OtherBox, GradeLabel, ActiveTab=GradeLabel+8, KeyLabelStart,
    ColumnTitle=KeyLabelStart+8, KeyNote=ColumnTitle+6, RowPlate,
    TopRule=RowPlate+8, BottomRule=TopRule+2, SkillPlate=BottomRule+2,
    SkillTitle=SkillPlate+2, BuffRule, SaleNote, BreakNote,
    Backdrop, Count=Backdrop+7, Open=300, NoEvent=-1
};
constexpr int baseId=17200, iconBase=18000, iconCount=134;
constexpr int teamTitleId=17183, teamButtonId=17184, OpenTeam=301;
static_assert(ActiveTab==66 && Backdrop==100 && Count==107);
// The menu sizes its bottom ornament to 102 + 54 * rows (01F6F59F..01F6F5D1).
// Columns correspond to two through eight rows including the system actions.
// Coordinates are absolute within the XUI. A negative Y omits decoration on
// short menus. No rescaling or cumulative movement of the stock controls.
constexpr short menuY[Count][7] = {
    {45, 49, 54, 54, 54, 54, 54}, // 17200
    {45, 49, 54, 54, 54, 54, 54}, // 17201
    {45, 49, 54, 54, 54, 54, 54}, // 17202
    {45, 49, 54, 54, 54, 54, 54}, // 17203
    {45, 49, 54, 54, 54, 54, 54}, // 17204
    {174, 228, 272, 326, 380, 434, 488}, // 17205
    {174, 228, 272, 326, 380, 434, 488}, // 17206
    {174, 228, 272, 326, 380, 434, 488}, // 17207
    {72, 110, 122, 129, 136, 144, 151}, // 17208
    {98, 140, 153, 171, 189, 208, 227}, // 17209
    {124, 170, 183, 213, 243, 273, 303}, // 17210
    {72, 110, 122, 129, 136, 144, 151}, // 17211
    {98, 140, 153, 171, 189, 208, 227}, // 17212
    {124, 170, 183, 213, 243, 273, 303}, // 17213
    {150, 200, 214, 255, 296, 338, 379}, // 17214
    {150, 200, 214, 255, 296, 338, 379}, // 17215
    {74, 112, 124, 131, 138, 146, 153}, // 17216
    {100, 142, 155, 173, 191, 210, 229}, // 17217
    {126, 172, 185, 215, 245, 275, 305}, // 17218
    {74, 112, 124, 131, 138, 146, 153}, // 17219
    {100, 142, 155, 173, 191, 210, 229}, // 17220
    {126, 172, 185, 215, 245, 275, 305}, // 17221
    {152, 202, 216, 257, 298, 340, 381}, // 17222
    {152, 202, 216, 257, 298, 340, 381}, // 17223
    {97, 112, 124, 131, 138, 146, 153}, // 17224
    {97, 112, 124, 131, 138, 146, 153}, // 17225
    {116, 142, 155, 173, 191, 210, 229}, // 17226
    {116, 142, 155, 173, 191, 210, 229}, // 17227
    {135, 172, 185, 215, 245, 275, 305}, // 17228
    {135, 172, 185, 215, 245, 275, 305}, // 17229
    {154, 202, 216, 257, 298, 340, 381}, // 17230
    {154, 202, 216, 257, 298, 340, 381}, // 17231
    {71, 79, 84, 87, 90, 94, 98}, // 17232
    {71, 79, 84, 87, 90, 94, 98}, // 17233
    {121, 148, 169, 196, 223, 250, 277}, // 17234
    {74, 83, 89, 92, 95, 99, 103}, // 17235
    {74, 83, 89, 92, 95, 99, 103}, // 17236
    {96, 113, 118, 130, 142, 154, 167}, // 17237
    {130, 163, 171, 199, 227, 256, 284}, // 17238
    {130, 163, 171, 199, 227, 256, 284}, // 17239
    {71, 79, 84, 87, 90, 94, 98}, // 17240
    {-1, -1, 236, 290, 344, 398, 452}, // 17241
    {-1, -1, 236, 290, 344, 398, 452}, // 17242
    {-1, 201, 210, 251, 292, 334, 375}, // 17243
    {60, 78, 93, 110, 127, 144, 161}, // 17244
    {152, 191, 215, 256, 297, 338, 379}, // 17245
    {152, 191, 215, 256, 297, 338, 379}, // 17246
    {86, 111, 132, 159, 186, 213, 240}, // 17247
    {116, 146, 173, 200, 227, 254, 281}, // 17248
    {-1, 201, 210, 251, 292, 334, 375}, // 17249
    {14, 14, 14, 14, 14, 14, 14}, // 17250
    {-1, -1, 236, 290, 344, 398, 452}, // 17251
    {115, 140, 131, 155, 179, 204, 229}, // 17252
    {152, 191, 215, 256, 297, 338, 379}, // 17253
    {115, 140, 169, 193, 217, 242, 267}, // 17254
    {-1, 201, 210, 251, 292, 334, 375}, // 17255
    {74, 83, 89, 92, 95, 99, 103}, // 17256
    {74, 83, 89, 92, 95, 99, 103}, // 17257
    {98, 113, 125, 132, 139, 147, 154}, // 17258
    {98, 113, 125, 132, 139, 147, 154}, // 17259
    {117, 143, 156, 174, 192, 211, 230}, // 17260
    {117, 143, 156, 174, 192, 211, 230}, // 17261
    {136, 173, 186, 216, 246, 276, 306}, // 17262
    {136, 173, 186, 216, 246, 276, 306}, // 17263
    {155, 203, 217, 258, 299, 341, 382}, // 17264
    {155, 203, 217, 258, 299, 341, 382}, // 17265
    {45, 49, 54, 54, 54, 54, 54}, // 17266
    {75, 113, 125, 132, 139, 147, 154}, // 17267
    {101, 143, 156, 174, 192, 211, 230}, // 17268
    {127, 173, 186, 216, 246, 276, 306}, // 17269
    {75, 113, 125, 132, 139, 147, 154}, // 17270
    {101, 143, 156, 174, 192, 211, 230}, // 17271
    {127, 173, 186, 216, 246, 276, 306}, // 17272
    {153, 203, 217, 258, 299, 341, 382}, // 17273
    {153, 203, 217, 258, 299, 341, 382}, // 17274
    {-1, 83, 91, 94, 97, 101, 105}, // 17275
    {-1, 83, 91, 94, 97, 101, 105}, // 17276
    {-1, 83, 91, 94, 97, 101, 105}, // 17277
    {-1, 83, 91, 94, 97, 101, 105}, // 17278
    {-1, 83, 91, 94, 97, 101, 105}, // 17279
    {-1, 83, 91, 94, 97, 101, 105}, // 17280
    {-1, -1, 236, 290, 344, 398, 452}, // 17281
    {-1, 105, 117, 124, 131, 139, 146}, // 17282
    {-1, 135, 148, 166, 184, 203, 222}, // 17283
    {-1, 165, 178, 208, 238, 268, 298}, // 17284
    {-1, 195, 209, 250, 291, 333, 374}, // 17285
    {-1, 105, 117, 124, 131, 139, 146}, // 17286
    {-1, 135, 148, 166, 184, 203, 222}, // 17287
    {-1, 165, 178, 208, 238, 268, 298}, // 17288
    {-1, 195, 209, 250, 291, 333, 374}, // 17289
    {-1, -1, 109, 114, 119, 124, 130}, // 17290
    {-1, -1, 109, 114, 119, 124, 130}, // 17291
    {-1, -1, 260, 314, 368, 422, 476}, // 17292
    {-1, -1, 260, 314, 368, 422, 476}, // 17293
    {127, 160, 168, 196, 224, 253, 281}, // 17294
    {127, 160, 168, 196, 224, 253, 281}, // 17295
    {-1, -1, 148, 168, 188, 209, 229}, // 17296
    {-1, -1, 234, 284, 334, 385, 436}, // 17297
    {74, 83, 90, 93, 96, 100, 104}, // 17298
    {74, 83, 90, 93, 96, 100, 104}, // 17299
    {42, 42, 42, 42, 42, 42, 42}, // 17300
    {42, 42, 42, 42, 42, 42, 42}, // 17301
    {42, 42, 42, 42, 42, 42, 42}, // 17302
    {42, 42, 42, 42, 42, 42, 42}, // 17303
    {42, 42, 42, 42, 42, 42, 42}, // 17304
    {42, 42, 42, 42, 42, 42, 42}, // 17305
    {42, 42, 42, 42, 42, 42, 42}, // 17306
};
int HeightIndex(uintptr_t w) {
    const int count=At<int>(w,0x3a8);
    return count>=2 && count<=8 ? count-2 : 3;
}
constexpr bool IsBox(int i) { return (i>=Enable && i<All) || i==AutoPick || i==AutoBuff || i==GoldBox || i==OtherBox; }
constexpr bool IsButton(int i) {
    return i==ActiveTab || i<Enable || (i>=All && i<=Retry) || (i>=Follow && i<=Reload) ||
        (i>=Yes && i<=RiskBreak) || i==Discard;
}
// Only XUI ID categories are constant. Native objects and their actual
// types must still be checked on every visit before handling input.
struct WidgetKind { bool button,box; };
constexpr auto widgetKinds=[] {
    std::array<WidgetKind,Count> kinds{};
    for (int i=0;i<Count;++i) kinds[i]={IsButton(i),IsBox(i)};
    return kinds;
}();
struct Widget {
    bool show=false,checked=false;
    wchar_t text[64]{};
};
struct View {
    bool open=false;
    unsigned serial=0;
    int tab=-1;
    int icon[2]={-1,-1}; // native image controls follow the profession table, then learned / unlearned
    Widget widget[Count]{};
};
struct VisitTask {
    HWND window;
    DWORD owner;
    unsigned role;
    ULONGLONG until;
    View view;
    bool seen,fault;
    int event;
};
enum Phase : LONG { Idle,Queued,Running,Done };
volatile LONG phase=Idle, inMenu=0;
VisitTask task{};
bool Blocked() { return InterlockedCompareExchange(&inMenu,0,0)!=0; }

using ShowControl=void(__fastcall*)(uintptr_t,bool);
using MoveControl=void(__fastcall*)(uintptr_t,int,int);
using TestControl=bool(__fastcall*)(uintptr_t);
using AssignName=void*(__fastcall*)(uintptr_t,const wchar_t*,size_t);
void Show(uintptr_t c,bool show) {
    if (c && (At<BYTE>(c,0x98)!=0)!=show)
        reinterpret_cast<ShowControl>(At<uintptr_t>(At<uintptr_t>(c),0x10))(c,show);
}
void Move(uintptr_t image,uintptr_t c,int x,int y) {
    if (At<int>(c,0x9c)!=x || At<int>(c,0xa0)!=y)
        reinterpret_cast<MoveControl>(image+0x04a208e0)(c,x,y);
}
bool Button(uintptr_t image,uintptr_t c) { return c && At<uintptr_t>(c)==image+0x073f0d08; }
void Caption(uintptr_t image,uintptr_t c,const wchar_t* name) {
    // Same string member and copy operation as the client's CNButton::SetName
    // at 04A32516..04A32554. Keep allocation and release in the client.
    if (!name[0] || !Button(image,c)) return;
    auto n=wcsnlen_s(name,64);
    if (n && n<64) reinterpret_cast<AssignName>(image+0x0011b630)(c+0x520,name,n);
}
// Edge detection belongs to this popup only. Poll native click on every frame
// while the menu is present, including frames between two worker ticks.
// The stock menu draws labels in a separate pass (01F6B260..01F6B69D).
// It reads each control's final position even when the icon is invisible.
// Preserve relative coordinates only. Never keep a control past this frame.
struct Position {
    int x=0,y=0;
    bool parked=false;
};
struct Layout {
    Position original[buttonCount+11]{};
    uintptr_t window=0,table=0; // identity only
    unsigned serial=0;
    bool panel=false,down=false,latched=false;
    int armed=NoEvent;
    int entryPlace=-2;
    bool paired=false;
    unsigned long long visible=0;
    unsigned extras=0;
    bool editVisible=false;
};
Layout ui{};
bool Click(uintptr_t image,uintptr_t c,int index,bool down) {
    if (!c || !At<BYTE>(c,0x98) || !At<BYTE>(c,0x99)) return false;
    bool over=reinterpret_cast<TestControl>(image+0x04a27a30)(c);
    if (over && down && !ui.down) ui.armed=index;
    const bool click=reinterpret_cast<TestControl>(image+0x04a27870)(c);
    // A short press can land between worker ticks. A release outside the button
    // never qualifies, even if it was previously held down over the control.
    return click || (!down && ui.down && over && ui.armed==index);
}
// Index once per frame. The stock layout has no cached numeric reference for
// custom IDs. Repeating the full list walk for every widget costs a frame on
// slower systems. Use exactly the live-node checks from WideOption::Lookup.
struct Controls {
    uintptr_t slots[buttonCount]{},widgets[Count]{},extra[11]{},icons[iconCount]{};
    uintptr_t entry=0,title=0,edit=0;
    uintptr_t teamEntry=0,teamTitle=0;
    void Read(uintptr_t table) {
        if (!table || !At<uintptr_t>(table,0x28)) return;
        const auto index=At<uintptr_t>(table,0x20),nodes=At<uintptr_t>(table,0x40);
        if (!nodes || index>0xffff) return;
        auto node=At<uintptr_t>(nodes,index*sizeof(uintptr_t));
        for (int n=0;node && n<4096;++n) {
            const auto c=At<uintptr_t>(node,0x10),ref=At<uintptr_t>(node,0x18);
            if (c && ref && At<LONG>(ref,8)>0) {
                const int id=At<int>(c,0x110);
                if (id>=baseId && id<baseId+Count) widgets[id-baseId]=c;
                else if (id>=iconBase && id<iconBase+iconCount) icons[id-iconBase]=c;
                else if (id>=firstButton && id<firstButton+buttonCount) slots[id-firstButton]=c;
                else if (id>=2000 && id<2011) extra[id-2000]=c;
                else if (id==3000) edit=c;
                else if (id==buttonId) entry=c;
                else if (id==titleId) title=c;
                else if (id==teamButtonId) teamEntry=c;
                else if (id==teamTitleId) teamTitle=c;
            }
            const auto link=At<uintptr_t>(node);
            if (link==node) break;
            node=link;
        }
    }
};
void StockControl(uintptr_t image,uintptr_t c,int i,bool hide,bool visible) {
    if (!c) return;
    auto& pos=ui.original[i];
    constexpr int outside=-16384;
    const int x=At<int>(c,0x9c), y=At<int>(c,0xa0);
    if (hide) {
        if (!pos.parked || x!=outside || y!=outside) {
            // Re-layout (e.g. a resolution change) supersedes old coordinates.
            pos={x,y,true};
            Move(image,c,outside,outside);
        }
        Show(c,false);
    } else {
        if (!pos.parked) return;
        if (x==outside && y==outside) Move(image,c,pos.x,pos.y);
        pos={};
        Show(c,visible);
    }
}
void Originals(uintptr_t image,const Controls& all,bool hide) {
    for (int i=0;i<buttonCount;++i) {
        auto c=all.slots[i];
        if (!c) continue;
        if (hide && !ui.panel && At<BYTE>(c,0x98)) ui.visible|=1ull<<i;
        StockControl(image,c,i,hide,(ui.visible&(1ull<<i))!=0);
    }
    for (int i=0;i<11;++i) {
        auto c=all.extra[i];
        if (!c) continue;
        if (hide && !ui.panel && At<BYTE>(c,0x98)) ui.extras|=1u<<i;
        StockControl(image,c,buttonCount+i,hide,(ui.extras&(1u<<i))!=0);
    }
    const auto edit=all.edit;
    if (hide && !ui.panel) ui.editVisible=edit && At<BYTE>(edit,0x98);
    Show(edit,!hide && ui.editVisible);
    ui.panel=hide;
    if (!hide) { ui.visible=0; ui.extras=0; ui.serial=0; }
}
void Hide(uintptr_t image,const Controls& all) {
    for (auto c:all.widgets) Show(c,false);
    for (auto c:all.icons) Show(c,false);
    Show(all.teamEntry,false); Show(all.teamTitle,false);
    if (ui.panel) Originals(image,all,false);
    ui.entryPlace=-2;
}
// Only the two launchers live here. Old hidden companion controls are never
// looked up, shown or used to decide whether to offer the sword-and-shield.
namespace TeamUI {
// Same row only. The existing system buttons and Edit retain their original slots.
int Pair(unsigned long long used,unsigned long long reserved) {
    if (!used) return -1;
    int limit=columns;
    while (limit<buttonCount && (used>>limit)) limit=std::min(limit+columns,buttonCount);
    for (int i=0;i<limit;++i) {
        const int slot=(30+i)%limit;
        if (slot%columns!=columns-1 && slot+1<limit && !((used|reserved)&(3ull<<slot))) return slot;
    }
    return headerPlace;
}
int Entry(uintptr_t image,const Controls& all,bool interactive,bool down) {
    unsigned long long used=0;
    for (auto button: all.slots) {
        if (!button || !At<BYTE>(button,0x98)) continue;
        const int slot=Cell(At<int>(button,0x9c),At<int>(button,0xa0));
        if (slot>=0) used|=1ull<<slot;
    }
    const bool paired=all.teamTitle && Button(image,all.teamEntry);
    unsigned long long reserved=0;
    if (paired) for (auto button:all.extra) {
        if (!button || !At<BYTE>(button,0x98)) continue;
        const int slot=Cell(At<int>(button,0x9c),At<int>(button,0xa0));
        if (slot>=0) reserved|=1ull<<slot;
    }
    const int place=paired?Pair(used,reserved):Choose(used);
    const bool steady=place==ui.entryPlace && paired==ui.paired;
    if (!steady) ui.armed=NoEvent;
    ui.entryPlace=place;
    ui.paired=paired;
    const bool normalVisible=At<BYTE>(all.entry,0x98)!=0;
    const bool teamVisible=paired && At<BYTE>(all.teamEntry,0x98)!=0;
    Show(all.entry,place>=0);
    Show(all.title,place>=0);
    Show(all.teamEntry,paired && place>=0);
    Show(all.teamTitle,paired && place>=0);
    if (place<0) return NoEvent;
    if (place==headerPlace) {
        // The menu title starts at x=176. The two 35+50 groups end at x=174.
        Move(image,all.entry,paired?3:18,paired?1:3);
        Move(image,all.title,paired?38:54,15);
        if (paired) {
            Move(image,all.teamEntry,89,1);
            Move(image,all.teamTitle,124,15);
        }
    } else {
        const int x=20+53*(place%columns), y=54+54*(place/columns);
        Move(image,all.entry,x+7,y+1);
        Move(image,all.title,x+1,y+40);
        if (paired) {
            Move(image,all.teamEntry,x+60,y+1);
            Move(image,all.teamTitle,x+54,y+40);
        }
    }
    if (!steady || !interactive) return NoEvent;
    if (normalVisible && (Click(image,all.entry,Open,down) || Click(image,all.title,Open,down))) return Open;
    if (teamVisible && (Click(image,all.teamEntry,OpenTeam,down) || Click(image,all.teamTitle,OpenTeam,down))) return OpenTeam;
    return NoEvent;
}
} // namespace TeamUI
bool Visit(uintptr_t image,bool interactive) {
    auto root=At<uintptr_t>(image,GameNotice::uiRootRva);
    auto w=root?WideOption::First(root,offset):0;
    if (!w || At<uintptr_t>(w)!=image+0x0664bf20 || At<uintptr_t>(w,0x360)!=image+0x0664c1b0) return false;
    const auto layout=At<uintptr_t>(w,0x370);
    const auto table=layout?At<uintptr_t>(layout,0x40):0;
    Controls all{};
    all.Read(table);
    const auto entry=all.entry,title=all.title;
    if (!Button(image,entry) || !title || !all.widgets[Heading]) return false;
    if (ui.window!=w || ui.table!=table) { ui={};ui.window=w;ui.table=table; }
    if (WideOption::QueuedClose(root,w) || At<BYTE>(w,0x3ac)) {
        Hide(image,all); Show(entry,false);Show(title,false);
        ui={};
        return false;
    }
    const auto& view=task.view;
    const bool down=interactive && Down(VK_LBUTTON);
    int hit=NoEvent;
    if (!view.open) {
        if (ui.panel || At<BYTE>(all.widgets[Heading],0x98)) Hide(image,all);
        hit=TeamUI::Entry(image,all,interactive,down);
    } else {
        Show(all.teamEntry,false);Show(all.teamTitle,false);
        auto& controls=all.widgets;
        for (int i=0;i<Count;i++) {
            auto c=controls[i];
            // A missing optional decoration must not lock the user out of the settings.
            if (!c && i>ActiveTab) continue;
            if (!c || (widgetKinds[i].button && !Button(image,c)) ||
                (widgetKinds[i].box && At<uintptr_t>(c)!=image+0x073fa548)) {
                Hide(image,all);task.fault=true;return false;
            }
        }
        Show(entry,false);Show(title,false);
        Originals(image,all,true);
        const bool update=ui.serial!=view.serial;
        const int height=HeightIndex(w);
        const bool solo=view.icon[0]>=0 && view.icon[1]<0;
        for (int i=0;i<Count;i++) {
            auto c=controls[i];
            if (!c) continue;
            const auto& v=view.widget[i];
            const int y=menuY[i][height];
            const bool visible=i>=Backdrop ? i==Backdrop+height : (v.show && y>=0);
            if (!visible) { Show(c,false); continue; }
            int x=At<int>(c,0x9c);
            if (i==ActiveTab) x=18+84*view.tab;
            if (i==SkillPlate) x=solo?130:25;
            if (i==SkillA) x=solo?166:61;
            Move(image,c,x,y);
            Show(c,true);
            if (widgetKinds[i].box) {
                const bool checked=At<BYTE>(c,0x840)!=0;
                if (!update && interactive && checked!=v.checked) hit=i;
                if (checked!=v.checked) *reinterpret_cast<volatile BYTE*>(c+0x840)=v.checked?1:0;
            } else if (widgetKinds[i].button) {
                if (update) Caption(image,c,v.text);
                else if (interactive && i!=RiskSale && i!=RiskBreak && Click(image,c,i,down))
                    hit=i==ActiveTab ? view.tab : i;
            }
        }
        // Images and button text change together on the foreground UI thread.
        // Retain no image handles after this frame. Inactive jobs never receive input.
        for (int i=0;i<iconCount;++i) {
            const auto c=all.icons[i];
            if (!c) continue;
            const int slot=i==view.icon[0]?0:i==view.icon[1]?1:-1;
            if (slot<0) { Show(c,false);continue; }
            Move(image,c,solo?131:26+210*slot,menuY[SkillPlate][height]+1);
            Show(c,true);
            if (!update && interactive && Click(image,c,SkillA+slot,down)) hit=SkillA+slot;
        }
        ui.serial=view.serial;
    }
    if (hit!=NoEvent && (!ui.latched || IsBox(hit))) task.event=hit;
    ui.latched=hit!=NoEvent || (down && ui.latched);
    ui.down=down;
    if (!down) ui.armed=NoEvent;
    return true;
}
void __cdecl OnFrame(const void*,void*) {
    if (InterlockedCompareExchange(&phase,Running,Queued)!=Queued) return;
    __try {
        const auto api=GameNotice::runtime;
        if (api && !InterlockedCompareExchange(&GameNotice::stopping,0,0) &&
            GetCurrentThreadId()==task.owner) {
            const auto image=reinterpret_cast<uintptr_t>(api->moduleBase());
            if (image && image==reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr))) {
                const bool focus=GetForegroundWindow()==task.window && !IsIconic(task.window);
                task.seen=Visit(image,focus);
                InterlockedExchange(&inMenu,task.seen);
                if (task.seen && focus && task.event==NoEvent && GetTickCount64()<task.until) {
                    InterlockedExchange(&phase,Queued);
                    if (api->enqueue(OnFrame,nullptr)==US100_OK) return;
                }
            }
        }
    } __except(EXCEPTION_EXECUTE_HANDLER) { task.fault=true; task.seen=false; }
    if (task.fault || !task.seen) InterlockedExchange(&inMenu,0);
    InterlockedExchange(&phase,Done);
}
// Pump publishes a new value snapshot only for a dirty view. Never carry
// input, identity or timing fields from the previous frame request.
void Schedule(const ShortcutHostV1& host) {
    if (!host.character || !GameNotice::runtime || !GameReady(host.foreground)) return;
    task.window=host.foreground;
    task.owner=GetWindowThreadProcessId(host.foreground,nullptr);
    task.role=host.character;
    task.until=GetTickCount64()+45;
    task.seen=false;
    task.fault=false;
    task.event=NoEvent;
    InterlockedExchange(&phase,Queued);
    if (GameNotice::runtime->enqueue(OnFrame,nullptr)!=US100_OK) InterlockedExchange(&phase,Idle);
}
} // namespace HelperMenu
