using System;
using System.IO;
using POIProtectionQuest.Runtime;
using POIProtectionQuest.Integration;

namespace POIProtectionQuest.Api
{
    /// <summary>Registers PPQ lifecycle handlers and starts the protection runtime only after a server session is established.</summary>
    public sealed class PpqModApi : IModApi
    {
        private static readonly object InitializationSync = new object();
        private static string? _modPath;
        private static bool _isServerSession;
        private static bool _gameStartDone;
        private static bool _runtimeInitialized;
        private static bool _serverHandlersRegistered;
        private static bool _waitingForServerLogged;
        private static DateTime _nextInitializationAttemptUtc = DateTime.MinValue;

        /// <summary>Registers lifecycle callbacks without prematurely classifying the process as a client.</summary>
        /// <param name="modInstance">The PPQ mod instance supplied by the game.</param>
        public void InitMod(Mod modInstance)
        {
            try
            {
                _modPath = ResolveModPath(modInstance);
                ModEvents.GameStarting.RegisterHandler(OnGameStarting);
                ModEvents.GameStartDone.RegisterHandler(OnGameStartDone);
                ModEvents.GameUpdate.RegisterHandler(OnGameUpdate);
                ModEvents.GameShutdown.RegisterHandler(OnGameShutdown);

                Log.Out("[PPQ] ModAPI loaded. Waiting for GameStarting and GameStartDone before starting the server runtime.");
            }
            catch (Exception exception)
            {
                Log.Error("[PPQ] ModAPI registration failed: " + exception);
            }
        }

        /// <summary>Captures the authoritative server/client role supplied when the game session starts.</summary>
        /// <param name="data">The game-starting event data.</param>
        private static void OnGameStarting(ref ModEvents.SGameStartingData data)
        {
            _isServerSession = data.AsServer;
            Log.Out("[PPQ] GameStarting received; AsServer=" + _isServerSession + ".");
        }

        /// <summary>Starts PPQ after the world is ready and the server role has been established.</summary>
        /// <param name="data">The game-start-complete event data.</param>
        private static void OnGameStartDone(ref ModEvents.SGameStartDoneData data)
        {
            _gameStartDone = true;
            bool connectionManagerIsServer = IsConnectionManagerServer();

            Log.Out("[PPQ] GameStartDone received; serverSession=" + _isServerSession
                + ", ConnectionManager.IsServer=" + connectionManagerIsServer + ".");

            if (!_isServerSession && !connectionManagerIsServer)
            {
                Log.Out("[PPQ] Client session detected after GameStartDone; server-side runtime remains inactive.");
                return;
            }

            TryInitializeServerRuntime("GameStartDone");
        }

        /// <summary>Retries deferred startup until the dedicated server has completed its role initialization, then updates PPQ.</summary>
        /// <param name="data">The game update event data.</param>
        private static void OnGameUpdate(ref ModEvents.SGameUpdateData data)
        {
            if (!_runtimeInitialized)
            {
                if (_gameStartDone && (_isServerSession || IsConnectionManagerServer()))
                    TryInitializeServerRuntime("GameUpdate");
                return;
            }

            PpqRuntime.Update();
        }

        /// <summary>Initializes PPQ once and registers server-only event handlers after server authority is confirmed.</summary>
        /// <param name="source">The lifecycle event that triggered the initialization attempt.</param>
        private static void TryInitializeServerRuntime(string source)
        {
            if (!_gameStartDone || (!_isServerSession && !IsConnectionManagerServer()))
                return;

            DateTime nowUtc = DateTime.UtcNow;
            lock (InitializationSync)
            {
                if (_runtimeInitialized || nowUtc < _nextInitializationAttemptUtc)
                    return;

                _nextInitializationAttemptUtc = nowUtc.AddSeconds(1);

                if (!IsConnectionManagerServer())
                {
                    if (!_waitingForServerLogged)
                    {
                        Log.Out("[PPQ] Server session confirmed; waiting for ConnectionManager.IsServer before initializing Harmony and protection services.");
                        _waitingForServerLogged = true;
                    }
                    return;
                }

                try
                {
                    string modPath = _modPath ?? throw new InvalidOperationException("The PPQ mod path was not resolved during InitMod.");
                    PpqRuntime.Initialize(modPath);

                    if (!_serverHandlersRegistered)
                    {
                        ModEvents.PlayerDisconnected.RegisterHandler(OnPlayerDisconnected);
                        ModEvents.ChatMessage.RegisterHandler(OnChatMessage);
                        ModEvents.WorldShuttingDown.RegisterHandler(OnWorldShuttingDown);
                        _serverHandlersRegistered = true;
                    }

                    _runtimeInitialized = true;
                    _waitingForServerLogged = false;
                    Log.Out("[PPQ] Server runtime started from " + source + ". Server event handlers registered=" + _serverHandlersRegistered + ".");
                }
                catch (Exception exception)
                {
                    Log.Error("[PPQ] Server runtime initialization failed from " + source + ": " + exception);
                }
            }
        }

        /// <summary>Checks whether the active game world is authoritative on this process.</summary>
        private static bool IsConnectionManagerServer()
        {
            try
            {
                return ConnectionManager.Instance != null && ConnectionManager.Instance.IsServer;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Releases a disconnected player's quest protection immediately.</summary>
        /// <param name="data">The player-disconnected event data.</param>
        private static void OnPlayerDisconnected(ref ModEvents.SPlayerDisconnectedData data)
        {
            try
            {
                if (data.ClientInfo != null)
                    PpqRuntime.PlayerDisconnected(data.ClientInfo.entityId);
            }
            catch (Exception exception)
            {
                Log.Out("[PPQ] Player disconnect handler failed: " + exception.Message);
            }
        }

        /// <summary>Handles PPQ chat commands without broadcasting them to other players.</summary>
        /// <param name="data">The chat-message event data.</param>
        /// <returns>The event handling result.</returns>
        private static ModEvents.EModEventResult OnChatMessage(ref ModEvents.SChatMessageData data)
        {
            try
            {
                if (data.SenderEntityId <= 0 || string.IsNullOrWhiteSpace(data.Message))
                    return ModEvents.EModEventResult.Continue;

                if (PpqRuntime.HandleChatCommand(data.ClientInfo, data.SenderEntityId, data.Message))
                    return ModEvents.EModEventResult.StopHandlersAndVanilla;
            }
            catch (Exception exception)
            {
                Log.Out("[PPQ] Chat handler failed: " + exception.Message);
            }

            return ModEvents.EModEventResult.Continue;
        }

        /// <summary>Clears all runtime-only leases while the world is being unloaded.</summary>
        /// <param name="data">The world-shutdown event data.</param>
        private static void OnWorldShuttingDown(ref ModEvents.SWorldShuttingDownData data)
        {
            if (_runtimeInitialized)
                PpqRuntime.Shutdown();
        }

        /// <summary>Clears transient PPQ state when the game process shuts down.</summary>
        /// <param name="data">The game-shutdown event data.</param>
        private static void OnGameShutdown(ref ModEvents.SGameShutdownData data)
        {
            if (_runtimeInitialized)
                PpqRuntime.Shutdown();
        }

        /// <summary>Resolves the installed mod directory from the game Mod object or server root.</summary>
        /// <param name="modInstance">The mod instance supplied by the game.</param>
        /// <returns>The resolved PPQ mod directory.</returns>
        private static string ResolveModPath(Mod modInstance)
        {
            object? pathValue = ReflectionAccess.GetMember(modInstance, "Path", "ModPath", "FolderPath", "Directory");
            string? path = Convert.ToString(pathValue);
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path)) return path;

            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDirectory, "Mods", "POIProtectionQuest"),
                Path.Combine(Directory.GetCurrentDirectory(), "Mods", "POIProtectionQuest"),
                Path.Combine(baseDirectory, "POIProtectionQuest")
            };

            foreach (string candidate in candidates)
            {
                if (Directory.Exists(candidate)) return candidate;
            }

            return candidates[0];
        }
    }
}
