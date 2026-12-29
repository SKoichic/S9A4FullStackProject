using Microsoft.Web.WebView2.Core;

// 开发版与双目录发行版各自有固定边界，缺件时不混用上级目录。
internal sealed class LocalPaths(string root)
{
    private readonly bool release=IsRelease(root);

    private static bool IsRelease(string root)
    {
        // 两种目录可放在同一父目录下。先看启动器来自哪一边，不以相邻目录是否存在切换数据。
        string relative=Path.GetRelativePath(root,AppContext.BaseDirectory);
        if(relative.StartsWith("06-版本成品"+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))return false;
        if(relative.StartsWith("服务端"+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))return true;
        // 源码构建输出沿用 Workspace 找到的开发根。单独传入的发行测试目录仍按其自身结构判断。
        return !Directory.Exists(Path.Combine(root,"01-单机运行","服务端")) &&
               Directory.Exists(Path.Combine(root,"服务端"));
    }
    public string Run => Path.Combine(root,release ? "服务端" : "01-单机运行");
    public string Core => Path.Combine(Run,release ? "核心" : "服务端");
    public string Client => release ? Path.Combine(root,"客户端") : Path.Combine(root,"06-版本成品","客户端-脱壳");
    public string Bridge => release ? Path.Combine(Run,"单机通信") : Path.Combine(root,"06-版本成品","单机版本","单机通信");
    public string Backup => release ? Path.Combine(Run,"备份") : Path.Combine(root,"05-原版与备份");
}

internal static class PortableCheck
{
    internal sealed record Group(string Name,string Directory,string[] Files);

    // 两个入口页直接加载的脚本和样式。壁纸、原画等允许缺省的素材不参与启动检查。
    private static readonly Group Interface = new("启动器界面",Path.Combine(AppContext.BaseDirectory,"UI"),
        ["Launcher.html","GmAdmin.html",
         "Common.css","Desktop.css","Admin.css","Dialog.css","Icons.js","AdminNav.js","Dialog.js",
         "Launcher.css","Tools.css","LogReader.css","ModSelect.css","SaveEditor.css",
         "Launcher.js","Tools.js","LogReader.js","ModSelect.js","Backup.js","SaveEditor.js","ModAdmin.js",
         "GmAdmin.css","GmExtra.css","GmConsole.css","GmAdmin.js","GmEvents.js","QuestNames.js","GmConsole.js","GmActions.js"]);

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
    internal static Group[] Requirements(string root)
    {
        var paths=new LocalPaths(root);
        return
        [
            new("启动器",AppContext.BaseDirectory,
                ["Microsoft.Web.WebView2.Core.dll","Microsoft.Web.WebView2.WinForms.dll",
                 @"runtimes\win-x64\native\WebView2Loader.dll"]),
            Interface,
            new("服务端",paths.Core,
                ["FreshRoot.exe","FreshRoot.dll","FreshRoot.deps.json","FreshRoot.runtimeconfig.json","config.json","channel_info.etc"]),
            new("本机通信",paths.Bridge,
                ["DnfBridge.exe","DnfBridge.dll","DnfBridge.deps.json","DnfBridge.runtimeconfig.json","coreclr.dll",@"Config\launcher.json"]),
            new("客户端",paths.Client,
                ["DNF.exe","Script.pvf","sk.dat",@"100Plugins\100CN.dll",@"100Plugins\100CNPlugins.dll",
                 @"100Plugins\us100_client.dll",@"100Plugins\us100_shortcuts.dll"])
        ];
    }

    internal static string Verify(string root)
    {
        // 直接通过 dotnet 调用检查时没有外壳代查这四个文件。实际发起游戏仍需同目录 exe。
        foreach(string suffix in new[]{".exe",".dll",".deps.json",".runtimeconfig.json"})
            RequireProgramFile(AppContext.BaseDirectory,"100CN启动器"+suffix);
        foreach(var group in Requirements(root))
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
