using BeatTogether.Core.Enums;
using BeatTogether.DedicatedServer.Ignorance.IgnoranceCore;
using BeatTogether.DedicatedServer.Kernel.Abstractions;
using BeatTogether.DedicatedServer.Kernel.Configuration;
using BeatTogether.DedicatedServer.Kernel.Enums;
using BeatTogether.DedicatedServer.Kernel.Managers.Abstractions;
using BeatTogether.DedicatedServer.Kernel.PacketHandlers.MultiplayerSession.MenuRpc;
using BeatTogether.DedicatedServer.Messaging.Models;
using BeatTogether.DedicatedServer.Messaging.Packets.MultiplayerSession.MenuRpc;
using Moq;
using Xunit;

namespace BeatTogether.DedicatedServer.Tests;

public sealed class LateJoinTests
{
    [Theory]
    [InlineData(GameplayManagerState.Results, true, MultiplayerGameState.Lobby)]
    [InlineData(GameplayManagerState.Results, false, MultiplayerGameState.Game)]
    [InlineData(GameplayManagerState.Gameplay, true, MultiplayerGameState.Game)]
    [InlineData(GameplayManagerState.Gameplay, false, MultiplayerGameState.Game)]
    public void MP074_OnlyLobbyPeersJoiningDuringResultsSeeLobby(GameplayManagerState phase, bool inLobby, MultiplayerGameState expected)
    {
        var instance = Mock.Of<IDedicatedInstance>(i => i.State == MultiplayerGameState.Game);
        var gameplay = Mock.Of<IGameplayManager>(m => m.State == phase);
        var guest = Mock.Of<IPlayer>(p => p.InLobby == inLobby);
        var dispatcher = new Mock<IPacketDispatcher>();
        var handler = new GetMultiplayerGameStatePacketHandler(instance, dispatcher.Object, gameplay);

        handler.Handle(guest, new GetMultiplayerGameStatePacket());

        dispatcher.Verify(d => d.SendToPlayer(guest, It.Is<SetMultiplayerGameStatePacket>(p => p.State == expected),
            IgnoranceChannelTypes.Reliable), Times.Once);
        dispatcher.VerifyNoOtherCalls();
        Assert.Equal(MultiplayerGameState.Game, instance.State);
    }

    [Theory]
    [InlineData(GameplayManagerState.SceneLoad)]
    [InlineData(GameplayManagerState.SongLoad)]
    [InlineData(GameplayManagerState.Gameplay)]
    [InlineData(GameplayManagerState.Results)]
    public void MP068_JoinOnlyStartsALevelThatCanStillBePlayed(GameplayManagerState phase)
    {
        // The room remains in Game with the last map set throughout the results window.
        var map = new BeatmapIdentifier { LevelId = "A", Characteristic = "Standard" };
        var instance = Mock.Of<IDedicatedInstance>(i => i.State == MultiplayerGameState.Game);
        var gameplay = Mock.Of<IGameplayManager>(m => m.State == phase && m.CurrentBeatmap == map &&
            m.CurrentModifiers == new GameplayModifiers());
        var lobby = Mock.Of<ILobbyManager>(l => l.SelectedBeatmap == map);
        var dispatcher = new Mock<IPacketDispatcher>();
        var handler = new GetStartedLevelPacketHandler(new InstanceConfiguration(), instance, lobby, gameplay, dispatcher.Object);
        var guest = Mock.Of<IPlayer>();

        handler.Handle(guest, new GetStartedLevelPacket());

        if (phase == GameplayManagerState.Results)
            dispatcher.Verify(d => d.SendToPlayer(guest, It.IsAny<CancelLevelStartPacket>(), IgnoranceChannelTypes.Reliable), Times.Once);
        else
            dispatcher.Verify(d => d.SendToPlayer(guest, It.Is<StartLevelPacket>(p => p.Beatmap == map), IgnoranceChannelTypes.Reliable), Times.Once);
        dispatcher.VerifyNoOtherCalls();
    }
}
