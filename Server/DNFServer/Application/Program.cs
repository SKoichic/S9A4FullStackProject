using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FreshRoot;

public static class Program
{
	public static async Task<int> Main(string[] args)
	{
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
		try
		{
			string root = Directory.GetCurrentDirectory();
			int num = Array.IndexOf(args, "--root");
			if (num >= 0)
			{
				if (num + 1 >= args.Length)
				{
					throw new ArgumentException("--root requires a directory");
				}
				root = Path.GetFullPath(args[num + 1]);
			}
			Directory.CreateDirectory(root);
			FileLog fileLog = new FileLog(root);
			string text = args.FirstOrDefault() ?? "status";
			AppConfig appConfig = AppConfig.Load(root, fileLog);
			appConfig.BindLauncherStorage(text, args.Contains("--launcher-managed"));
			int ipArg = Array.IndexOf(args, "--game-ip");
			if (ipArg >= 0 && args.ElementAtOrDefault(ipArg + 1) != "127.0.0.1")
				throw new ArgumentException("本地单机版只支持 127.0.0.1");
			appConfig.PublicAddress = IPAddress.Loopback.ToString();
			switch (text)
			{
			case "channel-selftest":
			{
				string channelTest = ChannelTable.SelfTest();
				Console.WriteLine(channelTest);
				return channelTest.Contains(" PASS ") ? 0 : 1;
			}
			case "login-selftest":
				Console.WriteLine(AuthPending.SelfTest());
				return 0;
			case "party-selftest":
				Console.WriteLine(GameServer.PartySelfTest());
				Console.WriteLine(GameServer.CharacterInfoSelfTest());
				Console.WriteLine(GameServer.TradeSelfTest());
				return 0;
			case "party-dungeon-selftest":
			{
				string partyDungeonTest = GameServer.PartyDungeonSelfTest();
				Console.WriteLine(partyDungeonTest);
				return partyDungeonTest.Contains(" PASS ") ? 0 : 1;
			}
			case "gift-selftest":
			{
				string giftTest = GiftCatalog.SelfTest();
				Console.WriteLine(giftTest);
				return giftTest.Contains(" PASS ") ? 0 : 1;
			}
			case "duel-data-selftest":
			{
				string duelTest = CharStore.DuelDataSelfTest();
				Console.WriteLine(duelTest);
				return duelTest.Contains(" PASS ") ? 0 : 1;
			}
			case "dungeon-log-selftest":
			{
				string logTest = FileLog.SelfTest();
				Console.WriteLine(logTest);
				return logTest.Contains(" PASS ") ? 0 : 1;
			}
			case "chat-selftest":
				Console.WriteLine(GameServer.ChatSelfTest());
				return 0;
			case "friend-selftest":
				Console.WriteLine(GameServer.FriendSelfTest());
				return 0;
			case "duel-selftest":
				Console.WriteLine(GameServer.DuelSelfTest());
				return 0;
			case "awakening-selftest":
				Console.WriteLine(AwakeningSp.SelfTest());
				return 0;
			case "announcement-selftest":
				Console.WriteLine(GameServer.AnnouncementSelfTest());
				return 0;
			case "consumable-selftest":
			{
				string consumableTest = GameServer.ConsumableSelfTest();
				Console.WriteLine(consumableTest);
				return consumableTest.Contains(" PASS ") ? 0 : 1;
			}
			case "quest-selftest":
				Console.WriteLine(QuestCatalog.SelfTest());
				return 0;
			case "quest-perf":
				Console.WriteLine(QuestCatalog.PerfSelfTest());
				return 0;
			case "power-object-selftest":
			{
				string powerTest = GameServer.PowerObjectSelfTest();
				Console.WriteLine(powerTest);
				return powerTest.Contains(" PASS ") ? 0 : 1;
			}
			case "classic-hell-selftest":
			{
				string hellTest = GameServer.ClassicHellSelfTest();
				Console.WriteLine(hellTest);
				return hellTest.Contains(" PASS ") ? 0 : 1;
			}
			case "pickup-broadcast-selftest":
			{
				string broadcastTest = GameServer.PickupBroadcastSelfTest();
				Console.WriteLine(broadcastTest);
				return broadcastTest.Contains(" PASS ") ? 0 : 1;
			}
			case "auto-pickup-selftest":
			{
				string pickupTest = GameServer.AutoPickupSelfTest();
				Console.WriteLine(pickupTest);
				return pickupTest.Contains(" PASS ") ? 0 : 1;
			}
			case "epic-book-selftest":
			{
				string epicBookTest = EpicBookSelfTest.Run();
				Console.WriteLine(epicBookTest);
				return epicBookTest.Contains(" PASS ") ? 0 : 1;
			}
			case "auction-selftest":
			{
				string auctionTest = GameServer.AuctionSelfTest();
				Console.WriteLine(auctionTest);
				return auctionTest.Contains(" PASS ") ? 0 : 1;
			}
			case "stack-merge-selftest":
			{
				string stackTest = CharStore.StackMergeSelfTest();
				Console.WriteLine(stackTest);
				return stackTest.Contains(" PASS ") ? 0 : 1;
			}
			case "account-cargo-selftest":
			{
				string cargoTest = AccountCargoPolicy.SelfTest();
				Console.WriteLine(cargoTest);
				return cargoTest.Contains(" PASS ") ? 0 : 1;
			}
			case "soul-crystal-selftest":
			{
				string soulTest = CharStore.SoulCrystalSelfTest();
				Console.WriteLine(soulTest);
				return soulTest.Contains(" PASS ") ? 0 : 1;
			}
			case "save-selftest":
				Console.WriteLine(CharStore.SaveSelfTest());
				return 0;
			case "perks-selftest":
				Console.WriteLine(SoloPerks.SelfTest());
				return 0;
			case "growth-selftest":
				Console.WriteLine(AdventureRules.RecommendedSelfTest());
				Console.WriteLine(AdventureRules.CapsuleSelfTest());
				Console.WriteLine(GameServer.WisdomClearSelfTest());
				Console.WriteLine(GameServer.WisdomStoryPassJourneySelfTest());
				return 0;
			case "pet-selftest":
			{
				string petTest = CharStore.PetSelfTest();
				Console.WriteLine(petTest);
				return petTest.Contains(" PASS ") ? 0 : 1;
			}
			case "convenience-selftest":
			{
				string repairTest = GameServer.TownRepairSelfTest();
				string qualityTest = CharStore.GearQualitySelfTest();
				string plus15Test = CharStore.GearPlus15SelfTest();
				Console.WriteLine(repairTest);
				Console.WriteLine(qualityTest);
				Console.WriteLine(plus15Test);
				return repairTest.Contains(" PASS ") && qualityTest.Contains(" PASS ") && plus15Test.Contains(" PASS ") ? 0 : 1;
			}
			case "premium-selftest":
			{
				string premiumTest = CharStore.PremiumSelfTest();
				Console.WriteLine(premiumTest);
				return premiumTest.Contains(" PASS ") ? 0 : 1;
			}
			case "cash-basket-selftest":
			{
				string basketTest = CharStore.CashBasketSelfTest();
				Console.WriteLine(basketTest);
				return basketTest.Contains(" PASS ") ? 0 : 1;
			}
			case "cn100-selftest":
			{
				string[] cn100Tests =
				{
					CharStore.CN100RosterSelfTest(),
					CharStore.GmDirectSelfTest(),
					CharStore.CombatWearSelfTest(),
					GameServer.CN100DisassemblySelfTest(),
					GameServer.CN100S3SelfTest(),
					GameServer.CN100S4SelfTest()
				};
				foreach (string cn100Test in cn100Tests) Console.WriteLine(cn100Test);
				return cn100Tests.All(t => t.Contains(" PASS ")) ? 0 : 1;
			}
			case "run":
				return await RunAsync(root, appConfig, fileLog);
			case "start":
				return Start(root, fileLog);
			case "stop":
				return Stop(root, fileLog);
			case "status":
				return await StatusAsync(root, appConfig, fileLog);
			case "preflight":
				return await PreflightAsync(root, appConfig, fileLog);
			case "initialize-db":
				return await StorageMigrateConfiguredAsync(appConfig, fileLog);
			case "validate-db":
				return await StorageValidateConfiguredAsync(appConfig, fileLog);
			case "storage-migrate":
				return await StorageMigrateConfiguredAsync(appConfig, fileLog);
			case "storage-validate":
				return await StorageValidateConfiguredAsync(appConfig, fileLog);
			case "storage-status":
				return await StorageStatusConfiguredAsync(appConfig, fileLog);
			case "mysql-b0-migrate":
				return await MySqlB0Commands.MigrateAsync();
			case "mysql-b0-legacy-complete":
				return await MySqlB0Commands.CompleteLegacyCommandAsync();
			case "mysql-b0-validate":
				return await MySqlB0Commands.ValidateAsync();
			case "mysql-b0-selftest":
				return await MySqlB0Commands.SelfTestAsync();
			case "mysql-b0-t0-export":
				return await MySqlT0Catalog.ExportTypedAsync(args);
			case "mysql-b0-catalog-check":
				return MySqlT0Catalog.ValidateCommand();
			case "mysql-b0-dryrun":
				return await MySqlB0DryRun.RunAsync(args);
			case "mysql-b1-migrate":
				return await MySqlB1Commands.MigrateAsync();
			case "mysql-b1-validate":
				return await MySqlB1Commands.ValidateAsync();
			case "mysql-b1-selftest":
				return await MySqlB1Commands.SelfTestAsync();
			case "mysql-b2-b3-migrate":
				return await MySqlB2B3Commands.MigrateAsync();
			case "mysql-b2-b3-validate":
				return await MySqlB2B3Commands.ValidateAsync();
			case "mysql-b2-b3-selftest":
				return await MySqlB2B3Commands.SelfTestAsync();
			case "mysql-b4-b6-migrate":
				return await MySqlB4B5B6Commands.MigrateAsync();
			case "mysql-b4-b6-validate":
				return await MySqlB4B5B6Commands.ValidateAsync();
			case "mysql-b4-b6-selftest":
				return await MySqlB4B5B6Commands.SelfTestAsync();
			case "create-account":
			{
				string[] array = args.Where((string a) => a != "--root" && a != root).ToArray();
				if (array.Length < 3)
				{
					Console.WriteLine("usage: create-account <account> <password> [--root <dir>]");
					return 1;
				}
				using var saveLock = LockState(root);
				if (StorageRuntime.IsMySql(appConfig))
				{
					using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
					await using StorageRuntime runtime = await StorageRuntime.OpenAsync(appConfig, fileLog, cts.Token);
					bool created = await runtime.RegisterLocalAsync(array[1], array[2], cts.Token);
					fileLog.Write("create-account " + array[1] + " backend=mysql result=" + (created ? "created" : "already-exists"));
					return created ? 0 : 1;
				}
				CharStore charStore = new CharStore(appConfig, fileLog, root);
				charStore.CreateAccount(array[1], array[2]);
				charStore.FlushPendingSave();
				fileLog.Write("create-account " + array[1] + " backend=" + charStore.Backend);
				return 0;
			}
			default:
				Console.WriteLine("Commands: run | start | stop | status | preflight | storage-migrate | storage-validate | storage-status | mysql-b0-migrate | mysql-b0-validate | mysql-b0-selftest | mysql-b0-t0-export | mysql-b0-catalog-check | mysql-b0-dryrun | mysql-b0-legacy-complete | mysql-b1-migrate | mysql-b1-validate | mysql-b1-selftest | mysql-b2-b3-migrate | mysql-b2-b3-validate | mysql-b2-b3-selftest | mysql-b4-b6-migrate | mysql-b4-b6-validate | mysql-b4-b6-selftest | create-account <account> <password>");
				Console.WriteLine("Options: --root <dir>  (100CN local only)");
				return 1;
			}
		}
		catch (Exception value)
		{
			Console.Error.WriteLine(value);
			return 1;
		}
	}

	private static string PidPath(string root)
	{
		return Path.Combine(root, "state", "server.pid");
	}

	private static string ReadyPath(string root)
	{
		return Path.Combine(root, "state", "ready");
	}

	private static string StopPath(string root) => Path.Combine(root, "state", "stop.request");

	private static FileStream LockState(string root)
	{
		Directory.CreateDirectory(Path.Combine(root, "state"));
		return File.Open(Path.Combine(root, "state", "server.lock"), FileMode.OpenOrCreate,
			FileAccess.ReadWrite, FileShare.None);
	}

	private static int[] GamePorts(AppConfig cfg, ChannelTable table) =>
		table.Endpoints.Select(e => e.Port).Append(cfg.GamePort).Distinct().Order().ToArray();

	private static TcpListener Listen(int port, List<TcpListener> listeners)
	{
		var listener = new TcpListener(IPAddress.Loopback, port);
		try { listener.Start(); }
		catch (SocketException e)
		{
			listener.Stop();
			throw new IOException($"本机端口 {port} 无法启动。{e.Message}", e);
		}
		listeners.Add(listener);
		return listener;
	}

	// 频道地址由目录下发。保留固定登录、主服、中继地址及其他频道的原编号，
	// 附加端口冲突时直接持有替代监听，避免先探测再绑定产生时间差。
	private static (ChannelTable Table, TcpListener[] Games) BindGamePorts(
		AppConfig cfg, ChannelTable table, FileLog log, List<TcpListener> listeners)
	{
		var ports = GamePorts(cfg, table);
		var reserved = new HashSet<int> { cfg.ChannelPort, cfg.RelayPort, cfg.GmPort, AuthHttpHost.Port, GmHttpHost.Port };
		var unavailable = new HashSet<int>(ports);
		unavailable.UnionWith(reserved);
		var moved = new Dictionary<int, int>();
		int next = ChannelTable.ExtraPortStart;
		bool TryListen(int port, out TcpListener listener)
		{
			try { listener = Listen(port, listeners); return true; }
			catch (IOException e) when (e.InnerException is SocketException
				{ SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied })
			{
				listener = null;
				return false;
			}
		}
		TcpListener? Bind(int port)
		{
			if (port == cfg.GamePort || port < ChannelTable.ExtraPortStart)
			{
				if (port == ChannelTable.FreeDuelPort)
				{
					try { return Listen(port, listeners); }
					catch (IOException e)
					{
						log.Write($"自由决斗频道端口 {port} 无法监听，本次关闭自由决斗：{e.Message}");
						return null;
					}
				}
				return Listen(port, listeners);
			}
			if (!reserved.Contains(port) && TryListen(port, out var original)) return original;
			while (next < ChannelTable.ExtraPortLimit)
			{
				int candidate = next++;
				if (unavailable.Contains(candidate) || !TryListen(candidate, out var target)) continue;
				moved.Add(port, candidate);
				var def = table.Endpoints.First(e => e.Port == port).Def;
				log.Write($"频道 {def.Group}/{def.Id} {def.Name} 的本机端口 {port} 被占用或保留，本次改用 {candidate}。");
				return target;
			}
			throw new IOException($"附加频道端口 {port} 不可用，未能分配其他本机端口。");
		}
		var games = ports.Select(Bind).OfType<TcpListener>().ToArray();
		return (moved.Count == 0 ? table : new ChannelTable(table, moved), games);
	}

	private static async Task<int> StorageMigrateConfiguredAsync(AppConfig cfg, FileLog log)
	{
		try
		{
			MySqlConnectionFactory factory = StorageRuntime.CreateFactory(cfg);
			IReadOnlyList<MySqlMigrationResult> results = await new MySqlMigrationRunner(factory).MigrateAsync();
			await new MySqlSchemaValidator(factory).ValidateAsync();
			foreach (MySqlMigrationResult result in results)
				log.Write("storage-migrate version=" + result.Version + " name=" + result.Name + " applied=" + (result.Applied ? "true" : "false"));
			log.Write("storage-migrate PASS backend=mysql scope=" + cfg.Storage.WriterScope);
			Console.WriteLine("storage-migrate PASS backend=mysql applied=" + results.Count(r => r.Applied));
			return 0;
		}
		catch (Exception ex)
		{
			log.Write("storage-migrate FAIL " + ex.GetType().Name + " " + ex.Message);
			Console.Error.WriteLine("storage-migrate FAIL " + ex.Message);
			return 1;
		}
	}

	private static async Task<int> StorageValidateConfiguredAsync(AppConfig cfg, FileLog log)
	{
		try
		{
			await StorageRuntime.ValidateConfiguredAsync(cfg);
			log.Write("storage-validate PASS backend=mysql scope=" + cfg.Storage.WriterScope);
			Console.WriteLine("storage-validate PASS backend=mysql");
			return 0;
		}
		catch (Exception ex)
		{
			log.Write("storage-validate FAIL " + ex.GetType().Name + " " + ex.Message);
			Console.Error.WriteLine("storage-validate FAIL " + ex.Message);
			return 1;
		}
	}

	private static async Task<int> StorageStatusConfiguredAsync(AppConfig cfg, FileLog log)
	{
		string mode = StorageRuntime.IsMySql(cfg) ? "mysql" : "local-file";
		bool connected = false;
		bool schemaValid = false;
		try
		{
			if (mode == "mysql")
			{
				await StorageRuntime.ValidateConfiguredAsync(cfg);
				connected = true;
				schemaValid = true;
			}
		}
		catch (Exception ex)
		{
			log.Write("storage-status FAIL " + ex.GetType().Name + " " + ex.Message);
		}
		log.Write($"storage-status backend={mode} connected={connected} schemaValid={schemaValid} scope={cfg.Storage.WriterScope}");
		Console.WriteLine(JsonSerializer.Serialize(new
		{
			backend = mode,
			connected,
			schemaValid,
			writerScope = cfg.Storage.WriterScope
		}));
		return mode == "local-file" || (connected && schemaValid) ? 0 : 1;
	}

	private static async Task<int> RunAsync(string root, AppConfig cfg, FileLog log)
	{
		using var stateLock = LockState(root);
		// Resolve and log the configured Script.pvf at startup. Opening the
		// archive stays lazy until a catalog actually reads from it.
		PvfResources.Initialize(cfg, log, root);
		ModCatalog.LoadForSession(fileLog: log);
		using var cts = new CancellationTokenSource();
		var listeners = new List<TcpListener>();
		var workers = new List<Task>();
		GmPipeHost gm = null;
		StorageRuntime storageRuntime = null;
		string pid = Environment.ProcessId.ToString();
		void OnCancel(object sender, ConsoleCancelEventArgs e)
		{
			e.Cancel = true;
			cts.Cancel();
		}

		File.Delete(ReadyPath(root));
		File.Delete(StopPath(root));
		File.WriteAllText(PidPath(root), pid);
		Console.CancelKeyPress += OnCancel;
		try
		{
			if (StorageRuntime.IsMySql(cfg))
			{
				storageRuntime = await StorageRuntime.OpenAsync(cfg, log, cts.Token);
				// The launcher migration credential intentionally has no UPDATE
				// permission. Do fenced legacy DML only under the runtime identity.
				var legacy = await MySqlLegacyBootstrap.CompleteAsync(storageRuntime.Factory,
					cancellationToken: cts.Token, onlyIncomplete: true);
				if (legacy.Examined != 0) log.Write($"storage-legacy completed assets={legacy.CharacterAssetsCompleted} progress={legacy.ProgressCompleted}");
			}
			var store = new CharStore(cfg, log, root, legacyStateEnabled: storageRuntime == null);
			string script = Path.Combine(root, cfg.ChannelScriptPath);
			if (!File.Exists(script)) throw new FileNotFoundException("缺少频道表", script);
			var table = ChannelTable.Load(script, log,
				storageRuntime == null && store.ActivitySwitches.Enabled(NeoDimensionCN.Event));
			if (table.Endpoints.Count == 0) throw new InvalidDataException("频道表无可用频道");
			var channel = Listen(cfg.ChannelPort, listeners);
			var bound = BindGamePorts(cfg, table, log, listeners);
			table = bound.Table;
			var games = bound.Games;
			table.SetBoundGamePorts(games.Select(l => ((IPEndPoint)l.LocalEndpoint).Port));
			var relay = Listen(cfg.RelayPort, listeners);
			string storageMode = storageRuntime != null ? "mysql" : "local-file";
			log.Write($"freshroot starting backend={store.Backend} storage={storageMode} channels={table.Channels.Count} public={cfg.PublicAddress} ports={string.Join(",", listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Port))}");
			var pending = new AuthPending();
			var handoff = new ChannelHandoff(log);
			var game = storageRuntime == null
				? new GameServer(cfg, store, log, pending, table, handoff)
				: new GameServer(cfg, store, log, pending, table, handoff, storageRuntime);
			var auth = new AuthHttpHost(store, log, pending, storageRuntime);
			workers.Add(auth.RunAsync(cts.Token));
			gm = new GmPipeHost(root, new GmApplication(store, game, log, root, storageRuntime), log)
			{
				LocalHealth = () => cfg.LauncherManaged && storageRuntime is { IsLost: false } && !cts.IsCancellationRequested,
				ProfileLogin = (pipe, payload, token) => SoloLogin.AuthorizeProfile(pipe, payload, store, pending, storageRuntime, token)
			};
			gm.Start();
			// GM 热更新通道（Linux/云端工作台用）：只绑 loopback + token。
			// 绑定失败不挡游戏服启动，工作台会回退停服写入并明确提示。
			if (!cfg.LauncherManaged && GmHttpHost.Enabled)
			{
				try { workers.Add(new GmHttpHost(root, new GmApplication(store, game, log, root, storageRuntime), log).RunAsync(cts.Token)); }
				catch (Exception ex) { log.Write("gm-http unavailable: " + ex.Message); }
			}
			workers.Add(new ChannelServer(cfg, table, log, _ => 0u).RunAsync(channel, cts.Token));
			workers.Add(game.RunRelayAsync(relay, cts.Token));
			workers.AddRange(games.Select(listener => game.RunAsync(listener, cts.Token)));
			// A completed placeholder would immediately stop the server via Task.WhenAny.
			if (storageRuntime == null && GameServer.AuctionServicesEnabled)
			{
				workers.Add(game.StartAuctionBot(cts.Token));
				log.Write($"auction-services open items=1 consignment=1 bot={(GameServer.AuctionBotEnabled?1:0)}");
			}
			else
				log.Write("auction-services closed items=0 consignment=0 bot=0");
			var serviceEnded = Task.WhenAny(workers);
			log.Write("freshroot ready");
			File.WriteAllText(ReadyPath(root), pid);
			while (!cts.IsCancellationRequested)
			{
				if (serviceEnded.IsCompleted)
				{
					await await serviceEnded;
					throw new IOException("本地服务意外退出");
				}
				if (File.Exists(StopPath(root)) && File.ReadAllText(StopPath(root)).Trim() == pid) break;
				await Task.Delay(250, cts.Token);
			}
		}
		catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
		catch (Exception ex)
		{
			log.Write($"本机服务异常退出 {ex.GetType().Name} {ex.Message}");
			throw;
		}
		finally
		{
			Console.CancelKeyPress -= OnCancel;
			File.Delete(ReadyPath(root));
			cts.Cancel();
			try
			{
				if (gm != null) await gm.StopAsync();
				try { await Task.WhenAll(workers); }
				catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
			}
			finally
			{
				foreach (var listener in listeners) listener.Stop();
				if (storageRuntime != null) await storageRuntime.DisposeAsync();
				File.Delete(StopPath(root));
				File.Delete(PidPath(root));
				log.Write("freshroot stopped");
			}
		}
		return 0;
	}

	private static int Start(string root, FileLog log)
	{
		var info = new ProcessStartInfo(Environment.ProcessPath)
		{
			WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true
		};
		if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
			info.ArgumentList.Add(typeof(Program).Assembly.Location);
		info.ArgumentList.Add("run");
		info.ArgumentList.Add("--root");
		info.ArgumentList.Add(root);
		using var child = Process.Start(info);
		log.Write($"start spawned pid={child.Id}");
		for (int i = 0; i < 200 && !child.HasExited; i++)
		{
			if (File.Exists(ReadyPath(root)) && File.ReadAllText(ReadyPath(root)).Trim() == child.Id.ToString()) return 0;
			Thread.Sleep(100);
		}
		return 1;
	}

	private static int Stop(string root, FileLog log)
	{
		string path = PidPath(root);
		if (!File.Exists(path) || !int.TryParse(File.ReadAllText(path), out int pid)) return 1;
		string[] args = Environment.GetCommandLineArgs();
		int expected = Array.IndexOf(args, "--expected-pid");
		if (expected >= 0 && (expected + 1 >= args.Length || !int.TryParse(args[expected + 1], out int requested) || requested != pid))
			return 1;
		// Only the server holding this save directory lock can consume this request.
		string tmp = StopPath(root) + "." + Environment.ProcessId;
		File.WriteAllText(tmp, pid.ToString());
		File.Move(tmp, StopPath(root), true);
		for (int i = 0; i < 200; i++)
		{
			if (!File.Exists(path) || File.ReadAllText(path).Trim() != pid.ToString()) return 0;
			Thread.Sleep(100);
		}
		log.Write("stop timeout, no process was force-killed");
		return 1;
	}

	private static async Task<int> StatusAsync(string root, AppConfig cfg, FileLog log)
	{
		string path = PidPath(root);
		bool flag = false;
		if (File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), out var result))
		{
			try
			{
				flag = !Process.GetProcessById(result).HasExited;
			}
			catch
			{
				flag = false;
			}
		}
		bool flag2 = flag && File.Exists(ReadyPath(root)) && File.ReadAllText(ReadyPath(root)) == File.ReadAllText(path);
		bool mysql = StorageRuntime.IsMySql(cfg);
		bool storageConnected = false;
		bool schemaValid = false;
		if (mysql)
		{
			try
			{
				await StorageRuntime.ValidateConfiguredAsync(cfg);
				storageConnected = true;
				schemaValid = true;
			}
			catch (Exception ex)
			{
				log.Write("DIAG status storage check failed " + ex.GetType().Name);
			}
		}
		string storageMode = mysql ? "mysql" : "local-file";
		bool storageReady = mysql ? flag2 && storageConnected && schemaValid : flag2;
		log.Write($"status alive={flag} ready={flag2} storage={storageMode} storageReady={storageReady} channelPort={cfg.ChannelPort} gamePort={cfg.GamePort} log={log.Path}");
		Console.WriteLine(JsonSerializer.Serialize(new
		{
			alive = flag,
			ready = flag2,
			storage = storageMode,
			storageReady,
			storageConnected,
			schemaValid
		}));
		return (!flag) ? 1 : 0;
	}

	private static async Task<int> PreflightAsync(string root, AppConfig cfg, FileLog log)
	{
		int fails = 0;
		bool mysql = StorageRuntime.IsMySql(cfg);
		if (mysql)
		{
			try
			{
				await StorageRuntime.ValidateConfiguredAsync(cfg);
				Check("storage-mysql", true, "backend=mysql schemaValid=true scope=" + cfg.Storage.WriterScope);
			}
			catch (Exception ex)
			{
				Check("storage-mysql", false, ex.GetType().Name + ": " + ex.Message);
			}
		}
		var store = new CharStore(cfg, log, root, legacyStateEnabled: !mysql);
		var script = Path.Combine(root, cfg.ChannelScriptPath);
		var channelTable = ChannelTable.Load(script, log,
			!mysql && store.ActivitySwitches.Enabled(NeoDimensionCN.Event));
		Check("config", ok: true, $"channel={cfg.ChannelPort} game={cfg.GamePort} public={cfg.PublicAddress}");
		Check("channel-script", File.Exists(script) && channelTable.Endpoints.Count > 0,
			$"channels={channelTable.Channels.Count} endpoints={channelTable.Endpoints.Count}");
		var fixedPorts = GmHttpHost.Enabled
				? new[] { cfg.ChannelPort, cfg.RelayPort, AuthHttpHost.Port, GmHttpHost.Port }
				: new[] { cfg.ChannelPort, cfg.RelayPort, AuthHttpHost.Port };
		var listeners = new List<TcpListener>();
		try
		{
			var bound = BindGamePorts(cfg, channelTable, log, listeners);
			bound.Table.SetBoundGamePorts(bound.Games.Select(l => ((IPEndPoint)l.LocalEndpoint).Port));
			var ports = GamePorts(cfg, bound.Table).Concat(fixedPorts).ToArray();
			Check("ports-unique", ports.Distinct().Count() == ports.Length, $"loopback ports={ports.Length}");
			foreach (var port in GamePorts(cfg, bound.Table))
				Check("port-free", true, "127.0.0.1:" + port);
			foreach (var port in fixedPorts)
				Check("port-free", PortFree(port), "127.0.0.1:" + port);
		}
		catch (IOException e) { Check("port-free", false, e.Message); }
		finally { foreach (var listener in listeners) listener.Stop(); }
		if (!mysql) Check("local-file", !store.PostgresUp, store.StateDir);
		return (fails != 0) ? 1 : 0;
		void Check(string name, bool ok, string detail)
		{
			log.Write($"preflight {name} {(ok ? "PASS" : "FAIL")} {detail}");
			if (!ok)
			{
				fails++;
			}
		}
	}

	private static bool PortFree(int port)
	{
		try
		{
			TcpListener tcpListener = new TcpListener(IPAddress.Loopback, port);
			tcpListener.Start();
			tcpListener.Stop();
			return true;
		}
		catch
		{
			return false;
		}
	}
}
