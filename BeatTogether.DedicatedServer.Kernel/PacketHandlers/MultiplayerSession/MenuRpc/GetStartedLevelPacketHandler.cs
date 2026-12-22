using BeatTogether.Core.Enums;
using BeatTogether.DedicatedServer.Ignorance.IgnoranceCore;
using BeatTogether.DedicatedServer.Kernel.Abstractions;
using BeatTogether.DedicatedServer.Kernel.Configuration;
using BeatTogether.DedicatedServer.Kernel.Enums;
using BeatTogether.DedicatedServer.Kernel.Managers;
using BeatTogether.DedicatedServer.Kernel.Managers.Abstractions;
using BeatTogether.DedicatedServer.Messaging.Enums;
using BeatTogether.DedicatedServer.Messaging.Models;
using BeatTogether.DedicatedServer.Messaging.Packets.MultiplayerSession.MenuRpc;
using Serilog;

namespace BeatTogether.DedicatedServer.Kernel.PacketHandlers.MultiplayerSession.MenuRpc
{
    public sealed class GetStartedLevelPacketHandler : BasePacketHandler<GetStartedLevelPacket>
    {
        private readonly IDedicatedInstance _instance;
        private readonly InstanceConfiguration _configuration;
        private readonly ILobbyManager _lobbyManager;
        private readonly IGameplayManager _gameplayManager;
        private readonly IPacketDispatcher _packetDispatcher;
        private readonly ILogger _logger = Log.ForContext<GetStartedLevelPacketHandler>();

        public GetStartedLevelPacketHandler(
            InstanceConfiguration instanceConfiguration,
            IDedicatedInstance instance, 
            ILobbyManager lobbyManager,
            IGameplayManager gameplayManager, 
            IPacketDispatcher packetDispatcher)
        {
            _configuration = instanceConfiguration;
            _instance = instance;
            _lobbyManager = lobbyManager;
            _gameplayManager = gameplayManager;
            _packetDispatcher = packetDispatcher;
        }

        public override void Handle(IPlayer sender, GetStartedLevelPacket packet)
        {
            _logger.Debug(
                $"Handling packet of type '{nameof(GetStartedLevelPacket)}' " +
                $"(SenderId={sender.ConnectionId})."
            );
            // Results retain the map and Game state, but the server no longer admits scene loads.
            if (_instance.State == MultiplayerGameState.Game && _gameplayManager.State == GameplayManagerState.Results)
            {
                _packetDispatcher.SendToPlayer(sender, new CancelLevelStartPacket(), IgnoranceChannelTypes.Reliable);
                return;
            }
            if (_instance.State == MultiplayerGameState.Game && _gameplayManager.CurrentBeatmap != null && _gameplayManager.State != GameplayManagerState.None)
            {
                _packetDispatcher.SendToPlayer(sender, new StartLevelPacket
                {
                    Beatmap = _gameplayManager.CurrentBeatmap,
                    Modifiers = _gameplayManager.CurrentModifiers,
                    StartTime = _instance.RunTime
                }, IgnoranceChannelTypes.Reliable);
            }
            else
            {
                if (_lobbyManager.SelectedBeatmap is { } selected)
                {
                    bool request = sender.GetEntitlement(selected.LevelId) != EntitlementStatus.Ok;
                    if (selected.LevelId.StartsWith("custom_level_", System.StringComparison.Ordinal))
                    {
                        // A late arrival needs the chart first. Repeated requests during
                        // lobby setup must not duplicate a pending check for the same pick.
                        if (sender.SelectEntitlementChart(selected))
                        {
                            _packetDispatcher.SendToPlayer(sender, new SetSelectedBeatmap { Beatmap = selected }, IgnoranceChannelTypes.Reliable);
                            request = true;
                        }
                        else if (sender.GetEntitlement(selected.LevelId) == EntitlementStatus.Unknown)
                            request = false;
                    }
                    if (request)
                        _packetDispatcher.SendToPlayer(sender, new GetIsEntitledToLevelPacket
                        {
                            LevelId = selected.LevelId
                        }, IgnoranceChannelTypes.Reliable);

                    if(_lobbyManager.CountDownState == CountdownState.WaitingForEntitlement || _lobbyManager.CountDownState == CountdownState.StartBeatmapCountdown)
                    {
                        var difficulty = selected.Difficulty;
                        GameplayModifiers Modifiers = _lobbyManager.SelectedModifiers;
                        if (_configuration.AllowPerPlayerModifiers)
                            Modifiers = sender.Modifiers;
                        if (_configuration.AllowPerPlayerDifficulties)
                        {
                            var diff = _lobbyManager.GetSelectedBeatmapDifficultiesRequirements();
                            difficulty = LobbyManager.ResolveDifficulty(selected, sender.BeatmapIdentifier, diff);
                        }
                        _packetDispatcher.SendToPlayer(sender, new StartLevelPacket
                        {
                            Beatmap = new BeatmapIdentifier
                            {
                                LevelId = selected.LevelId,
                                Characteristic = selected.Characteristic,
                                Difficulty = difficulty
                            },
                            Modifiers = Modifiers,
                            StartTime = _lobbyManager.CountdownEndTime
                        }, IgnoranceChannelTypes.Reliable);
                    }
                }
                else
                    _packetDispatcher.SendToPlayer(sender, new CancelLevelStartPacket(), IgnoranceChannelTypes.Reliable);
            }
        }
    }
}
