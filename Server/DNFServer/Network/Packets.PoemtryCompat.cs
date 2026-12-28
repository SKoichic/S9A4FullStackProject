using System;
using System.Collections.Generic;

namespace FreshRoot;

// 适配 poemtry 新功能模块时补入的公共探针（与 S9A4 现有 Packets 共用 partial 类）。
public static partial class Packets
{
    // 修炼道场：副本 5000 的唯一房间地图 36250。
    public const uint TrainingRoomDungeon = 5000u;
    public const uint TrainingRoomMap = 36250u;
    public static bool IsTrainingRoom(uint dungeonId) => dungeonId == TrainingRoomDungeon;

    // 时装 actor 行（旧 123B 布局）在 offset 30 处为 U32 插槽块长度；带孔时行尾向后扩展 sockLen 字节。
    public static int ActorAvatarRowLength(byte[] packet, int offset)
    {
        if (offset + 34 > packet.Length) return 123;
        uint sockLen = BitConverter.ToUInt32(packet, offset + 30);
        return sockLen <= 30 ? 123 + (int)sockLen : 123;
    }

    public static bool HasNativeDungeonRooms(uint dungeonId) => DungeonRooms(dungeonId) is { Length: > 0 };
    public static bool HasCuratedRoom(uint mapId) => StartMapRooms.ContainsKey(mapId);

    // VariousBuff（增益/状态图标）：473 写入或更新一行，474 移除一行。
    public static byte[] VariousBuff473(uint buffId, uint value)
    {
        var list = new List<byte> { 1 };
        Wire.PutU32(list, buffId);
        Wire.PutU32(list, value);
        Wire.PutU32(list, 0);
        Wire.PutU32(list, 0);
        return list.ToArray();
    }

    public static byte[] VariousBuff474(uint buffId)
    {
        var list = new List<byte> { 1 };
        Wire.PutU32(list, buffId);
        return list.ToArray();
    }

    // 角色服务快照 N897 (77B)：U8(1)+U16(1)+U16(0) 头 + 8 行 [U32(0), U32(到期unix), U8(已用)]。
    public static byte[] PremiumServicesSnapshot(IReadOnlyDictionary<byte, long> deadlines, long now, byte[]? used = null)
    {
        byte[] body = new byte[77];
        body[0] = 1;
        body[1] = 1;
        for (byte slot = 0; slot < 8; slot++)
        {
            long expiry = 0L;
            if (deadlines != null && deadlines.TryGetValue(PremiumContracts.ServiceKey(slot), out long value) && value > now)
                expiry = Math.Min(value, uint.MaxValue);
            BitConverter.GetBytes((uint)expiry).CopyTo(body, 5 + slot * 9 + 4);
            if (used != null && slot < used.Length) body[5 + slot * 9 + 8] = used[slot];
        }
        return body;
    }
}
