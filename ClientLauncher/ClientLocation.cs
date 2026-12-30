using System.Text.Json;

// 路径只在建立运行上下文时解析。修改选择后重建上下文，避免 MOD、Bridge 和游戏指向不同目录。
internal static class ClientLocation
{
    private const int MaxDepth = 3;
    private static string Settings(string root) => Path.Combine(root, "LauncherUI", "Settings", "client.json");
    private static bool Unavailable(Exception e) => e is IOException or UnauthorizedAccessException or
        InvalidDataException or ArgumentException or NotSupportedException or JsonException;

    // 只有没有配置文件才进入自动模式。配置损坏、不可读或目标失效均须用户重新选择。
    private static string? ReadSelection(string root)
    {
        string file = Settings(root);
        ModImport.CheckParents(file);
        try
        {
            using var input = File.OpenRead(file);
            if (input.Length > 256 * 1024) throw new InvalidDataException("客户端路径配置过大。");
            var path = JsonSerializer.Deserialize<string>(input);
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("客户端路径配置为空。");
            return path;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static bool IsManual(string root)
    {
        try { return ReadSelection(root) != null; }
        catch (Exception e) when (Unavailable(e)) { return true; }
    }

    private static bool Inside(string relative) => !Path.IsPathRooted(relative) && relative != ".." &&
        !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    public static string? Resolve(string root)
    {
        try
        {
            root = Path.GetFullPath(root);
            string? selected = ReadSelection(root);
            if (selected == null) return Discover(root);
            string directory = Path.GetFullPath(selected, root);
            if (!Path.IsPathFullyQualified(selected) &&
                (Path.IsPathRooted(selected) || !Inside(Path.GetRelativePath(root, directory)))) return null;
            return HasGame(directory) ? directory : null;
        }
        catch (Exception e) when (Unavailable(e)) { return null; }
    }

    private static bool HasGame(string directory)
    {
        string exe = Path.Combine(directory, "DNF.exe");
        if (!File.Exists(exe)) return false;
        ModImport.CheckParents(exe);
        return true;
    }

    private static readonly EnumerationOptions Scan = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
        MatchCasing = MatchCasing.CaseInsensitive
    };

    private static string[] Children(string directory, string pattern = "*")
    {
        try
        {
            return Directory.EnumerateDirectories(directory, pattern, Scan)
                .Order(StringComparer.OrdinalIgnoreCase).ThenBy(p => p, StringComparer.Ordinal).ToArray();
        }
        catch (Exception e) when (Unavailable(e)) { return []; }
    }

    private static string? Discover(string root)
    {
        // Client 本层为 0。先检查完同一层的所有候选，再展开下一层；不扫描包外或旁支目录。
        var level = Children(root, "Client");
        for (int depth = 0; level.Length > 0; depth++)
        {
            foreach (var directory in level)
            {
                try { if (HasGame(directory)) return directory; }
                catch (Exception e) when (Unavailable(e)) { }
            }
            if (depth == MaxDepth) break;
            level = level.SelectMany(d => Children(d)).ToArray();
        }
        return null;
    }

    public static void Save(string root, string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new IOException("请选择完整的客户端目录。");
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!HasGame(directory)) throw new IOException("请选择直接包含 DNF.exe 的客户端目录。");
        string relative = Path.GetRelativePath(root, directory);
        string file = Settings(root);
        ModImport.CheckParents(file);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;
        try
        {
            ModImport.CheckParents(file);
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                JsonSerializer.Serialize(output, Inside(relative) ? relative : directory);
                output.Flush(true);
            }
            File.Move(temp, file, overwrite: true);
            created = false;
        }
        finally { if (created) File.Delete(temp); }
    }

    public static void Reset(string root)
    {
        string file = Settings(root);
        ModImport.CheckParents(file);
        try { File.Delete(file); }
        catch (DirectoryNotFoundException) { }
    }
}
