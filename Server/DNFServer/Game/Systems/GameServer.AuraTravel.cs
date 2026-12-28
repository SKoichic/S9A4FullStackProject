using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace FreshRoot;

public sealed partial class GameServer
{
    private sealed record AuraDestination(uint Town,byte Area,int Level);
    private sealed record AuraTravelData(long[] Auras,AuraDestination[] Destinations);
    private static readonly Lazy<AuraTravelData> AuraTravel=new(()=>{
        var asm=typeof(GameServer).Assembly;
        using var input=asm.GetManifestResourceStream(asm.GetManifestResourceNames().Single(n=>n.EndsWith("aura-travel.json")))!;
        var travel=JsonSerializer.Deserialize<AuraTravelData>(input)!;
        return travel with { Auras = [..travel.Auras,..ModCatalog.Data.Travel] };
    });
    private async Task AuraTravelAsync(Stream stream,GameSession s,byte[] body)
    {
        // CN100 C462 has three callers. The first two words are optional player
        // and NPC IDs. A minimap click omits both; a player omits the entire tail.
        // 0235CF55 成功路径关闭操作窗。失败路径 0235CFA2 另读 U32，
        // 仅特定错误会格式化附加值，普通拒绝未携带数值原因。
        async Task Deny(string reason)
        {
            await SendAsync(stream,s,1,462,[..Packets.Fail(20),0,0,0,0],"aura-travel-denied462");
            if(CurrentPlayer(s) && s.Phase=="Town") await ActivityFeedbackAsync(stream,s,reason);
        }
        bool owner=CurrentPlayer(s)&&s.Phase=="Town";
        if(!owner || body.Length!=18)
        {
            _log.Write("DIAG aura-travel rejected invalid owner or request");
            await Deny("请在城镇重新打开光环传送窗口。");
            return;
        }
        var aura=CharStore.GetWornAvatars(s.Selected!).SingleOrDefault(a=>a.Slot==9);
        uint town=BitConverter.ToUInt32(body,8);byte area=body[12];ushort x=BitConverter.ToUInt16(body,13),y=BitConverter.ToUInt16(body,15);
        if(!AuraTravel.Value.Auras.Contains(aura.ItemId))
        {
            await Deny("请先穿戴具有城镇传送功能的光环。");
            return;
        }
        uint actor=BitConverter.ToUInt32(body,0),npc=BitConverter.ToUInt32(body,4);
        bool byPlayer=actor!=uint.MaxValue, byNpc=npc!=uint.MaxValue;
        var landing=new TownResume(town,area,x,y,body[17]);
        if(byPlayer)
        {
            // 034B88B9: a zero-extended actor ID, then 14 FF bytes. Never trust
            // a position from a player request or reveal private map coordinates.
            if(actor is 0 or >=ushort.MaxValue || body.AsSpan(4).IndexOfAnyExcept((byte)255)>=0 ||
               !_online.TryGetValue((int)actor,out var peer) || !CurrentPlayer(peer) ||
               peer==s || peer.Phase!="Town" || peer.GamePort!=s.GamePort ||
               !SameActiveParty(s,peer) && !SeesScenePlayer(peer,s,(int)actor))
            {
                await Deny("目标玩家不在当前频道的可见城镇或队伍中。");
                return;
            }
            landing=new TownResume(peer.Town,peer.Area,peer.X,peer.Y,peer.Dir);
            if((landing.Town,landing.Area)==(38,1) || peer.SpecialRunPartyId!=0 ||
               !CanUseTownResume(peer,landing.Town) || BladeSongRestricted(peer) ||
               peer.Selected?.Id!=(int)actor || !CurrentPlayer(peer) || peer.Phase!="Town" ||
               (peer.Town,peer.Area,peer.X,peer.Y)!=(landing.Town,landing.Area,landing.X,landing.Y))
            {
                await Deny("目标玩家已移动或所在区域不可传送。");
                return;
            }
        }
        if(EmpireArenaAreaDenial(s,landing.Town,landing.Area) is { } denial)
        {
            await Deny(denial);
            return;
        }
        // The dedicated tag hall does not accept aura transfers, even on Type 39.
        if(landing.Town==48 && landing.Area==0)
        {
            await Deny("帝国竞技场大厅不支持光环传送。");
            return;
        }
        // Keep the original destinations for bare coordinate requests. A named
        // target always goes through the public-town and target checks below.
        var destination=byPlayer || byNpc ? null :
            AuraTravel.Value.Destinations.SingleOrDefault(d=>d.Town==town&&d.Area==area);
        if(destination!=null)
        {
            if(x>short.MaxValue || y>short.MaxValue || body[17]>7)
            {
                await Deny("当前目的地不可用，请重新选择。");
                return;
            }
            if(s.Selected!.Level<destination.Level)
            {
                await Deny($"达到 {destination.Level} 级后才能传送到这里。");
                return;
            }
        }
        else
        {
            string reason="请在普通频道的城镇使用光环传送。";
            if(!CanUseTownResume(s,landing.Town) || s.SpecialRunPartyId!=0 || BladeSongRestricted(s) ||
               landing.PublicAuraLanding(s.Selected!,AccelerationRoadStage(s,s.Selected),out reason,
                   npc,byPlayer) is not {} admitted)
            {
                _log.Write($"DIAG aura-travel rejected destination town={landing.Town} area={landing.Area}");
                await Deny(reason);
                return;
            }
            landing=admitted;
        }
        s.SeriaWarpTown=0;
        s.Town=landing.Town;s.Area=landing.Area;s.X=landing.X;s.Y=landing.Y;s.Dir=landing.Dir;

        RememberPublicTown(s);
        await SendAsync(stream,s,1,462,Packets.Ack(),"aura-travel462");
        await TownBurstAsync(stream,s);
        await SyncTownPresenceAsync(s,36,Array.Empty<byte>());
        _log.Write($"DIAG aura-travel accepted char={s.Selected!.Id} town={s.Town} area={s.Area} x={s.X} y={s.Y}");
    }
}
