using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using MySqlConnector;

// Owns one local mysqld process, never a Windows service or an already-listening instance.
// Only FreshRoot runs schema migrations and touches game tables.
internal sealed class LocalDatabase : IAsyncDisposable
{
    private sealed class Settings
    {
        public required string Mode { get; init; }
        public string Host { get; init; } = "127.0.0.1";
        public int Port { get; init; } = 33306;
        public string? Database { get; init; }
        public string? Username { get; init; }
        public string? MigrationUsername { get; init; }
        public Guid ServerUuid { get; init; }
    }

    private sealed class Credentials
    {
        public required Guid ServerUuid { get; init; }
        public required string Runtime { get; init; }
        public required string Migration { get; init; }
        public required string Shutdown { get; init; }
    }

    private static string? externalPassword, externalMigrationPassword;
    internal static void CaptureEnvironment()
    {
        static string? Take(string key)
        {
            var value = Environment.GetEnvironmentVariable(key);
            Environment.SetEnvironmentVariable(key, null);
            return value;
        }
        externalPassword = Take("DNF100CN_EXTERNAL_PASSWORD");
        externalMigrationPassword = Take("DNF100CN_EXTERNAL_MIGRATION_PASSWORD");
    }

    private readonly string root, data, executable, credentialsFile, pidFile;
    private readonly SemaphoreSlim stopGate = new(1, 1);
    private FileStream? ownership;
    private Process? process;
    private SafeFileHandle? job;
    private Guid uuid;
    private string shutdownPassword = "";
    private bool disposed;
    internal string Host { get; }
    internal int Port { get; }
    internal string Database { get; } = "dnf100cn";
    internal string Username { get; } = "dnf_runtime";
    internal string MigrationUsername { get; } = "dnf_migrate";
    internal string Password { get; private set; } = "";
    internal string MigrationPassword { get; private set; } = "";
    internal bool IsExternal { get; }
    internal bool IsRunning => !disposed && (IsExternal || process is { HasExited: false });

    private LocalDatabase(string serverRoot, Settings settings)
    {
        root = Path.GetFullPath(serverRoot);
        data = Path.Combine(root, "Data", "MySQL");
        credentialsFile = Path.Combine(root, "Data", "mysql.dpapi");
        executable = Path.Combine(root, "MySQL", "bin", "mysqld.exe");
        pidFile = Path.Combine(data, "mysqld.pid");
        Host = settings.Host;
        Port = settings.Port;
        if (Port is < 1 or > 65535 || settings.Mode is not ("bundled" or "external"))
            throw new InvalidDataException("Server/database.json 中的 Mode 或 Port 无效。");
        IsExternal = settings.Mode == "external";
        if (!IsExternal)
        {
            if (Host != "127.0.0.1" || settings.Database != null || settings.Username != null ||
                settings.MigrationUsername != null || settings.ServerUuid != Guid.Empty)
                throw new InvalidDataException("随包 MySQL 仅允许设置 Mode 和 Port，不接受外部实例参数。");
            return;
        }
        if (Uri.CheckHostName(Host) == UriHostNameType.Unknown || settings.ServerUuid == Guid.Empty ||
            string.IsNullOrWhiteSpace(settings.Database) || string.IsNullOrWhiteSpace(settings.Username) ||
            string.IsNullOrEmpty(externalPassword))
            throw new InvalidDataException("外部 MySQL 需指定主机、数据库、用户、ServerUuid 和 DNF100CN_EXTERNAL_PASSWORD。");
        uuid = settings.ServerUuid;
        Database = settings.Database.Trim();
        Username = settings.Username.Trim();
        Password = externalPassword;
        MigrationUsername = settings.MigrationUsername?.Trim() ?? Username;
        MigrationPassword = MigrationUsername == Username ? Password : externalMigrationPassword ?? "";
        if (MigrationUsername.Length == 0 || MigrationPassword.Length == 0)
            throw new InvalidDataException("请检查外部迁移账号和 DNF100CN_EXTERNAL_MIGRATION_PASSWORD。");
    }

    internal static async Task<LocalDatabase> StartAsync(string serverRoot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var path = Path.Combine(serverRoot, "database.json");
        var settings = File.Exists(path) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
            : new Settings { Mode = "bundled" };
        var db = new LocalDatabase(serverRoot, settings ?? throw new InvalidDataException("Server/database.json 内容为空。"));
        try
        {
            if (!db.IsExternal) await db.StartOwnedAsync(ct).ConfigureAwait(false);
            await using var runtime = await db.ConnectAsync(db.Username, db.Password, ct).ConfigureAwait(false);
            if (db.MigrationUsername != db.Username)
            {
                await using var migration = await db.ConnectAsync(db.MigrationUsername, db.MigrationPassword, ct).ConfigureAwait(false);
            }
            return db;
        }
        catch (Exception ex)
        {
            await db.DisposeAsync().ConfigureAwait(false);
            if (ex is MySqlException sql) throw new IOException($"MySQL 连接失败（{sql.Number}），请检查实例、端口和授权。");
            if (ex is CryptographicException) throw new IOException("无法解密本机 MySQL 凭据，请使用首次初始化的 Windows 账号及配套数据。");
            throw;
        }
    }

    private async Task StartOwnedAsync(CancellationToken ct)
    {
        if (!File.Exists(executable)) throw new FileNotFoundException("缺少 Server/MySQL/bin/mysqld.exe，请安装 MySQL 8.4 或显式配置外部实例。");
        var version = FileVersionInfo.GetVersionInfo(executable);
        if (version.FileMajorPart != 8 || version.FileMinorPart != 4) throw new IOException("随包数据库必须是 MySQL 8.4。");
        var parent = Path.GetDirectoryName(data)!;
        Directory.CreateDirectory(parent);
        Directory.CreateDirectory(Path.Combine(root, "Logs"));
        foreach (var path in new[] { parent, data, credentialsFile, Path.Combine(root, "Logs") })
            if (new FileInfo(path).LinkTarget != null) throw new IOException("MySQL 数据与日志不能指向其他目录。");
        ownership = File.Open(Path.Combine(parent, "mysql.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        job = DatabaseJob.Create();
        using (var port = new TcpListener(IPAddress.Loopback, Port))
        {
            port.ExclusiveAddressUse = true;
            try { port.Start(); }
            catch (SocketException) { throw new IOException($"随包 MySQL 端口 {Port} 不可用，不会接管已有服务。"); }
        }
        if (!File.Exists(credentialsFile))
        {
            if (Directory.Exists(data) && Directory.EnumerateFileSystemEntries(data).Any())
                throw new IOException("已有 MySQL 数据但缺少配套凭据，拒绝重新初始化。");
            await InitializeAsync(ct).ConfigureAwait(false);
        }
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(credentialsFile), null, DataProtectionScope.CurrentUser);
        Credentials secrets;
        try { secrets = JsonSerializer.Deserialize<Credentials>(bytes) ?? throw new IOException("本机数据库凭据无效。"); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        uuid = ReadUuid();
        if (uuid != secrets.ServerUuid) throw new IOException("本机数据库与凭据不匹配，拒绝启动。");
        Password = secrets.Runtime;
        MigrationPassword = secrets.Migration;
        shutdownPassword = secrets.Shutdown;
        ct.ThrowIfCancellationRequested();
        var start = Options();
        start.ArgumentList.Add("--bind-address=127.0.0.1");
        start.ArgumentList.Add("--skip-name-resolve");
        start.ArgumentList.Add($"--port={Port}");
        start.ArgumentList.Add("--pid-file=" + pidFile);
        start.ArgumentList.Add("--log-error=" + Path.Combine(root, "Logs", "mysql.log"));
        process = DatabaseJob.Start(job, start);
        var deadline = Environment.TickCount64 + 60_000;
        while (!process.HasExited && Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (OwnsPid())
            {
                try
                {
                    await using var connection = await ConnectAsync("dnf_shutdown", shutdownPassword, ct).ConfigureAwait(false);
                    return;
                }
                catch (MySqlException ex) when (ex.Number == 1042) { }
            }
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
        throw new IOException("随包 MySQL 启动失败或超时，请查看 Server/Logs/mysql.log。");
    }

    private ProcessStartInfo Options() => new(executable)
    {
        WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
        // --no-monitor keeps the launched PID authoritative and avoids Windows re-parsing paths with spaces.
        ArgumentList = { "--no-defaults", "--no-monitor", "--persisted-globals-load=OFF", "--mysqlx=OFF",
            "--secure-file-priv=NULL", "--local-infile=OFF", "--skip-log-bin",
            "--basedir=" + Path.Combine(root, "MySQL"), "--datadir=" + data }
    };

    private Guid ReadUuid()
    {
        var line = File.ReadLines(Path.Combine(data, "auto.cnf")).SingleOrDefault(s => s.StartsWith("server-uuid=", StringComparison.Ordinal));
        if (line == null || !Guid.TryParseExact(line[12..], "D", out var value) || value == Guid.Empty)
            throw new IOException("无法核对 MySQL 实例标识。");
        return value;
    }

    private async Task InitializeAsync(CancellationToken ct)
    {
        // Offline only. The init file contains generated hex strings, no config or user input.
        // Never put secrets in argv, the launcher environment, or a persistent plaintext config.
        static string Key() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var runtime = Key(); var migration = Key(); var shutdown = Key();
        var script = Path.Combine(root, "Data", $"bootstrap-{Guid.NewGuid():N}.sql");
        var acl = new FileSecurity();
        acl.SetAccessRuleProtection(true, false);
        using var identity = WindowsIdentity.GetCurrent();
        acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        try
        {
            using (var file = new FileInfo(script).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, acl))
            using (var output = new StreamWriter(file, Encoding.ASCII))
            {
                output.WriteLine($"ALTER USER 'root'@'localhost' IDENTIFIED BY '{Key()}' ACCOUNT LOCK;");
                output.WriteLine("CREATE DATABASE dnf100cn CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;");
                output.WriteLine($"CREATE USER 'dnf_runtime'@'127.0.0.1' IDENTIFIED BY '{runtime}';");
                output.WriteLine("GRANT SELECT, INSERT, UPDATE, DELETE ON dnf100cn.* TO 'dnf_runtime'@'127.0.0.1';");
                output.WriteLine($"CREATE USER 'dnf_migrate'@'127.0.0.1' IDENTIFIED BY '{migration}';");
                output.WriteLine("GRANT SELECT, INSERT, CREATE, ALTER, INDEX, REFERENCES ON dnf100cn.* TO 'dnf_migrate'@'127.0.0.1';");
                output.WriteLine($"CREATE USER 'dnf_shutdown'@'127.0.0.1' IDENTIFIED BY '{shutdown}';");
                output.WriteLine("GRANT SHUTDOWN ON *.* TO 'dnf_shutdown'@'127.0.0.1';");
            }
            var start = Options();
            start.ArgumentList.Add("--initialize");
            start.ArgumentList.Add("--console");
            start.ArgumentList.Add("--init-file=" + script);
            // --initialize prints a temporary root password. Drain, never forward or persist it.
            start.RedirectStandardError = true;
            using var init = DatabaseJob.Start(job!, start);
            var drain = init.StandardError.BaseStream.CopyToAsync(Stream.Null);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            try { await init.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            finally
            {
                if (!init.HasExited) init.Kill();
                await init.WaitForExitAsync().ConfigureAwait(false);
                await drain.ConfigureAwait(false);
            }
            if (init.ExitCode != 0 || !Directory.Exists(Path.Combine(data, Database)))
                throw new IOException($"MySQL 首次初始化失败（{init.ExitCode}）。请检查目录、权限和分发包，不会自动清空数据。");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Credentials
                { ServerUuid = ReadUuid(), Runtime = runtime, Migration = migration, Shutdown = shutdown });
            try
            {
                using var file = File.Open(credentialsFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                file.Write(ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
                file.Flush(true);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        finally { File.Delete(script); }
    }

    private bool OwnsPid()
    {
        if (process is not { HasExited: false }) return false;
        try { return int.TryParse(File.ReadAllText(pidFile), out var pid) && pid == process.Id; }
        catch (IOException) { return false; }
    }

    private async Task<MySqlConnection> ConnectAsync(string user, string password, CancellationToken ct)
    {
        var settings = new MySqlConnectionStringBuilder
        {
            Server = Host, Port = (uint)Port, UserID = user, Password = password,
            Database = !IsExternal && user == "dnf_shutdown" ? "" : Database,
            ConnectionTimeout = 3, DefaultCommandTimeout = 5, Pooling = false
        };
        var connection = new MySqlConnection(settings.ConnectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var query = new MySqlCommand("SELECT @@server_uuid, VERSION(), DATABASE(), @@port", connection);
            await using var row = await query.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await row.ReadAsync(ct).ConfigureAwait(false) || row.GetGuid(0) != uuid ||
                !row.GetString(1).StartsWith("8.4.", StringComparison.Ordinal) ||
                (settings.Database.Length != 0 && row.GetString(2) != Database) ||
                (!IsExternal && (!OwnsPid() || row.GetInt32(3) != Port)))
                throw new IOException("MySQL 8.4 版本、实例标识、数据库或进程不匹配。");
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stopGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            if (process is { HasExited: false } owned)
            {
                if (OwnsPid())
                {
                    try
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                        await using var connection = await ConnectAsync("dnf_shutdown", shutdownPassword, timeout.Token).ConfigureAwait(false);
                        await using var command = new MySqlCommand("SHUTDOWN", connection);
                        await command.ExecuteNonQueryAsync(timeout.Token).ConfigureAwait(false);
                        await owned.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is MySqlException or IOException or OperationCanceledException) { }
                }
                // Never look up a process by name, port or stale PID. Only the handle we started is stoppable.
                if (!owned.HasExited)
                {
                    owned.Kill();
                    await owned.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
            }
            job?.Dispose();
            ownership?.Dispose();
            disposed = true;
            process?.Dispose();
        }
        finally { stopGate.Release(); }
    }

    // If the UI is terminated instead of closed, Windows closes its last job handle.
    // A normal close always uses SQL SHUTDOWN first. External instances never enter this job.
    private static class DatabaseJob
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            public long ProcessTime, JobTime;
            public uint Flags;
            public nuint MinWorkingSet, MaxWorkingSet;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass, SchedulingClass;
            public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
            public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeFileHandle CreateJobObjectW(nint attributes, nint name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, in ExtendedLimits info, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

        internal static SafeFileHandle Create()
        {
            var job = CreateJobObjectW(0, 0);
            var config = new ExtendedLimits { Flags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (!job.IsInvalid && SetInformationJobObject(job, 9, in config, Marshal.SizeOf<ExtendedLimits>())) return job;
            job.Dispose();
            throw new IOException("无法创建本机 MySQL 进程监管任务。");
        }

        internal static Process Start(SafeFileHandle job, ProcessStartInfo start)
        {
            var child = Process.Start(start) ?? throw new IOException("未能启动随包 MySQL。");
            if (AssignProcessToJobObject(job, child.SafeHandle)) return child;
            using (child)
            {
                if (!child.HasExited) child.Kill();
                child.WaitForExit();
                throw new IOException("无法监管本机 MySQL 进程，已取消启动。");
            }
        }
    }
}
