#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace FreshRoot;

// Read-only projection of the same inputs as the actor. Never retains a character row, account
// data, equipment inventory or the raw wire payload. The session is a weak key, not a save file.
internal sealed record BattleView100(int character,int job,int level,int branch,bool dungeon,uint map,
    int str10,int int10,uint skin,BattleLine100[] parts,BattleResult100[] columns)
{
    internal static BattleView100 Build(BattleLoadout100 gear,bool dungeon,uint map,int str10,int int10)
    {
        var row=gear.Owner!;
        var parts=gear.Parts().ToArray();
        return new(row.Id,row.Job,row.Level,CharStore.GetGrowType(row),dungeon,dungeon?map:0,
            str10,int10,gear.Pets.FirstOrDefault(p=>p.Slot==1001)?.Item??0u,parts,
            [BattleResult100.Evaluate(str10,int10,parts,0),BattleResult100.Evaluate(str10,int10,parts,1)]);
    }

    // Only keep a reading while the displayed build is the same. Array equality on the rules is
    // by identity: they all come from the single immutable table. A change of skin is significant too.
    internal bool Same(BattleView100 v) => character==v.character && job==v.job && level==v.level &&
        branch==v.branch && dungeon==v.dungeon && map==v.map && str10==v.str10 && int10==v.int10 &&
        skin==v.skin && parts.SequenceEqual(v.parts);
}

public sealed partial class GameServer
{
    private readonly record struct BattleScene100(uint dungeon,uint room,byte difficulty,DateTimeOffset entered);
    private static BattleScene100 Scene100(GameSession s) => InBattle100(s)
        ? new(s.DungeonId,s.MapId,s.DungeonDifficulty,s.DungeonEnteredAt) : default;
    private sealed record BattleReading100(int id,uint map,int first,int second,int attack0,int attack1,long time,
        [property:System.Text.Json.Serialization.JsonIgnore] BattleScene100 Scene,
        [property:System.Text.Json.Serialization.JsonIgnore] BattleInputs100 Inputs);
    private sealed class BattleCache100
    {
        internal BattleView100? Snapshot;
        internal BattleLine100[] Worn=[];
        internal BattleReading100? Reading;
        internal bool Warned;
    }
    private readonly ConditionalWeakTable<GameSession,BattleCache100> _battle100=new();

    // An N29 can change rooms without a new N2. A return to the same room, a
    // revival or a repair must not revive the previous client observation either.
    private void DiscardSceneReading100(GameSession s)
    {
        if (_battle100.TryGetValue(s,out var cache))
            lock(cache) cache.Reading=null;
    }
    private byte[] KeepBattle100(GameSession s, BattleLoadout100 load, byte[] actor, bool dungeon,
        Dictionary<int,CharStore.CraftState>? original=null)
    {
        // This happens after town rest, jewel overlays and the pet rows. Never modify the actor
        // here: the native client consumes base stats and per-item fields exactly once.
        var row=load.Owner;
        if(row==null || s.Selected!=row || !s.Authed || row.AccountId!=s.Account || actor.Length<134)return actor;
        var cache=_battle100.GetOrCreateValue(s);
        try
        {
            int str=BinaryPrimitives.ReadUInt16LittleEndian(actor.AsSpan(48,2));
            int intel=BinaryPrimitives.ReadUInt16LittleEndian(actor.AsSpan(52,2));
            var view=BattleView100.Build(load,dungeon,s.DungeonId,str,intel);
            var worn=original==null ? view.parts : load.Parts(original).ToArray();
            lock(cache)
            {
                if(cache.Snapshot?.Same(view)==true && cache.Worn.SequenceEqual(worn))return actor;
                cache.Worn=worn;
                cache.Snapshot=view;
                cache.Reading=null;
            }
            var a=view.columns[0];
            _log.Write(FormattableString.Invariant($"DIAG combat100 char={row.Id} dungeon={view.map} basis={str},{intel} gear={view.parts.Length} S={a.strength} I={a.intelligence} P={a.physical} M={a.magical} X={a.independent} compare={a.scores[0]},{a.scores[1]},{a.scores[2]},{a.scores[3]} flags={a.flags}"));
        }
        catch(Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
                                     ArithmeticException or FormatException or JsonException)
        {
            lock(cache)
            {
                cache.Snapshot=null;
                cache.Worn=[];
                cache.Reading=null;
                if(!cache.Warned)_log.Write("DIAG combat100 comparison unavailable "+ex.GetType().Name);
                cache.Warned=true;
            }
        }
        return actor;
    }

    // C16 sends the dungeon profile before the first C37. The engine is still in
    // DungeonSelect at that point. A menu without an entered dungeon is not a combat reading.
    private static bool InBattle100(GameSession s) => s.Phase=="Dungeon" ||
        s.Phase=="DungeonSelect" && s.DungeonEnteredAt!=default && s.DungeonId!=0 && s.MapId!=0;

    // Only the base stats and equipped rows are taken from the actor cache. The skill page,
    // registration and jade can all change independently, without an N2 rebuild.
    private static bool SameActor100(BattleCache100 cache,GameSession s,CharRow row,BattleLoadout100 load) =>
        cache.Snapshot is {} v && v.character==row.Id && v.job==row.Job && v.level==row.Level &&
        v.branch==CharStore.GetGrowType(row) && v.dungeon==InBattle100(s) && (!v.dungeon||v.map==s.DungeonId) &&
        v.skin==(load.Pets.FirstOrDefault(p=>p.Slot==1001)?.Item??0u) && cache.Worn.SequenceEqual(load.Parts());

    // Called from the command boundary. C29, C483 and C1421 may change inputs without
    // publishing a new actor. A -> B -> A must discard the old reading even if nobody
    // opened the panel in B. Rejected commands and identical registrations keep it.
    private void CheckBattleReading100(GameSession s,CharRow? before)
    {
        if(before==null || !_battle100.TryGetValue(s,out var cache))return;
        if(s.Selected is not {} row || row.Id!=before.Id || row.AccountId!=before.AccountId)
        {
            _battle100.Remove(s);
            return;
        }
        BattleReading100? previous;
        lock(cache)
        {
            previous=cache.Reading;
            if(previous==null)return;
            // C45 may change rooms without replacing the selected row or publishing N2.
            if(previous.Scene!=Scene100(s)){cache.Reading=null;return;}
        }
        if(ReferenceEquals(before,row))return;
        try
        {
            if(!CharStore.BattleFieldsChanged100(before,row,previous.Inputs.buff.parts.Length!=0))return;
            var load=new BattleLoadout100(row);
            var inputs=BattleInputsFor100(row,load);
            lock(cache)
            {
                if(ReferenceEquals(previous,cache.Reading) &&
                   (!previous.Inputs.Same(inputs) || !SameActor100(cache,s,row,load)))cache.Reading=null;
            }
        }
        catch(Exception ex) when (ex is not OutOfMemoryException)
        {
            // Diagnostics must never reject an otherwise committed command.
            lock(cache)if(ReferenceEquals(previous,cache.Reading))cache.Reading=null;
        }
    }

    private void RememberPanel100(GameSession session,CharRow row,int first,int second,int attack0,int attack1)
    {
        if(_store.PostgresUp || !_battle100.TryGetValue(session,out var cache))return;
        try
        {
            var load=new BattleLoadout100(row);
            var inputs=BattleInputsFor100(row,load);
            var expected=ExpectedBattleParts100(session,load);
            lock(cache)
            {
                cache.Reading=!inputs.jadeIssue && SameActor100(cache,session,row,load) &&
                    !AwaitingBattleParts100(cache,expected)
                    ? new(row.Id,cache.Snapshot!.map,first,second,attack0,attack1,
                        DateTimeOffset.UtcNow.ToUnixTimeSeconds(),Scene100(session),inputs)
                    : null;
            }
        }
        catch(Exception ex) when (ex is not OutOfMemoryException)
        {
            lock(cache)cache.Reading=null;
        }
    }

    private object ReadBattlePanel100(CharRow row)
    {
        var stats=CharacterStats.ComputeBase(row.Job,row.Level,CharStore.GetGrowType(row));
        var load=new BattleLoadout100(row);
        var inputs=BattleInputsFor100(row,load);
        BattleView100? live=null;
        BattleScene100 scene=default;
        BattleReading100? observed=null;
        BattleOverlay100[] overlays=[];
        bool overlayPending=false;
        if(_online.TryGetValue(row.Id,out var s) && s.Authed && s.Account==row.AccountId &&
            s.Selected is { } active && active.Id==row.Id && active.AccountId==row.AccountId &&
            _battle100.TryGetValue(s,out var cache))
        {
            var expected=ExpectedBattleParts100(s,load);
            lock(cache)
            {
                bool matches=SameActor100(cache,s,row,load);
                // A changed carrier can invalidate the underlying worn row as well.
                // Report pending only for the current character in the current dungeon.
                overlayPending=InBattle100(s) && cache.Snapshot is {dungeon:true} actor &&
                    actor.character==row.Id && actor.map==s.DungeonId && AwaitingBattleParts100(cache,expected);
                if(matches && !overlayPending)
                {
                    live=cache.Snapshot!;
                    scene=Scene100(s);
                    if(live.dungeon)overlays=DescribeBattleOverlays100(cache.Worn,live.parts);
                    if(cache.Reading is {} last && (last.Scene!=scene || !last.Inputs.Same(inputs)))cache.Reading=null;
                    observed=cache.Reading;
                }
                else cache.Reading=null;
            }
        }
        var view=live??BattleView100.Build(load,false,0,stats.Strength,stats.Intelligence);
        var profile=new {
            view.character,view.job,view.level,view.branch,view.dungeon,view.map,scene.room,scene.difficulty,
            view.str10,view.int10,view.skin,view.parts,view.columns,overlays,
            inputs.style,inputs.skills,inputs.buff,inputs.jade,inputs.jadeIssue,inputs.detailKey,inputs.switchKey
        };
        return new { profile,fromActor=live!=null,observed,overlayPending };
    }
}
