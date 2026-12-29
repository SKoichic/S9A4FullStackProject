using System.Buffers.Binary;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Text.Json;
using PvfCode;

internal sealed class ItemCatalog(PvfGroup pvf)
{
    private static readonly (string List, string Kind)[] Sources =
    [
        ("equipment", "装备"), ("stackable", "道具"), ("creature", "宠物"), ("skin", "皮肤"), ("pet", "宠物")
    ];
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Dictionary<int, string> tables = new();
    private readonly Dictionary<int, Dictionary<string, string>> loaded = new();

    // -2 是纯文字参考，不是脚本路径候补。只记入修复清单实际引用且
    // 在本版原文字表中找到的值，不从物品编号推导键或自造名称。
    private readonly Dictionary<(int Id, string Path, string Key), string> repairNames = new();
    private static readonly Regex RepairName = new(
        @"^(?:\{\s*(?:8|9|10)\s*=\s*)?\x60([^\x60\r\n]+)\x60\s*\}?\s*(?://.*)?$", RegexOptions.CultureInvariant);

    private void ReadRepairName(string dir, int id, string path)
    {
        if (id <= 0 || !path.StartsWith("equipment/", StringComparison.Ordinal) ||
            !path.EndsWith(".equ", StringComparison.Ordinal) || path.Contains(':') ||
            (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
        string root = Path.GetFullPath(Path.Combine(dir, "pvf"));
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return;
        string file = root;
        foreach (string piece in path.Split('/'))
        {
            if (piece.Length == 0 || piece.EndsWith('.') || piece.EndsWith(' ')) return;
            file = Path.Combine(file, piece);
            if (!Path.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return;
        }
        if (!File.Exists(file) || !Path.GetFullPath(file).StartsWith(root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase)) return;

        string? label = null, name = null;
        foreach (var raw in File.ReadLines(file, new System.Text.UTF8Encoding(false, true)))
        {
            string field = raw.TrimStart();
            if (field.Length == 0 || field.StartsWith("//", StringComparison.Ordinal)) continue;
            if (label == null)
            {
                if (field.StartsWith("[name]", StringComparison.Ordinal)) label = "[name]";
                else if (field.StartsWith("[set name]", StringComparison.Ordinal)) label = "[set name]";
                else continue;
                field = field[label.Length..].TrimStart();
                if (field.Length == 0 || field.StartsWith("//", StringComparison.Ordinal)) continue;
            }
            var match = RepairName.Match(field);
            if (!match.Success) return;
            if (label == "[name]") { name = match.Groups[1].Value.Trim(); break; }
            name ??= match.Groups[1].Value.Trim();
            label = null;
        }
        if (name != null && PvfGroup.TryParseNkpiPoolStringRef(name, out int table, out string token))
        {
            string? value = Translation(table, token);
            if (!string.IsNullOrWhiteSpace(value))
                repairNames.TryAdd((id, path, $"{table}::{token}"), value);
        }
    }

    // 有些内置修复只把原有脚本补登记到 .lst。未登记前仅做路径参考，不能出现在原版搜索结果中。
    private IEnumerable<(int Id,string Path)> IndexLinks(PvfFile list, string category, string repairs)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Links(list))
        {
            paths.Add(row.Path);
            yield return row;
        }
        foreach (string dir in Directory.EnumerateDirectories(repairs).Order(StringComparer.Ordinal))
        {
            string patch = Path.Combine(dir, "merge", "list", category + ".lst");
            if (!File.Exists(patch)) continue;
            foreach (var raw in File.ReadLines(patch))
            {
                var fields = raw.Split((char)96);
                if (fields.Length < 3 || !int.TryParse(fields[0], out int id)) continue;
                string path = Normalize(fields[1]);
                if (!pvf.FileAny(path))
                {
                    if (category == "equipment" && !Path.IsPathRooted(fields[1])) ReadRepairName(dir, id, path);
                    continue;
                }
                if (paths.Add(path)) yield return (-1, path);
            }
        }
    }

    internal void Write(TextWriter writer, string repairs)
    {
        var strings = pvf.GetFile("list/n_string.lst") ?? pvf.GetFile("n_string.lst")
            ?? throw new InvalidDataException("未找到本版的文字表目录。");
        foreach (var (id, path) in Links(strings)) tables[id] = path;
        if (tables.Count == 0) throw new InvalidDataException("未能读取中文文字表目录。");

        int written = 0, skipped = 0, extra = 0;
        foreach (var (category, kind) in Sources)
        {
            var list = pvf.GetFile($"list/{category}.lst") ?? pvf.GetFile($"{category}/{category}.lst");
            if (list == null)
            {
                if (category is "equipment" or "stackable") throw new InvalidDataException($"未找到{kind}清单。");
                continue;
            }
            int start = written;
            Console.Error.WriteLine($"正在读取 {list.FileName}");
            foreach (var (id, path) in IndexLinks(list, category, repairs))
            {
                // 不同目录可以使用相同编号。按清单原样保留，禁止简单按编号覆盖。
                var file = pvf.GetFile(path);
                if (file == null) { skipped++; continue; }
                string? name;
                string icon="", equipmentType="";int frame=-1;
                string key = "";
                try
                {
                    name = Caption(file, category == "equipment");
                    if(file.NewPvfRawData is {} buf)
                    {
                        // 只取紧随 [equipment type] 标签的值。[hide equipment] 里
                        // 也会出现装扮部位，目录和图标同样不能作为装备类型。
                        bool needIcon=true, needType=category=="equipment";
                        for(int i=0;i+10<=buf.Length && (needIcon || needType);i+=5)
                        {
                            if(buf[i]!=3)continue;
                            string? tag=pvf.GetNkpiPoolString(BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(i+1)));
                            if(needType && tag=="[equipment type]")
                            {
                                needType=false;
                                if(buf[i+5] is 6 or 8 or 9 or 10)
                                    equipmentType=pvf.GetNkpiPoolString(BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(i+6)))?.Trim()??"";
                            }
                            else if(needIcon && tag=="[icon]")
                            {
                                needIcon=false;
                                if(i+15>buf.Length || buf[i+5] is not(6 or 8 or 9 or 10))continue;
                                icon=Normalize(pvf.GetNkpiPoolString(BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(i+6)))??"");
                                frame=BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(i+11));
                            }
                        }
                    }
                    if (name != null && PvfGroup.TryParseNkpiPoolStringRef(name, out int table, out string token))
                    {
                        key = $"{table}::{token}";
                        name = Translation(table, token);
                    }
                }
                finally
                {
                    // 清空读取器在当前进程缓存的单个脚本，避免留存几十万份数据。
                    file.InitPlainFile(Array.Empty<byte>(), 0, isUpdated: false);
                }
                if (string.IsNullOrWhiteSpace(name)) { skipped++; continue; }
                writer.WriteLine(JsonSerializer.Serialize(new { id, name, kind, path, key, icon, frame, equipmentType }, Json));
                if (id < 0) extra++; else written++;
            }
            if (written == start && category is "equipment" or "stackable")
                throw new InvalidDataException($"{kind}清单没有读出可用名称。");
        }
        foreach (var (item, name) in repairNames)
            writer.WriteLine(JsonSerializer.Serialize(new
            {
                id = -2, name, kind = "装备", path = item.Path, key = item.Key, captionFor = item.Id
            }, Json));
        Console.Error.WriteLine($"另核对 {repairNames.Count} 个仅供文字查找的修复脚本引用。");
        Console.Error.WriteLine($"已读出 {written} 个名称、{extra} 个候补脚本，跳过 {skipped} 个缺少脚本或名称的条目。");
    }

    // 只在包内解析路径。100CN 的 list/ 清单通常已给出含分类目录的完整相对路径。
    private IEnumerable<(int Id, string Path)> Links(PvfFile list)
    {
        using var reader = new StringReader(Text(list));
        const char quote = (char)96;
        while (reader.ReadLine() is string line)
        {
            int start = line.IndexOf(quote);
            if (start < 1 || !int.TryParse(line.AsSpan(0, start), out int id) || id < 0) continue;
            int end = line.IndexOf(quote, start + 1);
            if (end <= start + 1) continue;
            string path = Normalize(line[(start + 1)..end]);
            if (!pvf.FileAny(path) && pvf.GetLstFullPath(list, path, out var resolved))
                path = Normalize(resolved);
            yield return (id, path);
        }
    }

    private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
    private string Text(PvfFile file) => pvf.GetFileText(file, useCompatibleDecompiler: true, showAniError: false);

    // 只加载被物品实际引用的表，保留表号，避免不同 .str 中的同名键互相覆盖。
    private string? Translation(int table, string token)
    {
        if (!loaded.TryGetValue(table, out var entries))
        {
            entries = new(StringComparer.Ordinal);
            loaded.Add(table, entries);
            if (!tables.TryGetValue(table, out var path) || pvf.GetFile(path) is not { } file) return null;
            using var reader = new StringReader(Text(file));
            while (reader.ReadLine() is string line)
            {
                int split = line.IndexOf('>');
                if (split <= 0) continue;
                string key = line[..split].Trim().TrimStart('\uFEFF');
                if (key.Length == 0 || key.StartsWith("//", StringComparison.Ordinal)) continue;
                string value = line[(split + 1)..].Trim().TrimEnd('\0');
                if (value.Length != 0) entries.TryAdd(key, value);
            }
        }
        return entries.GetValueOrDefault(token);
    }

    private string? Caption(PvfFile file, bool equipment)
    {
        // 沿用 PvfGroup.ScanNameFromRawTokens 的公开脚本词元含义。读取器已经打开
        // 脚本，保留原始文字引用，以便 MOD 改文字表时可按表号和键刷新中文名。
        if (file.NewPvfRawData is { } script)
        {
            string? setName = null;
            for (int i = 0; i + 10 <= script.Length; i += 5)
            {
                if (script[i] != 3 || script[i + 5] is not (6 or 8 or 9 or 10)) continue;
                string? label = pvf.GetNkpiPoolString(BinaryPrimitives.ReadInt32LittleEndian(script.AsSpan(i + 1)));
                if (label != "[name]" && !(equipment && label == "[set name]")) continue;
                string? text = pvf.GetNkpiPoolString(BinaryPrimitives.ReadInt32LittleEndian(script.AsSpan(i + 6)))?.Trim();
                if (string.IsNullOrWhiteSpace(text)) continue;
                if (label == "[name]") return text;
                setName ??= text;
            }
            if (setName != null) return setName;
        }
        return pvf.GetItemName(file)?.Trim();
    }
}
