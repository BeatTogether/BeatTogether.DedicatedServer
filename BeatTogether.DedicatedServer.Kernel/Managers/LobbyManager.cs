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
        public bool CanEveryonePlayBeatmap => SelectedBeatmap != null
            && !_playerRegistry.Players.Any(p => MissingEntitlement(p, SelectedBeatmap));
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

        private readonly Random _random;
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
            ) : this(configuration, instance, playerRegistry, packetDispatcher, gameplayManager, Random.Shared)
        {
            _instance.StopEvent += Stop;
            Task.Run(() => UpdateLoop(_stopCts.Token));
        }

        // Tests advance the same lobby one tick at a time with a deterministic draw.
        internal LobbyManager(InstanceConfiguration configuration, IDedicatedInstance instance,
            IPlayerRegistry playerRegistry, IPacketDispatcher packetDispatcher,
            IGameplayManager gameplayManager, Random random)
        {
            _random = random;
            _configuration = configuration;
            _instance = instance;
            _playerRegistry = playerRegistry;
            _packetDispatcher = packetDispatcher;
            _gameplayManager = gameplayManager;
            _instance.PlayerDisconnectedEvent += HandlePlayerDisconnected;
        }

        public void Dispose()
        {
            _instance.PlayerDisconnectedEvent -= HandlePlayerDisconnected;
            _instance.StopEvent -= Stop;
        }

        private void HandlePlayerDisconnected(IPlayer departed)
        {
            // The registry has already removed this player. Refresh affected
            // recommendations once on the next lobby tick, using the new roster.
            foreach (var player in _playerRegistry.Players)
                if (player.BeatmapIdentifier is { } map && MissingEntitlement(departed, map))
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

            var mode = _configuration.GameplayServerConfiguration.SongSelectionMode;
            if (!_playerRegistry.TryGetPlayer(_configuration.ServerOwnerId, out var serverOwner) && mode == SongSelectionMode.ManagerPicks)
                return;
            
            var (beatmap, modifiers) = mode == SongSelectionMode.RandomPlayerPicks
                ? SelectRandomPlayer()
                : (GetSelectedBeatmap(), GetSelectedModifiers());
            // Both phases have already sent StartLevel. A changed vote or manager
            // pick needs fresh readiness. A cleared manager pick is cancelled by
            // CountingDown after UpdateBeatmap broadcasts ClearSelectedBeatmap.
            if ((mode == SongSelectionMode.Vote || (mode == SongSelectionMode.ManagerPicks && beatmap != null))
                && (CountDownState is CountdownState.StartBeatmapCountdown or CountdownState.WaitingForEntitlement)
                && (beatmap == null || SelectedBeatmap == null || new Chart(beatmap) != new Chart(SelectedBeatmap)
                    || modifiers.ToFlags() != SelectedModifiers.ToFlags()))
                CancelCountdown(keepNewVote: mode == SongSelectionMode.Vote);
            UpdateBeatmap(beatmap, modifiers);

            UpdatePlayersMissingEntitlementsMessages();

            if (mode == SongSelectionMode.ManagerPicks)
            {
                if (_lastBeatmap != SelectedBeatmap || _LastCanEveryonePlayBeatmap != CanEveryonePlayBeatmap || _lastSpectatorState != AllPlayersNotWantToPlayNextLevel)
                {
                    _packetDispatcher.SendToPlayer(serverOwner!, new SetIsStartButtonEnabledPacket
                    {
                        Reason = GetCannotStartGameReason(serverOwner!, CanEveryonePlayBeatmap)
                    }, IgnoranceChannelTypes.Reliable);
                }
            }

            switch (mode) //server modes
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

        private void UpdateBeatmap(BeatmapIdentifier? beatmap, GameplayModifiers modifiers)
        {
            if (SelectedBeatmap != beatmap)
            {
                SelectedBeatmap = beatmap;
                if (SelectedBeatmap != null)
                {
                    var players = _playerRegistry.Players;
                    var check = players.Where(p => p.SelectEntitlementChart(SelectedBeatmap)).ToArray();
                    _packetDispatcher.SendToNearbyPlayers(new SetSelectedBeatmap()
                    {
                        Beatmap = SelectedBeatmap
                    }, IgnoranceChannelTypes.Reliable);
                    // The level-only RPC needs the authoritative chart first.
                    if (check.Length > 0)
                    {
                        foreach (var player in players)
                            if (player.BeatmapIdentifier?.LevelId == SelectedBeatmap.LevelId)
                                player.UpdateEntitlement = true;
                        _packetDispatcher.SendToPlayers(check, new GetIsEntitledToLevelPacket
                        {
                            LevelId = SelectedBeatmap.LevelId
                        }, IgnoranceChannelTypes.Reliable);
                    }
                }
                else
                    _packetDispatcher.SendToNearbyPlayers(new ClearSelectedBeatmap(), IgnoranceChannelTypes.Reliable);
            }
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
                                .Where(p => MissingEntitlement(p, player.BeatmapIdentifier))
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
        private void SetCountdown(CountdownState countdownState, long countdown = 0, bool keepNewVote = false)
        {
            CountDownState = countdownState;
            switch (CountDownState)
            {
                case CountdownState.NotCountingDown:
                    CountdownEndTime = 0;
                    _playerDraw.Reset();
                    // A changed ballot has already drawn the replacement before
                    // cancelling its stale StartLevel. Do not reroll it next tick.
                    if (!keepNewVote) _modifierDraw.Reset();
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

        private void CancelCountdown(bool keepNewVote = false)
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
            SetCountdown(CountdownState.NotCountingDown, keepNewVote: keepNewVote);
        }

        private bool PlayerMapCheck(IPlayer player)
        {
            var map = player.BeatmapIdentifier;
            if (map == null) return false;
            // Base game maps and older clients may not provide custom metadata.
            if (string.IsNullOrEmpty(player.MapHash)) return true;
            if (!player.BeatmapDifficultiesRequirements.TryGetValue((uint)map.Difficulty, out var requirements))
                return false;
            return (_configuration.AllowChroma || !requirements.Contains("Chroma"))
                && (_configuration.AllowMappingExtensions || !requirements.Contains("Mapping Extensions"))
                && (_configuration.AllowNoodleExtensions || !requirements.Contains("Noodle Extensions"));
        }

        private static bool MissingEntitlement(IPlayer player, BeatmapIdentifier chart) =>
            player.WantsToPlayNextLevel && !player.IsSpectating && !player.IsBackgrounded
            && (chart.LevelId.StartsWith("custom_level_", StringComparison.Ordinal)
                ? player.GetEntitlement(chart) : player.GetEntitlement(chart.LevelId)) == EntitlementStatus.NotOwned;

        // Each player's recommendation is a separate, mutable network object.
        // Snapshot the three protocol fields so equal charts share a vote count.
        private sealed record Chart(string LevelId, string Characteristic, BeatmapDifficulty Difficulty)
        {
            public Chart(BeatmapIdentifier map) : this(map.LevelId, map.Characteristic, map.Difficulty) { }
        }

        private readonly HashSet<Chart> _leaders = new();

        private BeatmapIdentifier? SelectVotedBeatmap()
        {
            var players = _playerRegistry.Players;
            // Check eligibility for the whole chart. A second recommendation
            // without metadata must not override a known restriction.
            var votes = players.Select(p => (Player: p, Map: p.BeatmapIdentifier))
                .Where(v => !string.IsNullOrEmpty(v.Map?.LevelId))
                // An incomplete difficulty list invalidates this ballot only.
                // An explicit restriction below still disqualifies the chart.
                .Where(v => string.IsNullOrEmpty(v.Player.MapHash)
                    || v.Player.BeatmapDifficultiesRequirements.ContainsKey((uint)v.Map!.Difficulty))
                .GroupBy(v => new Chart(v.Map!))
                .Where(group => group.All(v => PlayerMapCheck(v.Player))
                    && !players.Any(p => MissingEntitlement(p, group.First().Map!)))
                .ToDictionary(group => group.Key, group => group.Count());
            if (votes.Count == 0)
            {
                _leaders.Clear();
                return null;
            }

            var highest = votes.Values.Max();
            var leaders = votes.Where(pair => pair.Value == highest).Select(pair => pair.Key).ToArray();
            // The lobby updates every 100 ms. Re-drawing an unchanged tie each tick
            // would keep switching the selection during countdown and downloads.
            if (SelectedBeatmap != null && _leaders.SetEquals(leaders) && _leaders.Contains(new Chart(SelectedBeatmap)))
                return SelectedBeatmap;

            _leaders.Clear();
            _leaders.UnionWith(leaders);
            var winner = leaders.Length == 1 ? leaders[0] : leaders[_random.Next(leaders.Length)];
            return new BeatmapIdentifier
            {
                LevelId = winner.LevelId, Characteristic = winner.Characteristic, Difficulty = winner.Difficulty
            };
        }

        private BeatmapIdentifier? GetSelectedBeatmap()
        {
            switch(_configuration.GameplayServerConfiguration.SongSelectionMode)
            {
                case SongSelectionMode.ManagerPicks:
                    {
                        if (!_playerRegistry.TryGetPlayer(_configuration.ServerOwnerId, out var p)
                            || p.BeatmapIdentifier is not { } map || !PlayerMapCheck(p))
                            return null;
                        // MpBeatmapPacket edits the owner's recommendation in place.
                        // Keep the chart already announced to the lobby independent.
                        return SnapshotSelection(map);
                    }
                case SongSelectionMode.Vote:
                    return SelectVotedBeatmap();
                case SongSelectionMode.ServerPicks:
                    return SelectedBeatmap!;
            };
            return null;
        }

        private BeatmapIdentifier SnapshotSelection(BeatmapIdentifier map)
        {
            var chart = new Chart(map);
            return SelectedBeatmap != null && new Chart(SelectedBeatmap) == chart
                ? SelectedBeatmap
                : new BeatmapIdentifier { LevelId = chart.LevelId, Characteristic = chart.Characteristic, Difficulty = chart.Difficulty };
        }

        // Keep the draw independent of registry order and packet identity.
        // Only keys survive a tick, never the mutable player or ballot objects.
        private sealed class StableDraw<TKey> where TKey : notnull
        {
            private readonly HashSet<TKey> _keys = new();
            private TKey _winner = default!;

            public void Reset() => _keys.Clear();

            public TKey Pick(TKey[] keys, Random random)
            {
                if (!_keys.SetEquals(keys))
                {
                    _keys.Clear();
                    _keys.UnionWith(keys);
                    _winner = keys.Length == 1 ? keys[0] : keys[random.Next(keys.Length)];
                }
                return _winner;
            }
        }

        private readonly StableDraw<string> _playerDraw = new();

        private (BeatmapIdentifier?, GameplayModifiers) SelectRandomPlayer()
        {
            // Once StartLevel has gone out, both values belong to that start.
            if (CountDownState is CountdownState.StartBeatmapCountdown or CountdownState.WaitingForEntitlement)
                return (SelectedBeatmap, SelectedModifiers);

            var players = _playerRegistry.Players;
            var candidates = players.Select(p => (Id: p.HashedUserId, Player: p, Map: p.BeatmapIdentifier))
                .Where(v => v.Map != null && PlayerMapCheck(v.Player)).ToArray();
            // A stable draw must not pin an unstartable choice while another
            // can play. If all are missing, retain the normal entitlement UI.
            var playable = candidates.Where(v => !players.Any(p => MissingEntitlement(p, v.Map!))).ToArray();
            if (playable.Length > 0) candidates = playable;

            BeatmapIdentifier? map = null;
            var modifiers = new GameplayModifiers();
            if (candidates.Length == 0)
                _playerDraw.Reset();
            else
            {
                var id = _playerDraw.Pick(candidates.Select(v => v.Id).ToArray(), _random);
                var chosen = candidates.First(v => v.Id == id);
                map = SnapshotSelection(chosen.Map!);
                modifiers = chosen.Player.Modifiers.Copy();
            }
            modifiers.NoFailOn0Energy |= _configuration.ApplyNoFailModifier;
            return (map, SelectedModifiers.ToFlags() == modifiers.ToFlags() ? SelectedModifiers : modifiers);
        }

        private readonly StableDraw<int> _modifierDraw = new();

        private GameplayModifiers SelectVotedModifiers()
        {
            // Draw among tied leaders using the original vote flags. No Fail
            // is applied afterwards and never changes the cached ballot key.
            var votes = _playerRegistry.Players.Select(p => p.Modifiers)
                .Where(m => m != null).GroupBy(m => m.ToFlags()).ToArray();
            var winner = new GameplayModifiers();
            if (votes.Length == 0)
                _modifierDraw.Reset();
            else
            {
                var highest = votes.Max(group => group.Count());
                var leaders = votes.Where(group => group.Count() == highest).Select(group => group.Key).ToArray();
                var flags = _modifierDraw.Pick(leaders, _random);
                winner = votes.First(group => group.Key == flags).First().Copy();
            }
            winner.NoFailOn0Energy |= _configuration.ApplyNoFailModifier;
            return SelectedModifiers.ToFlags() == winner.ToFlags() ? SelectedModifiers : winner;
        }

        private GameplayModifiers GetSelectedModifiers()
		{
            switch(_configuration.GameplayServerConfiguration.SongSelectionMode)
			{
                case SongSelectionMode.ManagerPicks:
                    if(_playerRegistry.TryGetPlayer(_configuration.ServerOwnerId, out var ServerOwner))
                        return ServerOwner.Modifiers;
                    return EmptyModifiers;
                case SongSelectionMode.Vote:
                    return SelectVotedModifiers();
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
