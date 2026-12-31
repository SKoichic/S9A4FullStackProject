#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FreshRoot;
public sealed partial class CharStore
{
    public static byte[] GetWatchedCutscenes(CharRow row)
    {
        var doc=ReadState(row.StateJson);
        return doc.RootElement.TryGetProperty("watched_cutscenes",out var value)
            ?value.EnumerateArray().Select(v=>v.GetByte()).Distinct().Order().ToArray():Array.Empty<byte>();
    }
    public static byte[] EntryCutsceneFlags(CharRow row)
    {
        // Recorded C143 flags are not login story-restoration keys.
        // Keep history separate; never invent tutorial/story progress from level.
        return GetWatchedCutscenes(row);
    }
    private static void WriteWatchedCutscenes(JsonObject state,IEnumerable<byte> seen) =>
        state["watched_cutscenes"]=JsonSerializer.SerializeToNode(seen.Order().Select(k=>(int)k).ToArray());

    public CharRow MarkCutsceneSeen(CharRow expected,byte key)
    {
        var seen=GetWatchedCutscenes(expected);if(seen.Contains(key))return expected;
        var state=JsonNode.Parse(expected.StateJson)!.AsObject();WriteWatchedCutscenes(state,seen.Append(key));
        return CommitCharacterState(expected,state.ToJsonString());
    }
    // C143 flag 38 and the tutorial potion are one receipt. If inventory
    // placement fails, do not consume the one opportunity to receive it.
    internal (CharRow? Row, int Slot, long Count, bool New) ReceiveTutorialPotion(CharRow row)
    {
        var seen = GetWatchedCutscenes(row);
        if (seen.Contains((byte)38) || IsTutorialFinished(row)) return (row,-1,0,false);
        var inventory = GetInventory(row);
        var root = JsonNode.Parse(row.StateJson)!.AsObject();
        // PVF tutorial_8474.stk, stack limit 1000. Respect locked slots and
        // leave room for a new stack if the first one is already full.
        var available = inventory.Where(i => i.ItemId == 8474 && i.Count is > 0 and < 1000 &&
            AllowedBagPosition(row,8474,i.Slot) && !LockedForCraft(root,i.Slot)).ToArray();
        int slot;
        long count;
        if (available.Length != 0)
        {
            var stack = available[0];
            slot = stack.Slot;
            count = stack.Count + 1;
            inventory[inventory.IndexOf(stack)] = (slot,8474,count);
        }
        else
        {
            var used = inventory.Select(i=>i.Slot).ToHashSet();
            int last = 96 + GetExpansionExtraSlots(row);
            for (int i=3;i<=last;i++) if (LockedForCraft(root,i)) used.Add(i);
            slot = FirstFreeSlot(used,3,8);
            if (slot < 0) slot = FirstFreeSlot(used,65,last);
            if (slot < 0) return (null,-1,0,false);
            count = 1;
            inventory.Add((slot,8474,count));
        }
        WriteWatchedCutscenes(root,seen.Append((byte)38));
        string? next = WriteReceivedItems(row,root.ToJsonString(),inventory);
        return (next == null ? null : CommitCharacterState(row,next),slot,count,available.Length==0);
    }
    public byte[] GetAccountTutorialFlags(string accountId)
    {
        lock (_gate)
        {
            if (accountId.Length == 0) return Array.Empty<byte>();
            if (_file.AccountTutorialFlags.TryGetValue(accountId, out var flags))
                return flags.Where(f => f < 16).Distinct().Order().ToArray();
            return Array.Empty<byte>();
        }
    }
    // persist=false：调用方已在 MySQL 事务中直写 s9_account_tutorial_flags，
    // 这里只更新视图缓存（本会话 N715 用），不再重复入写穿队列。
    public bool SetAccountFlag(string accountId, byte flag, bool persist = true)
    {
        if (accountId.Length == 0 || flag >= 16) return false;
        lock (_gate)
        {
            var existing = _file.AccountTutorialFlags.GetValueOrDefault(accountId);
            if (existing?.Contains(flag) == true) return false;
            var flags = existing == null ? new List<byte>() : new List<byte>(existing);
            flags.Add(flag);
            flags.Sort();
            var next = _file.Stage();
            next.AccountTutorialFlags = new(_file.AccountTutorialFlags) { [accountId] = flags };
            SaveFile(next);
            // 新手指引标记是账号级：MySQL 会话视图下写穿到 s9_account_tutorial_flags。
            if (_mySqlViewActive && persist)
                _mySqlStateSink?.EnqueueAccountFlag(accountId, flag.ToString(System.Globalization.CultureInfo.InvariantCulture), true);
            return true;
        }
    }
    public static byte[] AccountTutorialFlagsPacket(byte[] flags)
    {
        var list = flags.Where(f => f < 16).Distinct().Order().ToArray();
        var body = new byte[1 + list.Length];
        body[0] = (byte)list.Length;
        Array.Copy(list, 0, body, 1, list.Length);
        return body;
    }
}

