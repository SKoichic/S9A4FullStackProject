#nullable enable
using System.Linq;

namespace FreshRoot;

public sealed partial class GameServer
{
    internal object ClientCurrent()
    {
        var online = _online.ToArray();
        int id = 0;
        if (online.Length == 1)
        {
            var (cid, session) = online[0];
            if (session.IsLoopback && session.Stream != null && CurrentPlayer(session) &&
                session.Selected?.Id == cid && !session.ExitHandled && !session.Closing)
                id = cid;
        }
        return new { cid = id };
    }
}
