using System;
using BeatTogether.DedicatedServer.Messaging.Enums;
using BeatTogether.DedicatedServer.Messaging.Packets;
using BeatTogether.DedicatedServer.Messaging.Util;
using BeatTogether.Extensions;
using Krypton.Buffers;

namespace BeatTogether.DedicatedServer.Messaging
{
    // Handlers and the shared packet registry always use the 1.47 layout.
    // Translate at the edges so direct relays and server-generated batches agree.
    public static class PacketTranslator
    {
        private const byte LegacyAvatar = 10;
        private const byte LegacyPing = 11;
        private const byte LegacyPong = 12;

        public static Span<byte> Translate(Span<byte> data, WireFormat from, WireFormat to, string? compatibility)
        {
            if (from == to)
                return data;

            var reader = new SpanBuffer(data, false);
            if (!reader.TryReadRoutingHeader(out var header))
                return default;
            if ((header.packetOptions & PacketOption.Encrypted) != 0)
                return data;

            int headerSize = reader.Offset;
            SpanBuffer output = default;
            int copied = 0;
            while (reader.RemainingSize > 0)
            {
                int start = reader.Offset;
                if (!reader.TryReadVarUInt(out uint size) || size == 0 || size > reader.RemainingSize)
                    return default;
                var frame = reader.ReadBytes((int)size);
                var type = (PacketType)frame[0];
                if (type is not (PacketType.PlayerConnected or PacketType.PlayerIdentity or
                    PacketType.Ping or PacketType.Pong or PacketType.GameSpecificMessageType))
                    continue;

                // Keep the original buffer for common traffic (poses, scores, RPCs, mods).
                if (copied == 0)
                    output = new SpanBuffer(data.Length + 16);
                output.WriteBytes(data[copied..start]);
                copied = reader.Offset;
                try
                {
                    if (!WriteFrame(ref output, frame, from, to, compatibility))
                        return default;
                }
                catch (Exception ex) when (ex is EndOfBufferException or ArgumentOutOfRangeException)
                {
                    return default;
                }
            }

            if (copied == 0)
                return data;
            output.WriteBytes(data[copied..]);
            return output.Size == headerSize ? default : output.Data;
        }

        private static bool WriteFrame(ref SpanBuffer output, Span<byte> frame, WireFormat from,
            WireFormat to, string? compatibility)
        {
            byte id = frame[0];
            if (id != (byte)PacketType.PlayerIdentity && id != (byte)PacketType.PlayerConnected)
                return WriteUpdate(ref output, frame, from, to);

            var reader = new SpanBuffer(frame[1..], false);
            var writer = new SpanBuffer(frame.Length + 16);
            writer.WriteUInt8(id);
            if (id == (byte)PacketType.PlayerIdentity)
            {
                var identity = new PlayerIdentityPacket();
                identity.ReadFrom(ref reader, from);
                identity.WriteTo(ref writer, to);
            }
            else
            {
                var connected = new PlayerConnectedPacket();
                connected.ReadFrom(ref reader);
                // The advertised layout belongs to the recipient, even for the server peer.
                connected.CompatibilityVersion = compatibility;
                connected.WriteTo(ref writer);
            }

            if (reader.RemainingSize != 0)
                return false;
            output.WriteVarUInt((uint)writer.Size);
            output.WriteBytes(writer.Data);
            return true;
        }

        // IDs 10/11/12 mean avatar/ping/pong in 1.40.8 and ping/pong/game-specific since 1.42.
        private static bool WriteUpdate(ref SpanBuffer output, Span<byte> frame, WireFormat from, WireFormat to)
        {
            byte id = frame[0];
            var body = frame[1..];
            if (from == WireFormat.V1_40)
            {
                if (id == LegacyAvatar)
                {
                    output.WriteVarUInt((uint)frame.Length + 1);
                    output.WriteUInt8((byte)PacketType.GameSpecificMessageType);
                    output.WriteUInt8((byte)BeatSaberPacketType.PlayerAvatarUpdate);
                    output.WriteBytes(body);
                    return true;
                }
                id = id == LegacyPing ? (byte)PacketType.Ping : (byte)PacketType.Pong;
            }
            else if (id == (byte)PacketType.GameSpecificMessageType && to != WireFormat.V1_47)
            {
                if (body.IsEmpty)
                    return false;
                // Older clients only understand avatars. Keep the other frames in the batch.
                if (body[0] != (byte)BeatSaberPacketType.PlayerAvatarUpdate)
                    return true;
                if (to == WireFormat.V1_40)
                {
                    id = LegacyAvatar;
                    body = body[1..];
                }
            }
            else if (to == WireFormat.V1_40)
                id = id == (byte)PacketType.Ping ? LegacyPing : LegacyPong;

            output.WriteVarUInt((uint)body.Length + 1);
            output.WriteUInt8(id);
            output.WriteBytes(body);
            return true;
        }
    }
}
