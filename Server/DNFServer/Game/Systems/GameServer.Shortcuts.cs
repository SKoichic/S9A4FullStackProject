#if CN100_SHORTCUTS
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace FreshRoot;

public static partial class Packets
{
    // Use the same coordinates as the map sent to this client, including quest rooms.
    internal static bool ShortcutCell(uint map, out int x, out int y)
    {
        x = y = 0;
        if (!StartMapRooms.TryGetValue(map, out var cell)) return false;
        x = cell.X;
        y = cell.Y;
        return true;
    }
}

public sealed partial class GameServer
{
    private sealed record ShortcutRules(HashSet<long> Sale, Dictionary<string, string[]> Doors, HashSet<long> Disjoint);
    private static readonly Lazy<ShortcutRules> ShortcutData = new(() =>
    {
        using var input = typeof(GameServer).Assembly.GetManifestResourceStream("FreshRoot.shortcut-rules.json");
        return JsonSerializer.Deserialize<ShortcutRules>(input!) ?? throw new InvalidDataException("缺少快捷助手规则。");
    });

    // A single key press obtains and consumes one short-lived plan. Nothing from the
    // client specifies item IDs, prices, destination coordinates or a target player.
    private sealed record ShortcutPlan(string Ticket, long Deadline, int Peer, int Character,
        string Action, string Phase, uint Dungeon, long Run, uint Map, int Room,
        DungeonGroundDrop[] Drops, uint[] TutorialGold, CharRow GearRow, int GearMask, int PickMask, int PickVersion, ClearTarget[] Targets, long Pressed);
    private ShortcutPlan _shortcut;
    private long _nextShortcut;
    private long _lastRoomLoad;

    // A room action prepared before loading cannot be confirmed after C37,
    // even on a return to the same map and tile.
    private void NoteShortcutRoomLoad(GameSession s)
    {
        if (!s.IsLoopback || !CurrentPlayer(s)) return;
        NoteBuffOpportunity(s, false);
        _lastRoomLoad = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_shortcut?.Action is "clearroom" or "autopickup" or "pickup" or "left" or "right" or "up" or "down") _shortcut = null;
        // Duplicate C37 is not another visit. It must not retry refused drops.
        if (_autoPick.TryGetValue(s, out var history) && !history.Matches(s)) _autoPick.Remove(s);
    }

    // This is a short-lived opportunity to request one ordinary client cast.
    // Only the client owns its action state, MP, cooldown, animation and effect.
    private sealed class BuffWindow
    {
        internal long Run;
        internal uint Map;
        internal int Room;
        internal long Ready;
        internal bool Pending;
        internal string? Ticket;
        internal int Offered;
    }
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<GameSession, BuffWindow> _buffWindows = new();

    private void NoteBuffOpportunity(GameSession s, bool revival)
    {
        if (!s.IsLoopback || !CurrentPlayer(s) || s.DungeonEnteredAt == default || s.MapId == 0) return;
        var window = _buffWindows.GetValue(s, _ => new BuffWindow());
        long entry = s.DungeonEnteredAt.UtcTicks;
        if (!revival && window.Run == entry)
        {
            if (window.Map != s.MapId || window.Room != s.Room) window.Pending = false;
            return;
        }
        window.Run = entry;
        window.Map = s.MapId;
        window.Room = s.Room;
        window.Ready = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 850;
        window.Ticket = null;
        window.Pending = true;
    }

    // Only expose learned skills supported by the current class and active skill page.
    // The helper preference never changes the character's equipment-switch selection.
    private static int[] LearnedBuffs(CharRow row, int branch) =>
        CharStore.GetSkills(row).Where(item => item.Value.Level > 0 &&
            item.Key is > 0 and <= ushort.MaxValue && SkillSwitchCN.Supports(row.Job,branch,(ushort)item.Key))
            .Select(item => (int)item.Key).OrderBy(id => id).ToArray();

    private object BuffList(GameSession s)
    {
        if (!ModCatalog.CollectionEnabled) return new { status = "disabled" };
        var row = s.Selected;
        int branch = CharStore.GetGrowType(row) & 15;
        var learned = LearnedBuffs(row, branch);
        var active = _store.ActiveSwitch(row).Skill;
        return new { status = "bufflist", v = 7, cid = row.Id, job = (int)row.Job, branch,
            first = learned.ElementAtOrDefault(0), second = learned.ElementAtOrDefault(1),
            follow = learned.Length == 1 ? learned[0] : learned.Contains((int)active) ? (int)active : 0 };
    }

    // A refused object stays on the floor. Don't retry it on every idle tick.
    // Manual pickup stays available. A new run or a real room change resets this history.
    private sealed class AutoPickRoom(GameSession source)
    {
        private readonly (int Owner, long Run, uint Dungeon, uint Map, int Room) origin =
            (source.Selected.Id, source.DungeonEnteredAt.UtcTicks, source.DungeonId, source.MapId, source.Room);
        internal bool Matches(GameSession s) => origin ==
            (s.Selected.Id, s.DungeonEnteredAt.UtcTicks, s.DungeonId, s.MapId, s.Room);
        internal readonly Dictionary<uint,DungeonGroundDrop> Tried = new();
        internal readonly HashSet<uint> Gold = new();
        internal bool Untried(DungeonGroundDrop drop) =>
            !Tried.TryGetValue(drop.Key, out var prior) || !ReferenceEquals(prior, drop);
    }
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<GameSession,AutoPickRoom> _autoPick = new();
    private long _nextAutomaticPickup;

    private object CheckBuff(GameSession s, JsonElement payload, long pressed)
    {
        if (!payload.TryGetProperty("v",out var v) || v.ValueKind != JsonValueKind.Number ||
            !v.TryGetInt32(out var version) || version is not (5 or 6 or 7)) return new { status = "version" };
        if (!_buffWindows.TryGetValue(s,out var window) || !window.Pending ||
            s.Phase != "Dungeon" || s.DungeonId == 0 || s.MapId == 0 ||
            s.MapId != window.Map || s.Room != window.Room || s.PendingRoom != null ||
            s.DungeonEnteredAt.UtcTicks != window.Run || s.PlayerDead ||
            s.SettlementStarted || s.SettlementPublished || s.Op31Sent || pressed < window.Ready)
            return new { status = "idle" };
        if (pressed > window.Ready + 6500 || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > window.Ready + 6500 ||
            !ModCatalog.CollectionEnabled || !ClearSolo(s))
        {
            window.Pending = false;
            return new { status = "idle" };
        }
        // v6 first checks availability on the game thread. Only a claim for this
        // exact entrance/revival and the same skill can consume that opportunity.
        bool claim = payload.TryGetProperty("ticket",out var ticket);
        if (version == 5 && (claim || window.Ticket != null) ||
            version >= 6 && claim && (window.Ticket == null || ticket.ValueKind != JsonValueKind.String ||
                ticket.GetString() != window.Ticket))
            return new { status = "changed" };
        var row = s.Selected;
        int branch = CharStore.GetGrowType(row) & 15;
        var known = LearnedBuffs(row,branch);
        int skill = known.Length == 1 ? known[0] : _store.ActiveSwitch(row).Skill;
        if (version == 7)
        {
            if (!payload.TryGetProperty("preferred",out var preferred) || preferred.ValueKind != JsonValueKind.Number ||
                !preferred.TryGetInt32(out int selected) || selected is < 0 or > ushort.MaxValue)
                return new { status = "invalid" };
            if (selected != 0)
            {
                if (!payload.TryGetProperty("job",out var job) || job.ValueKind != JsonValueKind.Number ||
                    !job.TryGetInt32(out int j) || j != (int)row.Job ||
                    !payload.TryGetProperty("branch",out var grow) || grow.ValueKind != JsonValueKind.Number ||
                    !grow.TryGetInt32(out int b) || b != branch)
                    selected = 0;
                skill = selected; // Don't cast a different skill after a class or skill-page change.
            }
        }
        if (skill == 0 || !known.Contains(skill))
        {
            window.Pending = false;
            return new { status = "choose" };
        }
        if (version >= 6)
        {
            if (!claim)
            {
                if (window.Offered != skill) window.Ticket = null;
                window.Offered = skill;
                window.Ticket ??= Guid.NewGuid().ToString("N");
                return new { status = "ready", v = version, cid = row.Id, skill, ticket = window.Ticket };
            }
            if (!payload.TryGetProperty("skill",out var requested) || requested.ValueKind != JsonValueKind.Number ||
                !requested.TryGetInt32(out int id) || id != skill || window.Offered != skill) return new { status = "changed" };
        }
        window.Pending = false; // Dispatch and shortcut requests share the same gate.
        return new { status = "cast", v = version, cid = row.Id, skill, job = (int)row.Job, branch };
    }

    // Each operation has its own per-role file. Keep the 0.2 sale file compatible.
    private static Dictionary<int, int> ReadGearPreferences(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("装备品质设置无效。");
            // Never let a duplicate role override an explicit zero mask.
            var values = new Dictionary<int, int>();
            foreach (var field in doc.RootElement.EnumerateObject())
            {
                if (!int.TryParse(field.Name, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int id) ||
                    id <= 0 || field.Value.ValueKind != JsonValueKind.Number ||
                    !field.Value.TryGetInt32(out int mask) || mask is < 0 or > 255 || !values.TryAdd(id, mask))
                    throw new JsonException("装备品质设置无效或存在重复的角色编号。");
            }
            return values;
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    private static void StoreGearPreferences(string path, Dictionary<int, int> values)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(values));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private sealed record RosterReturn(WeakReference<GameSession> Source,byte PreviousType);
    private volatile RosterReturn? _rosterReturn;

    internal async Task<object> HandleShortcutAsync(JsonElement payload, string preferencesPath)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("action", out var operation) ||
            operation.ValueKind != JsonValueKind.String) return new { status = "invalid" };
        string action = operation.GetString();
        // 仅回报本机当前角色已下发的提示轮次。不开关活动，不代替客户端作出选择。
        if (action == "roster-channel")
        {
            if (_rosterReturn is { } notice && notice.Source.TryGetTarget(out var peer) &&
                peer is { Authed: true, IsLoopback: true, Stream: not null, Selected: null, Phase: "CharacterList" }
                && _online.IsEmpty && LoginChannelType(peer)==22)
                return new { previous=(int)notice.PreviousType, channel=22 };
            return new { previous=0, channel=0 };
        }
        if (action == "growth-offer")
        {
            int cid = payload.GetProperty("cid").GetInt32();
            if (_online.Count == 1 && _online.TryGetValue(cid, out var player) && player.IsLoopback &&
                CurrentPlayer(player) && player.Phase == "Town" && player.Selected is { } actor && actor.Id == cid &&
                _clocks03.TryGetValue(player,out var clock) && clock.Character == cid &&
                clock.AccelerationPending && clock.AccelerationEligible && !clock.AccelerationDismissed &&
                CanOfferAcceleration(player) && BladeSongOpen())
                return new { cid, offer = clock.AccelerationOfferId, initial = actor.Level == 1 ? 1 : 0 };
            return new { cid = 0, offer = 0, initial = 0 };
        }
        if (action == "career-menu")
        {
            // Available before selecting a character. No roster or user data.
            bool enabled = _online.IsEmpty && ModCatalog.CollectionEnabled;
            return new { gunner5 = enabled && SkillBranches.HasBranch(5,5) ? 1 : 0,
                         priest5 = enabled && SkillBranches.HasBranch(14,5) ? 1 : 0 };
        }
        if (action == "current")
        {
            var online = _online.ToArray();
            int id = online.Length == 1 && online[0].Value.IsLoopback && CurrentPlayer(online[0].Value)
                ? online[0].Key : 0;
            return new { cid = id };
        }
        if (action is not ("pickup" or "sell" or "disjoint" or "clearroom" or "left" or "right" or "up" or "down"
                           or "settings" or "disjointsettings" or "buffcheck" or "bufflist" or "autopickup"
                           or "companionlist" or "companionsave" or "companion-link"))
            return new { status = "invalid" };
        if (!await _testCommandGate.WaitAsync(action=="companion-link" ? 0 : 350)) return new { status = "busy" };
        _testCommandContext.Value = true; // Shared serialization with DispatchAsync and the settlement timer.
        try
        {
            if (!payload.TryGetProperty("pressed", out var stamp) || stamp.ValueKind != JsonValueKind.Number ||
                !stamp.TryGetInt64(out long pressed)) return new { status = "invalid" };
            long age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - pressed;
            if (age is < -100 or > 1500) return new { status = "changed" };
            var live = _online.ToArray();
            if (live.Length != 1) return new { status = "character" };
            var s = live[0].Value;
            if (!s.IsLoopback || !CurrentPlayer(s) || s.Stream == null || s.Selected.Id != live[0].Key)
                return new { status = "character" };
            int cid = s.Selected.Id;
            if (!payload.TryGetProperty("cid", out var owner) || owner.ValueKind != JsonValueKind.Number ||
                !owner.TryGetInt32(out int requestedId) || requestedId != cid) return new { status = "character" };
            if (action == "companion-link") return CompanionLink(s,payload);
            if (action is "companionlist" or "companionsave")
                return await CompanionSettingsAsync(s,payload,action=="companionsave");
            if (action == "buffcheck") return CheckBuff(s, payload, pressed);
            bool automatic = action == "autopickup";
            bool pickup = automatic || action == "pickup";
            // v8 carries a character's selection on both legs. A pre-filter plug-in
            // keeps the old all-items behavior, but cannot supply a mask by mistake.
            int pickMask = AllPickup;
            int pickVersion = automatic ? 7 : 2;
            if (pickup)
            {
                bool supplied = payload.TryGetProperty("pickMask", out var selection);
                if (payload.TryGetProperty("v", out var pv))
                {
                    if (pv.ValueKind != JsonValueKind.Number || !pv.TryGetInt32(out var protocol) ||
                        (protocol != 8 && protocol != pickVersion)) return new { status = "version" };
                    pickVersion = protocol;
                }
                else if (automatic) return new { status = "version" };
                if (pickVersion == 8)
                {
                    if (!supplied || selection.ValueKind != JsonValueKind.Number || !selection.TryGetInt32(out pickMask)
                        || pickMask is < 0 or > AllPickup) return new { status = "invalid" };
                }
                else if (supplied) return new { status = "version" };
            }
            AutoPickRoom? room = null;
            if (automatic || action == "bufflist")
            {
                if (!payload.TryGetProperty("v", out var proto) || proto.ValueKind != JsonValueKind.Number ||
                    !proto.TryGetInt32(out int version) || version != (automatic ? pickVersion : 7)) return new { status = "version" };
                if (action == "bufflist") return BuffList(s);
                if (!ModCatalog.CollectionEnabled) return new { status = "disabled" };
                if (!ClearSolo(s)) return new { status = "solo" };
                if (s.Phase != "Dungeon" || s.DungeonId == 0 || s.MapId == 0 || s.PendingRoom != null ||
                    s.PlayerDead || s.DungeonEnteredAt == default || pressed <= _lastRoomLoad)
                    return new { status = "dungeon" };
                room = _autoPick.GetValue(s, static current => new AutoPickRoom(current));
            }
            bool clear = action == "clearroom";
            if (clear)
            {
                if (!payload.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number ||
                    !v.TryGetInt32(out var format) || format != 4) return new { status = "version" };
                if (!ModCatalog.CollectionEnabled) return new { status = "disabled" };
                if (!ClearSolo(s)) return new { status = "solo" };
                if (s.Phase != "Dungeon" || s.PendingRoom != null || s.PlayerDead || s.DungeonId == 0 ||
                    s.MapId == 0 || pressed <= _lastRoomLoad) return new { status = "dungeon" };
                if (s.SettlementStarted || s.SettlementPublished || s.Op31Sent) return new { status = "finished" };
            }
            bool disjoint = action is "disjoint" or "disjointsettings";
            bool gearAction = action is "sell" or "disjoint";
            int gearMask = 0;
            if (gearAction || action is "settings" or "disjointsettings")
            {
                if (!payload.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number ||
                    !version.TryGetInt32(out int protocol) || protocol != (disjoint ? 3 : 2))
                    return new { status = "version" };
                try
                {
                    var path = disjoint ? Path.Combine(Path.GetDirectoryName(preferencesPath)!, "shortcut-disjoint.json")
                                        : preferencesPath;
                    var values = ReadGearPreferences(path);
                    bool first = disjoint && !values.ContainsKey(cid);
                    // The 90US preset includes rare and unique. It is only a draft until
                    // this character explicitly saves it. A saved zero stays zero.
                    gearMask = values.GetValueOrDefault(cid, disjoint ? 15 : 3);
                    if (!gearAction)
                    {
                        if (!payload.TryGetProperty("mask", out var requested))
                            return new { status = first ? "defaults" : "settings", cid, mask = gearMask };
                        if (requested.ValueKind != JsonValueKind.Number || !requested.TryGetInt32(out int mask) ||
                            mask is < 0 or > 255 || !payload.TryGetProperty("previous", out var previous) ||
                            previous.ValueKind != JsonValueKind.Number || !previous.TryGetInt32(out int prior))
                            return new { status = "invalid" };
                        if (prior != (first ? -1 : gearMask)) return new { status = "stale" };
                        values[cid] = mask;
                        StoreGearPreferences(path, values);
                        _shortcut = null;
                        return new { status = "saved", cid, mask };
                    }
                    if (first) return new { status = "choosequalities" };
                    if (gearMask == 0) return new { status = "noselection" };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    _log.Write($"MOD-0001 {action} preferences cid={cid} error={ex.GetType().Name}");
                    return new { status = "preferences" };
                }
            }
            if (gearAction)
            {
                if (s.Phase != "Town" || !s.BackpackInitSent) return new { status = "town" };
                if (s.PendingChangeAbility != null) return new { status = "busy" };
            }
            else if (s.Phase != "Dungeon" || s.MapId == 0 || s.PlayerDead || s.PendingRoom != null)
                return new { status = "dungeon" };

            long now = Environment.TickCount64;
            if (!payload.TryGetProperty("ticket", out var ticket))
            {
                if (now < _nextShortcut || (automatic && (now < _nextAutomaticPickup ||
                    _shortcut != null && now < _shortcut.Deadline))) return new { status = "busy" };
                if (automatic) _nextAutomaticPickup = now + 450;
                var targets = clear ? RoomTargets(s) : Array.Empty<ClearTarget>();
                if (clear && targets.Length == 0) return new { status = "noenemies" };
                var drops = pickup
                    ? s.GroundDrops.Values.Where(d => !d.Picked && d.Map == s.MapId && d.Count > 0 && (room == null || room.Untried(d))
                        && PickupSelected(d.Item, pickMask))
                        .OrderBy(d => d.Key).ToArray()
                    : Array.Empty<DungeonGroundDrop>();
                var tutorialGold = pickup && (pickMask & PickGold) != 0 ? TutorialGoldInRoom(s) : Array.Empty<uint>();
                if (room != null && tutorialGold.Length != 0)
                    tutorialGold = tutorialGold.Where(k => !room.Gold.Contains(k)).ToArray();
                if (pickup && drops.Length == 0 && tutorialGold.Length == 0)
                    return new { status = "empty" };
                var gear = gearAction ? _store.FindCharacter(cid) : null;
                if (gearAction && (gear == null || gear.AccountId != s.Account ||
                    !CharStore.GetInventory(gear).SequenceEqual(CharStore.GetInventory(s.Selected))))
                    return new { status = "changed" };
                _shortcut = new ShortcutPlan(Guid.NewGuid().ToString("N"), now + 1200, s.Peer, cid,
                    action, s.Phase, s.DungeonId, s.DungeonEnteredAt.UtcTicks, s.MapId, s.Room, drops, tutorialGold, gear, gearMask, pickMask, pickVersion, targets, pressed);
                return new { status = "ready", ticket = _shortcut.Ticket, cid, v = pickup ? pickVersion : clear ? 4 : disjoint ? 3 : 2 };
            }

            var plan = _shortcut;
            if (plan == null || ticket.ValueKind != JsonValueKind.String || ticket.GetString() != plan.Ticket)
                return new { status = "changed" };
            _shortcut = null;
            if (now > plan.Deadline || ((clear || automatic) && pressed != plan.Pressed) || plan.Action != action || plan.Peer != s.Peer ||
                // A legacy pickup has no mask. Its implicit "all" must not confirm a v8 selection.
                plan.Character != cid || plan.GearMask != gearMask || plan.PickMask != pickMask ||
                (pickup && plan.PickVersion != pickVersion) || plan.Phase != s.Phase || plan.Dungeon != s.DungeonId ||
                plan.Run != s.DungeonEnteredAt.UtcTicks || plan.Map != s.MapId || plan.Room != s.Room)
                return new { status = "changed" };
            if (room != null)
            {
                foreach (var drop in plan.Drops) room.Tried[drop.Key] = drop;
                foreach (var key in plan.TutorialGold) room.Gold.Add(key);
            }
            else _nextShortcut = now + 400;
            if (clear) return await ClearRoomAsync(s.Stream, s, plan);
            if (pickup) return await PickupRoomAsync(s.Stream, s, plan);
            if (gearAction) return await ProcessSelectedGearAsync(s.Stream, s, plan.GearRow, gearMask, disjoint);
            return await MoveAdjacentAsync(s.Stream, s, action);
        }
        finally
        {
            _testCommandContext.Value = false;
            _testCommandGate.Release();
        }
    }

    private readonly record struct ClearTarget(ushort Actor, uint Code, bool Boss);

    private bool ClearSolo(GameSession s)
    {
        if (s.SpecialRunMembers > 1) return false;
        if (s.PartyId == 0) return true;
        var members = _parties.Members(s.PartyId);
        return members.Count == 1 && members[0].Item1 == s.Account && members[0].Item2 == s.Selected.Id;
    }

    private static bool DefeatedHere(GameSession s, uint actor) =>
        s.KilledByMap.TryGetValue(s.MapId, out var dead) && dead.Contains(actor);

    // Use the same placements as N29. Fixed tutorials and event rooms have
    // separate rosters. Do not infer targets from consecutive object numbers.
    private ClearTarget[] RoomTargets(GameSession s)
    {
        if (s.Altar != null || s.SoulTournament != null || s.DungeonId is CareerPreview.Dungeon or
            GatheringRun.Dungeon or DestinyCN.Dungeon || EmpireArenaCN.Dungeon(s.DungeonId) || EnlightenmentScene.IsCurrent(s) ||
            s.DungeonId == SirocoStory.Dungeon && s.MapId == SirocoStory.Map) return [];
        if (s.DungeonId == 7115)
            return Enumerable.Range(402, 19).Where(a => SwordTutorialEnemy(s.Room,(uint)a) && !DefeatedHere(s,(uint)a))
                .Select(a => new ClearTarget((ushort)a,0,false)).ToArray();
        if (s.ForestRun is {} forest && forest.Matches(s))
        {
            var room = forest.Stage.Rooms[s.Room];
            ushort actor = ElfForest.Actor(s.Room);
            return room.Monster == 0 || DefeatedHere(s,actor) ? [] : [new(actor,room.Monster,room.Goal)];
        }
        if (s.SoulRush is {} rush)
            return rush.Matches(s) && rush.Loaded && rush.Alive && !rush.Ended
                ? [new(rush.Actor,rush.Here.Mob,false)] : [];

        var scene = StoryScene.For(s.SirocoChainQuest);
        var result = new List<ClearTarget>();
        foreach (var (actor,code,_,type,special,_) in RoomMonstersFor(s))
        {
            if (actor == 0 || code is 0 or 56718 || special == 1 || DefeatedHere(s,actor) ||
                Packets.IsExtendedFriend(s.MapId,actor) || StoryBoss.NoReward(s,actor) ||
                PreyRun.IsScenery(code) || s.BlackCrow?.IsRescueTrigger(code) == true ||
                scene != null && scene.ActorRoom(s) && (code == scene.Terminal || scene.Quest == 12421) ||
                IsOzmaMechanismRoom(s) && code is >=107002249 and <=107002254 or 109012896 ||
                s.DungeonId == AwakeningTrial.Dungeon && (s.MapId != AwakeningTrial.Battle || actor is <403 or >405))
                continue;
            result.Add(new(actor,code,Packets.RoomBossPlacement(s.MapId,actor,code,type) || type == 8));
        }
        // The last boss can open settlement immediately. Kill eligible adds first.
        return result.Distinct().OrderBy(t => t.Boss).ThenBy(t => t.Actor).ToArray();
    }

    private async Task<object> ClearRoomAsync(Stream stream, GameSession s, ShortcutPlan plan)
    {
        int count = 0, skipped = 0;
        foreach (var target in plan.Targets)
        {
            if (!CurrentPlayer(s) || s.Stream != stream || s.Peer != plan.Peer || !s.IsLoopback ||
                s.Selected.Id != plan.Character || s.Phase != "Dungeon" || s.DungeonId != plan.Dungeon ||
                s.DungeonEnteredAt.UtcTicks != plan.Run || s.MapId != plan.Map || s.Room != plan.Room ||
                s.PendingRoom != null || s.PlayerDead || !ClearSolo(s) ||
                s.SettlementStarted || s.SettlementPublished || s.Op31Sent) break;
            if (!RoomTargets(s).Contains(target)) continue;

            // C39, no damage history, reason 0. The existing command handler
            // owns phase gates, N38, quest credit, drops, EXP and any N31.
            var body = new byte[74];
            BitConverter.TryWriteBytes(body.AsSpan(0), (uint)target.Actor);
            BitConverter.TryWriteBytes(body.AsSpan(4), (ushort)plan.Character);
            await DispatchAsync(stream, s, "local-shortcut", 39, body);
            if (s.KilledByMap.TryGetValue(plan.Map,out var dead) && dead.Contains(target.Actor)) count++;
            else skipped++;
        }
        _log.Write($"MOD-0001 clearroom cid={plan.Character} dungeon={plan.Dungeon} map={plan.Map} count={count} skipped={skipped}");
        if (count == 0) return new { status = skipped > 0 ? "mechanism" : "noenemies" };
        return new { status = "cleared", count, skipped };
    }

    // 7115 uses two fixed Op38_Clear170 notifications instead of GroundDrops.
    // Match only deaths recorded in THIS room to their published object IDs.
    private static uint[] TutorialGoldInRoom(GameSession s)
    {
        if (s.DungeonId != 7115) return Array.Empty<uint>();
        var available = new List<uint>(2);
        if (s.RoomKills.Contains(412) && !s.PickedDrops.Contains(415)) available.Add(415);
        if (s.RoomKills.Contains(416) && !s.PickedDrops.Contains(421)) available.Add(421);
        return available.ToArray();
    }

    // Bits 0..7 are the same PVF rarity numbers used for sale and disassembly.
    // Non-equipment (including materials) must never look like ordinary gear.
    private const int PickGold = 1 << 8, PickOther = 1 << 9, AllPickup = 255 | PickGold | PickOther;
    private static bool PickupSelected(long id, int mask)
    {
        if (mask == AllPickup) return true;
        if (mask == 0) return false;
        if (id == 0) return (mask & PickGold) != 0;
        int grade = id is > 0 and <= int.MaxValue ? EquipmentMetadata.Rarity(id) : -1;
        return (mask & (grade is >= 0 and <= 7 ? 1 << grade : PickOther)) != 0;
    }

    private async Task<object> PickupRoomAsync(Stream stream, GameSession s, ShortcutPlan plan)
    {
        // Keep the old drop count for 0.3 clients. Item units and credited gold
        // are separate totals, calculated only after the normal pickup commits.
        int picked = 0;
        long items = 0, gold = 0;
        static long WalletGain(CharRow before, CharRow after)
        {
            if (before == null || after == null || before.Id != after.Id ||
                before.AccountId != after.AccountId || ReferenceEquals(before, after)) return 0;
            return Math.Max(0L, (long)CharStore.GetGold(after) - CharStore.GetGold(before));
        }
        foreach (var d in plan.Drops)
        {
            if (!CurrentPlayer(s) || s.Stream != stream || s.Selected.Id != plan.Character ||
                s.Phase != "Dungeon" || s.MapId != plan.Map || s.Room != plan.Room || s.DungeonEnteredAt.UtcTicks != plan.Run)
                break;
            if (!s.GroundDrops.TryGetValue(d.Key, out var current) || !ReferenceEquals(current,d) ||
                current.Picked || current.Map != s.MapId || s.PlayerDead || s.PendingRoom != null) continue;
            // C43 owns the rift route, event exclusions, Neo/Ruby and account checks.
            // An issued key is required even when the client has already received N31.
            var before = s.Selected;
            await DispatchAsync(stream, s, "local-shortcut", 43, BitConverter.GetBytes(d.Key));
            if (!s.GroundDrops.TryGetValue(d.Key, out var after) || !after.Picked) continue;
            picked++;
            if (d.Item == 0) gold += WalletGain(before, s.Selected);
            else if (JadeInventory.IsJade(d.Item) || JadeInventory.IsCompass(d.Item)) items++;
            else items += d.Count;
        }
        foreach (uint key in plan.TutorialGold)
        {
            if (!CurrentPlayer(s) || s.Stream != stream || s.Phase != "Dungeon" || s.Room != plan.Room ||
                s.Selected.Id != plan.Character || s.DungeonEnteredAt.UtcTicks != plan.Run) break;
            if (s.MapId != plan.Map || s.PlayerDead || s.PendingRoom != null || !TutorialGoldInRoom(s).Contains(key)) continue;
            var before = s.Selected;
            await DispatchAsync(stream, s, "local-shortcut", 43, BitConverter.GetBytes(key));
            if (!s.PickedDrops.Contains(key)) continue;
            picked++;
            gold += WalletGain(before, s.Selected);
        }
        int skipped = plan.Drops.Count(d => s.GroundDrops.TryGetValue(d.Key, out var left) && !left.Picked)
                    + plan.TutorialGold.Count(key => !s.PickedDrops.Contains(key));
        _log.Write($"MOD-0001 pickup cid={plan.Character} map={plan.Map} picked={picked} items={items} gold={gold} left={skipped}");
        return new { status = "picked", count = picked, items, gold, skipped };
    }

    private static bool SelectedGear(long id, int mask, bool disjoint)
    {
        int rarity = EquipmentMetadata.Rarity(id);
        if (rarity is < 0 or > 7 || (mask & (1 << rarity)) == 0 ||
            EquipmentMetadata.WornSlot(id) is < 11 or 17 or > 23 ||
            GiftCatalog.IsTitle(id) || GiftCatalog.IsCreature(id) || CharStore.AvatarWornSlot(id) >= 0) return false;
        return disjoint ? ShortcutData.Value.Disjoint?.Contains(id) == true :
            ShortcutData.Value.Sale.Contains(id) && EquipmentMetadata.SellPrice(id) > 0;
    }

    private async Task<object> ProcessSelectedGearAsync(Stream stream, GameSession s, CharRow row, int mask, bool disjoint)
    {
        if (row == null || row.Id != s.Selected.Id || row.AccountId != s.Account ||
            _store.FindCharacter(row.Id) != row) return new { status = "changed" };
        var inventory = CharStore.GetInventory(row);
        using var doc = JsonDocument.Parse(row.StateJson);
        var state = doc.RootElement;
        if (!state.TryGetProperty("inventory", out var raw)) return new { status = "nothing" };
        // The current save format has exactly [slot,item,count]. Never normalize
        // unfamiliar per-instance metadata away on a bulk operation.
        if (raw.ValueKind != JsonValueKind.Array || raw.GetArrayLength() != inventory.Count ||
            raw.EnumerateArray().Any(i => i.ValueKind != JsonValueKind.Array || i.GetArrayLength() != 3) ||
            inventory.Select(i => i.Slot).Distinct().Count() != inventory.Count)
            return new { status = "protected" };
        var keep = new HashSet<int>();
        foreach (string key in new[] { "equipment_craft", "change_ability", "unsealed",
            "equipment_lock", "inventory_locks", "sort_lock" })
        {
            if (!state.TryGetProperty(key, out var map) || map.ValueKind == JsonValueKind.Null) continue;
            if (map.ValueKind != JsonValueKind.Object) return new { status = "protected" };
            foreach (var field in map.EnumerateObject())
            {
                if (!int.TryParse(field.Name, out int slot)) return new { status = "protected" };
                keep.Add(slot);
            }
        }
        // 增益强化按背包格及物品编号登记。即使暂时未选技能，也保留登记的那一件。
        var registered = SkillSwitchCN.Read(row);
        if (registered == null) return new { status = "protected" };
        foreach (var part in registered.Parts)
            if (part.List == 0 && inventory.Any(i => i.Slot == part.Slot && i.ItemId == part.Item && i.Count == 1))
                keep.Add(part.Slot);
        int last = Math.Min(64, 40 + CharStore.GetExpansionExtraSlots(row));
        var targets = inventory.Where(i => i.Slot >= 9 && i.Slot <= last && i.Count == 1 &&
                !keep.Contains(i.Slot) && SelectedGear(i.ItemId, mask, disjoint))
            .OrderBy(i => i.Slot).ToArray();
        if (targets.Length == 0) return new { status = "nothing" };
        if (disjoint)
        {
            // Use the same reward calculation and single atomic commit as the town machine.
            // No native machine window is open, so refresh the bag without a machine dialog.
            var rewards = new List<(uint ItemId, uint Qty)>();
            foreach (var item in targets)
            {
                var parts = DisassemblyRewards((uint)item.ItemId, Random.Shared, out bool known);
                if (!known || parts.Count == 0) return new { status = "protected" };
                rewards.AddRange(parts);
            }
            if (!CurrentPlayer(s) || s.Stream != stream || s.Selected.Id != row.Id || s.Phase != "Town")
                return new { status = "changed" };
            var slots = targets.Select(t => (ushort)t.Slot).ToArray();
            var result = _store.CommitDisassemblyWithPieces(row, slots, rewards, out var epicPieces,
                out _, self:false, extractor:-1, experience:0);
            if (result.Row == null) return new { status = "refused" };
            ApplyTicketRow(s, result.Row);
            long clear = 0, colored = 0, other = 0;
            foreach (var r in result.Rewards)
            {
                if (r.ItemId == 3037) clear += r.Granted;
                else if (DisjointColoredCubes.Contains(r.ItemId)) colored += r.Granted;
                else other += r.Granted;
            }
            _log.Write($"MOD-0001 disjoint cid={row.Id} mask={mask} items={string.Join(",",targets.Select(i => $"{i.Slot}:{i.ItemId}"))} clear={clear} colored={colored} other={other}");
            await SendAsync(stream, s, 0, 13, Packets.ItemMain13Town((uint)CharStore.GetGold(result.Row),
                CharStore.GetInventory(result.Row), CharStore.GetExpansionExtraSlots(result.Row),
                CharStore.GetUnsealed(result.Row), CharStore.GetDurability(result.Row)), "shortcut-disjoint13");
            // Mirror C26's committed projections. The local transaction already
            // recorded dismantles and fragments, so never add the same facts twice.
            if (epicPieces.Count > 0) await SendEpicPieceListAsync(stream, s);
            if (!_store.PostgresUp) await RefreshPassViewAsync(stream, s);
            await PublishJourneyAsync(stream, s, rollover:true);
            return new { status = "disjointed", count = slots.Length, clear, colored, other };
        }
        var items = targets.Select(i => (List: (byte)0, Slot: (ushort)i.Slot, Count: 1u)).ToArray();
        if (!CharStore.TryPrepareSale(row, items, out var next, out long total, out var detail) || total <= 0)
            return new { status = "refused" };
        if (!CurrentPlayer(s) || s.Stream != stream) return new { status = "changed" };
        var after = _store.CommitSale(row, next);
        if (after == null) return new { status = "changed" };
        ApplyTicketRow(s, after);
        uint balance = (uint)CharStore.GetGold(after);
        _log.Write($"MOD-0001 sale cid={after.Id} mask={mask} items={detail} gold+{total} balance={balance}");
        // No NPC shop dialog is open. Refresh the real town bag and wallet directly.
        await SendAsync(stream, s, 0, 13, Packets.ItemMain13Town(balance, CharStore.GetInventory(after),
            CharStore.GetExpansionExtraSlots(after), CharStore.GetUnsealed(after),
            CharStore.GetDurability(after)), "shortcut-sale13");
        await SendAsync(stream, s, 0, 14, Packets.GoldWallet14(balance), "shortcut-wallet14");
        return new { status = "sold", count = items.Length, gold = total };
    }

    private static bool HasExit(string[] rows, int x, int y, int bit, bool leaving)
    {
        if (y < 0 || y >= rows.Length || x < 0 || x >= rows[y].Length) return false;
        char c = rows[y][x];
        if (leaving && char.IsLower(c)) return false; // Same-cell story transition.
        int mask = char.ToUpperInvariant(c) - 'A';
        return mask is >= 0 and <= 15 && (mask & bit) != 0;
    }

    private async Task<object> MoveAdjacentAsync(Stream stream, GameSession s, string direction)
    {
        if (s.SettlementStarted || s.SettlementPublished || s.Op31Sent) return new { status = "finished" };
        if (s.PartyId != 0 || s.SpecialRunKind != 0 || s.MiangRun != null || s.SiroccoChallenge != null ||
            s.Anton != null || s.DungeonId is 7115 or AwakeningTrial.Dungeon ||
            TutorialCatalog.IsTutorial(s.DungeonId) || EnlightenmentScene.IsCurrent(s) || s.MapId == SirocoStory.Map)
            return new { status = "native" };
        bool palaceOrMine = s.SirocoChainQuest == 0 && PalaceAndMines.Is(s.DungeonId);
        int x, y;
        if (palaceOrMine)
        {
            // Several real rooms may occupy the same tile on different runs.
            // C45 uses the route chosen by C16, not the first DungeonRooms list.
            if (s.ActiveDungeonRoute is not { Quest: 0 } route || route.Dungeon != s.DungeonId ||
                SirocoQuestChain.CurrentRoom(route, s) is not { Layer: false } here)
                return new { status = "native" };
            x = here.X;
            y = here.Y;
        }
        else if (!Packets.ShortcutCell(s.MapId, out x, out y)) return new { status = "native" };
        if (!RoomClearedFor(s)) return new { status = "monsters" };
        if (s.DungeonId == 53 && s.MapId == 16408 &&
            (!s.KilledByMap.TryGetValue(s.MapId, out var dead) || !dead.Contains(402)))
            return new { status = "native" };

        var (dx, dy, bit, reverse) = direction switch
        {
            "left" => (-1, 0, 4, 1), "right" => (1, 0, 1, 4),
            "up" => (0, -1, 2, 8), "down" => (0, 1, 8, 2),
            _ => (0, 0, 0, 0)
        };
        int tx = x + dx, ty = y + dy;
        if (tx is < 0 or > 255 || ty is < 0 or > 255) return new { status = "wall" };
        if (palaceOrMine)
        {
            var active = s.ActiveDungeonRoute;
            var dest = active.Rooms.FirstOrDefault(r => !r.Layer && r.X == tx && r.Y == ty);
            if (dest == null || !PalaceAndMines.CanMove(s, active, dest)) return new { status = "wall" };
            return await DispatchShortcutMoveAsync(stream, s, direction, tx, ty, dest.Id, active.Maze);
        }
        int maze = 0;
        uint target;
        var layout = s.SirocoChainQuest == 0 ? null : s.ActiveDungeonRoute ?? SirocoQuestChain.ForQuest(s.SirocoChainQuest);
        if (layout != null)
        {
            if (layout.Dungeon != s.DungeonId || layout.Quest != s.SirocoChainQuest ||
                !layout.Rooms.Any(r => !r.Layer && r.Id == s.MapId && r.X == x && r.Y == y) ||
                layout.Rooms.Any(r => r.Layer && r.X == x && r.Y == y)) return new { status = "native" };
            var info = new byte[10];
            SirocoQuestChain.ApplyDungeonInfo(info, layout);
            maze = info[7];
            target = layout.Rooms.FirstOrDefault(r => !r.Layer && r.X == tx && r.Y == ty)?.Id ?? 0;
        }
        else
        {
            if (s.SirocoChainQuest != 0 || Packets.RoomAt(s.DungeonId, (byte)x, (byte)y).MapId != s.MapId)
                return new { status = "native" };
            target = Packets.RoomAt(s.DungeonId, (byte)tx, (byte)ty).MapId;
            if (s.DungeonId == 100000151u && tx == 1 && ty == 0 && Packets.IsWisdomBossMap(s.WisdomBossMap))
                target = s.WisdomBossMap;
        }
        if (!ShortcutData.Value.Doors.TryGetValue($"{s.DungeonId}/{maze}", out var doors))
            return new { status = "native" };
        if (target == 0 || target == s.MapId || !HasExit(doors, x, y, bit, true) ||
            !HasExit(doors, tx, ty, reverse, false)) return new { status = "wall" };
        if (!Packets.ShortcutCell(target, out int mx, out int my) || mx != tx || my != ty)
            return new { status = "native" };

        return await DispatchShortcutMoveAsync(stream, s, direction, tx, ty, target, maze);
    }

    private async Task<object> DispatchShortcutMoveAsync(Stream stream, GameSession s, string direction,
        int tx, int ty, uint target, int maze)
    {
        // Hand off to the same entry used by walking through a door, including
        // fatigue, previous kills, quest layers, map publishing and load completion.
        var body = new byte[64];
        body[0] = (byte)tx;
        body[1] = (byte)ty;
        uint from = s.MapId;
        await DispatchAsync(stream, s, "local-shortcut", 45, body);
        if (s.MapId != target) return new { status = "native" };
        _log.Write($"MOD-0001 move cid={s.Selected.Id} dungeon={s.DungeonId} maze={maze} from={from} dir={direction} to={target}");
        return new { status = "moved" };
    }
}
#endif
