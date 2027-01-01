using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using POIProtectionQuest.Core;

namespace POIProtectionQuest.Integration
{
    /// <summary>
    /// Resolves quest POI position data to one concrete world prefab instance and stable bounds.
    /// Prefers public game API (PrefabInstance fields, DynamicPrefabDecorator methods) over reflection.
    /// Reflection remains only as a narrow fallback for version variance.
    /// </summary>
    internal static class PoiResolver
    {
        /// <summary>Creates a stable POI identity from a prefab instance when its world bounds are available.</summary>
        public static bool TryDescribePrefab(object? prefabInstance, out string poiKey, out string poiName, out PoiBounds? bounds)
        {
            poiKey = string.Empty;
            poiName = string.Empty;
            bounds = null;
            if (prefabInstance == null) return false;

            // Prefer public PrefabInstance fields (confirmed in 7DTD 3.5.0 Assembly-CSharp.dll).
            object? position = GetPublicMember(prefabInstance, "boundingBoxPosition");
            object? size = GetPublicMember(prefabInstance, "boundingBoxSize");
            if (position == null || size == null)
            {
                position = ReflectionAccess.GetMember(prefabInstance, "boundingBoxPosition", "BoundingBoxPosition");
                size = ReflectionAccess.GetMember(prefabInstance, "boundingBoxSize", "BoundingBoxSize");
            }

            if (!TryBuildBounds(position, size, out bounds) || bounds == null)
                return false;

            poiName = ReadName(prefabInstance);
            poiKey = BuildPoiKey(bounds);
            return true;
        }

        /// <summary>Checks that a prefab definition is eligible for trader-style quest assignment.</summary>
        public static bool IsQuestPoi(object? prefabInstance)
        {
            if (prefabInstance == null) return false;
            object? prefabDefinition = GetPublicMember(prefabInstance, "prefab")
                ?? ReflectionAccess.GetMember(prefabInstance, "prefab", "Prefab");
            if (prefabDefinition == null) return false;

            // Prefab.HasQuestTag() and Prefab.DifficultyTier are public in 3.5.0.
            object? hasQuestTag = InvokePublic(prefabDefinition, "HasQuestTag")
                ?? ReflectionAccess.Invoke(prefabDefinition, "HasQuestTag");
            object? difficultyTier = GetPublicMember(prefabDefinition, "DifficultyTier")
                ?? ReflectionAccess.GetMember(prefabDefinition, "DifficultyTier", "difficultyTier");

            return bool.TryParse(Convert.ToString(hasQuestTag), out bool tagged) && tagged
                && TryInt(difficultyTier, out int tier) && tier > 0;
        }

        /// <summary>
        /// Resolves the exact POI target stored by the game in Quest.PositionData.
        /// POIPosition and POISize are authoritative quest metadata.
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
            prefabInstance = TryLookupPrefabPublic(world, lookup.MinX, lookup.MinZ)
                ?? TryLookupPrefabPublic(world, lookup.CenterX, lookup.CenterZ)
                ?? TryLookupPrefab(world, lookup.MinX, lookup.MinY, lookup.MinZ)
                ?? TryLookupPrefab(world, lookup.CenterX, lookup.CenterY, lookup.CenterZ);

            if (prefabInstance == null)
            {
                object? currentPrefab = GetPublicMember(player, "prefab")
                    ?? ReflectionAccess.GetMember(player, "prefab", "Prefab");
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
                : ReadName(prefabInstance);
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
            if (!TryReadVector(position, out float x, out float y, out float z))
                return false;

            int blockX = (int)Math.Floor(x);
            int blockZ = (int)Math.Floor(z);

            // Preferred path: GameManager.Instance.GetDynamicPrefabDecorator().GetPrefabFromWorldPos(x, z)
            object? decorator = GetDynamicPrefabDecorator();
            if (decorator != null)
            {
                prefabInstance = InvokePublic(decorator, "GetPrefabFromWorldPos", blockX, blockZ)
                    ?? InvokePublic(decorator, "GetPrefabFromWorldPosInside", blockX, blockZ);
            }

            if (prefabInstance == null && world != null)
                prefabInstance = TryLookupPrefabPublic(world, blockX, blockZ)
                    ?? TryLookupPrefab(world, blockX, (int)Math.Floor(y), blockZ);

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
            if (prefabInstance == null) return false;
            object? lockInstance = GetPublicMember(prefabInstance, "lockInstance")
                ?? ReflectionAccess.GetMember(prefabInstance, "lockInstance", "LockInstance");
            if (lockInstance == null) return false;

            // QuestLockInstance.IsLocked and LockedByEntities are public.
            object? isLockedValue = GetPublicMember(lockInstance, "IsLocked")
                ?? ReflectionAccess.GetMember(lockInstance, "IsLocked", "isLocked");
            bool isLocked = isLockedValue is bool value && value;

            object? lockedByEntities = GetPublicMember(lockInstance, "LockedByEntities")
                ?? ReflectionAccess.GetMember(lockInstance, "LockedByEntities", "lockedByEntities");
            return isLocked || (lockedByEntities is IEnumerable e && e.Cast<object?>().Any(item => item != null));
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
                && TryReadVector(poiPosition, out float px, out float py, out float pz))
            {
                targetX = (int)Math.Floor(px);
                targetY = (int)Math.Floor(py);
                targetZ = (int)Math.Floor(pz);
                object? found = TryLookupPrefabPublic(world, targetX, targetZ)
                    ?? TryLookupPrefab(world, targetX, targetY, targetZ);
                if (found != null) return found;
            }
            else if (!ReflectionAccess.TryFindQuestPosition(quest, out targetX, out targetY, out targetZ))
            {
                return null;
            }

            object? prefab = TryLookupPrefabPublic(world, targetX, targetZ)
                ?? TryLookupPrefab(world, targetX, targetY, targetZ);
            if (prefab != null) return prefab;

            object? currentPrefab = GetPublicMember(player, "prefab")
                ?? ReflectionAccess.GetMember(player, "prefab", "Prefab");
            if (TryDescribePrefab(currentPrefab, out _, out _, out PoiBounds? currentBounds)
                && currentBounds != null && currentBounds.Contains(targetX, targetY, targetZ))
            {
                return currentPrefab;
            }

            return null;
        }

        // ---------- Public API helpers (no reflection) ----------

        private static object? GetDynamicPrefabDecorator()
        {
            try
            {
                // GameManager.Instance.GetDynamicPrefabDecorator() is public.
                Type? gmType = ReflectionAccess.FindLoadedType("GameManager");
                if (gmType == null) return null;
                object? instance = gmType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                    ?? gmType.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                if (instance == null) return null;
                return instance.GetType().GetMethod("GetDynamicPrefabDecorator", BindingFlags.Public | BindingFlags.Instance)
                    ?.Invoke(instance, null);
            }
            catch { return null; }
        }

        private static object? TryLookupPrefabPublic(object worldOrDecorator, int x, int z)
        {
            try
            {
                MethodInfo? method = worldOrDecorator.GetType().GetMethod("GetPrefabFromWorldPos",
                    BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(int) }, null);
                if (method != null) return method.Invoke(worldOrDecorator, new object[] { x, z });

                method = worldOrDecorator.GetType().GetMethod("GetPrefabFromWorldPosInside",
                    BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(int) }, null);
                if (method != null) return method.Invoke(worldOrDecorator, new object[] { x, z });
            }
            catch { }
            return null;
        }

        private static object? GetPublicMember(object? instance, string name)
        {
            if (instance == null) return null;
            try
            {
                Type t = instance.GetType();
                PropertyInfo? p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(instance);
                FieldInfo? f = t.GetField(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (f != null) return f.GetValue(instance);
            }
            catch { }
            return null;
        }

        private static object? InvokePublic(object? instance, string methodName, params object?[] args)
        {
            if (instance == null) return null;
            try
            {
                MethodInfo? m = instance.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(candidate => string.Equals(candidate.Name, methodName, StringComparison.OrdinalIgnoreCase)
                        && candidate.GetParameters().Length == args.Length);
                return m?.Invoke(instance, args);
            }
            catch { return null; }
        }

        // ---------- Shared helpers (kept from previous version, reduced reflection) ----------

        private static bool TryGetPositionDataVector(object quest, string dataTypeName, out object? vector)
        {
            vector = null;
            // Quest.PositionData is a public Dictionary<PositionDataTypes, Vector3> in 3.5.0.
            object? positionData = GetPublicMember(quest, "PositionData")
                ?? ReflectionAccess.GetMember(quest, "PositionData", "positionData");
            if (positionData is IEnumerable entries)
            {
                foreach (object? entry in entries)
                {
                    if (entry == null) continue;
                    object? key = GetPublicMember(entry, "Key") ?? ReflectionAccess.GetMember(entry, "Key");
                    if (!string.Equals(Convert.ToString(key), dataTypeName, StringComparison.OrdinalIgnoreCase)) continue;
                    vector = GetPublicMember(entry, "Value") ?? ReflectionAccess.GetMember(entry, "Value");
                    if (vector != null) return true;
                }
            }

            // Fallback to GetPositionData method if present.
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

        private static bool TryBuildBounds(object? position, object? size, out PoiBounds? bounds)
        {
            bounds = null;
            if (!TryReadVector(position, out float minX, out float minY, out float minZ)
                || !TryReadVector(size, out float sizeX, out float sizeY, out float sizeZ))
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

        private static bool TryReadVector(object? value, out float x, out float y, out float z)
        {
            x = y = z = 0;
            if (value == null) return false;
            // Vector3i / Vector3 public x/y/z fields.
            object? xv = GetPublicMember(value, "x") ?? ReflectionAccess.GetMember(value, "x", "X");
            object? yv = GetPublicMember(value, "y") ?? ReflectionAccess.GetMember(value, "y", "Y");
            object? zv = GetPublicMember(value, "z") ?? ReflectionAccess.GetMember(value, "z", "Z");
            return TryFloat(xv, out x) && TryFloat(yv, out y) && TryFloat(zv, out z);
        }

        private static bool TryInt(object? value, out int result)
        {
            try { if (value != null) { result = Convert.ToInt32(value); return true; } } catch { }
            result = 0; return false;
        }

        private static bool TryFloat(object? value, out float result)
        {
            try { if (value != null) { result = Convert.ToSingle(value); return true; } } catch { }
            result = 0; return false;
        }

        private static string BuildPoiKey(PoiBounds bounds) => "poi|" + bounds.ToKey();

        private static string ReadName(object? prefabInstance)
        {
            if (prefabInstance == null) return "Unknown POI";
            string? name = Convert.ToString(GetPublicMember(prefabInstance, "name")
                ?? ReflectionAccess.GetMember(prefabInstance, "name", "Name"));
            if (!string.IsNullOrWhiteSpace(name)) return name;

            object? location = GetPublicMember(prefabInstance, "location")
                ?? ReflectionAccess.GetMember(prefabInstance, "location", "Location");
            name = Convert.ToString(GetPublicMember(location, "Name") ?? ReflectionAccess.GetMember(location, "Name", "name"));
            return string.IsNullOrWhiteSpace(name) ? "Unknown POI" : name;
        }

        private static string ReadQuestPoiName(object quest, PoiBounds bounds)
        {
            object? questClass = GetPublicMember(quest, "QuestClass")
                ?? ReflectionAccess.GetMember(quest, "QuestClass", "questClass");
            string? name = Convert.ToString(GetPublicMember(questClass, "Name")
                ?? ReflectionAccess.GetMember(questClass, "Name", "name"));
            if (!string.IsNullOrWhiteSpace(name)) return name + " POI";
            return "Quest POI (" + bounds.MinX + ", " + bounds.MinZ + ")";
        }

        private static Vector3iLookup CreateLookup(PoiBounds bounds)
        {
            return new Vector3iLookup(bounds.MinX, bounds.MinY, bounds.MinZ,
                bounds.MinX + (bounds.MaxX - bounds.MinX) / 2,
                bounds.MinY + (bounds.MaxY - bounds.MinY) / 2,
                bounds.MinZ + (bounds.MaxZ - bounds.MinZ) / 2);
        }

        // Legacy reflective lookup retained as last-resort fallback.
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
            return null;
        }

        private static object? InvokePrefabLookup(object? target, object vector)
        {
            if (target == null) return null;
            string[] names = { "GetPrefabFromWorldPos", "GetPrefabFromWorldPosInside", "GetPrefabAtPosition" };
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
                MinX = minX; MinY = minY; MinZ = minZ;
                CenterX = centerX; CenterY = centerY; CenterZ = centerZ;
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
