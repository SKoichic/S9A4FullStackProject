using System.Security.Cryptography;

// 与 FreshRoot 共用 server.lock。仅处理配套的六项，保留目标机的全局活动、倍率、启动和其它配置。
internal sealed partial class SoloTransfer(string directory,Func<bool> clientActive)
{
    private const string Pending="solo-transfer.pending";
    private const string Previous="solo-transfer.previous";
    private readonly string state=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    private string Local(string name)
    {
        string file=Path.Combine(state,name);
        ModImport.CheckParents(file);
        return file;
    }

    private static bool Present(string file)
    {
        try
        {
            if((File.GetAttributes(file)&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0)
                throw new InvalidDataException("存档文件不能是目录或链接。");
            return true;
        }
        catch(FileNotFoundException){return false;}
    }

    internal static void RequireSettled(string directory)
    {
        if(Present(Path.Combine(directory,Pending)))
            throw new InvalidDataException("上次换机中断。请先到存档管理选择「撤销换机」恢复原档。");
    }

    private void RequireIdle()
    {
        if(clientActive())throw new InvalidDataException("游戏、单机组件或服务仍在运行。请退出后再操作。");
    }

    private FileStream Lock()
    {
        ModImport.CheckParents(state);
        Directory.CreateDirectory(state);
        string marker=Local("server.lock");
        _=Present(marker);
        var guard=File.Open(marker,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        try
        {
            // 此时再用 Read() 会把自己的锁当成服务占用，只复查客户端。
            RequireIdle();
            return guard;
        }
        catch {guard.Dispose();throw;}
    }

    private static byte[] ReadBounded(string file,int remaining,bool recovery=false)
    {
        using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length>remaining)throw TooLarge(recovery);
        byte[] data=new byte[(int)input.Length];
        try {input.ReadExactly(data);return data;}
        catch {CryptographicOperations.ZeroMemory(data);throw;}
    }

    private Snapshot Capture(bool recovery=false)
    {
        var result=new Snapshot();
        try
        {
            int remaining=(recovery?RecoveryLimit:Limit)+Overhead-4*Names.Length;
            for(int i=0;i<Names.Length;i++)
            {
                string file=Local(Names[i]);
                if(!Present(file))continue;
                var bytes=ReadBounded(file,remaining,recovery);
                result.Files[i]=bytes;
                remaining-=bytes.Length;
            }
            return result;
        }
        catch {result.Dispose();throw;}
    }

    private static void Write(string path,byte[] value,bool replace)
    {
        ModImport.CheckParents(path);
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        bool created=false;
        try
        {
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                created=true;
                output.Write(value);
                output.Flush(flushToDisk:true);
            }
            using(var input=File.OpenRead(temp))
            {
                if(!SHA256.HashData(input).AsSpan().SequenceEqual(SHA256.HashData(value)))
                    throw new IOException("写入回读不一致。");
            }
            ModImport.CheckParents(path);
            File.Move(temp,path,replace);
            created=false;
        }
        finally
        {
            if(created)
            {
                try {File.Delete(temp);}
                catch(Exception e) when(e is IOException or UnauthorizedAccessException){}
            }
        }
    }

    internal int Export(string destination,byte[] password,string? localZip)
    {
        using var guard=Lock();
        RequireSettled(state);
        using var from=localZip==null ? Capture() : ReadLocalBackup(localZip);
        from.Prepare(exporting:true);
        Write(destination,Seal(from,password),replace:false);
        return from.Characters;
    }

    private static Snapshot ReadRecovery(string file)
    {
        byte[] encrypted=ReadBounded(file,RecoveryLimit+2*Overhead,recovery:true);
        byte[] plain=ProtectedData.Unprotect(encrypted,RecoveryPurpose,DataProtectionScope.CurrentUser);
        try {return Snapshot.Unpack(plain);}
        finally {CryptographicOperations.ZeroMemory(plain);}
    }

    private static void CheckSame(Snapshot expected,Snapshot actual)
    {
        for(int i=0;i<Names.Length;i++)
        {
            var original=expected.Files[i];
            var stored=actual.Files[i];
            if(original==null ? stored!=null : stored==null || !original.AsSpan().SequenceEqual(stored))
                throw new IOException("回读与原件不一致。");
        }
    }

    // 恢复时不能假设失败的目标已经被换掉。它可能只读、被其它程序以只读共享打开，
    // 或因空间不足根本没有写入。按文件比较，避免半套新旧文件合计超过整包大小上限。
    private static bool AlreadyRestored(string file,byte[] expected)
    {
        if(!Present(file))return false;
        using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length!=expected.Length)return false;
        Span<byte> buffer=stackalloc byte[4096];
        try
        {
            for(int offset=0;offset<expected.Length;offset+=buffer.Length)
            {
                int count=Math.Min(buffer.Length,expected.Length-offset);
                input.ReadExactly(buffer[..count]);
                if(!buffer[..count].SequenceEqual(expected.AsSpan(offset,count)))return false;
            }
            return true;
        }
        finally {CryptographicOperations.ZeroMemory(buffer);}
    }

    // 核对整组存在性和原始字节。逐件读回，避免为大档再分配一整组快照。
    private void CheckCurrent(Snapshot expected)
    {
        for(int i=0;i<Names.Length;i++)
        {
            string file=Local(Names[i]);
            if(expected.Files[i] is byte[] bytes ? !AlreadyRestored(file,bytes) : Present(file))
                throw new InvalidDataException("本机存档在换机过程中发生变化。请关闭其他写入程序后重试。");
        }
    }

    private void Publish(Snapshot next,Snapshot? before=null)
    {
        for(int i=0;i<Names.Length;i++)
        {
            string file=Local(Names[i]);
            if(next.Files[i] is byte[] bytes)
            {
                // 正常切换使用持锁后取得的原件。失败回退和中断恢复逐件核对磁盘现状。
                bool unchanged=before==null ? AlreadyRestored(file,bytes)
                    : before.Files[i] is byte[] prior && bytes.AsSpan().SequenceEqual(prior);
                if(!unchanged)Write(file,bytes,replace:true);
            }
            else if(Present(file))File.Delete(file);
        }
        CheckCurrent(next);
    }

    private void Swap(Snapshot next,bool importing)
    {
        string pending=Local(Pending),previous=Local(Previous);
        // 即使目标机只拷了主档、没有身份或身份在另一台电脑上生成，也先按原样保存。
        using var before=Capture(recovery:true);
        // 同一份换机档反复导入不能挤掉原先可一键撤销的本机存档。
        if(importing && MatchLocalIdentityAndCheckDuplicate(before,next))
            throw new InvalidDataException("本机已是这份存档，未重复导入，原撤销记录保持不变。");
        if(Present(previous))
        {
            var folder=Path.Combine(Path.GetDirectoryName(state)!,"换机回退");
            ModImport.CheckParents(folder);
            Directory.CreateDirectory(folder);
            var archive=Path.Combine(folder,$"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.dat");
            Write(archive,ReadBounded(previous,RecoveryLimit+2*Overhead,recovery:true),replace:false);
        }
        byte[] plain=before.Pack(recovery:true);
        try
        {
            byte[] encrypted=ProtectedData.Protect(plain,RecoveryPurpose,DataProtectionScope.CurrentUser);
            Write(pending,encrypted,replace:false);
        }
        finally {CryptographicOperations.ZeroMemory(plain);}

        // 首次修改前先验证本机确实可以解开回退件。中断时保留 pending 阻断启动。
        bool publishing=false;
        try
        {
            using(var recovered=ReadRecovery(pending))CheckSame(before,recovered);
            // 创建与核对回退件可能耗时。若期间目标已变，不能用较早的快照覆盖外部更新。
            RequireIdle();
            CheckCurrent(before);
            publishing=true;
            Publish(next,before);
            if(importing)SoloProfile.CheckTransferWrite(state,next.Files[0]!,next.Characters);
            File.Move(pending,previous,overwrite:true);
        }
        catch(Exception error)
        {
            try
            {
                if(publishing)Publish(before);
                File.Delete(pending);
            }
            catch
            {
                throw new InvalidDataException("写入中断，回退件已保留。请排除占用或空间不足后选择「撤销换机」。");
            }
            if(!publishing && error is InvalidDataException)throw;
            throw new InvalidDataException("本次切换未完成，已保留切换前的本机存档。请检查磁盘空间与占用。");
        }
    }

    internal void Import(Snapshot next)
    {
        using var guard=Lock();
        RequireSettled(state);
        Swap(next,importing:true);
    }

    internal string Undo()
    {
        using var guard=Lock();
        string pending=Local(Pending),previous=Local(Previous);
        if(Present(pending))
        {
            using var before=ReadRecovery(pending);
            RequireIdle();
            Publish(before);
            File.Delete(pending);
            return "已恢复中断前的本机文件。";
        }
        if(!Present(previous))return "本机还没有可撤销的换机记录。";
        using var old=ReadRecovery(previous);
        Swap(old,importing:false);
        return "已恢复上一次切换前的本机文件，撤销前的进度也已保留。";
    }
}
