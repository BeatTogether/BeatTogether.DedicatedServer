using System.Net;
using BeatTogether.Core.Enums;
using BeatTogether.DedicatedServer.Ignorance.IgnoranceCore;
using BeatTogether.DedicatedServer.Kernel;
using BeatTogether.DedicatedServer.Kernel.Abstractions;
using BeatTogether.DedicatedServer.Kernel.Configuration;
using BeatTogether.DedicatedServer.Kernel.Managers;
using BeatTogether.DedicatedServer.Kernel.Managers.Abstractions;
using BeatTogether.DedicatedServer.Kernel.PacketHandlers;
using BeatTogether.DedicatedServer.Kernel.PacketHandlers.MultiplayerSession.MenuRpc;
using BeatTogether.DedicatedServer.Messaging.Abstractions;
using BeatTogether.DedicatedServer.Messaging.Enums;
using BeatTogether.DedicatedServer.Messaging.Models;
using BeatTogether.DedicatedServer.Messaging.Packets;
using BeatTogether.DedicatedServer.Messaging.Packets.MultiplayerSession.MenuRpc;
using Moq;
using Xunit;

namespace BeatTogether.DedicatedServer.Tests;

public sealed class SpectatorRefreshTests
{
    private static PlayerStateHash State(bool wantsToPlay, string? extra = null)
    {
        var state = new PlayerStateHash();
        state.WriteToBitMask("in_menu");
        if (wantsToPlay) state.WriteToBitMask("wants_to_play_next_level");
        if (extra != null) state.WriteToBitMask(extra);
        return state;
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "backgrounded")]
    [InlineData(true, "spectating")]
    public void MP072_MissingPlayersFollowParticipationWithoutAnotherEntitlement(bool wantsToPlay, string? extra)
    {
        var config = new InstanceConfiguration
        {
            ServerOwnerId = "host",
            GameplayServerConfiguration = new(5, default, default, default, SongSelectionMode.ManagerPicks, default)
        };
        var instance = Mock.Of<IDedicatedInstance>(i => i.State == MultiplayerGameState.Lobby && i._configuration == config);
        var players = new PlayerRegistry();
        var host = new Player(new IPEndPoint(IPAddress.Loopback, 1), instance, 1, "host", "host", "1")
        {
            State = State(true), BeatmapIdentifier = new BeatmapIdentifier { LevelId = "A", Characteristic = "Standard" }
        };
        var guest = new Player(new IPEndPoint(IPAddress.Loopback, 2), instance, 2, "guest", "guest", "2") { State = State(true) };
        players.AddPlayer(host);
        players.AddPlayer(guest);
        host.SetEntitlement("A", EntitlementStatus.Ok);

        var missing = new List<string[]>();
        var packets = new Mock<IPacketDispatcher>();
        packets.Setup(d => d.SendToPlayer(host, It.IsAny<SetPlayersMissingEntitlementsToLevelPacket>(), IgnoranceChannelTypes.Reliable))
            .Callback<IPlayer, INetSerializable, IgnoranceChannelTypes>((_, packet, _) =>
                missing.Add(((SetPlayersMissingEntitlementsToLevelPacket)packet).PlayersWithoutEntitlements));
        using var lobby = new LobbyManager(config, instance, players, packets.Object, Mock.Of<IGameplayManager>(), new Random(0));
        var states = new PlayerStatePacketHandler(lobby);
        new SetIsEntitledToLevelPacketHandler(packets.Object, lobby, players).Handle(guest,
            new SetIsEntitledToLevelPacket { LevelId = "A", Entitlement = EntitlementStatus.NotOwned });
        lobby.Update();
        Assert.Equal(new[] { "guest" }, Assert.Single(missing));
        Assert.False(host.UpdateEntitlement);
        missing.Clear();

        void Change(PlayerStateHash state)
        {
            states.Handle(guest, new PlayerStatePacket { PlayerState = state });
            lobby.Update();
        }

        Change(State(wantsToPlay, extra));
        Assert.Empty(Assert.Single(missing));
        missing.Clear();
        Change(State(wantsToPlay, extra));
        Assert.Empty(missing);
        Change(State(true));
        Assert.Equal(new[] { "guest" }, Assert.Single(missing));
    }
}
