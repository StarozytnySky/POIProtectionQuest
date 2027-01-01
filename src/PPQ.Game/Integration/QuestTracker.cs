using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using POIProtectionQuest.Core;
using POIProtectionQuest.Configuration;

namespace POIProtectionQuest.Integration
{
    /// <summary>
    /// Scans server-side player quest journals and renews POI leases for active quest POIs.
    /// Prefers public EntityPlayer.QuestJournal / QuestJournal.quests / Quest.CurrentState API.
    /// </summary>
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

            // Prefer public World.Players
            object? players = GetPublicMember(world, "Players") ?? ReflectionAccess.GetMember(world, "Players", "players");
            object? playerCollection = GetPublicMember(players, "dict") ?? GetPublicMember(players, "Dict")
                ?? ReflectionAccess.GetMember(players, "dict", "Dict");
            List<object> onlinePlayerList = ReflectionAccess.Values(playerCollection).ToList();

            HashSet<int> onlineEntityIds = new HashSet<int>();
            foreach (object onlinePlayer in onlinePlayerList)
            {
                if (TryGetEntityId(onlinePlayer, out int onlineEntityId))
                    onlineEntityIds.Add(onlineEntityId);
            }

            // Only refresh leases that were started by QuestLockPOI (physical activation).
            // Do not create new leases for accepted-but-not-activated quests.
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

            foreach (object player in onlinePlayerList)
            {
                onlinePlayers++;
                if (!TryGetEntityId(player, out int ownerEntityId)) continue;

                // EntityPlayer.QuestJournal is a public field in 3.5.0
                object? journal = GetPublicMember(player, "QuestJournal")
                    ?? ReflectionAccess.GetMember(player, "QuestJournal", "questJournal", "questjournal");
                if (journal == null) journal = ReflectionAccess.Invoke(player, "GetQuestJournal");
                if (journal == null) continue;
                journalsFound++;

                // QuestJournal.quests and ActiveQuest are public fields
                object? questCollection = GetPublicMember(journal, "quests")
                    ?? ReflectionAccess.GetMember(journal, "quests", "Quests", "questList", "QuestList", "activeQuests", "ActiveQuests");
                List<object> quests = ReflectionAccess.Values(questCollection).ToList();

                object? activeQuest = GetPublicMember(journal, "ActiveQuest")
                    ?? ReflectionAccess.GetMember(journal, "ActiveQuest", "activeQuest");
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

                    // Only keep-alive sources that were already created by QuestLockPOI.
                    // Do not create new leases here for pending (not yet activated) quests.
                    if (_sourceByQuestInstance.ContainsKey(questInstanceId))
                    {
                        activeSources.Add(sourceId);
                        _leases.KeepAliveExistingSource(sourceId, nowUtc,
                            TimeSpan.FromSeconds(_configuration.DurationSeconds));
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
                    + ", activePOIs=" + _leases.GetSnapshots(nowUtc).Count + ".");
            }
        }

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

        public bool EndVanillaQuestPoi(int ownerEntityId, object? prefabPosition, object world, DateTime nowUtc)
        {
            bool poiResolved = PoiResolver.TryDescribePoiAtWorldPosition(world, prefabPosition,
                out string poiKey, out _, out _, out object? prefabInstance);

            if (!poiResolved)
            {
                if (!TryReadVector(prefabPosition, out float x, out float y, out float z))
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
                    LogWarning("QuestEventManager.QuestUnlockPOI could not resolve a unique tracked POI at " + blockX + "," + blockY + "," + blockZ + ".");
                    return false;
                }

                poiKey = matchingKeys[0];
                prefabInstance = matchingSources[0].PrefabInstance;
            }

            if (PoiResolver.HasActiveQuesters(prefabInstance))
            {
                Log.Out("[PPQ] Quest POI remains locked by other shared questers; protection continues: " + poiKey + ".");
                return false;
            }

            string[] matchingSourcesIds = _vanillaQuestSources.Values
                .Where(source => string.Equals(source.PoiKey, poiKey, StringComparison.OrdinalIgnoreCase))
                .Select(source => source.SourceId)
                .ToArray();
            if (matchingSourcesIds.Length == 0) return false;

            bool ended = false;
            foreach (string sourceId in matchingSourcesIds)
            {
                _vanillaQuestSources.Remove(sourceId);
                ended |= _leases.EndQuestSource(sourceId, nowUtc,
                    TimeSpan.FromSeconds(_configuration.CompletionGraceSeconds));
            }

            if (ended)
                Log.Out("[PPQ] Quest POI completion grace started: owner=" + ownerEntityId
                    + ", poi=" + poiKey + ", sources=" + matchingSourcesIds.Length + ".");
            return ended;
        }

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

        public int ReleaseDisconnectedPlayer(int entityId)
        {
            int released = 0;
            string[] sourceIds = _vanillaQuestSources.Values
                .Where(source => source.OwnerEntityId == entityId)
                .Select(source => source.SourceId)
                .ToArray();

            foreach (string sourceId in sourceIds)
            {
                _vanillaQuestSources.Remove(sourceId);
                // Use EndQuestSource with zero grace to release immediately on disconnect
                if (_leases.EndQuestSource(sourceId, DateTime.UtcNow, TimeSpan.Zero)) released++;
            }

            return released;
        }

        public void Clear()
        {
            _vanillaQuestSources.Clear();
            _sourceByQuestInstance.Clear();
            _loggedUnresolved.Clear();
        }

        private static bool IsLeaseActiveQuest(object quest)
        {
            object? state = GetPublicMember(quest, "CurrentState") ?? ReflectionAccess.GetMember(quest, "CurrentState", "currentState");
            if (state == null) return false;
            string stateName = state.ToString() ?? string.Empty;
            return stateName.IndexOf("InProgress", StringComparison.OrdinalIgnoreCase) >= 0
                || stateName.IndexOf("ReadyForTurnIn", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GetQuestId(object quest)
        {
            object? id = GetPublicMember(quest, "ID") ?? GetPublicMember(quest, "Id")
                ?? ReflectionAccess.GetMember(quest, "ID", "Id", "id");
            return Convert.ToString(id) ?? "unknown";
        }

        private static string BuildVanillaSourceId(int ownerEntityId, string poiKey)
        {
            return "vanilla:" + ownerEntityId + ":" + poiKey;
        }

        private static bool TryGetEntityId(object player, out int entityId)
        {
            object? value = GetPublicMember(player, "entityId") ?? ReflectionAccess.GetMember(player, "entityId", "EntityId");
            return ReflectionAccess.TryInt(value, out entityId);
        }

        private static object? GetPublicMember(object? instance, string name)
        {
            if (instance == null) return null;
            var type = instance.GetType();
            var field = type.GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
            if (field != null) return field.GetValue(instance);
            var prop = type.GetProperty(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
            if (prop != null) return prop.GetValue(instance);
            return null;
        }

        private static bool TryReadVector(object? position, out float x, out float y, out float z)
        {
            x = y = z = 0f;
            if (position == null) return false;
            var type = position.GetType();
            var xField = type.GetField("x") ?? type.GetField("X");
            var yField = type.GetField("y") ?? type.GetField("Y");
            var zField = type.GetField("z") ?? type.GetField("Z");
            if (xField == null || yField == null || zField == null) return false;
            x = Convert.ToSingle(xField.GetValue(position));
            y = Convert.ToSingle(yField.GetValue(position));
            z = Convert.ToSingle(zField.GetValue(position));
            return true;
        }

        private void LogWarning(string message)
        {
            Log.Warning("[PPQ] " + message);
        }

        private void LogUnresolved(string sourceId, object quest, object journal, object? prefab)
        {
            if (!_configuration.LogUnresolvedQuestPois || !_loggedUnresolved.Add(sourceId)) return;
            Log.Out("[PPQ] Unresolved quest POI: source=" + sourceId);
        }
    }

    internal sealed class QuestPoiSource
    {
        public string SourceId { get; }
        public string PoiKey { get; }
        public string PoiName { get; }
        public string OwnerId { get; }
        public int OwnerEntityId { get; }
        public PoiBounds Bounds { get; }
        public object? PrefabInstance { get; }

        public QuestPoiSource(string sourceId, string poiKey, string poiName, string ownerId, int ownerEntityId, PoiBounds bounds, object? prefabInstance)
        {
            SourceId = sourceId;
            PoiKey = poiKey;
            PoiName = poiName;
            OwnerId = ownerId;
            OwnerEntityId = ownerEntityId;
            Bounds = bounds;
            PrefabInstance = prefabInstance;
        }
    }
}
