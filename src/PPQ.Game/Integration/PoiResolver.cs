using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using POIProtectionQuest.Core;

namespace POIProtectionQuest.Integration
{
    /// <summary>Resolves quest POI position data using public game API where available.</summary>
    internal static class PoiResolver
    {
        public static bool TryDescribePrefab(object? prefabInstance, out string poiKey, out string poiName, out PoiBounds? bounds)
        {
            poiKey = string.Empty;
            poiName = string.Empty;
            bounds = null;
            if (prefabInstance is not PrefabInstance prefab) return false;

            var pos = prefab.boundingBoxPosition;
            var size = prefab.boundingBoxSize;
            if (!TryBuildBounds(pos, size, out bounds) || bounds == null) return false;

            // location is a struct (PathAbstractions.AbstractedLocation) – access directly
            string locationName = string.Empty;
            try { locationName = prefab.location.Name ?? string.Empty; } catch { }
            poiName = !string.IsNullOrWhiteSpace(locationName) ? locationName
                      : (prefab.name ?? "Unknown POI");
            poiKey = "poi|" + bounds.ToKey();
            return true;
        }

        public static bool IsQuestPoi(object? prefabInstance)
        {
            if (prefabInstance is not PrefabInstance prefab) return false;
            return prefab.prefab != null && prefab.prefab.HasQuestTag() && prefab.prefab.DifficultyTier > 0;
        }

        public static bool TryResolveQuestPoiTarget(object questObj, object world, object playerObj,
            out string poiKey, out string poiName, out PoiBounds? bounds, out object? prefabInstance)
        {
            poiKey = string.Empty;
            poiName = string.Empty;
            bounds = null;
            prefabInstance = null;

            if (questObj is not Quest quest) return false;

            if (!quest.PositionData.TryGetValue(Quest.PositionDataTypes.POIPosition, out var poiPos)
                || !quest.PositionData.TryGetValue(Quest.PositionDataTypes.POISize, out var poiSize)
                || !TryBuildBounds(poiPos, poiSize, out bounds) || bounds == null)
                return false;

            int cx = (bounds.MinX + bounds.MaxX) / 2;
            int cz = (bounds.MinZ + bounds.MaxZ) / 2;

            var decorator = GameManager.Instance?.GetDynamicPrefabDecorator();
            prefabInstance = decorator?.GetPrefabFromWorldPos(bounds.MinX, bounds.MinZ)
                             ?? decorator?.GetPrefabFromWorldPos(cx, cz);

            if (prefabInstance == null && playerObj is EntityPlayer player)
            {
                var current = player.prefab as PrefabInstance;
                if (current != null && TryDescribePrefab(current, out _, out _, out var cb)
                    && cb != null && (cb.Contains(cx, (bounds.MinY + bounds.MaxY) / 2, cz) || cb.Contains(bounds.MinX, bounds.MinY, bounds.MinZ)))
                    prefabInstance = current;
            }

            if (prefabInstance is PrefabInstance pi)
            {
                string locName = string.Empty;
                try { locName = pi.location.Name ?? string.Empty; } catch { }
                poiName = !string.IsNullOrWhiteSpace(locName) ? locName : (pi.name ?? "Unknown POI");
            }
            else
            {
                poiName = quest.QuestClass?.Name + " POI" ?? "Quest POI";
            }
            poiKey = "poi|" + bounds.ToKey();
            return true;
        }

        public static bool TryDescribePoiAtWorldPosition(object? world, object? position,
            out string poiKey, out string poiName, out PoiBounds? bounds, out object? prefabInstance)
        {
            poiKey = string.Empty;
            poiName = string.Empty;
            bounds = null;
            prefabInstance = null;

            if (!TryReadVector(position, out float x, out _, out float z)) return false;

            int bx = (int)Math.Floor(x);
            int bz = (int)Math.Floor(z);

            var decorator = GameManager.Instance?.GetDynamicPrefabDecorator();
            prefabInstance = decorator?.GetPrefabFromWorldPos(bx, bz);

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
            var li = prefab.lockInstance;
            return li != null && (li.IsLocked || (li.LockedByEntities?.Count ?? 0) > 0);
        }

        private static bool TryBuildBounds(object? position, object? size, out PoiBounds? bounds)
        {
            bounds = null;
            if (!TryReadVector(position, out float minX, out float minY, out float minZ)
                || !TryReadVector(size, out float sx, out float sy, out float sz))
                return false;

            int x1 = (int)Math.Floor(minX), y1 = (int)Math.Floor(minY), z1 = (int)Math.Floor(minZ);
            int w = (int)Math.Ceiling(sx), h = (int)Math.Ceiling(sy), d = (int)Math.Ceiling(sz);
            if (w <= 0 || h <= 0 || d <= 0) return false;

            bounds = new PoiBounds(x1, y1, z1, x1 + w - 1, y1 + h - 1, z1 + d - 1);
            return true;
        }

        private static bool TryReadVector(object? value, out float x, out float y, out float z)
        {
            x = y = z = 0;
            if (value == null) return false;
            if (value is UnityEngine.Vector3 v3) { x = v3.x; y = v3.y; z = v3.z; return true; }
            if (value is Vector3i v3i) { x = v3i.x; y = v3i.y; z = v3i.z; return true; }
            return ReflectionAccess.TryReadVector(value, out x, out y, out z);
        }
    }
}
