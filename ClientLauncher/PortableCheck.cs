using Microsoft.Web.WebView2.Core;

// 只认入口所在的这套程序，不向父目录探测其它服。
internal sealed class LocalPaths(string root)
{
    public string Launcher => Path.Combine(root,"LauncherUI");
    public string Run => Path.Combine(root,"Server");
    public string Core => Path.Combine(Run,"Core");
    public string Bridge => Path.Combine(Run,"Bridge");
    public string Backup => Path.Combine(Run,"Backups");
    public string NoClient => Path.Combine(Launcher,"Cache","NoClient");
}

internal static class PortableCheck
{
    internal sealed record Group(string Name,string Directory,string[] Files);

    // GM 仅预留入口，旧管理页面不参与自检。
    private static readonly Group Interface = new("启动器界面",Path.Combine(AppContext.BaseDirectory,"UI"),
        ["Launcher.html",
          "Common.css","Desktop.css","Admin.css","Dialog.css","Icons.js","Dialog.js",
          "Launcher.css","Tools.css","LogReader.css","ModSelect.css",
          "Launcher.js","Tools.js","LogReader.js","ModSelect.js","ModAdmin.js"]);

    // 直接开窗或重新加载页面也须检查，避免关键脚本缺失后只报等待超时。
    internal static string RequireInterface()
    {
        foreach(string name in Interface.Files)
        {
            var file=new FileInfo(Path.Combine(Interface.Directory,name));
            if(!file.Exists||file.Length==0)
                throw new FileNotFoundException($"缺少界面文件 {name} 或文件为空，请从同版启动器恢复。");
        }
        return Interface.Directory;
    }

    // 独立入口和桌面启动检查共用文件表。自检只查固定的程序、配置及资源，不枚举存档。
    internal static Group[] Requirements(string root,bool startupOnly=false)
    {
        var paths=new LocalPaths(root);
        Group[] startup =
        [
            new("启动器",AppContext.BaseDirectory,
                ["Microsoft.Web.WebView2.Core.dll","Microsoft.Web.WebView2.WinForms.dll","MySqlConnector.dll",
                  @"runtimes\win-x64\native\WebView2Loader.dll"]),
            Interface,
            new("服务端",paths.Core,
                ["FreshRoot.exe","FreshRoot.dll","FreshRoot.deps.json","FreshRoot.runtimeconfig.json","MySqlConnector.dll"])
        ];
        if(startupOnly)return startup;
        return [..startup,
            new("频道表",paths.Run,["channel_info.etc"]),
            new("本机通信",paths.Bridge,
                ["DnfBridge.exe","DnfBridge.dll","DnfBridge.deps.json","DnfBridge.runtimeconfig.json","coreclr.dll",@"Config\launcher.json"]),
            new("客户端",ClientLocation.Resolve(root)??paths.NoClient,
                ["DNF.exe","Script.pvf","sk.dat",@"100Plugins\100CN.dll",@"100Plugins\100CNPlugins.dll",
                 @"100Plugins\us100_client.dll",@"100Plugins\us100_shortcuts.dll"])
        ];
    }

    internal static string Verify(string root)
    {
        // 直接通过 dotnet 调用检查时没有外壳代查这四个文件。实际发起游戏仍需同目录 exe。
        foreach(string suffix in new[]{".exe",".dll",".deps.json",".runtimeconfig.json"})
            RequireProgramFile(AppContext.BaseDirectory,"LauncherUI"+suffix);
        foreach(var group in Requirements(root,startupOnly:true))
        {
            if(ReferenceEquals(group,Interface))
            {
                RequireInterface();
                continue;
            }
            foreach(string name in group.Files)
                RequireProgramFile(group.Directory,name);
        }
        string version;
        try {version=BrowserVersion();}
        catch(Exception) {version="";}
        if(string.IsNullOrWhiteSpace(version))
            throw new InvalidOperationException("未能加载 Microsoft Edge WebView2。请安装或修复 WebView2 Runtime（x64 离线安装程序），再打开「启动单机」。");
        return $"运行目录 {root}\n.NET Desktop {Environment.Version} x64，WebView2 {version}。";
    }

    private static void RequireProgramFile(string directory,string name)
    {
        var file=new FileInfo(Path.Combine(directory,name));
        if(!file.Exists)
            throw new FileNotFoundException($"缺少 {name}，请从同版程序恢复到 {directory}。");
        if((file.Extension.Equals(".exe",StringComparison.OrdinalIgnoreCase) ||
            file.Extension.Equals(".dll",StringComparison.OrdinalIgnoreCase) ||
            file.Extension.Equals(".json",StringComparison.OrdinalIgnoreCase)) && file.Length==0)
            throw new InvalidDataException($"文件 {name} 为空，请从同版程序恢复到 {directory}。");
    }

    private static string BrowserVersion()=>CoreWebView2Environment.GetAvailableBrowserVersionString();
}
