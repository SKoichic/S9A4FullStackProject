using System;
using System.Collections.Generic;

namespace FreshRoot;

public static partial class Packets
{
	// B1-only roster projection: identity, name, job/branch, level, and saved
	// favorite slot. Gameplay projections (equipment, avatars, quests, social
	// state) remain deliberately absent until their ordering batches exist.
	internal static byte[] RosterFromMySql(MySqlRosterSnapshot snapshot)
	{
		if (snapshot == null)
			throw new ArgumentNullException(nameof(snapshot));
		IReadOnlyList<MySqlCharacter> chars = snapshot.DisplayCharacters;
		List<byte> list = new List<byte>(checked(25 + chars.Count * 70));
		PutU8(list, 2);
		PutU8(list, (byte)chars.Count);
		PutU8(list, 5);
		ushort capacity = checked((ushort)Math.Max(chars.Count, snapshot.Roster.Capacity));
		Wire.PutU16(list, capacity);
		Wire.PutU16(list, capacity);
		Wire.PutU16(list, (ushort)chars.Count);
		Wire.PutU32(list, 0u);
		Wire.PutU16(list, (ushort)chars.Count);
		Dictionary<int, byte> favoriteByCharacter = new Dictionary<int, byte>();
		if (snapshot.Order != null)
		{
			foreach (KeyValuePair<int, int> item in snapshot.Order.Favorites)
				favoriteByCharacter[item.Value] = checked((byte)item.Key);
		}
		for (int i = 0; i < chars.Count; i++)
		{
			MySqlCharacter character = chars[i];
			Wire.PutU16(list, (ushort)i);
			PutStr32Gbk(list, character.Name);
			PutU8(list, 0);
			PutU8(list, 0);
			PutU8(list, checked((byte)character.Job));
			PutU8(list, checked((byte)(character.GrowType & 0xFF)));
			PutU8(list, checked((byte)character.Level));
			PutZ(list, 2);
			PutU8(list, 0);
			Wire.PutU32(list, 0u);
			PutZ(list, 4);
			PutU64(list, 0uL);
			Wire.PutU32(list, 0u);
			Wire.PutU32(list, 0u);
			PutU8(list, 0);
			Wire.PutU32(list, 0u);
			Wire.PutU32(list, 0u);
			PutU8(list, 0);
			PutU8(list, 0);
			PutU8(list, 0);
			PutU8(list, 4);
			PutZ(list, 17);
			PutU8(list, 0);
			PutZ(list, 4);
			Wire.PutU32(list, 0u);
			Wire.PutU16(list, 1);
			PutU8(list, favoriteByCharacter.TryGetValue(character.CharacterId, out byte slot) ? slot : (byte)0);
			PutZ(list, 2);
		}
		PutU8(list, 1);
		PutU8(list, 0);
		Wire.PutU32(list, 0u);
		Wire.PutU32(list, 0u);
		return list.ToArray();
	}
}
