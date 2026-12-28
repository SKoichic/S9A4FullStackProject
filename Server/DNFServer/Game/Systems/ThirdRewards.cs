using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
namespace FreshRoot;

internal static class ThirdObjects
{
    // N29 has an 18-byte room header, one actor count and 22 bytes per spawn.
    // Patch only these explicit routes. The generic story and raid placements stay unchanged.
    internal static byte[] Map(uint id,HashSet<uint> dead,(ushort,uint,byte,byte,byte,byte)[] actors,bool island)
    {
        var packet=Packets.StartMap(id,523124044u,dead,0,actors);
        if(packet.Length!=23+packet[18]*22)throw new System.IO.InvalidDataException("Unexpected room layout");
        for(int i=0;i<packet[18];i++)
        {
            int offset=19+22*i;
            ushort actor=BitConverter.ToUInt16(packet,offset+6);
            if(island)
            {
                if(LostLandCN.Team(id,actor) is {} team)
                {
                    BitConverter.GetBytes(team).CopyTo(packet,offset+17);
                    packet[offset+21]=(byte)(team==0?1:0);
                }
            }
            else if(RubyFloor03.BossAnchor(id,actor,packet[offset+13]) is {} index)
                BitConverter.GetBytes(index).CopyTo(packet,offset+2);
        }
        return packet;
    }

    internal static bool IsObjectReport(byte[] body) =>
        body.Length >= 70 && BitConverter.ToUInt16(body,4)==ushort.MaxValue &&
        body.AsSpan(6,30).IndexOfAnyExcept((byte)0)<0 && body[37]==1;
}

internal sealed partial class AdventureLedger
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public CharStore.RubyChest03 Ruby {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GameServer.GraveBook Grave {get;set;}
}

public sealed partial class CharStore
{
    internal sealed record GraveSnapshot(string Raw,AdventureLedger Ledger,GameServer.GraveBook Grave);

    internal GraveSnapshot GraveRead(string account)
    {
        var raw=AdventureRead(account);
        var ledger=Ledger(raw);
        return new(raw,ledger,ledger.Grave??new());
    }

    internal bool GraveSave(CharRow row,GraveSnapshot before,GameServer.GraveBook book)
    {
        before.Ledger.Grave=book;
        return AdventureSave(row,row,before.Raw,before.Ledger)!=null;
    }
}

public sealed partial class GameServer
{
    // QueueThirdMail 由 S9A4 既有 GameServer.PoemtryCompat.cs 承载（S9A4 邮箱 SaveAuctionState 模型），
    // poemtry 原生版依赖的 SaveMailboxState/MailMaxAttachments 暂未迁移，保持单实现。
}
