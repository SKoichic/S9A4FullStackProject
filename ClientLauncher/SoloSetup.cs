using System.Security.Cryptography;
using System.Text.Json;

internal sealed partial class GameRuntime
{
    private void PrepareSoloDirectory()
    {
        ModImport.CheckParents(serviceDir);
        Directory.CreateDirectory(serviceDir);
        string config=Path.Combine(serviceDir,"config.json");
        ModImport.CheckParents(config);
        Require(service,Path.Combine(serviceDir,"channel_info.etc"));
        if(!File.Exists(config))
        {
            SaveSettings(config,new {
                launcherManaged=true,publicAddress="127.0.0.1",channelPort=7001,gamePort=10019,relayPort=20181,
                channelScriptPath="channel_info.etc",pvfPath="Data/Pvf/Script.pvf",storage=new {mode="mysql"}
            },false);
        }
        RequireService();
        if(File.Exists(Path.Combine(state,"store.json")))throw new IOException("检测到旧版文件存档，请使用独立的 Server 目录，未导入或覆盖旧数据。");
        SoloProfile.Prepare(state);
    }

    private static void SaveSettings(string path,object value,bool replace)
    {
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        bool created=false;
        try
        {
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                created=true;
                JsonSerializer.Serialize(output,value,new JsonSerializerOptions {WriteIndented=true});
                output.Flush(true);
            }
            ModImport.CheckParents(path);
            File.Move(temp,path,replace);
            created=false;
        }
        finally { if(created)File.Delete(temp); }
    }

    // 只处理首次交付的旧版和已确认误装的调研版，保留其他构建。
    private void InstallClientUpdate()
    {
        const string original="1818BCAECBA86E3D70CA9B5CCB850E8D7316EB44132954EE6CD8A7430FBA616C";
        const string research="9B27774653BAB347F26AFB7DBC03CEFEB4349CE96EBA8D275094350F00C7CD91";
        const string after="7C55621EAA4B162A230E9E190A0F669AE8DC9613A67C9BA2A1667FCE7B063C6F";
        string incoming=Path.Combine(AppContext.BaseDirectory,"Plugins","us100_client.dll");
        if(!File.Exists(incoming))return;
        var dest=Path.Combine(client,"100Plugins","us100_client.dll");
        ModImport.CheckParents(dest);
        ModImport.CheckParents(incoming);
        static string Digest(string p)
        {
            using var f=File.OpenRead(p);
            return Convert.ToHexString(SHA256.HashData(f));
        }
        if(!File.Exists(dest))return;
        string before=Digest(dest);
        if(before!=original && before!=research)return;
        bool HasMatchingShortcuts()
        {
            string plugin=Path.Combine(client,"100Plugins","us100_shortcuts.dll");
            ModImport.CheckParents(plugin);
            return File.Exists(plugin) && Digest(plugin)==ShortcutPreferences.PickupMessageBinary;
        }
        if(before==research && !HasMatchingShortcuts())return;
        if(!Read().CanPvf)throw new IOException("准备独立单机前，请先退出游戏并关闭服务。");
        if(Digest(incoming)!=after)throw new IOException("配套的单机组件已改变，已保留原文件。");
        string reason=before==research ? "典藏内辅宿主恢复" : "0.4单机首次准备";
        string backup=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"Backups","Plugins",
            DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"),"us100_client.dll"));
        ModImport.CheckParents(backup);
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        string stage=dest+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.Copy(incoming,stage);
            if(Digest(stage)!=after || Digest(dest)!=before ||
               (before==research && !HasMatchingShortcuts()) || !Read().CanPvf)
                throw new IOException("准备期间客户端状态已改变，请稍后再试。");
            File.Replace(stage,dest,backup);
            Log((before==research ? "已恢复典藏内辅宿主" : "独立单机组件已更新")+"，上一版保留在 "+backup);
        }
        finally { if(File.Exists(stage))File.Delete(stage); }
    }
}
