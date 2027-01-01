using System;
using System.Linq;
using System.Reflection;
using POIProtectionQuest.Configuration;
using POIProtectionQuest.Core;
using POIProtectionQuest.Integration;

namespace POIProtectionQuest.Runtime
{
    /// <summary>Resolves player, party, ally, and administrator access for a protected POI.</summary>
    internal sealed class AccessResolver
    {
        private readonly PpqConfiguration _configuration;

        /// <summary>Initializes the access resolver.</summary>
        public AccessResolver(PpqConfiguration configuration)
        {
            _configuration = configuration;
        }

        /// <summary>Checks whether an entity may interact with a POI lease.</summary>
        public bool IsAllowed(int actorEntityId, PoiLeaseSnapshot lease, object world)
        {
            if (actorEntityId == lease.OwnerEntityId && _configuration.AllowOwner) return true;
            if (_configuration.AllowAdmins && IsAdmin(actorEntityId)) return true;

            object? ownerPlayer = FindPlayer(world, lease.OwnerEntityId);
            object? actorPlayer = FindPlayer(world, actorEntityId);
            if (ownerPlayer == null || actorPlayer == null) return false;

            if (_configuration.AllowParty && AreRelated(ownerPlayer, actorPlayer, actorEntityId,
                "IsPartyMember", "IsInParty", "IsInSameParty", "ArePartyMembers", "HasPartyMember", "IsSameParty", "ContainsMember"))
                return true;

            if (_configuration.AllowAllies && AreRelated(ownerPlayer, actorPlayer, actorEntityId,
                "IsAlly", "IsAlliedWith", "AreAllies", "IsFriend", "IsFriendWith", "IsFriendlyTo", "IsTeamMember", "IsInSameTeam"))
                return true;

            return false;
        }

        /// <summary>Checks whether a chat sender has the configured administrator permission level.</summary>
        public bool IsAdminClient(object? clientInfo)
        {
            if (!_configuration.AllowAdmins || clientInfo == null) return false;
            try
            {
                object? gameManager = GameManager.Instance;
                object? adminTools = ReflectionAccess.GetMember(gameManager, "adminTools", "AdminTools");
                object? users = ReflectionAccess.GetMember(adminTools, "Users", "users");
                if (users == null) return false;

                MethodInfo? method = users.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .FirstOrDefault(candidate => string.Equals(candidate.Name, "GetUserPermissionLevel", StringComparison.OrdinalIgnoreCase)
                        && candidate.GetParameters().Length == 1
                        && candidate.GetParameters()[0].ParameterType.IsInstanceOfType(clientInfo));
                if (method == null) return false;
                object? value = method.Invoke(users, new[] { clientInfo });
                return ReflectionAccess.TryInt(value, out int permissionLevel) && permissionLevel <= _configuration.AdminPermissionLevel;
            }
            catch (Exception exception)
            {
                Log.Out("[PPQ] Admin permission lookup failed: " + exception.Message);
                return false;
            }
        }

        /// <summary>Checks administrator status for an online player entity.</summary>
        public bool IsAdmin(int entityId)
        {
            object? clientInfo = FindClientInfo(entityId);
            return IsAdminClient(clientInfo);
        }

        private bool AreRelated(object ownerPlayer, object actorPlayer, int actorEntityId, params string[] methodNames)
        {
            if (ReflectionAccess.TryInvokeRelationship(ownerPlayer, actorPlayer, actorEntityId, methodNames)
                || ReflectionAccess.TryInvokeRelationship(actorPlayer, ownerPlayer,
                    ReflectionAccess.TryInt(ReflectionAccess.GetMember(ownerPlayer, "entityId", "EntityId"), out int ownerId) ? ownerId : 0,
                    methodNames))
            {
                return true;
            }

            if (SharesGroupIdentifier(ownerPlayer, actorPlayer, "PartyId", "PartyID", "partyId", "partyID", "TeamId", "TeamID", "teamId", "teamID"))
                return true;

            object? ownerParty = ReflectionAccess.GetMember(ownerPlayer, "Party", "party");
            object? actorParty = ReflectionAccess.GetMember(actorPlayer, "Party", "party");
            if (ownerParty != null && actorParty != null
                && (ReferenceEquals(ownerParty, actorParty)
                    || ReflectionAccess.TryInvokeRelationship(ownerParty, actorPlayer, actorEntityId, "ContainsMember", "IsMember", "HasMember")
                    || ReflectionAccess.TryInvokeRelationship(actorParty, ownerPlayer,
                        ReflectionAccess.TryInt(ReflectionAccess.GetMember(ownerPlayer, "entityId", "EntityId"), out int partyOwnerId) ? partyOwnerId : 0,
                        "ContainsMember", "IsMember", "HasMember")))
                return true;

            object? ownerData = ReflectionAccess.GetMember(ownerPlayer, "playerData", "PlayerData", "persistentPlayerData", "PersistentPlayerData");
            object? actorData = ReflectionAccess.GetMember(actorPlayer, "playerData", "PlayerData", "persistentPlayerData", "PersistentPlayerData");
            if (ownerData != null && actorData != null
                && SharesGroupIdentifier(ownerData, actorData, "PartyId", "PartyID", "partyId", "partyID", "TeamId", "TeamID", "teamId", "teamID"))
                return true;
            if (ReflectionAccess.ContainsEntity(ownerData, actorEntityId, 3)) return true;
            if (ownerData != null && actorData != null
                && (ReflectionAccess.TryInvokeRelationship(ownerData, actorData, actorEntityId,
                    "IsMember", "Contains", "HasMember", "IsPartyMember", "IsAlly", "IsAlliedWith", "IsFriend")
                    || ReflectionAccess.TryInvokeRelationship(actorData, ownerData,
                        ReflectionAccess.TryInt(ReflectionAccess.GetMember(ownerPlayer, "entityId", "EntityId"), out int ownerEntityId) ? ownerEntityId : 0,
                        "IsMember", "Contains", "HasMember", "IsPartyMember", "IsAlly", "IsAlliedWith", "IsFriend")))
                return true;

            if (_configuration.AllowParty && AreInSamePartyThroughManager(ownerPlayer, actorPlayer, actorEntityId))
                return true;
            return false;
        }

        /// <summary>Checks party membership through the game's party manager when that API is available.</summary>
        private static bool AreInSamePartyThroughManager(object ownerPlayer, object actorPlayer, int actorEntityId)
        {
            object? gameManager = GameManager.Instance;
            object? partyManager = ReflectionAccess.GetMember(gameManager, "PartyManager", "partyManager", "partySystem", "PartySystem");
            Type? managerType = ReflectionAccess.FindLoadedType("PartyManager");
            partyManager ??= ReflectionAccess.GetStaticMember(managerType, "Instance", "instance", "Current");
            if (partyManager == null) return false;

            int ownerEntityId = ReflectionAccess.TryInt(ReflectionAccess.GetMember(ownerPlayer, "entityId", "EntityId"), out int parsedOwnerId)
                ? parsedOwnerId : 0;
            string[] methodNames = { "ArePartyMembers", "IsInSameParty", "IsPartyMember", "IsInParty", "AreInSameParty" };
            foreach (MethodInfo method in partyManager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (!methodNames.Any(name => string.Equals(name, method.Name, StringComparison.OrdinalIgnoreCase))
                    || method.ReturnType != typeof(bool) || method.GetParameters().Length != 2) continue;

                ParameterInfo[] parameters = method.GetParameters();
                if (!TryBuildRelationshipArgument(parameters[0].ParameterType, ownerPlayer, ownerEntityId, out object? first)
                    || !TryBuildRelationshipArgument(parameters[1].ParameterType, actorPlayer, actorEntityId, out object? second)) continue;
                try
                {
                    if ((bool)(method.Invoke(partyManager, new[] { first, second }) ?? false)) return true;
                }
                catch { }
            }

            return false;
        }

        /// <summary>Creates a party-manager argument from a player object or its entity identifier.</summary>
        private static bool TryBuildRelationshipArgument(Type parameterType, object player, int entityId, out object? value)
        {
            if (parameterType.IsInstanceOfType(player))
            {
                value = player;
                return true;
            }
            if (parameterType == typeof(int))
            {
                value = entityId;
                return true;
            }
            if (parameterType == typeof(string))
            {
                value = entityId.ToString();
                return true;
            }
            value = null;
            return false;
        }

        /// <summary>Checks whether two players expose the same non-empty party or team identifier.</summary>
        private static bool SharesGroupIdentifier(object ownerPlayer, object actorPlayer, params string[] memberNames)
        {
            foreach (string memberName in memberNames)
            {
                object? ownerValue = ReflectionAccess.GetMember(ownerPlayer, memberName);
                object? actorValue = ReflectionAccess.GetMember(actorPlayer, memberName);
                if (ownerValue == null || actorValue == null) continue;

                string ownerToken = Convert.ToString(ownerValue) ?? string.Empty;
                string actorToken = Convert.ToString(actorValue) ?? string.Empty;
                if (string.IsNullOrWhiteSpace(ownerToken) || string.IsNullOrWhiteSpace(actorToken)) continue;
                if (ownerToken == "0" || ownerToken == "-1" || ownerToken.Equals("None", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(ownerToken, actorToken, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static object? FindPlayer(object world, int entityId)
        {
            object? dict = ReflectionAccess.GetMember(ReflectionAccess.GetMember(world, "Players", "players"), "dict", "Dict");
            return ReflectionAccess.Values(dict).FirstOrDefault(player =>
                ReflectionAccess.TryInt(ReflectionAccess.GetMember(player, "entityId", "EntityId"), out int id) && id == entityId);
        }

        private static object? FindClientInfo(int entityId)
        {
            try
            {
                object? connectionManager = ConnectionManager.Instance;
                object? clients = ReflectionAccess.GetMember(connectionManager, "Clients", "clients");
                if (clients == null) return null;
                MethodInfo? method = clients.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .FirstOrDefault(candidate => (candidate.Name == "ForEntityId" || candidate.Name == "ForEntityID" || candidate.Name == "GetClientInfo")
                        && candidate.GetParameters().Length == 1 && candidate.GetParameters()[0].ParameterType == typeof(int));
                if (method != null) return method.Invoke(clients, new object[] { entityId });
            }
            catch { }
            return null;
        }
    }
}
