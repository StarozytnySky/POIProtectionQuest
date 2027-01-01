using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using POIProtectionQuest.Core;

namespace POIProtectionQuest.Integration
{
    /// <summary>Resolves quest POI position data to one concrete world prefab instance and stable bounds.</summary>
    internal static class PoiResolver
    {
        /// <summary>Creates a stable POI identity from a prefab instance when its world bounds are available.</summary>
        public static bool TryDescribePrefab(object? prefabInstance, out string poiKey, out string poiName, out PoiBounds? bounds)
        {
            poiKey = string.Empty;
            poiName = string.Empty;
            bounds = null;
            if (prefabInstance == null) return false;

            object? position = ReflectionAccess.GetMember(prefabInstance, "boundingBoxPosition", "BoundingBoxPosition");
            object? size = ReflectionAccess.GetMember(prefabInstance, "boundingBoxSize", "BoundingBoxSize");
            if (!TryBuildBounds(position, size, out bounds) || bounds == null)
                return false;

            object? location = ReflectionAccess.GetMember(prefabInstance, "location", "Location");
            poiName = ReadName(location, prefabInstance);
            poiKey = BuildPoiKey(bounds);
            return true;
        }

        /// <summary>Checks that a prefab definition is eligible for trader-style quest assignment.</summary>
        public static bool IsQuestPoi(object? prefabInstance)
        {
            if (prefabInstance == null) return false;
            object? prefabDefinition = ReflectionAccess.GetMember(prefabInstance, "prefab", "Prefab");
            if (prefabDefinition == null) return false;

            object? hasQuestTag = ReflectionAccess.Invoke(prefabDefinition, "HasQuestTag");
            object? difficultyTier = ReflectionAccess.GetMember(prefabDefinition, "DifficultyTier", "difficultyTier");
            return bool.TryParse(Convert.ToString(hasQuestTag), out bool tagged) && tagged
                && ReflectionAccess.TryInt(difficultyTier, out int tier) && tier > 0;
        }

        /// <summary>
        /// Resolves the exact POI target stored by the game in Quest.PositionData.
        /// POIPosition and POISize are authoritative quest metadata and do not depend on the owner standing inside the POI.
        /// </summary>
        public static bool TryResolveQuestPoiTarget(object quest, object world, object player,
            out string poiKey, out string poiName, out PoiBounds? bounds, out object? prefabInstance)
        {
            poiKey = string.Empty;
            poiName = string.Empty;
            bounds = null;
            prefabInstance = null;

            if (!TryGetPositionDataVector(quest, "POIPosition", out object? poiPosition)
                || !TryGetPositionDataVector(quest, "POISize", out object? poiSize)
                || !TryBuildBounds(poiPosition, poiSize, out bounds)
                || bounds == null)
            {
                return false;
            }

            Vector3iLookup lookup = CreateLookup(bounds);
            prefabInstance = TryLookupPrefab(world, lookup.MinX, lookup.MinY, lookup.MinZ)
                ?? TryLookupPrefab(world, lookup.CenterX, lookup.CenterY, lookup.CenterZ);

            if (prefabInstance == null)
            {
                object? currentPrefab = ReflectionAccess.GetMember(player, "prefab", "Prefab");
                if (TryDescribePrefab(currentPrefab, out _, out _, out PoiBounds? currentBounds)
                    && currentBounds != null
                    && (currentBounds.Contains(lookup.CenterX, lookup.CenterY, lookup.CenterZ)
                        || currentBounds.Contains(lookup.MinX, lookup.MinY, lookup.MinZ)))
                {
                    prefabInstance = currentPrefab;
                }
            }

            poiName = prefabInstance == null
                ? ReadQuestPoiName(quest, bounds)
                : ReadName(ReflectionAccess.GetMember(prefabInstance, "location", "Location"), prefabInstance);
            poiKey = BuildPoiKey(bounds);
            return true;
        }

        /// <summary>Resolves the concrete POI prefab at the position supplied by QuestEventManager.</summary>
        public static bool TryDescribePoiAtWorldPosition(object? world, object? position,
            out string poiKey, out string poiName, out PoiBounds? bounds, out object? prefabInstance)
        {
            poiKey = string.Empty;
            poiName = string.Empty;
            bounds = null;
            prefabInstance = null;
            if (!ReflectionAccess.TryReadVector(position, out float x, out float y, out float z))
                return false;

            int blockX = (int)Math.Floor(x);
            int blockY = (int)Math.Floor(y);
            int blockZ = (int)Math.Floor(z);

            Type? gameManagerType = ReflectionAccess.FindLoadedType("GameManager");
            object? gameManager = ReflectionAccess.GetStaticMember(gameManagerType, "Instance", "instance");
            object? decorator = ReflectionAccess.Invoke(gameManager, "GetDynamicPrefabDecorator");
            if (decorator != null)
            {
                prefabInstance = ReflectionAccess.InvokeBest(decorator,
                    method => string.Equals(method.Name, "GetPrefabFromWorldPos", StringComparison.OrdinalIgnoreCase)
                        && HasIntegerCoordinates(method), blockX, blockZ);
            }

            if (prefabInstance == null && (world ?? gameManager) is object lookupRoot)
                prefabInstance = TryLookupPrefab(lookupRoot, blockX, blockY, blockZ);
            if (!TryDescribePrefab(prefabInstance, out poiKey, out poiName, out bounds) || bounds == null)
            {
                prefabInstance = null;
                poiKey = string.Empty;
                poiName = string.Empty;
                bounds = null;
                return false;
            }

            return true;
        }

        /// <summary>Checks whether the vanilla POI lock still contains any active questers.</summary>
        public static bool HasActiveQuesters(object? prefabInstance)
        {
            object? lockInstance = ReflectionAccess.GetMember(prefabInstance, "lockInstance", "LockInstance");
            if (lockInstance == null) return false;

            object? isLockedValue = ReflectionAccess.GetMember(lockInstance, "IsLocked", "isLocked");
            bool isLocked = isLockedValue is bool value && value;
            object? lockedByEntities = ReflectionAccess.GetMember(lockInstance, "LockedByEntities", "lockedByEntities");
            return isLocked || ReflectionAccess.Values(lockedByEntities).Any();
        }

        /// <summary>Checks whether a method accepts the two integer coordinates used by the prefab decorator.</summary>
        /// <param name="method">The candidate prefab lookup method.</param>
        /// <returns>True when the method has exactly two integer parameters.</returns>
        private static bool HasIntegerCoordinates(MethodInfo method)
        {
            ParameterInfo[] parameters = method.GetParameters();
            return parameters.Length == 2
                && parameters[0].ParameterType == typeof(int)
                && parameters[1].ParameterType == typeof(int);
        }

        /// <summary>Resolves a prefab directly from a quest, then by its target position in the world.</summary>
        public static object? ResolveQuestPrefab(object quest, object world, object player, out int targetX, out int targetY, out int targetZ)
        {
            object? directPrefab = ReflectionAccess.FindPrefabReference(quest);
            if (directPrefab != null)
            {
                targetX = targetY = targetZ = 0;
                return directPrefab;
            }

            if (TryGetPositionDataVector(quest, "POIPosition", out object? poiPosition)
                && ReflectionAccess.TryReadVector(poiPosition, out float px, out float py, out float pz))
            {
                targetX = (int)Math.Floor(px);
                targetY = (int)Math.Floor(py);
                targetZ = (int)Math.Floor(pz);
                object? found = TryLookupPrefab(world, targetX, targetY, targetZ);
                if (found != null) return found;
            }
            else if (!ReflectionAccess.TryFindQuestPosition(quest, out targetX, out targetY, out targetZ))
            {
                return null;
            }

            object? prefab = TryLookupPrefab(world, targetX, targetY, targetZ);
            if (prefab != null) return prefab;

            object? currentPrefab = ReflectionAccess.GetMember(player, "prefab", "Prefab");
            if (TryDescribePrefab(currentPrefab, out _, out _, out PoiBounds? currentBounds)
                && currentBounds != null && currentBounds.Contains(targetX, targetY, targetZ))
            {
                return currentPrefab;
            }

            return null;
        }

        /// <summary>Reads one named entry from Quest.PositionData without depending on enum numeric values.</summary>
        private static bool TryGetPositionDataVector(object quest, string dataTypeName, out object? vector)
        {
            vector = null;
            object? positionData = ReflectionAccess.GetMember(quest, "PositionData", "positionData");
            if (!(positionData is IEnumerable entries)) return false;

            foreach (object? entry in entries)
            {
                if (entry == null) continue;
                object? key = ReflectionAccess.GetMember(entry, "Key");
                if (!string.Equals(Convert.ToString(key), dataTypeName, StringComparison.OrdinalIgnoreCase)) continue;
                vector = ReflectionAccess.GetMember(entry, "Value");
                if (vector != null) return true;
            }

            // Use the game's own accessor as a fallback if PositionData is wrapped by a custom dictionary type.
            foreach (MethodInfo method in quest.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (!string.Equals(method.Name, "GetPositionData", StringComparison.OrdinalIgnoreCase)) continue;
                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length != 2 || !parameters[0].ParameterType.IsByRef || !parameters[1].ParameterType.IsEnum)
                    continue;

                try
                {
                    object? dataType = Enum.Parse(parameters[1].ParameterType, dataTypeName, true);
                    Type vectorType = parameters[0].ParameterType.GetElementType()!;
                    object?[] arguments = { Activator.CreateInstance(vectorType), dataType };
                    object? found = method.Invoke(quest, arguments);
                    if (found is bool success && success && arguments[0] != null)
                    {
                        vector = arguments[0];
                        return true;
                    }
                }
                catch { }
            }

            return false;
        }

        /// <summary>Converts a position and size vector into inclusive integer block bounds.</summary>
        private static bool TryBuildBounds(object? position, object? size, out PoiBounds? bounds)
        {
            bounds = null;
            if (!ReflectionAccess.TryReadVector(position, out float minX, out float minY, out float minZ)
                || !ReflectionAccess.TryReadVector(size, out float sizeX, out float sizeY, out float sizeZ))
            {
                return false;
            }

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

        /// <summary>Builds a stable key from exact world bounds so quest and manual leases identify the same POI.</summary>
        private static string BuildPoiKey(PoiBounds bounds)
        {
            return "poi|" + bounds.ToKey();
        }

        /// <summary>Resolves a readable prefab name or builds a coordinate-based fallback name.</summary>
        private static string ReadName(object? location, object? prefabInstance)
        {
            string? name = Convert.ToString(ReflectionAccess.GetMember(location, "Name", "name"));
            if (string.IsNullOrWhiteSpace(name))
                name = Convert.ToString(ReflectionAccess.GetMember(prefabInstance, "name", "Name"));
            return string.IsNullOrWhiteSpace(name) ? "Unknown POI" : name;
        }

        /// <summary>Resolves a readable quest target name when the prefab instance is not currently loaded.</summary>
        private static string ReadQuestPoiName(object quest, PoiBounds bounds)
        {
            object? questClass = ReflectionAccess.GetMember(quest, "QuestClass", "questClass");
            string? name = Convert.ToString(ReflectionAccess.GetMember(questClass, "Name", "name"));
            if (!string.IsNullOrWhiteSpace(name)) return name + " POI";
            return "Quest POI (" + bounds.MinX + ", " + bounds.MinZ + ")";
        }

        /// <summary>Creates integer lookup coordinates for the POI origin and center.</summary>
        private static Vector3iLookup CreateLookup(PoiBounds bounds)
        {
            return new Vector3iLookup(bounds.MinX, bounds.MinY, bounds.MinZ,
                bounds.MinX + (bounds.MaxX - bounds.MinX) / 2,
                bounds.MinY + (bounds.MaxY - bounds.MinY) / 2,
                bounds.MinZ + (bounds.MaxZ - bounds.MinZ) / 2);
        }

        /// <summary>Looks up a prefab using common 7DTD world and prefab-manager methods.</summary>
        private static object? TryLookupPrefab(object world, int x, int y, int z)
        {
            Type? vectorType = ReflectionAccess.FindLoadedType("Vector3i");
            object? vector = CreateVector(vectorType, x, y, z);
            object? result = vector == null ? null : InvokePrefabLookup(world, vector);
            if (result != null) return result;

            Type? unityVectorType = ReflectionAccess.FindLoadedType("UnityEngine.Vector3");
            object? unityVector = CreateVector(unityVectorType, x, y, z);
            if (unityVector != null)
            {
                result = InvokePrefabLookup(world, unityVector);
                if (result != null) return result;
            }

            Type? managerType = ReflectionAccess.FindLoadedType("PrefabManager");
            if (managerType == null) return null;
            object? manager = ReflectionAccess.GetStaticMember(managerType, "Instance", "instance", "Current");
            if (vector != null)
            {
                result = InvokePrefabLookup(manager, vector) ?? InvokeStaticPrefabLookup(managerType, vector);
                if (result != null) return result;
            }
            return unityVector == null ? null
                : InvokePrefabLookup(manager, unityVector) ?? InvokeStaticPrefabLookup(managerType, unityVector);
        }

        private static object? InvokePrefabLookup(object? target, object vector)
        {
            if (target == null) return null;
            string[] names = { "GetPrefabFromWorldPos", "GetPrefabFromWorldPosInside", "GetPrefabAtPosition", "GetPrefabFromPosition", "GetPOIAtPosition" };
            foreach (MethodInfo method in target.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (!names.Contains(method.Name, StringComparer.OrdinalIgnoreCase)) continue;
                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length != 1 || !parameters[0].ParameterType.IsInstanceOfType(vector)) continue;
                try
                {
                    object? value = method.Invoke(target, new[] { vector });
                    if (value != null) return value;
                }
                catch { }
            }
            return null;
        }

        private static object? InvokeStaticPrefabLookup(Type type, object vector)
        {
            string[] names = { "GetPrefabFromWorldPos", "GetPrefabFromWorldPosInside", "GetPrefabAtPosition", "GetPrefabFromPosition", "GetPOIAtPosition" };
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (!names.Contains(method.Name, StringComparer.OrdinalIgnoreCase)) continue;
                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length != 1 || !parameters[0].ParameterType.IsInstanceOfType(vector)) continue;
                try
                {
                    object? value = method.Invoke(null, new[] { vector });
                    if (value != null) return value;
                }
                catch { }
            }
            return null;
        }

        private static object? CreateVector(Type? vectorType, int x, int y, int z)
        {
            if (vectorType == null) return null;
            try
            {
                object vector = Activator.CreateInstance(vectorType)!;
                SetCoordinate(vector, "x", x);
                SetCoordinate(vector, "y", y);
                SetCoordinate(vector, "z", z);
                return vector;
            }
            catch { return null; }
        }

        private static void SetCoordinate(object target, string name, int value)
        {
            Type type = target.GetType();
            FieldInfo? field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.IgnoreCase);
            if (field != null) { field.SetValue(target, Convert.ChangeType(value, field.FieldType)); return; }
            PropertyInfo? property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.IgnoreCase);
            if (property != null && property.CanWrite) property.SetValue(target, Convert.ChangeType(value, property.PropertyType), null);
        }

        private readonly struct Vector3iLookup
        {
            public Vector3iLookup(int minX, int minY, int minZ, int centerX, int centerY, int centerZ)
            {
                MinX = minX;
                MinY = minY;
                MinZ = minZ;
                CenterX = centerX;
                CenterY = centerY;
                CenterZ = centerZ;
            }

            public int MinX { get; }
            public int MinY { get; }
            public int MinZ { get; }
            public int CenterX { get; }
            public int CenterY { get; }
            public int CenterZ { get; }
        }
    }
}
