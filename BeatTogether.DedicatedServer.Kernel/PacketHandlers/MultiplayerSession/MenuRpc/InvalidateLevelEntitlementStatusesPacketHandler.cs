using System.Collections.Generic;
using BeatTogether.Core.Enums;
using BeatTogether.DedicatedServer.Ignorance.IgnoranceCore;
using BeatTogether.DedicatedServer.Kernel.Abstractions;
using BeatTogether.DedicatedServer.Kernel.Managers.Abstractions;
using BeatTogether.DedicatedServer.Messaging.Enums;
using BeatTogether.DedicatedServer.Messaging.Packets.MultiplayerSession.MenuRpc;

namespace BeatTogether.DedicatedServer.Kernel.PacketHandlers.MultiplayerSession.MenuRpc
{
    public sealed class InvalidateLevelEntitlementStatusesPacketHandler
        : BasePacketHandler<InvalidateLevelEntitlementStatusesPacket>
    {
        private readonly IPacketDispatcher _packets;
        private readonly IPlayerRegistry _players;
        private readonly ILobbyManager _lobby;

        public InvalidateLevelEntitlementStatusesPacketHandler(IPacketDispatcher packets,
            IPlayerRegistry players, ILobbyManager lobby)
        {
            _packets = packets;
            _players = players;
            _lobby = lobby;
        }

        public override void Handle(IPlayer sender, InvalidateLevelEntitlementStatusesPacket packet)
        {
            // The notification covers this player's whole library. Only renew
            // known answers in use. Pending queries are already Unknown.
            var levels = new HashSet<string>();
            var affected = new List<IPlayer>();
            foreach (var player in _players.Players)
            {
                if (player.BeatmapIdentifier?.LevelId is not { Length: > 0 } level) continue;
                // Only the announced custom chart has enough context for a reply.
                if (!level.StartsWith("custom_level_", System.StringComparison.Ordinal)
                    || sender.Instance._configuration.GameplayServerConfiguration.SongSelectionMode is not (SongSelectionMode.Vote or SongSelectionMode.RandomPlayerPicks))
                    levels.Add(level);
                if (sender.GetEntitlement(player.BeatmapIdentifier) == EntitlementStatus.NotOwned)
                    affected.Add(player);
            }
            if (_lobby.SelectedBeatmap?.LevelId is { Length: > 0 } selected)
                levels.Add(selected);
            levels.RemoveWhere(level => sender.GetEntitlement(level) == EntitlementStatus.Unknown);
            sender.InvalidateEntitlements();
            foreach (var player in affected)
                player.UpdateEntitlement = true;
            foreach (var level in levels)
                _packets.SendToPlayer(sender, new GetIsEntitledToLevelPacket { LevelId = level },
                    IgnoranceChannelTypes.Reliable);
        }
    }
}
