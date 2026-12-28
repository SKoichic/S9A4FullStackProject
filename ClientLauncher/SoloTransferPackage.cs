using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

// 包内没有路径。版本 1 固定为六项，-1 为源文件不存在，0 为存在的空文件（只供本机原样回退）。
internal sealed partial class SoloTransfer
{
    private static readonly string[] Names =
        ["store.json",SoloProfile.FileName,"auction.json","convenience.json","shortcut-sale.json","shortcut-disjoint.json"];
    private const int Limit=128*1024*1024;
    // 口令包仍限 128 MiB。本机撤销要能保留下线后增长的主档（编辑器允许 256 MiB）
    // 和从原包带来的附档，否则一个略超上限的现档就能让上次换机无法撤销。
    private const int RecoveryLimit=256*1024*1024+Limit;
    private const int Overhead=64*1024;
    private const int HeaderSize=8+16+12+16;
    private static ReadOnlySpan<byte> Magic=>"CN100SV1"u8;
    private static readonly byte[] RecoveryPurpose="100CN.SoloTransfer.Rollback.v1"u8.ToArray();

    internal sealed class Snapshot : IDisposable
    {
        internal readonly byte[]?[] Files=new byte[Names.Length][];
        internal int Characters {get;private set;}

        public void Dispose()
        {
            foreach(var value in Files)if(value!=null)CryptographicOperations.ZeroMemory(value);
        }

        internal void Prepare(bool exporting)
        {
            if(Files[0] is not byte[] store || Files[1] is not byte[] identity)
                throw new InvalidDataException("主档与单机身份文件必须齐全。请使用原机的完整存档。");
            var profile=SoloProfile.ReadTransferIdentity(identity,fromLocal:exporting);
            try
            {
                Characters=SoloTransferCheck.Validate(store,profile);
                SoloTransferAuction.Validate(store,Files[2]);
                if(Files[3] is byte[] convenience)
                {
                    using var document=JsonDocument.Parse(JsonBytes(convenience));
                    // 与服务端 GmApplication.ConvenienceRead 保持一致。每个角色只允许一个设置条目。
                    var roles=new HashSet<string>(StringComparer.Ordinal);
                    if(document.RootElement.ValueKind!=JsonValueKind.Object ||
                       document.RootElement.EnumerateObject().Any(entry=>!roles.Add(entry.Name)))
                        throw new InvalidDataException("角色便利设置不完整或有重复记录。");
                }
                for(int i=4;i<Files.Length;i++)
                {
                    if(Files[i] is not byte[] settings)continue;
                    var values=JsonSerializer.Deserialize<Dictionary<int,int>>(JsonBytes(settings).Span);
                    if(values==null||values.Any(p=>p.Key<=0 || p.Value is <0 or >255))
                        throw new InvalidDataException("角色快捷设置不完整。");
                }
                if(exporting) Files[1]=profile.CopyTransferIdentity();
                else
                {
                    // 目标机重新保护原身份。先确认当前 Windows 用户能读回完全相同的身份，
                    // 再允许进入换机确认和落盘流程。保留后续对实际写入文件的独立回读。
                    var local=profile.ProtectLocal();
                    var roundTrip=SoloProfile.ReadTransferIdentity(local,fromLocal:true);
                    try
                    {
                        var checkedIdentity=roundTrip.CopyTransferIdentity();
                        try
                        {
                            if(!CryptographicOperations.FixedTimeEquals(checkedIdentity,identity))
                                throw new CryptographicException();
                        }
                        finally { CryptographicOperations.ZeroMemory(checkedIdentity); }
                    }
                    finally { roundTrip.Clear(); }
                    Files[1]=local;
                }
            }
            finally { profile.Clear(); }
        }

        private static ReadOnlyMemory<byte> JsonBytes(byte[] value)=>
            value.AsMemory(value.AsSpan().StartsWith("\uFEFF"u8)?3:0);

        internal byte[] Pack(bool recovery=false)
        {
            long size=Files.Sum(v=>(long)(v?.Length??0)+4);
            if(size>(recovery?RecoveryLimit:Limit)+Overhead)throw TooLarge(recovery);
            var data=new byte[(int)size];
            var output=data.AsSpan();
            foreach(var value in Files)
            {
                BinaryPrimitives.WriteInt32LittleEndian(output,value?.Length??-1);
                output=output[4..];
                if(value==null)continue;
                value.AsSpan().CopyTo(output);
                output=output[value.Length..];
            }
            return data;
        }

        internal static Snapshot Unpack(ReadOnlySpan<byte> input)
        {
            var snapshot=new Snapshot();
            try
            {
                for(int i=0;i<Names.Length;i++)
                {
                    if(input.Length<4)throw BadFormat();
                    int size=BinaryPrimitives.ReadInt32LittleEndian(input);
                    input=input[4..];
                    if(size == -1)continue;
                    if(size<0 || size>input.Length)throw BadFormat();
                    snapshot.Files[i]=input[..size].ToArray();
                    input=input[size..];
                }
                if(!input.IsEmpty)throw BadFormat();
                return snapshot;
            }
            catch {snapshot.Dispose();throw;}
        }
    }

    // 口令、原身份和存档一律不经网页、命令行或临时明文包。盐、随机数与版本头一起认证。
    private static byte[] Seal(Snapshot snapshot,byte[] password)
    {
        byte[] plain=snapshot.Pack();
        Span<byte> key=stackalloc byte[32];
        try
        {
            if(plain.Length>Limit)throw TooLarge();
            var result=new byte[HeaderSize+plain.Length];
            var header=result.AsSpan(0,HeaderSize);
            Magic.CopyTo(header);
            RandomNumberGenerator.Fill(header[8..36]);
            Rfc2898DeriveBytes.Pbkdf2(password,header[8..24],key,600_000,HashAlgorithmName.SHA256);
            using var aes=new AesGcm(key,16);
            aes.Encrypt(header[24..36],plain,result.AsSpan(HeaderSize),header[36..],header[..36]);
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    internal static Snapshot ReadPackage(string file,byte[] password)
    {
        ModImport.CheckParents(file);
        using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length<=HeaderSize||input.Length>Limit+HeaderSize)throw BadFormat();
        var header=new byte[HeaderSize];
        input.ReadExactly(header);
        if(!header.AsSpan(0,8).SequenceEqual(Magic))throw BadFormat();
        var cipher=new byte[(int)input.Length-HeaderSize];
        input.ReadExactly(cipher);
        var plain=new byte[cipher.Length];
        Span<byte> key=stackalloc byte[32];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(password,header.AsSpan(8,16),key,600_000,HashAlgorithmName.SHA256);
            using var aes=new AesGcm(key,16);
            try {aes.Decrypt(header.AsSpan(24,12),cipher,header.AsSpan(36,16),plain,header.AsSpan(0,36));}
            catch(AuthenticationTagMismatchException)
            {
                throw new InvalidDataException("口令不正确或换机档不完整。请核对口令和文件。");
            }
            var snapshot=Snapshot.Unpack(plain);
            try
            {
                snapshot.Prepare(exporting:false);
                return snapshot;
            }
            catch {snapshot.Dispose();throw;}
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    // ZIP 条目按原 CRC-32 校验传输损坏。旧备份没有认证标签，仍须核对配套身份。
    private static uint ZipChecksum(ReadOnlySpan<byte> bytes)
    {
        Span<uint> table=stackalloc uint[256];
        for(int i=0;i<table.Length;i++)
        {
            uint entry=(uint)i;
            for(int bit=0;bit<8;bit++)
                entry=(entry>>1)^((entry&1)!=0 ? 0xEDB88320u : 0u);
            table[i]=entry;
        }
        uint crc=uint.MaxValue;
        foreach(byte b in bytes)crc=(crc>>8)^table[(int)((crc^b)&255u)];
        return ~crc;
    }

    // 旧 ZIP 只能在原 Windows 用户下作为导出来源。只按固定名字读流，绝不解压到磁盘。
    private static Snapshot ReadLocalBackup(string file)
    {
        ModImport.CheckParents(file);
        using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length<4||input.Length>Limit+Overhead)throw BadFormat();
        using var archive=new ZipArchive(input,ZipArchiveMode.Read);
        var snapshot=new Snapshot();
        try
        {
            int remaining=Limit;
            var seen=new HashSet<string>(StringComparer.Ordinal);
            foreach(var entry in archive.Entries)
            {
                string name=entry.FullName;
                if(!seen.Add(name))throw BadFormat();
                if(name is "state/" or "state/activities.json")continue;
                int i=Array.FindIndex(Names,s=>name=="state/"+s);
                if(i<0 || snapshot.Files[i]!=null)throw BadFormat();
                if(entry.Length>remaining)throw TooLarge();
                using var data=entry.Open();
                byte[] bytes=new byte[(int)entry.Length];
                snapshot.Files[i]=bytes;
                data.ReadExactly(bytes);
                if(data.ReadByte()!=-1 || ZipChecksum(bytes)!=entry.Crc32)throw BadFormat();
                remaining-=bytes.Length;
            }
            return snapshot;
        }
        catch {snapshot.Dispose();throw;}
    }

    private static InvalidDataException BadFormat()=>new("文件不完整或版本不受支持。普通 ZIP 须先在原机导出为换机档。");
    private static InvalidDataException TooLarge(bool recovery=false)=>new(recovery
        ? "本机回退所需数据超过 384 MiB，无法安全切换，请保留原档。"
        : "存档大小超出当前换机上限（128 MiB），请保留原档。");
}
