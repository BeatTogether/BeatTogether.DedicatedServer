using BeatTogether.DedicatedServer.Messaging.Models;
using BeatTogether.DedicatedServer.Messaging.Abstractions;
using BeatTogether.DedicatedServer.Messaging.Util;
namespace BeatTogether.DedicatedServer.Messaging.Packets
{
    public sealed class PlayerIdentityPacket : INetSerializable
    {
        public PlayerStateHash PlayerState { get; set; } = new();
        public BeatSaberPlayerIdentityPacketData GameSpecificData { get; set; } = new();
        public ByteArray Random { get; set; } = new();
        public ByteArray PublicEncryptionKey { get; set; } = new();

        public void ReadFrom(ref SpanBuffer reader) => ReadFrom(ref reader, WireFormat.V1_47);

        internal void ReadFrom(ref SpanBuffer reader, WireFormat format)
        {
            PlayerState.ReadFrom(ref reader);
            if (format == WireFormat.V1_40)
                GameSpecificData.PlayerAvatar.ReadFrom(ref reader);
            Random.ReadFrom(ref reader);
            PublicEncryptionKey.ReadFrom(ref reader);
            if (format == WireFormat.V1_42)
                GameSpecificData.PlayerAvatar.ReadFrom(ref reader);
            else if (format == WireFormat.V1_47)
                GameSpecificData.ReadFrom(ref reader);
        }

        public void WriteTo(ref SpanBuffer writer) => WriteTo(ref writer, WireFormat.V1_47);

        internal void WriteTo(ref SpanBuffer writer, WireFormat format)
        {
            PlayerState.WriteTo(ref writer);
            if (format == WireFormat.V1_40)
                GameSpecificData.PlayerAvatar.WriteTo(ref writer);
            Random.WriteTo(ref writer);
            PublicEncryptionKey.WriteTo(ref writer);
            if (format == WireFormat.V1_42)
                GameSpecificData.PlayerAvatar.WriteTo(ref writer);
            else if (format == WireFormat.V1_47)
                GameSpecificData.WriteTo(ref writer);
        }
    }
}
