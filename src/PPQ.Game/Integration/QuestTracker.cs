using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using POIProtectionQuest.Core;
using POIProtectionQuest.Configuration;

namespace POIProtectionQuest.Integration
{
    /// <summary>Scans server-side player quest journals and renews POI leases for active quest POIs.</summary>
    internal sealed class QuestTracker
    {
        private readonly PoiLeaseManager _leases;
        private readonly PpqConfiguration _configuration;
        private readonly HashSet<string> _loggedUnresolved = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<int, string> _sourceByQuestInstance = new Dictionary<int, string>();
        private readonly Dictionary<string, QuestPoiSource> _vanillaQuestSources = new Dictionary<string, QuestPoiSource>(StringComparer.Ordinal);
        private DateTime _nextDiagnosticsUtc = DateTime.MinValue;

        public QuestTracker(PoiLeaseManager leases, PpqConfiguration configuration)
        {
            _leases = leases;
            _configuration = configuration;
        }

        public void Scan(object world, DateTime nowUtc)
        {
            HashSet<string> activeSources = new HashSet<string>(StringComparer.Ordinal);

            // Direct API: World.Players
            var playersDict = (world as World)?.Players?.dict;
            var onlinePlayerList = playersDict?.Values.OfType<EntityPlayer>().ToList()
                                   ?? new List<EntityPlayer>();

            var onlineEntityIds = new HashSet<int>(onlinePlayerList.Select(p => p.entityId));

            foreach (var source in _vanillaQuestSources.Values.ToArray())
            {
                if (!onlineEntityIds.Contains(source.OwnerEntityId))
                {
                    ReleaseDisconnectedPlayer(source.OwnerEntityId);
                    continue;
                }

                activeSources.Add(source.SourceId);
                if (!_leases.RefreshQuestSource(source.SourceId, source.PoiKey, source.PoiName,
                    source.OwnerId, source.OwnerEntityId, source.Bounds, nowUtc,
                    TimeSpan.FromSeconds(_configuration.DurationSeconds)))
                {
                    LogWarning("Vanilla quest lock source " + source.SourceId + " could not renew POI " + source.PoiName + ".");
                }
            }

            int journalsFound = 0;
            int questEntries = 0;
            int activeQuestSources = 0;
            int resolvedPoiTargets = 0;

            foreach (var player in onlinePlayerList)
            {
                int ownerEntityId = player.entityId;

                // Direct API
                var journal = player.QuestJournal;
                if (journal == null) continue;
                journalsFound++;

                var quests = journal.quests ?? new List<Quest>();
                if (journal.ActiveQuest != null && !quests.Contains(journal.ActiveQuest))
                    quests = quests.Concat(new[] { journal.ActiveQuest }).ToList();

                questEntries += quests.Count;
                foreach (var quest in quests)
                {
                    if (!IsLeaseActiveQuest(quest)) continue;

                    string questId = quest.ID ?? "unknown";
                    string ownerId = ownerEntityId.ToString();
                    int questInstanceId = RuntimeHelpers.GetHashCode(quest);
                    string sourceId = ownerId + ":" + questId + ":" + questInstanceId;
                    activeQuestSources++;

                    if (!PoiResolver.TryResolveQuestPoiTarget(quest, world, player,
                        out string poiKey, out string poiName, out var bounds, out var prefab)
                        || bounds == null)
                    {
                        if (_vanillaQuestSources.Values.Any(s => s.OwnerEntityId == ownerEntityId))
                            continue;

                        activeSources.Add(sourceId);
                        _sourceByQuestInstance[questInstanceId] = sourceId;
                        _leases.KeepAliveExistingSource(sourceId, nowUtc,
                            TimeSpan.FromSeconds(_configuration.DurationSeconds));
                        LogUnresolved(sourceId, quest);
                        continue;
                    }

                    string vanillaSourceId = BuildVanillaSourceId(ownerEntityId, poiKey);
                    if (_vanillaQuestSources.ContainsKey(vanillaSourceId))
                    {
                        _sourceByQuestInstance.Remove(questInstanceId);
                        continue;
                    }

                    activeSources.Add(sourceId);
                    _sourceByQuestInstance[questInstanceId] = sourceId;
                    resolvedPoiTargets++;
                    if (!_leases.RefreshQuestSource(sourceId, poiKey, poiName, ownerId, ownerEntityId,
                        bounds, nowUtc, TimeSpan.FromSeconds(_configuration.DurationSeconds)))
                    {
                        LogWarning("Quest source " + sourceId + " could not reserve POI " + poiName);
                    }
                    else if (_configuration.LogUnresolvedQuestPois && _loggedUnresolved.Remove(sourceId))
                    {
                        Log.Out($"[PPQ] Quest POI resolved: owner={ownerEntityId}, quest={questId}, poi={poiName}");
                    }
                }
            }

            _leases.ReconcileSources(activeSources, nowUtc,
                TimeSpan.FromSeconds(_configuration.CompletionGraceSeconds));

            foreach (var key in _sourceByQuestInstance.Where(e => !activeSources.Contains(e.Value)).Select(e => e.Key).ToArray())
                _sourceByQuestInstance.Remove(key);

            if (nowUtc >= _nextDiagnosticsUtc)
            {
                _nextDiagnosticsUtc = nowUtc.AddSeconds(30);
                Log.Out($"[PPQ] Quest scan: players={onlinePlayerList.Count}, journals={journalsFound}, quests={questEntries}, active={activeQuestSources}, resolved={resolvedPoiTargets}, pois={_leases.GetSnapshots(nowUtc).Count}");
            }
        }

        public bool StartVanillaQuestPoi(int ownerEntityId, object? prefabPosition, object world, DateTime nowUtc)
        {
            if (ownerEntityId <= 0 || !PoiResolver.TryDescribePoiAtWorldPosition(world, prefabPosition,
                out string poiKey, out string poiName, out var bounds, out var prefabInstance) || bounds == null)
            {
                LogWarning($"QuestEventManager.QuestLockPOI could not resolve prefab for owner {ownerEntityId}.");
                return false;
            }

            string sourceId = BuildVanillaSourceId(ownerEntityId, poiKey);
            var source = new QuestPoiSource(sourceId, poiKey, poiName, ownerEntityId.ToString(), ownerEntityId, bounds, prefabInstance);
            _vanillaQuestSources[sourceId] = source;

            bool created = _leases.RefreshQuestSource(source.SourceId, source.PoiKey, source.PoiName,
                source.OwnerId, source.OwnerEntityId, source.Bounds, nowUtc,
                TimeSpan.FromSeconds(_configuration.DurationSeconds));

            if (created)
                Log.Out($"[PPQ] Quest POI lease started: owner={ownerEntityId}, poi={poiName}");
            else
            {
                _vanillaQuestSources.Remove(sourceId);
                LogWarning($"Quest POI {poiName} already leased.");
            }

            return created;
        }

        public bool EndVanillaQuestPoi(int ownerEntityId, object? prefabPosition, object world, DateTime nowUtc)
        {
            if (!PoiResolver.TryDescribePoiAtWorldPosition(world, prefabPosition, out string poiKey, out _, out _, out _))
            {
                if (!ReflectionAccess.TryReadVector(prefabPosition, out float x, out float y, out float z))
                {
                    LogWarning($"QuestUnlockPOI could not read position for owner {ownerEntityId}.");
                    return false;
                }

                int bx = (int)Math.Floor(x), by = (int)Math.Floor(y), bz = (int)Math.Floor(z);
                var matching = _vanillaQuestSources.Values.Where(s => s.Bounds.Contains(bx, by, bz)).ToArray();
                bool ended = false;
                foreach (var s in matching)
                {
                    _vanillaQuestSources.Remove(s.SourceId);
                    ended |= _leases.EndQuestSource(s.SourceId, nowUtc, TimeSpan.FromSeconds(_configuration.CompletionGraceSeconds));
                }
                if (ended) Log.Out($"[PPQ] Quest POI grace started via bounds match: owner={ownerEntityId}");
                return ended;
            }

            string sourceId = BuildVanillaSourceId(ownerEntityId, poiKey);
            if (_vanillaQuestSources.Remove(sourceId))
            {
                bool ended = _leases.EndQuestSource(sourceId, nowUtc, TimeSpan.FromSeconds(_configuration.CompletionGraceSeconds));
                if (ended) Log.Out($"[PPQ] Quest POI grace started: owner={ownerEntityId}, poi={poiKey}");
                return ended;
            }
            return false;
        }

        public void EndQuestInstance(object? quest, DateTime nowUtc)
        {
            if (quest is not Quest q || IsLeaseActiveQuest(q)) return;
            int id = RuntimeHelpers.GetHashCode(q);
            if (_sourceByQuestInstance.TryGetValue(id, out string? sourceId))
            {
                _leases.EndQuestSource(sourceId, nowUtc, TimeSpan.FromSeconds(_configuration.CompletionGraceSeconds));
                _sourceByQuestInstance.Remove(id);
            }
        }

        public int ReleaseDisconnectedPlayer(int entityId)
        {
            int count = 0;
            foreach (var key in _vanillaQuestSources.Where(kv => kv.Value.OwnerEntityId == entityId).Select(kv => kv.Key).ToArray())
            {
                _vanillaQuestSources.Remove(key);
                count++;
            }
            foreach (var key in _sourceByQuestInstance.Where(kv => kv.Value.StartsWith(entityId + ":")).Select(kv => kv.Key).ToArray())
                _sourceByQuestInstance.Remove(key);
            return count;
        }

        public void Clear()
        {
            _sourceByQuestInstance.Clear();
            _vanillaQuestSources.Clear();
            _loggedUnresolved.Clear();
            _nextDiagnosticsUtc = DateTime.MinValue;
        }

        private static string BuildVanillaSourceId(int ownerEntityId, string poiKey) => $"vanilla:{ownerEntityId}:{poiKey}";

        private static bool IsLeaseActiveQuest(Quest quest) => quest.CurrentState == Quest.QuestState.InProgress;

        private void LogUnresolved(string sourceId, Quest quest)
        {
            if (!_configuration.LogUnresolvedQuestPois || !_loggedUnresolved.Add(sourceId)) return;
            Log.Out($"[PPQ] Unresolved quest POI: {sourceId} ({quest.ID})");
        }

        private void LogWarning(string message) => Log.Warning("[PPQ] " + message);

        private sealed class QuestPoiSource
        {
            public QuestPoiSource(string sourceId, string poiKey, string poiName, string ownerId,
                int ownerEntityId, PoiBounds bounds, object? prefabInstance)
            {
                SourceId = sourceId; PoiKey = poiKey; PoiName = poiName;
                OwnerId = ownerId; OwnerEntityId = ownerEntityId; Bounds = bounds; PrefabInstance = prefabInstance;
            }
            public string SourceId { get; }
            public string PoiKey { get; }
            public string PoiName { get; }
            public string OwnerId { get; }
            public int OwnerEntityId { get; }
            public PoiBounds Bounds { get; }
            public object? PrefabInstance { get; }
        }
    }
}
