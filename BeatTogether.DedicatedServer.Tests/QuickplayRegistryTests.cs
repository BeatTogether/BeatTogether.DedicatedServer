using BeatTogether.Core.Abstractions;
using BeatTogether.Core.Enums;
using BeatTogether.Core.Models;
using BeatTogether.DedicatedServer.Instancing;
using BeatTogether.DedicatedServer.Instancing.Abstractions;
using BeatTogether.DedicatedServer.Instancing.Configuration;
using BeatTogether.DedicatedServer.Kernel.Abstractions;
using BeatTogether.DedicatedServer.Kernel.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace BeatTogether.DedicatedServer.Tests;

public sealed class QuickplayRegistryTests
{
    private readonly InstanceRegistry _rooms = new();
    private readonly VersionRange _range = new() { MinVersion = "1.47.0", MaxVersion = "1.47.0" };

    private static GameplayServerConfiguration Options(DiscoveryPolicy policy) =>
        new(5, policy, default, GameplayServerMode.Countdown, SongSelectionMode.Vote, default);

    private static IDedicatedInstance Room(InstanceConfiguration settings, int players)
    {
        var room = new Mock<IDedicatedInstance>();
        room.SetupGet(x => x._configuration).Returns(settings);
        room.Setup(x => x.GetPlayerRegistry().GetPlayerCount()).Returns(players);
        return room.Object;
    }

    private IDedicatedInstance Register(string key, int players, DiscoveryPolicy policy = DiscoveryPolicy.Public)
    {
        var instance = Room(new InstanceConfiguration {
            Secret = key, Code = key, GameplayServerConfiguration = Options(policy),
            SongPacksMask = "packs", SupportedVersionRange = _range
        }, players);
        Assert.True(_rooms.AddInstance(instance));
        return instance;
    }

    private IDedicatedInstance? Match(VersionRange? range = null, string packs = "packs")
    {
        var found = _rooms.TryGetAvailablePublicServer(default, GameplayServerMode.Countdown, SongSelectionMode.Vote,
            default, default, default, packs, range ?? _range, out var room);
        Assert.Equal(found, room != null);
        return room;
    }

    [Fact]
    public void MP086_NewRoomRetainsTheVersionRangeUsedByMatchmaking()
    {
        using var services = new ServiceCollection()
            .AddScoped<InstanceConfiguration>()
            .AddScoped(provider => Room(provider.GetRequiredService<InstanceConfiguration>(), 1))
            .BuildServiceProvider();
        var ports = new Mock<IPortAllocator>();
        ports.Setup(x => x.AcquirePort()).Returns(31001);
        var factory = new InstanceFactory(_rooms, services, ports.Object, new InstancingConfiguration());
        var config = new Mock<IServerInstance>();
        config.SetupGet(x => x.Code).Returns("room");
        config.SetupGet(x => x.Secret).Returns("secret");
        config.SetupGet(x => x.GameplayServerConfiguration).Returns(Options(DiscoveryPolicy.Public));
        config.SetupGet(x => x.SongPackMasks).Returns("packs");
        config.SetupGet(x => x.SupportedVersionRange).Returns(_range);
        var room = factory.CreateInstance(config.Object);
        Assert.NotNull(room);
        Assert.Equal(_range.MinVersion, room!._configuration.SupportedVersionRange.MinVersion);
        Assert.Equal(_range.MaxVersion, room._configuration.SupportedVersionRange.MaxVersion);
        Assert.Same(room, Match());
    }

    [Theory]
    [InlineData("1.47.0", "1.47.0", true)]
    [InlineData("1.46.0", "1.47.0", false)]
    [InlineData("1.47.0", "1.48.0", false)]
    public void MP086_CompareVersionBoundsAcrossRequests(string min, string max, bool eligible)
    {
        var room = Register("room", 1);
        Assert.Same(eligible ? room : null, Match(new VersionRange { MinVersion = min, MaxVersion = max }));
        Assert.Null(Match(packs: "other"));
    }

    [Theory]
    [InlineData(DiscoveryPolicy.Hidden)]
    [InlineData(DiscoveryPolicy.WithCode)]
    public void MP088_OnlyPublicRoomsAreEligible(DiscoveryPolicy policy)
    {
        var hidden = Register("hidden", 4, policy);
        Assert.Null(Match());
        var publicRoom = Register("open", 1);
        Assert.Same(publicRoom, Match());
        Assert.True(_rooms.TryGetInstanceByCode("hidden", out var byCode));
        Assert.Same(hidden, byCode);
    }

    [Fact]
    public void MP089_FullRoomsCannotHideAnAvailableRoom()
    {
        // Each possible dictionary order puts the full room first in one of the two calls.
        var a = Register("one", 5);
        var b = Register("two", 2);
        var first = Match();
        Mock.Get(a.GetPlayerRegistry()).Setup(x => x.GetPlayerCount()).Returns(1);
        Mock.Get(b.GetPlayerRegistry()).Setup(x => x.GetPlayerCount()).Returns(5);
        var second = Match();
        Assert.Same(b, first);
        Assert.Same(a, second);
        Mock.Get(a.GetPlayerRegistry()).Setup(x => x.GetPlayerCount()).Returns(5);
        Assert.Null(Match());
    }

    [Theory]
    [InlineData("taken", "unused")]
    [InlineData("unused", "taken")]
    public void MP090_RegistrationFailureReturnsOnlyTheNewPortAndScope(string secret, string code)
    {
        var existing = Register("taken", 1);
        var lifetime = new Mock<IDisposable>();
        using var services = new ServiceCollection()
            .AddScoped<InstanceConfiguration>()
            .AddScoped<IDisposable>(_ => lifetime.Object)
            .AddScoped(provider => {
                _ = provider.GetRequiredService<IDisposable>();
                return Room(provider.GetRequiredService<InstanceConfiguration>(), 0);
            })
            .BuildServiceProvider();
        var ports = new Mock<IPortAllocator>();
        ports.Setup(x => x.AcquirePort()).Returns(31002);
        var factory = new InstanceFactory(_rooms, services, ports.Object, new InstancingConfiguration());
        var config = new Mock<IServerInstance>();
        config.SetupGet(x => x.Code).Returns(code);
        config.SetupGet(x => x.Secret).Returns(secret);
        config.SetupGet(x => x.GameplayServerConfiguration).Returns(Options(DiscoveryPolicy.Public));
        config.SetupGet(x => x.SupportedVersionRange).Returns(_range);
        Assert.Null(factory.CreateInstance(config.Object));
        ports.Verify(x => x.ReleasePort(31002), Times.Once);
        lifetime.Verify(x => x.Dispose(), Times.Once);
        Assert.True(_rooms.TryGetInstanceByCode("taken", out var room));
        Assert.Same(existing, room);
        Assert.False(_rooms.TryGetInstance("unused", out _));
    }

    [Fact]
    public void MP089_FillTheBusiestRoomWithSpaceFirst()
    {
        Register("empty", 0);
        var busy = Register("busy", 4);
        Register("quiet", 2);
        Assert.Same(busy, Match());
    }
}
