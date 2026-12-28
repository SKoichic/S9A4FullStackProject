#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FreshRoot;

// CN100 38.9.12.0. N173 belongs to the account. The two profile messages
// sent at character selection carry different data from the account table.
internal sealed record NativeCharacterOptions(byte[]? Values = null, byte[]? Bindings = null)
{
    // Opaque, per-character storage only. Preserve it even if shortcuts are
    // compiled out. Native option messages use only Values and Bindings.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public System.Text.Json.JsonElement Companions { get; init; }

    // C439/032F17A0 -> N376/03035F90. The 256 shorts include unset values.
    internal const int Size = 512;
    // C198/032F1D99 sends a counted string. N440/032F0473 reads < 1400 bytes.
    internal static bool ValidBindings(ReadOnlySpan<byte> text) =>
        text.Length is > 0 and < 0x578 && !text.Contains((byte)0);

    // C198 writes one name, TAB, decimal key, LF per assigned action.
    // A truncated final line is skipped by 032F06F3. Do not let a partial
    // save replace a working profile, or echo it as a reset.
    internal static bool CompleteBindingInput(ReadOnlySpan<byte> body)
    {
        if (body.Length < sizeof(int) ||
            BinaryPrimitives.ReadInt32LittleEndian(body) != body.Length - sizeof(int))
            return false;
        var text = body[sizeof(int)..];
        if (!ValidBindings(text)) return false;
        while (!text.IsEmpty)
        {
            int end = text.IndexOf((byte)'\n');
            if (end < 0) return false;
            var line = text[..end];
            int tab = line.IndexOf((byte)'\t');
            if (tab <= 0 || tab == line.Length - 1 || line[(tab+1)..].Contains((byte)'\t'))
                return false;
            text = text[(end+1)..];
        }
        return true;
    }

    internal byte[] CharacterMessage() => Values is {Length:Size}
        ? NativeGameOptions.Counted(Values) : S100LogBytes.Select376.ToArray();

    internal byte[] BindingMessage(int job)
    {
        // 0237294E -> 032EB9C0: Creator uses map 1. All other jobs use
        // map 0. Even an empty profile must initialize the correct map.
        byte[] message = ValidBindings(Bindings)
            ? NativeGameOptions.Counted(Bindings!,1) : S100LogBytes.Select440.ToArray();
        message[0] = job == 10 ? (byte)1 : (byte)0;
        return message;
    }
}

internal sealed record NativeGameOptions
{
    internal const int MainSize = 197 * sizeof(short);
    private const int PhraseSize = 60, PageSize = 5 * PhraseSize;
    public byte[]? Main { get; init; }
    public byte[]? FirstPage { get; init; }
    public byte[]? SecondPage { get; init; }
    public uint Flags { get; init; }
    public Dictionary<int,NativeCharacterOptions>? Characters { get; init; }

    internal NativeCharacterOptions Character(int id) =>
        Characters?.GetValueOrDefault(id) ?? new NativeCharacterOptions();

    internal static byte[] Counted(byte[] data,int offset=0)
    {
        var msg = new byte[offset+sizeof(int)+data.Length];
        BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(offset),data.Length);
        data.CopyTo(msg,offset+sizeof(int));
        return msg;
    }

    // The UI orders texture Low/High/Auto, effects Low/Medium/High/Auto.
    // Do not convert "high" to the same number for both. Other slots remain
    // in the native order, including the 0x7fff marker for unspecified values.
    private static bool ValidMain(ReadOnlySpan<byte> data) =>
        data.Length == MainSize &&
        BinaryPrimitives.ReadUInt16LittleEndian(data[2..]) is <= 4 or 0x7fff &&
        BinaryPrimitives.ReadUInt16LittleEndian(data[(41*2)..]) is <= 2 or 0x7fff &&
        BinaryPrimitives.ReadUInt16LittleEndian(data[(3*2)..]) is <= 3 or 0x7fff;

    // Graphic combo 109 stores its item data in account short 1 (01FCE2D6).
    // 0386FB20 / 03A83DA0 cap the display by the current actor, never by level.
    // An unspecified slot retains its own bits from the stock template.
    internal byte WithCareerEffect(byte flags,byte grow)
    {
        if (!ValidMain(Main)) return flags;
        // N2 0336D9FF / 0336B899 write inverted bits 3 and 4 back to options
        // 55 and 74 for the local actor. N343 0305771C uses the same bits.
        // Each checkbox is independent of combo 109, including when unset.
        ushort fullBody=BinaryPrimitives.ReadUInt16LittleEndian(Main.AsSpan(55*sizeof(short)));
        if (fullBody==0) flags|=0x08;
        else if (fullBody==1) flags&=0xf7;
        ushort awakened=BinaryPrimitives.ReadUInt16LittleEndian(Main.AsSpan(74*sizeof(short)));
        if (awakened==0) flags|=0x10;
        else if (awakened==1) flags&=0xef;
        int requested=BinaryPrimitives.ReadUInt16LittleEndian(Main.AsSpan(2));
        if (requested==0x7fff) return flags;
        int max=((grow>>4)&7) switch { 3=>3, 2=>2, _=>(grow&15)!=0 ? 1 : 0 };
        int choice=Math.Min(requested,max);
        return (byte)((flags&~0x62) | (choice switch {3=>0x40,2=>0x20,1=>2,_=>0}));
    }

    // Each of the five quick phrases is a terminated local-encoding string.
    // Discard the previous contents of a slot beyond its current terminator.
    private static byte[]? PhrasePage(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != PageSize) return null;
        byte[] page = new byte[PageSize];
        for (int pos=0;pos<PageSize;pos+=PhraseSize)
        {
            var slot=bytes.Slice(pos,PhraseSize);
            int count=slot.IndexOf((byte)0);
            if (count<0) return null;
            slot[..count].CopyTo(page.AsSpan(pos));
        }
        return page;
    }

    // N173 (0305F310) reads three U32-counted blocks, then a U32 bit field.
    // A first login uses the client's own default path at 032EFCC8.
    internal byte[] AccountMessage()
    {
        byte[] message=new byte[MainSize+2*PageSize+16];
        var dst=message.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(dst,MainSize);
        if (ValidMain(Main)) Main!.CopyTo(dst[4..]);
        else
            for (int i=4;i<MainSize+4;i+=2)
                BinaryPrimitives.WriteInt16LittleEndian(dst[i..],short.MaxValue);
        int pos=4+MainSize;
        foreach(byte[]? bytes in new[]{FirstPage,SecondPage})
        {
            BinaryPrimitives.WriteInt32LittleEndian(dst[pos..],PageSize);
            if (PhrasePage(bytes) is {} page) page.CopyTo(dst[(pos+4)..]);
            pos+=4+PageSize;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(dst[pos..],Flags);
        return message;
    }

    // Return this instance on duplicate or invalid input. No partial mutation:
    // follow-up saves cannot publish changes rejected by a failed disk write.
    internal NativeGameOptions WithInput(ushort op,int? id,ReadOnlySpan<byte> body)
    {
        if (op==1932)
        {
            // 002C1C70, 002C1F10. Two native choices, each with a "set" bit.
            if (body.Length!=2 || body[0]>1 || body[1]>1) return this;
            uint bit=1u<<body[0];
            uint flags=(Flags & ~bit) | (bit<<16) | (body[1]==1 ? bit : 0u);
            return flags==Flags ? this : this with { Flags=flags };
        }
        int offset=op==368 ? 1 : 0;
        if (body.Length<offset+4 ||
            BinaryPrimitives.ReadInt32LittleEndian(body[offset..])!=body.Length-offset-4) return this;
        var block=body[(offset+4)..];
        if (op==197)
            return !ValidMain(block) || block.SequenceEqual(Main) ? this : this with { Main=block.ToArray() };
        if (op==368)
        {
            if (body[0]>1 || PhrasePage(block) is not {} page) return this;
            if (page.AsSpan().SequenceEqual(body[0]==0 ? FirstPage : SecondPage)) return this;
            return body[0]==0 ? this with { FirstPage=page } : this with { SecondPage=page };
        }
        if (!id.HasValue) return this;
        var old=Character(id.Value);
        NativeCharacterOptions changed;
        if (op==439 && block.Length==NativeCharacterOptions.Size && !block.SequenceEqual(old.Values))
            changed=old with { Values=block.ToArray() };
        else if (op==198 && NativeCharacterOptions.ValidBindings(block) && !block.SequenceEqual(old.Bindings))
            changed=old with { Bindings=block.ToArray() };
        else return this;
        var next=Characters==null ? new Dictionary<int,NativeCharacterOptions>() : new(Characters);
        next[id.Value]=changed;
        return this with { Characters=next };
    }
}

public sealed partial class CharStore
{
    internal NativeGameOptions ReadNativeOptions(string account)
    {
        lock(_gate) return _file.NativeOptions?.GetValueOrDefault(account) ?? new NativeGameOptions();
    }

    internal bool SaveNativeOptions(string account, int? character, ushort op,byte[] body)
    {
        if (PostgresUp || string.IsNullOrEmpty(account)) return false;
        lock(_gate)
        {
            if (character.HasValue
                ? !_file.Characters.Any(r=>r.Id==character.Value && r.AccountId==account)
                : !_file.Accounts.Any(a=>a.Id==account)) return false;
            var old=_file.NativeOptions?.GetValueOrDefault(account) ?? new NativeGameOptions();
            var updated=old.WithInput(op,character,body);
            if (ReferenceEquals(old,updated)) return false;
            var next=_file.Stage();
            next.NativeOptions=_file.NativeOptions==null ? new(StringComparer.Ordinal)
                : new(_file.NativeOptions,StringComparer.Ordinal);
            next.NativeOptions[account]=updated;
            SaveFile(next);
            return true;
        }
    }

    private static void DropCharacterOptions(FileDb next,CharRow row)
    {
        if (next.NativeOptions?.GetValueOrDefault(row.AccountId) is not {Characters:{} slots} old ||
            !slots.ContainsKey(row.Id)) return;
        var kept=new Dictionary<int,NativeCharacterOptions>(slots);
        kept.Remove(row.Id);
        next.NativeOptions=new(next.NativeOptions,StringComparer.Ordinal)
        {
            [row.AccountId]=old with {Characters=kept.Count==0 ? null : kept}
        };
    }
}

public sealed partial class GameServer
{
    private async Task SendAccountOptionsAsync(Stream stream,GameSession s)
    {
        if (_store.PostgresUp || !s.Authed || string.IsNullOrEmpty(s.Account) ||
            s.NativeOptionsAccount==s.Account) return;
        var account=s.Account;
        await SendAsync(stream,s,0,173,_store.ReadNativeOptions(account).AccountMessage(),"account-options173");
        s.NativeOptionsAccount=account;
    }

    private async Task SendCharacterOptionsAsync(Stream stream,GameSession s)
    {
        // Reconnect may skip the roster. Keep account data separate from the
        // per-character table and hotkeys even when all GM activities are off.
        await SendAccountOptionsAsync(stream,s);
        if (!CurrentPlayer(s) || s.Selected is not {} row) return;
        var saved=_store.PostgresUp ? new NativeCharacterOptions()
            : _store.ReadNativeOptions(row.AccountId).Character(row.Id);
        await SendAsync(stream,s,0,376,saved.CharacterMessage(),"select-376");
        await SendAsync(stream,s,0,440,saved.BindingMessage(row.Job),"select-440");
    }

    // 0336AD2E and 0336B62E consume one appearance byte after the disguise
    // and the following 18 bytes. Do this BEFORE variable names, equipment and pets.
    private const int CareerEffectIndex=582+5+18;
    private void WriteCareerEffect(byte[] template,CharRow? row)
    {
        if (row==null || _store.PostgresUp || template.Length!=637) return;
        template[CareerEffectIndex]=_store.ReadNativeOptions(row.AccountId)
            .WithCareerEffect(template[CareerEffectIndex],template[156]);
    }

    // N343 (0307F726 -> 03057650) takes the scene actor's U16 and that same byte.
    private async Task SendCareerEffectAsync(Stream stream,GameSession s,CharRow row,NativeGameOptions previous)
    {
        var saved=_store.ReadNativeOptions(row.AccountId);
        byte flags=S100LogBytes.TownUserInfo637[CareerEffectIndex];
        byte grow=CharStore.GetGrowType(row);
        byte value=saved.WithCareerEffect(flags,grow);
        if (value==previous.WithCareerEffect(flags,grow)) return;
        byte[] message={(byte)row.Id,(byte)(row.Id>>8),value};
        await SendAsync(stream,s,0,343,message,"career-effect343");
        if (s.Phase!="Town") return;
        foreach (var other in _online.Values.Where(p=>p!=s && p.KnownTownActors.ContainsKey(row.Id)).ToArray())
        {
            if (s.Selected?.Id!=row.Id || !CurrentPlayer(s)) return;
            if (CurrentPlayer(other) && SharesTown(s,other))
                await SendToSessionAsync(other,0,343,message,"peer-career-effect343");
        }
    }

    private async Task SaveNativeOptionsAsync(Stream stream,GameSession s,ushort op,byte[] body)
    {
        if (_store.PostgresUp || !s.Authed || string.IsNullOrEmpty(s.Account)) return;
        if (s.Selected!=null)
        {
            if (!CurrentPlayer(s)) return;
        }
        else if (op is 198 or 439 || s.Phase!="CharacterList" || s.NativeOptionsAccount!=s.Account) return;
        if (op == 198 && !NativeCharacterOptions.CompleteBindingInput(body))
        {
            await ActivityFeedbackAsync(stream,s,"快捷键设置未完整收到，已保留上次设置。请重新保存。");
            return;
        }
        var selected = s.Selected;
        var before=op==197 && selected!=null ? _store.ReadNativeOptions(selected.AccountId) : null;
        bool changed;
        try { changed = _store.SaveNativeOptions(s.Account,selected?.Id,op,body); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Write($"settings not committed op={op}, {ex.GetType().Name}");
            if (CurrentPlayer(s)) await ActivityFeedbackAsync(stream,s,"游戏设置未能保存，请确认存档目录可写后再保存。");
            return;
        }
        if (changed && before!=null && selected!=null && s.Selected?.Id==selected.Id && CurrentPlayer(s))
            await SendCareerEffectAsync(stream,s,s.Selected,before);
        // 044202F1 applies the edit before 04420361 sends C198. N440 is a
        // full mode reload (03062300), not a save confirmation. Replaying
        // it here races subsequent edits. Only select-440 loads a profile.
        if (op != 198 || !changed || selected == null || !CurrentPlayer(s) || s.Selected?.Id != selected.Id)
            return;
        var saved = _store.ReadNativeOptions(selected.AccountId).Character(selected.Id);
        if (saved.Bindings==null || !body.AsSpan(4).SequenceEqual(saved.Bindings))
            await ActivityFeedbackAsync(stream,s,"快捷键设置回读不一致，请重新保存。");
    }
}
