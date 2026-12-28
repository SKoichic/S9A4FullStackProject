using System.Security.Cryptography;
using System.Text;

// 每个独立存档只有一个本机身份。保持 FreshRoot 的正常建档与校验流程。
// 不导入旧版账号，不在启动参数、配置或日志里保存明文。
internal sealed class SoloProfile
{
    internal const string FileName = "solo-profile.dat";
    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("100CN.LocalPlayer.v1");
    private readonly string path;
    private readonly byte[] data;
    internal bool NewProfile => data[0]==0;
    internal string Name => "solo"+Convert.ToHexString(data.AsSpan(1,8)).ToLowerInvariant();
    internal string Proof => Convert.ToHexString(data.AsSpan(9,16));

    private SoloProfile(string file,byte[] decoded) { path=file;data=decoded; }

    internal static void Prepare(string state)
    {
        string file=Path.Combine(state,FileName);
        ModImport.CheckParents(file);
        Directory.CreateDirectory(state);
        string lockPath=Path.Combine(state,"server.lock");
        ModImport.CheckParents(lockPath);
        using var guard=File.Open(lockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        SoloTransfer.RequireSettled(state);
        // 启动器直接执行 run。持本目录独占锁撤下旧就绪标记，避免崩溃后的遗留 PID
        // 恰好由新子进程复用时，还没进入服务主循环就误报就绪。
        string ready=Path.Combine(state,"ready");
        ModImport.CheckParents(ready);
        File.Delete(ready);
        if(File.Exists(file))
        {
            var existing=ReadLocalFile(state);
            existing.Clear();
            return;
        }
        if(File.Exists(Path.Combine(state,"store.json")))
            throw new IOException("独立单机已有存档，但缺少配套的本机身份文件。请保留现场并从同一份备份恢复。换电脑请从原机导出换机档。");
        var data=RandomNumberGenerator.GetBytes(25);
        data[0]=0;
        var profile=new SoloProfile(file,data);
        try { profile.Save(false); }
        finally { profile.Clear(); }
    }

    internal static SoloProfile Open(string state)
    {
        // 离线编辑、登录和其它读取者同样不能打开切换到一半的身份。
        SoloTransfer.RequireSettled(state);
        return ReadLocalFile(state);
    }

    // 仅供持有 server.lock 的换机流程在提交标记移除前核对写入结果，不回传身份。
    internal static void CheckTransferWrite(string state,byte[] store,int expected)
    {
        var profile=ReadLocalFile(state);
        try
        {
            if(profile.NewProfile || SoloTransferCheck.Validate(store,profile)!=expected)
                throw new InvalidDataException("新机身份回读不一致。");
        }
        finally {profile.Clear();}
    }

    private static SoloProfile ReadLocalFile(string state)
    {
        string file=Path.Combine(state,FileName);
        ModImport.CheckParents(file);
        try
        {
            if(!File.Exists(file)||new FileInfo(file).Length>16384)throw new CryptographicException();
            return OpenLocal(File.ReadAllBytes(file),file);
        }
        catch(CryptographicException e)
        {
            throw new IOException("无法读取本机身份。请使用建档时的 Windows 用户。换电脑请在原机导出换机档，再到存档管理导入。",e);
        }
    }

    // 换机沿用本机身份校验。只接受已经完成登录的原身份，绝不另建账号。
    private static SoloProfile OpenLocal(byte[] value,string file)
    {
        if(value.Length is <1 or >16384)throw new CryptographicException();
        byte[] decoded=ProtectedData.Unprotect(value,Purpose,DataProtectionScope.CurrentUser);
        if(decoded.Length==25 && decoded[0]<=1)return new SoloProfile(file,decoded);
        CryptographicOperations.ZeroMemory(decoded);
        throw new CryptographicException();
    }

    internal static SoloProfile ReadTransferIdentity(byte[] value,bool fromLocal)
    {
        var profile=fromLocal ? OpenLocal(value,string.Empty) : new SoloProfile(string.Empty,value);
        if(profile.data.Length==25 && profile.data[0]==1)return profile;
        profile.Clear();
        throw new InvalidDataException("单机身份还未完成验证。请先在原机正常进入游戏并退出。");
    }

    // 仅在加密换机档的内存缓冲区中短暂使用原身份。
    internal byte[] CopyTransferIdentity()=>data.ToArray();
    internal byte[] ProtectLocal()=>ProtectedData.Protect(data,Purpose,DataProtectionScope.CurrentUser);

    internal void Complete()
    {
        if(!NewProfile)return;
        data[0]=1;
        Save(true);
    }

    private void Save(bool replace)
    {
        byte[] value=ProtectLocal();
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                output.Write(value);
                output.Flush(true);
            }
            File.Move(temp,path,replace);
        }
        finally { if(File.Exists(temp))File.Delete(temp); }
    }

    internal void Clear()=>CryptographicOperations.ZeroMemory(data);
}
