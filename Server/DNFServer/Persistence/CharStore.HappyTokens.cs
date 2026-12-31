using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Text.Json;

namespace FreshRoot;

public sealed partial class CharStore
{
    public const long HappyTokenItem = 2681917;

    public int GetHappyTokens(string account)
    {
        if(string.IsNullOrEmpty(account))return 0;
        lock(_gate)return _file.HappyTokens.GetValueOrDefault(account);
    }

}

public sealed partial class GameServer
{
    private byte[] Wallet53(GameSession s,long cera) =>
        Packets.CeraWallet53(cera,_store.GetHappyTokens(s.Account));
}
