using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed partial class ModManager
{
    private sealed record ItemPatch(string Owner, string SourcePath, ModFile File);
    private sealed record ItemValue(string Text, string Owner);
    private sealed record ItemDisplay(ItemValue Caption, string Icon, int Frame, string EquipmentType);
    private static readonly Regex ItemEquipmentType = new(
        @"(?m)^[ \t]*\[equipment type\][ \t]*(?:(?://[^\r\n]*)?\r?\n[ \t]*)*(?:\{\s*(?:8|9|10)\s*=\s*)?\x60([^\x60\r\n]+)\x60",
        RegexOptions.CultureInvariant);
    private sealed record GmCatalogRules(Dictionary<string,string>? GmMergedItemFields = null);
    private sealed record ItemListPatch(bool Replace, Dictionary<int, ItemValue> Entries);

    // 表号仅对应构建期核实的 BasePvf 的 list/n_string.lst。
    private static readonly string[] BaseItemTables =
    [
        "character", "common", "dungeon", "equipment", "etc", "itemshop", "map", "monster", "npc",
        "passiveobject", "pet", "quest", "skill", "stackable", "town", "worldmap", "creature", "aicharacter",
        "epicquest", "region", "ui", "mission", "randomoption", "event", "chatemoticon", "clientonly",
        "storybookquest", "gameservermsg", "live_quest", "cinematic", "skin", "aradadventure", "cos"
    ];
    private static readonly Regex ItemListLine = new(@"^(\d+)\s+\x60([^\x60\r\n]+)\x60\s*(?://.*)?$", RegexOptions.CultureInvariant);
    private static readonly Regex ItemNameLine = new(@"^(?:\{\s*(?:8|9|10)\s*=\s*)?\x60([^\x60\r\n]+)\x60\s*\}?\s*(?://.*)?$", RegexOptions.CultureInvariant);

    private CatalogIndex OverlayItems(List<CatalogItem> rows, string digest, CancellationToken stop)
    {
        YieldToLaunch(stop);
        RequireIdle();
        ModImport.CheckParents(catalog);
        using var hold = File.OpenRead(catalog);
        var data = Load();
        if (digest == BasePvf || digest != data.AppliedPvfHash || !ActiveScripts(data.Packs).Any())
            throw new InvalidDataException("客户端 PVF 与已应用的游戏资料不匹配，无法从原版还原物品目录。");

        if (data.TextLayout==0)
            throw new InvalidDataException("当前作品正在等待重新合并，请先刷新 GM 管理或开始游戏。");
        ValidateRules(data);
        // 只接受本次 PVF 和作品规则摘要同时核对通过的输出，不从日志或旧缓存推断覆盖结果。
        var merged = new Lazy<Dictionary<string,string>?>(() =>
            JsonSerializer.Deserialize<GmCatalogRules>(data.ServerRules!)?.GmMergedItemFields);
        // 按 PrepareScript 的清单顺序处理。文字表由合并器按键依次覆盖。
        var edits = new Dictionary<string, List<ItemPatch>>(Names);
        foreach (var pack in ActiveScripts(data.Packs))
        foreach (var file in pack.Files.Where(IsScript).OrderBy(f => f.Kind == "merge"))
        {
            string target = file.Path[(file.Kind.Length + 1)..].ToLowerInvariant();
            var patch = new ItemPatch(pack.RepairKey==null?pack.Name:"", Source(pack, file), file);
            if (!edits.TryGetValue(target, out var parts)) edits[target] = parts = [];
            parts.Add(patch);
        }

        var verified = new HashSet<string>(Names);
        IEnumerable<(string Line, string Owner)> Lines(IEnumerable<ItemPatch> parts)
        {
            foreach (var part in parts)
            {
                YieldToLaunch(stop);
                using var reader = new StringReader(ReadItemPatch(part));
                verified.Add(part.SourcePath);
                while (reader.ReadLine() is string line)
                {
                    line = line.TrimStart();
                    if (line.Length == 0 || line.StartsWith("//") || Names.Equals(line.TrimEnd(), "#PVF_File")) continue;
                    yield return (line, part.Owner);
                }
            }
        }

        ItemListPatch ListChanges(string category)
        {
            var values = new Dictionary<int, ItemValue>();
            if (!edits.TryGetValue($"list/{category}.lst", out var parts)) return new(false, values);
            // 第一份整表可作为后续按编号合并的底表。中途再遇整表需以原包词元合并，不能猜最终路径。
            if (parts.Skip(1).Any(p => p.File.Kind != "merge"))
                throw new InvalidDataException($"多个作品整表修改了 {category}.lst，无法确认最终的物品编号。");
            bool replace = parts[0].File.Kind == "pvf";
            foreach (var part in parts)
            foreach (var (line, owner) in Lines([part]))
            {
                var pair = ItemListLine.Match(line);
                if (!pair.Success || !int.TryParse(pair.Groups[1].Value, out int id))
                    throw new InvalidDataException($"「{owner}」的 {category}.lst 中有无法辨认的编号或路径。");
                string path = pair.Groups[2].Value.Replace('\\', '/').ToLowerInvariant();
                if (path.Contains(':') || path.Split('/').Any(s => s is "" or "." or ".."))
                    throw new InvalidDataException($"「{owner}」的 {category}.lst 路径异常。");
                // 与合并器 OverlayList 相同，依次覆盖同一编号。整表内不接受重复编号。
                if (part.File.Kind == "pvf" && values.ContainsKey(id))
                    throw new InvalidDataException($"{category}.lst 中编号 {id} 对应多个条目。");
                values[id] = new(path, owner);
            }
            if (!replace && values.Count == 0) throw new InvalidDataException($"{category}.lst 缺少合并条目。");
            return new(replace, values);
        }

        var oldTables = BaseItemTables.Select((stem, id) => (path: $"string/{stem}.chn.str", id))
            .ToDictionary(pair => pair.path, pair => pair.id, Names);
        var tables = ListChanges("n_string");
        if (!tables.Replace)
            foreach (var (path, id) in oldTables) tables.Entries.TryAdd(id, new(path, ""));
        var baseNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var byPath = new Dictionary<string, CatalogItem>(Names);
        var references = new HashSet<(int Id,string Path,string Key)>();
        foreach (var row in rows)
        {
            // 纯文字参考只补原表证据。既不注册路径，也不使任何隐藏脚本生效。
            if (row.id == CaptionReference) references.Add((row.captionFor,row.path,row.key));
            else byPath.TryAdd(row.path, row);
            if (row.key.Length != 0) baseNames.TryAdd(row.key, row.name);
        }

        var strings = new Dictionary<string, Dictionary<string, ItemValue>>(Names);
        int missingNames = 0, changedPlaceholders = 0;
        // 缺译文可按编号显示，表号、文件、摘要或编号重定向错误仍须中止。
        ItemValue? Translate(string key, int itemId, string itemPath, out bool inherited)
        {
            int sep = key.IndexOf("::", StringComparison.Ordinal);
            if (sep < 1 || !int.TryParse(key.AsSpan(0, sep), out int id) || !tables.Entries.TryGetValue(id, out var table))
                throw new InvalidDataException($"无法确定文字引用 {key} 使用的中文表。");
            string token = key[(sep + 2)..], path = table.Text;
            if (!edits.ContainsKey(path) && !oldTables.ContainsKey(path)) path = "string/" + path;
            bool registered = oldTables.TryGetValue(path, out int oldId);
            string? original = registered ? baseNames.GetValueOrDefault($"{oldId}::{token}") : null;
            inherited = registered && id == oldId && original == token &&
                (references.Contains((itemId,itemPath,key)) ||
                 (byPath.TryGetValue(itemPath,out var baseline) && baseline.key == key &&
                  (baseline.id < 0 || baseline.id == itemId)));
            if (edits.TryGetValue(path, out var parts))
            {
                if (!strings.TryGetValue(path, out var contents))
                {
                    contents = new(StringComparer.Ordinal);
                    strings.Add(path, contents);
                    foreach (var (line, owner) in Lines(parts))
                    {
                        int split = line.IndexOf('>');
                        if (split <= 0) continue;
                        string k = line[..split].Trim().Trim('\uFEFF').Trim();
                        if (k.Length == 0 || k.StartsWith("//", StringComparison.Ordinal)) continue;
                        contents[k] = new(line[(split + 1)..].TrimEnd('\0').Trim(), owner);
                    }
                }
                // MergeRegisteredText 对已登记文字表的 pvf 和 merge 输入都逐键覆盖。
                // 没提到的键沿用原值。显式空值不允许回退到旧译文。
                if (contents.TryGetValue(token, out var change)) return change;
            }
            return original == null ? null : new(original, table.Owner);
        }

        static ItemDisplay? ParseDisplay(string content, string owner, bool equipment)
        {
            var lines = content.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries)
                .Select(x=>x.TrimStart()).Where(x=>x.Length!=0&&!x.StartsWith("//"))
                .Select(x=>(x,owner));
            var value = ReadItemCaption(lines,equipment);
            if (value == null) return null;
            string equipmentType = equipment ? ItemEquipmentType.Match(content).Groups[1].Value.Trim() : "";
            var image = Regex.Match(content,@"(?im)^\s*\[icon\]\s*(?:\{\s*(?:8|9|10)\s*=\s*)?\x60([^\x60\r\n]+)\x60\s*\}?\s*(\d+)");
            if (!image.Success || !int.TryParse(image.Groups[2].Value,out int frame))
                return new(value, "", -1, equipmentType);
            return new(value, image.Groups[1].Value.Replace('\\','/').TrimStart('/'), frame, equipmentType);
        }

        ItemDisplay? ReadDisplay(ItemPatch source, bool equipment)
        {
            YieldToLaunch(stop);
            string content = ReadItemPatch(source);
            verified.Add(source.SourcePath);
            return ParseDisplay(content, source.Owner, equipment);
        }

        // 新脚本按合并器顺序整份覆盖。多来源原版脚本按词元合并，优先读取已提交的最终字段。
        // 旧组合没有最终字段时，只有各来源的检索信息一致才能确认，期限、奖励等差异不影响检索。
        ItemDisplay? ResolveDisplay(List<ItemPatch> parts, string path, bool equipment)
        {
            if (parts.Count > 1 && merged.Value is { } fields && fields.TryGetValue(path, out var active))
            {
                if (string.IsNullOrWhiteSpace(active)) return null;
                var applied = ParseDisplay(active, "", equipment);
                if (applied == null) return null;
                // 名称沿用提供该字段的来源。其余所有输入仍须通过末尾的逐件摘要核对。
                for (int i = parts.Count - 1; i >= 0; i--)
                {
                    var source = ReadDisplay(parts[i], equipment);
                    if (source != null && source.Caption.Text == applied.Caption.Text)
                        return applied with { Caption = source.Caption };
                }
                return applied;
            }
            var final = ReadDisplay(parts[^1], equipment);
            if (final == null || parts.Count == 1 || !byPath.ContainsKey(path)) return final;
            for (int i = 0; i < parts.Count - 1; i++)
            {
                var other = ReadDisplay(parts[i], equipment);
                if (other == null || other.Caption.Text != final.Caption.Text || !Names.Equals(other.Icon, final.Icon)
                    || other.Frame != final.Frame)
                    return null;
                // 旧合包没有最终部位字段时，仅在各来源一致时沿用。部位不确定
                // 不应使已核实的名称和图标失效，更不能退回目录猜测。
                if (other.EquipmentType != final.EquipmentType)
                    final = final with { EquipmentType = "" };
            }
            return final;
        }

        var conflicts = new HashSet<(int Id, string Kind)>();
        var scripts = new Dictionary<string, ItemDisplay?>(Names);
        CatalogItem? Resolve(int id, string kind, string path, string owner)
        {
            YieldToLaunch(stop);
            string name, key, icon="", equipmentType="";int frame=-1;
            if (edits.TryGetValue(path, out var parts))
            {
                if (parts.Any(p=>p.File.Kind != "pvf")) throw new InvalidDataException($"物品脚本 {path} 的来源异常。");
                if (!scripts.TryGetValue(path, out var resolved))
                    scripts[path] = resolved = ResolveDisplay(parts, path, kind=="装备");
                if (resolved == null)
                {
                    // 不把无法确认的条目交给选择、面板或提交校验。其他编号仍可正常查找。
                    if (conflicts.Add((id,kind)) && conflicts.Count <= 20)
                        log($"GM 目录未收录{kind} {id}。无法确认合并后的名称或图标，请检查合并明细。{path}");
                    return null;
                }
                var caption=resolved.Caption;
                name=caption.Text;
                icon=resolved.Icon;
                frame=resolved.Frame;
                equipmentType=resolved.EquipmentType;
                key = name.StartsWith('<') && name.EndsWith('>') && name.Contains("::") ? name[1..^1] : "";
                owner = caption.Owner;
            }
            else if (byPath.TryGetValue(path, out var originalRow))
            {
                name = originalRow.name;
                equipmentType = originalRow.equipmentType;
                key = originalRow.key;icon=originalRow.icon;frame=originalRow.frame;
            }
            else throw new InvalidDataException($"清单中 {kind} {id} 指向的脚本无法还原：{path}");
            if (key.Length != 0)
            {
                var translation = Translate(key,id,path,out bool inherited);
                if (translation != null && translation.Text.Length != 0 && !CatalogSelfReference(key,translation.Text))
                {
                    name = translation.Text;
                    if (owner.Length == 0) owner = translation.Owner;
                }
                else
                {
                    name = NumberedCaption(kind,equipmentType,id);
                    // 已知脚本原样沿用其原表占位不算翻译故障。换表、换键和新作品
                    // 引入的无名项仍要诊断，尤其不能把有译文的条目静默改回占位。
                    bool missing = translation == null || translation.Text.Length == 0;
                    if (missing || !inherited)
                    {
                        if (missing) missingNames++;
                        else changedPlaceholders++;
                        if (missingNames + changedPlaceholders <= 12)
                        {
                            string issue = translation == null ? "目录未找到译文" : missing ? "译文为空" : "名称改为占位";
                            log($"GM 目录 {kind} {id} 的 {key} {issue}，已按编号显示。{path}");
                        }
                    }
                }
            }
            return new CatalogItem(id, name, kind, path, key, owner,icon,frame,equipmentType);
        }

        var result = new List<CatalogItem>(rows.Count);
        void Add(CatalogItem? item)
        {
            if (item != null) result.Add(item);
        }
        var originalLists = rows.Where(row=>row.id>=0).ToLookup(row => row.kind switch
        {
            "装备" => "equipment", "道具" => "stackable", "皮肤" => "skin",
            "宠物" when row.path.StartsWith("pet/", StringComparison.OrdinalIgnoreCase)
                || row.path.EndsWith(".pet", StringComparison.OrdinalIgnoreCase) => "pet",
            "宠物" => "creature", _ => throw new InvalidDataException("原版物品目录含未知分类。")
        });
        foreach (var (category, kind) in new[] { ("equipment","装备"), ("stackable","道具"), ("creature","宠物"), ("skin","皮肤"), ("pet","宠物") })
        {
            var changes = ListChanges(category);
            CatalogItem? Redirect(int id, ItemValue link)
            {
                string raw = link.Text;
                string path = new[] { raw, "list/" + raw, category + "/" + raw }
                    .FirstOrDefault(p => edits.ContainsKey(p) || byPath.ContainsKey(p)) ?? raw;
                return Resolve(id, kind, path, link.Owner);
            }
            var replaced = new HashSet<int>();
            if (!changes.Replace)
            foreach (var row in originalLists[category])
            {
                if (changes.Entries.TryGetValue(row.id, out var link))
                {
                    if (!replaced.Add(row.id)) throw new InvalidDataException($"原版 {category}.lst 的 {row.id} 不唯一。");
                    Add(Redirect(row.id, link));
                }
                else Add(Resolve(row.id, kind, row.path, ""));
            }
            foreach (var (id, link) in changes.Entries)
                if (!replaced.Contains(id) && !IsJewelAttribute(id)) Add(Redirect(id, link));
        }

        // 未涉及名称的脚本也必须来自同一份导入副本。
        foreach (var part in edits.Values.SelectMany(parts => parts))
        {
            YieldToLaunch(stop);
            if (!verified.Contains(part.SourcePath) && Hash(part.SourcePath) != part.File.Hash)
                throw new InvalidDataException($"「{part.Owner}」的 {part.File.Path} 与应用时不一致。");
        }
        RequireIdle();
        if (missingNames + changedPlaceholders != 0)
            log($"GM 目录有 {missingNames} 项缺少译文、{changedPlaceholders} 项新增占位，已按编号显示。");
        string origin = "已核对内置修复和启用的拓展";
        if (conflicts.Count != 0) origin += $" · {conflicts.Count} 项名称或图标待核对，已排除，详见启动日志";
        return new CatalogIndex(digest, origin, result, Convert.ToHexString(SHA256.HashData(hold)), conflicts);
    }

    private static string ReadItemPatch(ItemPatch part)
    {
        ModImport.CheckParents(part.SourcePath);
        using var file = File.OpenRead(part.SourcePath);
        if (file.Length != part.File.Size || file.Length > 64L * 1024 * 1024)
            throw new InvalidDataException($"「{part.Owner}」的 {part.File.Path} 大小异常。");
        byte[] data = new byte[(int)file.Length];
        file.ReadExactly(data);
        if (Convert.ToHexString(SHA256.HashData(data)) != part.File.Hash)
            throw new InvalidDataException($"「{part.Owner}」的 {part.File.Path} 在应用后被修改。");
        // 与 ArchiveAdapter.Decode 使用相同的编码优先级。
        var bytes = data.AsSpan();
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) return new UTF8Encoding(false, true).GetString(bytes[3..]);
        if (bytes.StartsWith(Encoding.Unicode.Preamble)) return new UnicodeEncoding(false, false, true).GetString(bytes[2..]);
        if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble)) return new UnicodeEncoding(true, false, true).GetString(bytes[2..]);
        if (bytes.Length >= 4 && bytes[1] == 0 && bytes[3] == 0) return new UnicodeEncoding(false, false, true).GetString(bytes);
        if (bytes.Length >= 4 && bytes[0] == 0 && bytes[2] == 0) return new UnicodeEncoding(true, false, true).GetString(bytes);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException)
        {
            var gbk = CodePagesEncodingProvider.Instance.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            return gbk?.GetString(data) ?? throw new InvalidDataException("无法识别作品的 GBK 文本。");
        }
    }

    private static ItemValue? ReadItemCaption(IEnumerable<(string Line, string Owner)> lines, bool equipment)
    {
        ItemValue? setName = null;
        string? label = null;
        foreach (var (line, owner) in lines)
        {
            string field = line;
            if (label == null)
            {
                if (line.StartsWith("[name]", StringComparison.Ordinal)) label = "[name]";
                else if (equipment && line.StartsWith("[set name]", StringComparison.Ordinal)) label = "[set name]";
                else continue;
                field = line[label.Length..].TrimStart();
                if (field.Length == 0 || field.StartsWith("//")) continue;
            }
            var match = ItemNameLine.Match(field);
            if (!match.Success || string.IsNullOrWhiteSpace(match.Groups[1].Value))
                return null;
            var value = new ItemValue(match.Groups[1].Value.Trim(), owner);
            if (label == "[name]") return value;
            setName ??= value;
            label = null;
        }
        return setName;
    }
}
