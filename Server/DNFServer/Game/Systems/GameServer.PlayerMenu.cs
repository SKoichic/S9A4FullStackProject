using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
namespace FreshRoot;
public sealed partial class GameServer
{
    private async Task RestoreTownPartyMembershipAsync(GameSession session)
    {
#if CN100_SHORTCUTS
        // 实际读循环在 Dispatch 之后重建本人 N2。与真人回城相同，只补一次
        // 队伍引用和本机房主，不再次发送 N24 或重新创建已经在场的队员。
        if (session.PartyId==0 && session.TownAvatarRefreshPending && session.CompanionGroup!=null)
        {
            bool owns=!_testCommandContext.Value;
            if (owns) { await _testCommandGate.WaitAsync(); _testCommandContext.Value=true; }
            try
            {
                if (session.Phase=="Town" && session.Stream is {} stream &&
                    ActiveCompanionRoster(session) is {} group &&
                    _companionViews.TryGetValue(session,out var view) && !view.Away &&
                    view.Here(session) && view.Same(group))
                {
                    await SendAsync(stream,session,0,9,CompanionNativeInfo(session,group,true),
                        "companion-appearance-restore9");
                    await SendAsync(stream,session,0,26,PartyUdp.BuildHost26(0),
                        "companion-appearance-host26");
                }
            }
            finally { if (owns) { _testCommandContext.Value=false; _testCommandGate.Release(); } }
        }
#endif
        if(session.PartyId==0)return;
        await RefreshPartyEndpointsAsync(session,includeHosts:false);
        var members=_parties.Members(session.PartyId);
        if(CurrentPlayer(session)){
            await SendToSessionAsync(session,0,9,NativePartyInfo(session,refresh:true),"appearance-party-restore9");
            session.LastUdpHostSlot=byte.MaxValue;
            await SendPartyHostAsync(session,members);
        }
    }
    private Task RefusePlayerMenuAsync(Stream stream, GameSession session, byte[] body)
    {
        // 0301FE89 一定读菜单号，0302004C 和 03020055 只有 4、13 另读一个 U32。
        byte kind=body.Length>=3 ? body[2] : (byte)0;
        byte[] result=kind is 4 or 13 ? [..Packets.Fail(18),kind,0,0,0,0] : [..Packets.Fail(18),kind];
        return SendAsync(stream,session,1,10,result,"player-menu-rejected10");
    }

    private async Task HandlePlayerMenuAsync(Stream stream, GameSession session, byte[] body)
    {
        // Native46A19B0: target U16, kind U8=15, ten reserved zero bytes.
        // NOTI7 handler3090480 reads target U16/kind U8/context U32/party U16.
        // kind15 then calls469F420 ->4696BA0 to open the pending player menu.
        Task Deny()=>RefusePlayerMenuAsync(stream,session,body);
        if (body.Length!=13 || !CurrentPlayer(session) || session.Phase!="Town") {await Deny();return;}
        if (body[2]==0) {await HandlePartyInviteAsync(session,body);return;}
        if (body[2]==10) {await HandleRaidInviteAsync(session,body);return;}
        if (body[2]!=15 || body.AsSpan(3).IndexOfAnyExcept((byte)0)>=0) {await Deny();return;}
        ushort targetId=BitConverter.ToUInt16(body,0);
        if (!_online.TryGetValue(targetId,out var target))
        {
#if CN100_SHORTCUTS
            if (await TryInspectCompanionAsync(stream, session, targetId)) return;
#endif
            await Deny();
            return;
        }
        if (!CurrentPlayer(target)) {await Deny();return;}
        bool partyMember=SameActiveParty(session,target);
        if ((!SharesTown(session,target) && !partyMember) || target.PartyId>=ushort.MaxValue)
        {await Deny();return;}
        // N2 appearance refresh can rebuild actors and drop their party pointer.
        // Rebind native membership before opening the existing teammate menu.
        if(partyMember)await RestoreTownPartyMembershipAsync(session);
        await SendPlayerMenuAsync(stream,session,targetId,target.PartyId == 0 ? ushort.MaxValue : (ushort)target.PartyId);
    }

    private async Task SendPlayerMenuAsync(Stream stream, GameSession session, ushort targetId, ushort partyNumber)
    {
        var reply = new List<byte>();
        Wire.PutU16(reply, targetId);
        reply.Add(15);
        Wire.PutU32(reply, 0);
        Wire.PutU16(reply, partyNumber);
        await SendAsync(stream, session, 0, 7, reply.ToArray(), $"player-menu7 target={targetId}");
        await SendAsync(stream,session,1,10,Packets.Ack(),"player-menu10");
    }
}
