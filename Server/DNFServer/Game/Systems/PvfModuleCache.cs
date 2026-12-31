using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace FreshRoot;

// PVF 模块缓存：进程内按模块名 + schema 版本缓存 PVF 解析结果，指纹仅用于日志。
// 2026-12-31 移除 PostgreSQL 持久化缓存（pvf_cache_meta / pvf_module_cache）后，重启不再命中旧库缓存。
public static class PvfModuleCache
{
    private static readonly object InitGate = new();
    private static readonly object FingerprintGate = new();
    private static readonly ConcurrentDictionary<string, object> ModuleGates = new();
    private static readonly ConcurrentDictionary<string, object> Memory = new();
    private static FileLog? _log;
    private static string? _fingerprint;
    private static bool _fingerprintChecked;

    public static bool Enabled => true;

    public static string? Fingerprint
    {
        get
        {
            EnsureFingerprint();
            return _fingerprint;
        }
    }

    public static void Initialize(AppConfig cfg, FileLog? log)
    {
        lock (InitGate)
        {
            _log = log;
        }
    }

    // 测试用：清空进程内状态。
    public static void ResetMemory()
    {
        Memory.Clear();
        ModuleGates.Clear();
        lock (FingerprintGate)
        {
            _fingerprint = null;
            _fingerprintChecked = false;
        }
    }

    // 测试用：完全复位。
    public static void Reset()
    {
        ResetMemory();
        lock (InitGate)
        {
            _log = null;
        }
    }

    public static T? LoadOrBuild<T>(string module, int schemaVersion, Func<T?> build, JsonSerializerOptions? json = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(build);
        string key = module + "#" + schemaVersion;
        if (Memory.TryGetValue(key, out object? cached)) return (T)cached;
        object gate = ModuleGates.GetOrAdd(key, _ => new object());
        lock (gate)
        {
            if (Memory.TryGetValue(key, out cached)) return (T)cached;
            Stopwatch sw = Stopwatch.StartNew();
            T? value = build();
            if (value != null)
            {
                Memory[key] = value;
                _log?.Write($"DIAG pvf-cache module={module} schema={schemaVersion} hit=false fingerprint={ShortFp(Fingerprint)} ms={sw.ElapsedMilliseconds}");
            }
            return value;
        }
    }

    private static void EnsureFingerprint()
    {
        if (Volatile.Read(ref _fingerprintChecked)) return;
        lock (FingerprintGate)
        {
            if (_fingerprintChecked) return;
            try
            {
                string? path = PvfResources.SourcePath;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    _log?.Write("DIAG pvf-cache fingerprint unavailable reason=pvf-missing");
                }
                else
                {
                    FileInfo fi = new FileInfo(path);
                    long size = fi.Length;
                    long mtime = fi.LastWriteTimeUtc.Ticks;
                    string sha = ComputeFileSha256(path);
                    string sidecar = ComputeSidecarSha256(path);
                    _fingerprint = sidecar.Length == 0 ? sha : sha + ":aux=" + sidecar;
                    _log?.Write($"DIAG pvf-cache fingerprint sha256={sha} aux={(sidecar.Length == 0 ? "none" : sidecar)} source=hash size={size} mtime={mtime}");
                }
            }
            catch (Exception ex)
            {
                _log?.Write($"DIAG pvf-cache fingerprint-failed reason=\"{ex.Message}\"");
            }
            finally
            {
                _fingerprintChecked = true;
            }
        }
    }

    private static string ComputeFileSha256(string path)
    {
        using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static string ComputeSidecarSha256(string pvfPath)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(pvfPath));
        if (string.IsNullOrEmpty(dir)) return "";
        foreach (string name in new[] { "sk.dat", "ResourceProfile.json" })
        {
            string p = Path.Combine(dir, name);
            if (File.Exists(p)) return ComputeFileSha256(p);
        }
        return "";
    }

    private static string ShortFp(string? fp)
    {
        if (string.IsNullOrEmpty(fp)) return "none";
        int idx = fp.IndexOf(':');
        string head = idx > 0 ? fp.Substring(0, idx) : fp;
        return head.Length > 16 ? head.Substring(0, 16) : head;
    }
}
