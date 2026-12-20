using BeatTogether.Core.Enums;
using BeatTogether.DedicatedServer.Ignorance.IgnoranceCore;
using BeatTogether.DedicatedServer.Kernel.Abstractions;
using BeatTogether.DedicatedServer.Kernel.Configuration;
using BeatTogether.DedicatedServer.Kernel.Enums;
using BeatTogether.DedicatedServer.Kernel.Managers;
using BeatTogether.DedicatedServer.Messaging.Abstractions;
using BeatTogether.DedicatedServer.Messaging.Enums;
using BeatTogether.DedicatedServer.Messaging.Models;
using BeatTogether.DedicatedServer.Messaging.Packets.MultiplayerSession.GameplayRpc;
using Moq;
using Xunit;

namespace BeatTogether.DedicatedServer.Tests;

public class GameplayResultsTests
{
    [Theory]
    [InlineData(LevelEndStateType.Failed, 250, true)]
    [InlineData(LevelEndStateType.Cleared, 250, true)]
    [InlineData(LevelEndStateType.Incomplete, 250, false)]
    [InlineData(LevelEndStateType.Failed, 0, false)]
    public async Task CompletedRoundPreservesConfiguredResultsWindow(LevelEndStateType endState, long resultsTime, bool expectResultsWindow)
    {
        var players = Enumerable.Range(1, 2).Select(index =>
        {
            var player = new Mock<IPlayer>();
            player.SetupGet(p => p.HashedUserId).Returns("player" + index);
            player.SetupGet(p => p.WantsToPlayNextLevel).Returns(true);
            return player.Object;
        }).ToArray();
        var registry = new Mock<IPlayerRegistry>();
        registry.SetupGet(r => r.Players).Returns(players);
        var instance = new Mock<IDedicatedInstance>();
        var config = new InstanceConfiguration();
        config.CountdownConfig.ResultsScreenTime = resultsTime;
        instance.SetupGet(i => i._configuration).Returns(config);
        instance.SetupGet(i => i.State).Returns(MultiplayerGameState.Game);
        var dispatcher = new Mock<IPacketDispatcher>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Setup(d => d.SendToNearbyPlayers(It.IsAny<INetSerializable>(), It.IsAny<IgnoranceChannelTypes>()))
            .Callback<INetSerializable, IgnoranceChannelTypes>((packet, _) =>
            {
                if (packet is SetSongStartTimePacket) started.TrySetResult();
                if (packet is ReturnToMenuPacket) returned.TrySetResult();
            });
        using var manager = new GameplayManager(instance.Object, registry.Object, dispatcher.Object);
        manager.SetBeatmap(new BeatmapIdentifier { LevelId = "test", Characteristic = "Standard" }, new GameplayModifiers());
        manager.StartSong(CancellationToken.None);
        foreach (var player in players)
            manager.HandleGameSceneLoaded(player, new SetGameplaySceneReadyPacket { PlayerSpecificSettings = new PlayerSpecificSettings() });
        foreach (var player in players) manager.HandleGameSongLoaded(player);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        foreach (var player in players)
            manager.HandleLevelFinished(player, new LevelFinishedPacket
            {
                HasValue0 = true,
                Results = new MultiplayerLevelCompletionResults
                {
                    PlayerLevelEndState = MultiplayerPlayerLevelEndState.NotFinished,
                    LevelCompletionResults = new LevelCompletionResults { LevelEndStateType = endState }
                }
            });
        if (expectResultsWindow)
        {
            Assert.Equal(GameplayManagerState.Results, manager.State);
            Assert.False(returned.Task.IsCompleted);
            instance.Verify(i => i.SetState(MultiplayerGameState.Lobby), Times.Never);
        }
        else Assert.True(returned.Task.IsCompleted);
        await returned.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(GameplayManagerState.None, manager.State);
        instance.Verify(i => i.SetState(MultiplayerGameState.Lobby), Times.Once);
    }
}
