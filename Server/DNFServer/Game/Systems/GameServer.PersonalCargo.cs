using System;using System.IO;using System.Threading.Tasks;
namespace FreshRoot;
public sealed partial class GameServer {
 private async Task HandlePersonalCargoMoveAsync(Stream stream,GameSession s,byte source,ushort sourceSlot,byte destination,ushort destinationSlot,uint count,uint item,byte[] body){
  bool internalMove=source==2&&destination==2;
  bool replay=GoodsReplay(s,s.Selected.Id,19,body);
  var moved=CurrentPlayer(s)&&s.Phase=="Town"&&!replay&&internalMove
   ?_store.MovePersonalCargoWithin(s.Selected,sourceSlot,destinationSlot,item,BitConverter.ToUInt32(body,14),count)
   :CurrentPlayer(s)&&s.Phase=="Town"&&!replay&&(source==0&&destination==2||source==2&&destination==0)
    ?_store.MovePersonalCargo(s.Selected,source==0,sourceSlot,destinationSlot,count,item):(Row:(CharRow)null,Slot:0);
  if(moved.Row==null){await SendAsync(stream,s,1,19,Packets.MoveItemspaceFail(2,source,destination,item),"personal-cargo-rejected19");return;}
  GoodsReplay(s,moved.Row.Id,19,body,true);
  ApplyTicketRow(s,moved.Row);
  await SendAsync(stream,s,1,19,internalMove
   ?Packets.MoveItemspaceAck(source,sourceSlot,0u,destination,destinationSlot)
   :Packets.MoveItemspaceAck(source,sourceSlot,count,destination,(ushort)moved.Slot),"personal-cargo-moved19");
  await SendItemMain13Async(stream,s);await SendAsync(stream,s,0,13,Packets.PersonalCargo13(s.Selected),"personal-cargo13");
 }
}
