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
			int ipArg = Array.IndexOf(args, "--game-ip");
			if (ipArg >= 0 && args.ElementAtOrDefault(ipArg + 1) != "127.0.0.1")
				throw new ArgumentException("本地单机版只支持 127.0.0.1");
			appConfig.PublicAddress = IPAddress.Loopback.ToString();
			switch (text)
			{
			case "run":
				return await RunAsync(root, appConfig, fileLog);
			case "start":
				return Start(root, fileLog);
			case "stop":
			{
				int index = Array.IndexOf(args, "--expected-pid");
				int? expectedPid = null;
				if (index >= 0)
				{
					if (!int.TryParse(args.ElementAtOrDefault(index + 1), out int requested) || requested <= 0)
						throw new ArgumentException("--expected-pid requires a positive process id");
					expectedPid = requested;
				}
				return Stop(root, fileLog, expectedPid);
			}
			case "status":
				return Status(root, appConfig, fileLog);
			case "preflight":
				return Preflight(root, appConfig, fileLog);
			case "initialize-db":
			{
				CharStore charStore3 = new CharStore(appConfig, fileLog, root);
				var (flag2, text4) = charStore3.InitializeDb();
				fileLog.Write("initialize-db " + (flag2 ? "PASS " : "FAIL ") + text4 + " backend=" + charStore3.Backend);
				return (!flag2) ? 1 : 0;
			}
			case "validate-db":
			{
				CharStore charStore2 = new CharStore(appConfig, fileLog, root);
				var (flag, text3) = charStore2.ValidateDb();
				fileLog.Write("validate-db " + (flag ? "PASS " : "FAIL ") + text3 + " backend=" + charStore2.Backend);
				return (!flag) ? 1 : 0;
			}
			case "create-account":
			{
				string[] array = args.Where((string a) => a != "--root" && a != root).ToArray();
				if (array.Length < 3)
				{
					Console.WriteLine("usage: create-account <account> <password> [--root <dir>]");
					return 1;
				}
				using var saveLock = LockState(root);
				CharStore charStore = new CharStore(appConfig, fileLog, root);
				charStore.CreateAccount(array[1], array[2]);
				fileLog.Write("create-account " + array[1] + " backend=" + charStore.Backend);
				return 0;
			}
			default:
				Console.WriteLine("Commands: run | start | stop | status | preflight | initialize-db | validate-db | create-account <account> <password>");
				Console.WriteLine("Options: --root <dir>  (100CN local only), stop [--expected-pid <pid>]");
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

	// stop 命令不获取服务全程持有的 server.lock。启动、停服请求和撤下标记只串行这一小段。
	// 锁内不等待进程退出，不跨 await。若有命令长期占用，拒绝本次操作，不抢写标记。
	private static FileStream LockStopMarker(string root)
	{
		string path = Path.Combine(root, "state", "stop.lock");
		for (int retry = 0; ; retry++)
		{
			try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
			catch (IOException) when (retry < 40) { Thread.Sleep(25); }
		}
	}

	// 标记可以在探测期间被同目录替换或删除。只把实际不存在视为缺失，其余异常交给调用者。
	private static string? ReadMarker(string path)
	{
		try
		{
			using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using var reader = new StreamReader(file);
			return reader.ReadToEnd();
		}
		catch (FileNotFoundException) { return null; }
		catch (DirectoryNotFoundException) { return null; }
	}

	// 写完并关闭后才发布，避免读取者看见空 PID 或只读到半个标记。
	private static bool WriteMarker(string path, string pid, Func<string, bool>? publish = null)
	{
		string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		bool created = false;
		try
		{
			using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
			{
				created = true;
				output.Write(Encoding.UTF8.GetBytes(pid));
			}
			if (publish == null) File.Move(temp, path, overwrite: true);
			else if (!publish(temp)) return false;
			created = false;
			return true;
		}
		finally
		{
			if (created)
			{
				try { File.Delete(temp); }
				catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
			}
		}
	}

	private static FileStream LockState(string root)
	{
		Directory.CreateDirectory(Path.Combine(root, "state"));
		var guard = File.Open(Path.Combine(root, "state", "server.lock"), FileMode.OpenOrCreate,
			FileAccess.ReadWrite, FileShare.None);
		try
		{
			// 只在持有与启动器相同的锁后判断。中断的多文件换机不能按新档启动。
			try { _ = File.GetAttributes(Path.Combine(root, "state", "solo-transfer.pending")); }
			catch (FileNotFoundException) { return guard; }
			throw new InvalidDataException("换机写入尚未完成，请从启动器存档管理选择撤销换机。");
		}
		catch
		{
			guard.Dispose();
			throw;
		}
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
		var reserved = new HashSet<int> { cfg.ChannelPort, cfg.RelayPort, cfg.GmPort, AuthHttpHost.Port };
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

	private static async Task<int> RunAsync(string root, AppConfig cfg, FileLog log)
	{
		using var stateLock = LockState(root);
		// 先撤下上次异常退出可能遗留的就绪标记，加载期间不沿用旧状态。
		string readyPath = ReadyPath(root), stopPath = StopPath(root), pidPath = PidPath(root);
		File.Delete(readyPath);
		ModCatalog.LoadForSession(fileLog: log);
		using var cts = new CancellationTokenSource();
		var listeners = new List<TcpListener>();
		var workers = new List<Task>();
		GmPipeHost gm = null;
		string pid = Environment.ProcessId.ToString();
		// 只有监听循环的异常分支才传入名称。它也可能最终成为 Canceled，
		// 所以必须在请求取消前记住来源，不能只凭 WhenAll 的状态推断是否正常。
		var stopGate = new object();
		bool stopping = false;
		string? failedListener = null;
		var cancelFinished = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
		void RequestStop(string? listener = null)
		{
			lock (stopGate)
			{
				failedListener ??= listener;
				if (stopping) return;
				stopping = true;
			}
			// Cancel 可能同步执行回调、恢复主循环或抛错。不要持锁或在这里写清理错误列表。
			Exception? error = null;
			try { cts.Cancel(); }
			catch (Exception ex) { error = ex; }
			finally { cancelFinished.TrySetResult(error); }
		}
		void OnCancel(object sender, ConsoleCancelEventArgs e)
		{
			e.Cancel = true;
			RequestStop();
		}
		bool PublishReady(string temp)
		{
			// 对外与目标停服命令的最后复核互斥，对内仍以 stopGate 与停止通知互斥。
			using var guard = LockStopMarker(root);
			if (File.Exists(stopPath) && ReadMarker(stopPath)?.Trim() == pid) return false;
			lock (stopGate)
			{
				if (stopping) return false;
				if (workers.Any(static task => task.IsCompleted))
					throw new IOException("本地服务在发布就绪前意外退出");
				File.Move(temp, readyPath, overwrite: true);
				return true;
			}
		}

		bool published = false;
		Exception? primaryFailure = null;
		List<Exception>? cleanupErrors = null;
		void RecordFailure(Exception error) => (cleanupErrors ??= new()).Add(error);
		void Finish(Action action)
		{
			try { action(); }
			catch (Exception error) { RecordFailure(error); }
		}
		Console.CancelKeyPress += OnCancel;
		try
		{
			using (LockStopMarker(root))
			{
				File.Delete(stopPath);
				WriteMarker(pidPath, pid);
				published = true;
			}
			var store = new CharStore(cfg, log, root);
			string script = Path.Combine(root, cfg.ChannelScriptPath);
			if (!File.Exists(script)) throw new FileNotFoundException("缺少频道表", script);
			var table = ChannelTable.Load(script, log, store.ActivitySwitches.Enabled(NeoDimensionCN.Event));
			if (table.Endpoints.Count == 0) throw new InvalidDataException("频道表无可用频道");
			var channel = Listen(cfg.ChannelPort, listeners);
			var bound = BindGamePorts(cfg, table, log, listeners);
			table = bound.Table;
			var games = bound.Games;
			table.SetBoundGamePorts(games.Select(l => ((IPEndPoint)l.LocalEndpoint).Port));
			var relay = Listen(cfg.RelayPort, listeners);
			log.Write($"freshroot starting backend={store.Backend} channels={table.Channels.Count} public={cfg.PublicAddress} ports={string.Join(",", listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Port))}");
			var pending = new AuthPending();
			var game = new GameServer(cfg, store, log, pending, table, new ChannelHandoff(log));
			var auth = new AuthHttpHost(store, log, pending);
			try { workers.Add(auth.RunAsync(cts.Token, () => RequestStop("登录"))); }
			catch
			{
				// 绑定后若同步日志等抛错，AcceptAsync 还没有接管该监听。
				auth.Stop();
				throw;
			}
			cts.Token.ThrowIfCancellationRequested();
			gm = new GmPipeHost(root, new GmApplication(store, game, log, root), log)
			{
				ProfileLogin = (pipe, payload) => SoloLogin.AuthorizeProfile(pipe, payload, store, pending)
			};
			gm.Start();
			workers.Add(new ChannelServer(cfg, table, log, _ => 0u).RunAsync(channel, cts.Token, () => RequestStop("频道")));
			workers.Add(game.RunRelayAsync(relay, cts.Token, () => RequestStop("中继")));
			foreach (var listener in games)
			{
				cts.Token.ThrowIfCancellationRequested();
				workers.Add(game.RunAsync(listener, cts.Token, () => RequestStop("游戏")));
			}
			// A completed placeholder would immediately stop the server via Task.WhenAny.
			if (GameServer.AuctionServicesEnabled)
				workers.Add(game.StartAuctionBot(cts.Token));
			else
				log.Write("auction-services closed items=0 consignment=0 bot=0");
			var serviceEnded = Task.WhenAny(workers);
			bool announced = false;
			while (!cts.IsCancellationRequested)
			{
				if (serviceEnded.IsCompleted || (!announced && workers.Any(static task => task.IsCompleted)))
				{
					await await serviceEnded;
					// 在循环判断之后发生正常取消时，监听任务也可以正常返回。
					if (cts.IsCancellationRequested) break;
					throw new IOException("本地服务意外退出");
				}
				if (File.Exists(stopPath) && ReadMarker(stopPath)?.Trim() == pid) break;
				if (!announced)
				{
					// 已在初始化期间取消、收到停服请求或已有任务退出时，不发布就绪。
					cts.Token.ThrowIfCancellationRequested();
					// 停服标记的读取可能阻塞。若期间已有任务结束，回到上方的原异常处理。
					if (serviceEnded.IsCompleted || workers.Any(static task => task.IsCompleted)) continue;
					if (!WriteMarker(readyPath, pid, PublishReady)) break;
					announced = true;
					log.Write("freshroot ready");
				}
				await Task.Delay(250, cts.Token);
			}
		}
		catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
		catch (Exception ex)
		{
			primaryFailure = ex;
			Finish(() => log.Write($"本机服务异常退出 {ex.GetType().Name} {ex.Message}"));
			throw;
		}
		finally
		{
			// 仍在 server.lock 内。单个标记或管理管道清理失败，不得跳过其余连接和写入收尾。
			Finish(() => File.Delete(readyPath));
			RequestStop();
			if (gm != null)
			{
				try { await gm.StopAsync(); }
				catch (Exception error) { RecordFailure(error); }
			}
			var allWorkers = Task.WhenAll(workers);
			try { await allWorkers; }
			catch (OperationCanceledException) when (allWorkers.IsCanceled && cts.IsCancellationRequested) { }
			catch (Exception error)
			{
				// 即使 await 抛出的是取消异常，也不能漏掉 Faulted 中的其它故障。
				if (allWorkers.Exception is { } faults)
					foreach (var fault in faults.InnerExceptions) RecordFailure(fault);
				else RecordFailure(error);
			}
			// Ctrl+C 可能抢先执行了 Cancel。等回调退出后再汇总、解除挂接并释放 CTS。
			if (await cancelFinished.Task is { } cancelError) RecordFailure(cancelError);
			if (failedListener != null && !allWorkers.IsFaulted)
				RecordFailure(new IOException($"{failedListener}监听报告异常退出。"));
			foreach (var listener in listeners) Finish(listener.Stop);
			if (published) Finish(() =>
			{
				using var markerGuard = LockStopMarker(root);
				Finish(() => File.Delete(stopPath));
				Finish(() => File.Delete(pidPath));
			});
			Finish(() => Console.CancelKeyPress -= OnCancel);
			if (cleanupErrors == null)
			{
				if (primaryFailure == null) log.Write("freshroot stopped");
			}
			else
			{
				// 控制台也可能失败。仅报告本批错误，防止二次异常盖住原错或重复遍历。
				foreach (var error in cleanupErrors.ToArray())
					if (!ReferenceEquals(error, primaryFailure))
						Finish(() => log.Write($"本机服务收尾失败 {error.GetType().Name} {error.Message}"));
			}
		}
		// 主流程已抛错时保留原异常。仅收尾失败也必须返回非零退出码。
		if (cleanupErrors != null) throw new AggregateException("本机服务未能完整收尾。", cleanupErrors);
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
		string readyPath = ReadyPath(root);
		// 上次异常退出可能残留同一 PID 的两份标记。只有已取锁且没有换机中断时可撤下旧就绪。
		if (File.Exists(readyPath))
		{
			using var guard = LockState(root);
			File.Delete(readyPath);
		}
		using var child = Process.Start(info);
		log.Write($"start spawned pid={child.Id}");
		string pidPath = PidPath(root), pid = child.Id.ToString();
		for (int i = 0; i < 200 && !child.HasExited; i++)
		{
			if (File.Exists(readyPath) && ReadMarker(readyPath)?.Trim() == pid &&
				ReadMarker(pidPath)?.Trim() == pid && ReadMarker(StopPath(root))?.Trim() != pid &&
				!child.HasExited) return 0;
			Thread.Sleep(100);
		}
		return 1;
	}

	private static int Stop(string root, FileLog log, int? expectedPid)
	{
		string path = PidPath(root);
		if (!int.TryParse(ReadMarker(path), out int pid) || pid <= 0 || pid == Environment.ProcessId ||
			(expectedPid.HasValue && pid != expectedPid.Value))
		{
			log.Write("未找到原本的服务进程，未提交停服请求。");
			return 1;
		}

		// 先绑定本次要等待的实例，再核对标记。手工 stop 沿用当前目录的 PID。
		using var target = Process.GetProcessById(pid);
		if (OperatingSystem.IsWindows()) _ = target.Handle;
		string owner = pid.ToString();
		string stopPath = StopPath(root);
		using (LockStopMarker(root))
		{
			if (ReadMarker(path)?.Trim() != owner || target.HasExited)
			{
				log.Write("服务进程已经退出或发生变化，未提交停服请求。");
				return 1;
			}
			WriteMarker(stopPath, owner);
		}
		// 启动器持有同一目标的句柄并核对最终退出。此分支只回执提交，避免 20 秒先于宿主超时。
		if (expectedPid.HasValue) return 0;
		bool Cleared(string markerPath)
		{
			// 新进程的有效标记不属于原目标，空文件或非法值不能当作已清理。
			string? value = ReadMarker(markerPath);
			return value == null || (int.TryParse(value, out int current) && current > 0 && current != pid);
		}
		// 手工 stop 不能只凭 server.pid 消失判成功。仍保持 200 次、每次最多 100 毫秒。
		for (int i = 0; i < 200; i++)
		{
			if (!target.WaitForExit(100)) continue;
			if (OperatingSystem.IsWindows() && target.ExitCode != 0)
			{
				log.Write($"服务进程异常退出，退出码为 {target.ExitCode}。");
				return 1;
			}
			if (!Cleared(path) || !Cleared(ReadyPath(root)) || !Cleared(stopPath))
			{
				log.Write("服务进程已退出，但原进程的标记仍在或标记内容无效。");
				return 1;
			}
			return 0;
		}
		log.Write("stop timeout, no process was force-killed");
		return 1;
	}

	private static int Status(string root, AppConfig cfg, FileLog log)
	{
		string path = PidPath(root);
		string? marker = ReadMarker(path);
		bool flag = false;
		if (int.TryParse(marker, out var result) && result > 0 && result != Environment.ProcessId)
		{
			try
			{
				using var process = Process.GetProcessById(result);
				flag = !process.HasExited;
			}
			catch
			{
				flag = false;
			}
		}
		bool flag2 = flag && ReadMarker(ReadyPath(root)) == marker &&
			ReadMarker(StopPath(root))?.Trim() != result.ToString();
		// 探测期间原实例已撤下标记或换了实例，不能再用前一个进程的存活结果。
		if (flag && ReadMarker(path) != marker) flag = flag2 = false;
		log.Write($"status alive={flag} ready={flag2} channelPort={cfg.ChannelPort} gamePort={cfg.GamePort} log={log.Path}");
		Console.WriteLine(JsonSerializer.Serialize(new
		{
			alive = flag,
			ready = flag2
		}));
		return (!flag) ? 1 : 0;
	}

	private static int Preflight(string root, AppConfig cfg, FileLog log)
	{
		int fails = 0;
		var store = new CharStore(cfg, log, root);
		var script = Path.Combine(root, cfg.ChannelScriptPath);
		var channelTable = ChannelTable.Load(script, log, store.ActivitySwitches.Enabled(NeoDimensionCN.Event));
		Check("config", ok: true, $"channel={cfg.ChannelPort} game={cfg.GamePort} public={cfg.PublicAddress}");
		Check("channel-script", File.Exists(script) && channelTable.Endpoints.Count > 0,
			$"channels={channelTable.Channels.Count} endpoints={channelTable.Endpoints.Count}");
		var fixedPorts = new[] { cfg.ChannelPort, cfg.RelayPort, AuthHttpHost.Port };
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
		Check("local-file", !store.PostgresUp, store.StateDir);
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
