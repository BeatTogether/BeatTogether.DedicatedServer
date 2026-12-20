using System.Net;
using BeatTogether.DedicatedServer.Ignorance.IgnoranceCore;
using BeatTogether.DedicatedServer.Kernel.ENet;
using BeatTogether.DedicatedServer.Messaging.Registries;
using BeatTogether.DedicatedServer.Messaging.Util;
using BeatTogether.Extensions;
using Microsoft.Extensions.DependencyInjection;
using BeatTogether.Core.Enums;
using BeatTogether.DedicatedServer.Kernel;
using BeatTogether.DedicatedServer.Kernel.Abstractions;
using BeatTogether.DedicatedServer.Kernel.Configuration;
using BeatTogether.DedicatedServer.Kernel.Managers;
using BeatTogether.DedicatedServer.Kernel.Managers.Abstractions;
using BeatTogether.DedicatedServer.Kernel.PacketHandlers.MultiplayerSession.MenuRpc;
using BeatTogether.DedicatedServer.Messaging.Enums;
using BeatTogether.DedicatedServer.Messaging.Models;
using BeatTogether.DedicatedServer.Messaging.Packets.MultiplayerSession.MenuRpc;
using Moq;
using Xunit;

namespace BeatTogether.DedicatedServer.Tests;

public sealed class LobbyEntitlementTests : IDisposable
{
    private readonly Mock<IDedicatedInstance> _instance = new();
    private readonly Mock<IPacketDispatcher> _packets = new();
    private readonly PlayerRegistry _players = new();
    private readonly Mock<IGameplayManager> _gameplay = new();
    private readonly LobbyManager _lobby;
    private readonly SetIsEntitledToLevelPacketHandler _status;
    private readonly Player _owner;

    public LobbyEntitlementTests()
    {
        var config = new InstanceConfiguration
        {
            ServerOwnerId = "host",
            GameplayServerConfiguration = new(8, default, default, default, SongSelectionMode.ManagerPicks, default)
        };
        _instance.SetupGet(i => i.State).Returns(MultiplayerGameState.Lobby);
        _instance.SetupGet(i => i._configuration).Returns(config);
        _lobby = new LobbyManager(config, _instance.Object, _players, _packets.Object,
            _gameplay.Object, new Random(0));
        _status = new SetIsEntitledToLevelPacketHandler(_packets.Object, _lobby, _players);
        _owner = Join(1, "host", "A");
    }

    public void Dispose() => _lobby.Dispose();

    private Player Join(byte id, string name, string? level = null, bool spectator = false)
    {
        var player = new Player(new IPEndPoint(IPAddress.Loopback, id), _instance.Object, id, name, name, id.ToString());
        player.State.WriteToBitMask("in_menu");
        player.State.WriteToBitMask("wants_to_play_next_level");
        if (spectator) player.State.WriteToBitMask("spectating");
        if (level != null) player.BeatmapIdentifier = new BeatmapIdentifier { LevelId = level, Characteristic = "Standard" };
        Assert.True(_players.AddPlayer(player));
        return player;
    }

    private void Leave(IPlayer player)
    {
        _players.RemovePlayer(player);
        _instance.Raise(i => i.PlayerDisconnectedEvent += null, player);
    }

    private void Reply(IPlayer player, string level, EntitlementStatus status) =>
        _status.Handle(player, new SetIsEntitledToLevelPacket { LevelId = level, Entitlement = status });

    private IEnumerable<string[]> Lists(IPlayer player) => _packets.Invocations
        .Where(i => i.Arguments.FirstOrDefault() == player)
        .SelectMany(i => i.Arguments.OfType<SetPlayersMissingEntitlementsToLevelPacket>())
        .Select(p => p.PlayersWithoutEntitlements);

    [Fact]
    public void MP082_DepartureRefreshesOnlyAffectedSongsAndReconnectUsesFreshStatus()
    {
        var same = Join(2, "same", "A");
        var other = Join(3, "other", "B");
        var unaffected = Join(4, "unaffected", "C");
        var guest = Join(5, "guest");
        var blocker = Join(6, "blocker");
        Reply(guest, "A", EntitlementStatus.NotOwned);
        Reply(guest, "B", EntitlementStatus.NotOwned);
        Reply(blocker, "A", EntitlementStatus.NotOwned);
        _lobby.Update();
        Assert.Equal(new[] { "blocker", "guest" }, Assert.Single(Lists(_owner)).OrderBy(id => id));
        Assert.Equal(new[] { "guest" }, Assert.Single(Lists(other)));
        _packets.Invocations.Clear();

        Leave(guest);
        _lobby.Update();
        _lobby.Update();
        foreach (var player in new[] { _owner, same })
            Assert.Equal(new[] { "blocker" }, Assert.Single(Lists(player)));
        Assert.Empty(Assert.Single(Lists(other)));
        Assert.Empty(Lists(unaffected));
        Assert.Empty(Lists(guest));
        Assert.False(_lobby.CanEveryonePlayBeatmap);

        _packets.Invocations.Clear();
        var rejoined = Join(5, "guest");
        Assert.Equal(EntitlementStatus.Unknown, rejoined.GetEntitlement("A"));
        Reply(rejoined, "A", EntitlementStatus.Ok);
        Leave(blocker);
        _lobby.Update();
        Assert.Empty(Assert.Single(Lists(_owner)));
        Assert.True(_lobby.CanEveryonePlayBeatmap);
    }

    [Theory]
    [InlineData(true, EntitlementStatus.NotOwned)]
    [InlineData(false, EntitlementStatus.NotDownloaded)]
    [InlineData(false, EntitlementStatus.Ok)]
    public void MP082_DepartingNonBlockerDoesNotResendLists(bool spectator, EntitlementStatus entitlement)
    {
        var guest = Join(2, "guest", spectator: spectator);
        Reply(guest, "A", entitlement);
        _lobby.Update();
        Assert.Empty(Assert.Single(Lists(_owner)));
        _packets.Invocations.Clear();

        Leave(guest);
        _lobby.Update();
        Assert.Empty(Lists(_owner));
    }

    private void Invalidate(Player player)
    {
        using var services = new ServiceCollection()
            .AddSingleton<IPacketDispatcher>(_packets.Object)
            .AddSingleton<IPlayerRegistry>(_players)
            .AddSingleton<ILobbyManager>(_lobby)
            .AddAllPacketHandlersFromAssembly(typeof(PacketSource).Assembly)
            .BuildServiceProvider();
        // 1.47.0 server-bound RPC: routing, length, MultiplayerSession/Menu/3, sync time.
        var data = new SpanBuffer(new byte[] { 0, 0, 0, 4, 7, 0, 3, 0 });
        var registry = new PacketRegistry();
        using var transport = new ENetServer(0);
        var source = new PacketSource(services, registry, _players,
            new PacketDispatcher(registry, _players, transport), _instance.Object._configuration);
        source.OnReceive(player.Endpoint, ref data, IgnoranceChannelTypes.Reliable);
    }

    private IEnumerable<string> Queries(IPlayer target) => _packets.Invocations
        .Where(i => i.Arguments.FirstOrDefault() == target)
        .SelectMany(i => i.Arguments.OfType<GetIsEntitledToLevelPacket>())
        .Select(p => p.LevelId);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MP083_InstallAndRemovalRecheckOnlyTheInvalidatingPlayer(bool spectator)
    {
        var same = Join(2, "same", "A");
        var second = Join(3, "second", "B");
        var guest = Join(4, "guest", spectator: spectator);
        Reply(_owner, "A", EntitlementStatus.Ok);
        Reply(guest, "A", EntitlementStatus.NotOwned);
        Reply(guest, "B", EntitlementStatus.Ok);
        Reply(guest, "old", EntitlementStatus.NotDownloaded);
        _lobby.Update();
        Assert.Equal(spectator, _lobby.CanEveryonePlayBeatmap);
        _packets.Invocations.Clear();

        Invalidate(guest);
        Invalidate(guest);
        _lobby.Update();
        _lobby.Update();
        Assert.Equal(EntitlementStatus.Unknown, guest.GetEntitlement("A"));
        Assert.Equal(EntitlementStatus.Unknown, guest.GetEntitlement("B"));
        Assert.Equal(EntitlementStatus.Unknown, guest.GetEntitlement("old"));
        Assert.Equal(EntitlementStatus.Ok, _owner.GetEntitlement("A"));
        Assert.Equal(new[] { "A", "B" }, Queries(guest).OrderBy(id => id));
        foreach (var player in new[] { _owner, second, same }) Assert.Empty(Queries(player));

        _packets.Invocations.Clear();
        Reply(guest, "A", EntitlementStatus.Ok);
        Reply(guest, "B", EntitlementStatus.NotOwned);
        _lobby.Update();
        _lobby.Update();
        Assert.Empty(Assert.Single(Lists(_owner)));
        Assert.Empty(Assert.Single(Lists(same)));
        Assert.Equal(spectator ? Array.Empty<string>() : new[] { "guest" }, Assert.Single(Lists(second)));
        Assert.True(_lobby.CanEveryonePlayBeatmap);
        Assert.Empty(Queries(guest));

        _packets.Invocations.Clear();
        Invalidate(guest);
        Reply(guest, "A", EntitlementStatus.NotOwned);
        _lobby.Update();
        Assert.Equal(spectator, _lobby.CanEveryonePlayBeatmap);
        Assert.Equal(new[] { "A", "B" }, Queries(guest).OrderBy(id => id));
    }

    [Fact]
    public void MP083_RefreshCoversTheAnnouncedSongDuringAChangeAndDoesNotSurviveReconnect()
    {
        var guest = Join(2, "guest");
        Reply(guest, "A", EntitlementStatus.Ok);
        Reply(guest, "B", EntitlementStatus.NotOwned);
        _lobby.Update();
        Assert.Equal("A", _lobby.SelectedBeatmap!.LevelId);
        _owner.BeatmapIdentifier = new BeatmapIdentifier { LevelId = "B", Characteristic = "Standard" };
        Invalidate(guest);
        Assert.Equal(new[] { "A", "B" }, Queries(guest).OrderBy(id => id));
        _lobby.Update();

        Leave(guest);
        var rejoined = Join(2, "guest");
        Reply(rejoined, "B", EntitlementStatus.Ok);
        _packets.Invocations.Clear();
        Invalidate(rejoined);
        Assert.Equal(new[] { "B" }, Queries(rejoined));
        Assert.Empty(Queries(guest));
    }

    [Fact]
    public void MP083_SecondInvalidationDoesNotRepeatAnOutstandingLookup()
    {
        var guest = Join(2, "guest");
        Join(3, "second", "B");
        Reply(guest, "A", EntitlementStatus.NotOwned);
        Reply(guest, "B", EntitlementStatus.Ok);
        _lobby.Update();
        _packets.Invocations.Clear();

        Invalidate(guest);
        _lobby.Update();
        Assert.Empty(Assert.Single(Lists(_owner)));
        Assert.Equal(new[] { "A", "B" }, Queries(guest).OrderBy(id => id));
        Reply(guest, "A", EntitlementStatus.Ok);
        _packets.Invocations.Clear();

        Invalidate(guest);
        _lobby.Update();
        Assert.Equal(new[] { "A" }, Queries(guest));
    }

    private const string Custom = "custom_level_A";

    private static BeatmapIdentifier Chart(BeatmapDifficulty difficulty, string characteristic = "Standard") =>
        new() { LevelId = Custom, Difficulty = difficulty, Characteristic = characteristic };

    private string[] SelectionAndLookupOrder() => _packets.Invocations
        .SelectMany(i => i.Arguments)
        .Where(p => p is SetSelectedBeatmap or GetIsEntitledToLevelPacket)
        .Select(p => p is SetSelectedBeatmap ? "select" : "query").ToArray();

    [Theory]
    [InlineData("Standard", BeatmapDifficulty.Expert)]
    [InlineData("OneSaber", BeatmapDifficulty.Hard)]
    public void MP085_ChangingChartRechecksRejectedAndAcceptedAnswersAfterSelection(
        string characteristic, BeatmapDifficulty difficulty)
    {
        var guest = Join(2, "guest");
        _owner.BeatmapIdentifier = Chart(BeatmapDifficulty.Hard);
        _lobby.Update();
        Reply(_owner, Custom, EntitlementStatus.Ok);
        Reply(guest, Custom, EntitlementStatus.NotOwned);
        Reply(guest, "other", EntitlementStatus.Ok);
        _lobby.Update();
        Assert.False(_lobby.CanEveryonePlayBeatmap);
        _packets.Invocations.Clear();

        _owner.BeatmapIdentifier = Chart(difficulty, characteristic);
        _lobby.Update();
        Assert.Equal(new[] { "select", "query" }, SelectionAndLookupOrder());
        Assert.Equal(EntitlementStatus.Unknown, guest.GetEntitlement(Custom));
        Assert.Equal(EntitlementStatus.Unknown, _owner.GetEntitlement(Custom));
        Assert.Equal(EntitlementStatus.Ok, guest.GetEntitlement("other"));
        Assert.Empty(Assert.Single(Lists(_owner)));
        Reply(_owner, Custom, EntitlementStatus.Ok);
        Reply(guest, Custom, EntitlementStatus.Ok);
        _owner.BeatmapIdentifier = Chart(difficulty, characteristic);
        _lobby.Update();
        Assert.True(_lobby.CanEveryonePlayBeatmap);
        Assert.Equal(new[] { "select", "query" }, SelectionAndLookupOrder());
    }

    [Fact]
    public void MP085_PreflightSuccessCannotStartChangedChartBeforeTheFreshAnswer()
    {
        long now = 0;
        _instance.SetupGet(i => i.RunTime).Returns(() => now);
        var guest = Join(2, "guest");
        _owner.BeatmapIdentifier = Chart(BeatmapDifficulty.Hard);
        _lobby.Update();
        foreach (var player in new[] { _owner, guest })
        {
            Reply(player, Custom, EntitlementStatus.Ok);
            player.IsReady = true;
        }
        _owner.BeatmapIdentifier = Chart(BeatmapDifficulty.Expert);
        _lobby.Update();
        now = _lobby.CountdownEndTime;
        Reply(_owner, Custom, EntitlementStatus.Ok);
        _lobby.Update();
        _gameplay.Verify(g => g.SetBeatmap(It.IsAny<BeatmapIdentifier>(), It.IsAny<GameplayModifiers>()), Times.Never);
        Assert.Equal(CountdownState.WaitingForEntitlement, _lobby.CountDownState);
        Reply(guest, Custom, EntitlementStatus.NotOwned);
        _lobby.Update();
        Assert.Equal(CountdownState.NotCountingDown, _lobby.CountDownState);
        Assert.False(_owner.IsReady);
    }

    [Fact]
    public void MP085_TwoRejectedVariantsStopVotingWithoutAlternatingEveryTick()
    {
        _instance.Object._configuration.GameplayServerConfiguration =
            new(8, default, default, default, SongSelectionMode.Vote, default);
        var other = Join(2, "other");
        var guest = Join(3, "guest");
        _owner.BeatmapIdentifier = Chart(BeatmapDifficulty.Hard);
        other.BeatmapIdentifier = Chart(BeatmapDifficulty.Expert);
        _lobby.Update();
        var first = _lobby.SelectedBeatmap!.Difficulty;
        Reply(guest, Custom, EntitlementStatus.NotOwned);
        _lobby.Update();
        Assert.NotNull(_lobby.SelectedBeatmap);
        Assert.NotEqual(first, _lobby.SelectedBeatmap!.Difficulty);
        Reply(guest, Custom, EntitlementStatus.NotOwned);
        for (int tick = 0; tick < 12; tick++) _lobby.Update();
        Assert.Null(_lobby.SelectedBeatmap);
        Assert.Equal(new[] { "select", "query", "select", "query" }, SelectionAndLookupOrder());
        Invalidate(guest);
        _lobby.Update();
        Assert.NotNull(_lobby.SelectedBeatmap);
    }

    [Fact]
    public void MP085_StockSongOwnershipStillAppliesToAllDifficulties()
    {
        var guest = Join(2, "guest");
        Reply(guest, "A", EntitlementStatus.NotOwned);
        _lobby.Update();
        _packets.Invocations.Clear();
        _owner.BeatmapIdentifier!.Difficulty = BeatmapDifficulty.Expert;
        _lobby.Update();
        Assert.False(_lobby.CanEveryonePlayBeatmap);
        Assert.Equal(new[] { "select" }, SelectionAndLookupOrder());
    }

    [Fact]
    public void MP085_ManagerRecommendsBeforeMetadataWithoutAnEarlyOrDuplicateQuery()
    {
        var guest = Join(2, "guest");
        var handler = new SetRecommendedBeatmapPacketHandler(_packets.Object, _lobby, _players);
        void Recommend() => handler.Handle(_owner, new SetRecommendedBeatmapPacket
        {
            BeatmapIdentifier = Chart(BeatmapDifficulty.Hard)
        });
        Recommend();
        _lobby.Update();
        Recommend();
        _lobby.Update();
        Assert.Equal(new[] { "select", "query" }, SelectionAndLookupOrder());
        var request = Assert.Single(_packets.Invocations,
            i => i.Arguments.ElementAtOrDefault(1) is GetIsEntitledToLevelPacket);
        var recipients = Assert.IsType<IPlayer[]>(request.Arguments[0]);
        Assert.Contains(_owner, recipients);
        Assert.Contains(guest, recipients);
        Assert.Equal(IgnoranceChannelTypes.Reliable, request.Arguments[2]);
    }

    [Fact]
    public void MP085_LateGuestAndClearedSelectionKeepRejectionsOnTheOriginalChart()
    {
        _owner.BeatmapIdentifier = Chart(BeatmapDifficulty.Hard);
        _lobby.Update();
        var guest = Join(2, "guest");
        Reply(guest, Custom, EntitlementStatus.NotOwned);
        _lobby.Update();
        Assert.False(_lobby.CanEveryonePlayBeatmap);
        _owner.BeatmapIdentifier = null;
        _lobby.Update();
        _packets.Invocations.Clear();

        _owner.BeatmapIdentifier = Chart(BeatmapDifficulty.Expert);
        _lobby.Update();
        Assert.Equal(new[] { "select", "query" }, SelectionAndLookupOrder());
        Assert.Equal(EntitlementStatus.Unknown, guest.GetEntitlement(Custom));
        Assert.Equal(EntitlementStatus.NotOwned, guest.GetEntitlement(Chart(BeatmapDifficulty.Hard)));
        Reply(guest, Custom, EntitlementStatus.Ok);
        _lobby.Update();
        Assert.True(_lobby.CanEveryonePlayBeatmap);
    }

    [Fact]
    public void MP085_InstallWhileAnotherSongIsSelectedClearsTheOldChartAssociation()
    {
        var guest = Join(2, "guest");
        _owner.BeatmapIdentifier = Chart(BeatmapDifficulty.Hard);
        _lobby.Update();
        Reply(guest, Custom, EntitlementStatus.NotOwned);
        _owner.BeatmapIdentifier = new BeatmapIdentifier { LevelId = "B", Characteristic = "Standard" };
        _lobby.Update();
        Invalidate(guest);
        _packets.Invocations.Clear();

        _owner.BeatmapIdentifier = Chart(BeatmapDifficulty.Hard);
        _lobby.Update();
        Assert.Equal(new[] { "select", "query" }, SelectionAndLookupOrder());
        Assert.Equal(EntitlementStatus.Unknown, guest.GetEntitlement(Custom));
    }

    [Fact]
    public void MP085_RefreshClearsMissingPlayersOnAnotherRecommendedChartOfTheSameSong()
    {
        var guest = Join(2, "guest");
        var other = Join(3, "other");
        other.BeatmapIdentifier = Chart(BeatmapDifficulty.Hard);
        _owner.BeatmapIdentifier = Chart(BeatmapDifficulty.Hard);
        _lobby.Update();
        Reply(guest, Custom, EntitlementStatus.NotOwned);
        _owner.BeatmapIdentifier = Chart(BeatmapDifficulty.Expert);
        _lobby.Update();
        _packets.Invocations.Clear();

        Reply(guest, Custom, EntitlementStatus.Ok);
        _lobby.Update();
        Assert.Equal(new[] { "guest" }, Assert.Single(Lists(other)));
        Assert.Empty(Assert.Single(Lists(_owner)));
        _packets.Invocations.Clear();

        Invalidate(guest);
        _lobby.Update();
        Assert.Empty(Assert.Single(Lists(other)));
        Assert.Equal(new[] { Custom }, Queries(guest));
    }
}
