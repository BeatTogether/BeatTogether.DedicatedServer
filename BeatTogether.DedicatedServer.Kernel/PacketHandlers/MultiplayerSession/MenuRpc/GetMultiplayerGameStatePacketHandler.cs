using BeatTogether.Core.Enums;
using BeatTogether.DedicatedServer.Ignorance.IgnoranceCore;
using BeatTogether.DedicatedServer.Kernel.Abstractions;
using BeatTogether.DedicatedServer.Kernel.Enums;
using BeatTogether.DedicatedServer.Kernel.Managers.Abstractions;
using BeatTogether.DedicatedServer.Messaging.Packets.MultiplayerSession.MenuRpc;
using Serilog;

namespace BeatTogether.DedicatedServer.Kernel.PacketHandlers.MultiplayerSession.MenuRpc
{
    public sealed class GetMultiplayerGameStatePacketHandler : BasePacketHandler<GetMultiplayerGameStatePacket>
    {
        private readonly IDedicatedInstance _instance;
        private readonly IPacketDispatcher _packetDispatcher;
        private readonly IGameplayManager _gameplayManager;
        private readonly ILogger _logger = Log.ForContext<GetMultiplayerGameStatePacketHandler>();

        public GetMultiplayerGameStatePacketHandler(
            IDedicatedInstance instance,
            IPacketDispatcher packetDispatcher,
            IGameplayManager gameplayManager)
        {
            _instance = instance;
            _packetDispatcher = packetDispatcher;
            _gameplayManager = gameplayManager;
        }

        public override void Handle(IPlayer sender, GetMultiplayerGameStatePacket packet)
        {
            _logger.Debug(
                $"Handling packet of type '{nameof(GetMultiplayerGameStatePacket)}' " +
                $"(SenderId={sender.ConnectionId})."
            );

            _packetDispatcher.SendToPlayer(sender, new SetMultiplayerGameStatePacket
            {
                // The lobby caches this first reply. During results a new arrival stays
                // in the menu and must start the next song as a participant, not a late joiner.
                State = sender.InLobby && _gameplayManager.State == GameplayManagerState.Results
                    ? MultiplayerGameState.Lobby
                    : _instance.State
            }, IgnoranceChannelTypes.Reliable);
        }
    }
}
