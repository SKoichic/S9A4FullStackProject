using System;

namespace FreshRoot;

// C39. Both long writers put n records (u16, u16, u64, u16) after byte 30.
// 03768FE5 writes an object report without the loop. Keep its flag at 37.
// Only move the tail for the same complete frames accepted by the trial.
internal static class CombatDeathFrame
{
    private static int DetailBytes(byte[] body) =>
        AwakeningTrial.DeathFrame(body) ? 14 * body[30] : 0;

    internal static bool ActorFlag(byte[] body) =>
        body.Length >= 38 && body[37 + DetailBytes(body)] == 0;

    // 实测有怪物的旗标位为 1（击杀方式不同），只挡明确的物件或残缺回报。
    internal static bool LivingActor(byte[] body) =>
        body.Length >= 38 && (ActorFlag(body) || body[37] is 0 or 1);

    internal static bool UnownedExit(byte[] body) =>
        body.Length > 68 && body[68 + DetailBytes(body)] == 7 &&
        BitConverter.ToUInt16(body,4) == ushort.MaxValue;
}
