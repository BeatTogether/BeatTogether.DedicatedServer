using BeatTogether.DedicatedServer.Ignorance.IgnoranceCore;
using BeatTogether.DedicatedServer.Kernel;
using BeatTogether.DedicatedServer.Kernel.Abstractions;
using Moq;
using Xunit;

namespace BeatTogether.DedicatedServer.Tests;

public sealed class PoseSnapshotRateTests
{
    private static IPlayer Player()
    {
        var player = new Mock<IPlayer>();
        player.SetupProperty(p => p.TicksAtLastSyncState);
        return player.Object;
    }

    private static bool Accept(IPlayer sender, long microseconds, IgnoranceChannelTypes method = IgnoranceChannelTypes.Reliable) =>
        PacketSource.TryAcceptPoseSnapshot(sender, method, TimeSpan.TicksPerDay + microseconds * 10, 16);

    [Theory]
    [InlineData(14298)] // PC2, bases 116 and 117, 102 ms apart in game
    [InlineData(12786)] // PC1, bases 78 and 79, 110 ms apart in game
    public void MP062_ReliableBasesCanArriveCloseTogetherAtSongStart(int gapMicroseconds)
    {
        var sender = Player();
        Assert.True(Accept(sender, 0));
        Assert.True(Accept(sender, gapMicroseconds));
        Assert.True(Accept(sender, gapMicroseconds + 100_000));
    }

    [Fact]
    public void MP062_OneExtraBasePerSenderDoesNotRaiseTheSustainedRate()
    {
        var sender = Player();
        Assert.True(Accept(sender, 0));
        Assert.True(Accept(sender, 0));
        Assert.False(Accept(sender, 0));
        Assert.True(Accept(Player(), 0));
        Assert.False(Accept(sender, 15_999));
        for (var ms = 16; ms < 1000; ms++)
            Assert.Equal(ms % 16 == 0, Accept(sender, ms * 1000));
    }

    [Fact]
    public void MP062_UnreliableSnapshotsStillRequireTheFullInterval()
    {
        var sender = Player();
        Assert.True(Accept(sender, 0, IgnoranceChannelTypes.Unreliable));
        Assert.False(Accept(sender, 15_999, IgnoranceChannelTypes.Unreliable));
        Assert.True(Accept(sender, 16_000, IgnoranceChannelTypes.Unreliable));
    }
}
