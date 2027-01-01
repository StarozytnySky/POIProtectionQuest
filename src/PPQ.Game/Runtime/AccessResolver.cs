using System;
using System.Linq;
using System.Reflection;
using POIProtectionQuest.Configuration;
using POIProtectionQuest.Core;
using POIProtectionQuest.Integration;

namespace POIProtectionQuest.Runtime
{
    /// <summary>
    /// Resolves player, party, ally, and administrator access for a protected POI.
    /// Prefers public EntityPlayer.Party / Party.ContainsMember API (7DTD 3.5.0).
    /// </summary>
    internal sealed class AccessResolver
    {
        private readonly PpqConfiguration _configuration;

        public AccessResolver(PpqConfiguration configuration)
        {
            _configuration = configuration;
        }

        public bool IsAllowed(int actorEntityId, PoiLeaseSnapshot lease, object world)
        {
            if (actorEntityId == lease.OwnerEntityId && _configuration.AllowOwner) return true;
            if (_configuration.AllowAdmins && IsAdmin(actorEntityId)) return true;

            object? ownerPlayer = FindPlayer(world, lease.OwnerEntityId);
            object? actorPlayer = FindPlayer(world, actorEntityId);
            if (ownerPlayer == null || actorPlayer == null) return false;

            // Preferred public path: EntityPlayer.Party + Party.ContainsMember
            if (_configuration.AllowParty && AreInSamePartyPublic(ownerPlayer, actorPlayer, actorEntityId))
                return true;

            // Fallback reflective relationship checks (allies, etc.)
            if (_configuration.AllowParty && AreRelated(ownerPlayer, actorPlayer, actorEntityId,
                "IsPartyMember", "IsInParty", "IsInSameParty", "ArePartyMembers", "HasPartyMember", "IsSameParty", "ContainsMember"))
                return true;

            if (_configuration.AllowAllies && AreRelated(ownerPlayer, actorPlayer, actorEntityId,
                "IsAlly", "IsAlliedWith", "AreAllies", "IsFriend", "IsFriendWith", "IsFriendlyTo", "IsTeamMember", "IsInSameTeam"))
                return true;

            return false;
        }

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
                return TryInt(value, out int permissionLevel) && permissionLevel <= _configuration.AdminPermissionLevel;
            }
            catch (Exception exception)
            {
                Log.Out("[PPQ] Admin permission lookup failed: " + exception.Message);
                return false;
            }
        }

        public bool IsAdmin(int entityId)
        {
            object? clientInfo = FindClientInfo(entityId);
            return IsAdminClient(clientInfo);
        }

        /// <summary>
        /// Public API path for party membership (EntityPlayer.Party is a public property in 3.5.0).
        /// </summary>
        private static bool AreInSamePartyPublic(object ownerPlayer, object actorPlayer, int actorEntityId)
        {
            try
            {
                object? ownerParty = GetPublicMember(ownerPlayer, "Party");
                if (ownerParty == null) return false;

                // Party.ContainsMember exists and is public.
                MethodInfo? contains = ownerParty.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(m => string.Equals(m.Name, "ContainsMember", StringComparison.OrdinalIgnoreCase)
                        && m.GetParameters().Length == 1);
                if (contains != null)
                {
                    object? result = contains.Invoke(ownerParty, new[] { actorPlayer });
                    if (result is bool b && b) return true;
                    // Some overloads take entity id.
                    if (contains.GetParameters()[0].ParameterType == typeof(int))
                    {
                        result = contains.Invoke(ownerParty, new object[] { actorEntityId });
                        if (result is bool b2 && b2) return true;
                    }
                }

                // Also check MemberList if ContainsMember is unavailable.
                object? memberList = GetPublicMember(ownerParty, "MemberList");
                if (memberList is System.Collections.IEnumerable members)
                {
                    foreach (object? member in members)
                    {
                        if (member == null) continue;
                        if (ReferenceEquals(member, actorPlayer)) return true;
                        if (TryInt(GetPublicMember(member, "entityId") ?? ReflectionAccess.GetMember(member, "entityId", "EntityId"), out int id)
                            && id == actorEntityId) return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private bool AreRelated(object ownerPlayer, object actorPlayer, int actorEntityId, params string[] methodNames)
        {
            if (ReflectionAccess.TryInvokeRelationship(ownerPlayer, actorPlayer, actorEntityId, methodNames)
                || ReflectionAccess.TryInvokeRelationship(actorPlayer, ownerPlayer,
                    TryInt(GetPublicMember(ownerPlayer, "entityId") ?? ReflectionAccess.GetMember(ownerPlayer, "entityId", "EntityId"), out int ownerId) ? ownerId : 0,
                    methodNames))
            {
                return true;
            }

            if (SharesGroupIdentifier(ownerPlayer, actorPlayer, "PartyId", "PartyID", "partyId", "partyID", "TeamId", "TeamID", "teamId", "teamID"))
                return true;

            object? ownerParty = GetPublicMember(ownerPlayer, "Party") ?? ReflectionAccess.GetMember(ownerPlayer, "Party", "party");
            object? actorParty = GetPublicMember(actorPlayer, "Party") ?? ReflectionAccess.GetMember(actorPlayer, "Party", "party");
            if (ownerParty != null && actorParty != null
                && (ReferenceEquals(ownerParty, actorParty)
                    || ReflectionAccess.TryInvokeRelationship(ownerParty, actorPlayer, actorEntityId, "ContainsMember", "IsMember", "HasMember")
                    || ReflectionAccess.TryInvokeRelationship(actorParty, ownerPlayer,
                        TryInt(GetPublicMember(ownerPlayer, "entityId") ?? ReflectionAccess.GetMember(ownerPlayer, "entityId", "EntityId"), out int partyOwnerId) ? partyOwnerId : 0,
                        "ContainsMember", "IsMember", "HasMember")))
                return true;

            // Remaining ally / persistent-data paths stay reflective (no stable public API confirmed).
            object? ownerData = ReflectionAccess.GetMember(ownerPlayer, "playerData", "PlayerData", "persistentPlayerData", "PersistentPlayerData");
            object? actorData = ReflectionAccess.GetMember(actorPlayer, "playerData", "PlayerData", "persistentPlayerData", "PersistentPlayerData");
            if (ownerData != null && actorData != null
                && SharesGroupIdentifier(ownerData, actorData, "PartyId", "PartyID", "partyId", "partyID", "TeamId", "TeamID", "teamId", "teamID"))
                return true;
            if (ReflectionAccess.ContainsEntity(ownerData, actorEntityId, 3)) return true;

            return false;
        }

        private static bool SharesGroupIdentifier(object ownerPlayer, object actorPlayer, params string[] memberNames)
        {
            foreach (string memberName in memberNames)
            {
                object? ownerValue = GetPublicMember(ownerPlayer, memberName) ?? ReflectionAccess.GetMember(ownerPlayer, memberName);
                object? actorValue = GetPublicMember(actorPlayer, memberName) ?? ReflectionAccess.GetMember(actorPlayer, memberName);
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
            // World.Players is a public DictionaryList in 3.5.0.
            object? players = GetPublicMember(world, "Players") ?? ReflectionAccess.GetMember(world, "Players", "players");
            object? dict = GetPublicMember(players, "dict") ?? GetPublicMember(players, "Dict")
                ?? ReflectionAccess.GetMember(players, "dict", "Dict");
            return ReflectionAccess.Values(dict).FirstOrDefault(player =>
                TryInt(GetPublicMember(player, "entityId") ?? ReflectionAccess.GetMember(player, "entityId", "EntityId"), out int id) && id == entityId);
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

        private static object? GetPublicMember(object? instance, string name)
        {
            if (instance == null) return null;
            try
            {
                Type t = instance.GetType();
                PropertyInfo? p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(instance);
                FieldInfo? f = t.GetField(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (f != null) return f.GetValue(instance);
            }
            catch { }
            return null;
        }

        private static bool TryInt(object? value, out int result)
        {
            try { if (value != null) { result = Convert.ToInt32(value); return true; } } catch { }
            result = 0; return false;
        }
    }
}
