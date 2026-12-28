#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    // The owner lookup can be inconclusive when the connection first opens.
    // Retry once on that exact connection before its first login command.
    private static void RecheckLoginOwner(GameSession s, ushort op, ref bool pending)
    {
        if (!pending || op is not (1 or 2 or 8 or 585)) return;
        pending = false;
        if (s.IsLoopback && s.LoginClient == null && !s.Authed && !s.LoginRejected &&
            s.Account == null && s.Selected == null && s.Stream is NetworkStream stream)
            s.LoginClient = SoloLogin.GameClient(stream.Socket);
    }

    // The password check precedes launching the client. C585 and a verified
    // bridge/child relationship are two ways to locate that same pending login.
    private bool BindSolo(GameSession s, string? report = null, string? requested = null, bool ipFallback = false)
    {
        if (s.LoginRejected || s.Authed || s.Account != null || s.Selected != null ||
            _pending == null || !_pending.Take(s.LoginClient, report, requested, out var account, out var mac, s.RemoteAddress, ipFallback))
            return false;
        s.Mac = mac;
        s.Account = account;
        s.Authed = true;
        _log.Write(mac.Length == 0 ? "DIAG session-account from=local-profile"
            : report == null && ipFallback ? "DIAG session-account from=pending-login-by-ip"
            : report == null ? "DIAG session-account from=verified-solo-launch"
            : report != null && AuthPending.NormalizeMac(report) == mac ? "DIAG session-account from=pending-login-by-mac"
                            : "DIAG session-account from=pending-login-by-ip");
        return true;
    }

    // C2、C585、C8 以及本机 C1 只消费同一张票。C1 必须核对指定的账号。
    private bool BindChannel(GameSession s, string remote, string? report = null, string? requested = null)
    {
        if (s.LoginRejected || s.Authed || s.Account != null || s.Selected != null ||
            _handoff == null) return false;
        bool local = _handoff.TryTakeLocal(remote, s.LoginClient, requested, out var account, out var ids);
        if (!local && (requested != null || string.IsNullOrEmpty(report) ||
            !_handoff.TryTake(report, remote, s.LoginClient, out account, out ids))) return false;
        s.Account = account;
        s.Mac = local ? string.Empty : report;
        s.Authed = true;
        s.ChannelReconnect = true;
        s.Roster = HandoffRoster(account, ids, _store.ListCharacters(account));
        _log.Write(local ? "DIAG session-account from=local-profile-handoff"
                         : "DIAG session-account from=channel-handoff");
        return true;
    }

    // C295 只改变后续名单布局。未收到新 N2 时直接 C4 仍按原序号，
    // 角色资料一律重取。增删、替换、重复或归属变化均拒绝直选，待 C8 刷新。
    private static List<CharRow> HandoffRoster(string account, int[]? ids, List<CharRow> current)
    {
        if (ids == null) return current;
        if (ids.Length != current.Count) return [];
        var byId = new Dictionary<int, CharRow>(current.Count);
        foreach (var row in current)
            if (row.AccountId != account || !byId.TryAdd(row.Id, row)) return [];
        var roster = new List<CharRow>(ids.Length);
        foreach (int id in ids)
        {
            if (!byId.Remove(id, out var row)) return [];
            roster.Add(row);
        }
        return roster;
    }

    private async Task LoginReportAsync(Stream stream, GameSession s, string remote, byte[] body)
    {
        // A late report cannot rebind an owner. Only a verified profile can
        // resolve a report without an adapter or with a placeholder.
        if (s.Account != null || s.LoginRejected) return;
        var mac = body.Length >= 20 ? AuthPending.NormalizeMac(Encoding.ASCII.GetString(body, 8, 12)) : "";
        _log.Write("DIAG op585 login-report");
        if ((body.Length != 8 && body.Length < 20) ||
            (!BindChannel(s, remote, mac) && !BindSolo(s, mac)))
        {
            s.LoginRejected = true;
            await RejectLoginListAsync(stream, s);
            return;
        }
        await FinishLoginListAsync(stream, s);
    }

    private async Task LoginListAsync(Stream stream, GameSession s)
    {
        if ((s.Authed && s.Account != null) || BindChannel(s, s.RemoteAddress ?? "") || BindSolo(s, ipFallback: true))
        {
            s.LoginListDue = null;
            await SendRosterAsync(stream, s);
            return;
        }
        // Keep reading this connection. Waiting inside C8 would block a late C585.
        // The client may request the roster immediately after a failed report.
        // Reply to C8, but do not show the same retry prompt twice.
        if (s.LoginListDue == 0 || s.LoginRejected) await RejectLoginListAsync(stream, s);
        else s.LoginListDue ??= Environment.TickCount64 + 1500;
    }

    // A rejected C585 may arrive after C8 timed out. Keep the failure reply
    // for each request, but send the two player notices only once.
    private Task RejectLoginListAsync(Stream stream, GameSession s) =>
        s.LoginListDue == 0
            ? SendAsync(stream, s, 1, 8, Packets.Fail(1), "fail-userinfo-unauth")
            : LoginRetryAsync(stream, s);

    private async Task FinishLoginListAsync(Stream stream, GameSession s)
    {
        if (!s.LoginListDue.HasValue || !s.Authed || s.Account == null) return;
        s.LoginListDue = null;
        await SendRosterAsync(stream, s);
    }

    // Before giving up at the wait deadline, retry binding once: the
    // launcher verification may have landed after the roster request, and
    // the client does not always send a C585 report before C8.
    private async Task CheckLoginWaitAsync(Stream stream, GameSession s)
    {
        if (s.Authed || s.LoginListDue is not > 0 || Environment.TickCount64 < s.LoginListDue.Value) return;
        if (BindChannel(s, s.RemoteAddress ?? "") || BindSolo(s, ipFallback: true))
        {
            await FinishLoginListAsync(stream, s);
            return;
        }
        await LoginRetryAsync(stream, s);
    }

    private async Task LoginRetryAsync(Stream stream, GameSession s)
    {
        // A zero deadline means we notified the player. We never replay create/select.
        s.LoginListDue = 0;
        await SendAsync(stream, s, 1, 8, Packets.Fail(1), "fail-userinfo-unauth");
        await ActivityFeedbackAsync(stream, s, "未能确认本次登录，请退出游戏后在启动器重新点击“开始游戏”。");
        _log.Write("DIAG login-retry 未能确认本次登录，请退出游戏后重新开始。");
    }
}
