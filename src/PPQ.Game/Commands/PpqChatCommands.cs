using System;
using System.Linq;
using POIProtectionQuest.Core;
using POIProtectionQuest.Integration;
using POIProtectionQuest.Runtime;

namespace POIProtectionQuest.Commands
{
    /// <summary>Handles administrator-only /ppq chat commands.</summary>
    internal static class PpqChatCommands
    {
        /// <summary>Attempts to handle a PPQ chat command and returns true when the message was consumed.</summary>
        public static bool TryHandle(object? clientInfo, int senderEntityId, string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return false;
            string normalized = message.Trim();
            if (!string.Equals(normalized, "/ppq", StringComparison.OrdinalIgnoreCase)
                && !normalized.StartsWith("/ppq ", StringComparison.OrdinalIgnoreCase)) return false;
            string[] parts = normalized.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string command = parts.Length > 1 ? parts[1].ToLowerInvariant() : "help";

//            if (!PpqRuntime.Access.IsAdminClient(clientInfo) && !PpqRuntime.Access.IsAdmin(senderEntityId))
 //           {
 //               PpqRuntime.SendPrivateMessage(senderEntityId, "[FFB45E]PPQ[-] You do not have permission to use this command.");
 //               return true;
  //          }

            switch (command)
            {
                case "status":
                    PpqRuntime.SendPrivateMessage(senderEntityId, "[00D46A]PPQ[-] "
                        + PpqRuntime.DescribeStatus() + ", " + PpqRuntime.Configuration.DescribeLease());
                    return true;

                case "list":
                    SendLeaseList(senderEntityId);
                    return true;

                case "inspect":
                    InspectCurrentPoi(senderEntityId);
                    return true;

                case "lock":
                    LockCurrentPoi(senderEntityId);
                    return true;

                case "unlock":
                case "release":
                    Unlock(senderEntityId, parts.Length > 2 ? parts[2] : "here");
                    return true;

                case "reload":
                    PpqRuntime.ReloadConfiguration();
                    PpqRuntime.SendPrivateMessage(senderEntityId, "[00D46A]PPQ[-] Configuration reloaded.");
                    return true;

                default:
                    PpqRuntime.SendPrivateMessage(senderEntityId,
                        "[00D46A]PPQ[-] Commands: status, list, inspect, lock, unlock [here|all], reload.");
                    return true;
            }
        }

        private static void SendLeaseList(int senderEntityId)
        {
            PoiLeaseSnapshot[] leases = PpqRuntime.Leases.GetSnapshots(DateTime.UtcNow).ToArray();
            if (leases.Length == 0)
            {
                PpqRuntime.SendPrivateMessage(senderEntityId, "[00D46A]PPQ[-] No protected POIs.");
                return;
            }

            foreach (PoiLeaseSnapshot lease in leases)
            {
                double seconds = Math.Max(0, (lease.ExpiresAtUtc - DateTime.UtcNow).TotalSeconds);
                string type = lease.IsManual ? "manual" : (lease.IsPhysicallyLocked ? "quest" : "pending");
                PpqRuntime.SendPrivateMessage(senderEntityId, "[00D46A]PPQ[-] " + lease.PoiName
                    + " | owner=" + lease.OwnerId + " | " + type + " | expires in " + seconds.ToString("0.0") + "s");
            }
        }

        private static void InspectCurrentPoi(int senderEntityId)
        {
            if (!TryGetSender(senderEntityId, out object? player, out int x, out int y, out int z)) return;
            if (!PpqRuntime.Leases.TryFindAt(x, y, z, DateTime.UtcNow, out PoiLeaseSnapshot? lease) || lease == null)
            {
                PpqRuntime.SendPrivateMessage(senderEntityId, "[FFB45E]PPQ[-] The POI at your position is not protected.");
                return;
            }

            double seconds = Math.Max(0, (lease.ExpiresAtUtc - DateTime.UtcNow).TotalSeconds);
            string type = lease.IsManual ? "manual" : (lease.IsPhysicallyLocked ? "quest (physically locked)" : "quest (pending activation)");
            PpqRuntime.SendPrivateMessage(senderEntityId, "[00D46A]PPQ[-] " + lease.PoiName
                + " | owner=" + lease.OwnerId + " | " + type
                + " | expires in " + seconds.ToString("0.0") + "s | key=" + lease.PoiKey);
        }

        private static void LockCurrentPoi(int senderEntityId)
        {
            if (!TryGetSender(senderEntityId, out object? player, out _, out _, out _)) return;
            object? prefab = ReflectionAccess.GetMember(player, "prefab", "Prefab");
            if (!PoiResolver.TryDescribePrefab(prefab, out string key, out string name, out PoiBounds? bounds) || bounds == null)
            {
                PpqRuntime.SendPrivateMessage(senderEntityId, "[FFB45E]PPQ[-] You are not standing inside a resolvable POI.");
                return;
            }

            bool added = PpqRuntime.Leases.AddManualLease(key, name, "admin:" + senderEntityId,
                senderEntityId, bounds, DateTime.UtcNow,
                TimeSpan.FromSeconds(PpqRuntime.Configuration.ManualLockDurationSeconds));
            PpqRuntime.SendPrivateMessage(senderEntityId, added
                ? "[00D46A]PPQ[-] " + name + " manually locked for " + PpqRuntime.Configuration.ManualLockDurationSeconds + " seconds."
                : "[FFB45E]PPQ[-] This POI is already protected.");
        }

        private static void Unlock(int senderEntityId, string target)
        {
            if (string.Equals(target, "all", StringComparison.OrdinalIgnoreCase))
            {
                // Only release manual leases. Active quest leases are never force-released.
                PoiLeaseSnapshot[] all = PpqRuntime.Leases.GetSnapshots(DateTime.UtcNow).ToArray();
                int released = 0;
                foreach (PoiLeaseSnapshot activeLease in all)
                {
                    if (activeLease.IsManual && PpqRuntime.Leases.ReleasePoi(activeLease.PoiKey))
                        released++;
                }
                PpqRuntime.SendPrivateMessage(senderEntityId, "[00D46A]PPQ[-] Released " + released + " manual POI lock(s). Active quest POIs were left untouched.");
                return;
            }

            if (!TryGetSender(senderEntityId, out _, out int x, out int y, out int z)) return;
            if (!PpqRuntime.Leases.TryFindAt(x, y, z, DateTime.UtcNow, out PoiLeaseSnapshot? lease) || lease == null)
            {
                PpqRuntime.SendPrivateMessage(senderEntityId, "[FFB45E]PPQ[-] No protected POI at your position.");
                return;
            }

            if (!lease.IsManual)
            {
                PpqRuntime.SendPrivateMessage(senderEntityId,
                    "[FFB45E]PPQ[-] Cannot release an active quest POI. Protection ends only when the quest finishes or the owner disconnects.");
                return;
            }

            // Any current admin can release a manual lock.
            if (PpqRuntime.Leases.ReleasePoi(lease.PoiKey))
                PpqRuntime.SendPrivateMessage(senderEntityId, "[00D46A]PPQ[-] Manual protection released for " + lease.PoiName + ".");
            else
                PpqRuntime.SendPrivateMessage(senderEntityId, "[FFB45E]PPQ[-] Could not release the POI.");
        }


        private static bool TryGetSender(int entityId, out object? player, out int x, out int y, out int z)
        {
            player = null;
            x = y = z = 0;
            object? world = GameManager.Instance?.World;
            if (world == null) return false;
            object? players = ReflectionAccess.GetMember(ReflectionAccess.GetMember(world, "Players", "players"), "dict", "Dict");
            player = ReflectionAccess.Values(players).FirstOrDefault(candidate =>
                ReflectionAccess.TryInt(ReflectionAccess.GetMember(candidate, "entityId", "EntityId"), out int id) && id == entityId);
            if (player == null)
            {
                PpqRuntime.SendPrivateMessage(entityId, "[FFB45E]PPQ[-] Could not resolve your player entity.");
                return false;
            }

            object? position = ReflectionAccess.Invoke(player, "GetPosition") ?? ReflectionAccess.GetMember(player, "position", "Position");
            if (!ReflectionAccess.TryReadVector(position, out float fx, out float fy, out float fz))
            {
                PpqRuntime.SendPrivateMessage(entityId, "[FFB45E]PPQ[-] Could not resolve your position.");
                return false;
            }

            x = (int)Math.Floor(fx);
            y = (int)Math.Floor(fy);
            z = (int)Math.Floor(fz);
            return true;
        }
    }
}
