using BeatTogether.DedicatedServer.Ignorance.IgnoranceCore;
using BeatTogether.DedicatedServer.Kernel.Abstractions;
using BeatTogether.DedicatedServer.Kernel.Managers.Abstractions;
using BeatTogether.DedicatedServer.Messaging.Packets.MultiplayerSession.MenuRpc;
using Serilog;
using System.Linq;
using BeatTogether.Core.Enums;

namespace BeatTogether.DedicatedServer.Kernel.PacketHandlers.MultiplayerSession.MenuRpc
{
	public sealed class SetRecommendedBeatmapPacketHandler : BasePacketHandler<SetRecommendedBeatmapPacket>
	{
		private readonly IPacketDispatcher _packetDispatcher;
		private readonly ILobbyManager _lobbyManager;
		private readonly IPlayerRegistry _playerRegistry;
		private readonly ILogger _logger = Log.ForContext<SetRecommendedBeatmapPacketHandler>();

		public SetRecommendedBeatmapPacketHandler(
            IPacketDispatcher packetDispatcher,
            ILobbyManager lobbyManager,
            IPlayerRegistry playerRegistry)
        {
            _packetDispatcher = packetDispatcher;
            _lobbyManager = lobbyManager;
            _playerRegistry = playerRegistry;
        }

        public override void Handle(IPlayer sender, SetRecommendedBeatmapPacket packet)
		{
			_logger.Debug(
				$"Handling packet of type '{nameof(SetRecommendedBeatmapPacket)}' " +
				$"(SenderId={sender.ConnectionId}, LevelId={packet.BeatmapIdentifier.LevelId}, Difficulty={packet.BeatmapIdentifier.Difficulty})."
			);

            if (sender.CanRecommendBeatmaps)
			{
                if (sender.BeatmapIdentifier is { } previous
                    && (previous.LevelId != packet.BeatmapIdentifier.LevelId
                        || previous.Characteristic != packet.BeatmapIdentifier.Characteristic))
                {
                    sender.BeatmapDifficultiesRequirements = new();
                    sender.MapHash = string.Empty;
                }
				sender.BeatmapIdentifier = packet.BeatmapIdentifier;
                sender.UpdateEntitlement = true;
                // A level-only query cannot describe a custom vote before the winner is announced.
                if (packet.BeatmapIdentifier.LevelId.StartsWith("custom_level_", System.StringComparison.Ordinal))
                {
                    var mode = sender.Instance._configuration.GameplayServerConfiguration.SongSelectionMode;
                    if (mode is SongSelectionMode.Vote or SongSelectionMode.RandomPlayerPicks
                        || (mode == SongSelectionMode.ManagerPicks && sender.IsServerOwner))
                        return;
                }

                _packetDispatcher.SendToPlayers(_playerRegistry.Players.Where(p => p.GetEntitlement(sender.BeatmapIdentifier.LevelId) == Messaging.Enums.EntitlementStatus.Unknown).ToArray(), new GetIsEntitledToLevelPacket
                {
                    LevelId = packet.BeatmapIdentifier.LevelId
                }, IgnoranceChannelTypes.Reliable);
            }
        }
	}
}
