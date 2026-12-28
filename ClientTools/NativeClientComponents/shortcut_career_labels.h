#pragma once
// Include after shortcut_menu.h. Game thread only, with the host's checked
// 38.9.12.0 image and the active work's two independently confirmed capabilities.
// Do not request clicks or keep any native object past this callback.
namespace ShortcutCareerLabels {
using WideView::At;

inline uintptr_t FiveSlots(uintptr_t page) {
    // The same group as the native click search at 0094634F..00946452.
    const auto head=At<uintptr_t>(page,0xE8);
    if (!head || At<BYTE>(head,0x19)!=1) return 0;
    auto node=At<uintptr_t>(head,8);
    for (int i=0; node && node!=head && i<16; ++i) {
        if (At<BYTE>(node,0x19)) break;
        const auto key=At<int>(node,0x20);
        if (key==5) {
            const auto first=At<uintptr_t>(node,0x30),end=At<uintptr_t>(node,0x38);
            return first && !(first%8) && end>=first && end-first==5*16 ? first : 0;
        }
        node=At<uintptr_t>(node,key>5 ? 0 : 0x10);
    }
    return 0;
}

// A2 is the creation window. Depth 2 is the actual branch chooser. Never
// inspect the retained-window list or the separate town change-job dialog.
inline bool Apply(uintptr_t image,bool gunner5,bool priest5) {
    if ((!gunner5 && !priest5) || !image || !GameNotice::runtime ||
        image!=reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr)) ||
        image!=reinterpret_cast<uintptr_t>(GameNotice::runtime->moduleBase()) ||
        InterlockedCompareExchange(&GameNotice::stopping,0,0)) return false;
    const auto manager=At<uintptr_t>(image,GameNotice::uiRootRva);
    constexpr uintptr_t list=0x1F0 + 32*0xA2;
    if (!manager) return false;
    const auto windows=At<uintptr_t>(manager,list);
    if (!windows || windows%8 || At<uintptr_t>(manager,list+8)!=windows+8) return false;
    const auto window=WideOption::First(manager,list);
    if (!window || At<uintptr_t>(window)!=image+0x06089C88 ||
        At<uintptr_t>(window,0x360)!=image+0x06089F18 ||
        At<int>(window,0x3A8)!=2 || WideOption::QueuedClose(manager,window)) return false;
    const auto first=At<uintptr_t>(window,0x3C0),end=At<uintptr_t>(window,0x3C8);
    if (!first || first%8 || end<first || (end-first)%8 || end-first<24 || end-first>64) return false;
    const auto page=At<uintptr_t>(first,2*8);
    if (!page || At<uintptr_t>(page)!=image+0x0608A058 ||
        At<uintptr_t>(page,8)!=window || At<int>(page,0xF8)!=5) return false;
    const int job=At<int>(page,0xFC), selected=At<int>(page,0x100);
    if (!((job==5 && gunner5) || (job==14 && priest5)) || selected<0 || selected>4) return false;
    const auto slots=FiveSlots(page);
    if (!slots) return false;
    uintptr_t buttons[5]{};
    for (int i=0;i!=5;++i) {
        const auto c=At<uintptr_t>(slots,i*16);
        if (!HelperMenu::Button(image,c) || At<BYTE>(c,0x98)!=1) return false;
        for (int j=0;j<i;++j) if (buttons[j]==c) return false;
        buttons[i]=c;
    }
    // Compare exactly two characters. 04A32516..04A32554 distinguishes the
    // inline buffer from a previously allocated name even after reuse.
    const auto fifth=buttons[4];
    if (At<uintptr_t>(fifth,0x538)!=2) return false;
    const auto capacity=At<uintptr_t>(fifth,0x540);
    if (capacity<7) return false;
    const auto name=capacity<8 ? fifth+0x528 : At<uintptr_t>(fifth,0x528);
    if (!name || name%2 || At<wchar_t>(name)!=L'未' || At<wchar_t>(name,2)!=L'定' ||
        At<wchar_t>(name,4)!=0) return false;
    // Caption is the only UI operation. No change to the selected index,
    // visible/enabled flags, input, job or C5. The detail titles are
    // CNUIControlText, never feed them to the CNButton-only helper.
    HelperMenu::Caption(image,fifth,job==5 ? L"协战师" : L"蓝拳使者");
    return true;
}

inline bool Frame(uintptr_t image,bool gunner5,bool priest5) {
    __try { return Apply(image,gunner5,priest5); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
} // namespace ShortcutCareerLabels
