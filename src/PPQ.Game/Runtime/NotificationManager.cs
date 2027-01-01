using System;
using System.Collections.Generic;
using POIProtectionQuest.Configuration;
using POIProtectionQuest.Core;
using POIProtectionQuest.Integration;

namespace POIProtectionQuest.Runtime
{
    /// <summary>Maintains seamless owner/locked HUD buffs while players stand inside a protected POI.</summary>
    internal sealed class NotificationManager
    {
        private readonly PoiLeaseManager _leases;
        private readonly AccessResolver _access;
        private readonly PpqConfiguration _configuration;
        private readonly Dictionary<int, NotificationState> _states = new Dictionary<int, NotificationState>();
        private DateTime _nextRefreshUtc = DateTime.MinValue;

        /// <summary>Initializes the notification manager.</summary>
        /// <param name="leases">The active POI lease manager.</param>
        /// <param name="access">The access resolver.</param>
        /// <param name="configuration">The active PPQ configuration.</param>
        public NotificationManager(PoiLeaseManager leases, AccessResolver access, PpqConfiguration configuration)
        {
            _leases = leases;
            _access = access;
            _configuration = configuration;
        }

        /// <summary>Updates HUD state for players who are currently inside a protected POI.</summary>
        /// <param name="world">The authoritative game world.</param>
        /// <param name="nowUtc">The current UTC timestamp.</param>
        public void Update(object world, DateTime nowUtc)
        {
            if (!_configuration.NotificationsEnabled || nowUtc < _nextRefreshUtc) return;
            _nextRefreshUtc = nowUtc.AddSeconds(_configuration.NotificationRefreshSeconds);

            object? players = ReflectionAccess.GetMember(ReflectionAccess.GetMember(world, "Players", "players"), "dict", "Dict");
            HashSet<int> seen = new HashSet<int>();
            foreach (object player in ReflectionAccess.Values(players))
            {
                if (!ReflectionAccess.TryInt(ReflectionAccess.GetMember(player, "entityId", "EntityId"), out int entityId)) continue;
                object? position = ReflectionAccess.Invoke(player, "GetPosition") ?? ReflectionAccess.GetMember(player, "position", "Position");
                if (!ReflectionAccess.TryReadVector(position, out float x, out float y, out float z)) continue;
                if (!_leases.TryFindAt((int)Math.Floor(x), (int)Math.Floor(y), (int)Math.Floor(z), nowUtc, out PoiLeaseSnapshot? lease)
                    || lease == null)
                {
                    RemoveState(player, entityId);
                    continue;
                }

                seen.Add(entityId);
                bool allowed = _access.IsAllowed(entityId, lease, world);
                string buffName = allowed ? "ppq_access_granted" : "ppq_access_denied";
                string state = (allowed ? "allowed:" : "locked:") + lease.PoiKey;
                bool stateChanged = !_states.TryGetValue(entityId, out NotificationState? previous)
                    || !string.Equals(previous.State, state, StringComparison.Ordinal);

                if (stateChanged && previous != null && _configuration.UseBuffs)
                {
                    RemoveBuff(player, "ppq_access_granted");
                    RemoveBuff(player, "ppq_access_denied");
                    RemoveBuff(player, "ppq_protected");
                    RemoveBuff(player, "ppq_locked");
                }

                DateTime lastBuffRefreshUtc = previous?.LastBuffRefreshUtc ?? DateTime.MinValue;
                if (_configuration.UseBuffs && ShouldRefreshBuff(stateChanged, lastBuffRefreshUtc, nowUtc))
                {
                    ApplyBuff(player, buffName, _configuration.BuffDurationSeconds);
                    lastBuffRefreshUtc = nowUtc;
                }

                if (stateChanged && _configuration.UseChatFallback)
                {
                    string message = allowed
                        ? "[00D46A]PPQ[-] Access granted. You may loot, damage, and interact with this quest-protected POI."
                        : "[FF5A5A]PPQ[-] Access denied. This POI is reserved by another player's active quest; looting, damage, and interaction are blocked.";
                    PpqRuntime.SendPrivateMessage(entityId, message);
                }

                _states[entityId] = new NotificationState(state, lastBuffRefreshUtc);
            }

            foreach (int disconnectedOrMissing in new List<int>(_states.Keys))
            {
                if (!seen.Contains(disconnectedOrMissing) && FindPlayer(world, disconnectedOrMissing) == null)
                    _states.Remove(disconnectedOrMissing);
            }
        }

        /// <summary>Clears local notification bookkeeping.</summary>
        public void Clear()
        {
            _states.Clear();
            _nextRefreshUtc = DateTime.MinValue;
        }

        /// <summary>Returns true when the buff has reached its configured renewal window.</summary>
        private bool ShouldRefreshBuff(bool stateChanged, DateTime lastRefreshUtc, DateTime nowUtc)
        {
            if (stateChanged || lastRefreshUtc == DateTime.MinValue) return true;
            int refreshInterval = Math.Max(1,
                _configuration.BuffDurationSeconds - _configuration.BuffRefreshRemainingSeconds);
            return nowUtc - lastRefreshUtc >= TimeSpan.FromSeconds(refreshInterval);
        }

        /// <summary>Removes the tracked buff when a player leaves every protected POI.</summary>
        private void RemoveState(object player, int entityId)
        {
            if (_states.Remove(entityId) && _configuration.UseBuffs)
            {
                RemoveBuff(player, "ppq_access_granted");
                RemoveBuff(player, "ppq_access_denied");
                RemoveBuff(player, "ppq_protected");
                RemoveBuff(player, "ppq_locked");
            }
        }

        /// <summary>Finds an online player by entity identifier.</summary>
        private static object? FindPlayer(object world, int entityId)
        {
            object? players = ReflectionAccess.GetMember(ReflectionAccess.GetMember(world, "Players", "players"), "dict", "Dict");
            foreach (object player in ReflectionAccess.Values(players))
            {
                if (ReflectionAccess.TryInt(ReflectionAccess.GetMember(player, "entityId", "EntityId"), out int id) && id == entityId)
                    return player;
            }
            return null;
        }

        /// <summary>Applies or refreshes one PPQ HUD buff through the public game API.</summary>
        /// <param name="player">The target player entity.</param>
        /// <param name="buffName">The buff identifier.</param>
        /// <param name="durationSeconds">The requested buff duration.</param>
        private static void ApplyBuff(object player, string buffName, int durationSeconds)
        {
            if (!(player is EntityPlayer entityPlayer)) return;

            try
            {
                entityPlayer.Buffs.AddBuff(buffName, -1, true, false, durationSeconds, string.Empty);
            }
            catch (Exception exception)
            {
                Log.Out("[PPQ] Unable to apply HUD buff " + buffName + ": " + exception.Message);
            }
        }

        /// <summary>Removes one PPQ HUD buff through the public game API.</summary>
        /// <param name="player">The target player entity.</param>
        /// <param name="buffName">The buff identifier.</param>
        private static void RemoveBuff(object player, string buffName)
        {
            if (!(player is EntityPlayer entityPlayer)) return;

            try
            {
                entityPlayer.Buffs.RemoveBuff(buffName);
            }
            catch (Exception exception)
            {
                Log.Out("[PPQ] Unable to remove HUD buff " + buffName + ": " + exception.Message);
            }
        }

        private sealed class NotificationState
        {
            public NotificationState(string state, DateTime lastBuffRefreshUtc)
            {
                State = state;
                LastBuffRefreshUtc = lastBuffRefreshUtc;
            }

            public string State { get; }
            public DateTime LastBuffRefreshUtc { get; }
        }
    }
}
