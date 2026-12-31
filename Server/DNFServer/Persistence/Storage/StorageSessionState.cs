#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

// MySQL write-through for the in-memory legacy session view. Gameplay handlers
// still mutate the CharStore view synchronously, but every committed character
// state and every account-scoped session document (adventure ledger, adventure
// profile, shared cube balances) is enqueued here and persisted to MySQL
// documents as soon as possible. Exit and roster return flush this queue and
// then reconcile the structured domains (B2/B3/B6) before the view is dropped,
// and the session_state document is deleted so a clean exit leaves no stale
// view data behind. A crash therefore resumes from the last write-through.
internal sealed partial class StorageRuntime
{
	internal const string SessionStateDocumentKey = "session_state";
	internal const string AdventureLedgerDocumentKey = "adventure_ledger";
	internal const string AdventureProfileDocumentKey = "adventure_profile";
	internal const string AccountCubesDocumentKey = "account_cubes";
	internal const string AccountCargoDocumentKey = "account_cargo";
	private const int SessionStateFormatVersion = 1;
	private static readonly TimeSpan SessionStateWriteDelay = TimeSpan.FromSeconds(1);

	private sealed record PendingCharacterState(string StateJson, int Level);
	private sealed record PendingAccountDoc(string DocKey, string BodyJson);

	private readonly object _sessionWriteGate = new();
	private readonly Dictionary<int, PendingCharacterState> _pendingCharacterStates = new();
	private readonly Dictionary<string, List<PendingAccountDoc>> _pendingAccountDocs = new();
	private readonly Dictionary<string, List<(string Flag, bool Enabled)>> _pendingAccountFlags = new();
	private Task? _sessionWritePump;

	// Called from CharStore commit paths. Never blocks the gameplay thread.
	public void EnqueueSessionState(string account, int characterId, string stateJson, int level)
	{
		if (string.IsNullOrEmpty(account) || characterId <= 0 || string.IsNullOrEmpty(stateJson)) return;
		lock (_sessionWriteGate)
		{
			_sessionStateAccounts[characterId] = account;
			_pendingCharacterStates[characterId] = new PendingCharacterState(stateJson, level);
			EnsurePumpStartedLocked();
			Monitor.PulseAll(_sessionWriteGate);
		}
	}

	public void EnqueueAccountDocument(string account, string docKey, string bodyJson)
	{
		if (string.IsNullOrEmpty(account) || string.IsNullOrEmpty(docKey) || string.IsNullOrEmpty(bodyJson)) return;
		lock (_sessionWriteGate)
		{
			List<PendingAccountDoc> docs = _pendingAccountDocs.TryGetValue(account, out var list)
				? list : _pendingAccountDocs[account] = new List<PendingAccountDoc>();
			int index = docs.FindIndex(d => d.DocKey == docKey);
			if (index >= 0) docs[index] = new PendingAccountDoc(docKey, bodyJson);
			else docs.Add(new PendingAccountDoc(docKey, bodyJson));
			EnsurePumpStartedLocked();
			Monitor.PulseAll(_sessionWriteGate);
		}
	}

	public void EnqueueAccountFlag(string account, string flagKey, bool enabled)
	{
		if (string.IsNullOrEmpty(account) || string.IsNullOrEmpty(flagKey)) return;
		lock (_sessionWriteGate)
		{
			List<(string, bool)> flags = _pendingAccountFlags.TryGetValue(account, out var list)
				? list : _pendingAccountFlags[account] = new List<(string, bool)>();
			flags.Add((flagKey, enabled));
			EnsurePumpStartedLocked();
			Monitor.PulseAll(_sessionWriteGate);
		}
	}

	// Synchronously persists everything queued for this account/character.
	// Used before the exit reconcile so the reconcile sees the final state.
	public async Task FlushSessionWritesAsync(string account, int characterId, CancellationToken cancellationToken = default)
	{
		List<PendingAccountDoc>? docs;
		List<(string, bool)>? flags;
		PendingCharacterState? state;
		Dictionary<int, PendingCharacterState> states;
		lock (_sessionWriteGate)
		{
			_pendingAccountDocs.Remove(account, out docs);
			_pendingAccountFlags.Remove(account, out flags);
			states = new Dictionary<int, PendingCharacterState>();
			foreach (var (id, pending) in _pendingCharacterStates)
			{
				states[id] = pending;
				_pendingCharacterStates.Remove(id);
			}
			state = states.TryGetValue(characterId, out var found) ? found : null;
		}
		if (state != null)
			await SaveSessionStateDocumentAsync(account, characterId, state.StateJson, state.Level, cancellationToken)
				.ConfigureAwait(false);
		foreach ((string flagKey, bool enabled) in flags ?? new List<(string, bool)>())
			await SaveAccountFlagAsync(account, flagKey, enabled, cancellationToken).ConfigureAwait(false);
		foreach (var (docKey, bodyJson) in docs ?? new List<PendingAccountDoc>())
			await SaveAccountSessionDocumentAsync(account, docKey, bodyJson, cancellationToken).ConfigureAwait(false);
	}

	private void EnsurePumpStartedLocked()
	{
		if (_sessionWritePump != null) return;
		_sessionWritePump = Task.Run(SessionWritePumpAsync);
	}

	private async Task SessionWritePumpAsync()
	{
		while (true)
		{
			List<(string Account, int CharacterId)> characters;
			List<(string Account, string DocKey, string Body)> docs;
			List<(string Account, string Flag, bool Enabled)> flags;
			lock (_sessionWriteGate)
			{
				if (_pendingCharacterStates.Count == 0 && _pendingAccountDocs.Count == 0 && _pendingAccountFlags.Count == 0)
				{
					// Keep the pump alive; exit flush writes synchronously.
					Monitor.Wait(_sessionWriteGate, SessionStateWriteDelay);
					if (_pendingCharacterStates.Count == 0 && _pendingAccountDocs.Count == 0 && _pendingAccountFlags.Count == 0)
						continue;
				}
				characters = new List<(string, int)>();
				foreach (var (id, pending) in _pendingCharacterStates)
				{
					if (_sessionStateAccounts.TryGetValue(id, out string? owner) && !string.IsNullOrEmpty(owner))
						characters.Add((owner, id));
				}
				docs = new List<(string, string, string)>();
				foreach (var (account, list) in _pendingAccountDocs)
					foreach (var doc in list)
						docs.Add((account, doc.DocKey, doc.BodyJson));
				_pendingAccountDocs.Clear();
				flags = new List<(string, string, bool)>();
				foreach (var (account, list) in _pendingAccountFlags)
					foreach (var (flag, enabled) in list)
						flags.Add((account, flag, enabled));
				_pendingAccountFlags.Clear();
			}
			foreach ((string account, int characterId) in characters)
			{
				PendingCharacterState? pending;
				lock (_sessionWriteGate)
				{
					if (!_pendingCharacterStates.TryGetValue(characterId, out pending)) continue;
					_pendingCharacterStates.Remove(characterId);
					_sessionStateAccounts[characterId] = account;
					if (_sessionEndedCharacters.Contains(characterId)) continue;
				}
				try
				{
					await SaveSessionStateDocumentAsync(account, characterId, pending.StateJson, pending.Level,
						CancellationToken.None).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					LogSessionWriteFailure("state", account, characterId, ex);
				}
			}
			foreach ((string account, string docKey, string body) in docs)
			{
				try
				{
					await SaveAccountSessionDocumentAsync(account, docKey, body, CancellationToken.None).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					LogSessionWriteFailure(docKey, account, 0, ex);
				}
			}
			foreach ((string account, string flag, bool enabled) in flags)
			{
				try
				{
					await SaveAccountFlagAsync(account, flag, enabled, CancellationToken.None).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					LogSessionWriteFailure("flag:" + flag, account, 0, ex);
				}
			}
		}
	}

	private readonly Dictionary<int, string> _sessionStateAccounts = new();
	// Characters whose session ended: the reconcile already mirrored and
	// deleted their session_state document, so a straggler pump write must
	// not resurrect it over the reconciled rows.
	private readonly HashSet<int> _sessionEndedCharacters = new();

	internal void MarkSessionEnded(int characterId)
	{
		lock (_sessionWriteGate)
			_sessionEndedCharacters.Add(characterId);
	}

	internal void MarkSessionResumed(int characterId)
	{
		lock (_sessionWriteGate)
			_sessionEndedCharacters.Remove(characterId);
	}

	private void LogSessionWriteFailure(string what, string account, int characterId, Exception ex)
		=> Log?.Write("DIAG mysql-session-write-failed what=" + what + " account=" + account
			+ " character=" + characterId + " " + ex.GetType().Name + " " + ex.Message);

	public async Task<string?> LoadSessionStateAsync(string account, int characterId, CancellationToken cancellationToken = default)
	{
		MarkSessionResumed(characterId);
		var document = await MySqlB2Repository.LoadDocumentAsync(Factory, account, characterId,
			SessionStateDocumentKey, cancellationToken).ConfigureAwait(false);
		if (document == null || document.FormatVersion != SessionStateFormatVersion) return null;
		try
		{
			if (JsonNode.Parse(document.BodyJson) is not JsonObject body ||
				body["state"] is not JsonObject state) return null;
			return state.ToJsonString();
		}
		catch (JsonException)
		{
			return null;
		}
	}

	public async Task<(string? Ledger, string? Profile, string? Cubes, string? Cargo)> LoadAccountSessionDocsAsync(
		string account, CancellationToken cancellationToken = default)
	{
		string? ledger = null, profile = null, cubes = null, cargo = null;
		foreach (string docKey in new[]
		{
			AdventureLedgerDocumentKey, AdventureProfileDocumentKey, AccountCubesDocumentKey, AccountCargoDocumentKey
		})
		{
			var document = await MySqlB2Repository.LoadAccountDocumentAsync(Factory, account, docKey, cancellationToken)
				.ConfigureAwait(false);
			string? body = document?.BodyJson;
			if (string.IsNullOrWhiteSpace(body)) continue;
			if (docKey == AdventureLedgerDocumentKey) ledger = body;
			else if (docKey == AdventureProfileDocumentKey) profile = body;
			else if (docKey == AccountCubesDocumentKey) cubes = body;
			else cargo = body;
		}
		return (ledger, profile, cubes, cargo);
	}

	private async Task SaveSessionStateDocumentAsync(string account, int characterId, string stateJson, int level,
		CancellationToken cancellationToken)
	{
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.LockAccountRowAsync(uow, account, cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.LockCharacterRowAsync(uow, characterId, cancellationToken).ConfigureAwait(false);
		await using var stream = new System.IO.MemoryStream();
		await using (var writer = new Utf8JsonWriter(stream))
		{
			writer.WriteStartObject();
			writer.WriteNumber("level", level);
			writer.WritePropertyName("state");
			JsonNode.Parse(stateJson)!.WriteTo(writer);
			writer.WriteEndObject();
		}
		string body = System.Text.Encoding.UTF8.GetString(stream.ToArray());
		// Overwrite unconditionally: the write-through always reflects the
		// newest committed view, never a competing writer.
		await MySqlB2Repository.UpsertCharacterDocumentForcedAsync(uow, account, characterId,
			SessionStateDocumentKey, SessionStateFormatVersion, body, cancellationToken).ConfigureAwait(false);
		await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
	}

	private Task SaveAccountSessionDocumentAsync(string account, string docKey, string bodyJson,
		CancellationToken cancellationToken)
		=> SaveAccountSessionDocumentCoreAsync(account, docKey, bodyJson, cancellationToken);

	private async Task SaveAccountSessionDocumentCoreAsync(string account, string docKey, string bodyJson,
		CancellationToken cancellationToken)
	{
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.UpsertAccountDocumentForcedAsync(uow, account, docKey, SessionStateFormatVersion,
			bodyJson, cancellationToken).ConfigureAwait(false);
		await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
	}

	private async Task SaveAccountFlagAsync(string account, string flagKey, bool enabled, CancellationToken cancellationToken)
	{
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		await MySqlB6Repository.SetAccountTutorialFlagAsync(uow, account, flagKey, enabled, cancellationToken)
			.ConfigureAwait(false);
		await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
	}

	public async Task DeleteSessionStateAsync(string account, int characterId, CancellationToken cancellationToken = default)
	{
		await using MySqlUnitOfWork uow = await Lease.BeginUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.LockAccountRowAsync(uow, account, cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.LockCharacterRowAsync(uow, characterId, cancellationToken).ConfigureAwait(false);
		await MySqlB2Repository.DeleteCharacterDocumentAsync(uow, characterId, SessionStateDocumentKey, cancellationToken)
			.ConfigureAwait(false);
		await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
	}

	internal void TrackSessionAccount(int characterId, string account)
	{
		lock (_sessionWriteGate)
			_sessionStateAccounts[characterId] = account;
	}
}

