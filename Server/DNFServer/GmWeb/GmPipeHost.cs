using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace FreshRoot;

public sealed class GmPipeHost
{
	private sealed record GmRequest(string Operation, JsonElement Payload);

	private sealed record GmReply(bool Success, object? Data, string? Error);

	private const int MaxRequestBytes = 65536;

	private const int MaxResponseBytes = 8388608;

	private static readonly JsonSerializerOptions Json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

	private readonly string _root;

	private readonly GmApplication _app;

	private readonly FileLog _log;

	private readonly CancellationTokenSource _stopped = new CancellationTokenSource();

	private Task? _loop;

    // Dedicated local sign-in, never dispatched as a GM action.
    internal Func<SafePipeHandle, JsonElement, CancellationToken, Task<bool>>? ProfileLogin { get; init; }
    internal Func<bool>? LocalHealth { get; init; }

	public string StorePath => Path.Combine(_root, "state", "store.json");

	public GmPipeHost(string root, GmApplication app, FileLog log)
	{
		_root = root;
		_app = app;
		_log = log;
	}

	public static string PipeName(string storePath)
	{
		string s = Path.GetFullPath(storePath).ToUpperInvariant();
		return "DNF100-GM-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).Substring(0, 24);
	}

	public void Start()
	{
		if (!OperatingSystem.IsWindows())
		{
			_log.Write("gm pipe skipped: named pipes are Windows-only (this host is not Windows)");
		}
		else
		{
			_loop = LoopAsync(_stopped.Token);
		}
	}

	public async Task StopAsync()
	{
		// 取消回调即使抛错，也要等已受理的命令及回执结束后再释放宿主。
		using (_stopped)
		{
			AggregateException? cancelError = null;
			try { _stopped.Cancel(); }
			catch (AggregateException error) { cancelError = error; }
			if (_loop != null)
			{
				try { await _loop; }
				catch (OperationCanceledException) { }
				catch (Exception error) when (cancelError != null)
				{
					throw new AggregateException(cancelError, error);
				}
			}
			if (cancelError != null)
				System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(cancelError);
		}
	}

	[SupportedOSPlatform("windows")]
	private NamedPipeServerStream CreatePipe()
	{
		using WindowsIdentity current = WindowsIdentity.GetCurrent();
		SecurityIdentifier securityIdentifier = current.User ?? throw new UnauthorizedAccessException("Missing Windows user SID.");
		PipeSecurity pipeSecurity = new PipeSecurity();
		pipeSecurity.SetOwner(securityIdentifier);
		pipeSecurity.AddAccessRule(new PipeAccessRule(securityIdentifier, PipeAccessRights.FullControl, AccessControlType.Allow));
		return NamedPipeServerStreamAcl.Create(PipeName(StorePath), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, pipeSecurity);
	}

	[SupportedOSPlatform("windows")]
	private async Task LoopAsync(CancellationToken ct)
	{
		NamedPipeServerStream pipe;
		try
		{
			pipe = CreatePipe();
		}
		catch (Exception ex)
		{
			_log.Write("gm pipe unavailable: " + ex.Message);
			return;
		}
		try
		{
			while (!ct.IsCancellationRequested)
			{
				using (pipe)
				{
					_ = 1;
					try
					{
						await pipe.WaitForConnectionAsync(ct);
						await HandleOneAsync(pipe, ct);
					}
					catch (OperationCanceledException) when (ct.IsCancellationRequested)
					{
						break;
					}
					catch (Exception ex3) when ((ex3 is IOException || ex3 is OperationCanceledException || ex3 is UnauthorizedAccessException || ex3 is JsonException || ex3 is InvalidDataException) ? true : false)
					{
						_log.Write("gm connection closed: " + ex3.Message);
					}
				}
				if (!ct.IsCancellationRequested)
				{
					pipe = CreatePipe();
				}
			}
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
		}
		catch (Exception ex5)
		{
			_log.Write("gm pipe listener stopped: " + ex5.Message);
		}
		finally
		{
			pipe.Dispose();
		}
	}

	private async Task HandleOneAsync(NamedPipeServerStream pipe, CancellationToken ct)
	{
		GmRequest gmRequest;
		// 读帧期限只约束受理前的工作。执行和回执不再占用该定时器及停服注册。
		using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
		{
			deadline.CancelAfter(TimeSpan.FromSeconds(15L));
			byte[] frame = await ReadFrameAsync(pipe, MaxRequestBytes, deadline.Token);
			try { gmRequest = JsonSerializer.Deserialize<GmRequest>(frame, Json) ?? throw new InvalidDataException("Empty GM request."); }
			finally { CryptographicOperations.ZeroMemory(frame); }
			if (string.IsNullOrWhiteSpace(gmRequest.Operation))
			{
				throw new InvalidDataException("GM request needs an operation.");
			}
			// 停服或读帧超时时不再接收新操作。一旦开始执行，等其结束并单独限时回执。
			deadline.Token.ThrowIfCancellationRequested();
		}
		GmReply value;
        if (gmRequest.Operation == "solo-runtime")
        {
            bool ok = LocalHealth?.Invoke() == true;
            value = new GmReply(ok, new { pid = Environment.ProcessId, client = SoloLogin.ClientDirectory },
                ok ? null : "本机 MySQL 服务尚未就绪。");
            using var healthReply = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await WriteFrameAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(value, Json), MaxResponseBytes, healthReply.Token);
            return;
        }
        if (gmRequest.Operation == "solo-profile-login")
        {
            bool ok = false;
            try { ok = ProfileLogin != null && await ProfileLogin(pipe.SafePipeHandle, gmRequest.Payload, ct).ConfigureAwait(false); }
            catch (Exception ex) { _log.Write("solo-profile verification failed: " + ex.GetType().Name); }
            _log.Write(ok ? "solo-profile verified" : "solo-profile rejected");
            value = new GmReply(ok, new { verified = ok }, ok ? null : "本机存档或启动来源未通过验证。");
            using var profileReply = new CancellationTokenSource(TimeSpan.FromSeconds(5));
			await WriteFrameAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(value, Json), MaxResponseBytes, profileReply.Token);
            return;
        }
		try
		{
			object? data = await _app.Dispatch(gmRequest.Operation, gmRequest.Payload.Clone());
			// Keep polling quiet without suppressing errors or successful changes.
			if (gmRequest.Operation is not ("status" or "characters" or "events-status"))
				_log.Write("gm " + gmRequest.Operation + " ok");
			value = new GmReply(Success: true, data, null);
		}
		catch (Exception ex)
		{
			_log.Write("gm " + gmRequest.Operation + " error=" + ex.Message);
			value = new GmReply(Success: false, null, ex.Message);
		}
		using var replyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		await WriteFrameAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(value, Json), MaxResponseBytes, replyTimeout.Token);
	}

	private static async Task<byte[]> ReadFrameAsync(Stream stream, int maxBytes, CancellationToken ct)
	{
		byte[] lenBuf = new byte[4];
		await ReadExactAsync(stream, lenBuf, ct);
		int num = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
		if (num <= 0 || num > maxBytes)
		{
			throw new InvalidDataException($"GM frame length {num} out of range (max {maxBytes}).");
		}
		byte[] body = new byte[num];
		await ReadExactAsync(stream, body, ct);
		return body;
	}

	private static async Task WriteFrameAsync(Stream stream, byte[] body, int maxBytes, CancellationToken ct)
	{
		if (body.Length > maxBytes)
		{
			throw new InvalidDataException($"GM reply too large: {body.Length} bytes (max {maxBytes}).");
		}
		byte[] array = new byte[4];
		BinaryPrimitives.WriteInt32LittleEndian(array, body.Length);
		await stream.WriteAsync(array, ct);
		await stream.WriteAsync(body, ct);
		await stream.FlushAsync(ct);
	}

	private static async Task ReadExactAsync(Stream stream, byte[] buf, CancellationToken ct)
	{
		int num;
		for (int read = 0; read < buf.Length; read += num)
		{
			num = await stream.ReadAsync(buf.AsMemory(read), ct);
			if (num == 0)
			{
				throw new IOException("GM connection closed mid-frame.");
			}
		}
	}
}
