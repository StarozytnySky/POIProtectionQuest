using System;
using System.Linq;
using POIProtectionQuest.Configuration;
using POIProtectionQuest.Core;
using POIProtectionQuest.Integration;

namespace POIProtectionQuest.Runtime
{
    /// <summary>Resolves player, party, ally, and administrator access.</summary>
    internal sealed class AccessResolver
    {
        private readonly PpqConfiguration _configuration;

        public AccessResolver(PpqConfiguration configuration) => _configuration = configuration;

        public bool IsAllowed(int actorEntityId, PoiLeaseSnapshot lease, object world)
        {
            // Manual leases: owner keeps access only while they remain an admin.
            if (lease.IsManual)
            {
                if (actorEntityId == lease.OwnerEntityId)
                    return _configuration.AllowAdmins && IsAdmin(actorEntityId);
                // Other admins always have access to manual locks.
                if (_configuration.AllowAdmins && IsAdmin(actorEntityId)) return true;
                return false;
            }

            // Quest leases: existing logic
            if (actorEntityId == lease.OwnerEntityId && _configuration.AllowOwner) return true;
            if (_configuration.AllowAdmins && IsAdmin(actorEntityId)) return true;

            var owner = FindPlayer(world, lease.OwnerEntityId);
            var actor = FindPlayer(world, actorEntityId);
            if (owner == null || actor == null) return false;

            if (_configuration.AllowParty && AreInSameParty(owner, actor)) return true;
            if (_configuration.AllowAllies && AreAllies(owner, actor)) return true;

            return false;
        }

        private static bool AreInSameParty(EntityPlayer owner, EntityPlayer actor)
        {
            var party = owner.Party;
            return party != null && party.ContainsMember(actor);
        }

        private static bool AreAllies(EntityPlayer owner, EntityPlayer actor)
        {
            // Thin fallback – no single stable public ally API confirmed
            return ReflectionAccess.TryInvokeRelationship(owner, actor, actor.entityId,
                "IsAlly", "IsAlliedWith", "AreAllies", "IsFriend");
        }

        public bool IsAdminClient(object? clientInfo)
        {
            if (!_configuration.AllowAdmins || clientInfo == null) return false;
            try
            {
                var users = GameManager.Instance?.adminTools?.Users;
                if (users == null)
                {
                    Log.Out("[PPQ] IsAdminClient: adminTools.Users is null");
                    return false;
                }

                // Specify exact parameter type to avoid ambiguous match
                var method = users.GetType().GetMethod(
                    "GetUserPermissionLevel",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                    null,
                    new[] { clientInfo.GetType() },
                    null);

                if (method == null)
                {
                    Log.Out("[PPQ] IsAdminClient: GetUserPermissionLevel(ClientInfo) method not found");
                    return false;
                }

                object? value = method.Invoke(users, new[] { clientInfo });
                return value is int level && level <= _configuration.AdminPermissionLevel;
            }
            catch (Exception ex)
            {
                Log.Out("[PPQ] IsAdminClient exception: " + ex.Message);
                return false;
            }
        }



        public bool IsAdmin(int entityId) => IsAdminClient(FindClientInfo(entityId));

        private static EntityPlayer? FindPlayer(object world, int entityId)
        {
            var dict = (world as World)?.Players?.dict;
            return dict?.Values.OfType<EntityPlayer>().FirstOrDefault(p => p.entityId == entityId);
        }

        private static object? FindClientInfo(int entityId)
        {
            try
            {
                return ConnectionManager.Instance?.Clients?.ForEntityId(entityId);
            }
            catch { return null; }
        }
    }
}
