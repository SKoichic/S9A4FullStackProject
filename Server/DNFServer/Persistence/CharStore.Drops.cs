using System;
using System.Data.Common;
using System.IO;
using System.Text.Json;

namespace FreshRoot;

// 掉落收益配置的本地文件存取，整份快照存 drops.json（原 PostgreSQL fresh_drops 单行已移除）。
public sealed partial class CharStore
{
	private readonly object _dropsGate = new object();

	private string DropsPath => Path.Combine(StateDir, "drops.json");

	private DropControl.Snapshot? ReadFileDrops()
	{
		try
		{
			using var file = File.Open(DropsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
			return JsonSerializer.Deserialize<DropControl.Snapshot>(file) ?? throw new InvalidDataException("掉落设置为空");
		}
		catch (FileNotFoundException) { return null; }
	}

	private bool SaveFileDrops(string body, long expectedRevision)
	{
		lock (_dropsGate)
		{
			// Other server processes sharing this directory must also check
			// their revision under the same lock. Readers see a complete file.
			using var guard = File.Open(DropsPath + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
			if ((ReadFileDrops()?.Revision ?? 0) != expectedRevision) return false;
			string temp = DropsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
			try
			{
				File.WriteAllText(temp, body);
				File.Move(temp, DropsPath, overwrite: true);
				return true;
			}
			finally { File.Delete(temp); }
		}
	}

	// 返回 null 表示还没有掉落设置（首次运行），调用方使用内置默认值。
	public DropControl.Snapshot? LoadDropsSnapshot() => ReadFileDrops();

	// 乐观锁写入：仅当当前 revision 等于 expectedRevision 时更新；返回 false 表示被其他操作改过。
	public bool TrySaveDropsSnapshot(DropControl.Snapshot next, long expectedRevision) =>
		SaveFileDrops(JsonSerializer.Serialize(next), expectedRevision);
}