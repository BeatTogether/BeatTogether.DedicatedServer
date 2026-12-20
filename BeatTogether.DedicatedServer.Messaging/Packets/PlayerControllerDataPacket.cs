using BeatTogether.DedicatedServer.Messaging.Abstractions;
using BeatTogether.DedicatedServer.Messaging.Enums;
using BeatTogether.DedicatedServer.Messaging.Util;

namespace BeatTogether.DedicatedServer.Messaging.Packets
{
    public sealed class PlayerControllerDataPacket : INetSerializable
    {
        public MultiplayerActiveHand ActiveHand { get; set; }

        public void ReadFrom(ref SpanBuffer reader) =>
            ActiveHand = (MultiplayerActiveHand)reader.ReadUInt8();

        public void WriteTo(ref SpanBuffer writer) =>
            writer.WriteUInt8((byte)ActiveHand);
    }
}
