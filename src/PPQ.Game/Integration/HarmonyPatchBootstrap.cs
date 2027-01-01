using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using POIProtectionQuest.Configuration;
using POIProtectionQuest.Runtime;

namespace POIProtectionQuest.Integration
{
    /// <summary>Installs Harmony hooks. Prefers hard targets when types are available at compile time, falls back to dynamic discovery.</summary>
    internal sealed class HarmonyPatchBootstrap
    {
        private readonly Harmony _harmony;
        private readonly PpqConfiguration _configuration;
        private int _installedCount;

        public HarmonyPatchBootstrap(PpqConfiguration configuration)
        {
            _configuration = configuration;
            _harmony = new Harmony("pl.starozytny.poiprotectionquest");
        }

        public int Install()
        {
            TryPatchHardQuestEventManager();

            PatchQuestLifecycle("Quest", "StartQuest");
            PatchQuestLifecycle("Quest", "CloseQuest");
            PatchQuestLifecycle("Quest", "RefreshQuestCompletion");

            MethodInfo? protectionPrefix = typeof(HarmonyInterceptors).GetMethod(
                nameof(HarmonyInterceptors.ProtectionPrefix),
                BindingFlags.Public | BindingFlags.Static);
            if (protectionPrefix == null)
                throw new MissingMethodException(typeof(HarmonyInterceptors).FullName, nameof(HarmonyInterceptors.ProtectionPrefix));

            PatchMethods("GameManager", new[] { "ChangeBlocks" }, protectionPrefix);
            PatchMethods("World", new[] { "SetBlock" }, protectionPrefix);

            // Kontenery
            PatchMethods("TEFeatureStorage", new[] { "OnLockRequestServer" }, protectionPrefix);
            PatchMethods("LootManager", new[] { "LootContainerOpened" }, protectionPrefix);

            // Torby z zombie
            PatchMethods("LootManager", new[] { "LootBagOpened" }, protectionPrefix);
            Log.Out("[PPQ] PatchMethods LootManager.LootBagOpened done");

            // Drzwi, bramy, przyciski
            PatchMethods("TileEntityComposite", new[] { "OnBlockTriggered" }, protectionPrefix);
            Log.Out("[PPQ] PatchMethods TileEntityComposite.OnBlockTriggered done");

            // Niszczenie bloków
            var blockType = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => a.FullName.Contains("Assembly-CSharp"))
                .SelectMany(a => a.GetTypes())
                .FirstOrDefault(t => t.Name == "Block" && t.Namespace == null);

            if (blockType != null)
            {
                var damageMethod = blockType.GetMethod("DamageBlock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (damageMethod != null)
                {
                    _harmony.Patch(damageMethod, prefix: new HarmonyMethod(protectionPrefix));
                    _installedCount++;
                    Log.Out("[PPQ] Patched: Block.DamageBlock");
                }
                else
                {
                    Log.Out("[PPQ] Block.DamageBlock method not found on game Block type");
                }
            }
            else
            {
                Log.Out("[PPQ] Game Block type not found");
            }
            Log.Out("[PPQ] PatchMethods Block.DamageBlock done");

            Log.Out("[PPQ] Installed " + _installedCount + " Harmony patches.");

            Log.Out("[PPQ] Patched methods summary:");
            Log.Out("[PPQ] - TEFeatureStorage.OnLockRequestServer");
            Log.Out("[PPQ] - LootManager.LootContainerOpened");
            Log.Out("[PPQ] - LootManager.LootBagOpened");
            Log.Out("[PPQ] - TileEntityComposite.OnBlockTriggered");
            Log.Out("[PPQ] - Block.DamageBlock");

            return _installedCount;
        }

        /// <summary>Attempts to patch QuestEventManager methods using known signatures when the type is available.</summary>
        private void TryPatchHardQuestEventManager()
        {
            try
            {
                // Prefer direct type if the assembly reference is available at compile time
                var type = Type.GetType("QuestEventManager, Assembly-CSharp") 
                           ?? ReflectionAccess.FindLoadedType("QuestEventManager");
                if (type == null) return;

                // QuestLockPOI – typically (int entityID, Vector3i prefabPos) or similar
                PatchNamedMethods(type, "QuestLockPOI", true);
                PatchNamedMethods(type, "QuestUnlockPOI", false);
            }
            catch (Exception ex)
            {
                Log.Out("[PPQ] Hard QuestEventManager patch failed, falling back: " + ex.Message);
            }
        }

        private void PatchNamedMethods(Type type, string methodName, bool isLock)
        {
            var methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(m => string.Equals(m.Name, methodName, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            var interceptorName = isLock
                ? nameof(HarmonyInterceptors.QuestPoiLockPrefix)
                : nameof(HarmonyInterceptors.QuestPoiUnlockPostfix);
            var interceptor = typeof(HarmonyInterceptors).GetMethod(interceptorName, BindingFlags.Public | BindingFlags.Static);
            if (interceptor == null) return;

            foreach (var method in methods)
            {
                try
                {
                    var patch = new HarmonyMethod(interceptor);
                    if (isLock)
                        _harmony.Patch(method, prefix: patch);
                    else
                        _harmony.Patch(method, postfix: patch);
                    _installedCount++;
                    Log.Out("[PPQ] Patched QuestEventManager." + methodName);
                }
                catch (Exception ex)
                {
                    Log.Out("[PPQ] Could not patch QuestEventManager." + methodName + ": " + ex.Message);
                }
            }
        }

        private void PatchQuestLifecycle(string typeName, string methodName)
        {
            Type? type = ReflectionAccess.FindLoadedType(typeName);
            if (type == null) return;
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(candidate => string.Equals(candidate.Name, methodName, StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    _harmony.Patch(method, postfix: new HarmonyMethod(typeof(HarmonyInterceptors), nameof(HarmonyInterceptors.QuestLifecyclePostfix)));
                    _installedCount++;
                }
                catch (Exception exception)
                {
                    Log.Out("[PPQ] Could not patch " + typeName + "." + methodName + ": " + exception.Message);
                }
            }
        }

        private void PatchMethods(string typeName, IEnumerable<string> methodNames, MethodInfo prefix)
        {
            Type? type = ReflectionAccess.FindLoadedType(typeName);
            if (type == null)
            {
                Log.Out($"[PPQ] Type not found: {typeName}");
                return;
            }

            Log.Out($"[PPQ] Found type: {type.FullName}");

            var methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                              .Where(m => methodNames.Any(name => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)))
                              .ToArray();

            Log.Out($"[PPQ] Methods matching '{string.Join("/", methodNames)}' on {typeName}: {methods.Length}");

            foreach (var method in methods)
            {
                try
                {
                    _harmony.Patch(method, prefix: new HarmonyMethod(prefix));
                    _installedCount++;
                    Log.Out($"[PPQ] Patched: {typeName}.{method.Name}");
                }
                catch (Exception ex)
                {
                    Log.Out($"[PPQ] Failed to patch {typeName}.{method.Name}: {ex.Message}");
                }
            }

            if (methods.Length == 0)
                Log.Out($"[PPQ] No methods found for {typeName}.{string.Join("/", methodNames)}");
        }

        private void PatchDiagnosticMethods(MethodInfo prefix)
        {
            // Exclude high-frequency methods and property getters
            string[] exclude = { "update", "particle", "tick", "render", "draw", "sync", "get_", "set_" };

            string[] typeNames = { "GameManager", "TEFeatureStorage", "TileEntityComposite" };
            string[] keywords = { "Lock", "Unlock", "Open", "Activate", "Loot" };

            foreach (string typeName in typeNames)
            {
                Type? type = ReflectionAccess.FindLoadedType(typeName);
                if (type == null) continue;

                foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    string methodName = method.Name.ToLowerInvariant();

                    // Skip high-frequency methods and property accessors
                    if (exclude.Any(ex => methodName.Contains(ex))) continue;

                    bool matches = keywords.Any(kw => methodName.Contains(kw.ToLowerInvariant()));
                    if (!matches) continue;

                    try
                    {
                        _harmony.Patch(method, prefix: new HarmonyMethod(prefix));
                        _installedCount++;
                        Log.Out($"[PPQ] Diagnostic patch: {typeName}.{method.Name}");
                    }
                    catch { }
                }
            }
        }

    }

    /// <summary>Static Harmony entry points that delegate to the active PPQ runtime.</summary>
    internal static class HarmonyInterceptors
    {

        public static bool ProtectionPrefix(object? __instance, object?[] __args, MethodBase __originalMethod)
        {
            string typeName = __originalMethod?.DeclaringType?.Name ?? "?";
            string methodName = __originalMethod?.Name ?? "?";
            string full = typeName + "." + methodName;

            // Pomijaj spam
            if (methodName.Contains("Update") || methodName.Contains("Tick") || methodName.Contains("Particle")
                || methodName.Contains("Gravity") || methodName.Contains("Transform") || methodName == "Write"
                || methodName == "IsEmpty" || methodName.StartsWith("get_") || methodName.StartsWith("set_"))
            {
                try { return PpqRuntime.ShouldAllow(__originalMethod, __instance, __args); }
                catch { return true; }
            }

            Log.Out($"[PPQ] ALL: {full}");

            bool result;
            try { result = PpqRuntime.ShouldAllow(__originalMethod, __instance, __args); }
            catch (Exception exception)
            {
                Log.Out("[PPQ] Protection prefix failed open: " + exception);
                result = true;
            }

            if (methodName.Contains("ChangeBlocks"))
                Log.Out($"[PPQ] ProtectionPrefix returning: {result}");

            return result;
        }

        public static void QuestPoiLockPrefix(object?[] __args, MethodBase __originalMethod)
        {
            try
            {
                if (!TryReadQuestPoiArguments(__args, __originalMethod, true, out int entityId, out object? prefabPosition))
                {
                    Log.Out("[PPQ] QuestEventManager.QuestLockPOI did not expose the expected entityID/prefabPos arguments.");
                    return;
                }
                PpqRuntime.QuestPoiLocked(entityId, prefabPosition);
            }
            catch (Exception exception)
            {
                Log.Out("[PPQ] QuestEventManager.QuestLockPOI prefix failed: " + exception);
            }
        }

        public static void QuestPoiUnlockPostfix(object?[] __args, MethodBase __originalMethod)
        {
            try
            {
                if (!TryReadQuestPoiArguments(__args, __originalMethod, false, out int entityId, out object? prefabPosition))
                {
                    Log.Out("[PPQ] QuestEventManager.QuestUnlockPOI did not expose the expected entityID/prefabPos arguments.");
                    return;
                }
                PpqRuntime.QuestPoiUnlocked(entityId, prefabPosition);
            }
            catch (Exception exception)
            {
                Log.Out("[PPQ] QuestEventManager.QuestUnlockPOI postfix failed: " + exception);
            }
        }

        private static bool TryReadQuestPoiArguments(object?[]? arguments, MethodBase originalMethod,
            bool isLockMethod, out int entityId, out object? prefabPosition)
        {
            entityId = 0;
            prefabPosition = null;
            if (arguments == null) return false;

            ParameterInfo[] parameters = originalMethod.GetParameters();
            int entityIndex = Array.FindIndex(parameters, parameter =>
                string.Equals(parameter.Name, "entityID", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parameter.Name, "entityId", StringComparison.OrdinalIgnoreCase));
            int positionIndex = Array.FindIndex(parameters, parameter =>
                string.Equals(parameter.Name, "prefabPos", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parameter.Name, "prefabPosition", StringComparison.OrdinalIgnoreCase));

            if (entityIndex < 0) entityIndex = 0;
            if (positionIndex < 0) positionIndex = isLockMethod ? 2 : 1;
            if (entityIndex >= arguments.Length || positionIndex >= arguments.Length
                || !ReflectionAccess.TryInt(arguments[entityIndex], out entityId))
            {
                return false;
            }

            prefabPosition = arguments[positionIndex];
            return prefabPosition != null;
        }

        public static void QuestLifecyclePostfix(object? __instance, MethodBase __originalMethod)
        {
            try { PpqRuntime.EndQuest(__instance); }
            catch (Exception exception) { Log.Out("[PPQ] Quest lifecycle hook failed: " + exception.Message); }
        }
    }

}
