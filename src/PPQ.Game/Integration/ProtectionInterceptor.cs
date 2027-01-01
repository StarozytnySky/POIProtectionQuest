using System;
using System.Collections.Generic;
using System.Reflection;
using POIProtectionQuest.Configuration;
using POIProtectionQuest.Core;
using POIProtectionQuest.Runtime;

namespace POIProtectionQuest.Integration
{
    /// <summary>Routes server-side block and loot attempts through the PPQ lease/access rules.</summary>
    internal sealed class ProtectionInterceptor
    {
        private readonly PoiLeaseManager _leases;
        private readonly AccessResolver _access;
        private readonly PpqConfiguration _configuration;
        private readonly Dictionary<string, DateTime> _lastDeniedNotice = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private readonly HashSet<string> _loggedUnresolved = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Initializes the protection interceptor.</summary>
        public ProtectionInterceptor(PoiLeaseManager leases, AccessResolver access, PpqConfiguration configuration)
        {
            _leases = leases;
            _access = access;
            _configuration = configuration;
        }

        /// <summary>Returns false only when a non-authorized player action targets a protected POI.</summary>
        public bool ShouldAllow(MethodBase? originalMethod, object? instance, object?[]? args)
        {
            if (!_configuration.Enabled || !IsServer()) return true;
            string methodName = originalMethod?.DeclaringType?.Name + "." + originalMethod?.Name;
            if (!IsRelevantMethod(methodName)) return true;

            bool hasPosition = ReflectionAccess.TryFindPosition(originalMethod, args, instance, out int x, out int y, out int z);
            if (!hasPosition)
            {
                LogUnresolved(originalMethod, false, false);
                return true;
            }

            DateTime nowUtc = DateTime.UtcNow;
            if (!_leases.TryFindAt(x, y, z, nowUtc, out PoiLeaseSnapshot? lease) || lease == null)
                return true;

            bool hasActor = ReflectionAccess.TryFindEntityId(originalMethod, args, out int actorEntityId);
            if (!hasActor)
            {
                LogUnresolved(originalMethod, true, false);
                return !_configuration.DenyUnresolvedPlayerRequests;
            }

            object? world = GameManager.Instance?.World;
            if (world == null) return true;
            if (_access.IsAllowed(actorEntityId, lease, world)) return true;

            NotifyDenied(actorEntityId, lease, nowUtc);
            return false;
        }

        private void LogUnresolved(MethodBase? method, bool hasPosition, bool hasActor)
        {
            if (!_configuration.LogUnresolvedProtectionContext) return;
            string key = (method?.DeclaringType?.FullName ?? "?") + "." + (method?.Name ?? "?");
            if (!_loggedUnresolved.Add(key)) return;

            ParameterInfo[] parameters = method?.GetParameters() ?? Array.Empty<ParameterInfo>();
            string signature = string.Join(", ", Array.ConvertAll(parameters, parameter => parameter.Name + ":" + parameter.ParameterType.Name));
            Log.Out("[PPQ] Protection hook context unresolved for " + key + "(" + signature + "). "
                + "PositionFound=" + hasPosition + ", ActorFound=" + hasActor + ". "
                + "This call follows DenyUnresolvedPlayerRequests=" + _configuration.DenyUnresolvedPlayerRequests + ".");
        }

        private void NotifyDenied(int entityId, PoiLeaseSnapshot lease, DateTime nowUtc)
        {
            string key = entityId + "|" + lease.PoiKey;
            if (_lastDeniedNotice.TryGetValue(key, out DateTime last)
                && nowUtc - last < TimeSpan.FromSeconds(5)) return;

            _lastDeniedNotice[key] = nowUtc;
            PpqRuntime.SendPrivateMessage(entityId,
                "[FFB45E]POI Protection[-] This POI is reserved by another player's active quest.");
        }

        private bool IsRelevantMethod(string methodName)
        {
            if (methodName.IndexOf("DamageBlock", StringComparison.OrdinalIgnoreCase) >= 0)
                return _configuration.ProtectBlockDamage;
            if (methodName.IndexOf("LootContainerOpened", StringComparison.OrdinalIgnoreCase) >= 0
                || methodName.IndexOf("DropContentOfLootContainerServer", StringComparison.OrdinalIgnoreCase) >= 0
                || methodName.IndexOf("OpenedContainer", StringComparison.OrdinalIgnoreCase) >= 0
                || methodName.IndexOf("OpenLooting", StringComparison.OrdinalIgnoreCase) >= 0)
                return _configuration.ProtectLootContainers;
            if (methodName.IndexOf("OnBlockActivated", StringComparison.OrdinalIgnoreCase) >= 0)
                return _configuration.ProtectBlockActivation;
            if (methodName.IndexOf("SetBlock", StringComparison.OrdinalIgnoreCase) >= 0
                || methodName.IndexOf("SetBlocks", StringComparison.OrdinalIgnoreCase) >= 0)
                return _configuration.ProtectBlockDamage;
            return false;
        }

        private static bool IsServer()
        {
            try { return ConnectionManager.Instance != null && ConnectionManager.Instance.IsServer; }
            catch { return false; }
        }
    }
}
