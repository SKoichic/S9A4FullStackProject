using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed partial class LauncherWindow
{
    // 只编辑快捷助手设置中已有的功能开关。键位、面板入口及角色的出售品质不由页面写入。
    private async Task HandleShortcutsAsync(string action)
    {
        if (IsDisposed || !initialized) return;
        bool saving = action.StartsWith("shortcuts:save:", StringComparison.Ordinal);
        if (action != "shortcuts:load" && !saving) return;
        void Error(string message) => Send(JsonSerializer.Serialize(new { type = "shortcuts", error = message }));
        if (busy || exitRequested)
        {
            Error("启动器正在处理其他操作，请稍后重新读取。");
            return;
        }
        try
        {
            string file = game.ShortcutFile;
            int sequence=loadSequence;
            var prefs = await Task.Run(() => ShortcutPreferences.Load(file));
            if (IsDisposed || !initialized || sequence!=loadSequence || file!=game.ShortcutFile) return;
            if (saving)
            {
                if (action.Length > 90) throw new InvalidDataException("快捷助手设置无效。");
                var parts = action.Split(':');
                if (parts.Length != 4 || parts[2] != prefs.Revision)
                    throw new InvalidDataException("设置已在其他窗口更改，请重新读取后再调整。");
                if (busy || exitRequested || !game.Read().CanNpk)
                    throw new InvalidOperationException("请等待当前操作完成并退出游戏后再保存开关。");
                prefs.ApplySwitches(parts[3]);
                // 最后一轮核对及不足 1 KB 的写入同步完成，避免与「开始游戏」交错。
                prefs.Save(file, () => !busy && !exitRequested && game.Read().CanNpk);
                prefs = ShortcutPreferences.Load(file);
                game.Log("已保存快捷助手开关，下次启动游戏时生效。");
            }
            Send(JsonSerializer.Serialize(new {
                type = "shortcuts", saved = saving, revision = prefs.Revision, rows = prefs.Rows(),
                editable = game.Read().CanNpk
            }));
        }
        catch (Exception ex)
        {
            game.Log("快捷助手设置未完成。"+ex.Message);
            Error(ex is InvalidDataException or InvalidOperationException ? ex.Message
                : "无法读写快捷助手设置，请检查文件占用和权限后重新读取。");
        }
    }
}

internal sealed class ShortcutPreferences
{
    private static readonly string[] Ids = ["settings","pickup","sell","disjoint","left","right","up","down","clearroom"];
    private static readonly string[] Titles = ["打开快捷助手","一键拾取","一键出售","一键分解","向左顺图","向右顺图","向上顺图","向下顺图","一键清图"];
    // 仅对已知的 0.3 实装件采用第 3 版缺省项。其他新版由快捷助手保存的明确格式识别。
    private const string V3Binary="93EBD9302190BD2ADA1106060FAA28FD542833986DA98B7A0CFB69F9BB4DA76D";
    private const string NativeMessageBinary="E4B878C6D08AB00CF23F292B0C5CE26B4FFCCA25988976017222D8762D05B10D";
    internal const string PickupMessageBinary="3EBE985C39C5F6A136E4776C856D63044B2541850835FDD56998714F58D6B379";
    private const string WideScreenBinary="05E627AA8D69A84637635FE1BF6534DD9FE58B6585E2E32E245289A3115A2363";
    private const string WideRenderBinary="B1E8C75236AADF940BA4B0CE9BB1CA4E036E38CB012EFE74BECA61DE24BB9CAE";
    private const string WideTownBinary="D2E576DC7C653E39EAF598042A3E98801244E3B39A3BEC6B10A191B19013F7CD";
    private const string WideAllMapsBinary="EBAD2ED1A891FDAF51EA9426FF064136B1CBFF16B07E49CA6F2D024EF8D25779";
    private const string WideTransitionBinary="3BF7B92DE7C2B10A5AD1E6B8C37F36CAAA41FF53366A440ECA9368E2554D2A44";
    private const string RoomClearBinary="6F97E24E6524CCBD8AC7C3323886A65B13B0BCBECD3F9B29C3AA9832A006692C";
    private const string GrowthChoiceBinary="B5BC76F0672FE89BA3C3265CAA3C76CFC74B7625352F7797F420B05BCB049052";
    private const string GrowthRosterBinary="694130A18CB23774E1ED29E834D799B1569189F44C976ED46F07DF186FFEA14C";
    private const string WideSceneBinary="51A3E15B2B187042970755F98A4A76AADC258010A79F578885E230146F9492FC";
    private const string WideSnowBinary="1FA46FFBA49DDA4BE6AFD4AA40020FB882D0BDF805321516C0037504AB3CD524";
    private const string WideStableBinary="16293A80F3C39619CE61124CD0663559BED488E18C477E81B69E59242A2E32D0";
    private const string WideLiveBinary="5B0BA97F7FFD449D945C31B1EDCFB7FC1CAB26F36F175D6B2CB42373C77D898E";
    private const string WideLayoutBinary="55A89BDB945D8297B5FAD596E606BEFFE59B54A2DD1B857DBAA3496681D94143";
    private const string WideNativeBinary="FE0B88D8008B9796BA82BA2E0E248A0B7C0C79DDE749DE4F8D3CD07322455398";
    private const string WideEffectsBinary="091F77CE073325E771DF9E371CA938C4200077C54CC7F59BFEFBBB6187028C94";
    private const string WideSequenceBinary="B36F1CD99ADDFC7DC22CD6DF9EEC6D5563A8EFA03A106FBF5F55B17302990FCC";
    private const string WideActionBinary="9E82D9A1F3893C11EEA1844F847D9BF9BC2DCF12D8094B1E3C06FFC9836012BF";
    private const string MenuBuffBinary="F6C70095A2EAB9135A1CD87D477EDA13258CD84AF8DC69CA0193E012E9950955";
    private static readonly string? LocalMenuBuild = typeof(ShortcutPreferences).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
        .OfType<System.Reflection.AssemblyMetadataAttribute>()
        .FirstOrDefault(x => x.Key == "CN100MenuBuild")?.Value;
    private static bool HasMenu(string build) => build == LocalMenuBuild ||
        build is MenuBuffBinary or NativePanelBinary or QualityPanelBinary or IconPanelBinary or SoloPanelBinary or CompanionWindowBinary or NativeTeamBinary or LocalTeamBinary;
    private const string LocalTeamBinary="FF37CF18560130F5BE3E72325AC109367EDCD1A3968C1E021E7B7E9CA1B11B4A";
    private const string NativeTeamBinary="98B0284B28D620C26FCEC3DC1CC0DF442AA9E7C887B5EF734EDFE115EDA8E338";
    private const string CompanionWindowBinary="15632EB1A3C617B0737FFE84921D4566322A550F1C3ED1EB097A9D9727E3ADF3";
    private const string SoloPanelBinary="7FD28CE53E4BB279E3772EFE6DEC7DCF09AA6FE61D5E8EE0CE10D98B28752254";
    private const string IconPanelBinary="2B6F7292C7D2ACD81995B5A267AEB0C22B6EB027E6191206D42DDA82E38B660A";
    private const string QualityPanelBinary="0A3114A19E587087D14DF290E7F696846A46C2C5C70C8D01A862C6B72DEC4580";
    private const string NativePanelBinary="0A04938FA9ED4FDC1A8339554B87894154A8ECFB22344E93315A8E9AFA317988";
    private bool menuEntry;
    private static bool HasRoomClear(string build) => build is RoomClearBinary or GrowthChoiceBinary or GrowthRosterBinary or WideSceneBinary or WideSnowBinary or WideStableBinary or WideLiveBinary or WideLayoutBinary or WideNativeBinary or WideEffectsBinary or WideSequenceBinary or WideActionBinary || HasMenu(build);
    private static bool HasDisjointDefaults(string build) => build is V3Binary or NativeMessageBinary or PickupMessageBinary or WideScreenBinary or WideRenderBinary or WideTownBinary or WideAllMapsBinary or WideTransitionBinary || HasRoomClear(build);
    private const string V2Binary="2FA65EE4AA8A4F832D49D3ED1331D0BD4C6D4B72CE93C66F2325F17E0B813285";
    private int Format=>keys.Length switch {9=>4,8=>3,_=>2};
    private static int Slot(int i,bool v3)=>!v3&&i>=3?i+1:i;
    private readonly record struct Binding(int Key, int Mods, bool Enabled);
    // 对应 shortcut_keys.h 的 0.2 缺省值。0.3 保留旧键位，冲突时关闭新增的快捷操作。
    private Binding[] keys = [
        new(36,0,true), new(116,1,true), new(118,1,true), new(37,2,true),
        new(39,2,true), new(38,2,true), new(40,2,true)
    ];
    public string Revision { get; private set; } = "default";

    private void AddDisjoint()
    {
        var binding=new Binding(119,1,true);
        keys=[..keys[..3],binding with {Enabled=!keys.Contains(binding)},..keys[3..]];
    }

    private void AddClearRoom()
    {
        var binding=new Binding(117,1,true); // Ctrl+F6
        keys=[..keys,binding with {Enabled=!keys.Contains(binding)}];
    }

    private static string KeyName(int key) => key switch
    {
        >= 48 and <= 57 or >= 65 and <= 90 => ((char)key).ToString(),
        >= 112 and <= 135 => "F"+(key-111),
        >= 96 and <= 105 => "Num "+(key-96),
        37=>"←", 39=>"→", 38=>"↑", 40=>"↓", 36=>"Home", 35=>"End", 45=>"Insert", 46=>"Delete",
        33=>"PgUp", 34=>"PgDn", 9=>"Tab", 8=>"退格", 32=>"空格", 13=>"回车",
        106=>"Num *", 111=>"Num /", 107=>"Num +", 109=>"Num -", 110=>"Num .",
        186=>";", 191=>"/", 192=>"~", 219=>"[", 220=>"\\", 221=>"]", 222=>"'", 187=>"=",
        189=>"-", 188=>",", 190=>".", _=>""
    };

    private static string Combo(Binding b) =>
        ((b.Mods & 1) != 0 ? "Ctrl + " : "") + ((b.Mods & 2) != 0 ? "Alt + " : "") +
        ((b.Mods & 4) != 0 ? "Shift + " : "") + KeyName(b.Key);

    private static InvalidDataException Unsupported() =>
        new("快捷助手配置不完整或版本不匹配，已保留原文件。请先在游戏内打开快捷助手检查并保存。");

    private void Validate(bool legacyFile=false)
    {
        if (!keys[0].Enabled) throw Unsupported();
        for (int i=0; i<keys.Length; i++)
        {
            Binding b = keys[i];
            if (b.Mods is < 0 or > 7 || KeyName(b.Key).Length == 0 ||
                (b.Key == 36 && b.Mods == 5) ||
                ((b.Mods & 2) != 0 && (b.Key is 115 or 9 or 32 or 13 || (b.Key == 46 && (b.Mods & 1) != 0))))
                throw Unsupported();
            if (!b.Enabled) continue;
            for (int j=menuEntry && !legacyFile ? 1 : 0; j<i; j++)
                if (keys[j] == b)
                    throw new InvalidDataException($"「{Titles[Slot(j,Format>=3)]}」和「{Titles[Slot(i,Format>=3)]}」都使用 {Combo(b)}，请先在游戏里改键。");
        }
    }

    public static ShortcutPreferences Load(string file)
    {
        ModImport.CheckParents(file);
        string dll = Path.Combine(Path.GetDirectoryName(file)!, "us100_shortcuts.dll");
        ModImport.CheckParents(dll);
        if (!File.Exists(dll)) throw new InvalidDataException("快捷助手已停用或组件缺失。请检查 us100_shortcuts.dll。");
        string build;
        using(var stream=File.OpenRead(dll))build=Convert.ToHexString(SHA256.HashData(stream));
        var settings = new ShortcutPreferences { menuEntry = HasMenu(build) };
        byte[] bytes;
        try
        {
            using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (source.Length is <= 0 or >= 1024) throw Unsupported();
            bytes = new byte[(int)source.Length];
            source.ReadExactly(bytes);
        }
        catch (FileNotFoundException)
        {
            if(HasDisjointDefaults(build))settings.AddDisjoint();
            else if(build!=V2Binary)throw Unsupported();
            if(HasRoomClear(build))settings.AddClearRoom();
            return settings;
        }
        string[] lines = Encoding.ASCII.GetString(bytes).Replace("\r\n","\n").Split('\n');
        if (lines.Length<3||lines[0]!="[Hotkeys]"||lines[1] is not ("version=2" or "version=3" or "version=4")||lines[^1]!="")
            throw Unsupported();
        bool v3=lines[1]!="version=2";
        bool v4=lines[1]=="version=4";
        if(v4 && HasDisjointDefaults(build) && !HasRoomClear(build))throw Unsupported();
        if(v3&&build==V2Binary)throw Unsupported();
        if(v3)settings.AddDisjoint();
        if(v4)settings.AddClearRoom();
        if(lines.Length!=settings.keys.Length+3)throw Unsupported();
        static int Number(string value) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int result) ? result : throw Unsupported();
        for (int i=0; i<settings.keys.Length; i++)
        {
            string prefix = Ids[Slot(i,v3)]+"=";
            if (!lines[i+2].StartsWith(prefix, StringComparison.Ordinal)) throw Unsupported();
            var fields = lines[i+2][prefix.Length..].Split(',');
            if (fields.Length != 3 || fields[2] is not ("0" or "1")) throw Unsupported();
            settings.keys[i] = new(Number(fields[0]), Number(fields[1]), fields[2]=="1");
        }
        if(!v3&&HasDisjointDefaults(build))settings.AddDisjoint();
        if(!v4&&HasRoomClear(build))settings.AddClearRoom();
        // 老版本面板键曾实际占用。新增操作保留关闭，原文件里的重复启用项仍视为冲突。
        settings.Validate(legacyFile:!v4);
        settings.Revision = Convert.ToHexString(SHA256.HashData(bytes));
        return settings;
    }

    public object[] Rows() => keys.Select((b,i) =>
        (object)new { id=Ids[Slot(i,Format>=3)], name=i==0 && menuEntry ? "典藏内辅" : Titles[Slot(i,Format>=3)],
            combo=i==0 && menuEntry ? "Esc 系统菜单" : Combo(b), nativeMenu=i==0 && menuEntry, enabled=b.Enabled }).ToArray();

    public void ApplySwitches(string values)
    {
        if (values.Length != keys.Length-1 || values.Any(c => c is not ('0' or '1')))
            throw new InvalidDataException("请重新读取快捷助手设置。");
        for (int i=1; i<keys.Length; i++) keys[i] = keys[i] with { Enabled=values[i-1]=='1' };
        Validate();
    }

    // 显式复用旧面板键时，只替换失效的占位行。旧版 v4 读取器仍要求它不与已开操作冲突。
    private Binding PanelForSave()
    {
        bool Free(Binding b) => !keys.Skip(1).Contains(b);
        if (!menuEntry || Free(keys[0])) return keys[0];
        var home = new Binding(36,0,true);
        if (Free(home)) return home;
        for (int key=124;key<=135;key++)
        {
            var candidate = new Binding(key,0,true);
            if (Free(candidate)) return candidate;
        }
        throw Unsupported();
    }

    public void Save(string file, Func<bool> canSave)
    {
        var content = new StringBuilder($"[Hotkeys]\r\nversion={Format}\r\n");
        for (int i=0; i<keys.Length; i++)
        {
            Binding b = i==0 ? PanelForSave() : keys[i];
            content.Append(FormattableString.Invariant($"{Ids[Slot(i,Format>=3)]}={b.Key},{b.Mods},{(b.Enabled ? 1 : 0)}\r\n"));
        }
        string temp = file+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using (var writer = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                writer.Write(Encoding.ASCII.GetBytes(content.ToString()));
                writer.Flush(true);
            }
            var current=Load(file);
            if (current.Revision != Revision||current.Format!=Format||current.menuEntry!=menuEntry)
                throw new InvalidOperationException("设置已更改，未覆盖原文件。请重新读取。");
            if (!canSave()) throw new InvalidOperationException("游戏正在启动或运行，请退出后再保存。");
            if (Revision == "default") File.Move(temp,file);
            else File.Replace(temp,file,null);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
