#nullable enable
namespace FreshRoot;

internal static partial class OperationHope
{
    internal sealed partial class Run
    {
        // poemtry 组队希望：队伍成员、席位、人数与金币结算状态。
        internal GameSession[] Group=[];
        internal ushort[] Roster=[];
        internal uint Count;
        internal int Gold;
    }
}
