using BeatTogether.Core.Enums;
using BeatTogether.DedicatedServer.Kernel.Abstractions;
using BeatTogether.DedicatedServer.Kernel.Configuration;
using BeatTogether.DedicatedServer.Kernel.PacketHandlers.MultiplayerSession.MenuRpc;
using BeatTogether.DedicatedServer.Messaging.Packets.MultiplayerSession.MenuRpc;
using BeatTogether.DedicatedServer.Messaging.Packets.MultiplayerSession.MpCorePackets;
using BeatTogether.DedicatedServer.Kernel.Managers;
using BeatTogether.DedicatedServer.Kernel.Managers.Abstractions;
using BeatTogether.DedicatedServer.Messaging.Enums;
using BeatTogether.DedicatedServer.Messaging.Models;
using Moq;
using Xunit;

namespace BeatTogether.DedicatedServer.Tests;

public class LobbyVoteTests
{
    // Select the last possible index. Every tie is reproducible without sleeps.
    private sealed class DrawLast : Random
    {
        public int Draws { get; private set; }
        public override int Next(int maxValue)
        {
            Assert.True(maxValue > 0);
            Draws++;
            return maxValue - 1;
        }
    }

    private readonly DrawLast _draw = new();
    private readonly InstanceConfiguration _config = new();
    private readonly Mock<IPacketDispatcher> _packets = new();
    private readonly Mock<IDedicatedInstance> _instance = new();
    private readonly Mock<IGameplayManager> _gameplay = new();

    private static IPlayer Recommend(string id, string level)
    {
        var p = new Mock<IPlayer>();
        p.SetupGet(x => x.HashedUserId).Returns(id);
        p.SetupGet(x => x.WantsToPlayNextLevel).Returns(true);
        p.SetupProperty(x => x.BeatmapIdentifier, Chart(level));
        p.SetupProperty(x => x.Modifiers, new GameplayModifiers());
        p.SetupProperty(x => x.MapHash, "");
        p.SetupProperty(x => x.BeatmapDifficultiesRequirements, new Dictionary<uint, string[]>());
        return p.Object;
    }

    private static BeatmapIdentifier Chart(string level, BeatmapDifficulty diff = BeatmapDifficulty.Hard,
        string mode = "Standard") => new() { LevelId = level, Difficulty = diff, Characteristic = mode };

    private LobbyManager Lobby(IPlayer[] players, SongSelectionMode mode = SongSelectionMode.Vote,
        Mock<IPlayerRegistry>? registry = null)
    {
        _config.GameplayServerConfiguration = new(5, default, default, default, mode, default);
        registry ??= new Mock<IPlayerRegistry>();
        registry.SetupGet(r => r.Players).Returns(() => players);
        registry.Setup(r => r.GetPlayerCount()).Returns(() => players.Length);
        foreach (var player in players)
        {
            IPlayer found = player;
            registry.Setup(r => r.TryGetPlayer(player.HashedUserId, out found)).Returns(true);
        }
        _instance.SetupGet(x => x.State).Returns(MultiplayerGameState.Lobby);
        return new LobbyManager(_config, _instance.Object, registry.Object, _packets.Object, _gameplay.Object, _draw);
    }

    [Fact]
    public void MP039_SeparatePacketsForSameChartBeatFirstPlayersMinority()
    {
        var players = new[] { Recommend("a", "A"), Recommend("b", "B"), Recommend("c", "C") };
        using var lobby = Lobby(players);
        lobby.Update();
        var previous = players.Single(p => p.BeatmapIdentifier!.LevelId == lobby.SelectedBeatmap!.LevelId);
        foreach (var p in players) p.BeatmapIdentifier = null;
        lobby.Update();
        Assert.Null(lobby.SelectedBeatmap);

        previous.BeatmapIdentifier = Chart("A");
        foreach (var other in players.Where(p => p != previous))
            other.BeatmapIdentifier = Chart("B");
        lobby.Update();
        Assert.Equal("B", lobby.SelectedBeatmap!.LevelId);
    }

    [Fact]
    public void MP039_StableTieDrawsOnceAndReevaluatesWhenLeadersChange()
    {
        var players = new[] { Recommend("a", "A"), Recommend("b", "B"), Recommend("c", "C") };
        using var lobby = Lobby(players);
        lobby.Update();
        var selected = lobby.SelectedBeatmap;
        Assert.Equal("C", selected!.LevelId);
        Array.Reverse(players);
        foreach (var player in players) player.BeatmapIdentifier = Chart(player.BeatmapIdentifier!.LevelId);
        for (int i = 0; i < 10; i++) lobby.Update();
        Assert.Same(selected, lobby.SelectedBeatmap);
        Assert.Equal(1, _draw.Draws);

        players[1].BeatmapIdentifier = Chart("A");
        lobby.Update();
        Assert.Equal("A", lobby.SelectedBeatmap!.LevelId);
        players[1].BeatmapIdentifier = Chart("B");
        lobby.Update();
        Assert.Equal(2, _draw.Draws);
    }

    [Fact]
    public void MP039_DifferentDifficultiesAndCharacteristicsAreDistinctChoices()
    {
        var players = new[] { Recommend("a", "A"), Recommend("b", "A"), Recommend("c", "A") };
        players[1].BeatmapIdentifier = Chart("A", BeatmapDifficulty.Expert);
        players[2].BeatmapIdentifier = Chart("A", mode: "OneSaber");
        using var lobby = Lobby(players);
        lobby.Update();
        Assert.Equal("OneSaber", lobby.SelectedBeatmap!.Characteristic);
        players[0].BeatmapIdentifier = Chart("A", BeatmapDifficulty.Expert);
        lobby.Update();
        Assert.Equal(BeatmapDifficulty.Expert, lobby.SelectedBeatmap!.Difficulty);
        Assert.Equal("Standard", lobby.SelectedBeatmap.Characteristic);
    }

    [Fact]
    public void MP040_TheMajorityModifierBundleWinsByValueAndNoFailDoesNotMutateVotes()
    {
        var players = new[] { Recommend("a", "A"), Recommend("b", "A"), Recommend("c", "A") };
        players[0].Modifiers = new GameplayModifiers { FastNotes = true };
        foreach (var player in players.Skip(1))
            player.Modifiers = new GameplayModifiers { NoBombs = true, Speed = GameplayModifiers.SongSpeed.Faster };

        using var lobby = Lobby(players);
        lobby.Update();
        var selected = lobby.SelectedModifiers;
        Assert.True(selected.NoBombs);
        Assert.Equal(GameplayModifiers.SongSpeed.Faster, selected.Speed);
        Assert.False(selected.FastNotes);
        Assert.True(selected.NoFailOn0Energy);
        Assert.All(players, p => Assert.False(p.Modifiers.NoFailOn0Energy));
        lobby.Update();
        Assert.Same(selected, lobby.SelectedModifiers);

        _config.ApplyNoFailModifier = false;
        players[1].Modifiers = new GameplayModifiers { FastNotes = true };
        lobby.Update();
        Assert.True(lobby.SelectedModifiers.FastNotes);
        Assert.False(lobby.SelectedModifiers.NoBombs);
        Assert.False(lobby.SelectedModifiers.NoFailOn0Energy);
    }

    [Fact]
    public void MP040_EmptyModifierVoteHonorsNoFailPolicy()
    {
        using var lobby = Lobby(Array.Empty<IPlayer>());
        lobby.Update();
        Assert.True(lobby.SelectedModifiers.NoFailOn0Energy);
        _config.ApplyNoFailModifier = false;
        lobby.Update();
        Assert.False(lobby.SelectedModifiers.NoFailOn0Energy);
    }

    [Fact]
    public void MP041_RandomPlayerDrawIncludesTheLastParticipant()
    {
        var players = new[] { Recommend("a", "A"), Recommend("b", "B"), Recommend("c", "C") };
        using var lobby = Lobby(players, SongSelectionMode.RandomPlayerPicks);
        lobby.Update();
        Assert.Equal("C", lobby.SelectedBeatmap!.LevelId);
        Assert.Equal(1, _draw.Draws);
    }

    [Fact]
    public void MP041_RandomPlayerDrawToleratesAnEmptyRoom()
    {
        using var lobby = Lobby(Array.Empty<IPlayer>(), SongSelectionMode.RandomPlayerPicks);
        lobby.Update();
        Assert.Null(lobby.SelectedBeatmap);
        Assert.Equal(0, _draw.Draws);
    }

    [Fact]
    public void MP041_SolePlayerCanBeChosen()
    {
        using var lobby = Lobby(new[] { Recommend("a", "A") }, SongSelectionMode.RandomPlayerPicks);
        lobby.Update();
        Assert.Equal("A", lobby.SelectedBeatmap!.LevelId);
    }

    [Fact]
    public void MP042_IncompleteDifficultyDoesNotVetoAnotherPlayersValidVote()
    {
        var players = new[] { Recommend("a", "custom_level_A"), Recommend("b", "custom_level_A"),
                              Recommend("c", "B") };
        players[2].BeatmapIdentifier = null;
        players[0].MapHash = players[1].MapHash = "A";
        players[0].BeatmapDifficultiesRequirements[(uint)BeatmapDifficulty.Hard] = Array.Empty<string>();
        players[1].BeatmapDifficultiesRequirements[(uint)BeatmapDifficulty.Expert] = Array.Empty<string>();

        using var lobby = Lobby(players);
        lobby.Update();
        Assert.Equal("custom_level_A", lobby.SelectedBeatmap?.LevelId);

        // The incomplete recommendation does not count as a vote on its own.
        players[0].BeatmapIdentifier = null;
        lobby.Update();
        Assert.Null(lobby.SelectedBeatmap);
    }

    [Fact]
    public void MP047_RandomPlayerKeepsOriginalModifiersWhenNoFailIsForced()
    {
        var player = Recommend("a", "A");
        player.Modifiers.NoBombs = true;
        _config.ApplyNoFailModifier = true;
        using var lobby = Lobby(new[] { player }, SongSelectionMode.RandomPlayerPicks);
        lobby.Update();
        Assert.True(lobby.SelectedModifiers.NoBombs);
        Assert.True(lobby.SelectedModifiers.NoFailOn0Energy);
        Assert.False(player.Modifiers.NoFailOn0Energy);
        var selected = lobby.SelectedModifiers;
        lobby.Update();
        Assert.Same(selected, lobby.SelectedModifiers);
        _config.ApplyNoFailModifier = false;
        lobby.Update();
        Assert.False(lobby.SelectedModifiers.NoFailOn0Energy);
        Assert.True(lobby.SelectedModifiers.NoBombs);
    }

    [Theory]
    [InlineData("Chroma")]
    [InlineData("Mapping Extensions")]
    [InlineData("Noodle Extensions")]
    public void MP042_OneDisabledRequirementExcludesTheChartUntilAllowed(string blocked)
    {
        var players = new[] { Recommend("a", "B"), Recommend("b", "custom_level_A"),
                              Recommend("c", "custom_level_A") };
        // One client has not supplied its custom metadata yet. The other already
        // reported a requirement that the room explicitly forbids.
        players[1].MapHash = "A";
        players[1].BeatmapDifficultiesRequirements[(uint)BeatmapDifficulty.Hard] = new[] { blocked };
        _config.AllowChroma = blocked != "Chroma";
        _config.AllowMappingExtensions = blocked != "Mapping Extensions";
        _config.AllowNoodleExtensions = blocked != "Noodle Extensions";
        using var lobby = Lobby(players);
        lobby.Update();
        Assert.Equal("B", lobby.SelectedBeatmap!.LevelId);
        _config.AllowChroma = _config.AllowMappingExtensions = _config.AllowNoodleExtensions = true;
        lobby.Update();
        Assert.Equal("custom_level_A", lobby.SelectedBeatmap!.LevelId);
    }

    [Theory]
    [InlineData(EntitlementStatus.NotOwned, false, false, true, "B")]
    [InlineData(EntitlementStatus.NotOwned, true, false, true, "A")]
    [InlineData(EntitlementStatus.NotOwned, false, true, true, "A")]
    [InlineData(EntitlementStatus.NotOwned, false, false, false, "A")]
    [InlineData(EntitlementStatus.NotDownloaded, false, false, true, "A")]
    [InlineData(EntitlementStatus.Unknown, false, false, true, "A")]
    public void MP042_OnlyParticipantsMissingAnEntitlementBlockTheWinningLevel(
        EntitlementStatus status, bool spectating, bool background, bool wantsToPlay, string expected)
    {
        var players = new[] { Recommend("a", "A"), Recommend("b", "A"), Recommend("c", "B") };
        var other = Mock.Get(players[2]);
        other.Setup(p => p.GetEntitlement("A")).Returns(status);
        other.SetupGet(p => p.IsSpectating).Returns(spectating);
        other.SetupGet(p => p.IsBackgrounded).Returns(background);
        other.SetupGet(p => p.WantsToPlayNextLevel).Returns(wantsToPlay);
        using var lobby = Lobby(players);
        lobby.Update();
        Assert.Equal(expected, lobby.SelectedBeatmap!.LevelId);
        other.Setup(p => p.GetEntitlement("A")).Returns(EntitlementStatus.Ok);
        lobby.Update();
        Assert.Equal("A", lobby.SelectedBeatmap!.LevelId);
    }

    [Fact]
    public void MP042_NoEligibleMapClearsAnEarlierSelection()
    {
        var players = new[] { Recommend("a", "A"), Recommend("b", "A") };
        using var lobby = Lobby(players);
        lobby.Update();
        Assert.NotNull(lobby.SelectedBeatmap);
        Mock.Get(players[0]).Setup(p => p.GetEntitlement("A")).Returns(EntitlementStatus.NotOwned);
        lobby.Update();
        Assert.Null(lobby.SelectedBeatmap);
    }

    [Theory]
    [InlineData(false, "entitlement")]
    [InlineData(true, "entitlement")]
    [InlineData(false, "beatmap")]
    [InlineData(true, "beatmap")]
    [InlineData(false, "modifiers")]
    [InlineData(true, "modifiers")]
    public void MP042_ChangedVoteAfterStartLevelRequiresFreshCountdown(bool waiting, string change)
    {
        long now = 0;
        var players = new[] { Recommend("a", "A"), Recommend("b", "A"), Recommend("c", "B") };
        foreach (var p in players)
        {
            Mock.Get(p).SetupProperty(x => x.IsReady, true);
            Mock.Get(p).Setup(x => x.GetEntitlement("B")).Returns(EntitlementStatus.Ok);
        }
        _instance.SetupGet(i => i.RunTime).Returns(() => now);
        using var lobby = Lobby(players);
        StartLevelPacket[] Starts() => _packets.Invocations.Select(i => i.Arguments.FirstOrDefault())
            .OfType<StartLevelPacket>().ToArray();

        lobby.Update();
        Assert.Equal(CountdownState.StartBeatmapCountdown, lobby.CountDownState);
        if (waiting)
        {
            now = lobby.CountdownEndTime;
            lobby.Update();
            Assert.Equal(CountdownState.WaitingForEntitlement, lobby.CountDownState);
        }
        Assert.Equal("A", Starts().Last().Beatmap.LevelId);

        if (change == "entitlement")
            Mock.Get(players[2]).Setup(x => x.GetEntitlement("A")).Returns(EntitlementStatus.NotOwned);
        else if (change == "beatmap")
            players[1].BeatmapIdentifier = Chart("B");
        else
            foreach (var p in players)
            {
                p.Modifiers.NoBombs = true;
                Mock.Get(p).Setup(x => x.GetEntitlement("A")).Returns(EntitlementStatus.Ok);
            }
        now = lobby.CountdownEndTime;
        lobby.Update();
        _gameplay.Verify(g => g.SetBeatmap(It.IsAny<BeatmapIdentifier>(), It.IsAny<GameplayModifiers>()), Times.Never);
        Assert.Contains(_packets.Invocations, i => i.Arguments.FirstOrDefault() is CancelLevelStartPacket);
        Assert.All(Starts(), packet => Assert.Equal("A", packet.Beatmap.LevelId));
        Assert.Equal(CountdownState.NotCountingDown, lobby.CountDownState);
        Assert.All(players, p => Assert.False(p.IsReady));

        foreach (var p in players) p.IsReady = true;
        lobby.Update();
        string next = change == "modifiers" ? "A" : "B";
        Assert.Equal(next, Starts().Last().Beatmap.LevelId);
        Assert.Equal(change == "modifiers", Starts().Last().Modifiers.NoBombs);
        now = lobby.CountdownEndTime;
        lobby.Update();
        _gameplay.Verify(g => g.SetBeatmap(It.Is<BeatmapIdentifier>(b => b.LevelId == next),
            It.Is<GameplayModifiers>(m => m.NoBombs == (change == "modifiers"))), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MP051_RandomSelectionFollowsTheSamePlayerAcrossTicksAndPacketOrder(bool countingDown)
    {
        var players = new[] { Recommend("a", "A"), Recommend("b", "B") };
        Mock.Get(players[0]).SetupProperty(x => x.IsReady, countingDown);
        players[1].Modifiers.NoBombs = true;
        using var lobby = Lobby(players, SongSelectionMode.RandomPlayerPicks);
        lobby.Update();
        Assert.Equal(countingDown ? CountdownState.CountingDown : CountdownState.NotCountingDown, lobby.CountDownState);
        var selected = lobby.SelectedBeatmap;
        Assert.Equal("B", selected!.LevelId);

        Array.Reverse(players);
        players[0].BeatmapIdentifier = Chart("B");
        for (var tick = 0; tick < 10; tick++) lobby.Update();
        Assert.Equal(1, _draw.Draws);
        Assert.Same(selected, lobby.SelectedBeatmap);
        Assert.True(lobby.SelectedModifiers.NoBombs);

        players[0].BeatmapIdentifier = Chart("C");
        players[0].Modifiers = new GameplayModifiers { FastNotes = true };
        lobby.Update();
        Assert.Equal("C", lobby.SelectedBeatmap!.LevelId);
        Assert.True(lobby.SelectedModifiers.FastNotes);
        Assert.Equal(1, _draw.Draws);

        players[0] = Recommend("d", "D");
        lobby.Update();
        Assert.Equal(2, _draw.Draws);
        Assert.Equal("A", lobby.SelectedBeatmap!.LevelId);
        Assert.False(lobby.SelectedModifiers.FastNotes);
    }

    [Theory]
    [InlineData("blank")]
    [InlineData("blocked")]
    [InlineData("unowned")]
    public void MP051_UnstartablePickDoesNotStarveAPlayableAlternative(string reason)
    {
        var players = new[] { Recommend("a", "A"), Recommend("b", "B") };
        var selected = players[1];
        selected.Modifiers.NoBombs = true;
        using var lobby = Lobby(players, SongSelectionMode.RandomPlayerPicks);
        lobby.Update();
        Assert.Equal("B", lobby.SelectedBeatmap!.LevelId);

        if (reason == "blank") selected.BeatmapIdentifier = null;
        if (reason == "blocked")
        {
            selected.MapHash = "B";
            selected.BeatmapDifficultiesRequirements[(uint)BeatmapDifficulty.Hard] = new[] { "Chroma" };
            _config.AllowChroma = false;
        }
        if (reason == "unowned")
            Mock.Get(players[0]).Setup(p => p.GetEntitlement("B")).Returns(EntitlementStatus.NotOwned);
        for (var tick = 0; tick < 5; tick++) lobby.Update();
        Assert.Equal("A", lobby.SelectedBeatmap?.LevelId);
        Assert.False(lobby.SelectedModifiers.NoBombs);

        selected.BeatmapIdentifier = Chart("B");
        _config.AllowChroma = true;
        Mock.Get(players[0]).Setup(p => p.GetEntitlement("B")).Returns(EntitlementStatus.NotDownloaded);
        lobby.Update();
        Assert.Equal("B", lobby.SelectedBeatmap!.LevelId);
        Assert.True(lobby.SelectedModifiers.NoBombs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MP051_AnnouncedRandomChartAndModifiersStayTogetherUntilRoundEnd(bool waiting)
    {
        long now = 0;
        var players = new[] { Recommend("a", "A"), Recommend("b", "B") };
        foreach (var p in players) Mock.Get(p).SetupProperty(x => x.IsReady, true);
        players[1].Modifiers.FastNotes = true;
        _instance.SetupGet(i => i.RunTime).Returns(() => now);
        using var lobby = Lobby(players, SongSelectionMode.RandomPlayerPicks);
        lobby.Update();
        Assert.Equal(CountdownState.StartBeatmapCountdown, lobby.CountDownState);
        now = lobby.CountdownEndTime;
        if (waiting)
        {
            lobby.Update();
            Assert.Equal(CountdownState.WaitingForEntitlement, lobby.CountDownState);
        }

        players[1].BeatmapIdentifier = Chart("C");
        players[1].Modifiers = new GameplayModifiers { NoBombs = true };
        foreach (var p in players) Mock.Get(p).Setup(x => x.GetEntitlement("B")).Returns(EntitlementStatus.Ok);
        lobby.Update();
        _gameplay.Verify(g => g.SetBeatmap(It.Is<BeatmapIdentifier>(b => b.LevelId == "B"),
            It.Is<GameplayModifiers>(m => m.FastNotes && !m.NoBombs)), Times.Once);
        Assert.Equal(CountdownState.NotCountingDown, lobby.CountDownState);
        Assert.Equal(1, _draw.Draws);

        foreach (var p in players) p.IsReady = false;
        lobby.Update();
        Assert.Equal(2, _draw.Draws);
        Assert.Equal("C", lobby.SelectedBeatmap!.LevelId);
        Assert.True(lobby.SelectedModifiers.NoBombs);
    }

    [Fact]
    public void MP051_LockedMissingEntitlementCancelsBeforeAnotherPick()
    {
        var players = new[] { Recommend("a", "A"), Recommend("b", "B") };
        foreach (var p in players) Mock.Get(p).SetupProperty(x => x.IsReady, true);
        using var lobby = Lobby(players, SongSelectionMode.RandomPlayerPicks);
        lobby.Update();
        Assert.Equal(CountdownState.StartBeatmapCountdown, lobby.CountDownState);
        Mock.Get(players[0]).Setup(p => p.GetEntitlement("B")).Returns(EntitlementStatus.NotOwned);
        lobby.Update();
        Assert.Equal(CountdownState.NotCountingDown, lobby.CountDownState);
        Assert.Contains(_packets.Invocations, i => i.Arguments.FirstOrDefault() is CancelLevelStartPacket);
        _gameplay.Verify(g => g.SetBeatmap(It.IsAny<BeatmapIdentifier>(), It.IsAny<GameplayModifiers>()), Times.Never);
        lobby.Update();
        Assert.Equal("A", lobby.SelectedBeatmap?.LevelId);
        Assert.All(players, p => Assert.False(p.IsReady));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void MP051_NonParticipatingPlayersDoNotVetoRandomCharts(bool spectating, bool background, bool playing)
    {
        var players = new[] { Recommend("a", "A"), Recommend("b", "B") };
        var other = Mock.Get(players[0]);
        other.Setup(p => p.GetEntitlement("B")).Returns(EntitlementStatus.NotOwned);
        other.SetupGet(p => p.IsSpectating).Returns(spectating);
        other.SetupGet(p => p.IsBackgrounded).Returns(background);
        other.SetupGet(p => p.WantsToPlayNextLevel).Returns(playing);
        using var lobby = Lobby(players, SongSelectionMode.RandomPlayerPicks);
        lobby.Update();
        Assert.Equal("B", lobby.SelectedBeatmap!.LevelId);
        Assert.True(lobby.CanEveryonePlayBeatmap);
    }

    [Fact]
    public void MP051_NoPlayableAlternativePreservesMissingEntitlementState()
    {
        var players = new[] { Recommend("a", "A"), Recommend("b", "B") };
        Mock.Get(players[0]).Setup(p => p.GetEntitlement(It.IsAny<string>())).Returns(EntitlementStatus.NotOwned);
        using var lobby = Lobby(players, SongSelectionMode.RandomPlayerPicks);
        lobby.Update();
        Assert.Equal("B", lobby.SelectedBeatmap!.LevelId);
        Assert.False(lobby.CanEveryonePlayBeatmap);
    }

    [Fact]
    public void MP052_DrawOnlyAmongTiedTopBundlesAndKeepTheRawVoteAcrossPolicyChanges()
    {
        var players = new[] { Recommend("a", "A"), Recommend("b", "A"), Recommend("c", "A"),
                              Recommend("d", "A"), Recommend("e", "A") };
        players[0].Modifiers.NoBombs = players[1].Modifiers.NoBombs = true;
        players[2].Modifiers.FastNotes = players[3].Modifiers.FastNotes = true;
        players[4].Modifiers.NoArrows = true;
        using var lobby = Lobby(players);
        lobby.Update();
        var original = lobby.SelectedModifiers;
        Assert.True(original.FastNotes);
        Assert.True(original.NoFailOn0Energy);
        Assert.Equal(1, _draw.Draws);
        Array.Reverse(players);
        foreach (var p in players) p.Modifiers = p.Modifiers.Copy();
        for (int tick = 0; tick < 10; tick++) lobby.Update();
        Assert.Same(original, lobby.SelectedModifiers);

        _config.ApplyNoFailModifier = false;
        lobby.Update();
        Assert.True(lobby.SelectedModifiers.FastNotes);
        Assert.False(lobby.SelectedModifiers.NoFailOn0Energy);
        Assert.Equal(1, _draw.Draws);

        players[0].Modifiers = new GameplayModifiers { NoBombs = true };
        lobby.Update();
        Assert.True(lobby.SelectedModifiers.NoBombs);
        Assert.Equal(1, _draw.Draws);
        players[0].Modifiers = new GameplayModifiers { NoArrows = true };
        lobby.Update();
        Assert.Equal(2, _draw.Draws);
        Assert.True(lobby.SelectedModifiers.NoBombs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MP052_RegistryOrderDoesNotCancelALockedTieAndTheNextRoundDrawsAgain(bool waiting)
    {
        long now = 0;
        var players = new[] { Recommend("a", "A"), Recommend("b", "A") };
        players[0].Modifiers.NoBombs = true;
        players[1].Modifiers.FastNotes = true;
        foreach (var p in players) Mock.Get(p).SetupProperty(x => x.IsReady, true);
        _instance.SetupGet(i => i.RunTime).Returns(() => now);
        using var lobby = Lobby(players);
        lobby.Update();
        var announced = lobby.SelectedModifiers.ToFlags();
        now = lobby.CountdownEndTime;
        if (waiting)
        {
            lobby.Update();
            Assert.Equal(CountdownState.WaitingForEntitlement, lobby.CountDownState);
        }
        Array.Reverse(players);
        foreach (var p in players) Mock.Get(p).Setup(x => x.GetEntitlement("A")).Returns(EntitlementStatus.Ok);
        lobby.Update();
        Assert.DoesNotContain(_packets.Invocations, i => i.Arguments.FirstOrDefault() is CancelLevelStartPacket);
        _gameplay.Verify(g => g.SetBeatmap(It.IsAny<BeatmapIdentifier>(),
            It.Is<GameplayModifiers>(m => m.ToFlags() == announced)), Times.Once);
        Assert.Equal(1, _draw.Draws);
        foreach (var p in players) p.IsReady = false;
        lobby.Update();
        Assert.Equal(2, _draw.Draws);
        Assert.True(lobby.SelectedModifiers.NoBombs);
    }

    [Fact]
    public void MP052_AChangedTieCancelsTheOldStartAndKeepsTheReplacementDraw()
    {
        var players = new[] { Recommend("a", "A"), Recommend("b", "A") };
        players[0].Modifiers.NoBombs = true;
        players[1].Modifiers.FastNotes = true;
        foreach (var p in players) Mock.Get(p).SetupProperty(x => x.IsReady, true);
        using var lobby = Lobby(players);
        lobby.Update();
        Assert.Equal(CountdownState.StartBeatmapCountdown, lobby.CountDownState);
        players[1].Modifiers = new GameplayModifiers { NoArrows = true };
        lobby.Update();
        Assert.Contains(_packets.Invocations, i => i.Arguments.FirstOrDefault() is CancelLevelStartPacket);
        Assert.All(players, p => Assert.False(p.IsReady));
        Assert.True(lobby.SelectedModifiers.NoArrows);
        Array.Reverse(players);
        lobby.Update();
        Assert.Equal(2, _draw.Draws);
        Assert.True(lobby.SelectedModifiers.NoArrows);
    }

    [Theory]
    [InlineData(false, "recommendation")]
    [InlineData(true, "recommendation")]
    [InlineData(false, "metadata")]
    [InlineData(true, "metadata")]
    [InlineData(false, "departure")]
    [InlineData(true, "departure")]
    [InlineData(false, "modifiers")]
    [InlineData(true, "modifiers")]
    [InlineData(false, "repeat")]
    [InlineData(true, "repeat")]
    [InlineData(false, "clear")]
    [InlineData(true, "clear")]
    public void MP076_ManagerChangeAfterStartLevelRequiresFreshReadiness(bool waiting, string change)
    {
        const string a = "custom_level_A", b = "custom_level_B";
        var owner = Recommend("owner", a);
        var next = Recommend("next", b);
        var players = new[] { owner, next };
        foreach (var player in players)
        {
            Mock.Get(player).SetupProperty(p => p.IsReady, true);
            Mock.Get(player).Setup(p => p.GetEntitlement(b)).Returns(EntitlementStatus.Ok);
        }
        long now = 0;
        _instance.SetupGet(i => i.RunTime).Returns(() => now);
        _config.ServerOwnerId = owner.HashedUserId;
        var registry = new Mock<IPlayerRegistry>();
        using var lobby = Lobby(players, SongSelectionMode.ManagerPicks, registry);
        StartLevelPacket[] Starts() => _packets.Invocations.Select(i => i.Arguments.FirstOrDefault())
            .OfType<StartLevelPacket>().ToArray();

        lobby.Update();
        Assert.Equal(CountdownState.StartBeatmapCountdown, lobby.CountDownState);
        now = lobby.CountdownEndTime;
        if (waiting)
        {
            lobby.Update();
            Assert.Equal(CountdownState.WaitingForEntitlement, lobby.CountDownState);
        }
        var announced = Starts();
        Assert.Equal(a, announced.Last().Beatmap.LevelId);
        switch (change)
        {
            case "clear":
                owner.BeatmapIdentifier = null;
                break;
            case "recommendation":
                owner.BeatmapIdentifier = Chart(b);
                break;
            case "metadata":
                // The real custom-song handler edits the existing identifier in place.
                new MpBeatmapPacketHandler(lobby).Handle(owner, new MpBeatmapPacket
                {
                    levelHash = "B", characteristic = "Standard", difficulty = (uint)BeatmapDifficulty.Hard,
                    requirements = { [(uint)BeatmapDifficulty.Hard] = Array.Empty<string>() }
                });
                break;
            case "departure":
                players = new[] { next };
                registry.SetupGet(r => r.Players).Returns(players);
                _config.ServerOwnerId = next.HashedUserId;
                break;
            case "modifiers":
                owner.Modifiers = new GameplayModifiers { NoBombs = true };
                break;
            case "repeat":
                owner.BeatmapIdentifier = Chart(a);
                owner.Modifiers = new GameplayModifiers();
                break;
        }
        foreach (var player in players)
            Mock.Get(player).Setup(p => p.GetEntitlement(a)).Returns(EntitlementStatus.Ok);

        lobby.Update();
        if (change == "repeat")
        {
            _gameplay.Verify(g => g.SetBeatmap(It.Is<BeatmapIdentifier>(m => m.LevelId == a),
                It.IsAny<GameplayModifiers>()), Times.Once);
            Assert.DoesNotContain(_packets.Invocations, i => i.Arguments.FirstOrDefault() is CancelLevelStartPacket);
            return;
        }
        _gameplay.Verify(g => g.SetBeatmap(It.IsAny<BeatmapIdentifier>(), It.IsAny<GameplayModifiers>()), Times.Never);
        Assert.Equal(CountdownState.NotCountingDown, lobby.CountDownState);
        Assert.Contains(_packets.Invocations, i => i.Arguments.FirstOrDefault() is CancelLevelStartPacket);
        Assert.All(players, p => Assert.False(p.IsReady));
        Assert.Equal(announced.Length, Starts().Length);
        Assert.All(announced, start => Assert.Equal(a, start.Beatmap.LevelId));
        if (change == "clear")
        {
            Assert.Contains(_packets.Invocations, i => i.Arguments.FirstOrDefault() is ClearSelectedBeatmap);
            owner.BeatmapIdentifier = Chart(b);
        }
        lobby.Update();
        Assert.Equal(CountdownState.NotCountingDown, lobby.CountDownState);

        foreach (var player in players) player.IsReady = true;
        lobby.Update();
        var replacement = change == "modifiers" ? a : b;
        Assert.Equal(replacement, Starts().Last().Beatmap.LevelId);
        Assert.Equal(change == "modifiers", Starts().Last().Modifiers.NoBombs);
        now = lobby.CountdownEndTime;
        lobby.Update();
        _gameplay.Verify(g => g.SetBeatmap(It.Is<BeatmapIdentifier>(m => m.LevelId == replacement),
            It.Is<GameplayModifiers>(mods => mods.NoBombs == (change == "modifiers"))), Times.Once);
    }
}
