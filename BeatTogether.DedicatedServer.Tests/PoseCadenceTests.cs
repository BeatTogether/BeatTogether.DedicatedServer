using BeatTogether.DedicatedServer.Ignorance.IgnoranceCore;
using BeatTogether.DedicatedServer.Kernel.ENet;
using Xunit;

namespace BeatTogether.DedicatedServer.Tests;

public sealed class PoseCadenceTests
{
    private static byte[] Frame(bool delta = true)
    {
        // Canonical broadcast, snapshot 5, time 100 or 50 ms delta, 18 values.
        var frame = new byte[26];
        frame[0] = 1;
        frame[1] = 127;
        frame[3] = 22;
        frame[4] = 7;
        frame[5] = (byte)(delta ? 4 : 2);
        frame[6] = 5;
        frame[7] = 100;
        frame[8] = 2;
        return frame;
    }

    [Fact]
    public void MP048_OnlyCanonicalSinglePoseFramesCanQualify()
    {
        const IgnoranceChannelTypes delta = IgnoranceChannelTypes.Unreliable;
        const IgnoranceChannelTypes full = IgnoranceChannelTypes.Reliable;
        var bytes = Frame();
        Assert.True(PoseFrame.Identify(bytes, delta).Delta);
        Assert.Equal(1, PoseFrame.Identify(Frame(false), full).Sender);
        Assert.Equal(default, PoseFrame.Identify(Frame(false), delta));
        Assert.Equal(default, PoseFrame.Identify(bytes, full));
        Assert.Equal(default, PoseFrame.Identify(bytes, IgnoranceChannelTypes.UnreliableSequenced));
        Assert.Equal(default, PoseFrame.Identify(bytes.Concat(bytes).ToArray(), delta));
        for (int i = 0; i < bytes.Length; i++)
            Assert.Equal(default, PoseFrame.Identify(bytes.AsSpan(0, i), delta));

        foreach (var (offset, value) in new[] { (0, 0), (0, 127), (1, 0), (2, 1), (3, 21),
                     (4, 6), (5, 5), (6, 133), (7, 99), (7, 10), (25, 128) })
        {
            var invalid = Frame();
            invalid[offset] = (byte)value;
            Assert.Equal(default, PoseFrame.Identify(invalid, delta));
        }
        var tooLong = bytes.Append((byte)0).ToArray();
        tooLong[3]++;
        Assert.Equal(default, PoseFrame.Identify(tooLong, delta));
        tooLong[25] = 128; // Noncanonical zero.
        Assert.Equal(default, PoseFrame.Identify(tooLong, delta));
        tooLong[26] = 1; // A valid two-byte field.
        Assert.Equal(1, PoseFrame.Identify(tooLong, delta).Sender);
        var overflow = bytes[..25].Concat(new byte[] {128, 128, 128, 128, 16}).ToArray();
        overflow[3] += 4;
        Assert.Equal(default, PoseFrame.Identify(overflow, delta));
    }

    [Fact]
    public void MP098_ProtectedPoseFlushesPriorOrdinarySendsOnlyForTheAffectedPeer()
    {
        int flushes = 0;
        var batch = new PoseSendBatch(3, () => flushes++);
        batch.BeforeProtected(0);
        batch.Record(0, 1, 0, true);
        batch.Record(0, 0, 0, false);
        batch.Record(0, 1, -1, false);
        batch.Record(1, 1, 0, false);
        batch.BeforeProtected(0);
        Assert.Equal(0, flushes);

        batch.Record(2, 1, 0, false);
        batch.BeforeProtected(1);
        Assert.Equal(1, flushes);
        // The host flush already drained all peers, including peer 2.
        batch.BeforeProtected(2);
        batch.BeforeProtected(1);
        Assert.Equal(1, flushes);
    }

    [Fact]
    public void MP098_ServiceBoundaryDropsPendingMarkersAndNewSendsRearmThem()
    {
        int flushes = 0;
        var batch = new PoseSendBatch(1, () => flushes++);
        batch.Record(0, 1, 0, false);
        batch.Reset();
        batch.BeforeProtected(0);
        Assert.Equal(0, flushes);
        batch.Record(0, 1, 0, false);
        batch.Record(0, 1, 0, false);
        batch.BeforeProtected(0);
        batch.Record(0, 1, 0, true);
        batch.BeforeProtected(0);
        Assert.Equal(1, flushes);
        batch.Record(0, 1, 0, false);
        batch.BeforeProtected(0);
        Assert.Equal(2, flushes);
    }

    [Fact]
    public void MP048_RequiresZeroThrottleFreshQueueAndCurrentSnapshot()
    {
        var budget = new PoseCadence();
        var delta = new PoseStamp(1, 5, true, 1050);
        Assert.False(budget.Allow(delta, 1050, 0));
        Assert.False(budget.Allow(new(1, 5, false, 1000), 1000, 100));
        Assert.False(budget.Allow(delta with { QueuedMs = 1044 }, 1044, 0));
        Assert.False(budget.Allow(delta, 1050, 6.25f));
        Assert.False(budget.Allow(delta, 1050, float.NaN));
        Assert.False(budget.Allow(delta with { StateId = 4 }, 1050, 0));
        Assert.False(budget.Allow(delta with { Sender = 2 }, 1050, 0));
        Assert.False(budget.Allow(delta with { QueuedMs = 1020 }, 1050, 0));
        Assert.True(budget.Allow(delta, 1050, 0));
        Assert.False(budget.Allow(delta with { QueuedMs = 1070 }, 1070, 0));
        Assert.False(budget.Allow(new(1, 6, false, 1090), 1090, 100));
        Assert.False(budget.Allow(new(1, 6, true, 1149), 1149, 0));
        Assert.True(budget.Allow(new(1, 6, true, 1150), 1150, 0));
        Assert.False(budget.Allow(new(1, 7, false, 1200), 1200, 100));
        Assert.False(budget.Allow(new(1, 7, true, 1281), 1281, 0));
    }

    [Fact]
    public void MP048_OneIntermediatePosePerHundredMilliseconds()
    {
        var budget = new PoseCadence();
        var chosen = new List<long>();
        for (byte i = 0; i < 20; i++)
        {
            long full = 1000 + i * 100;
            Assert.False(budget.Allow(new(1, i, false, full), full, 0));
            for (int d = 20; d < 100; d += 20)
                if (budget.Allow(new(1, i, true, full + d), full + d, 0)) chosen.Add(full + d);
        }
        Assert.Equal(Enumerable.Range(0, 20).Select(i => 1060L + i * 100), chosen);
    }

    [Fact]
    public void MP048_DestinationsHaveSeparateSlidingFortyPerSecondLimits()
    {
        var budget = new PoseCadence();
        bool Try(PoseCadence target, byte sender, long now)
        {
            target.Allow(new(sender, 1, false, now - 55), now - 55, 0);
            return target.Allow(new(sender, 1, true, now), now, 0);
        }
        for (byte sender = 1; sender <= 40; sender++) Assert.True(Try(budget, sender, 1950));
        Assert.False(Try(budget, 41, 2001));
        Assert.True(Try(new PoseCadence(), 41, 2001));
        Assert.False(Try(budget, 42, 2949));
        Assert.True(Try(budget, 42, 2950));
    }
}
