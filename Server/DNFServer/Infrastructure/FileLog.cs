using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace FreshRoot;

public sealed class FileLog
{
	private readonly string _path;

	private readonly object _gate = new object();

	public string Path => _path;

	public FileLog(string root)
	{
		string text = System.IO.Path.Combine(root, "log");
		Directory.CreateDirectory(text);
		_path = System.IO.Path.Combine(text, "server.log");
	}

	public void Write(string message)
	{
		// 复用插值缓冲区追加文件专用的 LF，控制台仍接收原来的整行字符串。
		DefaultInterpolatedStringHandler line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
		string text;
		try
		{
			text = line.ToString();
			lock (_gate)
			{
				try
				{
					line.AppendLiteral("\n");
					File.AppendAllText(_path, line.Text);
				}
				catch
				{
				}
			}
		}
		finally
		{
			line.Clear();
		}
		// 重定向控制台的读取端可能先关闭。日志中断不能把已提交的邮件或角色写入变为失败。
		try { Console.WriteLine(text); }
		catch (IOException) { }
		catch (ObjectDisposedException) { }
	}

    // 进入单机房间时一次追加整批通知。保留原来的逐包记录格式。
    internal void LogDungeonProfile(System.Collections.Generic.List<(ushort Op, int Size, string Tag, ushort Seq)> entries)
    {
        // 按房间批次的初始容量限制预分配，超出仍由 StringBuilder 正常扩容。
        var lines = new System.Text.StringBuilder(Math.Min(entries.Count, 40) * 64);
        string time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        foreach (var row in entries)
        {
            if (lines.Length != 0) lines.Append('\n').Append(time).Append(' ');
            lines.Append($"op S2C game opcode={row.Op} body={row.Size} {row.Tag} seq={row.Seq}");
        }
        if (lines.Length != 0) Write(lines.ToString());
    }

	public void LogOp(string direction, string where, ushort opcode, int bodyLen, string detail = "")
	{
		Write($"op {direction} {where} opcode={opcode} body={bodyLen} {detail}".TrimEnd());
	}
}
