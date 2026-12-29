using System.Buffers.Binary;
using System.IO.Compression;

// 仅接入本版技能页和建角用的回放。录像与对战记录不属于 MOD 媒体。
internal static class ModSkillReplay
{
    internal const int MaxBytes=16*1024*1024;
    private const int MaxBlock=64*1024*1024;
    private const string Skill="replay/skillreplay/", Intro="replay/intro/";
    private const string LiveSkill="Replay/SkillReplay/", LiveIntro="Replay/Intro/";

    internal static bool IsSource(string path)
    {
        static bool Name(string s)=>s.Length is >0 and <=120 && s.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-');
        if(!path.EndsWith(".rep",StringComparison.Ordinal))return false;
        if(path.StartsWith(Intro,StringComparison.Ordinal))return Name(path[Intro.Length..^4]);
        if(!path.StartsWith(Skill,StringComparison.Ordinal))return false;
        var parts=path[Skill.Length..^4].Split('/');
        return parts.Length==2&&Name(parts[0])&&Name(parts[1]);
    }

    internal static string Target(string source)
    {
        ModImport.ValidatePath(source,"replay");
        return source.StartsWith(Skill,StringComparison.Ordinal)?LiveSkill+source[Skill.Length..]:LiveIntro+source[Intro.Length..];
    }

    internal static bool IsTarget(string path)=>
        path.StartsWith(LiveSkill,StringComparison.Ordinal)||path.StartsWith(LiveIntro,StringComparison.Ordinal);

    private static void Require(bool valid)
    {
        if(!valid)throw new InvalidDataException("技能或建角回放数据不完整，请使用兼容本版的 1.4 REP 文件。");
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc=uint.MaxValue;
        foreach(var value in bytes)
        {
            crc^=value;
            for(int j=0;j<8;++j)crc=(crc>>1)^((crc&1)==0?0u:0xedb88320u);
        }
        return ~crc;
    }

    private static int Number(byte[] data,ref int offset)
    {
        Require(offset<=data.Length-4);
        int result=BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset));
        offset+=4;
        Require(result>=0);
        return result;
    }

    private static byte[] Inflate(byte[] data,ref int offset)
    {
        int length=Number(data,ref offset);
        Require(length>=8&&length<=data.Length-offset);
        using var input=new MemoryStream(data,offset,length,false);
        using var z=new ZLibStream(input,CompressionMode.Decompress);
        using var output=new MemoryStream();
        byte[] buffer=new byte[16384];
        int n;
        while((n=z.Read(buffer))>0)
        {
            Require(output.Length+n<=MaxBlock);
            output.Write(buffer,0,n);
        }
        Require(input.Position==input.Length&&output.Length!=0);
        offset+=length;
        return output.ToArray();
    }

    internal static void Validate(string path)
    {
        using var stream=File.OpenRead(path);
        Require(stream.Length is >390 and <=MaxBytes);
        byte[] data=new byte[stream.Length];
        stream.ReadExactly(data);
        Require(BinaryPrimitives.ReadUInt32LittleEndian(data)==Crc32(data.AsSpan(8)));
        int p=4;
        Require(Number(data,ref p)==data.Length-8&&data[8]==1&&
            BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(9))==1.4f&&data[13]==0);
        p=14;
        Require(Number(data,ref p)==372);
        p=58;
        int duration=Number(data,ref p);
        p=390;
        byte[] frames=Inflate(data,ref p),table=Inflate(data,ref p);
        Require(p==data.Length);
        p=0;
        int count=Number(table,ref p);
        Require(count is >0 and <=1_000_000 && count<=table.Length/12);
        var ids=new bool[count];
        for(int i=0;i<count;++i)
        {
            int id=Number(table,ref p),size=Number(table,ref p);
            Require(id<count&&!ids[id]&&size is >=4 and <=65535&&size<=table.Length-p);
            ids[id]=true;
            p+=size;
        }
        int names=Number(table,ref p);
        Require(names is >0 and <=65535);
        for(int i=0;i<names;++i)
        {
            int size=Number(table,ref p);
            Require(size is >0 and <=1024&&size<table.Length-p&&table[p+size]==0&&
                !table.AsSpan(p,size).Contains((byte)0));
            p+=size+1;
        }
        Require(p==table.Length);
        int last=0;
        p=0;
        while(p<frames.Length)
        {
            int time=Number(frames,ref p),keys=Number(frames,ref p);
            Require(time>=last&&time<=duration&&keys%4==0&&keys<=65536&&keys<=frames.Length-p);
            last=time;
            for(int i=0;i<keys;i+=4)Require(Number(frames,ref p)<count);
            int xy=Number(frames,ref p);
            Require(xy%4==0&&xy<=65536&&xy<=frames.Length-p);
            p+=xy;
        }
    }
}
