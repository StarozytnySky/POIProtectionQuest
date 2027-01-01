using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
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

        public ProtectionInterceptor(PoiLeaseManager leases, AccessResolver access, PpqConfiguration configuration)
        {
            _leases = leases;
            _access = access;
            _configuration = configuration;
        }

        public bool ShouldAllow(MethodBase? originalMethod, object? instance, object?[]? args)
        {
            if (!_configuration.Enabled || !IsServer()) return true;
            string methodName = originalMethod?.DeclaringType?.Name + "." + originalMethod?.Name;
            if (!IsRelevantMethod(methodName)) return true;


            if (originalMethod?.Name == "ChangeBlocks")
            {
                Log.Out($"[PPQ] ChangeBlocks check: declaringType={originalMethod.DeclaringType?.Name}");
            }

            // GameManager.ChangeBlocks — niszczenie, drzwi, bramy
            if (originalMethod?.Name == "ChangeBlocks" && originalMethod.DeclaringType?.Name == "GameManager")
            {
                Log.Out("[PPQ] ChangeBlocks handler entered");
                bool extracted = TryExtractChangeBlocks(args, out int x, out int y, out int z, out int actorId);
                Log.Out($"[PPQ] ChangeBlocks extract: success={extracted}, pos=({x},{y},{z}), actor={actorId}");
                if (extracted)
                    return Evaluate(x, y, z, actorId);
            }

            // Special case: TEFeatureStorage.OnLockRequestServer
            if (originalMethod?.Name == "OnLockRequestServer" && originalMethod.DeclaringType?.Name == "TEFeatureStorage")
            {
                bool extracted = TryExtractOnLockRequest(instance, args, out int x, out int y, out int z, out int actorId);
                Log.Out($"[PPQ] OnLockRequestServer extract: success={extracted}, pos=({x},{y},{z}), actor={actorId}");
                if (extracted)
                    return Evaluate(x, y, z, actorId);
            }

            // LootManager.LootBagOpened (torby z zombie)
            if (originalMethod?.Name == "LootBagOpened" && originalMethod.DeclaringType?.Name == "LootManager")
            {
                bool extracted = TryExtractLootBag(args, out int x, out int y, out int z, out int actorId);
                Log.Out($"[PPQ] LootBagOpened extract: success={extracted}, pos=({x},{y},{z}), actor={actorId}");
                if (extracted)
                    return Evaluate(x, y, z, actorId);
            }

            // TileEntityComposite.OnBlockTriggered (drzwi, bramy, przyciski)
            if (originalMethod?.Name == "OnBlockTriggered" && originalMethod.DeclaringType?.Name == "TileEntityComposite")
            {
                bool extracted = TryExtractBlockTriggered(instance, args, out int x, out int y, out int z, out int actorId);
                Log.Out($"[PPQ] OnBlockTriggered extract: success={extracted}, pos=({x},{y},{z}), actor={actorId}");
                if (extracted)
                    return Evaluate(x, y, z, actorId);
            }

            // Block.DamageBlock — niszczenie
            if (originalMethod?.Name == "DamageBlock" && originalMethod.DeclaringType?.Name == "Block")
            {
                bool extracted = TryExtractDamageBlock(args, out int x, out int y, out int z, out int actorId);
                Log.Out($"[PPQ] DamageBlock extract: success={extracted}, pos=({x},{y},{z}), actor={actorId}");
                if (extracted)
                    return Evaluate(x, y, z, actorId);
            }

            // Prefer typed extraction when possible
            if (TryExtractTyped(originalMethod, args, instance, out int x2, out int y2, out int z2, out int actorEntityId))
            {
                Log.Out($"[PPQ] TryExtractTyped: pos=({x2},{y2},{z2}), actor={actorEntityId}");
                return Evaluate(x2, y2, z2, actorEntityId);
            }

            // Fallback to reflection helpers
            bool hasPosition = ReflectionAccess.TryFindPosition(originalMethod, args, instance, out x2, out y2, out z2);
            if (!hasPosition)
            {
                LogUnresolved(originalMethod, false, false);
                return true;
            }

            bool hasActor = ReflectionAccess.TryFindEntityId(originalMethod, args, out actorEntityId);
            if (!hasActor)
            {
                LogUnresolved(originalMethod, true, false);
                return !_configuration.DenyUnresolvedPlayerRequests;
            }

            Log.Out($"[PPQ] Fallback extract: pos=({x2},{y2},{z2}), actor={actorEntityId}");
            return Evaluate(x2, y2, z2, actorEntityId);
        }

          private bool TryExtractOnLockRequest(object? instance, object?[]? args, out int x, out int y, out int z, out int actorId)
          {
              x = y = z = actorId = 0;
              if (instance == null || args == null) return false;

              // Find entityId in arguments (typically first int)
              foreach (object? arg in args)
              {
                  if (arg is int id && id > 0)
                  {
                      actorId = id;
                      break;
                  }
              }
              if (actorId <= 0) return false;

              // Get position from instance.ToWorldPos()
              var toWorldPos = instance.GetType().GetMethod("ToWorldPos");
              if (toWorldPos == null) return false;

              object? pos = toWorldPos.Invoke(instance, null);
              if (pos == null) return false;

              var posType = pos.GetType();

              // Try property first, then field
              object? xVal = posType.GetProperty("x")?.GetValue(pos) ?? posType.GetField("x")?.GetValue(pos);
              object? yVal = posType.GetProperty("y")?.GetValue(pos) ?? posType.GetField("y")?.GetValue(pos);
              object? zVal = posType.GetProperty("z")?.GetValue(pos) ?? posType.GetField("z")?.GetValue(pos);

              if (xVal != null && yVal != null && zVal != null)
              {
                  x = Convert.ToInt32(xVal);
                  y = Convert.ToInt32(yVal);
                  z = Convert.ToInt32(zVal);
                  return true;
              }
              return false;
          }

            private bool TryExtractChangeBlocks(object?[]? args, out int x, out int y, out int z, out int actorId)
            {
                x = y = z = actorId = 0;
                if (args == null || args.Length < 2) return false;

                if (args[1] is System.Collections.IEnumerable changes)
                {
                    foreach (var change in changes)
                    {
                        if (change == null) continue;
                        var changeType = change.GetType();

                        var blockValueRef = changeType.GetProperty("blockValueRef")?.GetValue(change)
                                         ?? changeType.GetField("blockValueRef")?.GetValue(change);

                        if (blockValueRef != null)
                        {
                            var refType = blockValueRef.GetType();
                            var blockPos = refType.GetField("BlockPosition")?.GetValue(blockValueRef);

                            if (blockPos is Vector3i v3i)
                            {
                                x = v3i.x; y = v3i.y; z = v3i.z;
                                Log.Out($"[PPQ] ChangeBlocks pos: ({x},{y},{z})");
                                return true;
                            }
                        }
                        break;
                    }
                }
                return false;
            }

        private bool TryExtractTyped(MethodBase? method, object?[]? args, object? instance,
            out int x, out int y, out int z, out int actorId)
        {
            x = y = z = actorId = 0;
            if (args == null || method == null) return false;

            var parameters = method.GetParameters();
            for (int i = 0; i < parameters.Length && i < args.Length; i++)
            {
                var p = parameters[i];
                var arg = args[i];
                if (arg == null) continue;

                if (p.ParameterType == typeof(Vector3i) && arg is Vector3i v3i)
                {
                    x = v3i.x; y = v3i.y; z = v3i.z;
                }
                else if (p.ParameterType == typeof(UnityEngine.Vector3) && arg is UnityEngine.Vector3 v3)
                {
                    x = (int)Math.Floor(v3.x); y = (int)Math.Floor(v3.y); z = (int)Math.Floor(v3.z);
                }
                else if (arg is EntityPlayer ep)
                {
                    actorId = ep.entityId;
                }
                else if (arg is EntityAlive ea)
                {
                    actorId = ea.entityId;
                }
            }

            return actorId > 0 && (x != 0 || y != 0 || z != 0);
        }

        private bool Evaluate(int x, int y, int z, int actorEntityId)
        {
            Log.Out($"[PPQ] Evaluate: isServer={ConnectionManager.Instance?.IsServer}, pos=({x},{y},{z})");
            DateTime nowUtc = DateTime.UtcNow;
            if (!_leases.TryFindAt(x, y, z, nowUtc, out PoiLeaseSnapshot? lease) || lease == null)
            {
                Log.Out($"[PPQ] Evaluate: no lease at position");
                return true;
            }

            Log.Out($"[PPQ] Evaluate: found lease, owner={lease.OwnerEntityId}");

            object? world = GameManager.Instance?.World;
            if (world == null) return true;

            bool allowed = _access.IsAllowed(actorEntityId, lease, world);
            Log.Out($"[PPQ] Evaluate: allowed={allowed}");

            if (allowed) return true;

            NotifyDenied(actorEntityId, lease, nowUtc);
            return false;
        }

        private void LogUnresolved(MethodBase? method, bool hasPosition, bool hasActor)
        {
            if (!_configuration.LogUnresolvedProtectionContext) return;
            string key = (method?.DeclaringType?.FullName ?? "?") + "." + (method?.Name ?? "?");
            if (!_loggedUnresolved.Add(key)) return;

            var parameters = method?.GetParameters() ?? Array.Empty<ParameterInfo>();
            string signature = string.Join(", ", Array.ConvertAll(parameters, p => p.Name + ":" + p.ParameterType.Name));
            Log.Out($"[PPQ] Protection hook unresolved for {key}({signature}). Position={hasPosition}, Actor={hasActor}.");
        }

        private void NotifyDenied(int entityId, PoiLeaseSnapshot lease, DateTime nowUtc)
        {
            string key = entityId + "|" + lease.PoiKey;
            if (_lastDeniedNotice.TryGetValue(key, out DateTime last) && nowUtc - last < TimeSpan.FromSeconds(5)) return;
            _lastDeniedNotice[key] = nowUtc;
            PpqRuntime.SendPrivateMessage(entityId, "[FFB45E]POI Protection[-] This POI is reserved by another player's active quest.");
        }

        private bool IsRelevantMethod(string methodName)
        {
            if (methodName.IndexOf("DamageBlock", StringComparison.OrdinalIgnoreCase) >= 0)
                return _configuration.ProtectBlockDamage;

            if (methodName.IndexOf("ChangeBlocks", StringComparison.OrdinalIgnoreCase) >= 0)
                return _configuration.ProtectBlockDamage;

            if (methodName.IndexOf("LootContainerOpened", StringComparison.OrdinalIgnoreCase) >= 0
                || methodName.IndexOf("LootBagOpened", StringComparison.OrdinalIgnoreCase) >= 0
                || methodName.IndexOf("DropContentOfLootContainerServer", StringComparison.OrdinalIgnoreCase) >= 0
                || methodName.IndexOf("OpenedContainer", StringComparison.OrdinalIgnoreCase) >= 0
                || methodName.IndexOf("OpenLooting", StringComparison.OrdinalIgnoreCase) >= 0
                || methodName.IndexOf("OnLockRequestServer", StringComparison.OrdinalIgnoreCase) >= 0)
                return _configuration.ProtectLootContainers;

            if (methodName.IndexOf("OnBlockActivated", StringComparison.OrdinalIgnoreCase) >= 0
                || methodName.IndexOf("OnBlockTriggered", StringComparison.OrdinalIgnoreCase) >= 0)
                return _configuration.ProtectBlockActivation;

            if (methodName.IndexOf("SetBlock", StringComparison.OrdinalIgnoreCase) >= 0)
                return _configuration.ProtectBlockDamage;

            return false;
        }

        private static bool IsServer()
        {
            try { return ConnectionManager.Instance != null && ConnectionManager.Instance.IsServer; }
            catch { return false; }
        }

        private bool TryExtractLootBag(object?[]? args, out int x, out int y, out int z, out int actorId)
        {
            x = y = z = actorId = 0;
            if (args == null) return false;

            // Szukaj entityId i pozycji w argumentach
            foreach (object? arg in args)
            {
                if (arg is int id && id > 0 && actorId == 0)
                    actorId = id;
                else if (arg is Vector3i v3i)
                {
                    x = v3i.x; y = v3i.y; z = v3i.z;
                }
                else if (arg is UnityEngine.Vector3 v3)
                {
                    x = (int)Math.Floor(v3.x); y = (int)Math.Floor(v3.y); z = (int)Math.Floor(v3.z);
                }
            }

            return actorId > 0 && (x != 0 || y != 0 || z != 0);
        }

        private bool TryExtractBlockTriggered(object? instance, object?[]? args, out int x, out int y, out int z, out int actorId)
        {
            x = y = z = actorId = 0;
            if (instance == null || args == null) return false;

            // Szukaj entityId w argumentach
            foreach (object? arg in args)
            {
                if (arg is int id && id > 0)
                {
                    actorId = id;
                    break;
                }
                else if (arg is EntityPlayer ep)
                {
                    actorId = ep.entityId;
                    break;
                }
            }
            if (actorId <= 0) return false;

            // Pozycja z instance.ToWorldPos()
            var toWorldPos = instance.GetType().GetMethod("ToWorldPos");
            if (toWorldPos == null) return false;

            object? pos = toWorldPos.Invoke(instance, null);
            if (pos == null) return false;

            var posType = pos.GetType();
            object? xVal = posType.GetProperty("x")?.GetValue(pos) ?? posType.GetField("x")?.GetValue(pos);
            object? yVal = posType.GetProperty("y")?.GetValue(pos) ?? posType.GetField("y")?.GetValue(pos);
            object? zVal = posType.GetProperty("z")?.GetValue(pos) ?? posType.GetField("z")?.GetValue(pos);

            if (xVal != null && yVal != null && zVal != null)
            {
                x = Convert.ToInt32(xVal);
                y = Convert.ToInt32(yVal);
                z = Convert.ToInt32(zVal);
                return true;
            }
            return false;
        }

        private bool TryExtractDamageBlock(object?[]? args, out int x, out int y, out int z, out int actorId)
        {
            x = y = z = actorId = 0;
            if (args == null || args.Length < 5) return false;

            if (args[4] is int id) actorId = id;

            // Loguj typ args[1]
            Log.Out($"[PPQ] DamageBlock args[1] type: {args[1]?.GetType().FullName ?? "null"}");

            if (args[1] != null)
            {
                var refType = args[1].GetType();
                var pos = refType.GetProperty("ToWorldPos")?.GetValue(args[1])
                       ?? refType.GetField("position")?.GetValue(args[1])
                       ?? refType.GetProperty("position")?.GetValue(args[1])
                       ?? refType.GetField("blockPos")?.GetValue(args[1]);

                Log.Out($"[PPQ] DamageBlock pos type: {pos?.GetType().Name ?? "null"}");

                if (pos is Vector3i v3i)
                {
                    x = v3i.x; y = v3i.y; z = v3i.z;
                    return actorId > 0;
                }
            }
            return false;
        }
    }
}
