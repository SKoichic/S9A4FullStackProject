using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed class GmApplication
{
	private readonly CharStore _store;

	private readonly GameServer _game;

	private readonly FileLog _log;

	private readonly string _root;
	private readonly StorageRuntime? _storage;

	public GmApplication(CharStore store, GameServer game, FileLog log, string root)
		: this(store, game, log, root, storage: null)
	{
	}

	internal GmApplication(CharStore store, GameServer game, FileLog log, string root, StorageRuntime? storage)
	{
		_store = store;
		_game = game;
		_log = log;
		_root = root;
		_storage = storage;
	}

	public Task<object?> Dispatch(string operation, JsonElement payload)
	{
		// B1 only exposes storage status to GM. Every gameplay/GM mutation
		// belongs to a later Storage batch and must not touch the dormant
		// local-file CharStore or bypass its fenced MySQL write boundary.
		if (_storage != null)
		{
			if (operation == "status") return StatusMySqlAsync();
			throw new InvalidDataException("GM 操作 " + operation + " 尚未迁移到 Storage；MySQL B1 仅开放 status。");
		}
        // 启动器的页面确认绑定服务、角色身份和本次选角。旧工具继续收到原有的数据结构。
        if (payload.ValueKind==JsonValueKind.Object && payload.TryGetProperty("expectedRole",out _))
            return DispatchTargeted(operation,payload);
        return DispatchOperation(operation,payload);
    }

    private async Task<object?> DispatchTargeted(string operation,JsonElement payload)
    {
        int characterId=operation=="test-clear-room-now"?payload.GetProperty("charId").GetInt32():RequireCharacterId(payload);
        string roleToken=_game.CheckGmTarget(RequireCharacter(characterId),payload);
        var result=await DispatchOperation(operation,payload);
        return new {characterId,roleToken,result};
    }

    private Task<object?> DispatchOperation(string operation,JsonElement payload)
    {
        // 只有明确请求全服规则时才允许 0。其余控制项仍须指定有效角色。
        if (operation is ("gm-panel" or "gm-panel-edit") &&
            payload.TryGetProperty("panel",out var panel) && panel.GetString()=="rates" &&
            payload.TryGetProperty("characterId",out var target) && target.TryGetInt32(out int globalId) && globalId==0)
        {
            if (operation=="gm-panel") return Task.FromResult<object?>(GameServer.GmGlobalRates(payload,false));
            return _game.EditGmCharacterAsync(0,operation,payload,
                () => Task.FromResult<object?>(GameServer.GmGlobalRates(payload,true)));
        }
        if (operation is "mail" or "fatigue" or "gold" or "cera" or "level" or "quest-dungeons" or
            "quest-complete" or "quest-uncomplete" or "quest-level" or "gm-undo" or
            "gm-count-set" or "gm-gear-set" or "gm-panel-edit")
            return _game.EditGmCharacterAsync(RequireCharacterId(payload),operation,payload,
                () => DispatchCore(operation,payload));
        return DispatchCore(operation,payload);
    }

    private async Task<object?> DispatchCore(string operation, JsonElement payload)
    {
		switch (operation)
		{
		case "events-status":
            return _game.Activities.Read();
        case "events-update":
        {
            var revision=payload.GetProperty("revision").GetInt64();
            var master=payload.GetProperty("masterEnabled").GetBoolean();
            var current=_game.Activities.Read();
            var changes=payload.GetProperty("changes").EnumerateArray().Select(e=>{
                var id=e.GetProperty("id").GetUInt16();
                var existing=current.Events.FirstOrDefault(x=>x.Id==id);
                return new ActivityControl.Entry(id,e.GetProperty("name").GetString() ?? "",e.GetProperty("enabled").GetBoolean(),
                    ReadEventDate(e,"startUtc",existing?.StartUtc),ReadEventDate(e,"endUtc",existing?.EndUtc));
            }).ToArray();
            var result=_game.Activities.Update(revision,master,changes);
            _log.Write($"GM events-update revision={result.Revision} master={result.MasterEnabled} configured={result.Events.Length}");
            return result;
        }
        case "status":
			return Status();
		case "test-clear-room-now":
            if(!payload.TryGetProperty("developer",out var dev)||dev.ValueKind!=JsonValueKind.True)
                throw new InvalidDataException("仅允许明确确认的开发调试操作。");
            return await _game.TestClearRoomNowAsync(payload.GetProperty("charId").GetInt32());
		case "characters":
            if (payload.ValueKind==JsonValueKind.Object && payload.TryGetProperty("includeTarget",out var include)
                && include.ValueKind==JsonValueKind.True) return await _game.GmTargetsAsync();
			return Characters();
		case "gm-panel":
        case "gm-panel-edit":
            return await _game.GmPanelAsync(RequireCharacter(RequireCharacterId(payload)),payload,operation=="gm-panel-edit");
        case "fatigue-status":
			return FatigueStatus(payload);
		case "fatigue":
			return _store.GmWrite(RequireCharacterId(payload),"疲劳",()=>Fatigue(payload));
		case "gold-status":
			return GoldStatus(payload);
		case "gold":
			return _store.GmWrite(RequireCharacterId(payload),"金币",()=>Gold(payload));
		case "cera-status":
			return CeraStatus(payload);
		case "cera":
			return _store.GmWrite(RequireCharacterId(payload),"点券",()=>Cera(payload));
		case "level":
			return _store.GmWrite(RequireCharacterId(payload),"等级",()=>Level(payload));
		case "quests":
			return Quests(payload);
        case "quest-dungeons":
        {
            int cid = RequireCharacterId(payload);
            RequireEditable(cid);
            string token = payload.GetProperty("token").GetString() ?? "";
            return _store.GmWrite(cid, "解锁副本前置", () =>
                _store.GmUnlockDungeons(RequireCharacter(cid), token));
        }
		case "quest-complete":
			return _store.GmWrite(RequireCharacterId(payload),"手动完成任务",()=>QuestComplete(payload));
		case "quest-uncomplete":
			return _store.GmWrite(RequireCharacterId(payload),"取消完成任务",()=>QuestUncomplete(payload));
		case "mail":
			return await GiveItem(payload);
		case "inbox":
			return await InboxAsync(payload);
#if CN100_SHORTCUTS
		case "convenience-shortcut":
			return await _game.HandleShortcutAsync(payload, Path.Combine(_root, "state", "shortcut-sale.json"));
#endif
		case "client-current":
			return _game.ClientCurrent();
		case "convenience-get":
		{
			int cid = RequireCharacterId(payload);
			RequireCharacter(cid);
			return ConvenienceLoad(cid);
		}
		case "convenience-set":
		{
			int cid = RequireCharacterId(payload);
			RequireCharacter(cid);
			return ConvenienceSave(cid, payload);
		}
        case "receipt":
        case "full-prepare":
        case "full-receipt":
        case "full-mail":
            return await _game.DeliveryAsync(operation,RequireCharacter(RequireCharacterId(payload)),payload);
        case "item-options":
            return CharStore.ItemOptions(payload.GetProperty("itemId").GetInt32(),
                payload.TryGetProperty("singleMail",out var singleMail)&&singleMail.ValueKind==JsonValueKind.True);
        case "gm-counts":return CharStore.GmCounts(RequireCharacter(RequireCharacterId(payload)));
        case "gm-gear":return new{items=CharStore.GmGear(RequireCharacter(RequireCharacterId(payload)))};
        case "gm-history":return new{items=CharStore.GmHistory(RequireCharacter(RequireCharacterId(payload)),_store)};
        case "quest-preview":return QuestCatalog.Preview(CharStore.DatedQuests(RequireCharacter(RequireCharacterId(payload))),_game.Activities,payload.TryGetProperty("awaken",out var a)&&a.GetBoolean(),payload.TryGetProperty("faction",out var f)?f.GetUInt32():0);
        case "gm-undo":
        case "gm-count-set":
        case "gm-gear-set":
        case "quest-level":
        {
            var row=RequireCharacter(RequireCharacterId(payload));RequireEditable(row.Id);
            if(operation=="gm-undo")
            {
                return _store.GmUndo(row,payload.GetProperty("snapshot").GetString()??"",()=>RequireWalletEditable(row));
            }
            if(operation=="gm-count-set")return _store.GmWrite(row.Id,"副本次数",()=>_store.ChangeCount(row,payload));
            if(operation=="gm-gear-set")return _store.GmWrite(row.Id,"单件装备",()=>_store.ChangeGear(row,payload),payload.GetProperty("slot").GetInt32());
            return _store.GmWrite(row.Id,"等级范围任务",()=>_store.GmCompleteLevel(row,payload.GetProperty("token").GetString()??"",payload.TryGetProperty("awaken",out var aa)&&aa.GetBoolean(),payload.TryGetProperty("faction",out var ff)?ff.GetUInt32():0));
        }
		default:
			throw new InvalidDataException("未知 GM 操作：" + operation + "。");
		}
	}

	private static DateTimeOffset? ReadEventDate(JsonElement e, string name, DateTimeOffset? keep)
	{
		if(!e.TryGetProperty(name, out var v)) return keep;
		if(v.ValueKind==JsonValueKind.Null) return null;
		if(v.ValueKind==JsonValueKind.String && DateTimeOffset.TryParse(v.GetString(), out var d)) return d;
		throw new InvalidDataException("活动日期 " + name + " 格式无效");
	}

	private static int RequireCharacterId(JsonElement payload)
	{
		if (!payload.TryGetProperty("characterId", out var value) || !value.TryGetInt32(out var value2) || value2 <= 0)
		{
			throw new InvalidDataException("characterId 必须是正整数。");
		}
		return value2;
	}

	private string ConveniencePath => Path.Combine(_root, "state", "convenience.json");

	private Dictionary<string, JsonElement> ConvenienceRead()
	{
		try
		{
			using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(ConveniencePath));
			if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
			var map = new Dictionary<string, JsonElement>();
			foreach (JsonProperty p in doc.RootElement.EnumerateObject())
				if (!map.TryAdd(p.Name, p.Value.Clone())) throw new JsonException();
			return map;
		}
		catch (FileNotFoundException) { return new Dictionary<string, JsonElement>(); }
		catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
		{
			throw new InvalidDataException("无法读取角色快捷设置，已保留原文件。", ex);
		}
	}

	private object ConvenienceLoad(int charId)
	{
		Dictionary<string, JsonElement> map = ConvenienceRead();
		if (map.TryGetValue(charId.ToString(), out JsonElement v))
		{
			return new { characterId = charId, found = true, settings = v };
		}
		return new { characterId = charId, found = false, settings = (object?)null };
	}

	private object ConvenienceSave(int charId, JsonElement payload)
	{
		if (!payload.TryGetProperty("settings", out JsonElement settings) || settings.ValueKind != JsonValueKind.Object)
		{
			throw new InvalidDataException("缺少 settings。");
		}
		Dictionary<string, JsonElement> map = ConvenienceRead();
		map[charId.ToString()] = settings.Clone();
		Directory.CreateDirectory(Path.Combine(_root, "state"));
		int keys = settings.EnumerateObject().Count();
		string temp = ConveniencePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
		bool created = false;
		try
		{
			using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
			{
				created = true;
				JsonSerializer.Serialize(file, map, new JsonSerializerOptions { WriteIndented = true });
				file.Flush(flushToDisk: true);
			}
			File.Move(temp, ConveniencePath, overwrite: true);
			created = false;
		}
		finally
		{
			if (created)
			{
				try { File.Delete(temp); }
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
			}
		}
		_log.Write($"GM convenience-set cid={charId} keys={keys}");
		return new { characterId = charId, saved = true, settings = settings.Clone() };
	}

	private CharRow RequireCharacter(int charId)
	{
		return _store.FindCharacter(charId) ?? throw new InvalidDataException($"角色不存在：cid={charId}。");
	}

    private void RequireEditable(int charId) => _game.RequireGmEdit(charId);

	private object Status()
	{
		var (accounts, characters) = _store.Counts();
		return new
		{
			ready = true,
			directGifts = true,
			profile = "FreshRoot",
			backend = _store.Backend,
			accounts = accounts,
			characters = characters
		};
	}

	private async Task<object?> StatusMySqlAsync()
	{
		var (accounts, characters) = await _storage!.CountIdentityAsync().ConfigureAwait(false);
		return new
		{
			ready = true,
			directGifts = false,
			profile = "FreshRoot",
			backend = "mysql",
			storageMode = _storage.Mode,
			storageReady = true,
			legacyStorageEnabled = false,
			accounts,
			characters,
			migratedOperations = new[] { "status" }
		};
	}

	private object Characters()
	{
		return (from c in _store.ListAllCharacters()
			select new
			{
				characterId = c.Id,
				accountId = c.AccountId,
				name = c.Name,
				level = c.Level,
				job = c.Job,
				growType = CharStore.GetGrowType(c),
                created = CharStore.GetCreated(c),
				online = _game.IsOnline(c.Id),
                inTown = _game.GmTownReady(c.Id)
			}).ToArray();
	}

	private object FatigueStatus(JsonElement payload)
	{
		CharRow charRow = RequireCharacter(RequireCharacterId(payload));
		int fatigueLimit = CharStore.GetFatigueLimit(charRow);
		int fatigue = CharStore.GetFatigue(charRow);
		return new
		{
			characterId = charRow.Id,
			used = fatigueLimit - fatigue,
			maximum = fatigueLimit,
			remaining = fatigue,
            exp = CharStore.GetExp(charRow),
			online = _game.IsOnline(charRow.Id)
		};
	}

    // 在 GmWrite 的锁内对照用户确认时看到的值。保留旧调用方未附带预期值时的协议。
    private static void CheckGmValue(JsonElement payload,string key,ulong current,string label)
    {
        if (payload.TryGetProperty(key,out var expected) &&
            (expected.ValueKind!=JsonValueKind.Number || !expected.TryGetUInt64(out var value) || current!=value))
            throw new InvalidDataException(label+"已变化，请刷新后重新确认。");
    }

	private object Fatigue(JsonElement payload)
	{
		CharRow charRow = RequireCharacter(RequireCharacterId(payload));
		bool flag = payload.TryGetProperty("full", out var value) && value.ValueKind == JsonValueKind.True;
		int value2 = 0;
		if (!flag && (!payload.TryGetProperty("amount", out var value3) || !value3.TryGetInt32(out value2) || value2 <= 0))
		{
			throw new InvalidDataException("amount 必须是正数，或用 full=true 回满。");
		}
		if (_game.IsInDungeon(charRow.Id))
		{
			throw new InvalidDataException("角色正在副本里：回城后再恢复疲劳，副本内不改。");
		}
		int fatigueLimit = CharStore.GetFatigueLimit(charRow);
		int fatigue = CharStore.GetFatigue(charRow);
        CheckGmValue(payload,"expectedMaximum",(ulong)fatigueLimit,"疲劳上限");
        CheckGmValue(payload,"expectedRemaining",(ulong)fatigue,"剩余疲劳");
		int num = fatigueLimit - fatigue;
		if (num == 0)
		{
			return new
			{
				characterId = charRow.Id,
				beforeUsed = 0,
				beforeMaximum = fatigueLimit,
				afterUsed = 0,
				afterMaximum = fatigueLimit,
				recovered = 0,
				note = "疲劳已满，不用恢复。"
			};
		}
		int num2 = (flag ? num : Math.Min(value2, num));
		int fatigue2 = CharStore.GetFatigue(_store.SetFatigue(charRow.AccountId, charRow.Id, fatigue + num2) ?? throw new InvalidDataException("疲劳恢复没有生效，什么都没改。"));
		return new
		{
			characterId = charRow.Id,
			beforeUsed = num,
			beforeMaximum = fatigueLimit,
			afterUsed = fatigueLimit - fatigue2,
			afterMaximum = fatigueLimit,
			recovered = fatigue2 - fatigue,
			note = "已更新疲劳，城镇角色同步刷新。"
		};
	}

	private object GoldStatus(JsonElement payload)
	{
		CharRow charRow = RequireCharacter(RequireCharacterId(payload));
		return new
		{
			characterId = charRow.Id,
			gold = CharStore.GetGold(charRow),
			online = _game.IsOnline(charRow.Id)
		};
	}

	private object Gold(JsonElement payload)
	{
		CharRow charRow = RequireCharacter(RequireCharacterId(payload));
		bool flag = payload.TryGetProperty("set", out var value) && value.ValueKind == JsonValueKind.True;
		if (!payload.TryGetProperty("amount", out var value2) || !value2.TryGetInt32(out var value3))
		{
			throw new InvalidDataException("amount 必须是整数。");
		}
		if (flag)
		{
			if (value3 < 0)
			{
				throw new InvalidDataException("set 的 amount 不能小于 0。");
			}
		}
		else if (value3 <= 0)
		{
			throw new InvalidDataException("add 的 amount 必须是正数，或用 set=true。");
		}
		RequireEditable(charRow.Id);
		int gold = CharStore.GetGold(charRow);
        CheckGmValue(payload,"expectedBalance",(ulong)gold,"金币余额");
		long num = (flag ? value3 : ((long)gold + (long)value3));
		if (num > int.MaxValue)
		{
			throw new InvalidDataException("金币结果会超出整数上限。");
		}
		int gold2 = CharStore.GetGold(_store.SetGold(charRow.AccountId, charRow.Id, (int)num) ?? throw new InvalidDataException("金币修改没有生效，什么都没改。"));
		if (gold2 != (int)num)
		{
			throw new InvalidDataException("金币修改没有生效，什么都没改。");
		}
		return new
		{
			characterId = charRow.Id,
			before = gold,
			after = gold2,
			changed = gold2 - gold,
			mode = (flag ? "set" : "add"),
			note = "金币已保存，城镇角色同步刷新。"
		};
	}

	private object CeraStatus(JsonElement payload)
	{
		CharRow charRow = RequireCharacter(RequireCharacterId(payload));
		return new
		{
			characterId = charRow.Id,
			accountId = charRow.AccountId,
			cera = CharStore.GetCera(charRow),
			online = _game.IsOnline(charRow.Id),
			note = "所选角色所在账号的点券余额，同账号角色共享。"
		};
	}

    private void RequireWalletEditable(CharRow row)
    {
        if (_store.ListCharacters(row.AccountId).Any(c => c.Id != row.Id && _game.IsOnline(c.Id)))
            throw new InvalidDataException("请切换到正在使用的角色，再调整点券或撤销快照。");
    }

	private object Cera(JsonElement payload)
	{
		CharRow charRow = RequireCharacter(RequireCharacterId(payload));
		bool flag = payload.TryGetProperty("set", out var value) && value.ValueKind == JsonValueKind.True;
		if (!payload.TryGetProperty("amount", out var value2) || !value2.TryGetInt32(out var value3))
		{
			throw new InvalidDataException("amount 必须是整数。");
		}
		if (flag)
		{
			if (value3 < 0)
			{
				throw new InvalidDataException("set 的 amount 不能小于 0。");
			}
		}
		else if (value3 <= 0)
		{
			throw new InvalidDataException("add 的 amount 必须是正数，或用 set=true。");
		}
		RequireWalletEditable(charRow);
		int cera = CharStore.GetCera(charRow);
        CheckGmValue(payload,"expectedBalance",(ulong)cera,"点券余额");
		long num = (flag ? value3 : ((long)cera + (long)value3));
		if (num > int.MaxValue)
		{
			throw new InvalidDataException("点券结果会超出整数上限。");
		}
		int cera2 = CharStore.GetCera(_store.SetCera(charRow.AccountId, charRow.Id, (int)num) ?? throw new InvalidDataException("点券修改没有生效，什么都没改。"));
		if (cera2 != (int)num)
		{
			throw new InvalidDataException("点券修改没有生效，什么都没改。");
		}
		return new
		{
			characterId = charRow.Id,
			beforeCera = cera,
			afterCera = cera2,
			changed = cera2 - cera,
			mode = (flag ? "set" : "add"),
			note = "点券已保存，城镇角色同步刷新。"
		};
	}

	private object Level(JsonElement payload)
	{
		CharRow charRow = RequireCharacter(RequireCharacterId(payload));
		if (!payload.TryGetProperty("level", out var value) || !value.TryGetInt32(out var value2) || value2 < 1 || value2 > 100)
		{
			throw new InvalidDataException("level 必须是 1 到 100。");
		}
		RequireEditable(charRow.Id);
		int level = charRow.Level;
		ulong exp = CharStore.GetExp(charRow);
        CheckGmValue(payload,"expectedLevel",(ulong)level,"角色等级");
        CheckGmValue(payload,"expectedExp",exp,"角色经验");
        var changed = _store.SetLevel(charRow.AccountId, charRow.Id, value2) ?? throw new InvalidDataException("等级修改没有生效，什么都没改。");
        ulong exp2 = CharStore.GetExp(changed);
        if (changed.Level!=value2 || exp2!=CharStore.TotalExpForLevel(value2))
            throw new IOException("等级或经验回读不一致，请刷新核对，不要重复操作。");
		return new
		{
			characterId = charRow.Id,
			beforeLevel = level,
			beforeExp = exp,
			afterLevel = changed.Level,
			afterExp = exp2,
			note = "SP 按等级派生，改级后 SP 自动对上；TP 在 50 级以下本来就是 0。"
		};
	}

	private object Quests(JsonElement payload)
	{
		string day = FatigueRules.FatigueDay(DateTimeOffset.UtcNow);
		CharRow original = RequireCharacter(RequireCharacterId(payload));
		CharRow charRow = CharStore.ManualQuestView(original, day);
		List<uint> acceptedQuests = CharStore.GetAcceptedQuests(charRow);
		List<uint> list = (from q in CharStore.GetCompletedQuests(charRow)
			orderby q
			select q).ToList();
		return new
		{
			characterId = charRow.Id,
			online = _game.IsOnline(charRow.Id),
			manualToken = ManualQuestToken(charRow, day),
			active = acceptedQuests.Select((uint q, int i) => new
			{
				slot = i,
				questId = (int)q,
				triggerValue = 0
			}).ToArray(),
			dungeons = QuestCatalog.PreviewDungeons(original),
			completedCount = list.Count,
			completed = list.Select((uint q) => (int)q).ToArray()
		};
	}

	// 手动任务的确认对应 quests 返回的角色，同等级范围的独立预览分开。
	private static string ManualQuestToken(CharRow row, string day) =>
		CharStore.GmToken(new { scope = "quest-manual", row.Id, row.AccountId, row.Name, row.Job, row.Level, row.StateJson, day });

	private CharRow RequireManualQuestView(JsonElement payload, string day)
	{
		// 调用方已经进入角色命令锁和 GmWrite。旧独立工具没有此字段，保留原有入口。
		CharRow row = CharStore.ManualQuestView(RequireCharacter(RequireCharacterId(payload)), day);
		if (payload.TryGetProperty("manualToken", out var token) &&
			(token.ValueKind != JsonValueKind.String || token.GetString() != ManualQuestToken(row, day)))
			throw new InvalidDataException("角色状态或任务日期已变化，请刷新任务后再确认。");
		return row;
	}

	private object QuestComplete(JsonElement payload)
	{
		string day = FatigueRules.FatigueDay(DateTimeOffset.UtcNow);
		CharRow charRow = RequireManualQuestView(payload, day);
		List<uint> list = new List<uint>();
		JsonElement value3;
		if (payload.TryGetProperty("questIds", out var value) && value.ValueKind == JsonValueKind.Array)
		{
			foreach (JsonElement item in value.EnumerateArray())
			{
				if (!item.TryGetUInt32(out var value2))
				{
					throw new InvalidDataException("questIds 里有非整数。");
				}
				list.Add(value2);
			}
		}
		else if (payload.TryGetProperty("questId", out value3))
		{
			if (!value3.TryGetUInt32(out var value4))
			{
				throw new InvalidDataException("questId 必须是整数。");
			}
			list.Add(value4);
		}
		list = list.Distinct().ToList();
		if (list.Count < 1 || list.Count > 100)
		{
			throw new InvalidDataException("一次最多完成 100 个任务，至少 1 个。");
		}
		foreach (uint item2 in list)
		{
			if (item2 < 1 || item2 > 65535)
			{
				throw new InvalidDataException($"任务编号超出范围：{item2}。");
			}
		}
		RequireEditable(charRow.Id);
		(List<uint> Completed, List<uint> AlreadyCompleted, CharRow? Row) tuple = _store.CompleteQuests(charRow.AccountId, charRow.Id, list, day);
		var (source, source2, _) = tuple;
		if ((object)tuple.Row == null)
		{
			throw new InvalidDataException("任务完成没有生效，什么都没改。");
		}
		return new
		{
			characterId = charRow.Id,
			completed = source.Select((uint q) => (int)q).ToArray(),
			alreadyCompleted = source2.Select((uint q) => (int)q).ToArray(),
			titlesDelivered = 0,
			growChanged = false,
			note = "FreshRoot 管理完成只标记完成，不发任务奖励经验/金币/物品，不处理转职/觉醒/称号，不授予副职业。完成后可重新打开任务栏。"
		};
	}

	private object QuestUncomplete(JsonElement payload)
	{
		string day = FatigueRules.FatigueDay(DateTimeOffset.UtcNow);
		CharRow charRow = RequireManualQuestView(payload, day);
		if (!payload.TryGetProperty("questId", out var value) || !value.TryGetUInt32(out var value2) || value2 < 1 || value2 > 65535)
		{
			throw new InvalidDataException("questId 必须是 1 到 65535 的整数。");
		}
		RequireEditable(charRow.Id);
		(int Deleted, CharRow? Row) tuple = _store.UncompleteQuest(charRow.AccountId, charRow.Id, value2, day);
		var (deleted, _) = tuple;
		if ((object)tuple.Row == null)
		{
			throw new InvalidDataException("取消完成没有生效，什么都没改。");
		}
		return new
		{
			characterId = charRow.Id,
			questId = (int)value2,
			deleted = deleted
		};
	}
	// 延续本机管道的 mail 操作名。和其他角色写入共用命令锁，直接入包，不创建或领取邮件。
	private async Task<object> GiveItem(JsonElement payload)
	{
		int charId = RequireCharacterId(payload);
		CharRow row = RequireCharacter(charId);
		string? grantAccount = null;
		if (payload.TryGetProperty("accountId", out var acc))
		{
			if (acc.ValueKind == JsonValueKind.Number && acc.TryGetInt32(out var ai)) grantAccount = ai.ToString();
			else if (acc.ValueKind == JsonValueKind.String) grantAccount = acc.GetString();
			else throw new InvalidDataException("accountId 格式不对。");
		}
		if (grantAccount != null && grantAccount != row.AccountId)
		{
			throw new InvalidDataException($"accountId 与角色不符：grant={grantAccount}，角色归属={row.AccountId}。");
		}
		if (!payload.TryGetProperty("itemId", out var itemEl) || !itemEl.TryGetInt64(out var itemId) || itemId <= 0)
		{
			throw new InvalidDataException("itemId 必须是正整数。");
		}
		if (!payload.TryGetProperty("count", out var countEl) || !countEl.TryGetInt64(out var count) || count < 1 || count > int.MaxValue)
		{
			throw new InvalidDataException("count 必须是 1 到 2147483647 的整数。");
		}
        CharStore.CheckGmAttachment(itemId,count);
		long gold = 0;
		if (payload.TryGetProperty("gold", out var goldEl) && (!goldEl.TryGetInt64(out gold) || gold is < 0 or > int.MaxValue))
		{
			throw new InvalidDataException("附带金币必须在 0 至 2147483647 之间。");
		}
		string mode = payload.TryGetProperty("mode", out var modeEl) && modeEl.ValueKind == JsonValueKind.String ? modeEl.GetString() ?? "None" : "None";
		int level = 0;
		if (payload.TryGetProperty("level", out var levelEl) && !levelEl.TryGetInt32(out level))
		{
			throw new InvalidDataException("level 必须是整数。");
		}
		string attribute = payload.TryGetProperty("attribute", out var attrEl) && attrEl.ValueKind == JsonValueKind.String ? attrEl.GetString() ?? "None" : "None";
		if (level < 0 || level > 31)
		{
			throw new InvalidDataException("level 必须是 0 到 31。");
		}
		if (mode is not ("None" or "Reinforcement" or "Amplification"))
		{
			throw new InvalidDataException($"mode 不认识：{mode}。");
		}
		if (attribute is not ("None" or "Strength" or "Intelligence" or "Vitality" or "Spirit"))
		{
			throw new InvalidDataException($"attribute 不认识：{attribute}。");
		}
		if (level != 0 || !string.Equals(mode, "None", StringComparison.OrdinalIgnoreCase) || !string.Equals(attribute, "None", StringComparison.OrdinalIgnoreCase))
		{
			_log.Write($"DIAG gm-mail-enhance-rejected char={charId} item={itemId} mode={mode} level={level} attribute={attribute}");
			throw new InvalidDataException("单件入包只发无打造物品。带打造的装备请用批量入包或 GM 控制台，可以只选一人。");
		}
		string requestId = payload.Required("requestId");
		return await _game.EditGmCharacterAsync(charId,"mail",payload,
			() => Task.FromResult<object?>(_game.GiveGmItems(row,[new(itemId,(int)count)],(int)gold,requestId)));
	}

	// GM inbox（2026-12-03）：读 auction.json 里该角色的全部邮件（GmListInboxAsync）。
	private async Task<object> InboxAsync(JsonElement payload)
	{
		CharRow row = RequireCharacter(RequireCharacterId(payload));
		object inbox = await _game.GmListInboxAsync(row.Id);
		return new
		{
			characterId = row.Id,
			accountId = row.AccountId,
			name = row.Name,
			level = row.Level,
			inbox = inbox
		};
	}

}
