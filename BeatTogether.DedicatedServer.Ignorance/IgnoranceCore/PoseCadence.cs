using BeatTogether.DedicatedServer.Ignorance.ENet;

namespace BeatTogether.DedicatedServer.Ignorance.IgnoranceCore
{
    internal readonly record struct PoseStamp(byte Sender, byte StateId, bool Delta, long QueuedMs);

    // ENet can discard a group of pending unsequenced packets when its first
    // packet is throttled, even when a later packet is marked Unthrottled.
    // One host owns the queue for all peers, so a flush clears every marker.
    internal sealed class PoseSendBatch
    {
        private readonly bool[] _ordinary;
        private readonly Action _flush;

        internal PoseSendBatch(int peerCount, Action flush)
        {
            _ordinary = new bool[peerCount];
            _flush = flush;
        }

        internal void Record(uint peerId, byte channel, int result, bool protectedPose)
        {
            if (channel == 1 && result >= 0 && !protectedPose)
                _ordinary[peerId] = true;
        }

        internal void BeforeProtected(uint peerId)
        {
            if (!_ordinary[peerId]) return;
            _flush();
            Reset();
        }

        internal void Reset() => Array.Clear(_ordinary);
    }

    // One instance per destination, used exclusively on the ENet service thread.
    // This never buffers, repeats or changes the ordering of a game message.
    internal sealed class PoseCadence
    {
        private struct Source
        {
            public bool HasSnapshot;
            public byte StateId;
            public long SnapshotMs;
            public long NextMs;
        }

        private readonly Source[] _sources = new Source[127];
        private readonly long[] _expirations = new long[40];
        private int _next;

        internal bool Allow(PoseStamp pose, long now, float throttle)
        {
            if (pose.Sender == 0 || pose.Sender >= _sources.Length || now - pose.QueuedMs is < 0 or > 25)
                return false;
            ref var source = ref _sources[pose.Sender];
            if (!pose.Delta)
            {
                source.HasSnapshot = true;
                source.StateId = pose.StateId;
                source.SnapshotMs = now;
                return false;
            }

            // At zero throttle ENet sends only one in 32 unsequenced groups.
            // Prefer an intermediate sample between the reliable 10 Hz snapshots.
            if (throttle != 0 || !source.HasSnapshot || source.StateId != pose.StateId
                || now - source.SnapshotMs is < 45 or > 80 || now < source.NextMs
                || now < _expirations[_next])
                return false;

            source.NextMs = now + 100;
            _expirations[_next] = now + 1000;
            _next = (_next + 1) % _expirations.Length;
            return true;
        }

        internal int Send(ref IgnoranceOutgoingPacket outgoing, Peer peer, PoseSendBatch batch, out bool protectedPose)
        {
            var stamp = outgoing.Pose;
            protectedPose = stamp.Delta && outgoing.Channel == 1 &&
                Allow(stamp, Environment.TickCount64, peer.PacketsThrottle) && Protect(ref outgoing.Payload);
            if (protectedPose) batch.BeforeProtected(outgoing.NativePeerId);
            var result = peer.Send(outgoing.Channel, ref outgoing.Payload);
            // A failed reliable enqueue cannot establish a baseline.
            if (result >= 0 && !stamp.Delta && outgoing.Channel == 0)
                Allow(stamp, Environment.TickCount64, 100);
            return result;
        }

        private static bool Protect(ref Packet payload)
        {
            // Flags are immutable. ENet copies these few bytes synchronously,
            // so the original unsent packet still belongs to us until replaced.
            var replacement = new Packet();
            replacement.Create(payload.Data, payload.Length,
                PacketFlags.Unsequenced | PacketFlags.Unthrottled);
            if (!replacement.IsSet) return false;
            payload.Dispose();
            payload = replacement;
            return true;
        }
    }
}
