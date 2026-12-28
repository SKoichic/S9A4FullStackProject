#pragma once
// Drawing and hit boxes share a single 1040 by 700 coordinate system.
// Included inside CompanionWindow. Only display values from the worker snapshot.
struct Painter {
    HDC dc;
    void Tile(int x,int y,int w,int h,COLORREF fill,COLORREF edge,int radius=8){
        RECT r=Box(x,y,w,h);
        if(r.right<=r.left||r.bottom<=r.top)return;
        HBRUSH brush=CreateSolidBrush(fill);
        if(!radius && fill==edge)FillRect(dc,&r,brush);
        else {
            HPEN pen=CreatePen(PS_SOLID,Size(1),edge);
            auto op=SelectObject(dc,pen),ob=SelectObject(dc,brush);
            RoundRect(dc,r.left,r.top,r.right,r.bottom,Size(radius*2),Size(radius*2));
            SelectObject(dc,ob);SelectObject(dc,op);
            DeleteObject(pen);
        }
        DeleteObject(brush);
    }
    void Fill(int x,int y,int w,int h,COLORREF color){Tile(x,y,w,h,color,color,0);}
    void Label(int x,int y,int w,int h,const wstring& text,int size=15,COLORREF color=Light,
               bool strong=false,UINT align=DT_LEFT){
        if(text.empty())return;
        RECT area=Box(x,y,w,h);
        auto old=SelectObject(dc,Font(size,strong));
        SetTextColor(dc,color);
        DrawTextW(dc,text.c_str(),int(text.size()),&area,DT_SINGLELINE|DT_VCENTER|DT_NOPREFIX|DT_END_ELLIPSIS|align);
        SelectObject(dc,old);
    }
    void FitLabel(int x,int y,int w,int h,const wstring& text,int size,COLORREF color,
                  bool strong=false,UINT align=DT_LEFT){
        if(text.empty())return;
        const RECT r=Box(x,y,w,h);
        for(;size>12;--size){
            auto old=SelectObject(dc,Font(size,strong));
            SIZE extent{};
            BOOL ok=GetTextExtentPoint32W(dc,text.c_str(),int(text.size()),&extent);
            SelectObject(dc,old);
            if(ok && extent.cx+Size(3)<=r.right-r.left)break;
        }
        Label(x,y,w,h,text,size,color,strong,align);
    }
    void Lines(int x,int y,int w,int h,const wstring& text,int size,COLORREF color){
        RECT area=Box(x,y,w,h);
        auto old=SelectObject(dc,Font(size));
        SetTextColor(dc,color);
        DrawTextW(dc,text.c_str(),int(text.size()),&area,DT_WORDBREAK|DT_NOPREFIX|DT_END_ELLIPSIS);
        SelectObject(dc,old);
    }
    void Icon(int x,int y,int n,int type,COLORREF color){CompanionGlyph::Mark(dc,X(x),Y(y),Size(n),type,color);}
    void Art(int x,int y,int n,int role,bool active=false){CompanionGlyph::Crest(dc,X(x),Y(y),Size(n),role,active);}
    void Zone(int key,int x,int y,int w,int h,bool enabled=true){
        if(enabled)ui.hits.push_back({key,Box(x,y,w,h)});
    }
    bool Over(int key)const{return ui.hover==key || ui.keyboard==key;}
    void Symbol(int key,int x,int y,int n,int glyph,bool enabled=true,COLORREF color=Muted){
        if(enabled && Over(key))Tile(x,y,n,n,Raised,Line,6);
        int icon=n<30 ? 15 : 19;
        Icon(x+(n-icon)/2,y+(n-icon)/2,icon,glyph,enabled?(Over(key)?Light:color):RGB(89,112,138));
        Zone(key,x,y,n,n,enabled);
    }
    void Button(int key,int x,int y,int w,int h,const wstring& text,bool enabled,bool main=false,bool danger=false){
        bool over=enabled && Over(key);
        COLORREF bg=enabled?(main?(danger?Warning:(over?Amber:Gold)):(over?RGB(44,67,90):Raised)):RGB(30,45,63);
        if(enabled && ui.pressed==key)bg=main?RGB(216,178,114):Line;
        COLORREF edge=enabled?(main?bg:over?Gold:RGB(74,97,121)):Line;
        Tile(x,y,w,h,bg,edge,7);
        Label(x+6,y,w-12,h,text,16,!enabled?Quiet:main?Base:danger?Warning:Light,true,DT_CENTER);
        Zone(key,x,y,w,h,enabled);
    }
    void Bar(int x,int y,int w,int value,COLORREF tint){
        Tile(x,y,w,6,Line,Line,3);
        int length=MulDiv(w,std::clamp(value,0,100),100);
        if(length>0)Tile(x,y,length,6,tint,tint,3);
    }
    void Header(){
        const auto& v=ui.view;
        Fill(0,0,BaseW,66,Top);Fill(0,65,BaseW,1,Line);
        Art(26,10,46,0,true);
        Label(84,9,116,49,L"智能队友",23,Light,true);
        Fill(206,22,1,22,Line);
        Label(224,14,208,38,v.loaded?L"角色  Lv."+Num(v.ownerlv):Busy()?L"正在读取角色":L"角色资料暂不可用",15,Muted);
        COLORREF status=v.blocked?Warning:Busy()||!v.loaded?Muted:v.formed?Good:Gold;
        wstring text=v.blocked?L"资料已失效":!v.loaded?L"尚未同步":v.formed?L"已组队  ·  "+Num(Count(v.party))+L" 位":L"未与队友组队";
        Tile(648,17,164,32,Inner,Line,16);
        Tile(663,29,8,8,status,status,4);
        Label(680,17,124,32,text,14,status,true);
        Symbol(Reload,829,15,36,2,!Busy());
        Symbol(Smaller,873,15,36,9);
        Symbol(Larger,913,15,36,3);
        Fill(959,23,1,20,Line);
        Symbol(Exit,975,13,40,1);
        Label(28,73,98,34,L"我的阵容",19,Light,true);
        Label(127,74,110,32,v.loaded ? L"已选  "+Num(Count(v.members))+L" / "+Num(v.capacity):Busy()?L"等待读取":L"请刷新",14,Muted);
        if(v.loaded){
            if(v.dirty)Label(244,74,207,32,v.formed?L"阵容已改动 · 待更新":L"阵容已改动 · 待保存",14,Gold,true);
            else if(!v.editable && !v.blocked)Label(244,74,207,32,L"仅查看 · 回到城镇后可编辑",14,Muted);
            wstring roster=v.formed?L"实际在队    "+Members(v.party,true):L"已保存    "+Members(v.saved,true);
            if(v.blocked)roster=L"上次记录    "+Members(v.saved,true);
            FitLabel(457,74,555,32,roster,15,v.formed&&!v.blocked?Good:Muted,false,DT_RIGHT);
        }
        for(int i=0;i<3;++i){
            int x=28+i*332, id=v.members[i];
            bool locked=v.loaded && i>=v.capacity, active=ui.slot==i&&!locked&&v.loaded&&!v.blocked;
            bool available=!Busy() && !v.blocked && v.loaded && (Valid(id)||(!locked && i<=Count(v.members)));
            COLORREF bg=active?RGB(34,48,63):locked?RGB(17,31,48):Over(Slot+i)&&available?Raised:Surface;
            Tile(x,110,320,97,bg,active?Gold:available&&Over(Slot+i)?Quiet:Line,9);
            if(active)Tile(x+12,110,49,3,Gold,Gold,2);
            Label(x+14,119,30,24,L"0"+Num(i+1),13,active?Gold:Quiet,true);
            Zone(Slot+i,x,110,320,97,available);
            if(Valid(id)){
                auto& p=profiles[id];
                Art(x+38,131,56,p.role,active);
                FitLabel(x+98,121,174,31,Name(id),19,Light,true);
                FitLabel(x+98,152,150,23,FamilyName(id)+L" · "+p.profession,14,Muted);
                Label(x+249,152,54,23,v.level[id]?L"Lv."+Num(v.level[id]):L"—",13,active?Gold:Muted,false,DT_RIGHT);
                Label(x+98,177,139,21,v.blocked?L"上次资料":locked?L"等级不足，请移除":!Ready()?L"仅查看":active?L"当前编辑位置":L"点击切换位置",13,locked?Warning:active?Gold:Quiet);
                Label(x+234,177,69,21,InParty(id)?L"在队":RoleName(p.role),13,InParty(id)?Good:Tint(p.role),true,DT_RIGHT);
                Symbol(Remove+i,x+274,121,34,9,Ready(),Warning);
            }else if(locked || !v.loaded){
                Icon(x+53,143,30,4,Quiet);
                Label(x+101,128,202,28,locked?L"尚未解锁":Busy()?L"等待读取":L"资料暂不可用",17,Muted,true);
                Label(x+101,158,204,26,locked?L"角色 Lv."+Num(i==1?30:60)+L" 解锁":Busy()?L"正在读取阵容":L"请刷新后重试",14,Quiet);
            }else {
                Tile(x+43,136,46,46,Inner,active?GoldDark:Line,22);
                Icon(x+55,148,22,3,active?Gold:Muted);
                Label(x+105,127,206,30,Ready()&&active?L"选择队友":L"空闲位置",17,active?Gold:Light,true);
                Label(x+105,157,206,27,v.blocked?L"请刷新后重试":!Ready()?L"暂不可编辑":active?L"从下方名册添加":available?L"点击选中此位置":L"请先填满前面的位置",14,Muted);
            }
        }
    }
    void Roster(){
        const auto& v=ui.view;
        bool enabled=v.loaded&&!v.blocked&&!Busy();
        Tile(28,226,568,376,Surface,Line,10);
        Label(48,239,93,34,L"职业名册",19,Light,true);
        Label(143,240,82,32,Num(int(ui.results.size()))+L" 位",14,Quiet);
        Tile(254,239,322,36,Inner,ui.editing?Gold:Line,7);
        Icon(266,248,18,0,Muted);
        if(!ui.editing)Label(293,239,244,36,*ui.query?ui.query:L"三觉名、已读自定义名或职业",14,*ui.query?Light:Quiet);
        Zone(SearchBox,254,239,322,36,enabled);
        if(*ui.query)Symbol(EraseQuery,544,243,28,1,enabled);
        for(int i=0;i<4;++i){
            int x=48+i*66; bool selected=i==ui.role;
            if(selected || Over(Role+i))Tile(x,286,60,31,selected?RGB(60,58,54):Raised,selected?GoldDark:Line,6);
            Label(x,286,60,31,i?RoleName(i):L"全部",14,selected?Gold:Muted,selected,DT_CENTER);
            Zone(Role+i,x,286,60,31,enabled);
        }
        Tile(390,286,186,31,ui.menu||Over(FamilyMenu)?Raised:Inner,ui.menu?GoldDark:Line,6);
        Label(404,286,133,31,ui.family>=0?families[ui.family].name:L"全部职业系",14,Light);
        Icon(550,294,15,ui.menu?11:8,Muted);
        Zone(FamilyMenu,390,286,186,31,enabled);
        if(ui.results.empty()){
            Icon(294,373,34,0,Quiet);
            Label(48,416,528,32,L"没有符合条件的队友",17,Muted,true,DT_CENTER);
            Button(ClearAll,245,467,134,36,L"重置筛选",enabled);
        }
        for(int i=0;i<Rows;++i){
            int index=ui.page*Rows+i;
            if(index>=int(ui.results.size()))break;
            int id=ui.results[index], pos=At(id), y=326+i*45;
            auto& p=profiles[id];
            bool selected=v.loaded && v.focus==id;
            if(selected || (enabled&&Over(Person+id)))
                Tile(42,y,540,43,selected?RGB(37,57,76):Raised,selected?GoldDark:Raised,6);
            else Fill(50,y+43,522,1,Line);
            Art(54,y+5,33,p.role,selected);
            FitLabel(96,y,150,43,Name(id),16,selected?Gold:Light,true);
            FitLabel(252,y,84,43,p.profession,15,Light);
            FitLabel(341,y,78,43,families[p.job].name,14,Muted);
            Label(422,y,38,43,RoleName(p.role),14,Tint(p.role));
            Label(461,y,52,43,v.level[id]>0?L"Lv."+Num(v.level[id]):L"—",13,Muted,false,DT_RIGHT);
            if(pos>=0)Label(515,y,57,43,L"第"+Num(pos+1)+L"位",13,Gold,true,DT_CENTER);
            else Icon(548,y+14,15,6,selected?Gold:Quiet);
            Zone(Person+id,42,y,540,43,enabled);
        }
        Label(48,558,366,32,L"未读取的职业显示三觉名，选中可查看当前名字",13,Quiet);
        Symbol(Older,424,557,32,7,enabled&&ui.page>0);
        Label(456,557,83,32,Num(ui.page+1)+L" / "+Num(Pages()),14,Light,true,DT_CENTER);
        Symbol(Newer,542,557,32,6,enabled&&ui.page+1<Pages());
    }
    void Detail(){
        auto& v=ui.view;
        Tile(612,226,400,376,Surface,Line,10);
        if(!v.loaded||!Valid(v.focus)||v.blocked){
            Art(776,290,72,0,false);
            Label(632,379,360,38,v.blocked?L"请重新读取队伍资料":Busy()?L"正在读取队员资料":L"暂时没有队员资料",19,Light,true,DT_CENTER);
            Label(632,421,360,32,Busy()?L"读取完成后会自动显示":L"点击右上角刷新后再试",15,Muted,false,DT_CENTER);
            return;
        }
        int id=v.focus;
        auto& p=profiles[id];
        Art(632,244,64,p.role,true);
        FitLabel(708,236,201,34,Name(id),21,Light,true);
        Button(NameOpen,918,239,74,34,L"改名",Ready() && CompanionModel::CanRename(v,id));
        FitLabel(708,270,202,22,FamilyName(id)+L" · "+p.profession+L" · "+RoleName(p.role),14,Muted);
        Label(916,274,74,20,v.detail?L"Lv."+Num(v.lv):L"—",16,Tint(p.role),true,DT_RIGHT);
        const bool known=CompanionModel::KnownName(v,id);
        wstring identity=known?(CompanionModel::Custom(v,id)?L"三觉名  "+DefaultFor(id):L"使用三觉名"):L"等待读取名字";
        FitLabel(708,292,201,21,identity,13,Quiet);
        Label(916,296,74,18,InParty(id)?L"实际在队":At(id)>=0?L"已选":L"",13,InParty(id)?Good:Gold,true,DT_RIGHT);
        Fill(632,318,360,1,Line);
        if(v.detail){
            bool capped=v.lv>=v.ownerlv;
            Label(632,328,110,24,L"成长经验",15,Light,true);
            Label(742,328,250,24,v.lv>=100?L"已满级":capped?L"已达角色等级":Num(v.xp)+L" / 100",
                14,capped?Good:Muted,false,DT_RIGHT);
            Bar(632,360,360,capped?100:v.xp,Good);
            Label(632,374,131,27,L"参战  "+Num(v.runs)+L" 场",14,Muted);
            Label(763,374,229,27,L"有效战斗  "+ClockText(v.secs),14,Muted,false,DT_RIGHT);
            Label(632,408,155,27,L"随行装备",15,Light,true);
            Label(787,408,205,27,L"第 "+Num(v.tier)+L" 档  /  9",15,Gold,true,DT_RIGHT);
            for(int i=0;i<9;++i){
                auto col=i<v.tier?Gold:Line;
                Tile(632+i*40,442,36,7,col,col,3);
            }
            if(v.nextlv>0 && v.nextsec>0){
                Label(632,458,362,26,L"下档常规条件   Lv."+Num(v.nextlv)+L" · 有效战斗 "+ClockText(v.nextsec),14,Light);
                Label(632,485,362,23,v.tier<7?L"等级提升可提前升档，最高提前至第 7 档":L"等级与累计有效战斗时间都达标后升档",13,Quiet);
            }else{
                Label(632,458,360,27,L"装备已达最高档",15,Gold,true);
                Label(632,485,360,23,L"更换队员或解散队伍都会保留个人成长",13,Muted);
            }
            Label(632,507,362,22,L"有效参战获得经验，每 100 点升 1 级，最高与你同级",13,Quiet);
        }else{
            Label(632,394,360,33,Busy()?L"正在读取成长记录…":L"成长资料暂不可用",16,Muted,false,DT_CENTER);
            if(!Busy())Label(632,430,360,30,L"重新选择该队员或刷新后再试",14,Quiet,false,DT_CENTER);
        }
        int old=At(id);
        wstring target=L"第 "+Num(ui.slot+1)+L" 位";
        bool occupied=Valid(v.members[ui.slot]);
        wstring caption=old==ui.slot?L"移出阵容":old>=0?
            (occupied?L"与"+target+L"对调":L"已在第 "+Num(old+1)+L" 位"):
            (occupied?L"替换"+target+L"的"+Name(v.members[ui.slot]):L"加入"+target);
        if(!v.editable&&!Busy())caption=L"当前仅可查看";
        Button(Assign,632,536,360,44,caption,CanPick(),false,old==ui.slot);
    }
    void Footer(){
        auto& v=ui.view;
        Fill(0,620,BaseW,80,Top);Fill(0,620,BaseW,1,Line);
        COLORREF color=v.warning||v.blocked?Warning:Busy()?Muted:v.dirty?Gold:v.formed?Good:Light;
        Fill(28,643,3,35,color);
        wstring main=v.message[0]?wstring(v.message):L"在城镇选好阵容后，点击组队开始同行";
        if(ui.sending)main=ui.sent==Op::Rename?L"正在保存名字，请稍候…":ui.sent==Op::Focus?L"正在读取队员资料…":L"正在提交，请稍候…";
        Label(44,632,596,28,main,15,color,true);
        wstring hint=v.blocked?L"资料可能已变化，请先刷新并核对当前角色。":
            v.formed?L"在城镇可从队伍框查看队员资料。关窗不会解散，解散保留成长。":
            L"保存后不会自动组队。支持的地下城可同行，重登需在城镇重新组队。";
        Label(44,661,598,24,hint,13,Muted);
        if(v.formed)Button(Leave,666,638,155,44,L"解散队伍",!Busy()&&v.canDisband,false,true);
        else Button(Write,666,638,155,44,L"保存阵容",!Busy()&&v.canSave);
        Button(Join,835,638,177,44,v.formed?(v.dirty?L"更新队伍":L"已组队"):v.dirty?L"保存并组队":L"组队",!Busy()&&v.canForm,true);
    }
    void Popup(){
        ui.hits.clear();
        Tile(286,321,290,265,Inner,GoldDark,8);
        for(int i=0;i<=familyCount;++i){
            int x=294+(i/9)*138,y=329+(i%9)*28;
            bool chosen=ui.family==i-1;
            if(chosen||Over(Family+i))Tile(x,y,135,27,chosen?RGB(62,59,53):Raised,chosen?GoldDark:Raised,4);
            Label(x+11,y,120,27,i?families[i-1].name:L"全部职业系",14,chosen?Gold:Light,chosen);
            Zone(Family+i,x,y,135,27);
        }
    }
    void NameDialog(){
        const auto& e=ui.nick;
        const auto& v=ui.view;
        const int id=ui.ask.id;
        if(!Valid(id))return;
        const bool custom=CompanionModel::Custom(v,id);
        const bool reset=e.review && !ui.ask.name[0];
        const bool valid=Ready() && v.owner==ui.ask.owner && v.serial==ui.ask.serial &&
                         CompanionModel::CanRename(v,id);
        const bool filled=e.text[0] && e.error.empty() && !e.composing && e.bytes>0 && e.bytes<=12;
        Tile(255,161,530,391,Base,Base,14);
        Tile(260,154,520,391,Surface,GoldDark,12);
        Art(286,178,50,profiles[id].role,true);
        Label(351,174,293,35,!e.review?L"修改队友名字":reset?L"确认恢复三觉名？":L"确认新名字？",22,Light,true);
        FitLabel(352,209,275,23,FamilyName(id)+L"  ·  "+profiles[id].profession,14,Muted);
        Label(631,180,119,29,InParty(id)?L"实际在队":At(id)>=0?L"已选 · 未在队":L"未在队",
              14,InParty(id)?Good:Muted,true,DT_RIGHT);
        Fill(288,245,464,1,Line);
        Label(289,254,84,35,L"当前名字",15,Muted);
        FitLabel(381,254,369,35,Saved(id),18,Light,true);
        if(e.review){
            Tile(288,298,464,53,Inner,GoldDark,7);
            Label(301,298,78,53,reset?L"三觉名":L"新名字",15,Gold,true);
            FitLabel(381,298,353,53,reset?DefaultFor(id):wstring(ui.ask.name),20,Amber,true);
            Label(289,363,460,26,reset?L"将删除这个职业的自定义名，恢复三觉名。":L"仅保存这个职业的新名字，成长和装备保持不变。",15,Light);
            Label(289,393,460,26,v.dirty?L"当前阵容草稿会保留，本次不会一并保存。":
                  InParty(id)?L"队员仍在队中，保存成功后更新名字。":L"改名不会让队员加入队伍。",14,v.dirty?Gold:Muted);
            Button(NameBack,288,475,136,42,L"返回编辑",true);
            Button(CancelDialog,481,475,106,42,L"取消",true);
            Button(NameCommit,599,475,153,42,reset?L"确认恢复":L"保存名字",valid,true);
        }else{
            const bool focused=e.field && GetFocus()==e.field;
            const bool warn=!e.composing && !e.error.empty() && (e.invalidPaste || (e.length>0 && Saved(id)!=e.text));
            Tile(288,298,464,53,Inner,focused?Gold:Line,7);
            Zone(NameField,288,298,464,53,valid);
            Fill(650,309,1,29,Line);
            wstring meter=e.composing?L"输入中":(e.invalidPaste || (!e.text[0] && e.length>0))?
                L"重新输入":Num(e.bytes)+L" / 12 字节";
            FitLabel(657,298,87,53,meter,14,e.bytes>12||e.invalidPaste?Warning:Muted,true,DT_CENTER);
            wstring hint=e.composing?L"请先选好输入法候选字":filled?L"格式可用，保存时会检查重名":e.error;
            FitLabel(289,359,462,27,hint,14,filled?Good:warn?Warning:Muted);
            Label(289,389,462,25,L"可用汉字、英文字母、数字和中点「·」，最多 12 字节。",14,Muted);
            FitLabel(289,418,462,25,L"三觉名   "+DefaultFor(id),14,Gold);
            Button(NameReset,288,475,136,42,L"恢复三觉名",valid && custom && !e.composing);
            Button(CancelDialog,481,475,106,42,L"取消",true);
            Button(NameReview,599,475,153,42,L"核对新名字",valid && filled,true);
        }
    }
    void Dialog(){
        ui.hits.clear();
        auto action=ui.ask;
        auto& v=ui.view;
        wstring title,detail,ok;
        bool danger=false;
        switch(action.op){
        case Op::Rename:break;
        case Op::Close:
            if(Writing() || v.blocked){
                title=L"操作结果尚未确认";
                detail=L"关窗不会撤回已发送的操作，未提交的草稿也会丢失。请重新打开窗口核对。";
                ok=L"仍然关闭";
            }else{
                title=L"放弃未保存的改动？";
                detail=L"关闭后将丢失本次草稿。已保存阵容、在队状态和个人成长不变。";
                ok=L"放弃并关闭";
            }
            danger=true;break;
        case Op::Refresh:
            title=L"重新读取阵容？";detail=L"刷新会舍弃本地草稿，重新读取已保存阵容和当前队伍。";
            ok=L"舍弃并刷新";danger=true;break;
        case Op::Form:
            title=v.formed?L"更新随行队伍？":L"与这些队员组队？";
            detail=L"阵容   "+Members(v.members)+L"\n确认后保存阵容，在城镇组队。支持的地下城沿用这支队伍，回城后仍在队。";
            ok=v.formed?L"确认更新":L"确认组队";break;
        case Op::Disband:
            title=L"解散当前队伍？";
            detail=L"实际在队   "+Members(v.party,true)+L"\n解散后不再随行。已保存阵容和队员成长保留，本次草稿不会自动保存。";
            ok=L"确认解散";danger=true;break;
        case Op::Save:
            title=L"保存空阵容？";detail=L"这会清空之前保存的成员选择，每位队员的成长和装备档位仍将保留。";
            ok=L"确认保存";danger=true;break;
        case Op::Put:
            title=L"替换第 "+Num(action.slot+1)+L" 位队员？";
            detail=L"将 "+Distinct(v.members[action.slot])+L" 换成 "+Distinct(action.id)+L"。此操作只改草稿，不会清除成长记录。";
            ok=L"替换队员";break;
        default:return;
        }
        // Dim only our own off-screen bitmap. Never capture the owner or the desktop.
        DIBSECTION section{};
        HGDIOBJ object=GetCurrentObject(dc,OBJ_BITMAP);
        if(object && GetObjectW(object,sizeof section,&section)==sizeof section &&
           section.dsBm.bmBits && section.dsBm.bmBitsPixel==32 &&
           section.dsBm.bmWidth==ui.w && section.dsBm.bmHeight==ui.h &&
           section.dsBm.bmWidthBytes==ui.w*4 && GdiFlush()){
            auto* pixels=static_cast<DWORD*>(section.dsBm.bmBits);
            for(int i=0;i<ui.w*ui.h;++i)pixels[i]=((pixels[i]&0x00FEFEFEu)>>1);
        }
        if(Naming()){NameDialog();return;}
        Tile(273,227,494,254,Base,Base,13);
        Tile(278,220,484,254,Surface,GoldDark,12);
        Fill(304,243,34,3,Gold);
        Label(304,256,436,37,title,21,Light,true);
        Lines(304,306,430,89,detail,16,Muted);
        Button(CancelDialog,459,406,121,42,L"取消",true);
        Button(ConfirmDialog,592,406,144,42,ok,true,true,danger);
    }
    void Draw(){
        SetBkMode(dc,TRANSPARENT);
        ui.hits.clear();
        Fill(0,0,BaseW,BaseH,Base);
        Header();Roster();Detail();Footer();
        if(ui.menu)Popup();
        if(Asking())Dialog();
        if(ui.keyboard && ui.keyboard!=NameField){
            for(const auto& z:ui.hits)if(z.key==ui.keyboard){
                RECT focus=z.rect;
                InflateRect(&focus,-Size(2),-Size(2));
                HBRUSH frame=CreateSolidBrush(Light); FrameRect(dc,&focus,frame); DeleteObject(frame);break;
            }
        }
        RECT edge{0,0,ui.w,ui.h};
        HBRUSH border=CreateSolidBrush(Line);FrameRect(dc,&edge,border);DeleteObject(border);
    }
};
