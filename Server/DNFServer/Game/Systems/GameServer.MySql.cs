using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FreshRoot;

// Explicit MySQL login, roster and town view. The legacy packet builders
// consume a temporary projection; only migrated commands are durable.
public sealed partial class GameServer
{
	// Only one selected character can own the in-memory legacy packet view at a time.
	private readonly SemaphoreSlim _mySqlTownGate = new(1, 1);

	private async Task SendMySqlAsync(Stream stream, GameSession session, byte cls, ushort op, byte[] body,
		string what, CancellationToken cancellationToken = default)
	{
		await session.SendLock.WaitAsync(cancellationToken);
		try
		{
			ushort sequence = session.Seq++;
			byte[] frame = Wire.EncodeServer(cls, op, sequence, body);
			_log.LogOp("S2C", "game", op, body.Length, what + " seq=" + sequence);
			await stream.WriteAsync(frame, cancellationToken);
			await stream.FlushAsync(cancellationToken);
		}
		finally
		{
			session.SendLock.Release();
		}
	}

	private async Task<MySqlRosterSnapshot?> LoadAccessibleMySqlRosterAsync(
		GameSession session, StorageRuntime runtime, CancellationToken cancellationToken)
	{
		if (!session.Authed || string.IsNullOrEmpty(session.Account)
			|| !await runtime.CheckAccountAccessAsync(session.Account, cancellationToken))
			return null;
		return await runtime.LoadRosterAsync(session.Account, cancellationToken);
	}

	private async Task<MySqlRosterSnapshot?> SendMySqlRosterAsync(
		Stream stream, GameSession session, StorageRuntime runtime, List<int> wireIds,
		CancellationToken cancellationToken)
	{
		MySqlRosterSnapshot? snapshot = await LoadAccessibleMySqlRosterAsync(session, runtime, cancellationToken);
		if (snapshot == null)
			return null;
		await SendMySqlSnapshotAsync(stream, session, snapshot, runtime, wireIds, cancellationToken);
		session.Phase = "CharacterList";
		session.Selected = null;
		session.MySqlSession = null;
		session.MySqlSelectedCharacterId = 0;
		return snapshot;
	}

	private async Task SendMySqlSnapshotAsync(Stream stream, GameSession session, MySqlRosterSnapshot snapshot,
		StorageRuntime runtime, List<int> wireIds, CancellationToken cancellationToken)
	{
		await SendMySqlAsync(stream, session, 0, 2, Packets.RosterFromMySql(snapshot), "mysql-roster", cancellationToken);
		wireIds.Clear();
		foreach (MySqlCharacter character in snapshot.DisplayCharacters)
			wireIds.Add(character.CharacterId);
		// The roster screen opens the adventure-group creation dialog from N1363.
		// An account whose group has no name yet receives an empty name.
		string adventureName = string.IsNullOrEmpty(session.Account)
			? "" : await runtime.GetAdventureNameAsync(session.Account!, cancellationToken).ConfigureAwait(false);
		session.AdventureGroup = adventureName;
		await SendMySqlAsync(stream, session, 0, 1363, Packets.AdventureName(adventureName),
			"mysql-roster-adventure1363", cancellationToken);
	}

	private async Task HandleMySqlSessionAsync(Stream stream, GameSession session, string remote,
		StorageRuntime runtime, CancellationToken cancellationToken)
	{
		List<int> wireIds = new();
		byte[] header = new byte[Wire.ClientFrameHeaderSize];
		try
		{
			await SendMySqlAsync(stream, session, 1, 1,
				Packets.LoginBody(session.Peer, _cfg.PublicAddress, _cfg.RelayPort, LoginChannelType(session)),
				"mysql-login54-connect", cancellationToken);
			while (!cancellationToken.IsCancellationRequested)
			{
				byte[] frame = await Wire.ReadClientFrameBufferedAsync(stream, header, cancellationToken);
				(byte cls, ushort op, ushort sequence, byte[] body) = Wire.DecodeClient(frame);
				_ = sequence;
				_log.LogOp("C2S", "game", op, body.Length, "from=" + remote + " mode=mysql");
				if (session.MySqlSession != null)
				{
					// A selected MySQL character uses the existing gameplay packet
					// builders over the in-memory view seeded from MySQL. Exit and
					// roster return stay owned by the MySQL handlers below.
					switch (op)
					{
					case 3:
						if (await TryEndMySqlTownAsync(stream, session, runtime, 3, cancellationToken).ConfigureAwait(false))
							await SendMySqlAsync(stream, session, 1, 3, new byte[] { 1, 0, 0, 0, 0 }, "mysql-exit", cancellationToken);
						return;
					case 4:
					case 5:
					case 6:
					case 295:
						await SendMySqlAsync(stream, session, 1, op, Packets.Fail(20), "mysql-roster-already-selected", cancellationToken);
						break;
					case 7:
						await HandleMySqlReturnRosterAsync(stream, session, runtime, wireIds, cancellationToken);
						break;
					case 135:
						await SendMySqlAsync(stream, session, 1, 135, Packets.Fail(20), "mysql-rename-unavailable", cancellationToken);
						_log.Write("DIAG mysql-rename-unavailable");
						break;
					default:
						if (op == 16) SyncDungeonLog(session, entering: true);
						await DispatchClientFrameAsync(stream, session, remote, op, body);
						SyncDungeonLog(session);
						await CheckLoginWaitAsync(stream, session);
						await SyncTownPresenceAsync(session, op, body);
						await CompleteInitialTownAppearanceAsync(stream, session, op, body);
						break;
					}
					continue;
				}
				switch (op)
				{
				case 585:
					await HandleMySqlLoginReportAsync(stream, session, runtime, body, wireIds, cancellationToken);
					break;
				case 1:
					await HandleMySqlLoginAsync(stream, session, runtime, body, cancellationToken);
					if (!session.Authed)
						return;
					break;
				case 8:
					if (!session.Authed && !BindSolo(session, ipFallback: true))
					{
						await SendMySqlAsync(stream, session, 1, 8, Packets.Fail(1), "mysql-userinfo-unauth", cancellationToken);
						break;
					}
					if (await SendMySqlRosterAsync(stream, session, runtime, wireIds, cancellationToken) == null)
					{
						session.Authed = false;
						session.LoginRejected = true;
						await SendMySqlAsync(stream, session, 1, 8, Packets.Fail(1), "mysql-userinfo-denied", cancellationToken);
					}
					break;
				case 684:
					await HandleMySqlCharacterNameAsync(stream, session, runtime, body, cancellationToken);
					break;
				case 5:
					await HandleMySqlCreateCharacterAsync(stream, session, runtime, body, wireIds, cancellationToken);
					break;
				case 6:
					await HandleMySqlDeleteCharacterAsync(stream, session, runtime, body, wireIds, cancellationToken);
					break;
				case 295:
					await HandleMySqlMoveRosterAsync(stream, session, runtime, body, wireIds, cancellationToken);
					break;
				case 3:
					await SendMySqlAsync(stream, session, 1, 3, new byte[] { 1, 0, 0, 0, 0 }, "mysql-exit", cancellationToken);
					return;
				case 4:
					await HandleMySqlSelectAsync(stream, session, runtime, body, wireIds, cancellationToken);
					break;
				case 7:
					await HandleMySqlReturnRosterAsync(stream, session, runtime, wireIds, cancellationToken);
					break;
				case 1436:
				case 1430:
					await HandleMySqlAdventureNameAsync(stream, session, runtime, op, body, cancellationToken);
					break;
				case 1256:
				case 1270:
				case 1314:
				case 1929:
				case 1957:
				case 1959:
					break; // fire-and-forget client/report packets, same as the legacy loop
				case 35:
				case 623:
					HandleMySqlMovement(session, op, body);
					break;
				case 135:
					await SendMySqlAsync(stream, session, 1, 135, Packets.Fail(20), "mysql-rename-unavailable", cancellationToken);
					_log.Write("DIAG mysql-rename-unavailable");
					break;
				default:
					_log.Write("DIAG mysql-operation-unavailable op=" + op);
					if (cls == 1)
						await SendMySqlAsync(stream, session, 1, op, Packets.Fail(20), "mysql-operation-unavailable", cancellationToken);
					break;
				}
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
		}
		catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
		{
			_log.Write("DIAG mysql-session-closed " + ex.GetType().Name);
		}
		catch (InvalidDataException ex)
		{
			_log.Write("DIAG mysql-session-invalid " + ex.GetType().Name);
		}
		catch (MySqlIdentityException ex)
		{
			_log.Write("DIAG mysql-session-rejected code=" + ex.Code);
		}
		catch (Exception ex)
		{
			_log.Write("DIAG mysql-session-error " + ex.GetType().Name);
		}
		finally
		{
			if (session.MySqlSession != null)
			{
				try { await SaveMySqlExitAsync(session, runtime, CancellationToken.None).ConfigureAwait(false); }
				catch (Exception ex) { _log.Write("DIAG mysql-disconnect-save-failed " + ex.GetType().Name); }
				EndMySqlTownView(session);
			}
			session.Stream = null;
		}
	}

	// C31 has already passed the existing eligibility checks. Only 3145 has
	// been verified here; item loans, faction choices and pet binding need more domains.
	private async Task<bool> AcceptMySqlEntryQuestAsync(GameSession session)
	{
		if (session.MySqlSession is not {} selected || session.Selected?.Id != selected.Character.CharacterId
			|| session.Account != selected.Character.AccountId || _storageRuntime == null) return false;
		try
		{
			session.MySqlSession = await _storageRuntime.AcceptEntryQuestAsync(selected).ConfigureAwait(false);
			return true;
		}
		catch (MySqlDomainException ex)
		{
			_log.Write("DIAG mysql-entry-quest-rejected code=" + ex.Code);
			return false;
		}
	}

	private async Task<CharRow> PersistMySqlEntryQuestClearAsync(GameSession s, SirocoQuestChain.Layout route)
	{
		if (_storageRuntime == null || s.MySqlSession is not {} selected || !CurrentPlayer(s)
			|| s.Phase != "Dungeon" || s.DungeonId != route.Dungeon || s.MapId != route.Target
			|| s.ActiveDungeonRoute != route || !s.KilledByMap.ContainsKey(s.MapId)) return null;
		try
		{
			s.MySqlSession = await _storageRuntime.MarkEntryQuestRoomClearedAsync(selected).ConfigureAwait(false);
			return _store.SetWisdomReady(s.Selected, StorageRuntime.EntryQuestId, true)
				?? throw new InvalidDataException("Committed entry quest progress could not be projected.");
		}
		catch (MySqlDomainException ex)
		{
			_log.Write("DIAG mysql-entry-clear-rejected code=" + ex.Code);
			return null;
		}
	}

	private async Task HandleMySqlEntryHandInAsync(Stream stream, GameSession s, ushort choice)
	{
		const ushort quest = StorageRuntime.EntryQuestId;
		var before = s.Selected;
		if (_storageRuntime == null || s.MySqlSession is not {} selected || !CurrentPlayer(s)
			|| !StorageRuntime.EntryQuestReady(selected.B2))
		{
			await SendAsync(stream,s,1,34,Packets.Fail(7),"mysql-entry-not-ready34");
			return;
		}
		var basis = CharStore.MySqlEntryHandInBasis(before, selected.B2);
		var plan = _store.PlanEntryQuestHandIn(basis, choice, out int missing);
		if (plan == null)
		{
			await SendAsync(stream,s,1,34,Packets.Fail(7),"mysql-entry-handin-rejected34");
			if (missing > 0) await ActivityFeedbackAsync(stream,s,$"装备栏还差 {missing} 格。任务进度已保留。");
			return;
		}
		try
		{
			s.MySqlSession = await _storageRuntime.HandInEntryQuestAsync(selected, basis, plan).ConfigureAwait(false);
		}
		catch (MySqlDomainException ex)
		{
			_log.Write("DIAG mysql-entry-handin-rejected code=" + ex.Code);
			await SendAsync(stream,s,1,34,Packets.Fail(7),"mysql-entry-handin-rejected34");
			return;
		}
		var row = _store.PublishMySqlPlannedView(before, plan.Row)
			?? throw new InvalidDataException("Committed entry quest hand-in could not be projected.");
		ApplyTicketRow(s, row);
		uint exp = basis.Level >= 100 ? 0 : plan.Experience;
		if (exp > 0) await SendAsync(stream,s,0,37,Packets.ExpBody((byte)row.Level, CharStore.GetExp(row),
			(ushort)AvailableSp(s,row.Level),DuelWinPointGain(s,row)),"mysql-entry-exp37");
		if (row.Level != before.Level || row.Level != basis.Level) await SendLevelUpSkillsAsync(stream,s);
		var ack = new List<byte> { 1 };
		Wire.PutU16(ack,quest);
		ack.Add(0);
		Wire.PutU32(ack,exp);
		ack.AddRange(new byte[3]);
		await SendAsync(stream,s,1,34,ack.ToArray(),"mysql-entry-handin34");
		await SendQuestInventoryChangesAsync(stream,s,before,row);
		await SendQuestSnapshotAsync(stream,s,row,Packets.ActiveQuestList(QuestCatalog.EffectiveAccepted(row,s.AcceptedQuests),row),
			"mysql-entry-handin561","mysql-entry-handin342");
		await SendAsync(stream,s,0,21,Packets.QuestList(row.Level,QuestCatalog.Available(row,Activities)),"mysql-entry-next21");
	}

	private async Task HandleMySqlGiveUpQuestAsync(Stream stream, GameSession session, uint questId)
	{
		var selected = session.MySqlSession;
		if (selected == null || _storageRuntime == null || session.Selected == null
			|| session.Selected.Id != selected.Character.CharacterId
			|| session.Account != selected.Character.AccountId
			|| questId != StorageRuntime.EntryQuestId || EpicQuests.CannotAbandon(questId))
		{
			_log.Write("DIAG mysql-giveup-rejected reason=unsupported");
			await SendMySqlAsync(stream, session, 1, 32, Packets.Fail(7), "mysql-giveup-rejected").ConfigureAwait(false);
			return;
		}
		try
		{
			session.MySqlSession = await _storageRuntime.AbandonEntryQuestAsync(selected).ConfigureAwait(false);
		}
		catch (MySqlDomainException ex)
		{
			_log.Write("DIAG mysql-giveup-rejected code=" + ex.Code);
			await SendMySqlAsync(stream, session, 1, 32, Packets.Fail(7), "mysql-giveup-rejected").ConfigureAwait(false);
			return;
		}
		CharRow row = _store.AbandonRegularQuest(session.Selected, questId)
			?? _store.ApplyMySqlQuestSnapshot(session.Selected, session.MySqlSession.B2);
		if (row == null)
		{
			// The durable abandon succeeded. The view could not reflect it;
			// do not publish a success packet over stale state. Never retry the commit.
			_log.Write("DIAG mysql-giveup-view-stale");
			await SendMySqlAsync(stream, session, 1, 32, Packets.Fail(20), "mysql-giveup-stale-view")
				.ConfigureAwait(false);
			return;
		}
		ApplyTicketRow(session, row);
		session.PendingStoryWalk = null;
		_log.Write("DIAG mysql-giveup-committed quest=" + questId);
		await SendMySqlAsync(stream, session, 1, 32, Packets.GiveupQuestAck(questId), "mysql-giveup-ack32")
			.ConfigureAwait(false);
		await SendMySqlAsync(stream, session, 0, 345, new byte[20], "mysql-giveup-zero345").ConfigureAwait(false);
		await SendQuestSnapshotAsync(stream, session, session.Selected, Packets.ActiveQuestList(
			QuestCatalog.EffectiveAccepted(session.Selected, session.AcceptedQuests), session.Selected),
			"mysql-giveup-active561", "mysql-giveup-snapshot342").ConfigureAwait(false);
		await SendMySqlAsync(stream, session, 0, 21, Packets.QuestList(session.Selected.Level,
			QuestCatalog.Available(session.Selected, Activities)), "mysql-giveup-list21").ConfigureAwait(false);
	}

	private async Task SaveMySqlExitAsync(GameSession session, StorageRuntime runtime, CancellationToken cancellationToken)
	{
		if (session.MySqlSession is not {} snapshot || session.Selected is not {} row
			|| row.Id != snapshot.Character.CharacterId || row.Id != session.MySqlSelectedCharacterId
			|| row.AccountId != snapshot.Character.AccountId || session.Account != row.AccountId)
			throw new MySqlDomainException("exit_session_invalid", "The selected character does not match the session.");
		TownResume? confirmed = null;
		if (CanUseTownResume(session, session.Town))
		{
			int stage = AccelerationRoadStage(session, row);
			var current = new TownResume(session.Town, session.Area, session.X, session.Y, session.Dir);
			if (session.Phase == "Town" && current.Allowed(row, stage)) confirmed = current;
			else if (TownResume.Read(row) is {} last && CanUseTownResume(session, last.Town) && last.Allowed(row, stage))
				confirmed = last;
		}
		// 1) Flush the write-through pump so every view mutation is durable.
		await runtime.FlushSessionWritesAsync(session.Account!, session.MySqlSelectedCharacterId, cancellationToken)
			.ConfigureAwait(false);
		// 2) Position and the public-town document keep their revision-fenced path.
		await runtime.SaveCharacterExitAsync(snapshot.B2, session.Town, session.Area, session.X, session.Y,
			confirmed, cancellationToken).ConfigureAwait(false);
		// 3) Mirror the final view into the structured domains and delete the
		//    session_state document (cleanup required by the storage direction).
		await runtime.ReconcileSessionExitAsync(snapshot, row, CharStore.GetCera(row),
			_store.MySqlViewAccountCargoSnapshot(session.Account!), cancellationToken).ConfigureAwait(false);
	}

	private async Task<bool> TryEndMySqlTownAsync(Stream stream, GameSession session, StorageRuntime runtime,
		ushort op, CancellationToken cancellationToken)
	{
		bool retain = false;
		try
		{
			await SaveMySqlExitAsync(session, runtime, cancellationToken).ConfigureAwait(false);
			return true;
		}
		catch (MySqlDomainException ex)
		{
			_log.Write("DIAG mysql-exit-rejected op=" + op + " code=" + ex.Code);
			await SendMySqlAsync(stream, session, 1, op, Packets.Fail(20), "mysql-exit-rejected", cancellationToken);
			retain = op == 7;
			return false;
		}
		finally
		{
			// Never retry an uncertain commit from the connection's disconnect handler.
			if (!retain) EndMySqlTownView(session);
		}
	}

	private void EndMySqlTownView(GameSession session)
	{
		if (session.MySqlSession == null) return;
		try { UnregisterOnline(session); }
		catch (Exception ex) { _log.Write("DIAG mysql-town-unregister-failed " + ex.GetType().Name + " " + ex.Message); }
		_store.EndMySqlSessionView();
		session.MySqlSession = null;
		session.MySqlSelectedCharacterId = 0;
		session.Selected = null;
		session.EntryQuestSyncPending = false;
		session.ChannelEntryAreaPending = false;
		session.KnownTownActors.Clear();
		try { _mySqlTownGate.Release(); }
		catch (SemaphoreFullException) { }
	}

	private async Task HandleMySqlAdventureNameAsync(Stream stream, GameSession session, StorageRuntime runtime,
		ushort op, byte[] body, CancellationToken cancellationToken)
	{
		var pending = session.PendingAdventureName;
		session.PendingAdventureName = null;
		int size = body.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(body) : -1;
		if (!session.Authed || string.IsNullOrEmpty(session.Account) || size != body.Length - 4 ||
			!TryDecodeClientName(body, 4, size, 16, out string name))
		{
			await SendMySqlAsync(stream, session, 1, op, Packets.Fail(20), "mysql-adventure-invalid", cancellationToken);
			return;
		}
		bool confirm = op == 1430 && pending is { } previous &&
			previous.Account == session.Account && previous.Name == name;
		if (op == 1430 && !confirm)
		{
			string current = await runtime.GetAdventureNameAsync(session.Account!, cancellationToken).ConfigureAwait(false);
			if (!string.Equals(current, name, StringComparison.Ordinal))
			{
				await SendMySqlAsync(stream, session, 1, op, Packets.Fail(20), "mysql-adventure-recheck1430", cancellationToken);
				return;
			}
		}
		if (op == 1436)
		{
			if (!await runtime.IsAdventureNameAvailableAsync(session.Account!, name, cancellationToken).ConfigureAwait(false))
			{
				await SendMySqlAsync(stream, session, 1, op, Packets.Fail(20), "mysql-adventure-unavailable", cancellationToken);
				return;
			}
			session.PendingAdventureName = (session.Account!, name);
			await SendMySqlAsync(stream, session, 1, op, Packets.Ack(body[..(size + 4)]), "mysql-adventure-check1436", cancellationToken);
			return;
		}
		if (!await runtime.RegisterAdventureNameAsync(session.Account!, name, cancellationToken).ConfigureAwait(false))
		{
			await SendMySqlAsync(stream, session, 1, op, Packets.Fail(20), "mysql-adventure-unavailable", cancellationToken);
			return;
		}
		session.AdventureGroup = name;
		_log.Write("DIAG mysql-adventure-registered");
		await SendMySqlAsync(stream, session, 1, op, Packets.Ack(body[..(size + 4)]), "mysql-adventure-echo1430", cancellationToken);
	}

	private async Task HandleMySqlLoginReportAsync(Stream stream, GameSession session, StorageRuntime runtime,
		byte[] body, List<int> wireIds, CancellationToken cancellationToken)
	{
		if (session.Account != null || session.LoginRejected)
			return;
		string mac = body.Length >= 20 ? AuthPending.NormalizeMac(Encoding.ASCII.GetString(body, 8, 12)) : "";
		_log.Write("DIAG op585 login-report");
		if ((body.Length != 8 && body.Length < 20) || !BindSolo(session, mac))
		{
			session.LoginRejected = true;
			await SendMySqlAsync(stream, session, 1, 8, Packets.Fail(1), "mysql-userinfo-unauth", cancellationToken);
			return;
		}
		if (await SendMySqlRosterAsync(stream, session, runtime, wireIds, cancellationToken) == null)
		{
			session.Authed = false;
			session.LoginRejected = true;
			await SendMySqlAsync(stream, session, 1, 8, Packets.Fail(1), "mysql-userinfo-denied", cancellationToken);
		}
	}

	private async Task HandleMySqlLoginAsync(Stream stream, GameSession session, StorageRuntime runtime, byte[] body, CancellationToken cancellationToken)
	{
		LoginRequest request;
		try
		{
			request = LoginRequest.Parse(body);
		}
		catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
		{
			await SendMySqlAsync(stream, session, 1, 1, Packets.Fail(1), "mysql-login-parse", cancellationToken);
			return;
		}
		if ((!session.Authed && !BindSolo(session, requested: request.MidText))
			|| !string.Equals(session.Account, request.MidText, StringComparison.Ordinal)
			|| !await runtime.CheckAccountAccessAsync(session.Account!, cancellationToken))
		{
			session.Authed = false;
			session.LoginRejected = true;
			await SendMySqlAsync(stream, session, 1, 1, Packets.Fail(1), "mysql-login-unconfirmed", cancellationToken);
			_log.Write("DIAG mysql-login-rejected requested=present");
			return;
		}
		await SendMySqlAsync(stream, session, 1, 1,
			Packets.LoginBody(session.Peer, _cfg.PublicAddress, _cfg.RelayPort, LoginChannelType(session)),
			"mysql-login54-mid", cancellationToken);
	}

	private async Task HandleMySqlCharacterNameAsync(Stream stream, GameSession session, StorageRuntime runtime,
		byte[] body, CancellationToken cancellationToken)
	{
		int size = body.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(body) : -1;
		if (!session.Authed || string.IsNullOrEmpty(session.Account)
			|| !TryDecodeClientName(body, 4, size, CharacterNameBytes, out string name))
		{
			await SendMySqlAsync(stream, session, 1, 684, Packets.Fail(1), "mysql-name-invalid", cancellationToken);
			return;
		}
		if (!await runtime.CheckAccountAccessAsync(session.Account, cancellationToken))
		{
			await SendMySqlAsync(stream, session, 1, 684, Packets.Fail(1), "mysql-name-account-denied", cancellationToken);
			return;
		}
		bool available = await runtime.IsCharacterNameAvailableAsync(name, cancellationToken);
		await SendMySqlAsync(stream, session, 1, 684, available ? Packets.Ack() : Packets.Fail(1),
			available ? "mysql-name-available" : "mysql-name-taken", cancellationToken);
	}

	private async Task HandleMySqlCreateCharacterAsync(Stream stream, GameSession session, StorageRuntime runtime,
		byte[] body, List<int> wireIds, CancellationToken cancellationToken)
	{
		MySqlRosterSnapshot? before = await LoadAccessibleMySqlRosterAsync(session, runtime, cancellationToken);
		if (before == null)
		{
			await SendMySqlAsync(stream, session, 1, 5, Packets.Fail(1), "mysql-create-unauth", cancellationToken);
			return;
		}
		if (body.Length < 9 || body[0] > 15)
		{
			await SendMySqlAsync(stream, session, 1, 5, Packets.Fail(20), "mysql-create-short", cancellationToken);
			return;
		}
		int job = body[0];
		HashSet<int> occupied = before.Characters.Select(c => c.SlotIndex).ToHashSet();
		int slot = Enumerable.Range(0, before.Roster.Capacity).FirstOrDefault(i => !occupied.Contains(i), -1);
		if (slot < 0)
		{
			await SendMySqlAsync(stream, session, 1, 5, Packets.Fail(20), "mysql-create-full", cancellationToken);
			return;
		}
		int offset = 1;
		uint nameLength = Wire.ReadU32(body, ref offset);
		if (nameLength > int.MaxValue || nameLength > (uint)(body.Length - offset - 4)
			|| !TryDecodeClientName(body, offset, (int)nameLength, CharacterNameBytes, out string name))
		{
			await SendMySqlAsync(stream, session, 1, 5, Packets.Fail(20), "mysql-create-name", cancellationToken);
			return;
		}
		offset += (int)nameLength;
		byte grow;
		try
		{
			grow = CharStore.ReadCreationBranch(body.AsSpan(offset));
		}
		catch (InvalidDataException)
		{
			_log.Write("DIAG character-create-options job=" + job + " options=" + Convert.ToHexString(body.AsSpan(offset)));
			await SendMySqlAsync(stream, session, 1, 5, Packets.Fail(20), "mysql-create-options", cancellationToken);
			return;
		}
		grow = CharStore.NormalizeCareer(job, grow);
		if (!SkillBranches.HasBranch(job, grow))
		{
			await SendMySqlAsync(stream, session, 1, 5, Packets.Fail(20), "mysql-create-branch", cancellationToken);
			return;
		}
		_log.Write("DIAG character-create-decoded job=" + job + " grow=" + grow + " slot=" + slot + " mode=mysql");
		MySqlCharacter created;
		try
		{
			created = await runtime.CreateCharacterAsync(session.Account!, name, job, slot, grow, cancellationToken);
		}
		catch (MySqlDomainException ex)
		{
			_log.Write("DIAG mysql-create-rejected code=" + ex.Code);
			await SendMySqlAsync(stream, session, 1, 5, Packets.Fail(20), "mysql-create-rejected", cancellationToken);
			return;
		}
		MySqlRosterSnapshot? after = await LoadAccessibleMySqlRosterAsync(session, runtime, cancellationToken);
		int createdIndex = after == null ? -1 : after.DisplayCharacters
			.Select(character => character.CharacterId).ToList().IndexOf(created.CharacterId);
		if (after == null || createdIndex < 0)
		{
			await SendMySqlAsync(stream, session, 1, 5, Packets.Fail(1), "mysql-create-roster-missing", cancellationToken);
			return;
		}
		var ack = new List<byte> { 1 };
		Wire.PutU16(ack, (ushort)createdIndex);
		byte[] encodedName = Encoding.GetEncoding(54936).GetBytes(created.Name);
		Wire.PutU32(ack, (uint)encodedName.Length);
		ack.AddRange(encodedName);
		await SendMySqlAsync(stream, session, 1, 5, ack.ToArray(), "mysql-create-ack", cancellationToken);
		await SendMySqlSnapshotAsync(stream, session, after, runtime, wireIds, cancellationToken);
	}

	private async Task HandleMySqlDeleteCharacterAsync(Stream stream, GameSession session, StorageRuntime runtime,
		byte[] body, List<int> wireIds, CancellationToken cancellationToken)
	{
		if (!session.Authed || string.IsNullOrEmpty(session.Account))
		{
			await SendMySqlAsync(stream, session, 1, 6, Packets.Fail(1), "mysql-delete-unauth", cancellationToken);
			return;
		}
		int offset = 2;
		uint nameLength = body.Length >= offset + 4 ? Wire.ReadU32(body, ref offset) : 0;
		string name = nameLength > 0 && nameLength <= int.MaxValue && nameLength <= (uint)(body.Length - offset)
			? Encoding.GetEncoding(54936).GetString(body, offset, (int)nameLength) : "";
		int? deletedId = null;
		try
		{
			if (!string.IsNullOrEmpty(name) && await _mySqlTownGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
			{
				try { deletedId = await runtime.DeleteCharacterAsync(session.Account, name, cancellationToken); }
				finally { _mySqlTownGate.Release(); }
			}
		}
		catch (MySqlIdentityException ex)
		{
			_log.Write("DIAG mysql-delete-rejected code=" + ex.Code);
		}
		if (deletedId.HasValue)
		{
			var ack = new List<byte> { 1 };
			Wire.PutU16(ack, (ushort)deletedId.Value);
			await SendMySqlAsync(stream, session, 1, 6, ack.ToArray(), "mysql-delete-ack", cancellationToken);
		}
		else
		{
			await SendMySqlAsync(stream, session, 1, 6, Packets.Fail(20), "mysql-delete-rejected", cancellationToken);
		}
		if (await SendMySqlRosterAsync(stream, session, runtime, wireIds, cancellationToken) == null)
			await SendMySqlAsync(stream, session, 1, 6, Packets.Fail(1), "mysql-delete-roster-denied", cancellationToken);
	}

	private async Task HandleMySqlMoveRosterAsync(Stream stream, GameSession session, StorageRuntime runtime,
		byte[] body, List<int> wireIds, CancellationToken cancellationToken)
	{
		bool savedOrder = false;
		MySqlRosterSnapshot? snapshot = await LoadAccessibleMySqlRosterAsync(session, runtime, cancellationToken);
		if (snapshot != null && TryBuildMySqlRosterOrder(snapshot, wireIds, body,
				out List<int> ordinary, out Dictionary<int, int> favorites))
		{
			try
			{
				savedOrder = await runtime.SaveRosterOrderAsync(
					session.Account!, snapshot.Order?.Revision ?? 0, ordinary, favorites, cancellationToken);
			}
			catch (MySqlIdentityException ex)
			{
				_log.Write("DIAG mysql-roster-move-rejected code=" + ex.Code);
			}
		}
		await SendMySqlAsync(stream, session, 1, 295, savedOrder ? Packets.Ack() : Packets.Fail(19),
			savedOrder ? "mysql-roster-move-ack" : "mysql-roster-move-rejected", cancellationToken);
		if (!savedOrder && snapshot != null)
			await SendMySqlRosterAsync(stream, session, runtime, wireIds, cancellationToken);
	}

	private async Task HandleMySqlSelectAsync(Stream stream, GameSession session, StorageRuntime runtime,
		byte[] body, List<int> wireIds, CancellationToken cancellationToken)
	{
		if (!session.Authed || string.IsNullOrEmpty(session.Account) || session.Phase != "CharacterList"
			|| session.MySqlSession != null || body.Length < 2 || body.Length > 12)
		{
			await SendMySqlAsync(stream, session, 1, 4, Packets.Fail(session.Authed ? (byte)20 : (byte)1),
				"mysql-select-invalid", cancellationToken);
			return;
		}
		int index = BinaryPrimitives.ReadUInt16LittleEndian(body);
		if (index < 0 || index >= wireIds.Count)
		{
			await SendMySqlAsync(stream, session, 1, 4, Packets.Fail(20), "mysql-select-index", cancellationToken);
			return;
		}
		int characterId = wireIds[index];
		// Reserve the single view before login-day/reward side effects, not after.
		if (!await _mySqlTownGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
		{
			_log.Write("DIAG mysql-select-busy character=" + characterId);
			await SendMySqlAsync(stream, session, 1, 4, Packets.Fail(20), "mysql-select-busy", cancellationToken);
			return;
		}
		try
		{
			MySqlSessionSnapshot snapshot = await runtime.SelectCharacterAsync(session.Account, characterId,
				DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
			MySqlRosterSnapshot roster = await runtime.LoadRosterAsync(session.Account!, cancellationToken).ConfigureAwait(false);
			MySqlAccountAssetSnapshot assets = await runtime.LoadAccountAssetsAsync(session.Account!, cancellationToken)
				.ConfigureAwait(false);
			(string? ledger, string? profile, string? cubes, string? cargo) = await runtime.LoadAccountSessionDocsAsync(
				session.Account!, cancellationToken).ConfigureAwait(false);
			string? sessionState = await runtime.LoadSessionStateAsync(session.Account!, characterId, cancellationToken)
				.ConfigureAwait(false);
			var documents = new MySqlSessionDocuments(sessionState, ledger, profile, cubes, cargo);
			runtime.TrackSessionAccount(characterId, session.Account!);
			_store.SetMySqlStateSink(runtime);
			CharRow selectedRow = _store.BeginMySqlSessionView(session.Account!, roster, snapshot, assets, documents);
			session.MySqlSession = snapshot;
			session.MySqlSelectedCharacterId = characterId;
			session.Selected = selectedRow;
			session.Roster = _store.ListCharacters(session.Account!);
			session.AcceptedQuests = CharStore.GetAcceptedQuests(selectedRow);
			session.Perks = SoloPerks.Read(_store.StateDir);
			session.AdventureGroup = snapshot.AdventureGroup.Name ?? "";
			session.AdventureOwner = selectedRow.Id;
			// Normal lobby entry starts in Seria's room, matching the legacy
			// select handler; B2's 38/0 placeholder is not a spawn point.
			SetChannelEntryTown(session);
			session.ChannelEntryAreaPending = false;
			session.Phase = "Selected";
			session.BackpackInitSent = false;
			session.TownAvatarRefreshPending = false;
			session.EntryQuestSyncPending = false;
			session.InLoginRoom = session.Town == 38 && session.Area == 1 && LoginChannelType(session) == 22;
			RegisterOnline(session);
			byte[] ack = BuildMySqlSelectAck(snapshot, (uint)session.Town, session.Perks);
			await SendAsync(stream, session, 1, 4, ack, "mysql-select-ack4");
			await SelectBurstAsync(stream, session);
			session.Phase = "Town";
			session.BackpackInitSent = false;
			session.TownAvatarRefreshPending = false;
			await TownBurstAsync(stream, session, entering: true);
			await SendAsync(stream, session, 0, 1, ChannelOp1For(session), "channel-reconnect-ready");
			session.EntryQuestSyncPending = true;
			_log.Write("DIAG mysql-select-committed character=" + characterId + " name=" + snapshot.Character.Name
				+ " town=" + session.Town + "/" + session.Area + " xy=" + session.X + "," + session.Y);
		}
		catch (MySqlDomainException ex) when (session.MySqlSession == null)
		{
			_mySqlTownGate.Release();
			_log.Write("DIAG mysql-select-rejected character=" + characterId + " code=" + ex.Code);
			await SendMySqlAsync(stream, session, 1, 4, Packets.Fail(20), "mysql-select-rejected", cancellationToken);
		}
		catch
		{
			if (session.MySqlSession != null) EndMySqlTownView(session);
			else _mySqlTownGate.Release();
			throw;
		}
	}

	private async Task HandleMySqlReturnRosterAsync(Stream stream, GameSession session, StorageRuntime runtime,
		List<int> wireIds, CancellationToken cancellationToken)
	{
		if (!session.Authed || string.IsNullOrEmpty(session.Account) || session.MySqlSession == null)
		{
			await SendMySqlAsync(stream, session, 1, 7, Packets.Fail(session.Authed ? (byte)20 : (byte)1),
				"mysql-return-invalid", cancellationToken);
			return;
		}
		if (!await TryEndMySqlTownAsync(stream, session, runtime, 7, cancellationToken).ConfigureAwait(false)) return;
		session.Phase = "CharacterList";
		var roster = await LoadAccessibleMySqlRosterAsync(session, runtime, cancellationToken);
		if (roster == null)
		{
			session.Authed = false;
			wireIds.Clear();
			await SendMySqlAsync(stream, session, 1, 7, Packets.Fail(1), "mysql-return-roster-denied", cancellationToken);
			return;
		}
		await SendMySqlAsync(stream, session, 1, 7, Packets.AckU32(0), "mysql-return-ack7", cancellationToken);
		await SendMySqlSnapshotAsync(stream, session, roster, runtime, wireIds, cancellationToken);
	}

	private void HandleMySqlMovement(GameSession session, ushort op, byte[] body)
	{
		if (session.MySqlSession == null)
			return;
		if (op == 35 && body.Length >= 7)
		{
			int x = BinaryPrimitives.ReadUInt16LittleEndian(body);
			int y = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(2));
			byte dir = body[4];
			if (x > short.MaxValue || y > short.MaxValue)
				return;
			session.X = x;
			session.Y = y;
			session.Dir = dir;
			session.MySqlLastMoveTick = Environment.TickCount;
		}
		else if (op == 623 && body.Length >= 13)
		{
			uint town = BinaryPrimitives.ReadUInt32LittleEndian(body);
			uint area = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4));
			int x = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(8));
			int y = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(10));
			if (town > int.MaxValue || area > int.MaxValue || x > short.MaxValue || y > short.MaxValue)
				return;
			session.Town = town;
			session.Area = area;
			session.X = x;
			session.Y = y;
			session.MySqlLastMoveTick = Environment.TickCount;
		}
	}

	private static byte[] BuildMySqlSelectAck(MySqlSessionSnapshot snapshot, uint town, SoloPerks perks)
	{
		byte[] template = S100LogBytes.SelectAck246.ToArray();
		if (template.Length != 246 || template[17] != 1 || BitConverter.ToUInt32(template, 211) != 0)
			throw new InvalidDataException("Unexpected select template");
		long created = new DateTimeOffset(snapshot.Character.CreatedAtUtc).ToUnixTimeSeconds();
		if (created > 0)
		{
			uint stamp = unchecked((uint)created);
			template[5] = (byte)stamp;
			template[6] = (byte)(stamp >> 8);
			template[7] = (byte)(stamp >> 16);
			template[8] = (byte)(stamp >> 24);
		}
		ushort characterId = checked((ushort)snapshot.Character.CharacterId);
		template[9] = (byte)characterId;
		template[10] = (byte)(characterId >> 8);
		int used = Math.Max(0, snapshot.Fatigue.FatigueLimit - snapshot.Fatigue.Fatigue);
		template[11] = (byte)used;
		template[12] = (byte)(used >> 8);
		template[13] = (byte)snapshot.Fatigue.FatigueLimit;
		template[14] = (byte)(snapshot.Fatigue.FatigueLimit >> 8);
		template[215] = (byte)town;
		template[216] = (byte)(town >> 8);
		template[217] = (byte)(town >> 16);
		template[218] = (byte)(town >> 24);
		var packet = new List<byte>(template.AsSpan(0, 219).ToArray());
		packet.Add(0);
		packet.Add(0);
		Wire.PutU16(packet, 0);
		Wire.PutU16(packet, 0);
		packet.Add(snapshot.B2.State.TutorialFinished ? (byte)1 : (byte)0);
		Wire.PutU16(packet, 0);
		packet.Add(0);
		packet.Add(0);
		// Same perk rows as the legacy select ACK (PC-room tier + black diamond).
		return SelectPerks(packet.ToArray(), perks);
	}

	// In-process regression hook used by the MySQL selftest. It drives the same
	// select burst and representative town-entry frames as a real client, then
	// returns to roster and checks that the temporary view was released.
	internal async Task<string> MySqlTownEntrySelfTestAsync(Stream stream, GameSession session, StorageRuntime runtime,
		string account, int characterId, CancellationToken cancellationToken = default)
	{
		List<int> ids = new();
		session.Stream = stream;
		session.Peer = 1;
		session.GamePort = 0;
		session.Account = account;
		session.Authed = true;
		session.Phase = "CharacterList";
		await SendMySqlRosterAsync(stream, session, runtime, ids, cancellationToken).ConfigureAwait(false);
		int index = ids.IndexOf(characterId);
		if (index < 0) throw new InvalidOperationException("selftest character is missing from its roster");
		using var rejected = new MemoryStream();
		await _mySqlTownGate.WaitAsync(cancellationToken);
		try
		{
			ushort seq = session.Seq;
			await HandleMySqlSelectAsync(rejected, session, runtime, BitConverter.GetBytes((ushort)index), ids, cancellationToken);
			if (!rejected.ToArray().SequenceEqual(Wire.EncodeServer(1, 4, seq, Packets.Fail(20)))
				|| await MySqlB6Repository.LoadAdventureGroupAsync(runtime.Factory, account, cancellationToken) != null)
				throw new InvalidOperationException("busy select must reject before recording the first login day");
		}
		finally { _mySqlTownGate.Release(); }
		byte[] groupName = Encoding.GetEncoding(54936).GetBytes("TestGroup");
		byte[] nameBody = new byte[4 + groupName.Length];
		BinaryPrimitives.WriteInt32LittleEndian(nameBody, groupName.Length);
		groupName.CopyTo(nameBody, 4);
		await HandleMySqlAdventureNameAsync(stream, session, runtime, 1436, nameBody, cancellationToken)
			.ConfigureAwait(false);
		await HandleMySqlAdventureNameAsync(stream, session, runtime, 1430, nameBody, cancellationToken)
			.ConfigureAwait(false);
		if (!string.Equals(await runtime.GetAdventureNameAsync(account, cancellationToken).ConfigureAwait(false),
			"TestGroup", StringComparison.Ordinal))
			throw new InvalidOperationException("selftest adventure name was not persisted");
		await HandleMySqlSelectAsync(stream, session, runtime, BitConverter.GetBytes((ushort)index), ids, cancellationToken)
			.ConfigureAwait(false);
		if (session.MySqlSession == null || session.Selected == null || session.Phase != "Town")
			throw new InvalidOperationException("selftest select did not publish a town session");
		long selectBytes = stream.Length;
		async Task Frame(ushort op, byte[] body)
		{
			await DispatchClientFrameAsync(stream, session, "selftest", op, body).ConfigureAwait(false);
			await SyncTownPresenceAsync(session, op, body).ConfigureAwait(false);
			await CompleteInitialTownAppearanceAsync(stream, session, op, body).ConfigureAwait(false);
		}
		var beforeQuest = session.MySqlSession;
		await Frame(31, new byte[] { 0x1F, 0x00, 0x49, 0x0C }).ConfigureAwait(false);
		var afterQuest = await MySqlB2Repository.LoadCharacterStateAsync(runtime.Factory, account, characterId, cancellationToken);
		if (afterQuest.Quests.Count(q => q.QuestState == "accepted" && q.QuestId == 3145) != 1
			|| afterQuest.State.Revision != beforeQuest.B2.State.Revision + 1 || session.MySqlSession.B2.State != afterQuest.State)
			throw new InvalidOperationException("entry quest was not committed before leaving town");
		var replay = await runtime.AcceptEntryQuestAsync(session.MySqlSession, cancellationToken);
		if (replay.B2.State != afterQuest.State) throw new InvalidOperationException("quest replay changed the revision");
		await Frame(32, new byte[] { 0x00, 0x00, 0x49, 0x0C }).ConfigureAwait(false);
		var afterAbandon = await MySqlB2Repository.LoadCharacterStateAsync(
			runtime.Factory, account, characterId, cancellationToken);
		if (afterAbandon.Quests.Any(q => q.QuestState == "accepted" && q.QuestId == 3145)
			|| afterAbandon.State.Revision != afterQuest.State.Revision + 1
			|| session.MySqlSession.B2.State != afterAbandon.State
			|| session.AcceptedQuests.Contains(3145u))
			throw new InvalidOperationException("entry quest abandon was not persisted before success");
		await Frame(31, new byte[] { 0x1F, 0x00, 0x49, 0x0C }).ConfigureAwait(false);
		afterQuest = await MySqlB2Repository.LoadCharacterStateAsync(
			runtime.Factory, account, characterId, cancellationToken);
		if (afterQuest.Quests.Count(q => q.QuestState == "accepted" && q.QuestId == 3145) != 1
			|| afterQuest.State.Revision != afterAbandon.State.Revision + 1
			|| session.MySqlSession.B2.State != afterQuest.State)
			throw new InvalidOperationException("entry quest could not be accepted again after abandon");
		await Frame(143, new byte[] { 0x00, 0x24, 0x00, 0x00, 0x00, 0x01 }).ConfigureAwait(false);
		await Frame(143, [1, 3, 0, 0, 0, 1]).ConfigureAwait(false);
		if (!StorageRuntime.ProjectAccountTutorialFlags(session.MySqlSession.AccountTutorialFlags).SequenceEqual(new byte[] {3})
			|| _store.GetAccountTutorialFlags(account).Length != 0)
			throw new InvalidOperationException("account guide did not publish from the committed MySQL snapshot alone");
		await Frame(1256, new byte[] { 0x25, 0, 0, 0, 0, 0, 0, 0, 0xA8, 0xDC, 0x14, 0, 0, 3, 0, 0, 0, 1, 0, 0, 0 })
			.ConfigureAwait(false);
		await Frame(433, new byte[] { 0x06, 1, 2, 3, 4, 5, 6 }).ConfigureAwait(false);
		await Frame(140, new byte[] { 0, 0, 0, 0 }).ConfigureAwait(false);
		await Frame(120, Array.Empty<byte>()).ConfigureAwait(false);
		await MySqlTutorialRewardsSelfTestAsync(stream, session, runtime, cancellationToken);
		long townBytes = stream.Length;
		string beforeReturn = session.Phase;
		var selected = session.MySqlSession;
		session.MySqlSession = beforeQuest;
		rejected.SetLength(0);
		ushort returnSeq = session.Seq;
		await HandleMySqlReturnRosterAsync(rejected, session, runtime, ids, cancellationToken).ConfigureAwait(false);
		if (!rejected.ToArray().SequenceEqual(Wire.EncodeServer(1, 7, returnSeq, Packets.Fail(20)))
			|| session.Phase != beforeReturn || !_store.MySqlViewActive || session.Selected?.Id != characterId)
			throw new InvalidOperationException("failed exit must not acknowledge success or release the view");
		session.MySqlSession = selected;
		await HandleMySqlReturnRosterAsync(stream, session, runtime, ids, cancellationToken).ConfigureAwait(false);
		if (session.MySqlSession != null || session.Selected != null || session.Phase != "CharacterList" || _store.MySqlViewActive)
			throw new InvalidOperationException("selftest roster return left the MySQL town view active");
		// A new connection must build its quest list from MySQL, not from the released view.
		using var reconnect = new MemoryStream();
		var next = new GameSession { Account = account, Authed = true, Peer = 2, Stream = reconnect };
		await SendMySqlRosterAsync(reconnect, next, runtime, ids, cancellationToken);
		await HandleMySqlSelectAsync(reconnect, next, runtime, BitConverter.GetBytes(checked((ushort)ids.IndexOf(characterId))),
			ids, cancellationToken);
		if (next.MySqlSession == null || next.AcceptedQuests.Count(q => q == 3145) != 1)
			throw new InvalidOperationException("reselect did not restore the accepted entry quest");
		if (!StorageRuntime.ProjectAccountTutorialFlags(next.MySqlSession.AccountTutorialFlags).SequenceEqual(new byte[] {3}))
			throw new InvalidOperationException("reselect did not restore the durable account guide");
		AssertMySqlTutorialRewardsReselected(next);
		var potion = next.MySqlSession.B3.Items.Single(i => i.ItemId == StorageRuntime.TutorialPotionItem);
		byte[] use = new byte[15];
		BinaryPrimitives.WriteUInt16LittleEndian(use, (ushort)potion.SlotIndex);
		BinaryPrimitives.WriteUInt32LittleEndian(use.AsSpan(3), 1);
		BinaryPrimitives.WriteUInt32LittleEndian(use.AsSpan(7), potion.ItemId);
		await DispatchClientFrameAsync(reconnect,next,"selftest",44,use);
		var consumed = await runtime.LoadSessionSnapshotAsync(account,characterId,cancellationToken:cancellationToken);
		if (consumed.B3.Items.Any(i => i.InstanceId == potion.InstanceId) ||
			CharStore.GetInventory(next.Selected).Any(i => i.ItemId == potion.ItemId) ||
			!StorageRuntime.TutorialPotionSeen(consumed.B2.Documents))
			throw new InvalidOperationException("tutorial potion use did not debit durably or erased its receipt");
		var tutorialBefore = next.MySqlSession.B2.State;
		if (!await MarkTutorialFinished(next).ConfigureAwait(false) || next.Selected == null
			|| !CharStore.IsTutorialFinished(next.Selected))
			throw new InvalidOperationException("tutorial completion was not reflected in the session");
		var tutorialAfter = await MySqlB2Repository.LoadCharacterStateAsync(
			runtime.Factory, account, characterId, cancellationToken);
		if (!tutorialAfter.State.TutorialFinished
			|| tutorialAfter.State.Revision != tutorialBefore.Revision + 1
			|| next.MySqlSession.B2.State != tutorialAfter.State)
			throw new InvalidOperationException("tutorial completion was not committed before publishing");
		if (!await MarkTutorialFinished(next).ConfigureAwait(false)
			|| next.MySqlSession.B2.State != tutorialAfter.State)
			throw new InvalidOperationException("tutorial completion replay changed the durable state");
		next.MySqlSession = beforeQuest;
		ushort exitSeq = next.Seq;
		rejected.SetLength(0);
		if (await TryEndMySqlTownAsync(rejected, next, runtime, 3, cancellationToken) || _store.MySqlViewActive
			|| next.MySqlSession != null || !rejected.ToArray().SequenceEqual(Wire.EncodeServer(1, 3, exitSeq, Packets.Fail(20))))
			throw new InvalidOperationException("failed C3 must reject and release the town view");
		await MySqlEntryHandInSelfTestAsync(runtime, account, characterId, ids, cancellationToken);
		return "selectBytes=" + selectBytes + " townBytes=" + townBytes + " totalBytes=" + stream.Length;
	}

	private async Task MySqlEntryHandInSelfTestAsync(StorageRuntime runtime, string account, int id,
		List<int> ids, CancellationToken ct)
	{
		using var stream = new MemoryStream();
		var s = new GameSession { Account = account, Authed = true, Peer = 3, Stream = stream };
		async Task Select()
		{
			await SendMySqlRosterAsync(stream,s,runtime,ids,ct);
			await HandleMySqlSelectAsync(stream,s,runtime,BitConverter.GetBytes(checked((ushort)ids.IndexOf(id))),ids,ct);
			if (s.MySqlSession == null) throw new InvalidOperationException("entry hand-in test selection failed");
		}
		await Select();
		var start = s.MySqlSession;
		var route = SirocoQuestChain.ForQuest(StorageRuntime.EntryQuestId)
			?? throw new InvalidOperationException("entry quest layout missing");
		byte[] body = [34, 0, 0x49, 0x0c];
		await DispatchClientFrameAsync(stream,s,"selftest",34,body);
		if (s.MySqlSession != start) throw new InvalidOperationException("unproven hand-in changed state");
		s.ActiveDungeonRoute = route;
		s.DungeonId = route.Dungeon;
		s.Phase = "Dungeon";
		s.MapId = route.Target;
		await RecordStoryRoomAsync(stream,s,route);
		if (StorageRuntime.EntryQuestReady(s.MySqlSession.B2)) throw new InvalidOperationException("empty room evidence credited 3145");
		s.KilledByMap[route.Target] = Packets.BaseRoomMonsters(route.Target).Select(m => (uint)m.Item1).ToHashSet();
		await RecordStoryRoomAsync(stream,s,route);
		if (!StorageRuntime.EntryQuestReady(s.MySqlSession.B2)) throw new InvalidOperationException("verified 3145 room clear did not persist");
		var stale = System.Text.Json.Nodes.JsonNode.Parse(s.Selected.StateJson)!.AsObject();
		stale["tutorial_finished"] = false;
		stale["watched_cutscenes"] = new System.Text.Json.Nodes.JsonArray(36);
		stale["accepted_quests"] = new System.Text.Json.Nodes.JsonArray();
		stale["completed_quests"] = new System.Text.Json.Nodes.JsonArray(StorageRuntime.EntryQuestId);
		stale["wisdom_map_ready"] = new System.Text.Json.Nodes.JsonObject { ["42"] = true };
		s.Phase = "Town";
		await HandleMySqlReturnRosterAsync(stream,s,runtime,ids,ct);
		await using (var uow = await runtime.Lease.BeginUnitOfWorkAsync(ct))
		{
			await MySqlB2Repository.UpsertCharacterDocumentForcedAsync(uow,account,id,StorageRuntime.SessionStateDocumentKey,
				1,new System.Text.Json.Nodes.JsonObject { ["state"] = stale }.ToJsonString(),ct);
			await uow.CommitAsync(ct);
		}
		await Select();
		if (!StorageRuntime.EntryQuestReady(s.MySqlSession.B2)
			|| CharStore.QuestRemaining(s.Selected,StorageRuntime.EntryQuestId) != 0
			|| !s.AcceptedQuests.Contains((uint)StorageRuntime.EntryQuestId)
			|| CharStore.GetCompletedQuests(s.Selected).Contains((uint)StorageRuntime.EntryQuestId)
			|| !CharStore.IsTutorialFinished(s.Selected) || !CharStore.GetWatchedCutscenes(s.Selected).Contains((byte)38)
			|| !CharStore.GetWatchedCutscenes(s.Selected).Contains((byte)36)
			|| System.Text.Json.Nodes.JsonNode.Parse(s.Selected.StateJson)?["wisdom_map_ready"]?["42"]?.GetValue<bool>() != true)
			throw new InvalidOperationException("stale session document overrode native tutorial/quest data or lost unrelated progress");
		var pending = s.MySqlSession;
		var basis = CharStore.MySqlEntryHandInBasis(s.Selected,pending.B2);
		var planned = _store.PlanEntryQuestHandIn(basis,ushort.MaxValue,out _)
			?? throw new InvalidOperationException("entry quest fixture reward could not be planned");
		int slot = CharStore.GetInventory(planned.Row).Single(i => i.ItemId == 10165055).Slot;
		// Force a real late B3 conflict after quest/growth writes are staged.
		MySqlItemInstance blocker;
		await using (var uow = await runtime.Lease.BeginUnitOfWorkAsync(ct))
		{
			blocker = await MySqlB3Repository.AddCharacterItemAsync(uow,account,id,"inventory",slot,8474,cancellationToken:ct);
			await uow.CommitAsync(ct);
		}
		await DispatchClientFrameAsync(stream,s,"selftest",34,body);
		var failed = await runtime.LoadSessionSnapshotAsync(account,id,cancellationToken:ct);
		if (s.MySqlSession != pending || failed.B2.State != pending.B2.State || failed.B2.Growth != pending.B2.Growth
			|| !StorageRuntime.EntryQuestReady(failed.B2) || !failed.B2.Quests.SequenceEqual(pending.B2.Quests)
			|| failed.B3.Items.Any(i => i.ItemId == 10165055))
			throw new InvalidOperationException("entry hand-in did not roll back on a late bag conflict");
		await using (var uow = await runtime.Lease.BeginUnitOfWorkAsync(ct))
		{
			await MySqlB3Repository.RemoveCharacterItemAsync(uow,account,id,blocker.InstanceId,blocker.Revision,ct);
			await uow.CommitAsync(ct);
		}
		await DispatchClientFrameAsync(stream,s,"selftest",34,body);
		var done = s.MySqlSession;
		if (!done.B2.Quests.Any(q => q.QuestState == "completed" && q.QuestId == StorageRuntime.EntryQuestId)
			|| StorageRuntime.EntryQuestReady(done.B2) || done.B2.Growth.Exp <= start.B2.Growth.Exp
			|| !done.B3.Items.Any(i => i.Container == "inventory" && i.ItemId == 10165055 && i.Quantity == 1))
			throw new InvalidOperationException("entry quest hand-in did not publish the committed reward");
		await DispatchClientFrameAsync(stream,s,"selftest",34,body);
		if (s.MySqlSession != done) throw new InvalidOperationException("entry quest duplicate changed durable state");
		await HandleMySqlReturnRosterAsync(stream,s,runtime,ids,ct);
		await Select();
		if (s.MySqlSession.B2.Growth.Exp != done.B2.Growth.Exp || s.Selected.Level != done.Character.Level
			|| !CharStore.GetCompletedQuests(s.Selected).Contains((uint)StorageRuntime.EntryQuestId)
			|| CharStore.GetInventory(s.Selected).Where(i => i.ItemId == 10165055).Sum(i => i.Count) != 1)
			throw new InvalidOperationException("entry hand-in rewards did not round-trip through a new view");
		await HandleMySqlReturnRosterAsync(stream,s,runtime,ids,ct);
	}

	private static bool TryBuildMySqlRosterOrder(MySqlRosterSnapshot snapshot, IReadOnlyList<int> wire,
		ReadOnlySpan<byte> body, out List<int> ordinary, out Dictionary<int, int> favorites)
	{
		ordinary = new List<int>();
		favorites = new Dictionary<int, int>();
		if (snapshot == null || wire == null || body.Length is not (11 or 12) || body[0] > 1
			|| body.Length != 12 - body[0] || (body[0] == 0 && body[1] > 1))
			return false;
		bool swap = body[0] == 1;
		bool before = !swap && body[1] != 0;
		ReadOnlySpan<byte> ends = body[^10..];
		if (ends[0] > 1 || ends[5] > 1)
			return false;
		bool fromFavorites = ends[0] != 0;
		bool toFavorites = ends[5] != 0;
		int source = BinaryPrimitives.ReadInt32LittleEndian(ends[1..]);
		int target = BinaryPrimitives.ReadInt32LittleEndian(ends[6..]);
		int slots = snapshot.Roster.Capacity;
		if ((fromFavorites && (source < 1 || source > slots)) || (toFavorites && (target < 1 || target > slots)))
			return false;
		IReadOnlyList<MySqlCharacter> live = snapshot.DisplayCharacters;
		if (live.Count == 0 || live.Count != wire.Count)
			return false;
		HashSet<int> liveIds = live.Select(c => c.CharacterId).ToHashSet();
		if (!liveIds.SetEquals(wire))
			return false;
		Dictionary<int, int> fav = (snapshot.Order?.Favorites ?? new Dictionary<int, int>())
			.Where(pair => liveIds.Contains(pair.Value))
			.ToDictionary(pair => pair.Key, pair => pair.Value);
		List<int> normal = live.Select(c => c.CharacterId)
			.Where(id => !fav.ContainsValue(id)).ToList();
		int NormalAt(int key) => (uint)key < (uint)wire.Count && normal.Contains(wire[key]) ? wire[key] : -1;
		int moving = fromFavorites ? fav.GetValueOrDefault(source, -1) : NormalAt(source);
		int targetId = toFavorites ? fav.GetValueOrDefault(target, -1) : NormalAt(target);
		if (moving < 0 || moving == targetId)
			return false;
		if (swap)
		{
			if (targetId < 0)
				return false;
			int i = normal.IndexOf(moving), j = normal.IndexOf(targetId);
			if (fromFavorites) fav[source] = targetId; else normal[i] = targetId;
			if (toFavorites) fav[target] = moving; else normal[j] = moving;
		}
		else
		{
			if (toFavorites && targetId >= 0)
				return false;
			if (!toFavorites && targetId < 0 && !(fromFavorites && normal.Count == 0 && target == 0))
				return false;
			if (fromFavorites) fav.Remove(source); else normal.Remove(moving);
			if (toFavorites) fav[target] = moving;
			else normal.Insert(targetId < 0 ? 0 : normal.IndexOf(targetId) + (before ? 0 : 1), moving);
		}
		if (normal.Count + fav.Count != live.Count
			|| normal.Concat(fav.Values).Distinct().Count() != live.Count)
			return false;
		ordinary.AddRange(normal);
		foreach (KeyValuePair<int, int> pair in fav)
			favorites[pair.Key] = pair.Value;
		return true;
	}
}
