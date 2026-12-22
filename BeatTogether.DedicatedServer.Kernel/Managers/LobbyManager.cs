using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BeatTogether.Core.Enums;
using BeatTogether.DedicatedServer.Ignorance.IgnoranceCore;
using BeatTogether.DedicatedServer.Kernel.Abstractions;
using BeatTogether.DedicatedServer.Kernel.Configuration;
using BeatTogether.DedicatedServer.Kernel.Managers.Abstractions;
using BeatTogether.DedicatedServer.Messaging.Enums;
using BeatTogether.DedicatedServer.Messaging.Models;
using BeatTogether.DedicatedServer.Messaging.Packets.MultiplayerSession.MenuRpc;
using Serilog;

/*Lobby manager code
 * Contains the logic code for
 * - different game modes
 * - managing the beatmap
 * - managing the modifiers
 * - managing the countdown
 * - managing player entitlements
 * - managing when to start gameplay
 */
namespace BeatTogether.DedicatedServer.Kernel.Managers
{
	public sealed class LobbyManager : ILobbyManager, IDisposable
    {
        public bool AllPlayersReady => _playerRegistry.Players.All(p => p.IsReady || !p.WantsToPlayNextLevel || p.IsBackgrounded || p.IsSpectating); //If all are ready or spectating or backgrounded or a spectator type
        public bool AnyPlayersReady => _playerRegistry.Players.Any(p => p.IsReady && p.WantsToPlayNextLevel && !p.IsBackgrounded && !p.IsSpectating); //If anyone who is active wants to play
        public bool NoPlayersReady => !AnyPlayersReady;//no players want to play right now
        public bool AllPlayersNotWantToPlayNextLevel => _playerRegistry.Players.All(p => !p.WantsToPlayNextLevel);//if all are going to be spectating
        public bool AllPlayersAreInLobby => _playerRegistry.Players.All(p => p.InMenu);
        public bool CanEveryonePlayBeatmap => SelectedBeatmap != null && !_playerRegistry.Players.Any(p => MissingEntitlement(p, SelectedBeatmap.LevelId));
        public bool UpdateSpectatingPlayers { get; set; } = false;
        public bool ForceStartSelectedBeatmap { get; set; } = false; //For future server-side things

        public BeatmapIdentifier? SelectedBeatmap { get; private set; } = null;
        public GameplayModifiers SelectedModifiers { get; private set; } = new();
        public CountdownState CountDownState { get; private set; } = CountdownState.NotCountingDown;
        public long CountdownEndTime { get; private set; } = 0;

        private BeatmapIdentifier? _lastBeatmap = null;
        private bool _lastSpectatorState;
        private bool _LastCanEveryonePlayBeatmap;
        //private string _lastManagerId = null!;
        private readonly CancellationTokenSource _stopCts = new();
        private const int LoopTime = 100;
        public GameplayModifiers EmptyModifiers { get; } = new();

        private readonly InstanceConfiguration _configuration;
        private readonly IDedicatedInstance _instance;
        private readonly IPlayerRegistry _playerRegistry;
        private readonly IPacketDispatcher _packetDispatcher;
        private readonly IGameplayManager _gameplayManager;
        private readonly ILogger _logger = Log.ForContext<LobbyManager>();

        public LobbyManager(
            InstanceConfiguration configuration,
            IDedicatedInstance instance,
            IPlayerRegistry playerRegistry,
            IPacketDispatcher packetDispatcher,
            IGameplayManager gameplayManager
            )
        {
            _configuration = configuration;
            _instance = instance;
            _playerRegistry = playerRegistry;
            _packetDispatcher = packetDispatcher;
            _gameplayManager = gameplayManager;

            _instance.PlayerDisconnectedEvent += HandlePlayerDisconnected;
            _instance.StopEvent += Stop;
            Task.Run(() => UpdateLoop(_stopCts.Token));
        }

        public void Dispose()
        {
            _instance.PlayerDisconnectedEvent -= HandlePlayerDisconnected;
            _instance.StopEvent -= Stop;
        }

        private void HandlePlayerDisconnected(IPlayer departed)
        {
            if (!departed.WantsToPlayNextLevel || departed.IsSpectating || departed.IsBackgrounded)
                return;

            // Rebuild only the missing-player lists that contained this player.
            foreach (var player in _playerRegistry.Players)
                if (player.BeatmapIdentifier is { } map && departed.GetEntitlement(map.LevelId) == EntitlementStatus.NotOwned)
                    player.UpdateEntitlement = true;
        }

        private void Stop(IDedicatedInstance inst)
            => _stopCts.Cancel();

        private async void UpdateLoop(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Update();
                try
                {
                    await Task.Delay(LoopTime, cancellationToken);
                }
                catch (TaskCanceledException) { continue; }
                catch (OperationCanceledException) { continue; }
            }
        }

        /// <summary>
        /// Force starts the beatmap without waiting for players to download the map. If they dont download the map in time then they should end up spectating
        /// Currently not used, probably needs fixing
        /// </summary>
        public void ForceStartBeatmapUpdate()
        {
            if(SelectedBeatmap != null)
            {
                SetCountdown(CountdownState.StartBeatmapCountdown, _configuration.CountdownConfig.BeatMapStartCountdownTime);

                if (CountdownEndTime <= _instance.RunTime)
                {
                    if (CountDownState != CountdownState.WaitingForEntitlement)
                    {
                        SetCountdown(CountdownState.WaitingForEntitlement);
                    }
                    if (_playerRegistry.Players.All(p => (p.GetEntitlement(SelectedBeatmap!.LevelId) is EntitlementStatus.Ok) || p.IsSpectating || !p.WantsToPlayNextLevel || p.IsBackgrounded  || p.ForceLateJoin))
                    {
                        //starts beatmap
                        _gameplayManager.SetBeatmap(SelectedBeatmap!, SelectedModifiers);
                        _modifierLeaders.Clear();
                        Task.Run(() => _gameplayManager.StartSong(CancellationToken.None));
                        //stops countdown
                        SetCountdown(CountdownState.NotCountingDown);
                        ForceStartSelectedBeatmap = false;
                        return;
                    }
                    else
                    {
                        foreach(IPlayer p in _playerRegistry.Players)
                        {
                            if(p.GetEntitlement(SelectedBeatmap.LevelId) is EntitlementStatus.NotOwned or EntitlementStatus.Unknown || p.IsSpectating || !p.WantsToPlayNextLevel || p.ForceLateJoin)
                            {
                                p.ForceLateJoin = true;
                            }
                        }
                    }
                    if(CountdownEndTime + _configuration.SendPlayersWithoutEntitlementToSpectateTimeout <= _instance.RunTime)
                    {
                        IPlayer[] MissingEntitlement = _playerRegistry.Players.Where(p => p.GetEntitlement(SelectedBeatmap!.LevelId) is not EntitlementStatus.Ok).ToArray();
                        foreach (IPlayer p in MissingEntitlement)
                        {
                            //Force the player to join late
                            p.ForceLateJoin = true;
                            _packetDispatcher.SendToPlayer(p, new CancelLevelStartPacket(), IgnoranceChannelTypes.Reliable);
                            _packetDispatcher.SendToPlayer(p, new SetIsReadyPacket() { IsReady = false }, IgnoranceChannelTypes.Reliable);
                        }
                    }
                }
            }
        }

        public void Update()
        {
            if (_instance.State != MultiplayerGameState.Lobby)
                return;

            if (!_playerRegistry.TryGetPlayer(_configuration.ServerOwnerId, out var serverOwner) && _configuration.GameplayServerConfiguration.SongSelectionMode == SongSelectionMode.ManagerPicks)
                return;
            
            var beatmap = GetSelectedBeatmap();
            if (_configuration.GameplayServerConfiguration.SongSelectionMode == SongSelectionMode.Vote
                && beatmap != SelectedBeatmap
                && CountDownState is CountdownState.StartBeatmapCountdown or CountdownState.WaitingForEntitlement)
                CancelCountdown();

            UpdateBeatmap(beatmap, GetSelectedModifiers());

            UpdatePlayersMissingEntitlementsMessages();

            if (_configuration.GameplayServerConfiguration.SongSelectionMode == SongSelectionMode.ManagerPicks)
            {
                if (_lastBeatmap != SelectedBeatmap || _LastCanEveryonePlayBeatmap != CanEveryonePlayBeatmap || _lastSpectatorState != AllPlayersNotWantToPlayNextLevel)
                {
                    _packetDispatcher.SendToPlayer(serverOwner!, new SetIsStartButtonEnabledPacket
                    {
                        Reason = GetCannotStartGameReason(serverOwner!, CanEveryonePlayBeatmap)
                    }, IgnoranceChannelTypes.Reliable);
                }
            }

            switch (_configuration.GameplayServerConfiguration.SongSelectionMode) //server modes
            {
                case SongSelectionMode.ManagerPicks:
                    CountingDown(serverOwner!.IsReady, !serverOwner.IsReady || AllPlayersNotWantToPlayNextLevel || !CanEveryonePlayBeatmap);
                    break;
                case SongSelectionMode.Vote:
                    CountingDown(AnyPlayersReady, NoPlayersReady || AllPlayersNotWantToPlayNextLevel || !CanEveryonePlayBeatmap);
                    break;
                case SongSelectionMode.RandomPlayerPicks:
                    CountingDown(AnyPlayersReady, NoPlayersReady || AllPlayersNotWantToPlayNextLevel || !CanEveryonePlayBeatmap);
                    break;
                case SongSelectionMode.ServerPicks:
                    CountingDown(true, false);
                    break;
            }

            _LastCanEveryonePlayBeatmap = CanEveryonePlayBeatmap;
            //_lastManagerId = _configuration.ServerOwnerId;
            _lastSpectatorState = AllPlayersNotWantToPlayNextLevel;
            _lastBeatmap = SelectedBeatmap;
        }

        private void CountingDown(bool isReady, bool NotStartable)
        {
            //_logger.Debug($"CountdownEndTime '{CountdownEndTime}' RunTime '{_instance.RunTime}' BeatMapStartCountdownTime '{_configuration.CountdownConfig.BeatMapStartCountdownTime}' CountdownTimePlayersReady '{_configuration.CountdownConfig.CountdownTimePlayersReady}'");  
            // If not already counting down
            if (CountDownState == CountdownState.NotCountingDown)
            {
                if (CountdownEndTime != 0 && CountdownEndTime <= _instance.RunTime)
                    CancelCountdown();
                if (isReady && !NotStartable)
                    SetCountdown(CountdownState.CountingDown, _configuration.CountdownConfig.CountdownTimePlayersReady); //Begin normal countdown
                else if (AllPlayersReady && !NotStartable)
                    SetCountdown(CountdownState.StartBeatmapCountdown, _configuration.CountdownConfig.BeatMapStartCountdownTime); //Lock in beatmap and being starting countdown
            }
            // If counting down
            if (CountDownState != CountdownState.NotCountingDown)
            {
                //_logger.Debug($"CountdownEndTime '{CountdownEndTime}' RunTime '{_instance.RunTime}'");
                //If the beatmap is not playable or the game is not startable
                if ( NotStartable )
                {
                    _logger.Debug($"Canceling countdown check  SelectedBeatmapNull={SelectedBeatmap == null}");
                    foreach (var p in _playerRegistry.Players.Where(p => (SelectedBeatmap != null && p.GetEntitlement(SelectedBeatmap.LevelId) is EntitlementStatus.NotOwned) && !p.IsSpectating && !p.IsBackgrounded && p.WantsToPlayNextLevel))
                    {
                        _logger.Debug($"Player causing cancel UserId={p.HashedUserId} Username={p.UserName} Entitlement={(SelectedBeatmap != null ? p.GetEntitlement(SelectedBeatmap.LevelId) : "SelectedBeatmap is null")} IsSpectating={p.IsSpectating} IsBackgrounded={p.IsBackgrounded} WantsToPlayNextLevel={p.WantsToPlayNextLevel}");
                    }
                    CancelCountdown();
                    return;
                }
                if (CountdownEndTime <= _instance.RunTime)
                {
                    _logger.Debug($"Countdown finished, sending map again and waiting for entitlement check");
                    // If countdown just finished, send map then pause lobby untill all players have map downloaded
                    if (CountDownState != CountdownState.WaitingForEntitlement)
                    {
                        SetCountdown(CountdownState.WaitingForEntitlement);
                        _packetDispatcher.SendToPlayers(_playerRegistry.Players.Where(p => p.GetEntitlement(SelectedBeatmap!.LevelId) == Messaging.Enums.EntitlementStatus.Unknown).ToArray(), new GetIsEntitledToLevelPacket
                        {
                            LevelId = SelectedBeatmap!.LevelId
                        }, IgnoranceChannelTypes.Reliable);
                    }
                    if (_playerRegistry.Players.All(p => (p.GetEntitlement(SelectedBeatmap!.LevelId) is EntitlementStatus.Ok) || p.IsSpectating || !p.WantsToPlayNextLevel || p.IsBackgrounded || p.ForceLateJoin))
                    {
                        _logger.Debug($"All players have entitlement or are not playing, starting map");
                        //starts beatmap
                        _gameplayManager.SetBeatmap(SelectedBeatmap!, SelectedModifiers);
                        _modifierLeaders.Clear();
                        SetCountdown(CountdownState.NotCountingDown);
                        Task.Run(() => _gameplayManager.StartSong(CancellationToken.None));
                        return;
                    }
                    if (CountdownEndTime + _configuration.SendPlayersWithoutEntitlementToSpectateTimeout <= _instance.RunTime) //If takes too long to start then players are sent to spectate by telling them the beatmap already started
                    {
                        _logger.Debug($"Took too long to start, kicking problem players");
                        IPlayer[] MissingEntitlement = _playerRegistry.Players.Where(p => p.GetEntitlement(SelectedBeatmap!.LevelId) is not EntitlementStatus.Ok &&  !p.IsSpectating && p.WantsToPlayNextLevel && !p.IsBackgrounded).ToArray();
                        foreach (IPlayer p in MissingEntitlement)
                        {
                            /* //Force the player to join late
                            p.ForceLateJoin = true;
                            _packetDispatcher.SendToPlayer(p, new CancelLevelStartPacket(), IgnoranceChannelTypes.Reliable);
                            _packetDispatcher.SendToPlayer(p, new SetIsReadyPacket() { IsReady = false }, IgnoranceChannelTypes.Reliable);*/
                            _instance.DisconnectPlayer(p);
                        }
                    }
                }
                if (CountDownState == CountdownState.CountingDown && (AllPlayersReady || (CountdownEndTime - _instance.RunTime) < _configuration.CountdownConfig.BeatMapStartCountdownTime))
                {
                    SetCountdown(CountdownState.StartBeatmapCountdown, _configuration.CountdownConfig.BeatMapStartCountdownTime);
                }
            }
        }

        private (string LevelId, string Characteristic, BeatmapDifficulty Difficulty)? _lastManagerPick;

        private void AnnounceBeatmap(BeatmapIdentifier? beatmap)
        {
            if (beatmap == null)
            {
                SelectedBeatmap = null;
                _lastManagerPick = null;
                _packetDispatcher.SendToNearbyPlayers(new ClearSelectedBeatmap(), IgnoranceChannelTypes.Reliable);
                return;
            }

            bool recheck = false;
            if (_configuration.GameplayServerConfiguration.SongSelectionMode == SongSelectionMode.ManagerPicks)
            {
                var pick = (beatmap.LevelId, beatmap.Characteristic, beatmap.Difficulty);
                // A cancelled countdown clears SelectedBeatmap. Reannounce the same
                // pick in that case without discarding the answer that cancelled it.
                if (_lastManagerPick == pick && SelectedBeatmap != null)
                    return;

                recheck = _lastManagerPick != pick && pick.LevelId.StartsWith("custom_level_", StringComparison.Ordinal);
                _lastManagerPick = pick;
                // MpBeatmapPacket can edit the recommendation in place.
                beatmap = new BeatmapIdentifier
                {
                    LevelId = pick.LevelId,
                    Characteristic = pick.Characteristic,
                    Difficulty = pick.Difficulty
                };
            }

            SelectedBeatmap = beatmap;
            _packetDispatcher.SendToNearbyPlayers(new SetSelectedBeatmap { Beatmap = beatmap }, IgnoranceChannelTypes.Reliable);
            // The request contains only the level ID. Announce the chart first.
            if (recheck)
                RecheckCustomSong(beatmap.LevelId);
        }

        private void RecheckCustomSong(string levelId)
        {
            var players = _playerRegistry.Players;
            foreach (var player in players)
            {
                player.SetEntitlement(levelId, EntitlementStatus.Unknown);
                if (player.BeatmapIdentifier?.LevelId == levelId)
                    player.UpdateEntitlement = true;
            }
            _packetDispatcher.SendToPlayers(players, new GetIsEntitledToLevelPacket
            {
                LevelId = levelId
            }, IgnoranceChannelTypes.Reliable);
        }

        private void UpdateBeatmap(BeatmapIdentifier? beatmap, GameplayModifiers modifiers)
        {
            if (_configuration.GameplayServerConfiguration.SongSelectionMode == SongSelectionMode.Vote
                && SelectedModifiers != modifiers
                && CountDownState is CountdownState.StartBeatmapCountdown or CountdownState.WaitingForEntitlement)
                CancelCountdown();

            if (SelectedBeatmap != beatmap)
                AnnounceBeatmap(beatmap);
            if (SelectedModifiers != modifiers)
            {
                SelectedModifiers = modifiers;
                if (SelectedModifiers != EmptyModifiers)
                    _packetDispatcher.SendToNearbyPlayers(new SetSelectedGameplayModifiers()
                    {
                        Modifiers = SelectedModifiers
                    }, IgnoranceChannelTypes.Reliable);
                else
                    _packetDispatcher.SendToNearbyPlayers(new ClearSelectedGameplayModifiers(), IgnoranceChannelTypes.Reliable);
            }
        }

        private sealed record Chart(string LevelId, string Characteristic, BeatmapDifficulty Difficulty);
        private readonly HashSet<Chart> _chartLeaders = new();

        private BeatmapIdentifier? SelectVotedBeatmap()
        {
            // Each recommendation arrives as a separate, mutable packet.
            var votes = _playerRegistry.Players.Where(PlayerMapCheck)
                .Select(p => p.BeatmapIdentifier).OfType<BeatmapIdentifier>()
                .GroupBy(m => new Chart(m.LevelId, m.Characteristic, m.Difficulty)).ToArray();
            if (votes.Length == 0)
            {
                _chartLeaders.Clear();
                return null;
            }

            var highest = votes.Max(group => group.Count());
            var leaders = votes.Where(group => group.Count() == highest).Select(group => group.Key).ToArray();
            // Keep the draw stable across lobby ticks and repeated packets.
            if (SelectedBeatmap != null && _chartLeaders.SetEquals(leaders))
                return SelectedBeatmap;

            _chartLeaders.Clear();
            _chartLeaders.UnionWith(leaders);
            var winner = leaders[Random.Shared.Next(leaders.Length)];
            if (SelectedBeatmap != null && winner.LevelId == SelectedBeatmap.LevelId
                && winner.Characteristic == SelectedBeatmap.Characteristic && winner.Difficulty == SelectedBeatmap.Difficulty)
                return SelectedBeatmap;

            return new BeatmapIdentifier
            {
                LevelId = winner.LevelId,
                Characteristic = winner.Characteristic,
                Difficulty = winner.Difficulty
            };
        }

        private void UpdatePlayersMissingEntitlementsMessages()
        {
            foreach (IPlayer player in _playerRegistry.Players)
            {
                if (player.UpdateEntitlement || UpdateSpectatingPlayers)
                {
                    player.UpdateEntitlement = false;
                    if (player.BeatmapIdentifier != null)
                    {
                        _packetDispatcher.SendToPlayer(player, new SetPlayersMissingEntitlementsToLevelPacket
                        {
                            PlayersWithoutEntitlements = _playerRegistry.Players
                                .Where(p => (p.GetEntitlement(player.BeatmapIdentifier.LevelId) is EntitlementStatus.NotOwned) && !p.IsSpectating && p.WantsToPlayNextLevel && !p.IsBackgrounded)
                                .Select(p => p.HashedUserId).ToArray()
                        }, IgnoranceChannelTypes.Reliable);
                        //_logger.Debug("Sent missing entitlement packet");
                    }
                    else
                    {   //Send empty if no map is selected
                        _packetDispatcher.SendToPlayer(player, new SetPlayersMissingEntitlementsToLevelPacket
                        {
                            PlayersWithoutEntitlements = { }
                        }, IgnoranceChannelTypes.Reliable);
                    }
                }
            }
            UpdateSpectatingPlayers = false;
        }

        //TODO do something better than iterating, probs gonna be storing this server side anyway at some point soon
        public Dictionary<uint, string[]>? GetSelectedBeatmapDifficultiesRequirements()
        {
            var selected = SelectedBeatmap;
            if (selected == null || !selected.LevelId.StartsWith("custom_level_"))
                return null;

            var selectedLevelHash = selected.LevelId.Substring(13);
            // An MpBeatmapPacket describes one characteristic, not every chart on the song.
            foreach (var player in _playerRegistry.Players)
            {
                var map = player.BeatmapIdentifier;
                if (player.MapHash == selectedLevelHash && map?.LevelId == selected.LevelId
                    && map.Characteristic == selected.Characteristic
                    && player.BeatmapDifficultiesRequirements.ContainsKey((uint)selected.Difficulty))
                    return player.BeatmapDifficultiesRequirements;
            }
            return null;
        }


        // Sets countdown and beatmap how the client would expect it to
        // If you want to cancel the countdown use CancelCountdown(), Not SetCountdown as CancelCountdown() ALSO informs the clients it has been canceled, whereas SetCountdown will not
        private void SetCountdown(CountdownState countdownState, long countdown = 0)
        {
            CountDownState = countdownState;
            switch (CountDownState)
            {
                case CountdownState.NotCountingDown:
                    CountdownEndTime = 0;
                    _randomCandidates.Clear();
                    SelectedBeatmap = null;
                    SelectedModifiers = new();
                    break;
                case CountdownState.CountingDown:
                    if (countdown == 0)
                        countdown = 30000L;
                    CountdownEndTime = _instance.RunTime + countdown;
                    _packetDispatcher.SendToNearbyPlayers(new SetCountdownEndTimePacket
                    {
                        CountdownTime = CountdownEndTime
                    }, IgnoranceChannelTypes.Reliable);
                    break;
                case CountdownState.StartBeatmapCountdown:
                    if (countdown == 0)
                        countdown = 5000L;
                    CountdownEndTime = _instance.RunTime + countdown;
                    StartBeatmapPacket();
                    break;
                case CountdownState.WaitingForEntitlement:
                    StartBeatmapPacket();
                    break;
            }
            _logger.Debug($"CountdownEndTime final set to '{CountdownEndTime}' CountdownState '{CountDownState}' countdown is '{countdown}' RunTime is '{_instance.RunTime}'");
        }

        internal static BeatmapDifficulty ResolveDifficulty(BeatmapIdentifier selected,
            BeatmapIdentifier? choice, Dictionary<uint, string[]>? requirements)
        {
            // Base game and older clients can choose the same characteristic without metadata.
            // Carry a preference across songs or characteristics only if that difficulty exists.
            if (choice != null && ((choice.LevelId == selected.LevelId && choice.Characteristic == selected.Characteristic)
                || requirements?.ContainsKey((uint)choice.Difficulty) == true))
                return choice.Difficulty;
            return selected.Difficulty;
        }

        //Checks the lobby settings and sends the player the correct beatmap
        private void StartBeatmapPacket()
        {
            _logger.Debug("Sending start level packet");
            if (!_configuration.AllowPerPlayerModifiers && !_configuration.AllowPerPlayerDifficulties)
            {
                _packetDispatcher.SendToNearbyPlayers(new StartLevelPacket
                {
                    Beatmap = SelectedBeatmap!,
                    Modifiers = SelectedModifiers,
                    StartTime = CountdownEndTime
                }, IgnoranceChannelTypes.Reliable);
                return;
            }
            var diff = GetSelectedBeatmapDifficultiesRequirements();
            var selected = SelectedBeatmap!;
            foreach (var player in _playerRegistry.Players)
            {
                // The lobby selection can also be the owner's recommendation.
                // Apply each override to the outgoing packet only.
                var bm = new BeatmapIdentifier
                {
                    LevelId = selected.LevelId,
                    Characteristic = selected.Characteristic,
                    Difficulty = selected.Difficulty
                };
                var choice = player.BeatmapIdentifier;
                if (_configuration.AllowPerPlayerDifficulties)
                    bm.Difficulty = ResolveDifficulty(selected, choice, diff);
                _logger.Debug($"Start level settings for player '{player.UserName}|{player.HashedUserId}'" +
                              $"(LevelId={bm.LevelId}, Difficulty={bm.Difficulty} Modifiers={(_configuration.AllowPerPlayerModifiers ? player.Modifiers : SelectedModifiers)}) " +
                              $"Checks: (AllowPerPlayerDifficulties={_configuration.AllowPerPlayerDifficulties}, " +
                              $"diff == null? {diff == null}, " +
                              $"diff.ContainsKey={(choice != null && diff != null ? diff.ContainsKey((uint)choice.Difficulty) : "Player beatmap null or diff null")})");
                _packetDispatcher.SendToPlayer(player, new StartLevelPacket
                {
                    Beatmap = bm,
                    Modifiers = _configuration.AllowPerPlayerModifiers ?  player.Modifiers : SelectedModifiers,
                    StartTime = CountdownEndTime
                }, IgnoranceChannelTypes.Reliable);
            }
        }

        // Recommendations can be edited in place after StartLevel was sent.
        private BeatmapIdentifier SnapshotSelection(BeatmapIdentifier map)
        {
            if (SelectedBeatmap != null && SelectedBeatmap.LevelId == map.LevelId
                && SelectedBeatmap.Characteristic == map.Characteristic && SelectedBeatmap.Difficulty == map.Difficulty)
                return SelectedBeatmap;

            return new BeatmapIdentifier
            {
                LevelId = map.LevelId,
                Characteristic = map.Characteristic,
                Difficulty = map.Difficulty
            };
        }

        private void CancelCountdown()
        {
            switch (CountDownState)
            {
                case CountdownState.CountingDown or CountdownState.NotCountingDown:
                    _packetDispatcher.SendToNearbyPlayers(new CancelCountdownPacket(), IgnoranceChannelTypes.Reliable);
                    break;
                case CountdownState.StartBeatmapCountdown or CountdownState.WaitingForEntitlement:
                    foreach (IPlayer player in _playerRegistry.Players) //This stays because players dont send they are un-ready after the level is canceled causing bad client behaviour
                    {
                        player.IsReady = false;
                    }
                    _packetDispatcher.SendToNearbyPlayers(new CancelLevelStartPacket(), IgnoranceChannelTypes.Reliable);
                    _packetDispatcher.SendToNearbyPlayers(new SetIsReadyPacket() { IsReady = false }, IgnoranceChannelTypes.Reliable);
                    break;
                default:
                    _logger.Warning("Canceling countdown when there is no countdown to cancel");
                    break;
            }
            SetCountdown(CountdownState.NotCountingDown);
        }

        private static bool MissingEntitlement(IPlayer player, string levelId) =>
            player.WantsToPlayNextLevel && !player.IsSpectating && !player.IsBackgrounded
            && player.GetEntitlement(levelId) == EntitlementStatus.NotOwned;

        private bool HasBlockedRequirement(IPlayer player, BeatmapDifficulty difficulty)
        {
            if (string.IsNullOrEmpty(player.MapHash)
                || !player.BeatmapDifficultiesRequirements.TryGetValue((uint)difficulty, out var requirements))
                return false;

            return (!_configuration.AllowChroma && requirements.Contains("Chroma"))
                || (!_configuration.AllowMappingExtensions && requirements.Contains("Mapping Extensions"))
                || (!_configuration.AllowNoodleExtensions && requirements.Contains("Noodle Extensions"));
        }

        private bool PlayerMapCheck(IPlayer player)
        {
            var map = player.BeatmapIdentifier;
            if (map == null || string.IsNullOrEmpty(map.LevelId)) return false;
            // Incomplete metadata only invalidates this recommendation.
            if (!string.IsNullOrEmpty(player.MapHash)
                && !player.BeatmapDifficultiesRequirements.ContainsKey((uint)map.Difficulty))
                return false;

            if (_configuration.GameplayServerConfiguration.SongSelectionMode != SongSelectionMode.Vote)
                return !HasBlockedRequirement(player, map.Difficulty);

            // A second vote without metadata cannot override a known restriction.
            return !_playerRegistry.Players.Any(p => MissingEntitlement(p, map.LevelId)
                || (p.BeatmapIdentifier is { } other && other.LevelId == map.LevelId
                    && other.Characteristic == map.Characteristic && other.Difficulty == map.Difficulty
                    && HasBlockedRequirement(p, map.Difficulty)));
        }

        private BeatmapIdentifier? GetSelectedBeatmap()
        {
            switch(_configuration.GameplayServerConfiguration.SongSelectionMode)
            {
                case SongSelectionMode.ManagerPicks:
                    {
                        if (_playerRegistry.TryGetPlayer(_configuration.ServerOwnerId, out var p) && p.BeatmapIdentifier != null)
                        {
                            if (PlayerMapCheck(p))
                            {
                                var map = SnapshotSelection(p.BeatmapIdentifier);
                                if ((CountDownState is CountdownState.StartBeatmapCountdown or CountdownState.WaitingForEntitlement)
                                    && (map != SelectedBeatmap || p.Modifiers.ToFlags() != SelectedModifiers.ToFlags()))
                                    CancelCountdown();
                                return map;
                            }
                        }
                        return null;
                    }
                case SongSelectionMode.Vote:
                    return SelectVotedBeatmap();
                case SongSelectionMode.RandomPlayerPicks:
                    if (CountDownState is CountdownState.StartBeatmapCountdown or CountdownState.WaitingForEntitlement)
                        return SelectedBeatmap;

                    var players = _playerRegistry.Players;
                    var candidates = players.Where(PlayerMapCheck).Select(p => (p.HashedUserId, Map: p.BeatmapIdentifier))
                        .Where(c => !string.IsNullOrEmpty(c.Map?.LevelId)).ToArray();
                    // Keep the missing-song prompt if nobody has a playable alternative.
                    var playable = candidates.Where(c => !players.Any(p => p.WantsToPlayNextLevel
                        && !p.IsSpectating && !p.IsBackgrounded
                        && p.GetEntitlement(c.Map!.LevelId) == EntitlementStatus.NotOwned)).ToArray();
                    if (playable.Length > 0) candidates = playable;
                    if (candidates.Length == 0)
                    {
                        _randomCandidates.Clear();
                        RandomlyPickedPlayer = string.Empty;
                        return null;
                    }

                    var ids = candidates.Select(p => p.HashedUserId).ToArray();
                    if (!_randomCandidates.SetEquals(ids))
                    {
                        _randomCandidates.Clear();
                        _randomCandidates.UnionWith(ids);
                        RandomlyPickedPlayer = ids[Random.Shared.Next(ids.Length)];
                    }
                    var selected = candidates.First(p => p.HashedUserId == RandomlyPickedPlayer);
                    return SnapshotSelection(selected.Map!);

                case SongSelectionMode.ServerPicks:
                    return SelectedBeatmap!;
            };
            return null;
        }

        private readonly HashSet<string> _randomCandidates = new();
        private string RandomlyPickedPlayer = string.Empty;

        private readonly HashSet<int> _modifierLeaders = new();
        private int _winningModifiers;

        private GameplayModifiers SelectVotedModifiers()
        {
            var votes = _playerRegistry.Players.Select(p => p.Modifiers)
                .Where(m => m != null).GroupBy(m => m.ToFlags()).ToArray();
            var winner = new GameplayModifiers();
            if (votes.Length == 0)
                _modifierLeaders.Clear();
            else
            {
                var highest = votes.Max(group => group.Count());
                var leaders = votes.Where(group => group.Count() == highest).Select(group => group.Key).ToArray();
                if (!_modifierLeaders.SetEquals(leaders))
                {
                    _modifierLeaders.Clear();
                    _modifierLeaders.UnionWith(leaders);
                    _winningModifiers = leaders[Random.Shared.Next(leaders.Length)];
                }
                winner = votes.First(group => group.Key == _winningModifiers).First().Copy();
            }

            // Apply room policy without changing a player's vote.
            winner.NoFailOn0Energy |= _configuration.ApplyNoFailModifier;
            return winner.ToFlags() == SelectedModifiers.ToFlags() ? SelectedModifiers : winner;
        }

        private GameplayModifiers GetSelectedModifiers()
		{
            switch(_configuration.GameplayServerConfiguration.SongSelectionMode)
			{
                case SongSelectionMode.ManagerPicks:
                    if(_playerRegistry.TryGetPlayer(_configuration.ServerOwnerId, out var ServerOwner))
                        return ServerOwner.Modifiers.ToFlags() == SelectedModifiers.ToFlags()
                            ? SelectedModifiers : ServerOwner.Modifiers.Copy();
                    return EmptyModifiers;
                case SongSelectionMode.Vote:
                    return SelectVotedModifiers();
                case SongSelectionMode.RandomPlayerPicks:
                    if (CountDownState is CountdownState.StartBeatmapCountdown or CountdownState.WaitingForEntitlement)
                        return SelectedModifiers;
                    if (RandomlyPickedPlayer == string.Empty)
                    {
                        GameplayModifiers Modifiers = new()
                        {
                            NoFailOn0Energy = _configuration.ApplyNoFailModifier
                        };
                        return Modifiers;
                    }
                    GameplayModifiers gameplayModifiers = new();
                    if (_playerRegistry.TryGetPlayer(RandomlyPickedPlayer, out var Randomplayer))
                        gameplayModifiers = Randomplayer.Modifiers.Copy();
                    if (_configuration.ApplyNoFailModifier)
                        gameplayModifiers.NoFailOn0Energy = true;
                    return gameplayModifiers.ToFlags() == SelectedModifiers.ToFlags() ? SelectedModifiers : gameplayModifiers;
                case SongSelectionMode.ServerPicks:
                    return SelectedModifiers;
            };
            return new GameplayModifiers();
		}

        public CannotStartGameReason GetCannotStartGameReason(IPlayer player, bool DoesEveryoneOwnBeatmap)
        {
            if (player.IsServerOwner && player.BeatmapIdentifier == null)
                return CannotStartGameReason.NoSongSelected;
            if (!AllPlayersAreInLobby)
                return CannotStartGameReason.AllPlayersNotInLobby;
            if (AllPlayersNotWantToPlayNextLevel)
                return CannotStartGameReason.AllPlayersSpectating;
            if (SelectedBeatmap != null && ((_configuration.ForceStartMode && player.GetEntitlement(SelectedBeatmap.LevelId) == EntitlementStatus.NotOwned) || (!_configuration.ForceStartMode && !DoesEveryoneOwnBeatmap)))
                return CannotStartGameReason.DoNotOwnSong;
            return CannotStartGameReason.None;
        }
    }
}
