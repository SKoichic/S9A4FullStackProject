#pragma once
// Included within HelperMenu. All addresses come from Controls::Read on this UI frame.
namespace TeamUI {
constexpr int Title=0, Roster=1, PickTab=2, RecordTab=3, RosterActive=4, PickActive=5,
              Member=6, Selected=12, Details=18, Status=24, BackOut=25, Rest=26, Commit=27,
              LineTop=28, LineBottom=30, Plate=32, GrowthActive=38;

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
bool Installed(uintptr_t image,const Controls& all) {
    // An older XUI without the new controls still has the regular helper.
    if (!all.teamTitle || !Button(image,all.teamEntry) || !all.team[Title] || !Button(image,all.team[GrowthActive])) return false;
    for (int i=Roster;i<=Commit;++i) if (!Button(image,all.team[i])) return false;
    return true;
}

int Entry(uintptr_t image,const Controls& all,bool interactive,bool down) {
    unsigned long long used=0;
    for (auto button: all.slots) {
        if (!button || !At<BYTE>(button,0x98)) continue;
        const int slot=Cell(At<int>(button,0x9c),At<int>(button,0xa0));
        if (slot>=0) used|=1ull<<slot;
    }
    const bool paired=Installed(image,all);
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

// Compact menus use the same six buttons. Growth details remain available by
// selecting a profession on the progress page; only the secondary line is hidden.
constexpr int positions[7][8]={
    // tabs, first card, row stride, summary, footer, top rule, bottom rule, secondary offset
    {45, 71,26,148,174, -1, -1,-1},
    {49, 83,38,194,228, 77,223,-1},
    {54, 81,54,244,272, 80,270,26},
    {54,100,62,290,326, 89,320,26},
    {54,108,78,340,380, 92,374,26},
    {54,117,91,386,434, 97,426,26},
    {54,126,105,434,488,102,478,26}
};
int Y(int i,int height) {
    const int* y=positions[height];
    if (i==Title) return y[0]+4;
    if (i<Member || i==GrowthActive) return y[0];
    if (i<Status) {
        if (i>=Details && y[7]<0) return -1;
        return y[1]+((i-Member)%6/2)*y[2]+(i>=Details?y[7]:0);
    }
    if (i==Status) return y[3];
    if (i<=Commit) return y[4];
    if (i<LineBottom) return y[5];
    if (i<Plate) return y[6];
    return y[7]<0 ? -1 : y[1]+(i-Plate)/2*y[2]+24;
}
void Draw(uintptr_t image,uintptr_t w,const Controls& all,bool interactive,bool down,int& hit) {
    const auto& view=task.view;
    const int height=HeightIndex(w);
    const bool update=ui.serial!=view.serial || ui.teamHeight!=height;
    if (update) ui.armed=NoEvent;
    for (int i=0;i<Count;++i) Show(all.widgets[i],i==Backdrop+height);
    for (auto c:all.icons) Show(c,false);
    for (int i=0;i<teamCount;++i) {
        auto c=all.team[i];
        if (!c) continue;
        const auto& v=view.widget[i];
        const int y=Y(i,height);
        if (y<0 || !v.show) { Show(c,false);continue; }
        Move(image,c,At<int>(c,0x9c),y);
        Show(c,true);
        if ((i>=Roster && i<=Commit) || i==GrowthActive) {
            if (update) Caption(image,c,v.text);
            else if (interactive && (i<Details || i>Status) && Click(image,c,teamEvent+i,down))
                hit=teamEvent+i;
        }
    }
    // These are separate read-only XUI images. No click is forwarded to the buff editor.
    for (int k=0;k<badgeCount;++k) {
        const auto c=all.badges[k];
        if (!c) continue;
        int slot=-1;
        if (height>=2)
            for (int j=0;j<6;++j) if (view.badges[j]==k+1) { slot=j;break; }
        if (slot<0) { Show(c,false); continue; }
        Move(image,c,24+210*(slot%2),Y(Details+slot,height)-2);
        Show(c,true);
    }
    ui.teamHeight=height;
    ui.serial=view.serial;
}
} // namespace TeamUI
