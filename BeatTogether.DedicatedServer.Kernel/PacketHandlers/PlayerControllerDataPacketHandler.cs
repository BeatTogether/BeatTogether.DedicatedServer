using BeatTogether.DedicatedServer.Kernel.Abstractions;
using BeatTogether.DedicatedServer.Messaging.Packets;

namespace BeatTogether.DedicatedServer.Kernel.PacketHandlers
{
    public sealed class PlayerControllerDataPacketHandler : BasePacketHandler<PlayerControllerDataPacket>
    {
        public override void Handle(IPlayer sender, PlayerControllerDataPacket packet)
        {
            // PacketSource routes the original update. Cache it for late joins.
            sender.ActiveHand = packet.ActiveHand;
        }
    }
}
