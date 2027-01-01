using System;
using System.Linq;
using POIProtectionQuest.Configuration;
using POIProtectionQuest.Core;
using POIProtectionQuest.Integration;

namespace POIProtectionQuest.Runtime
{
    /// <summary>Resolves player, party, ally, and administrator access for a protected POI.</summary>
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

            var ownerPlayer = FindPlayer(world, lease.OwnerEntityId);
            var actorPlayer = FindPlayer(world, actorEntityId);
            if (ownerPlayer == null || actorPlayer == null) return false;

            // Direct Party API
            if (_configuration.AllowParty && AreInSameParty(ownerPlayer, actorPlayer))
                return true;

            // Allies still use fallback for now (no single public API confirmed)
            if (_configuration.AllowAllies && AreAllies(ownerPlayer, actorPlayer))
                return true;

            return false;
        }

        private static bool AreInSameParty(EntityPlayer owner, EntityPlayer actor)
        {
            var party = owner.Party;
            if (party == null) return false;
            return party.ContainsMember(actor);
        }

        private static bool AreAllies(EntityPlayer owner, EntityPlayer actor)
        {
            // Keep a thin reflection fallback only for ally checks until a stable public API is confirmed
            return ReflectionAccess.TryInvokeRelationship(owner, actor, actor.entityId,
                "IsAlly", "IsAlliedWith", "AreAllies", "IsFriend");
        }

        public bool IsAdminClient(object? clientInfo)
        {
            if (!_configuration.AllowAdmins || clientInfo == null) return false;
            try
            {
                var adminTools = GameManager.Instance?.adminTools;
                var users = adminTools?.Users;
                if (users == null) return false;

                // Prefer direct call if signature matches; otherwise keep minimal reflection
                var method = users.GetType().GetMethod("GetUserPermissionLevel",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (method == null) return false;
                var value = method.Invoke(users, new[] { clientInfo });
                return value is int level && level <= _configuration.AdminPermissionLevel;
            }
            catch
            {
                return false;
            }
        }

        public bool IsAdmin(int entityId)
        {
            var clientInfo = FindClientInfo(entityId);
            return IsAdminClient(clientInfo);
        }

        private static EntityPlayer? FindPlayer(object world, int entityId)
        {
            var players = (world as World)?.Players?.dict;
            if (players == null) return null;
            return players.Values.OfType<EntityPlayer>().FirstOrDefault(p => p.entityId == entityId);
        }

        private static object? FindClientInfo(int entityId)
        {
            try
            {
                var clients = ConnectionManager.Instance?.Clients;
                if (clients == null) return null;
                // Common public method names
                return clients.ForEntityId(entityId);
            }
            catch
            {
                return null;
            }
        }
    }
}
