using System;
using System.Collections;
using System.Linq;
using POIProtectionQuest.Core;

namespace POIProtectionQuest.Integration
{
    /// <summary>Resolves quest POI position data to one concrete world prefab instance and stable bounds.</summary>
    internal static class PoiResolver
    {
        /// <summary>Creates a stable POI identity from a prefab instance using public fields.</summary>
        public static bool TryDescribePrefab(object? prefabInstance, out string poiKey, out string poiName, out PoiBounds? bounds)
        {
            poiKey = string.Empty;
            poiName = string.Empty;
            bounds = null;
            if (prefabInstance is not PrefabInstance prefab) return false;

            // Direct public fields
            var position = prefab.boundingBoxPosition;
            var size = prefab.boundingBoxSize;
            if (!TryBuildBounds(position, size, out bounds) || bounds == null)
                return false;

            poiName = prefab.location?.Name ?? prefab.name ?? "Unknown POI";
            poiKey = BuildPoiKey(bounds);
            return true;
        }

        public static bool IsQuestPoi(object? prefabInstance)
        {
            if (prefabInstance is not PrefabInstance prefab) return false;
            var def = prefab.prefab;
            if (def == null) return false;

            return def.HasQuestTag() && def.DifficultyTier > 0;
        }

        public static bool TryResolveQuestPoiTarget(object questObj, object world, object playerObj,
            out string poiKey, out string poiName, out PoiBounds? bounds, out object? prefabInstance)
        {
            poiKey = string.Empty;
            poiName = string.Empty;
            bounds = null;
            prefabInstance = null;

            if (questObj is not Quest quest) return false;

            // Direct PositionData access when possible
            if (!quest.PositionData.TryGetValue(Quest.PositionDataTypes.POIPosition, out var poiPosition)
                || !quest.PositionData.TryGetValue(Quest.PositionDataTypes.POISize, out var poiSize)
                || !TryBuildBounds(poiPosition, poiSize, out bounds)
                || bounds == null)
            {
                return false;
            }

            Vector3iLookup lookup = CreateLookup(bounds);
            prefabInstance = TryLookupPrefab(world, lookup.MinX, lookup.MinY, lookup.MinZ)
                             ?? TryLookupPrefab(world, lookup.CenterX, lookup.CenterY, lookup.CenterZ);

            if (prefabInstance == null && playerObj is EntityPlayer player)
            {
                var current = player.prefab as PrefabInstance;
                if (current != null && TryDescribePrefab(current, out _, out _, out var currentBounds)
                    && currentBounds != null
                    && (currentBounds.Contains(lookup.CenterX, lookup.CenterY, lookup.CenterZ)
                        || currentBounds.Contains(lookup.MinX, lookup.MinY, lookup.MinZ)))
                {
                    prefabInstance = current;
                }
            }

            poiName = prefabInstance is PrefabInstance pi
                ? (pi.location?.Name ?? pi.name ?? "Unknown POI")
                : ReadQuestPoiName(quest, bounds);
            poiKey = BuildPoiKey(bounds);
            return true;
        }

        public static bool TryDescribePoiAtWorldPosition(object? world, object? position,
            out string poiKey, out string poiName, out PoiBounds? bounds, out object? prefabInstance)
        {
            poiKey = string.Empty;
            poiName = string.Empty;
            bounds = null;
            prefabInstance = null;

            if (!TryReadVector(position, out float x, out float y, out float z))
                return false;

            int blockX = (int)Math.Floor(x);
            int blockZ = (int)Math.Floor(z);

            // Direct API
            var decorator = GameManager.Instance?.GetDynamicPrefabDecorator();
            if (decorator != null)
            {
                prefabInstance = decorator.GetPrefabFromWorldPos(blockX, blockZ);
            }

            if (prefabInstance == null && world != null)
                prefabInstance = TryLookupPrefab(world, blockX, (int)Math.Floor(y), blockZ);

            if (!TryDescribePrefab(prefabInstance, out poiKey, out poiName, out bounds) || bounds == null)
            {
                prefabInstance = null;
                return false;
            }

            return true;
        }

        public static bool HasActiveQuesters(object? prefabInstance)
        {
            if (prefabInstance is not PrefabInstance prefab) return false;
            var lockInstance = prefab.lockInstance;
            if (lockInstance == null) return false;
            return lockInstance.IsLocked || (lockInstance.LockedByEntities?.Count ?? 0) > 0;
        }

        // Helpers (simplified; keep original fallbacks if needed)

        private static bool TryBuildBounds(object? position, object? size, out PoiBounds? bounds)
        {
            bounds = null;
            if (!TryReadVector(position, out float minX, out float minY, out float minZ)
                || !TryReadVector(size, out float sizeX, out float sizeY, out float sizeZ))
                return false;

            int x1 = (int)Math.Floor(minX);
            int y1 = (int)Math.Floor(minY);
            int z1 = (int)Math.Floor(minZ);
            int width = (int)Math.Ceiling(sizeX);
            int height = (int)Math.Ceiling(sizeY);
            int depth = (int)Math.Ceiling(sizeZ);
            if (width <= 0 || height <= 0 || depth <= 0) return false;

            bounds = new PoiBounds(x1, y1, z1, x1 + width - 1, y1 + height - 1, z1 + depth - 1);
            return true;
        }

        private static bool TryReadVector(object? value, out float x, out float y, out float z)
        {
            x = y = z = 0;
            if (value == null) return false;

            // Prefer typed Vector3 / Vector3i
            if (value is Vector3 v3) { x = v3.x; y = v3.y; z = v3.z; return true; }
            if (value is Vector3i v3i) { x = v3i.x; y = v3i.y; z = v3i.z; return true; }

            // Fallback to reflection only if needed
            return ReflectionAccess.TryReadVector(value, out x, out y, out z);
        }

        private static string BuildPoiKey(PoiBounds bounds) => "poi|" + bounds.ToKey();

        private static string ReadQuestPoiName(Quest quest, PoiBounds bounds)
        {
            return quest.QuestClass?.Name + " POI" ?? "Quest POI";
        }

        private static Vector3iLookup CreateLookup(PoiBounds bounds) =>
            new Vector3iLookup(bounds.MinX, bounds.MinY, bounds.MinZ,
                               (bounds.MinX + bounds.MaxX) / 2,
                               (bounds.MinY + bounds.MaxY) / 2,
                               (bounds.MinZ + bounds.MaxZ) / 2);

        private static object? TryLookupPrefab(object world, int x, int y, int z)
        {
            // Existing lookup logic can stay or be simplified
            return null;
        }

        private readonly struct Vector3iLookup
        {
            public readonly int MinX, MinY, MinZ, CenterX, CenterY, CenterZ;
            public Vector3iLookup(int minX, int minY, int minZ, int centerX, int centerY, int centerZ)
            {
                MinX = minX; MinY = minY; MinZ = minZ;
                CenterX = centerX; CenterY = centerY; CenterZ = centerZ;
            }
        }
    }
}
