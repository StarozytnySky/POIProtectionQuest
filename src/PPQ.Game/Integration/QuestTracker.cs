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

        /// <summary>Initializes the quest tracker.</summary>
        /// <param name="leases">The runtime lease manager.</param>
        /// <param name="configuration">The active PPQ configuration.</param>
        public QuestTracker(PoiLeaseManager leases, PpqConfiguration configuration)
        {
            _leases = leases;
            _configuration = configuration;
        }

        /// <summary>Scans online quest journals and reconciles disappeared or completed quest sources.</summary>
        /// <param name="world">The authoritative game world.</param>
        /// <param name="nowUtc">The current UTC timestamp.</param>
        public void Scan(object world, DateTime nowUtc)
        {
            HashSet<string> activeSources = new HashSet<string>(StringComparer.Ordinal);
            object? playerCollection = ReflectionAccess.GetMember(ReflectionAccess.GetMember(world, "Players", "players"), "dict", "Dict");
            List<object> onlinePlayerList = ReflectionAccess.Values(playerCollection).ToList();
            HashSet<int> onlineEntityIds = new HashSet<int>();
            foreach (object onlinePlayer in onlinePlayerList)
            {
                if (TryGetEntityId(onlinePlayer, out int onlineEntityId))
                    onlineEntityIds.Add(onlineEntityId);
            }

            // QuestEventManager is the authoritative server-side signal emitted when the rally marker
            // actually locks a POI. Keep those leases alive even if the server-side QuestJournal is absent.
            foreach (QuestPoiSource source in _vanillaQuestSources.Values.ToArray())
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

            int onlinePlayers = 0;
            int journalsFound = 0;
            int questEntries = 0;
            int activeQuestSources = 0;
            int resolvedPoiTargets = 0;

            foreach (object player in onlinePlayerList)
            {
                onlinePlayers++;
                if (!TryGetEntityId(player, out int ownerEntityId)) continue;

                object? journal = ReflectionAccess.GetMember(player, "QuestJournal", "questJournal", "questjournal");
                if (journal == null) journal = ReflectionAccess.Invoke(player, "GetQuestJournal");
                if (journal == null) continue;
                journalsFound++;

                object? questCollection = ReflectionAccess.GetMember(journal,
                    "quests", "Quests", "questList", "QuestList", "activeQuests", "ActiveQuests");
                List<object> quests = ReflectionAccess.Values(questCollection).ToList();

                // ActiveQuest is maintained by the game as a shortcut to the currently focused quest.
                object? activeQuest = ReflectionAccess.GetMember(journal, "ActiveQuest", "activeQuest");
                if (activeQuest != null && !quests.Any(item => ReferenceEquals(item, activeQuest)))
                    quests.Add(activeQuest);

                questEntries += quests.Count;
                foreach (object quest in quests)
                {
                    if (!IsLeaseActiveQuest(quest)) continue;

                    string questId = GetQuestId(quest);
                    string ownerId = ownerEntityId.ToString();
                    int questInstanceId = RuntimeHelpers.GetHashCode(quest);
                    string sourceId = ownerId + ":" + questId + ":" + questInstanceId;
                    activeQuestSources++;

                    string poiKey;
                    string poiName;
                    PoiBounds? bounds;
                    object? prefab;
                    bool poiResolved = PoiResolver.TryResolveQuestPoiTarget(quest, world, player,
                        out poiKey, out poiName, out bounds, out prefab);

                    // Retain a compatibility fallback for quest classes that expose a prefab object
                    // but do not populate the normal POIPosition/POISize dictionary entries.
                    if (!poiResolved || bounds == null)
                    {
                        object? fallbackPrefab = PoiResolver.ResolveQuestPrefab(quest, world, player,
                            out _, out _, out _);
                        if (fallbackPrefab != null && PoiResolver.IsQuestPoi(fallbackPrefab)
                            && PoiResolver.TryDescribePrefab(fallbackPrefab, out poiKey, out poiName, out bounds)
                            && bounds != null)
                        {
                            prefab = fallbackPrefab;
                            poiResolved = true;
                        }
                    }

                    if (!poiResolved || bounds == null)
                    {
                        // The QuestEventManager lock is sufficient even when the player's
                        // server-side QuestJournal does not expose a resolvable Quest instance.
                        if (_vanillaQuestSources.Values.Any(source => source.OwnerEntityId == ownerEntityId))
                            continue;

                        activeSources.Add(sourceId);
                        _sourceByQuestInstance[questInstanceId] = sourceId;
                        _leases.KeepAliveExistingSource(sourceId, nowUtc,
                            TimeSpan.FromSeconds(_configuration.DurationSeconds));
                        LogUnresolved(sourceId, quest, journal, prefab);
                        continue;
                    }

                    // If the server's QuestEventManager already registered this exact POI lock,
                    // use that source only. This avoids creating duplicate sources for the same quest.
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
                        LogWarning("Quest source " + sourceId + " could not reserve POI " + poiName
                            + " because it is already leased by another owner.");
                    }
                    else if (_configuration.LogUnresolvedQuestPois && _loggedUnresolved.Remove(sourceId))
                    {
                        Log.Out("[PPQ] Quest POI resolved: owner=" + ownerEntityId + ", quest=" + questId
                            + ", poi=" + poiName + ", bounds=" + bounds.ToKey() + ".");
                    }
                }
            }

            _leases.ReconcileSources(activeSources, nowUtc,
                TimeSpan.FromSeconds(_configuration.CompletionGraceSeconds));

            foreach (int staleInstance in _sourceByQuestInstance
                .Where(entry => !activeSources.Contains(entry.Value))
                .Select(entry => entry.Key)
                .ToArray())
            {
                _sourceByQuestInstance.Remove(staleInstance);
            }

            if (nowUtc >= _nextDiagnosticsUtc)
            {
                _nextDiagnosticsUtc = nowUtc.AddSeconds(30);
                Log.Out("[PPQ] Quest scan: onlinePlayers=" + onlinePlayers
                    + ", journals=" + journalsFound
                    + ", questEntries=" + questEntries
                    + ", inProgressQuests=" + activeQuestSources
                    + ", resolvedPoiTargets=" + resolvedPoiTargets
                    + ", activePOIs=" + _leases.GetSnapshots(nowUtc).Count + ".");
            }
        }

        /// <summary>Creates a lease from the authoritative server-side QuestEventManager POI-lock event.</summary>
        /// <param name="ownerEntityId">The entity identifier that activated the quest POI.</param>
        /// <param name="prefabPosition">The world position supplied by QuestEventManager.QuestLockPOI.</param>
        /// <param name="world">The authoritative game world.</param>
        /// <param name="nowUtc">The current UTC timestamp.</param>
        /// <returns>True when the quest POI lease was created or renewed.</returns>
        public bool StartVanillaQuestPoi(int ownerEntityId, object? prefabPosition, object world, DateTime nowUtc)
        {
            if (ownerEntityId <= 0 || !PoiResolver.TryDescribePoiAtWorldPosition(world, prefabPosition,
                out string poiKey, out string poiName, out PoiBounds? bounds, out object? prefabInstance) || bounds == null)
            {
                LogWarning("QuestEventManager.QuestLockPOI could not resolve a prefab at the supplied position for owner " + ownerEntityId + ".");
                return false;
            }

            string ownerId = ownerEntityId.ToString();
            string sourceId = BuildVanillaSourceId(ownerEntityId, poiKey);
            QuestPoiSource source = new QuestPoiSource(sourceId, poiKey, poiName, ownerId, ownerEntityId, bounds, prefabInstance);
            _vanillaQuestSources[sourceId] = source;

            bool created = _leases.RefreshQuestSource(source.SourceId, source.PoiKey, source.PoiName,
                source.OwnerId, source.OwnerEntityId, source.Bounds, nowUtc,
                TimeSpan.FromSeconds(_configuration.DurationSeconds));
            if (created)
            {
                Log.Out("[PPQ] Quest POI lease started from QuestEventManager: owner=" + ownerEntityId
                    + ", poi=" + poiName + ", bounds=" + bounds.ToKey() + ".");
            }
            else
            {
                _vanillaQuestSources.Remove(sourceId);
                LogWarning("Quest POI " + poiName + " is already leased by a different owner or manual lock.");
            }

            return created;
        }

        /// <summary>Starts the completion grace period when QuestEventManager releases a vanilla quest POI.</summary>
        /// <param name="ownerEntityId">The entity identifier of the quest owner.</param>
        /// <param name="prefabPosition">The world position supplied by QuestEventManager.QuestUnlockPOI.</param>
        /// <param name="world">The authoritative game world.</param>
        /// <param name="nowUtc">The current UTC timestamp.</param>
        /// <returns>True when a tracked lease entered its grace period.</returns>
        public bool EndVanillaQuestPoi(int ownerEntityId, object? prefabPosition, object world, DateTime nowUtc)
        {
            bool poiResolved = PoiResolver.TryDescribePoiAtWorldPosition(world, prefabPosition,
                out string poiKey, out _, out _, out object? prefabInstance);

            if (!poiResolved)
            {
                // The prefab decorator can briefly fail to resolve a POI while it is being reset.
                // Match the supplied world position against captured source bounds; this also works
                // when the final shared quester is not the original lease owner.
                if (!ReflectionAccess.TryReadVector(prefabPosition, out float x, out float y, out float z))
                {
                    LogWarning("QuestEventManager.QuestUnlockPOI could not read the POI position for owner " + ownerEntityId + ".");
                    return false;
                }

                int blockX = (int)Math.Floor(x);
                int blockY = (int)Math.Floor(y);
                int blockZ = (int)Math.Floor(z);
                QuestPoiSource[] matchingSources = _vanillaQuestSources.Values
                    .Where(source => source.Bounds.Contains(blockX, blockY, blockZ))
                    .ToArray();
                string[] matchingKeys = matchingSources.Select(source => source.PoiKey)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (matchingKeys.Length != 1)
                {
                    LogWarning("QuestEventManager.QuestUnlockPOI could not resolve a unique tracked POI at "+ blockX + "," + blockY + "," + blockZ + ".");
                    return false;
                }

                poiKey = matchingKeys[0];
                prefabInstance = matchingSources[0].PrefabInstance;
            }

            // QuestLockInstance can contain the owner and shared party members. Only begin
            // the grace period after the final quester has been removed by the vanilla game.
            if (PoiResolver.HasActiveQuesters(prefabInstance))
            {
                Log.Out("[PPQ] Quest POI remains locked by other shared questers; protection continues: " + poiKey + ".");
                return false;
            }

            string[] matchingSources = _vanillaQuestSources.Values
                .Where(source => string.Equals(source.PoiKey, poiKey, StringComparison.OrdinalIgnoreCase))
                .Select(source => source.SourceId)
                .ToArray();
            if (matchingSources.Length == 0) return false;

            bool ended = false;
            foreach (string sourceId in matchingSources)
            {
                _vanillaQuestSources.Remove(sourceId);
                ended |= _leases.EndQuestSource(sourceId, nowUtc,
                    TimeSpan.FromSeconds(_configuration.CompletionGraceSeconds));
            }

            if (ended)
                Log.Out("[PPQ] Quest POI completion grace started: owner=" + ownerEntityId
                    + ", poi=" + poiKey + ", sources=" + matchingSources.Length + ".");
            return ended;
        }

        /// <summary>Begins the grace period for a quest instance after the game's close/completion method returns.</summary>
        /// <param name="quest">The quest instance passed through the lifecycle hook.</param>
        /// <param name="nowUtc">The current UTC timestamp.</param>
        public void EndQuestInstance(object? quest, DateTime nowUtc)
        {
            if (quest == null || IsLeaseActiveQuest(quest)) return;
            int instanceId = RuntimeHelpers.GetHashCode(quest);
            if (_sourceByQuestInstance.TryGetValue(instanceId, out string? sourceId))
            {
                _leases.EndQuestSource(sourceId, nowUtc,
                    TimeSpan.FromSeconds(_configuration.CompletionGraceSeconds));
                _sourceByQuestInstance.Remove(instanceId);
            }
        }

        /// <summary>Immediately removes all reservations owned by a disconnected player.</summary>
        /// <param name="entityId">The disconnected player's entity identifier.</param>
        /// <returns>The number of released POI leases.</returns>
        public int ReleaseDisconnectedPlayer(int entityId)
        {
            string ownerId = entityId.ToString();
            foreach (string sourceId in _vanillaQuestSources.Values
                .Where(source => source.OwnerEntityId == entityId)
                .Select(source => source.SourceId).ToArray())
            {
                _vanillaQuestSources.Remove(sourceId);
            }

            foreach (int key in _sourceByQuestInstance.Keys.ToArray())
            {
                if (_sourceByQuestInstance[key].StartsWith(ownerId + ":", StringComparison.Ordinal))
                    _sourceByQuestInstance.Remove(key);
            }
            return _leases.ReleaseOwner(ownerId);
        }

        /// <summary>Clears transient quest-to-source references when the world shuts down.</summary>
        public void Clear()
        {
            _sourceByQuestInstance.Clear();
            _vanillaQuestSources.Clear();
            _loggedUnresolved.Clear();
            _nextDiagnosticsUtc = DateTime.MinValue;
        }

        /// <summary>Builds a stable quest source identifier for one owner and one POI instance.</summary>
        /// <param name="ownerEntityId">The owner entity identifier.</param>
        /// <param name="poiKey">The world-bounds identity of the POI.</param>
        /// <returns>A stable source key for the runtime lease manager.</returns>
        private static string BuildVanillaSourceId(int ownerEntityId, string poiKey)
        {
            return "vanilla:" + ownerEntityId + ":" + poiKey;
        }

        private sealed class QuestPoiSource
        {
            /// <summary>Initializes the server-observed vanilla quest POI source.</summary>
            /// <param name="sourceId">The stable source identifier.</param>
            /// <param name="poiKey">The stable world-bounds POI identifier.</param>
            /// <param name="poiName">The display name of the POI.</param>
            /// <param name="ownerId">The runtime owner identifier.</param>
            /// <param name="ownerEntityId">The owner's entity identifier.</param>
            /// <param name="bounds">The POI's inclusive world-space bounds.</param>
            /// <param name="prefabInstance">The vanilla prefab instance used to verify shared questers on unlock.</param>
            public QuestPoiSource(string sourceId, string poiKey, string poiName, string ownerId,
                int ownerEntityId, PoiBounds bounds, object? prefabInstance)
            {
                SourceId = sourceId;
                PoiKey = poiKey;
                PoiName = poiName;
                OwnerId = ownerId;
                OwnerEntityId = ownerEntityId;
                Bounds = bounds;
                PrefabInstance = prefabInstance;
            }

            public string SourceId { get; }
            public string PoiKey { get; }
            public string PoiName { get; }
            public string OwnerId { get; }
            public int OwnerEntityId { get; }
            public PoiBounds Bounds { get; }
            public object? PrefabInstance { get; }
        }

        /// <summary>Returns true only while a quest still has unfinished objectives in its POI.</summary>
        private static bool IsLeaseActiveQuest(object quest)
        {
            object? state = ReflectionAccess.GetMember(quest, "CurrentState", "currentState", "_currentState", "State", "state");
            if (state != null)
            {
                string stateName = Convert.ToString(state) ?? string.Empty;
                if (string.Equals(stateName, "InProgress", StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(stateName, "ReadyForTurnIn", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(stateName, "Completed", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(stateName, "Failed", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(stateName, "NotStarted", StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            object? activeValue = ReflectionAccess.GetMember(quest, "Active", "active", "IsActive", "isActive");
            return activeValue is bool active && active;
        }

        /// <summary>Gets the stable quest definition identifier or a runtime instance fallback.</summary>
        private static string GetQuestId(object quest)
        {
            object? id = ReflectionAccess.GetMember(quest, "ID", "id", "questId", "QuestId", "name", "Name");
            string value = Convert.ToString(id) ?? string.Empty;
            return string.IsNullOrWhiteSpace(value)
                ? "instance-" + RuntimeHelpers.GetHashCode(quest)
                : value;
        }

        /// <summary>Reads the player entity identifier from the game entity.</summary>
        private static bool TryGetEntityId(object player, out int entityId)
        {
            return ReflectionAccess.TryInt(ReflectionAccess.GetMember(player, "entityId", "EntityId"), out entityId);
        }

        /// <summary>Logs quest metadata once when the authoritative POI position could not be resolved.</summary>
        private void LogUnresolved(string sourceId, object quest, object journal, object? prefab)
        {
            if (!_configuration.LogUnresolvedQuestPois || !_loggedUnresolved.Add(sourceId)) return;
            LogWarning("Could not resolve POIPosition/POISize for active quest source " + sourceId
                + ". Quest members: " + ReflectionAccess.DescribeMembers(quest)
                + "; journal members: " + ReflectionAccess.DescribeMembers(journal)
                + "; current prefab: " + ReflectionAccess.DescribeMembers(prefab)
                + ". PPQ will not guess from the player's current location.");
        }

        /// <summary>Writes a diagnostic message using the PPQ log prefix.</summary>
        private static void LogWarning(string message)
        {
            Log.Out("[PPQ] WARNING: " + message);
        }
    }
}
