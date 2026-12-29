#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FreshRoot;

// GM 热更新通道（Linux/云端）：Windows 版 GM 走命名管道（GmPipeHost，
// Linux 被跳过），云端工作台是独立进程，过去只能停服改存档文件。
// 这里在游戏服进程内开一个只绑 loopback 的 HTTP 通道，复用同一套
// GmApplication.Dispatch：写入在内存中应用、走正常持久化路径，
// 在线城镇角色即时下发刷新，离线角色改存档数据，玩家不断线。
// 鉴权：state/gm-token 本机 token 文件（0600，不入库），工作台从同一
// 文件读取并以 Authorization: Bearer 带上；无 token 一律拒绝。
// 端口 DNF_GM_HTTP_PORT 覆写，预设 18082（工作台 18081 的隔壁）。
// Windows 单机版已有命名管道，预设不开此通道（DNF_GM_HTTP=1 可强制开）。
public sealed class GmHttpHost
{
    public static readonly int Port =
        int.TryParse(Environment.GetEnvironmentVariable("DNF_GM_HTTP_PORT"), out var p)
        && p is > 0 and < 65536 ? p : 18082;

    public static bool Enabled =>
        Environment.GetEnvironmentVariable("DNF_GM_HTTP") is { } v
            ? v == "1"
            : !OperatingSystem.IsWindows();

    private const int MaxHeaderBytes = 16384;
    private const int MaxBodyBytes = 1048576;
    private static readonly JsonSerializerOptions Json =
        new JsonSerializerOptions(JsonSerializerDefaults.Web);

    private readonly string _root;
    private readonly GmApplication _app;
    private readonly FileLog _log;
    private TcpListener? _listener;
    private string _token = "";

    public GmHttpHost(string root, GmApplication app, FileLog log)
    {
        _root = root;
        _app = app;
        _log = log;
    }

    public string TokenPath => Path.Combine(_root, "state", "gm-token");

    // 读或生成 token。生成时写入 0600 文件；已存在则收紧权限。
    // token 本身永不写进日志。
    private string LoadOrCreateToken()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(TokenPath)!);
        if (File.Exists(TokenPath))
        {
            string existing = File.ReadAllText(TokenPath).Trim();
            if (existing.Length >= 32)
            {
                Tighten(TokenPath);
                return existing;
            }
        }
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
            .ToLowerInvariant();
        string tmp = TokenPath + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(tmp, token + "\n");
        Tighten(tmp);
        File.Move(tmp, TokenPath, true);
        Tighten(TokenPath);
        return token;
    }

    private static void Tighten(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch { /* 权限收紧失败不挡启动，loopback+token 仍是主防线 */ }
    }

    // 同步绑定：绑不上就让启动流程知道（工作台会回退停服写入并提示）。
    public Task RunAsync(CancellationToken ct)
    {
        _token = LoadOrCreateToken();
        // 注意：云端补丁会把 Program.cs 的 loopback TcpListener 改成 Any，
        // 本文件不在补丁范围，且这里明确只绑 IPAddress.Loopback。
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Start();
        _log.Write($"gm-http listening 127.0.0.1:{Port} (loopback, token auth)");
        return AcceptAsync(ct);
    }

    private async Task AcceptAsync(CancellationToken ct)
    {
        var connections = new ConnectionTasks(_log, "gm-http", ct);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener!.AcceptTcpClientAsync(ct); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                connections.Track(HandleAsync(client, ct));
            }
            await connections.DrainAsync();
        }
        catch (Exception ex)
        {
            _log.Write("DIAG gm-http loop error: " + ex.Message);
        }
        finally
        {
            try { _listener?.Stop(); } catch { }
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        using (NetworkStream stream = client.GetStream())
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var req = await ReadHttpRequestAsync(stream, deadline.Token);
                if (req == null) return;
                var (method, path, headers, body) = req.Value;
                if (method == "GET" && path == "/healthz")
                {
                    await WriteJsonAsync(stream, 200,
                        new { ok = true, service = "gm-http" }, deadline.Token);
                    return;
                }
                if (method != "POST" || path != "/gm")
                {
                    await WriteJsonAsync(stream, 404,
                        new { success = false, data = (object?)null, error = "not found" },
                        deadline.Token);
                    return;
                }
                if (!Authorized(headers))
                {
                    _log.Write("gm-http unauthorized request rejected");
                    await WriteJsonAsync(stream, 401,
                        new { success = false, data = (object?)null, error = "unauthorized" },
                        deadline.Token);
                    return;
                }
                string operation;
                JsonElement payload;
                using (JsonDocument doc = JsonDocument.Parse(body))
                {
                    JsonElement root = doc.RootElement;
                    operation = root.TryGetProperty("operation", out var opEl)
                        && opEl.ValueKind == JsonValueKind.String
                        ? opEl.GetString() ?? "" : "";
                    payload = root.TryGetProperty("payload", out var pEl)
                        ? pEl.Clone() : default;
                }
                if (string.IsNullOrWhiteSpace(operation))
                {
                    await WriteJsonAsync(stream, 400,
                        new { success = false, data = (object?)null, error = "GM request needs an operation." },
                        deadline.Token);
                    return;
                }
                // 与命名管道同一条派发路径；solo-profile-login 是本机
                // 存档验证专用，永不经 HTTP 通道派发。
                if (operation == "solo-profile-login")
                {
                    await WriteJsonAsync(stream, 403,
                        new { success = false, data = (object?)null, error = "not available on gm-http" },
                        deadline.Token);
                    return;
                }
                object? data;
                try
                {
                    data = await _app.Dispatch(operation, payload);
                    _log.Write("gm " + operation + " ok (gm-http)");
                }
                catch (Exception ex)
                {
                    _log.Write("gm " + operation + " error=" + ex.Message + " (gm-http)");
                    await WriteJsonAsync(stream, 200,
                        new { success = false, data = (object?)null, error = ex.Message },
                        deadline.Token);
                    return;
                }
                await WriteJsonAsync(stream, 200,
                    new { success = true, data, error = (string?)null }, deadline.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException
                                       or JsonException or InvalidDataException)
            {
                _log.Write("gm-http connection closed: " + ex.Message);
            }
        }
    }

    private bool Authorized(Dictionary<string, string> headers)
    {
        string presented = "";
        if (headers.TryGetValue("authorization", out string? auth)
            && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            presented = auth.Substring(7).Trim();
        else if (headers.TryGetValue("x-gm-token", out string? x))
            presented = x.Trim();
        if (presented.Length == 0 || _token.Length == 0) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(_token));
    }

    private static async Task<(string Method, string Path,
        Dictionary<string, string> Headers, byte[] Body)?>
        ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        List<byte> raw = new List<byte>();
        byte[] tmp = new byte[4096];
        int headerEnd;
        while ((headerEnd = FindDoubleCrlf(raw)) < 0)
        {
            if (raw.Count > MaxHeaderBytes) return null;
            int n = await stream.ReadAsync(tmp, ct);
            if (n == 0) return null;
            raw.AddRange(new ArraySegment<byte>(tmp, 0, n));
        }
        int bodyStart = headerEnd + 4;
        string head = Encoding.ASCII.GetString(raw.ToArray(), 0, headerEnd);
        string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
        string[] first = lines[0].Split(' ');
        if (first.Length < 2) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int contentLength = 0;
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string name = line.Substring(0, colon).Trim();
            string value = line.Substring(colon + 1).Trim();
            headers[name] = value;
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                int.TryParse(value, out contentLength);
        }
        if (contentLength < 0 || contentLength > MaxBodyBytes) return null;
        while (raw.Count - bodyStart < contentLength)
        {
            int n = await stream.ReadAsync(tmp, ct);
            if (n == 0) return null;
            raw.AddRange(new ArraySegment<byte>(tmp, 0, n));
        }
        byte[] body = raw.Skip(bodyStart).Take(contentLength).ToArray();
        string path = first[1].Split('?')[0];
        return (first[0], path, headers, body);
    }

    private static int FindDoubleCrlf(List<byte> buf)
    {
        for (int i = 0; i + 3 < buf.Count; i++)
            if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10)
                return i;
        return -1;
    }

    private static async Task WriteJsonAsync(NetworkStream stream, int status,
        object payload, CancellationToken ct)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        string reason = status switch
        {
            200 => "OK", 400 => "Bad Request", 401 => "Unauthorized",
            403 => "Forbidden", 404 => "Not Found", _ => "OK",
        };
        string head = $"HTTP/1.1 {status} {reason}\r\n"
            + "Content-Type: application/json; charset=utf-8\r\n"
            + $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }
}
