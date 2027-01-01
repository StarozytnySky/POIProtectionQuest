using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using POIProtectionQuest.Configuration;
using POIProtectionQuest.Runtime;

namespace POIProtectionQuest.Integration
{
    /// <summary>Installs version-tolerant Harmony hooks without letting one missing method disable all other hooks.</summary>
    internal sealed class HarmonyPatchBootstrap
    {
        private readonly Harmony _harmony;
        private readonly PpqConfiguration _configuration;
        private int _installedCount;

        /// <summary>Initializes the Harmony patch bootstrap.</summary>
        public HarmonyPatchBootstrap(PpqConfiguration configuration)
        {
            _configuration = configuration;
            _harmony = new Harmony("pl.starozytny.poiprotectionquest");
        }

        /// <summary>Installs quest lifecycle, block mutation, and loot interception methods found in the current game build.</summary>
        public int Install()
        {
            PatchQuestEventManager("QuestLockPOI", true);
            PatchQuestEventManager("QuestUnlockPOI", false);
            PatchQuestLifecycle("Quest", "StartQuest");
            PatchQuestLifecycle("Quest", "CloseQuest");
            PatchQuestLifecycle("Quest", "RefreshQuestCompletion");

            // Install all candidate hooks once. Runtime settings decide which operations are enforced,
            // so /ppq reload can safely enable or disable a protection category without repatching.
            MethodInfo? protectionPrefix = typeof(HarmonyInterceptors).GetMethod(
                nameof(HarmonyInterceptors.ProtectionPrefix),
                BindingFlags.Public | BindingFlags.Static);
            if (protectionPrefix == null)
                throw new MissingMethodException(typeof(HarmonyInterceptors).FullName, nameof(HarmonyInterceptors.ProtectionPrefix));

            PatchMethods("Block", new[] { "DamageBlock", "OnBlockActivated" }, protectionPrefix);
            PatchMethods("World", new[] { "SetBlock", "SetBlocksRPC" }, protectionPrefix);
            PatchMethods("WorldBase", new[] { "SetBlockRPC" }, protectionPrefix);
            PatchMethods("GameManager", new[] { "SetBlocksRPC", "DropContentOfLootContainerServer" }, protectionPrefix);
            PatchMethods("LootManager", new[] { "LootContainerOpened" }, protectionPrefix);
            PatchMethods("QuestEventManager", new[] { "OpenedContainer" }, protectionPrefix);
            PatchMethods("XUiC_LootWindowGroup", new[] { "OpenLooting" }, protectionPrefix);

            Log.Out("[PPQ] Installed " + _installedCount + " Harmony patches.");
            return _installedCount;
        }

        /// <summary>Patches one QuestEventManager method that starts or ends the vanilla POI quest lock.</summary>
        /// <param name="methodName">The exact game method name.</param>
        /// <param name="isLockMethod">True for QuestLockPOI; false for QuestUnlockPOI.</param>
        private void PatchQuestEventManager(string methodName, bool isLockMethod)
        {
            Type? type = ReflectionAccess.FindLoadedType("QuestEventManager");
            if (type == null)
            {
                if (_configuration.LogMissingHarmonyTargets)
                    Log.Out("[PPQ] Harmony target type not found: QuestEventManager");
                return;
            }

            string interceptorName = isLockMethod
                ? nameof(HarmonyInterceptors.QuestPoiLockPrefix)
                : nameof(HarmonyInterceptors.QuestPoiUnlockPostfix);
            MethodInfo? interceptor = typeof(HarmonyInterceptors).GetMethod(
                interceptorName, BindingFlags.Public | BindingFlags.Static);
            if (interceptor == null)
                throw new MissingMethodException(typeof(HarmonyInterceptors).FullName, interceptorName);

            MethodInfo[] methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(candidate => string.Equals(candidate.Name, methodName, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (methods.Length == 0)
            {
                if (_configuration.LogMissingHarmonyTargets)
                    Log.Out("[PPQ] Harmony method not found: QuestEventManager." + methodName);
                return;
            }

            foreach (MethodInfo method in methods)
            {
                try
                {
                    HarmonyMethod patch = new HarmonyMethod(interceptor);
                    if (isLockMethod)
                        _harmony.Patch(method, prefix: patch);
                    else
                        _harmony.Patch(method, postfix: patch);
                    _installedCount++;
                    Log.Out("[PPQ] Patched QuestEventManager." + methodName + " for server quest POI lifecycle.");
                }
                catch (Exception exception)
                {
                    Log.Out("[PPQ] Could not patch QuestEventManager." + methodName + ": " + exception.Message);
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
    }

    /// <summary>Static Harmony entry points that delegate to the active PPQ runtime.</summary>
    internal static class HarmonyInterceptors
    {
        /// <summary>Blocks unauthorized server-side interactions with protected POIs.</summary>
        public static bool ProtectionPrefix(object? __instance, object?[] __args, MethodBase __originalMethod)
        {
            try { return PpqRuntime.ShouldAllow(__originalMethod, __instance, __args); }
            catch (Exception exception)
            {
                Log.Out("[PPQ] Protection prefix failed open: " + exception);
                return true;
            }
        }

        /// <summary>Starts PPQ protection when the server begins locking a POI for a quest.</summary>
        /// <param name="__args">The original QuestEventManager method arguments.</param>
        /// <param name="__originalMethod">The original game method.</param>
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

        /// <summary>Starts the post-quest grace period when the server unlocks a quest POI.</summary>
        /// <param name="__args">The original QuestEventManager method arguments.</param>
        /// <param name="__originalMethod">The original game method.</param>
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

        /// <summary>Extracts the owner entity and POI position from a QuestEventManager call.</summary>
        /// <param name="arguments">The original method arguments.</param>
        /// <param name="originalMethod">The original game method and parameter names.</param>
        /// <param name="isLockMethod">True when reading QuestLockPOI arguments.</param>
        /// <param name="entityId">Receives the quest owner entity identifier.</param>
        /// <param name="prefabPosition">Receives the target prefab position.</param>
        /// <returns>True when both required arguments were found.</returns>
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

        /// <summary>Starts the completion grace period after a quest lifecycle method returns.</summary>
        public static void QuestLifecyclePostfix(object? __instance, MethodBase __originalMethod)
        {
            try { PpqRuntime.EndQuest(__instance); }
            catch (Exception exception) { Log.Out("[PPQ] Quest lifecycle hook failed: " + exception.Message); }
        }
    }
}
