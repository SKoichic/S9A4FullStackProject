using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

internal sealed partial class ModManager
{
    // 可按已经保存的 GM 档期生成变体。每次从嵌入的原文开始，绝不在上次输出上重复平移。
    partial void ConfigureActivityRepairs(Dictionary<string, byte[]> files,ref bool includeJewel,byte[]? calendar);
    partial void ConfigureWideRoom(Dictionary<string, byte[]> files);

    // 固定的是已发行原版修复的内容，和作品标题、用户的导入 ID、优先级无关。
    // 依次为合金 1.0.0 和成长 1.0.0 / 1.0.1 / 1.0.2。保留老版本标识以便跨版本升级。
    private static readonly HashSet<string> LegacyRepairs = new(StringComparer.Ordinal)
    {
        "718D71BC4E8F2244268FCD17150D3BD20AD88FE232D1EED79276975AA4E47E99",
        "1B13D818809B3787B30C9A43BFC03688ABB9689D72EC1C54E497314E9B711B2F",
        "34058BF96E0A9D1FB0F2421D562CF924B0269B395E88919EF45C2D3D828257E8",
        "9A2D338D5A0834A3CD62D1CAD2AE2403A6B115F35AAA0C688851A3D2189018A3"
    };

    private static string RepairDigest(IEnumerable<string> lines)
    {
        // 保留原来的 ordinal 顺序和行间单个 LF。已排序的清单无需再次排序。
        var rows=lines.ToArray();
        for(int i=1;i<rows.Length;i++)
        {
            if(string.CompareOrdinal(rows[i-1],rows[i])<=0)continue;
            Array.Sort(rows,StringComparer.Ordinal);
            break;
        }
        if(rows.Length<128)
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",rows))));

        // 大组逐行编码，不生成整组 UTF-16 拼接副本。每次依然重算完整清单摘要。
        int length=rows.Length-1;
        foreach(string line in rows)length=checked(length+Encoding.UTF8.GetByteCount(line));
        byte[] buffer=System.Buffers.ArrayPool<byte>.Shared.Rent(length);
        try
        {
            int used=0;
            for(int i=0;i<rows.Length;i++)
            {
                if(i!=0)buffer[used++]=10;
                used+=Encoding.UTF8.GetBytes(rows[i].AsSpan(),buffer.AsSpan(used));
            }
            return Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0,used)));
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer,clearArray:true); }
    }
    private static string ContentDigest(ModPack p) =>
        RepairDigest(p.Files.Select(f=>f.Path.ToLowerInvariant()+"\t"+f.Hash));
    private static bool LegacyRepair(ModPack p) => p.RepairKey==null &&
        p.Files.Length is 6 or 80 or 81 or 82 && LegacyRepairs.Contains(ContentDigest(p));
    private static bool Expansion(ModPack p) => p.RepairKey==null && !LegacyRepair(p);
    private static string RepairId(string key,string digest) =>
        RepairDigest([key,digest])[..32].ToLowerInvariant();
    private sealed class Repair(string key,string digest,Dictionary<string,byte[]> files)
    {
        public string Key { get; }=key;
        public string Digest { get; }=digest;
        public Dictionary<string,byte[]> Files { get; }=files;
        public string Id { get; }=RepairId(key,digest);
    }
    private static bool ValidRepairKey(string key) => key.Length is >0 and <=64 &&
        key.All(c=>char.IsAsciiLetterOrDigit(c)||c=='-');

    // 每次启动计划、应用和 GM 查询都要重新读取活动配置。超过一万份的宝戒
    // 战斗资料不含变化日期，与启动器同寿命，只解压和计算一次资源摘要。
    private sealed record TemplateSet(Dictionary<string,byte[]> Files, Repair Jewel, Repair JewelSkills, Repair CrowEffect,
        Dictionary<byte[],Lazy<string>> EmbeddedHashes);
    private static readonly Lazy<TemplateSet> RepairTemplates=new(ReadTemplates);
    private static TemplateSet ReadTemplates()
    {
        using var raw=typeof(ModManager).Assembly.GetManifestResourceStream("CN100.Repairs.zip")
            ?? throw new InvalidDataException("启动器缺少内置修复资源，请重新安装本版启动器。");
        using var zip=new ZipArchive(raw,ZipArchiveMode.Read);
        var files=new Dictionary<string,byte[]>(Names);
        var jewel=new Dictionary<string,byte[]>(Names);
        const string jewelPrefix=JewelAttributes+"/";
        var skills=new Dictionary<string,byte[]>(Names);
        const string skillPrefix=JewelSkillAttributes+"/";
        var follower=new Dictionary<string,byte[]>(Names);
        const string followerPrefix=JewelCrowEffect+"/";
        foreach(var entry in zip.Entries)
        {
            string path=entry.FullName.Replace('\\','/').Normalize().ToLowerInvariant();
            if(path.EndsWith('/'))continue;
            // 组根的作者说明不参与资源签名，和旧目录导入时保持一致。
            if(path[(path.IndexOf('/')+1)..] is "pack.json" or "readme.md" or "readme.txt")continue;
            using var input=entry.Open();
            // 直接读入最终数组，仍须读到条目末尾并核对展开长度。
            byte[] contents=new byte[checked((int)entry.Length)];
            input.ReadExactly(contents);
            if(input.ReadByte()!=-1)throw new InvalidDataException("启动器内置修复长度异常。"+path);
            if(path.StartsWith(jewelPrefix,StringComparison.Ordinal))
                jewel.Add(path[jewelPrefix.Length..],contents);
            else if(path.StartsWith(skillPrefix,StringComparison.Ordinal))
                skills.Add(path[skillPrefix.Length..],contents);
            else if(path.StartsWith(followerPrefix,StringComparison.Ordinal))
                follower.Add(path[followerPrefix.Length..],contents);
            else files.Add(path,contents);
        }
        if(!jewel.ContainsKey("merge/list/stackable.lst"))
            throw new InvalidDataException("精灵宝戒内置附魔资料缺少清单。");
        CheckJewelSkillCards(skills);
        if(!follower.ContainsKey("merge/list/stackable.lst"))
            throw new InvalidDataException("缺少黑鸦之境追随者的战斗资料清单。");
        // 仅收录本次解压的原始数组。动态资源一律用新数组替换，不能写回模板。
        // 字典发布后只读，按引用区分同路径的不同版本，未启用的分支不提前计算。
        var hashes=new Dictionary<byte[],Lazy<string>>(files.Count,ReferenceEqualityComparer.Instance);
        foreach(var original in files.Values)
            hashes.TryAdd(original,new Lazy<string>(()=>Convert.ToHexString(SHA256.HashData(original))));
        return new TemplateSet(files,MakeRepair(JewelAttributes,jewel),MakeRepair(JewelSkillAttributes,skills),
            MakeRepair(JewelCrowEffect,follower),hashes);
    }

    // 四组临时等级共用原有 675 个附魔组。仅在读取嵌入模板时核一次清单。
    private static void CheckJewelSkillCards(Dictionary<string,byte[]> skills)
    {
        const int first=490851475, count=675*4;
        const string error="精灵宝戒技能附魔清单与资源不符。";
        if(skills.Count!=count+1 || !skills.TryGetValue("merge/list/stackable.lst",out var list))
            throw new InvalidDataException(error);
        using var lines=new StringReader(new UTF8Encoding(false,true).GetString(list).TrimStart('\uFEFF'));
        for(int id=first;id<first+count;id++)
        {
            string path=$"stackable/elfjewel/{id}.stk";
            if(lines.ReadLine()!=$"{id}\t`{path}`" ||
               !skills.TryGetValue("pvf/"+path,out var body) || body.Length==0)
                throw new InvalidDataException(error);
        }
        if(lines.ReadLine()!=null)throw new InvalidDataException(error);
    }

    private static Repair MakeRepair(string key,Dictionary<string,byte[]> resources,
        Dictionary<byte[],Lazy<string>>? embedded=null)
    {
        string DigestOf(byte[] bytes) =>
            embedded!=null && embedded.TryGetValue(bytes,out var original)
                ? original.Value : Convert.ToHexString(SHA256.HashData(bytes));
        string digest=RepairDigest(resources.Select(x=>x.Key+"\t"+DigestOf(x.Value)));
        return new Repair(key,digest,resources);
    }

    // 只缓存当前实例最近一次成功编排的变体。计划、提交前复核和提权交接均重新读取
    // 活动文件，与上次逐字节比较；模板和宽屏配置在本进程中来自只读内嵌资源。
    private sealed record RepairSnapshot(byte[]? Calendar, Repair[] Repairs);
    private RepairSnapshot? lastRepairs;
    private Repair[] ReadRepairs()
    {
        string file=Path.Combine(serviceDir,"state","activities.json");
        byte[]? calendar=null;
        try {if(File.Exists(file))calendar=File.ReadAllBytes(file);}
        catch(FileNotFoundException){}
        catch(DirectoryNotFoundException){}
        if(Volatile.Read(ref lastRepairs) is {} previous && (calendar==null)==(previous.Calendar==null) &&
           calendar.AsSpan().SequenceEqual(previous.Calendar))return previous.Repairs;
        var repairs=BuildRepairs(calendar);
        Volatile.Write(ref lastRepairs,calendar is {Length:>1024*1024} ? null : new RepairSnapshot(calendar,repairs));
        return repairs;
    }

    private Repair[] BuildRepairs(byte[]? calendar)
    {
        var templates=RepairTemplates.Value;
        // 日期替换和入口地图按本次配置新建字节数组，不回写原表。
        var files=new Dictionary<string,byte[]>(templates.Files,Names);
        bool includeJewel=false;
        ConfigureActivityRepairs(files,ref includeJewel,calendar);
        ConfigureWideRoom(files);
        // 乱入和追随者属于黑鸦周常本身。宝戒只改变本场概率。
        const string monsterList=JewelCrow+"/merge/list/monster.lst";
        if (!files.TryGetValue("_variants/"+monsterList,out var definitions))
            throw new InvalidDataException("黑鸦之境缺少乱入清单。");
        files.Add(monsterList,definitions);
        if(!files.ContainsKey("320/pvf/live/event/kor/2021/0624_bladespoiler/dailygiftevent.evt") ||
           !files.ContainsKey("2107/pvf/event/levelupandspecevent.evt") ||
           !files.ContainsKey("2107/pvf/event/songofbladespeceventscript.evt"))
            throw new InvalidDataException("启动器内置的活动脚本不完整，已保留当前资料。");

        var result=new List<Repair>{templates.CrowEffect};
        if(includeJewel)
        {
            result.Add(templates.Jewel);
            result.Add(templates.JewelSkills);
        }
        foreach(var group in files.Where(x=>!x.Key.StartsWith('_'))
                    .GroupBy(x=>{
                        int slash=x.Key.IndexOf('/');
                        return slash<0 ? x.Key : x.Key[..slash];
                    }))
        {
            if(!ValidRepairKey(group.Key))throw new InvalidDataException("内置修复目录名无效。");
            var resources=new Dictionary<string,byte[]>(Names);
            foreach(var pair in group.OrderBy(x=>x.Key,StringComparer.Ordinal))
            {
                if(!pair.Key.Contains('/'))throw new InvalidDataException("内置资源缺少分类目录。");
                string path=pair.Key[(group.Key.Length+1)..];
                resources.Add(path,pair.Value);
            }
            result.Add(MakeRepair(group.Key,resources,templates.EmbeddedHashes));
        }
        return result.OrderBy(r=>r.Key,StringComparer.Ordinal).ToArray();
    }

    // 同时比较键和内容。全新客户端即使没有安装任何拓展，也必须先安装基础资料。
    private static bool NeedsRepairs(Catalog data,Repair[] desired) =>
        data.Packs.Any(LegacyRepair) ||
        !data.Packs.Where(p=>p.RepairKey!=null).Select(p=>p.Id).SequenceEqual(RepairsFor(data,desired).Select(x=>x.Id));

    // A replacement of 490026540 is meaningful only alongside the 224 actual items.
    // Always start from the embedded templates. A later disable restores 2646's
    // previous protected box. Launcher, GM and deployment compare the same ids.
    private static bool SanctuaryPack(ModPack pack) =>
        CN100.Mods.SanctuaryRelease.Sealed && pack.Enabled && pack.RepairKey==null &&
        pack.Files.Length>=225 && pack.Files.Any(f=>f.Path=="merge/list/equipment.lst") &&
        ContentDigest(pack)==CN100.Mods.SanctuaryRelease.PackageDigest;

    private static Repair[] RepairsFor(Catalog data,Repair[] templates)
    {
        const string key=CN100.Mods.SanctuaryRelease.RepairKey;
        const string path="pvf/"+CN100.Mods.SanctuaryRelease.BoxPath;
        if(!templates.Any(r=>r.Key==key))return templates;
        if(!data.Packs.Any(SanctuaryPack))return templates.Where(r=>r.Key!=key).ToArray();
        return templates.Select(r=>{
            if(r.Key!="2646" || !r.Files.ContainsKey(path))return r;
            var files=new Dictionary<string,byte[]>(r.Files,Names);
            files.Remove(path);
            return MakeRepair(r.Key,files,RepairTemplates.Value.EmbeddedHashes);
        }).ToArray();
    }

    // 保留本机服务识别所需的已提交记录。副本与玩家的“作品”物理分开，旧版仍可回滚。
    private string RepairFolder => Path.Combine(home,"Repairs");
    private ModPack StageRepair(Repair repair)
    {
        // RepairFolder 和暂存目录始终同卷，外置客户端不参与 Directory.Move。
        string staging=Path.Combine(home,"Staging",NewId());
        ModImport.CheckParents(RepairFolder);
        ModImport.CheckParents(staging);
        if(Path.Exists(staging))throw new IOException("修复暂存目录已存在，请重新操作。");
        Directory.CreateDirectory(staging);
        try
        {
            var pack=ModImport.StageRepair(repair.Key,staging,repair.Id,repair.Files);
            if(pack.Files.Length>12000 || ContentDigest(pack)!=repair.Digest)
                throw new InvalidDataException($"内置修复 {repair.Key} 的资源路径与目录不一致。");
            Directory.CreateDirectory(RepairFolder);
            return StoreRepair(pack,staging);
        }
        finally { TryClean(staging); }
    }

    private Catalog WithRepairs(Catalog next,Repair[] desired)
    {
        ModPack Prepare(Repair repair)
        {
            // 同一批附魔资料在其它活动改期时无需重新创建一万份临时文件。
            // 已安装清单由 Load 核过签名，实际文件在此逐一按摘要核对。
            if(next.Packs.FirstOrDefault(p=>p.RepairKey==repair.Key&&p.Id==repair.Id) is {} previous &&
               Directory.Exists(Path.Combine(RepairFolder,CopyName(previous)))&&
               ContentDigest(previous)==repair.Digest)
            {
                foreach(var f in previous.Files)RequireHash(Source(previous,f),f.Hash);
                return previous;
            }
            return StageRepair(repair);
        }
        var packs=desired.Select(Prepare).Concat(next.Packs.Where(Expansion)).ToArray();
        if(packs.Select(p=>p.Id).Distinct(Names).Count()!=packs.Length)
            throw new InvalidDataException("内置修复与已有资料标识重复，已保留旧组合。");
        return next with {Packs=packs};
    }
}
