using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;

internal sealed partial class GameRuntime
{
    internal string BugClientLogFile => Path.Combine(client,"100Plugins","us100_client.log");
    internal string BugLogBridgeFile => Path.Combine(bridgeDir, "Logs", "launcher.log");
}

internal static partial class BugLogSources
{
    // Lines 仅供内存中的脱敏器消费，不能直接序列化给界面或归档。
    internal sealed record Source(string Kind, string[] Lines, bool Truncated, string Status);
    private const int ByteLimit = 256 * 1024, LineLimit = 2000, LineBytes = 4 * 1024;

    internal static Source[] Read(GameRuntime game) =>
    [
        ReadOne("launcher", Path.Combine(game.Logs, "单机启动.log")),
        ReadOne("service", Path.Combine(game.ServiceLogs, "server.log")),
        ReadOne("bridge", game.BugLogBridgeFile),
        ReadOne("client", game.BugClientLogFile)
    ];

    private static Source ReadOne(string kind, string path)
    {
        try
        {
            using var file = OpenLog(path);
            long length = file.Length;
            if (length == 0) return new(kind, [], false, "空文件");
            int size = (int)Math.Min(length, kind is "client" or "bridge" ? ByteLimit/2 : ByteLimit);
            file.Position = length - size;
            var bytes = new byte[size];
            file.ReadExactly(bytes);
            CheckHandle(file.SafeFileHandle, path, false);
            if (file.Length < length) throw new IOException();
            return CompleteLines(kind, bytes, length > size);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        { return new(kind, [], false, "缺少"); }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException)
        { return new(kind, [], false, "受保护"); }
        catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException)
        { return new(kind, [], false, "读取失败"); }
    }

    // 从末尾反查换行。不能确定边界的首行、仍在写入的末行和超长行都整行舍弃。
    private static Source CompleteLines(string kind, ReadOnlySpan<byte> bytes, bool cutHead)
    {
        int end = bytes.LastIndexOf((byte)'\n');
        bool clipped = cutHead || end != bytes.Length - 1;
        var rows = new List<string>();
        int lines = kind is "client" or "bridge" ? LineLimit/2 : LineLimit;
        for (int n = 0; n < lines && end >= 0; n++)
        {
            int start = bytes[..end].LastIndexOf((byte)'\n') + 1;
            if (start == 0 && cutHead) break;
            var line = bytes[start..end];
            end = start - 1;
            if (line.Length > 0 && line[^1] == '\r') line = line[..^1];
            if (start == 0 && line.StartsWith("\uFEFF"u8)) line = line[3..];
            if (line.Length > LineBytes || !Utf8.IsValid(line))
            { clipped = true; continue; }
            string text = Encoding.UTF8.GetString(line);
            if (text.Any(c => (char.IsControl(c) && c != '\t') || c is '\u2028' or '\u2029'))
            { clipped = true; continue; }
            rows.Add(text);
        }
        rows.Reverse();
        return new(kind, rows.ToArray(), clipped || end >= 0, "已读取");
    }

    // 四份日志与本机查看器允许并发追加。指纹和 ZIP 回读不共享写入。
    internal static FileStream OpenLog(string path) => OpenSafe(path, FileShare.ReadWrite);
    internal static FileStream OpenSafe(string path) => OpenSafe(path, FileShare.Read);

    private static FileStream OpenSafe(string path, FileShare share)
    {
        RequireLocal(path);
        using var parents = PinDirectory(Path.GetDirectoryName(path) ?? throw Protected(), false);
        var handle = OpenChecked(path, false, share);
        try { return new FileStream(handle, FileAccess.Read, 1, false); }
        catch { handle.Dispose(); throw; }
    }

    // 从盘根开始逐级持有目录句柄，不共享写和删除。由调用者保持到输出及回读结束。
    internal static IDisposable PinDirectory(string path, bool create)
    {
        path = Path.TrimEndingDirectorySeparator(path);
        RequireLocal(path);
        if (create && !IsArchiveFolder(path) && !IsLogFolder(path))
            throw Protected();

        var pins = new DirectoryPins();
        try
        {
            string current = path[..3];
            pins.Items.Add(OpenChecked(current, true, FileShare.Read));
            if (path.Length == 3) return pins;
            var parts = path[3..].Split('\\');
            for (int i = 0; i < parts.Length; i++)
            {
                current = Path.Combine(current, parts[i]);
                try { pins.Items.Add(OpenChecked(current, true, FileShare.Read)); }
                catch (FileNotFoundException) when (create && i >= parts.Length - (IsLogFolder(path) ? 1 : 2))
                {
                    // 只建直接子目录。若恰好被别人建好，也须按同样的规则重新打开并核对。
                    if (!CreateDirectoryW(Prefix + current, IntPtr.Zero))
                    {
                        int error = Marshal.GetLastPInvokeError();
                        if (error != 183) throw Failure(error);
                    }
                    pins.Items.Add(OpenChecked(current, true, FileShare.Read));
                }
            }
            return pins;
        }
        catch { pins.Dispose(); throw; }
    }

    private sealed class DirectoryPins : IDisposable
    {
        internal readonly List<SafeFileHandle> Items = [];
        public void Dispose()
        {
            for (int i = Items.Count - 1; i >= 0; i--) Items[i].Dispose();
            Items.Clear();
        }
    }

    private static void RequireLocal(string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(2).Contains(':') || path.Contains('\0') || path.Contains('/') ||
            GetDriveTypeW(path[..3]) is not (2 or 3))
            throw Protected();
        if (path.Length == 3) return;
        foreach (string part in path[3..].Split('\\'))
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')) throw Protected();
    }

    private const string Prefix = @"\\?\";
    private const uint GenericRead = 0x80000000, ListAndReadAttributes = 0x81;
    private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;

    private static SafeFileHandle OpenChecked(string path, bool directory, FileShare share)
    {
        var handle = CreateFileW(Prefix + path, directory ? ListAndReadAttributes : GenericRead,
            share, IntPtr.Zero, FileMode.Open, OpenReparsePoint | (directory ? BackupSemantics : 0u),
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw Failure(error);
        }
        try { CheckHandle(handle, path, directory); return handle; }
        catch { handle.Dispose(); throw; }
    }

    // 全部判断均针对接下来使用的同一句柄，不按路径二次打开。
    private static void CheckHandle(SafeFileHandle handle, string path, bool directory)
    {
        if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0 ||
            ((info.Attributes & FileAttributes.Directory) != 0) != directory ||
            (!directory && info.Links != 1))
            throw Protected();
        string expected = Prefix + path;
        var actual = new StringBuilder(expected.Length + 2);
        uint length = GetFinalPathNameByHandleW(handle, actual, (uint)actual.Capacity, 0);
        if (length != expected.Length ||
            !string.Equals(actual.ToString(), expected, StringComparison.OrdinalIgnoreCase))
            throw Protected();
    }

    private static bool IsArchiveFolder(string? folder) =>
        folder != null && (folder.EndsWith(@"\服务端\日志\BUG反馈", StringComparison.Ordinal) ||
                           folder.EndsWith(@"\01-单机运行\日志\BUG反馈", StringComparison.Ordinal));

    private static void RequireArchivePath(string path)
    {
        RequireLocal(path);
        if (!IsArchiveFolder(Path.GetDirectoryName(path)) ||
            !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path),
                @"\A100CN-BUG-[0-9]{8}-[0-9]{6}-[0-9a-f]{10}\.zip\z"))
            throw Protected();
    }

    // 仅这种流可请求丢弃。写入失败时直接取原创建句柄，避免取 SafeFileHandle 触发再次刷写。
    private sealed class ArchiveStream(SafeFileHandle handle) : FileStream(handle, FileAccess.ReadWrite, 1, false)
    {
        internal SafeFileHandle CreatedHandle { get; } = handle;
    }

    // 调用方持有 PinDirectory，直到同一独占流写入、回读、校验与释放全部结束。
    internal static FileStream CreateArchive(string path)
    {
        RequireArchivePath(path);
        const uint genericWrite = 0x40000000, delete = 0x00010000;
        var handle = CreateFileW(Prefix + path, GenericRead | genericWrite | delete,
            FileShare.None, IntPtr.Zero, FileMode.CreateNew, OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw Failure(error);
        }
        try
        {
            CheckHandle(handle, path, false);
            return new ArchiveStream(handle);
        }
        catch
        {
            try { MarkForDeletion(handle); }
            finally { handle.Dispose(); }
            throw;
        }
    }

    internal static void CheckArchive(FileStream file, string path)
    {
        RequireArchivePath(path);
        CheckHandle(file.SafeFileHandle, path, false);
    }

    internal static void DiscardArchive(FileStream file)
    {
        if (file is ArchiveStream own) MarkForDeletion(own.CreatedHandle);
    }

    // FILE_DISPOSITION_INFO 只含一个单字节 BOOLEAN。系统拒绝时保留文件，绝不按路径补删。
    private static void MarkForDeletion(SafeFileHandle handle)
    {
        if (handle.IsInvalid || handle.IsClosed) return;
        const int fileDispositionInfo = 4;
        byte deleteFile = 1;
        try { _ = SetFileInformationByHandle(handle, fileDispositionInfo, ref deleteFile, 1); }
        catch (ObjectDisposedException) { }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass,
        ref byte deleteFile, uint size);

    private static UnauthorizedAccessException Protected() => new("该位置受保护。");
    private static Exception Failure(int error) => error switch
    {
        2 or 3 => new FileNotFoundException("文件或目录缺少。"),
        5 or 32 or 33 => Protected(),
        _ => new IOException("无法安全打开文件或目录。")
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string root);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(SafeFileHandle file);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out HandleInfo info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder name,
        uint count, uint flags);
}
