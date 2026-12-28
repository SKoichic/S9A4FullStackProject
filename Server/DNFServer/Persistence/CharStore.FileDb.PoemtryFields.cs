using System.Collections.Generic;

namespace FreshRoot;

// poemtry 存档层把冒险团账本/史诗碎片/快乐硬币挂在 FileDb 上；S9A4 既有 FileDb 无这些字段。
// 仅补字段（JSON 向后兼容：旧档缺失时取默认空集合），不改 S9A4 原有持久化结构。
public sealed partial class CharStore
{
    private sealed partial class FileDb
    {
        public Dictionary<string, string> AdventureLedgers { get; set; } = new();
        public Dictionary<string, Dictionary<uint, int>> EpicPieces { get; set; } = new();
        public Dictionary<string, int> HappyTokens { get; set; } = new();
    }
}
