using BeatTogether.DedicatedServer.Kernel.Abstractions;
using BeatTogether.DedicatedServer.Instancing.Abstractions;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using BeatTogether.Core.Enums;
using BeatTogether.Core.Models;

namespace BeatTogether.DedicatedServer.Instancing
{
    public sealed class InstanceRegistry : IInstanceRegistry
    {
        private readonly ConcurrentDictionary<string, IDedicatedInstance> _instances = new();
        private readonly ConcurrentDictionary<string, IDedicatedInstance> _instancesByCode = new();

        public bool AddInstance(IDedicatedInstance instance){
            if (_instances.TryAdd(instance._configuration.Secret, instance)) {
                if(_instancesByCode.TryAdd(instance._configuration.Code, instance))
                    return true;
                _instances.TryRemove(instance._configuration.Secret, out _);
            }
            return false;
        }

        public bool RemoveInstance(IDedicatedInstance instance) => _instances.TryRemove(instance._configuration.Secret, out _) && _instancesByCode.TryRemove(instance._configuration.Code, out _);

        public bool TryGetAvailablePublicServer(InvitePolicy invitePolicy, GameplayServerMode serverMode, SongSelectionMode songMode, GameplayServerControlSettings serverControlSettings, BeatmapDifficultyMask difficultyMask, GameplayModifiersMask modifiersMask, string songPackMasks, VersionRange versionRange, [MaybeNullWhen(false)] out IDedicatedInstance instance)
        {
            instance = null;
            int bestCount = -1;
            foreach (var candidate in _instances.Values)
            {
                var config = candidate._configuration;
                var game = config.GameplayServerConfiguration;
                var range = config.SupportedVersionRange;
                if (game.DiscoveryPolicy != DiscoveryPolicy.Public ||
                    game.InvitePolicy != invitePolicy ||
                    game.GameplayServerMode != serverMode ||
                    game.SongSelectionMode != songMode ||
                    game.GameplayServerControlSettings != serverControlSettings ||
                    config.BeatmapDifficultyMask != difficultyMask ||
                    config.GameplayModifiersMask != modifiersMask ||
                    config.SongPacksMask != songPackMasks ||
                    range == null || versionRange == null ||
                    range.MinVersion != versionRange.MinVersion || range.MaxVersion != versionRange.MaxVersion)
                    continue;

                // A full room cannot become the baseline for ranking available rooms.
                var count = candidate.GetPlayerRegistry().GetPlayerCount();
                if (count >= game.MaxPlayerCount || count <= bestCount)
                    continue;

                instance = candidate;
                bestCount = count;
            }
            return instance != null;
        }

        public bool TryGetInstance(string secret, [MaybeNullWhen(false)] out IDedicatedInstance instance) =>
            _instances.TryGetValue(secret, out instance);

        public bool TryGetInstanceByCode(string code, [MaybeNullWhen(false)] out IDedicatedInstance instance) =>
            _instancesByCode.TryGetValue(code, out instance);
    }
}
