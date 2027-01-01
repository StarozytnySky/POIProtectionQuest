using System;
using System.Collections.Generic;
using System.IO;
using POIProtectionQuest.Configuration;
using POIProtectionQuest.Commands;
using POIProtectionQuest.Core;
using POIProtectionQuest.Integration;

namespace POIProtectionQuest.Runtime
{
    /// <summary>Owns the active PPQ services and coordinates their server-side update cycle.</summary>
    internal sealed class PpqRuntime
    {
        private static readonly object StaticSync = new object();
        private static PpqRuntime? _current;

        private readonly string _modPath;
        private readonly PoiLeaseManager _leases;
        private PpqConfiguration _configuration;
        private QuestTracker _questTracker;
        private AccessResolver _access;
        private NotificationManager _notifications;
        private ProtectionInterceptor _protection;
        private DateTime _nextQuestScanUtc = DateTime.MinValue;
        private DateTime _nextCleanupUtc = DateTime.MinValue;
        private int _installedPatches;

        private PpqRuntime(string modPath)
        {
            _modPath = modPath;
            _leases = new PoiLeaseManager();
            _configuration = LoadConfiguration(modPath);
            _access = new AccessResolver(_configuration);
            _questTracker = new QuestTracker(_leases, _configuration);
            _notifications = new NotificationManager(_leases, _access, _configuration);
            _protection = new ProtectionInterceptor(_leases, _access, _configuration);
        }

        /// <summary>Gets the currently active PPQ configuration.</summary>
        public static PpqConfiguration Configuration => Current._configuration;

        /// <summary>Gets the in-memory POI lease manager.</summary>
        public static PoiLeaseManager Leases => Current._leases;

        /// <summary>Gets the current access resolver.</summary>
        public static AccessResolver Access => Current._access;

        /// <summary>Initializes PPQ once and installs its Harmony integration.</summary>
        public static void Initialize(string modPath)
        {
            if (string.IsNullOrWhiteSpace(modPath)) throw new ArgumentException("The mod path is required.", nameof(modPath));
            lock (StaticSync)
            {
                if (_current != null) return;
                PpqRuntime runtime = new PpqRuntime(modPath);
                runtime._installedPatches = new HarmonyPatchBootstrap(runtime._configuration).Install();
                _current = runtime;
                Log.Out("[PPQ] Initialized. " + runtime._configuration.DescribeLease()
                    + "; runtime-only leases; restart clears every protection.");
            }
        }

        /// <summary>Runs throttled lease scans, expiration cleanup, and player notifications.</summary>
        public static void Update()
        {
            PpqRuntime? runtime = _current;
            if (runtime == null) return;

            try
            {
                if (!runtime._configuration.Enabled || !IsServer()) return;
                object? world = GameManager.Instance?.World;
                if (world == null) return;

                DateTime nowUtc = DateTime.UtcNow;
                if (runtime._configuration.LeaseEnabled && nowUtc >= runtime._nextQuestScanUtc)
                {
                    runtime._nextQuestScanUtc = nowUtc.AddSeconds(runtime._configuration.RefreshIntervalSeconds);
                    runtime._questTracker.Scan(world, nowUtc);
                }

                if (nowUtc >= runtime._nextCleanupUtc)
                {
                    runtime._nextCleanupUtc = nowUtc.AddSeconds(runtime._configuration.CleanupIntervalSeconds);
                    runtime._leases.CleanupExpired(nowUtc);
                }

                runtime._notifications.Update(world, nowUtc);
            }
            catch (Exception exception)
            {
                Log.Out("[PPQ] Runtime update failed: " + exception);
            }
        }

        /// <summary>Routes a game interaction to the active protection interceptor.</summary>
        public static bool ShouldAllow(System.Reflection.MethodBase? method, object? instance, object?[]? args)
        {
            PpqRuntime? runtime = _current;
            return runtime == null || runtime._protection.ShouldAllow(method, instance, args);
        }

        /// <summary>Registers a server-side vanilla quest POI lock after the rally marker is activated.</summary>
        /// <param name="ownerEntityId">The player entity identifier owning the quest.</param>
        /// <param name="prefabPosition">The world position supplied by QuestEventManager.</param>
        public static void QuestPoiLocked(int ownerEntityId, object? prefabPosition)
        {
            PpqRuntime? runtime = _current;
            object? world = GameManager.Instance?.World;
            if (runtime == null || world == null || ownerEntityId <= 0) return;

            try
            {
                runtime._questTracker.StartVanillaQuestPoi(ownerEntityId, prefabPosition, world, DateTime.UtcNow);
            }
            catch (Exception exception)
            {
                Log.Out("[PPQ] Quest POI lock event failed: " + exception);
            }
        }

        /// <summary>Begins the configured grace period when the vanilla quest system releases a POI.</summary>
        /// <param name="ownerEntityId">The player entity identifier owning the quest.</param>
        /// <param name="prefabPosition">The world position supplied by QuestEventManager.</param>
        public static void QuestPoiUnlocked(int ownerEntityId, object? prefabPosition)
        {
            PpqRuntime? runtime = _current;
            object? world = GameManager.Instance?.World;
            if (runtime == null || world == null || ownerEntityId <= 0) return;

            try
            {
                runtime._questTracker.EndVanillaQuestPoi(ownerEntityId, prefabPosition, world, DateTime.UtcNow);
            }
            catch (Exception exception)
            {
                Log.Out("[PPQ] Quest POI unlock event failed: " + exception);
            }
        }

        /// <summary>Starts the completion grace period when a quest lifecycle hook observes a closed quest.</summary>
        public static void EndQuest(object? quest)
        {
            PpqRuntime? runtime = _current;
            if (runtime == null || quest == null) return;
            runtime._questTracker.EndQuestInstance(quest, DateTime.UtcNow);
        }

        /// <summary>Immediately releases a player's quest reservations when their connection ends.</summary>
        public static void PlayerDisconnected(int entityId)
        {
            PpqRuntime? runtime = _current;
            if (runtime == null || entityId <= 0) return;
            int released = runtime._questTracker.ReleaseDisconnectedPlayer(entityId);
            if (released > 0) Log.Out("[PPQ] Released " + released + " POI lease(s) after player disconnect: " + entityId);
        }

        /// <summary>Consumes and handles an administrator chat command.</summary>
        public static bool HandleChatCommand(object? clientInfo, int senderEntityId, string message)
        {
            return _current != null && PpqChatCommands.TryHandle(clientInfo, senderEntityId, message);
        }

        /// <summary>Sends a private server message to one online player.</summary>
        public static void SendPrivateMessage(int recipientEntityId, string message)
        {
            if (recipientEntityId <= 0 || string.IsNullOrWhiteSpace(message)) return;
            try
            {
                GameManager.Instance?.ChatMessageServer(
                    null,
                    EChatType.Whisper,
                    -1,
                    message,
                    new List<int> { recipientEntityId },
                    EMessageSender.Server);
            }
            catch (Exception exception)
            {
                Log.Out("[PPQ] Could not send private message to entity " + recipientEntityId + ": " + exception.Message);
            }
        }

        /// <summary>Reloads the XML configuration without persisting or restoring any active leases.</summary>
        public static void ReloadConfiguration()
        {
            PpqRuntime? runtime = _current;
            if (runtime == null) return;

            try
            {
                PpqConfiguration next = LoadConfiguration(runtime._modPath);
                runtime._configuration = next;
                runtime._access = new AccessResolver(next);
                runtime._questTracker = new QuestTracker(runtime._leases, next);
                runtime._notifications.Clear();
                runtime._notifications = new NotificationManager(runtime._leases, runtime._access, next);
                runtime._protection = new ProtectionInterceptor(runtime._leases, runtime._access, next);
                runtime._nextQuestScanUtc = DateTime.MinValue;
                runtime._nextCleanupUtc = DateTime.MinValue;
                Log.Out("[PPQ] Configuration reloaded. " + next.DescribeLease());
            }
            catch (Exception exception)
            {
                Log.Out("[PPQ] Configuration reload failed; previous settings remain active: " + exception);
                throw;
            }
        }

        /// <summary>Clears every in-memory lease and transient reference when the world shuts down.</summary>
        public static void Shutdown()
        {
            PpqRuntime? runtime = _current;
            if (runtime == null) return;
            runtime._leases.Clear();
            runtime._questTracker.Clear();
            runtime._notifications.Clear();
            runtime._nextQuestScanUtc = DateTime.MinValue;
            runtime._nextCleanupUtc = DateTime.MinValue;
            Log.Out("[PPQ] World shutdown: all runtime-only POI leases cleared.");
        }

        /// <summary>Returns a concise diagnostic summary for administrators.</summary>
        public static string DescribeStatus()
        {
            PpqRuntime? runtime = _current;
            if (runtime == null) return "not initialized";
            return "enabled=" + runtime._configuration.Enabled
                + ", questLease=" + runtime._configuration.LeaseEnabled
                + ", activePatches=" + runtime._installedPatches
                + ", activePOIs=" + runtime._leases.GetSnapshots(DateTime.UtcNow).Count;
        }

        private static PpqRuntime Current
        {
            get
            {
                PpqRuntime? runtime = _current;
                if (runtime == null) throw new InvalidOperationException("PPQ has not been initialized.");
                return runtime;
            }
        }

        private static PpqConfiguration LoadConfiguration(string modPath)
        {
            try
            {
                return PpqConfiguration.Load(modPath);
            }
            catch (Exception exception)
            {
                Log.Out("[PPQ] Could not load ppq.xml; using safe defaults: " + exception.Message);
                return PpqConfiguration.CreateDefaults(modPath);
            }
        }

        private static bool IsServer()
        {
            try { return ConnectionManager.Instance != null && ConnectionManager.Instance.IsServer; }
            catch { return false; }
        }
    }
}
