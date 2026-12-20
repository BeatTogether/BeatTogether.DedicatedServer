using System;
using BeatTogether.DedicatedServer.Ignorance.IgnoranceCore;
using BeatTogether.DedicatedServer.Messaging.Enums;

namespace BeatTogether.DedicatedServer.Kernel.ENet
{
    internal static class PoseFrame
    {
        // PacketSource replaces the routing sender with the actual connection ID.
        // Require a single, unencrypted broadcast. Reject unchanged poses, batches,
        // truncated fields and non-canonical encodings. All other traffic keeps
        // normal ENet delivery, including poses from unknown protocol versions.
        internal static PoseStamp Identify(ReadOnlySpan<byte> frame, IgnoranceChannelTypes delivery)
        {
            if (frame.Length is < 26 or > 107 || frame[0] is 0 or >= PacketSource.AllConnectionIds
                || frame[1] != PacketSource.AllConnectionIds || frame[2] != 0 || frame[3] != frame.Length - 4
                || frame[4] != (byte)PacketType.MultiplayerSession || frame[6] >= 128)
                return default;

            bool delta = frame[5] == (byte)MultiplayerSessionPacketType.NodePoseSyncStateDelta;
            if (delta ? delivery != IgnoranceChannelTypes.Unreliable
                      : delivery != IgnoranceChannelTypes.Reliable || frame[5] != (byte)MultiplayerSessionPacketType.NodePoseSyncState)
                return default;

            var fields = frame[7..];
            // A delta's signed offset uses zig-zag encoding. It must be a
            // plausible intermediate sample, not the next full update.
            if (!ReadUInt(ref fields, delta ? 32 : 64, out var time)
                || delta && ((time & 1) != 0 || time is < 60 or > 180))
                return default;
            // Three nodes, each with x/y/z and three packed rotation values.
            for (int field = 0; field < 18; field++)
                if (!ReadUInt(ref fields, 32, out _)) return default;
            return fields.IsEmpty ? new PoseStamp(frame[0], frame[6], delta, Environment.TickCount64) : default;
        }

        private static bool ReadUInt(ref ReadOnlySpan<byte> bytes, int bits, out ulong value)
        {
            value = 0;
            for (int shift = 0; shift < bits && !bytes.IsEmpty; shift += 7)
            {
                byte part = bytes[0];
                bytes = bytes[1..];
                if (bits - shift < 7 && part >= 1 << (bits - shift)) return false;
                value |= (ulong)(part & 127) << shift;
                if (part < 128) return shift == 0 || part != 0;
            }
            return false;
        }
    }
}
