using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    // Native client 4B8B136 registers with {U16 kind=0,U16 size=13,
    // U32 source,U32 destination,U8 compressed=0}; both IDs are its login ID.
    // 4B8B775 sends kind=2 keepalives. 4B8B89D..4B8B8A3 explicitly
    // sets data kind=1 before compression/send. Data is delivered
    // to 4341D30, which checks destination@8 before consuming the peer payload.
    private sealed class RelayConnection(GameSession owner, TcpClient client)
    {
        public GameSession Owner { get; } = owner;
        public TcpClient Client { get; } = client;
        public SemaphoreSlim WriteGate { get; } = new(1, 1);
        public volatile bool Closed;
    }
    private readonly ConcurrentDictionary<uint, RelayConnection> _relayClients = new();
    // B 自由决斗退场清理使用；1.2 原生中继不缓存待转发帧。
    private readonly ConcurrentDictionary<uint, ConcurrentQueue<byte[]>> _pendingDuelRelayFrames = new();
    private readonly SemaphoreSlim _relayCapacity = new(64, 64);
    private int _relayRejectedHeaders;

    public Task RunRelayAsync(TcpListener listener, CancellationToken ct, Action? cancelHost = null)
        => ConnectionTasks.ListenAsync(listener, _log, "relay", ct, AdmitRelayAsync, cancelHost);

    private Task AdmitRelayAsync(TcpClient client, CancellationToken ct) =>
        _relayCapacity.Wait(0) ? HandleRelayAsync(client, ct) : Task.CompletedTask;

    private static async Task<byte[]> ReadRelayFrameAsync(Stream stream, CancellationToken ct, byte[]? header = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        header ??= new byte[13];
        await stream.ReadExactlyAsync(header, timeout.Token);
        int length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2));
        if (length < 13 || length > 8192) throw new InvalidDataException("relay frame bounds");
        // 纯表头帧在本轮内消费，下一轮读取会覆盖复用区。带正文的转发帧仍独立持有数据。
        if (length == 13) return header;
        byte[] frame = new byte[length];
        header.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(13), timeout.Token);
        return frame;
    }

    // 中继不持有角色命令锁。只保存转发所需的值，不跨等待解引用可被 C7、断线清空的 Selected。
    private readonly record struct RelayActor(int Visit,int Id,string Account,uint Party,int Port,uint Dungeon,long Entered,
        string Phase,uint Map,int Room);
    private readonly record struct RelayRoute(RelayConnection Link,RelayActor Actor);

    // 与各自排队时相比，不要求两名队员的地图、房间或进图时刻相同。
    private static bool SameRelayVisit(GameSession session,in RelayActor actor) =>
        !session.Closing && session.Authed && session.Account==actor.Account && session.GamePort==actor.Port &&
        session.Selected?.Id==actor.Id && session.PartyId==actor.Party &&
        session.DungeonId==actor.Dungeon && session.DungeonEnteredAt.UtcTicks==actor.Entered &&
        session.Phase==actor.Phase && session.MapId==actor.Map && session.Room==actor.Room &&
        Volatile.Read(ref session.RelayVisit)==actor.Visit;

    private bool TryRelayActor(GameSession session,out RelayActor actor)
    {
        actor=default;
        int visit=Volatile.Read(ref session.RelayVisit);
        if (session.Closing || !session.Authed || session.Selected is not { } row || row.AccountId!=session.Account ||
            !_online.TryGetValue(row.Id,out var live) || live!=session) return false;
        actor=new(visit,row.Id,row.AccountId,session.PartyId,session.GamePort,session.DungeonId,
            session.DungeonEnteredAt.UtcTicks,session.Phase,session.MapId,session.Room);
        return !session.Closing && session.Selected?.Id==row.Id && Volatile.Read(ref session.RelayVisit)==visit;
    }

    private GameSession? FindRelayOwner(uint peer, string address) => _online.Values.FirstOrDefault(s =>
        (uint)s.Peer == peer && s.RemoteAddress == address && TryRelayActor(s,out _));

    private bool RelayMembers(GameSession from, RelayActor source, RelayRoute route)
    {
        var to=route.Link.Owner;
        if (from==to || source.Party==0 || source.Party!=route.Actor.Party ||
            source.Port!=route.Actor.Port || source.Dungeon!=route.Actor.Dungeon ||
            !TryRelayActor(from,out var sender) || sender!=source ||
            !TryRelayActor(to,out var receiver) || receiver!=route.Actor) return false;
        var members=_parties.Members(source.Party);
        return members.Contains((sender.Account,(uint)sender.Id)) && members.Contains((receiver.Account,(uint)receiver.Id));
    }

    private async Task HandleRelayAsync(TcpClient client, CancellationToken ct)
    {
        uint identity = 0;
        RelayConnection? connection = null;
        string remote = "?";
        int received = 0, forwarded = 0, heartbeats = 0, missing = 0, denied = 0;
        try
        {
            remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
            try
            {
                var stream = client.GetStream();
                byte[] first = await ReadRelayFrameAsync(stream, ct);
                identity = BinaryPrimitives.ReadUInt32LittleEndian(first.AsSpan(4));
                var owner = FindRelayOwner(identity, ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString());
                if (first.Length != 13 || BinaryPrimitives.ReadUInt16LittleEndian(first) != 0 || first[12] != 0 ||
                    identity == 0 || BinaryPrimitives.ReadUInt32LittleEndian(first.AsSpan(8)) != identity ||
                    owner == null || !TryRelayActor(owner,out var registered))
                    throw new InvalidDataException("relay registration rejected");
                connection = new RelayConnection(owner, client);
                if (!_relayClients.TryAdd(identity, connection)) throw new InvalidDataException("relay identity already connected");
                _log.Write($"DIAG relay-registered peer={identity} char={registered.Id} remote={remote}");
                uint auditedMap=0;int auditCount=0;
                byte[] relayHeader = new byte[13];
                // 主连接已退出时唤醒本中继的读取和排队等待，已开始的写入仍用原时限。
                using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct, owner.RelayReadStop);
                while (!reading.IsCancellationRequested && TryRelayActor(owner,out _))
                {
                    byte[] frame = await ReadRelayFrameAsync(stream, reading.Token, relayHeader);
                    ushort kind = BinaryPrimitives.ReadUInt16LittleEndian(frame);
                    uint source = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4));
                    uint target = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(8));
                    if (kind == 2 && frame.Length == 13 && source == 0 && target == 0 && frame[12] == 0) { heartbeats++; continue; }
                    bool active=TryRelayActor(owner,out var sender);
                    if (++received <= 4)
                        _log.Write($"DIAG relay-received peer={identity} kind={kind} source={source} target={target} bytes={frame.Length} compressed={frame[12]}");
                    if (kind != 1 || frame.Length == 13 || source != identity || frame[12] > 1)
                    {
                        if (Interlocked.Increment(ref _relayRejectedHeaders) <= 16)
                            _log.Write($"DIAG relay-rejected-header peer={identity} bytes={frame.Length} header13={Convert.ToHexString(frame.AsSpan(0,13))}");
                        throw new InvalidDataException("relay data header rejected");
                    }
                    // 完整数据帧进入分派时取发送方。发现帧在第一次等待前固定所有目标及各自的选角、房间。
                    if (!active) { ++denied; continue; }
                    RelayRoute direct = default;
                    RelayRoute[]? destinations = null;
                    bool discovery = target == 0;
                    if (discovery)
                    {
#if CN100_SHORTCUTS
                        // Local actors have no relay account. Consume only the discovery
                        // envelope here. The local client and service agree the live slots
                        // over their own pipe, never by forwarding a bootstrap to self.
                        if (sender.Party==0 && ObserveCompanionDiscovery(owner,sender,frame)) continue;
#endif
                        var members = _parties.Members(sender.Party);
                        int sourceSlot = members.FindIndex(m => m.Item1 == sender.Account && m.Item2 == (uint)sender.Id);
                        // Captured 34-byte bootstrap: native type2, payload size12,
                        // source slot@20 (4B88E65), stream slot0@21. This is the
                        // bounded initial discovery control, not arbitrary data.
                        if (members.Count < 2 || members.Count > 4 || frame.Length != 34 || frame[12] != 0 ||
                            frame[13] != 2 || BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(18)) != 12 ||
                            sourceSlot < 0 || frame[20] != sourceSlot || frame[21] != 0)
                        {
                            if (++missing <= 4) _log.Write($"DIAG relay-drop-bootstrap source={identity} party={sender.Party} sourceSlot={sourceSlot}");
                            continue;
                        }
                        destinations = members.Where(m => m.Item1 != sender.Account)
                            .Select(m => _online.TryGetValue((int)m.Item2, out var member) &&
                                _relayClients.TryGetValue((uint)member.Peer, out var link) && link.Owner == member &&
                                TryRelayActor(member,out var actor) && actor.Account==m.Item1 && (uint)actor.Id==m.Item2
                                ? new RelayRoute(link,actor) : (RelayRoute?)null)
                            .Where(route => route.HasValue).Select(route => route.GetValueOrDefault()).ToArray();
                        if (received <= 4)
                            _log.Write($"DIAG relay-bootstrap-routing source={identity} slot={sourceSlot} party={sender.Party} targets=[{string.Join(",",destinations.Select(d=>d.Link.Owner.Peer))}]");
                    }
                    else if (!_relayClients.TryGetValue(target, out var targetLink) || !TryRelayActor(targetLink.Owner,out var targetActor))
                    {
                        if (++missing <= 4)
                            _log.Write($"DIAG relay-drop-target peer={identity} target={target} connected=[{string.Join(",",_relayClients.Keys.Order())}]");
                        continue;
                    }
                    else direct=new RelayRoute(targetLink,targetActor);
                    int targetCount = destinations?.Length ?? 1;
                    for (int i = 0; i < targetCount; i++)
                    {
                    var route = destinations == null ? direct : destinations[i];
                    var destination = route.Link;
                    target = (uint)destination.Owner.Peer;
                    await destination.WriteGate.WaitAsync(reading.Token);
                    try
                    {
                        // Re-check membership after acquiring the writer so a queued
                        // frame cannot be forwarded after either player leaves.
                        if (!RelayMembers(owner,sender,route))
                        {
                            if (++denied <= 4)
                                _log.Write($"DIAG relay-drop-members source={identity} target={target} fromChar={owner.Selected?.Id} toChar={destination.Owner.Selected?.Id} parties={owner.PartyId}/{destination.Owner.PartyId} ports={owner.GamePort}/{destination.Owner.GamePort} phases={owner.Phase}/{destination.Owner.Phase} dungeons={owner.DungeonId}/{destination.Owner.DungeonId}");
                            continue;
                        }
                        // 目标主会话仍可在线，但排队时捕获的中继可能已经退出。旧帧不改投新连接。
                        if (destination.Closed) { ++missing; continue; }
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeout.CancelAfter(TimeSpan.FromSeconds(3));
                        byte[] outgoing = frame;
                        if (discovery)
                        {
                            outgoing = (byte[])frame.Clone();
                            BinaryPrimitives.WriteUInt32LittleEndian(outgoing.AsSpan(8), target);
                        }
                        if(sender.Phase=="Dungeon"){
                            if(auditedMap!=sender.Map){auditedMap=sender.Map;auditCount=0;}
                            if(auditCount++<16){var slots=_parties.Members(sender.Party);int fromSlot=slots.FindIndex(m=>m.Item2==(uint)sender.Id);int toSlot=slots.FindIndex(m=>m.Item2==(uint)route.Actor.Id);
                             _log.Write($"DIAG combat-relay party={sender.Party} dungeon={sender.Dungeon} map={sender.Map} sourceChar={sender.Id} sourcePeer={identity} sourceSlot={fromSlot} targetChar={route.Actor.Id} targetPeer={target} targetSlot={toSlot} compressed={outgoing[12]} bytes={outgoing.Length} payload64={Convert.ToHexString(outgoing.AsSpan(13,Math.Min(64,outgoing.Length-13)))} sha256={Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(outgoing))}");
                            }
                        }
                        // 诊断写入也可能等待。退出或重选发生在此期间时，不能向后来的角色续发旧帧。
                        if (!SameRelayVisit(owner,sender) || !SameRelayVisit(destination.Owner,route.Actor)) { ++denied; continue; }
                        try
                        {
                            await destination.Client.GetStream().WriteAsync(outgoing, timeout.Token);
                        }
                        catch (Exception ex) when (destination.Closed && !ct.IsCancellationRequested &&
                            !timeout.IsCancellationRequested &&
                            (ex is IOException or SocketException or InvalidOperationException or OperationCanceledException))
                        {
                            // 目标在检查之后关闭。原锁仍由 finally 释放，不重发、不连带关闭发送方。
                            ++missing;
                            continue;
                        }
                        if (++forwarded <= 4)
                            _log.Write($"DIAG relay-forward source={identity} target={target} bytes={frame.Length}");
                    }
                    finally { destination.WriteGate.Release(); }
                    }
                }
            }
            finally
            {
                // 先使所有旧快照失效，再关流。仍由外层按原连接撤表并归还名额。
                if (connection != null) connection.Closed = true;
                client.Dispose();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException or OperationCanceledException or ObjectDisposedException)
        { _log.Write($"DIAG relay-closed peer={identity} remote={remote} reason={ex.Message}"); }
        finally
        {
            // 外层 ServeAsync 持有连接。即使摘要输出失败，也要撤下本连接并归还名额。
            try
            {
                if (connection != null)
                {
                    try
                    {
                        _log.Write($"DIAG relay-summary peer={identity} received={received} forwarded={forwarded} heartbeats={heartbeats} missingTarget={missing} deniedMembership={denied}");
                    }
                    finally
                    {
                        ((System.Collections.Generic.ICollection<System.Collections.Generic.KeyValuePair<uint, RelayConnection>>)_relayClients)
                            .Remove(new(identity, connection));
                    }
                }
            }
            finally { _relayCapacity.Release(); }
        }
    }
}
