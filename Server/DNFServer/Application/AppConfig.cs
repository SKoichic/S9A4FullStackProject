using System.IO;
using System.Text.Json;

namespace FreshRoot;

public sealed class AppConfig
{
	public sealed class DbConfig
	{
		public string Host { get; set; } = "127.0.0.1";

		public int Port { get; set; } = 5432;

		public string Database { get; set; } = "serve100";

		public string Username { get; set; } = "serve100";

		public string Password { get; set; } = "arad100test";
	}

	public sealed class StorageConfig
	{
		// local-file keeps the archived gameplay layout usable during B2-B7.
		// MySQL must be selected explicitly; the legacy Database section is never
		// interpreted as a MySQL connection.
		public string Mode { get; set; } = "local-file";

		public string Host { get; set; } = "127.0.0.1";

		public int Port { get; set; } = 3306;

		public string Database { get; set; } = "";

		public string Username { get; set; } = "";

		public string Password { get; set; } = "";

		public string WriterScope { get; set; } = "freshroot.runtime";

		public int LeaseSeconds { get; set; } = 45;
	}

	public string PublicAddress { get; set; } = "127.0.0.1";

	public int ChannelPort { get; set; } = 7001;

	public int GamePort { get; set; } = 10019;

	public int RelayPort { get; set; } = 20181;

	public int GmPort { get; set; } = 18081;

	public string ChannelScriptPath { get; set; } = "channel_info.etc";

	public string PvfPath { get; set; } = "";

	public DbConfig Database { get; set; } = new DbConfig();

	public StorageConfig Storage { get; set; } = new StorageConfig();
	// 登录器托管的配置不落连接秘密；仅本次启动的服务/迁移进程接收其专用账号。
	public bool LauncherManaged { get; set; }

	internal void BindLauncherStorage(string command, bool launched)
	{
		if (!launched && !LauncherManaged) return;
		if (command == "stop") return; // 停服只需核对目录锁和预期进程，无需数据库凭据。
		string settings = System.Environment.GetEnvironmentVariable("DNF100CN_STORAGE");
		System.Environment.SetEnvironmentVariable("DNF100CN_STORAGE", null);
		if (!LauncherManaged || !launched || Storage?.Mode != "mysql" || string.IsNullOrEmpty(settings) ||
			command is not ("run" or "storage-migrate" or "storage-validate"))
			throw new InvalidDataException("托管单机服必须由 DNF100CN 登录器以 MySQL 模式启动。");
		var connection = JsonSerializer.Deserialize<StorageConfig>(settings);
		if (connection?.Mode != "mysql" || string.IsNullOrEmpty(connection.Password))
			throw new InvalidDataException("缺少单机 MySQL 连接配置。");
		Storage = connection;
	}

	// The CN collection challenge 8 counts 50 simultaneous level-100 characters.
    internal const int RosterCapacity = 50;
    public int MaxCharacters { get; set; } = RosterCapacity;
    // Local configs generated before FIX-0004 used a fixed default of 32.
    [System.Text.Json.Serialization.JsonIgnore]
    internal int RosterSlots => MaxCharacters == 32 ? RosterCapacity : System.Math.Clamp(MaxCharacters, 0, RosterCapacity);

	public string ConnectionString => $"Host={Database.Host};Port={Database.Port};Database={Database.Database};Username={Database.Username};Password={Database.Password};Timeout=3";

	public static AppConfig Load(string root, FileLog log)
	{
		string text = Path.Combine(root, "config.json");
		if (!File.Exists(text))
		{
			if (SoloLogin.LocalLayout) throw new FileNotFoundException("请先从登录器创建单机配置。", text);
			AppConfig appConfig = new AppConfig();
			Directory.CreateDirectory(root);
			File.WriteAllText(text, JsonSerializer.Serialize(appConfig, new JsonSerializerOptions
			{
				WriteIndented = true
			}));
			log.Write("config created default " + text);
			return appConfig;
		}
		return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(text), new JsonSerializerOptions
		{
			PropertyNameCaseInsensitive = true
		}) ?? new AppConfig();
	}
}
