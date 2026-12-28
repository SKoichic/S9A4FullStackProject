#pragma once
// Inside CompanionWindow. Only this UI thread owns the EDIT and the uncommitted text.
// The model still owns names. A draft never replaces a row in the list or live party.
inline void Cycle(int delta);
inline bool CurrentNameTarget(){
    const auto& v=ui.view;
    return Naming() && Ready() && v.owner && ui.ask.owner==v.owner && ui.ask.serial==v.serial &&
           Valid(v.focus) && v.focus==ui.ask.id && CompanionModel::CanRename(v,v.focus);
}
inline bool ReadNameInput(){
    auto& e=ui.nick;
    e.text[0]=0;e.length=e.bytes=0;e.error.clear();
    if(!CurrentNameTarget() || !e.field || e.review)return false;
    if(e.composing)return false;
    const int n=GetWindowTextLengthW(e.field);
    e.length=n;
    if(e.invalidPaste)e.error=L"请完整输入一个名字，不要粘贴多行或超长文本";
    else if(!n)e.error=CompanionModel::Custom(ui.view,ui.ask.id)?
        L"清空不会恢复默认，请用下方「恢复三觉名」":L"请输入新名字，原有三觉名可以随时恢复";
    else if(n>=int(_countof(e.text)) || GetWindowTextW(e.field,e.text,_countof(e.text))!=n)
        e.error=L"名字过长或未完整读入，请缩短后重试";
    else {
        e.bytes=WideCharToMultiByte(54936,0,e.text,n,nullptr,0,nullptr,nullptr);
        if(Name(ui.ask.id)==e.text)e.error=L"名字没有变化";
        else if(DefaultFor(ui.ask.id)==e.text)e.error=L"请直接点击「恢复三觉名」";
        else if(const auto* reason=CompanionModel::CheckName(e.text))e.error=reason;
        else if(e.bytes<=0 || e.bytes>12)e.error=L"名字需占用 1 至 12 个字节";
    }
    return e.error.empty();
}
inline void ShowNameField(){
    auto& e=ui.nick;
    e.review=false;
    NewLayer();ui.keyboard=NameField;
    ShowWindow(e.field,SW_SHOWNOACTIVATE);
    if(GetForegroundWindow()==ui.hwnd)SetFocus(e.field);
    SendMessageW(e.field,EM_SETSEL,0,-1);
    ReadNameInput();Invalidate();
}
inline void BeginName(){
    const int id=ui.view.focus;
    if(!Valid(id) || !Ready() || !ui.nick.field || !CompanionModel::CanRename(ui.view,id))return;
    Confirm(Make(Op::Rename,id));
    auto& e=ui.nick;
    e.composing=e.review=e.invalidPaste=false;
    // Official names can contain punctuation and exceed the custom-name limit.
    SetWindowTextW(e.field,CompanionModel::Custom(ui.view,id)?CompanionModel::Name(ui.view,id):L"");
    ShowNameField();
}
inline void NameAction(int key){
    auto& e=ui.nick;
    if(key==CancelDialog){CancelLayer();return;}
    if(!CurrentNameTarget() || !e.field || e.composing || GetForegroundWindow()!=ui.hwnd)return;
    const bool custom=CompanionModel::Custom(ui.view,ui.ask.id);
    if(e.review){
        if(key==NameBack){ui.ask.name[0]=0;ShowNameField();return;}
        if(key!=NameCommit)return;
        if(!ui.ask.name[0]){
            if(!custom)return;
        }else if(CompanionModel::CheckName(ui.ask.name) ||
                 Name(ui.ask.id)==ui.ask.name || DefaultFor(ui.ask.id)==ui.ask.name)return;
        QueueAction(ui.ask);
        return;
    }
    if(key==NameField){ui.keyboard=NameField;SetFocus(e.field);Invalidate();return;}
    if(key==NameReset && custom)ui.ask.name[0]=0;
    else if(key==NameReview){
        if(!ReadNameInput()){SetFocus(e.field);Invalidate();return;}
        wcscpy_s(ui.ask.name,e.text);
    }else return;
    e.review=true;
    if(GetFocus()==e.field)SetFocus(ui.hwnd);
    ShowWindow(e.field,SW_HIDE);
    NewLayer();ui.keyboard=NameBack;Invalidate();
}
// A single-line EDIT otherwise keeps just the first line of a paste. Import only
// the user's explicit paste, and insert the exact string checked here.
inline void PasteName(HWND h){
    if(GetFocus()!=h || GetForegroundWindow()!=ui.hwnd)return;
    wchar_t input[32]{};
    bool ok=false;
    if(OpenClipboard(h)){
        HGLOBAL data=static_cast<HGLOBAL>(GetClipboardData(CF_UNICODETEXT));
        const SIZE_T size=data ? GlobalSize(data)/sizeof(wchar_t) : 0;
        if(size){
            auto* src=static_cast<const wchar_t*>(GlobalLock(data));
            if(src){
                for(SIZE_T i=0;i<size && i<_countof(input);++i){
                    if(!src[i]){ok=true;break;}
                    if(src[i]==L'\n' || src[i]==L'\r')break;
                    input[i]=src[i];
                }
                GlobalUnlock(data);
            }
        }
        CloseClipboard();
    }
    if(!Naming() || ui.nick.review || ui.nick.field!=h || GetFocus()!=h)return;
    if(ok && input[0])SendMessageW(h,EM_REPLACESEL,TRUE,reinterpret_cast<LPARAM>(input));
    else if(!ok){ui.nick.invalidPaste=true;ReadNameInput();Invalidate();}
}
inline LRESULT CALLBACK NameEditProc(HWND h,UINT msg,WPARAM w,LPARAM l){
    auto& e=ui.nick;
    if(msg==WM_IME_STARTCOMPOSITION){e.composing=true;Invalidate();}
    if(msg==WM_IME_ENDCOMPOSITION){
        LRESULT result=CallWindowProcW(e.previous,h,msg,w,l);
        e.composing=false;
        if(Naming() && !e.review){ReadNameInput();Invalidate();}
        return result;
    }
    if(!e.composing && Naming() && !e.review){
        // A standard EDIT may consume Ctrl+V or Shift+Insert internally without
        // dispatching a WM_PASTE to its subclass. Intercept those paths too.
        if(msg==WM_PASTE || (msg==WM_CHAR && w==22) ||
           (msg==WM_KEYDOWN && w==VK_INSERT && GetKeyState(VK_SHIFT)<0)){
            PasteName(h);return 0;
        }
        if(msg==WM_CHAR && w==1){SendMessageW(h,EM_SETSEL,0,-1);return 0;}
        if(w==VK_RETURN || w==VK_ESCAPE || w==VK_TAB){
            if(msg==WM_CHAR)return 0;
            if(msg==WM_KEYDOWN){
                if((l & (1LL<<30)) || GetFocus()!=h)return 0;
                if(w==VK_ESCAPE)CancelLayer();
                else if(w==VK_RETURN)NameAction(NameReview);
                else {SetFocus(ui.hwnd);ui.keyboard=NameField;Cycle(GetKeyState(VK_SHIFT)<0?-1:1);}
                return 0;
            }
        }
    }
    return CallWindowProcW(e.previous,h,msg,w,l);
}
inline bool CreateNameField(HWND parent){
    auto& e=ui.nick;
    e.field=CreateWindowExW(0,L"EDIT",L"",WS_CHILD|ES_AUTOHSCROLL,0,0,1,1,parent,nullptr,module,nullptr);
    if(!e.field)return false;
    e.previous=reinterpret_cast<WNDPROC>(SetWindowLongPtrW(e.field,GWLP_WNDPROC,reinterpret_cast<LONG_PTR>(NameEditProc)));
    if(!e.previous)return false;
    SendMessageW(e.field,EM_SETLIMITTEXT,255,0);
    return true;
}
