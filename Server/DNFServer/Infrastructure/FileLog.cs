using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace FreshRoot;

// 非同步缓冲日志：逐包 op 日志原本在数据包路径上同步 AppendAllText
// （开档/写/关）再 Console.WriteLine 进 journal，journal 或磁碟偶尔
// 卡顿就直接拖住接任/完成回包。现在 Write 只入列，背景执行绪批次
// 落档；op 行不再重复进 journal（文件保留完整记录），其余行照旧
// 同步到主控台。队列满时丢 op 行保重要行，绝不反压数据包路径。
public sealed class FileLog
{
	// 副本日志缓冲：逐数据包 op 与一般 DIAG 先留在内存，
	// Boss 结算/回城/断线/容量上限才整批入列落档；错误行即时写。
	// 环形上限以行数+字元数双限，达上限 flush 后继续缓冲，
	// 不丢行也不让单场副本无上限吃内存。
	internal sealed class DungeonLogBuffer
	{
		internal readonly object Gate = new();
		internal readonly System.Collections.Generic.Queue<string> Lines = new();
		internal long Chars;
		internal bool Active = true;
		internal readonly int MaxLines;
		internal readonly long MaxChars;
		internal DungeonLogBuffer(int maxLines = 20000, long maxChars = 4 * 1024 * 1024)
		{ MaxLines = maxLines; MaxChars = maxChars; }
	}

	private readonly string _path;
	private readonly AsyncLocal<DungeonLogBuffer?> _dungeon = new();

	private readonly BlockingCollection<(string? Text, bool Console, ManualResetEventSlim? Done)> _queue =
		new BlockingCollection<(string?, bool, ManualResetEventSlim?)>(50000);

	public string Path => _path;

	public FileLog(string root)
	{
		string text = System.IO.Path.Combine(root, SoloLogin.LocalLayout ? "Logs" : "log");
		Directory.CreateDirectory(text);
		_path = System.IO.Path.Combine(text, "server.log");
		// 启动时轮替过大日志，避免无上限增长拖慢 append 与磁碟。
		try
		{
			if (File.Exists(_path) && new FileInfo(_path).Length > 32 * 1024 * 1024)
				File.Move(_path, _path + ".1", overwrite: true);
		}
		catch
		{
		}
		var writer = new Thread(WriteLoop) { IsBackground = true, Name = "file-log" };
		writer.Start();
		AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
	}

	public void Write(string message)
	{
		string text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
		if (!IsImmediate(message) && TryBuffer(text)) return;
		EnqueueRaw(text, console: true);
	}

	private static bool IsImmediate(string message) =>
		message.Contains("error", StringComparison.OrdinalIgnoreCase) ||
		message.Contains("exception", StringComparison.OrdinalIgnoreCase) ||
		message.Contains(" FAIL", StringComparison.Ordinal) ||
		message.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
		message.Contains("session closed", StringComparison.OrdinalIgnoreCase) ||
		message.Contains("freshroot ready", StringComparison.Ordinal);

	private bool TryBuffer(string text)
	{
		var buffer = _dungeon.Value;
		if (buffer == null) return false;
		bool flush;
		lock (buffer.Gate)
		{
			if (!buffer.Active) return false;
			buffer.Lines.Enqueue(text);
			buffer.Chars += text.Length + 1;
			flush = buffer.Lines.Count >= buffer.MaxLines || buffer.Chars >= buffer.MaxChars;
		}
		if (flush) FlushDungeon(buffer, "cap");
		return true;
	}

	// 进入副本：建立/启用该 session 的缓冲并绑到目前 async context。
	internal DungeonLogBuffer BeginDungeon(DungeonLogBuffer? existing)
	{
		var buffer = existing is { Active: true } ? existing : new DungeonLogBuffer();
		_dungeon.Value = buffer;
		return buffer;
	}

	internal void UseDungeon(DungeonLogBuffer? buffer) => _dungeon.Value = buffer;
	// 切房加载期 Phase=DungeonSelect 仍在副本内，缓冲不可 flush。
	internal static bool IsDungeonLogPhase(string phase) =>
		phase is "Dungeon" or "DungeonSelect";

	// 整批入列落档；keep=true 时缓冲继续（Boss 结算后仍在副本）。
	internal void FlushDungeon(DungeonLogBuffer? buffer, string reason, bool keep = true)
	{
		if (buffer == null) return;
		string[] lines;
		lock (buffer.Gate)
		{
			lines = buffer.Lines.ToArray();
			buffer.Lines.Clear();
			buffer.Chars = 0;
			if (!keep) buffer.Active = false;
		}
		if (lines.Length == 0) return;
		string marker = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} DIAG dungeon-log-flush reason={reason} lines={lines.Length}";
		EnqueueRaw(marker + "\n" + string.Join("\n", lines), console: false);
	}

	internal void EndDungeon(DungeonLogBuffer? buffer, string reason)
	{
		FlushDungeon(buffer, reason, keep: false);
		if (_dungeon.Value == buffer) _dungeon.Value = null;
	}

	private void EnqueueRaw(string text, bool console)
	{
		if (!_queue.TryAdd((text, console, null)) && console)
		{
			// 队列被 op 行塞满时，重要行直接写主控台，至少 journal 有迹。
			try { Console.WriteLine(text); } catch { }
		}
	}

	private void Enqueue(string message, bool console)
	{
		string text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
		if (!console && TryBuffer(text)) return;
		EnqueueRaw(text, console);
	}

	private void WriteLoop()
	{
		StreamWriter stream = null;
		try
		{
			stream = new StreamWriter(
				// Control commands (start/status/stop) share the server's log.
				// Allow concurrent append so a short-lived command cannot make
				// the server's background log writer fail to open its file.
				new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
				System.Text.Encoding.UTF8) { AutoFlush = false };
			while (true)
			{
				if (!_queue.TryTake(out var item, 200))
				{
					stream.Flush();
					continue;
				}
				var done = new System.Collections.Generic.List<ManualResetEventSlim>();
				do
				{
					if (item.Text != null)
					{
						stream.WriteLine(item.Text);
						if (item.Console)
						{
							try { Console.WriteLine(item.Text); } catch { }
						}
					}
					if (item.Done != null) done.Add(item.Done);
				} while (_queue.TryTake(out item));
				stream.Flush();
				foreach (var e in done) e.Set();
			}
		}
		catch
		{
			// 日志执行绪故障不能拖垮游戏服；后续 Write 只入列/丢弃。
		}
		finally
		{
			try { stream?.Flush(); } catch { }
		}
	}

	// 等队列排空且批次已落档（关机/自测用），最多等约2秒。
	public void Flush()
	{
		using var done = new ManualResetEventSlim();
		if (_queue.TryAdd((null, false, done))) done.Wait(2000);
	}

    // 进入单机房间时一次追加整批通知。保留原来的逐包记录格式。
    internal void LogDungeonProfile(System.Collections.Generic.List<(ushort Op, int Size, string Tag, ushort Seq)> entries)
    {
        var lines = new System.Text.StringBuilder(Math.Min(entries.Count, 40) * 64);
        string time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        foreach (var row in entries)
        {
            if (lines.Length != 0) lines.Append('\n').Append(time).Append(' ');
            lines.Append($"op S2C game opcode={row.Op} body={row.Size} {row.Tag} seq={row.Seq}");
        }
        if (lines.Length != 0) Enqueue(lines.ToString(), console: false);
    }

	public void LogOp(string direction, string where, ushort opcode, int bodyLen, string detail = "")
	{
		Enqueue($"op {direction} {where} opcode={opcode} body={bodyLen} {detail}".TrimEnd(),
			console: false);
	}

	// 写入执行绪在执行期间保持日志档开启；读取端需同时共享读写，
	// 才能在 Flush 之后读到目前内容而不与开启中的写入控制代码冲突。
	internal static string ReadShared(string path)
	{
		if (!File.Exists(path)) return "";
		using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
			FileShare.ReadWrite | FileShare.Delete);
		using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
		return reader.ReadToEnd();
	}

	internal static string SelfTest()
	{
		string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dungeon-log-selftest-" + Guid.NewGuid().ToString("N"));
		var log = new FileLog(root);
		var buffer = new DungeonLogBuffer(maxLines: 3, maxChars: 1024 * 1024);
		log.UseDungeon(buffer);
		log.LogOp("C2S", "game", 39, 88, "buffered-op");
		log.Write("DIAG buffered-diag");
		log.Flush();
		string before = ReadShared(log.Path);
		bool held = !before.Contains("buffered-op") && !before.Contains("buffered-diag");
		log.Write("DIAG handler error immediate-error");
		log.Flush();
		string afterError = ReadShared(log.Path);
		bool immediate = afterError.Contains("immediate-error") && !afterError.Contains("buffered-op");
		// 第三行达上限自动 flush（cap），不需手动。
		log.LogOp("S2C", "game", 38, 9, "cap-third");
		log.Flush();
		string afterCap = ReadShared(log.Path);
		bool cap = afterCap.Contains("reason=cap") && afterCap.Contains("buffered-op") &&
			afterCap.Contains("buffered-diag") && afterCap.Contains("cap-third");
		log.LogOp("C2S", "game", 45, 2, "boss-held");
		log.FlushDungeon(buffer, "boss");
		log.LogOp("C2S", "game", 42, 1, "town-held");
		log.EndDungeon(buffer, "town");
		log.LogOp("C2S", "game", 1, 0, "after-end-direct");
		log.Flush();
		string final = ReadShared(log.Path);
		bool bossTown = final.Contains("reason=boss") && final.Contains("boss-held") &&
			final.Contains("reason=town") && final.Contains("town-held") &&
			final.Contains("after-end-direct");
		bool phase = IsDungeonLogPhase("Dungeon") && IsDungeonLogPhase("DungeonSelect") &&
			!IsDungeonLogPhase("Town") && !IsDungeonLogPhase("CharacterList");
		bool ok = held && immediate && cap && bossTown && phase;
		return $"dungeon-log-selftest {(ok ? "PASS" : "FAIL")} held={held} error-immediate={immediate} cap-flush={cap} boss-town-flush={bossTown} room-change-held={phase}";
	}
}
