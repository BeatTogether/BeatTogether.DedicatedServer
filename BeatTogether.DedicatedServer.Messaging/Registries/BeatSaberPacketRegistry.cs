using BeatTogether.DedicatedServer.Messaging.Abstractions;
using BeatTogether.DedicatedServer.Messaging.Enums;
using BeatTogether.DedicatedServer.Messaging.Packets;

namespace BeatTogether.DedicatedServer.Messaging.Registries
{
    public sealed class BeatSaberPacketRegistry : BasePacketRegistry
    {
        public override void Register()
        {
            AddPacket<PlayerAvatarPacket>(BeatSaberPacketType.PlayerAvatarUpdate);
            AddPacket<PlayerControllerDataPacket>(BeatSaberPacketType.PlayerControllerDataUpdate);
        }
    }
}
