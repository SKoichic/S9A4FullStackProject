#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    private Task<HashSet<string>> ReadMySqlGameplayRewardReceiptsAsync(GameSession session, CharRow row,
        IEnumerable<string> keys)
    {
        if (_storageRuntime == null || session.MySqlSession is not { } selected ||
            row.Id != selected.Character.CharacterId || row.Id != session.MySqlSelectedCharacterId ||
            row.AccountId != selected.Character.AccountId || row.AccountId != session.Account)
            throw new MySqlDomainException("reward_receipt_owner", "Reward receipt lookup does not match the selected character.");
        return MySqlB6Repository.ReadGameplayRewardReceiptsAsync(_storageRuntime.Factory, row.AccountId, row.Id, keys);
    }
}
