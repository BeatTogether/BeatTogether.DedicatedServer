using BeatTogether.Core.Enums;
using BeatTogether.DedicatedServer.Ignorance.IgnoranceCore;
using BeatTogether.DedicatedServer.Kernel.Abstractions;
using BeatTogether.DedicatedServer.Kernel.Configuration;
using BeatTogether.DedicatedServer.Kernel.Managers;
using BeatTogether.DedicatedServer.Kernel.Managers.Abstractions;
using BeatTogether.DedicatedServer.Kernel.PacketHandlers.MultiplayerSession.MenuRpc;
using BeatTogether.DedicatedServer.Messaging.Abstractions;
using BeatTogether.DedicatedServer.Messaging.Enums;
using BeatTogether.DedicatedServer.Messaging.Models;
using BeatTogether.DedicatedServer.Messaging.Packets.MultiplayerSession.MenuRpc;
using BeatTogether.DedicatedServer.Messaging.Packets.MultiplayerSession.MpCorePackets;
using Moq;
using Xunit;

namespace BeatTogether.DedicatedServer.Tests;

public class LobbyDifficultyTests
{
    private static IPlayer ReadyPlayer(string id, BeatmapDifficulty? difficulty)
    {
        var player = new Mock<IPlayer>();
        player.SetupGet(p => p.HashedUserId).Returns(id);
        player.SetupGet(p => p.IsReady).Returns(true);
        player.SetupGet(p => p.InMenu).Returns(true);
        player.SetupGet(p => p.WantsToPlayNextLevel).Returns(true);
        player.SetupGet(p => p.Modifiers).Returns(new GameplayModifiers());
        player.Setup(p => p.GetEntitlement("A")).Returns(EntitlementStatus.Ok);
        if (difficulty.HasValue)
            player.SetupGet(p => p.BeatmapIdentifier).Returns(new BeatmapIdentifier
            {
                LevelId = "A", Characteristic = "Standard", Difficulty = difficulty.Value
            });
        return player.Object;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MP043_StartDifficultyIsIndependentOfRecipientOrder(bool reverse)
    {
        var owner = ReadyPlayer("owner", BeatmapDifficulty.Hard);
        var expert = ReadyPlayer("expert", BeatmapDifficulty.Expert);
        var guest = ReadyPlayer("guest", null);
        var players = new[] { expert, guest, owner };
        if (reverse) Array.Reverse(players);

        var config = new InstanceConfiguration
        {
            ServerOwnerId = owner.HashedUserId,
            AllowPerPlayerDifficulties = true,
            GameplayServerConfiguration = new(5, default, default, default, SongSelectionMode.ManagerPicks, default)
        };
        var registry = new Mock<IPlayerRegistry>();
        registry.SetupGet(r => r.Players).Returns(players);
        registry.Setup(r => r.TryGetPlayer(config.ServerOwnerId, out owner)).Returns(true);
        var dispatcher = new Mock<IPacketDispatcher>();
        var sent = new Dictionary<string, BeatmapDifficulty>();
        dispatcher.Setup(d => d.SendToPlayer(It.IsAny<IPlayer>(), It.IsAny<StartLevelPacket>(), IgnoranceChannelTypes.Reliable))
            .Callback<IPlayer, INetSerializable, IgnoranceChannelTypes>((player, packet, _) =>
                sent.Add(player.HashedUserId, ((StartLevelPacket)packet).Beatmap.Difficulty));

        using var lobby = new LobbyManager(config, Mock.Of<IDedicatedInstance>(i => i.State == MultiplayerGameState.Lobby),
            registry.Object, dispatcher.Object, Mock.Of<IGameplayManager>(), new Random(0));
        lobby.Update();

        Assert.Equal(BeatmapDifficulty.Expert, sent["expert"]);
        Assert.Equal((BeatmapDifficulty.Hard, BeatmapDifficulty.Hard, BeatmapDifficulty.Hard, BeatmapDifficulty.Hard),
            (sent["guest"], sent["owner"], lobby.SelectedBeatmap!.Difficulty, owner.BeatmapIdentifier!.Difficulty));
    }

    [Theory]
    [InlineData(CountdownState.StartBeatmapCountdown)]
    [InlineData(CountdownState.WaitingForEntitlement)]
    public void MP043_CountdownResendDoesNotChangeTheSelectedDifficulty(CountdownState state)
    {
        var sender = ReadyPlayer("expert", BeatmapDifficulty.Expert);
        var selected = new BeatmapIdentifier
        {
            LevelId = "A", Characteristic = "Standard", Difficulty = BeatmapDifficulty.Hard
        };
        var lobby = new Mock<ILobbyManager>();
        lobby.SetupGet(l => l.SelectedBeatmap).Returns(selected);
        lobby.SetupGet(l => l.CountDownState).Returns(state);
        lobby.Setup(l => l.GetSelectedBeatmapDifficultiesRequirements())
            .Returns(new Dictionary<uint, string[]> { [(uint)BeatmapDifficulty.Expert] = Array.Empty<string>() });
        var dispatcher = new Mock<IPacketDispatcher>();
        var handler = new GetStartedLevelPacketHandler(
            new InstanceConfiguration { AllowPerPlayerDifficulties = true },
            Mock.Of<IDedicatedInstance>(i => i.State == MultiplayerGameState.Lobby), lobby.Object,
            Mock.Of<IGameplayManager>(), dispatcher.Object);

        handler.Handle(sender, new GetStartedLevelPacket());

        dispatcher.Verify(d => d.SendToPlayer(sender, It.Is<StartLevelPacket>(p =>
            p.Beatmap.LevelId == "A" && p.Beatmap.Characteristic == "Standard" &&
            p.Beatmap.Difficulty == BeatmapDifficulty.Expert), IgnoranceChannelTypes.Reliable), Times.Once);
        Assert.Equal(BeatmapDifficulty.Hard, selected.Difficulty);
    }

    [Theory]
    [InlineData(false, BeatmapDifficulty.Hard, BeatmapDifficulty.Expert)]
    [InlineData(true, BeatmapDifficulty.Hard, BeatmapDifficulty.Expert)]
    [InlineData(false, BeatmapDifficulty.ExpertPlus, BeatmapDifficulty.ExpertPlus)]
    [InlineData(true, BeatmapDifficulty.ExpertPlus, BeatmapDifficulty.ExpertPlus)]
    public void MP069_OnlyDifficultiesOnSelectedCharacteristicCanTransfer(bool guestFirst,
        BeatmapDifficulty preferred, BeatmapDifficulty expected)
    {
        AssertStartAndResend("custom_level_A", "Standard", preferred, expected, guestFirst);
    }

    [Theory]
    [InlineData("A", "OneSaber", BeatmapDifficulty.Hard)]
    [InlineData("A", "Standard", BeatmapDifficulty.Expert)]
    [InlineData("custom_level_A", "OneSaber", BeatmapDifficulty.Hard)]
    [InlineData("custom_level_A", "Standard", BeatmapDifficulty.Expert)]
    public void MP069_WithoutMetadataOnlyAnExactChartChoiceIsPreserved(
        string level, string characteristic, BeatmapDifficulty expected)
    {
        AssertStartAndResend(level, characteristic, BeatmapDifficulty.Hard, expected, false, metadata: false);
    }

    private static void AssertStartAndResend(string level, string characteristic,
        BeatmapDifficulty preferred, BeatmapDifficulty expected, bool guestFirst, bool metadata = true)
    {
        var owner = ReadyPlayer("owner", BeatmapDifficulty.Expert);
        var guest = ReadyPlayer("guest", preferred);
        var players = guestFirst ? new[] { guest, owner } : new[] { owner, guest };
        foreach (var player in players)
        {
            var mock = Mock.Get(player);
            mock.Setup(p => p.GetEntitlement(level)).Returns(EntitlementStatus.Ok);
            player.BeatmapIdentifier!.LevelId = level;
            player.BeatmapIdentifier.Characteristic = player == owner ? "OneSaber" : characteristic;
            if (!metadata) continue;
            var requirements = new Dictionary<uint, string[]>
            {
                [(uint)BeatmapDifficulty.Expert] = Array.Empty<string>(),
                [(uint)BeatmapDifficulty.ExpertPlus] = Array.Empty<string>()
            };
            if (player == guest)
                requirements[(uint)BeatmapDifficulty.Hard] = Array.Empty<string>();
            mock.SetupGet(p => p.MapHash).Returns("A");
            mock.SetupGet(p => p.BeatmapDifficultiesRequirements).Returns(requirements);
        }

        var config = new InstanceConfiguration
        {
            ServerOwnerId = owner.HashedUserId,
            AllowPerPlayerDifficulties = true,
            GameplayServerConfiguration = new(5, default, default, default, SongSelectionMode.ManagerPicks, default)
        };
        var registry = new Mock<IPlayerRegistry>();
        registry.SetupGet(r => r.Players).Returns(players);
        registry.Setup(r => r.TryGetPlayer(config.ServerOwnerId, out owner)).Returns(true);
        var instance = Mock.Of<IDedicatedInstance>(i => i.State == MultiplayerGameState.Lobby);
        var dispatcher = new Mock<IPacketDispatcher>();
        var sent = new List<(string, BeatmapDifficulty)>();
        dispatcher.Setup(d => d.SendToPlayer(guest, It.IsAny<StartLevelPacket>(), IgnoranceChannelTypes.Reliable))
            .Callback<IPlayer, INetSerializable, IgnoranceChannelTypes>((_, packet, _) =>
            {
                var chart = ((StartLevelPacket)packet).Beatmap;
                sent.Add((chart.Characteristic, chart.Difficulty));
            });

        var game = Mock.Of<IGameplayManager>();
        using var lobby = new LobbyManager(config, instance, registry.Object, dispatcher.Object, game, new Random(0));
        lobby.Update();
        var handler = new GetStartedLevelPacketHandler(config, instance, lobby, game, dispatcher.Object);
        handler.Handle(guest, new GetStartedLevelPacket());

        Assert.Equal(new[] { ("OneSaber", expected), ("OneSaber", expected) }, sent);
        Assert.Equal(preferred, guest.BeatmapIdentifier!.Difficulty);
        Assert.Equal(BeatmapDifficulty.Expert, lobby.SelectedBeatmap!.Difficulty);
    }

    [Theory]
    [InlineData("OneSaber", false)]
    [InlineData("Standard", true)]
    public void MP069_RecommendationKeepsOnlyMatchingCharacteristicMetadata(
        string characteristic, bool keep)
    {
        var player = new Mock<IPlayer>();
        player.SetupAllProperties();
        player.SetupGet(p => p.CanRecommendBeatmaps).Returns(true);
        var registry = Mock.Of<IPlayerRegistry>(r => r.Players == new[] { player.Object });
        var lobby = Mock.Of<ILobbyManager>();
        new MpBeatmapPacketHandler(lobby).Handle(player.Object, new MpBeatmapPacket
        {
            levelHash = "A", characteristic = "Standard", difficulty = (uint)BeatmapDifficulty.Hard,
            requirements = { [(uint)BeatmapDifficulty.Hard] = Array.Empty<string>() }
        });
        new SetRecommendedBeatmapPacketHandler(Mock.Of<IPacketDispatcher>(), lobby, registry)
            .Handle(player.Object, new SetRecommendedBeatmapPacket
            {
                BeatmapIdentifier = new BeatmapIdentifier
                {
                    LevelId = "custom_level_A", Characteristic = characteristic, Difficulty = BeatmapDifficulty.Expert
                }
            });

        Assert.Equal(keep ? "A" : string.Empty, player.Object.MapHash);
        Assert.Equal(keep, player.Object.BeatmapDifficultiesRequirements.ContainsKey((uint)BeatmapDifficulty.Hard));
    }
}
