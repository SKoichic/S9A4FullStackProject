using System.Collections.Generic;

namespace FreshRoot;

// Read-only creation catalog used by the B3 item initializer.
public sealed partial class CharStore
{
	internal static IReadOnlyList<(int EquipSlot, uint ItemId)> NewCharacterEquipment(int job, byte growType)
		=> CreationEquipment(job, growType);
}
