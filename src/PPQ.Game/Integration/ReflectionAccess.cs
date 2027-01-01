using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace POIProtectionQuest.Integration
{
    /// <summary>Provides defensive reflection helpers for game-version-sensitive fields and methods.</summary>
    internal static class ReflectionAccess
    {
        private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        /// <summary>Reads the first matching field or property without allowing game exceptions to escape.</summary>
        public static object? GetMember(object? instance, params string[] names)
        {
            if (instance == null) return null;
            Type type = instance.GetType();
            foreach (string name in names)
            {
                try
                {
                    PropertyInfo? property = type.GetProperty(name, InstanceFlags | BindingFlags.IgnoreCase);
                    if (property != null && property.GetIndexParameters().Length == 0)
                        return property.GetValue(instance, null);
                }
                catch { }

                try
                {
                    FieldInfo? field = type.GetField(name, InstanceFlags | BindingFlags.IgnoreCase);
                    if (field != null) return field.GetValue(instance);
                }
                catch { }
            }
            return null;
        }

        /// <summary>Reads a static property or field matching one of the supplied names.</summary>
        public static object? GetStaticMember(Type? type, params string[] names)
        {
            if (type == null) return null;
            foreach (string name in names)
            {
                try
                {
                    PropertyInfo? property = type.GetProperty(name, StaticFlags | BindingFlags.IgnoreCase);
                    if (property != null && property.GetIndexParameters().Length == 0)
                        return property.GetValue(null, null);
                }
                catch { }

                try
                {
                    FieldInfo? field = type.GetField(name, StaticFlags | BindingFlags.IgnoreCase);
                    if (field != null) return field.GetValue(null);
                }
                catch { }
            }
            return null;
        }

        /// <summary>Reads a static or instance property/field matching one of the supplied names.</summary>
        public static object? GetMemberByName(object? instance, string name)
        {
            return GetMember(instance, name);
        }

        /// <summary>Converts a reflected value to an integer when possible.</summary>
        public static bool TryInt(object? value, out int result)
        {
            try
            {
                if (value != null)
                {
                    result = Convert.ToInt32(value, CultureInfo.InvariantCulture);
                    return true;
                }
            }
            catch { }
            result = 0;
            return false;
        }

        /// <summary>Converts a reflected value to a floating-point number when possible.</summary>
        public static bool TryFloat(object? value, out float result)
        {
            try
            {
                if (value != null)
                {
                    result = Convert.ToSingle(value, CultureInfo.InvariantCulture);
                    return true;
                }
            }
            catch { }
            result = 0;
            return false;
        }

        /// <summary>Enumerates values from arrays, lists, dictionaries, and other collections.</summary>
        public static IEnumerable<object> Values(object? value)
        {
            if (!(value is IEnumerable enumerable) || value is string) yield break;
            foreach (object? item in enumerable)
            {
                if (item == null) continue;
                if (item is DictionaryEntry entry)
                {
                    if (entry.Value != null) yield return entry.Value;
                    continue;
                }

                PropertyInfo? valueProperty = item.GetType().GetProperty("Value", InstanceFlags);
                if (valueProperty != null && item.GetType().Name.StartsWith("KeyValuePair", StringComparison.Ordinal))
                {
                    object? entryValue = null;
                    try { entryValue = valueProperty.GetValue(item, null); } catch { }
                    if (entryValue != null) yield return entryValue;
                }
                else
                {
                    yield return item;
                }
            }
        }

        /// <summary>Attempts to read x/y/z coordinates from Vector3, Vector3i, or similarly shaped objects.</summary>
        public static bool TryReadVector(object? value, out float x, out float y, out float z)
        {
            x = y = z = 0;
            if (value == null) return false;
            object? xValue = GetMember(value, "x", "X");
            object? yValue = GetMember(value, "y", "Y");
            object? zValue = GetMember(value, "z", "Z");
            return TryFloat(xValue, out x) && TryFloat(yValue, out y) && TryFloat(zValue, out z);
        }

        /// <summary>Finds a vector nested in the supplied arguments, preferring members named like positions.</summary>
        public static bool TryFindPosition(MethodBase? method, object?[]? args, object? instance, out int x, out int y, out int z)
        {
            ParameterInfo[] parameters = method?.GetParameters() ?? Array.Empty<ParameterInfo>();
            if (args != null)
            {
                for (int index = 0; index < args.Length; index++)
                {
                    string parameterName = index < parameters.Length ? parameters[index].Name ?? string.Empty : string.Empty;
                    if (LooksLikePosition(parameterName) && TryFindVector(args[index], 3, out x, out y, out z)) return true;
                }

                for (int index = 0; index < args.Length; index++)
                {
                    if (TryFindVector(args[index], 2, out x, out y, out z)) return true;
                }
            }

            object? position = GetMember(instance, "position", "Position", "blockPosition", "BlockPosition");
            if (TryReadVector(position, out float px, out float py, out float pz))
            {
                x = (int)Math.Floor(px);
                y = (int)Math.Floor(py);
                z = (int)Math.Floor(pz);
                return true;
            }

            x = y = z = 0;
            return false;
        }

        /// <summary>Finds the entity identifier from known player/sender parameter names or nested objects.</summary>
        public static bool TryFindEntityId(MethodBase? method, object?[]? args, out int entityId)
        {
            ParameterInfo[] parameters = method?.GetParameters() ?? Array.Empty<ParameterInfo>();
            if (args != null)
            {
                for (int index = 0; index < args.Length; index++)
                {
                    string parameterName = index < parameters.Length ? parameters[index].Name ?? string.Empty : string.Empty;
                    if (LooksLikeActor(parameterName) && TryEntityId(args[index], out entityId)) return true;
                }

                foreach (object? arg in args)
                {
                    if (arg == null || arg is string || arg.GetType().IsPrimitive || arg.GetType().IsEnum) continue;
                    if (TryEntityId(arg, out entityId)) return true;
                }
            }

            entityId = 0;
            return false;
        }

        /// <summary>Finds a matching prefab-like object inside a quest object graph.</summary>
        public static object? FindPrefabReference(object? root, int maxDepth = 3)
        {
            return FindObject(root, 0, maxDepth, item => item.GetType().Name.IndexOf("PrefabInstance", StringComparison.OrdinalIgnoreCase) >= 0
                || item.GetType().Name.Equals("PrefabInstance", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Searches a quest object graph for a candidate POI/world position.</summary>
        public static bool TryFindQuestPosition(object? root, out int x, out int y, out int z)
        {
            return FindPosition(root, 0, 3, string.Empty, out x, out y, out z);
        }

        /// <summary>Invokes a parameterless method or one-argument method by name without propagating reflection errors.</summary>
        public static object? Invoke(object? instance, string methodName, params object?[] args)
        {
            if (instance == null) return null;
            try
            {
                MethodInfo? method = instance.GetType().GetMethods(InstanceFlags)
                    .FirstOrDefault(candidate => string.Equals(candidate.Name, methodName, StringComparison.OrdinalIgnoreCase)
                        && candidate.GetParameters().Length == args.Length);
                return method?.Invoke(instance, args);
            }
            catch { return null; }
        }

        /// <summary>Finds a matching method on a type and invokes it on the supplied object.</summary>
        public static object? InvokeBest(object? instance, Func<MethodInfo, bool> predicate, params object?[] args)
        {
            if (instance == null) return null;
            try
            {
                MethodInfo? method = instance.GetType().GetMethods(InstanceFlags).FirstOrDefault(predicate);
                return method?.Invoke(instance, args);
            }
            catch { return null; }
        }

        /// <summary>Formats a compact list of field/property names for runtime diagnostics.</summary>
        public static string DescribeMembers(object? instance)
        {
            if (instance == null) return "<null>";
            try
            {
                Type type = instance.GetType();
                IEnumerable<string> fields = type.GetFields(InstanceFlags).Select(field => field.Name + ":" + field.FieldType.Name);
                IEnumerable<string> properties = type.GetProperties(InstanceFlags)
                    .Where(property => property.GetIndexParameters().Length == 0)
                    .Select(property => property.Name + ":" + property.PropertyType.Name);
                return type.FullName + " { " + string.Join(", ", fields.Concat(properties).Take(100)) + " }";
            }
            catch { return instance.GetType().FullName ?? instance.GetType().Name; }
        }

        /// <summary>Finds a static type in the loaded game assemblies by its simple or full name.</summary>
        public static Type? FindLoadedType(string typeName)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    Type? exact = assembly.GetType(typeName, false, true);
                    if (exact != null) return exact;
                    Type? simple = assembly.GetTypes().FirstOrDefault(type => string.Equals(type.Name, typeName, StringComparison.OrdinalIgnoreCase));
                    if (simple != null) return simple;
                }
                catch (ReflectionTypeLoadException exception)
                {
                    Type? loaded = exception.Types.FirstOrDefault(type => type != null && string.Equals(type.Name, typeName, StringComparison.OrdinalIgnoreCase));
                    if (loaded != null) return loaded;
                }
                catch { }
            }
            return null;
        }

        /// <summary>Invokes a boolean relationship method using an entity object or identifier.</summary>
        public static bool TryInvokeRelationship(object? source, object? target, int targetEntityId, params string[] methodNames)
        {
            if (source == null) return false;
            foreach (MethodInfo method in source.GetType().GetMethods(InstanceFlags))
            {
                if (!methodNames.Any(name => string.Equals(name, method.Name, StringComparison.OrdinalIgnoreCase))) continue;
                if (method.ReturnType != typeof(bool) || method.GetParameters().Length != 1) continue;
                ParameterInfo parameter = method.GetParameters()[0];
                object? argument = null;
                if (target != null && parameter.ParameterType.IsInstanceOfType(target))
                {
                    argument = target;
                }
                else if (parameter.ParameterType == typeof(int))
                {
                    argument = targetEntityId;
                }
                else if (parameter.ParameterType == typeof(string))
                {
                    argument = targetEntityId.ToString(CultureInfo.InvariantCulture);
                }
                else if (target != null)
                {
                    string[] identifierNames =
                    {
                        "PrimaryId", "primaryId", "PrimaryID", "primaryID",
                        "PlatformId", "platformId", "UserIdentifier", "userIdentifier",
                        "PlatformUserIdentifier", "platformUserIdentifier", "UserId", "userId"
                    };
                    object? identifier = GetMember(target, identifierNames);
                    if (identifier != null && parameter.ParameterType.IsInstanceOfType(identifier))
                    {
                        argument = identifier;
                    }
                    else
                    {
                        object? persistentData = GetMember(target, "playerData", "PlayerData", "persistentPlayerData", "PersistentPlayerData");
                        identifier = GetMember(persistentData, identifierNames);
                        if (identifier != null && parameter.ParameterType.IsInstanceOfType(identifier))
                            argument = identifier;
                    }
                }
                if (argument == null) continue;
                try { if ((bool)(method.Invoke(source, new[] { argument }) ?? false)) return true; } catch { }
            }
            return false;
        }

        /// <summary>Searches common member collections for a player/entity identifier.</summary>
        public static bool ContainsEntity(object? source, int entityId, int depth = 1)
        {
            if (source == null || depth < 0) return false;
            if (TryEntityId(source, out int directId) && directId == entityId) return true;
            if (depth == 0) return false;
            string[] names = { "PartyMembers", "partyMembers", "Members", "members", "Allies", "allies", "AllyList", "allyList", "Friends", "friends", "TeamMembers", "teamMembers" };
            foreach (string name in names)
            {
                object? collection = GetMember(source, name);
                foreach (object item in Values(collection))
                {
                    if (TryEntityId(item, out int itemId) && itemId == entityId) return true;
                }
            }
            return false;
        }

        private static bool TryEntityId(object? value, out int entityId)
        {
            if (value == null) { entityId = 0; return false; }
            if (TryInt(value, out entityId)) return true;
            object? direct = GetMember(value, "entityId", "EntityId", "_entityId", "playerEntityId", "PlayerEntityId");
            if (TryInt(direct, out entityId)) return true;
            object? clientInfo = GetMember(value, "ClientInfo", "clientInfo", "RemoteClientInfo", "remoteClientInfo");
            if (clientInfo != null && TryInt(GetMember(clientInfo, "entityId", "EntityId"), out entityId)) return true;
            object? sourceEntity = GetMember(value, "SourceEntityId", "sourceEntityId", "EntityId", "entityId", "InstigatorEntityId", "instigatorEntityId");
            if (TryInt(sourceEntity, out entityId)) return true;
            foreach (string methodName in new[] { "GetEntityId", "GetEntityIdOrNull", "GetSourceEntityId" })
            {
                object? methodValue = Invoke(value, methodName);
                if (TryInt(methodValue, out entityId)) return true;
            }
            entityId = 0;
            return false;
        }

        private static bool TryFindVector(object? value, int maxDepth, out int x, out int y, out int z)
        {
            return FindPosition(value, 0, maxDepth, string.Empty, out x, out y, out z);
        }

        private static bool FindPosition(object? value, int depth, int maxDepth, string memberName, out int x, out int y, out int z)
        {
            x = y = z = 0;
            if (value == null || depth > maxDepth || value is string) return false;
            if (TryReadVector(value, out float fx, out float fy, out float fz))
            {
                string typeName = value.GetType().Name;
                if (typeName.IndexOf("Vector", StringComparison.OrdinalIgnoreCase) >= 0
                    || typeName.IndexOf("Position", StringComparison.OrdinalIgnoreCase) >= 0
                    || LooksLikePosition(memberName))
                {
                    x = (int)Math.Floor(fx);
                    y = (int)Math.Floor(fy);
                    z = (int)Math.Floor(fz);
                    return true;
                }
            }

            if (depth == maxDepth) return false;
            Type type = value.GetType();
            foreach (FieldInfo field in type.GetFields(InstanceFlags))
            {
                if (!LooksLikePosition(field.Name) && !LooksLikeQuestContainer(field.Name)) continue;
                object? child = null;
                try { child = field.GetValue(value); } catch { }
                if (FindPosition(child, depth + 1, maxDepth, field.Name, out x, out y, out z)) return true;
            }
            foreach (PropertyInfo property in type.GetProperties(InstanceFlags))
            {
                if (property.GetIndexParameters().Length != 0 || (!LooksLikePosition(property.Name) && !LooksLikeQuestContainer(property.Name))) continue;
                object? child = null;
                try { child = property.GetValue(value, null); } catch { }
                if (FindPosition(child, depth + 1, maxDepth, property.Name, out x, out y, out z)) return true;
            }
            return false;
        }

        private static object? FindObject(object? value, int depth, int maxDepth, Func<object, bool> predicate)
        {
            if (value == null || depth > maxDepth || value is string) return null;
            if (predicate(value)) return value;
            if (depth == maxDepth) return null;
            Type type = value.GetType();
            foreach (FieldInfo field in type.GetFields(InstanceFlags))
            {
                if (!LooksLikeQuestContainer(field.Name) && field.FieldType.IsPrimitive) continue;
                object? child = null;
                try { child = field.GetValue(value); } catch { }
                object? found = FindObject(child, depth + 1, maxDepth, predicate);
                if (found != null) return found;
            }
            foreach (PropertyInfo property in type.GetProperties(InstanceFlags))
            {
                if (property.GetIndexParameters().Length != 0 || (!LooksLikeQuestContainer(property.Name) && property.PropertyType.IsPrimitive)) continue;
                object? child = null;
                try { child = property.GetValue(value, null); } catch { }
                object? found = FindObject(child, depth + 1, maxDepth, predicate);
                if (found != null) return found;
            }
            return null;
        }

        private static bool LooksLikePosition(string name)
        {
            return name.IndexOf("pos", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("location", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("target", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("marker", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("poi", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool LooksLikeActor(string name)
        {
            return name.IndexOf("entity", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("player", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("sender", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("client", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("owner", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool LooksLikeQuestContainer(string name)
        {
            return name.IndexOf("quest", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("poi", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("target", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("location", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("prefab", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("marker", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
