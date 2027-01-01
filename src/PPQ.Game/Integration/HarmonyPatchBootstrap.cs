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

        string[] methodNames = { "OnBlockDamaged", "OnBlockActivated", "OnBlockTriggered", "LootBagOpened", "DamageBlock" };

            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            foreach (var asm in assemblies)
            {
                if (!asm.FullName.Contains("Assembly-CSharp")) continue;

                foreach (var type in asm.GetTypes())
                {
                    foreach (var methodName in methodNames)
                    {
                        var methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                                          .Where(m => m.Name == methodName)
                                          .ToArray();

                        foreach (var m in methods)
                        {
                            var parms = string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name));
                            Log.Out($"[PPQ] FOUND: {type.Name}.{methodName}({parms})");
                        }
                    }
                }
            }

            TryPatchHardQuestEventManager();

            PatchQuestLifecycle("Quest", "StartQuest");
            PatchQuestLifecycle("Quest", "CloseQuest");
            PatchQuestLifecycle("Quest", "RefreshQuestCompletion");

            MethodInfo? protectionPrefix = typeof(HarmonyInterceptors).GetMethod(
                nameof(HarmonyInterceptors.ProtectionPrefix),
                BindingFlags.Public | BindingFlags.Static);
            if (protectionPrefix == null)
                throw new MissingMethodException(typeof(HarmonyInterceptors).FullName, nameof(HarmonyInterceptors.ProtectionPrefix));

            PatchDiagnosticTargeted(protectionPrefix);
            PatchBroadDiagnostic(protectionPrefix);

            PatchMethods("GameManager", new[] { "SetBlocksRPC", "DropContentOfLootContainerServer" }, protectionPrefix);
            PatchMethods("LootManager", new[] { "LootContainerOpened" }, protectionPrefix);
            PatchMethods("QuestEventManager", new[] { "OpenedContainer" }, protectionPrefix);
            PatchMethods("XUiC_LootWindowGroup", new[] { "OpenLooting" }, protectionPrefix);
            PatchMethods("TEFeatureStorage", new[] { "OnLockRequestServer" }, protectionPrefix);

            // Torby z zombie
            PatchMethods("LootManager", new[] { "LootBagOpened" }, protectionPrefix);

            // Drzwi, bramy, przyciski
            PatchMethods("TileEntityComposite", new[] { "OnBlockTriggered" }, protectionPrefix);

            // Diagnostic patches - find the real container open method
            PatchDiagnosticMethods(protectionPrefix);

            Log.Out("[PPQ] Installed " + _installedCount + " Harmony patches.");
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
                if (_configuration.LogMissingHarmonyTargets)
                    Log.Out("[PPQ] Harmony target type not found: " + typeName);
                return;
            }

            foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(candidate => methodNames.Any(name => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))))
            {
                try
                {
                    _harmony.Patch(method, prefix: new HarmonyMethod(prefix));
                    _installedCount++;
                }
                catch (Exception exception)
                {
                    Log.Out("[PPQ] Could not patch " + typeName + "." + method.Name + "("
                        + string.Join(", ", method.GetParameters().Select(parameter => parameter.ParameterType.Name))
                        + "): " + exception.Message);
                }
            }

            bool found = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Any(candidate => methodNames.Any(name => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase)));
            if (!found && _configuration.LogMissingHarmonyTargets)
                Log.Out("[PPQ] Harmony method not found: " + typeName + "." + string.Join("/", methodNames));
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

private void PatchBroadDiagnostic(MethodInfo protectionPrefix)
{
    Log.Out("[PPQ] Starting broad diagnostic (spam types excluded)");

    string[] types = {
        "ItemActionAttack", "ItemActionMelee", "ItemActionRanged",
        "ItemActionDynamic", "ItemActionDynamicMelee",
        "Block",
        "EntityLootContainer", "LootManager",
        "TEFeatureStorage"
    };

    foreach (var typeName in types)
    {
        var type = ReflectionAccess.FindLoadedType(typeName);
        if (type == null)
        {
            Log.Out($"[PPQ] Broad: type {typeName} not found");
            continue;
        }

        int patched = 0;
        var methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

        foreach (var method in methods)
        {
            if (method.IsSpecialName || method.Name.StartsWith("get_") || method.Name.StartsWith("set_"))
                continue;

            if (method.Name.Contains("Update") || method.Name.Contains("Tick") || method.Name.Contains("Particle")
                || method.Name.Contains("Gravity") || method.Name.Contains("Transform") || method.Name == "Write")
                continue;

            try
            {
                _harmony.Patch(method, prefix: new HarmonyMethod(protectionPrefix));
                patched++;
            }
            catch { }
        }

        Log.Out($"[PPQ] Broad: {typeName} — patched {patched} methods");
    }
}

        private void PatchDiagnosticTargeted(MethodInfo protectionPrefix)
        {
            // Most likely for tools/weapons hitting blocks
            TryPatchAndLog("ItemActionAttack", "Hit", protectionPrefix);
            TryPatchAndLog("ItemActionMelee", "Hit", protectionPrefix);
            TryPatchAndLog("ItemActionRanged", "Hit", protectionPrefix);

            // Block damage (Adamant uses these)
            TryPatchAndLog("Block", "DamageBlock", protectionPrefix);
            TryPatchAndLog("Block", "OnBlockDamaged", protectionPrefix);

            // World / GameManager block changes
            TryPatchAndLog("World", "SetBlock", protectionPrefix);
            TryPatchAndLog("World", "SetBlocksRPC", protectionPrefix);
            TryPatchAndLog("GameManager", "ChangeBlocks", protectionPrefix);
            TryPatchAndLog("GameManager", "SetBlocksRPC", protectionPrefix);

            // Loot bags / dropped containers
            TryPatchAndLog("EntityLootContainer", "OnEntityActivate", protectionPrefix);
            TryPatchAndLog("EntityItem", "OnEntityActivate", protectionPrefix);
            TryPatchAndLog("LootManager", "LootContainerOpened", protectionPrefix);
            TryPatchAndLog("GameManager", "DropContentOfLootContainerServer", protectionPrefix);
        }

        private void TryPatchAndLog(string typeName, string methodName, MethodInfo prefix)
        {
            var type = ReflectionAccess.FindLoadedType(typeName);
            if (type == null)
            {
                Log.Out($"[PPQ] Diagnostic: type {typeName} not found");
                return;
            }

            var methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                              .Where(m => m.Name == methodName)
                              .ToArray();

            if (methods.Length == 0)
            {
                Log.Out($"[PPQ] Diagnostic: {typeName}.{methodName} not found");
                return;
            }

            foreach (var method in methods)
            {
                try
                {
                    _harmony.Patch(method, prefix: new HarmonyMethod(prefix));
                    Log.Out($"[PPQ] Diagnostic PATCHED: {typeName}.{methodName}");
                }
                catch (Exception ex)
                {
                    Log.Out($"[PPQ] Diagnostic FAILED to patch {typeName}.{methodName}: {ex.Message}");
                }
            }
        }


    }

    /// <summary>Static Harmony entry points that delegate to the active PPQ runtime.</summary>
    internal static class HarmonyInterceptors
    {
        public static bool ProtectionPrefix(object? __instance, object?[] __args, MethodBase __originalMethod)
        {

        string methodName = __originalMethod?.Name ?? "";

            // Ignoruj metody, które spamią
            if (methodName.Contains("Gravity") || methodName.Contains("Transform") || methodName == "Write"
                || methodName.Contains("Update") || methodName.Contains("Tick") || methodName.Contains("Particle"))
                return true; // przepuść bez logowania

            string fullName = __originalMethod?.DeclaringType?.Name + "." + methodName;
            Log.Out($"[PPQ] CALL: {fullName}");

            try
            {
                bool allow = PpqRuntime.ShouldAllow(__originalMethod, __instance, __args);
                if (!allow)
                    Log.Out($"[PPQ] BLOCKED: {__originalMethod?.DeclaringType?.Name}.{__originalMethod?.Name}");
                return allow;
            }
            catch (Exception exception)
            {
                Log.Out("[PPQ] Protection prefix failed open: " + exception);
                return true;
            }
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
