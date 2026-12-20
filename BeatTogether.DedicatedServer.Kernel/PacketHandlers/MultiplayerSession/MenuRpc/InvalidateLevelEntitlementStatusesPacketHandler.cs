using System.Collections.Generic;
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
                var map = player.BeatmapIdentifier;
                if (string.IsNullOrEmpty(map?.LevelId)) continue;
                levels.Add(map.LevelId);
                if (sender.GetEntitlement(map) == EntitlementStatus.NotOwned)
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
