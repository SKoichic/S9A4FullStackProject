using System;

namespace FreshRoot;

// poemtry 冒险团账本（AdventureLedger）并行于 S9A4 既有 AdventureAccount 模型。
// poemtry 的 AdventureData 与 S9A4 既有同名方法返回类型不同，不能重载，故改名 PoemtryAdventureData；
// 账本本体由已迁入的 AdventureEconomy.cs 等文件承载，这里只补会话读取与带账本的提交重载。
public sealed partial class CharStore
{
    private sealed record ExpeditionSnapshot(string? Raw, AdventureLedger Data, AeternaProgress? Expedition);

    private ExpeditionSnapshot PoemtryAdventureData(string account)
    {
        string? raw = AdventureRead(account);
        var data = Ledger(raw);
        return new(raw, data, data.Expedition);
    }

    private CharRow? CommitTeamAndCharacter(CharRow row, ExpeditionSnapshot team, string json, int level)
    {
        team.Data.Expedition = team.Expedition;
        return AdventureSave(row, row with { StateJson = json, Level = level }, team.Raw, team.Data);
    }
}

internal sealed partial class AdventureLedger
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AeternaProgress? Expedition { get; set; }
}
