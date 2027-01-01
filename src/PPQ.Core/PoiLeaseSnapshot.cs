using System;

namespace POIProtectionQuest.Core
{
    /// <summary>Immutable view of a currently protected POI.</summary>
    public sealed class PoiLeaseSnapshot
    {
        /// <summary>Initializes a snapshot.</summary>
        public PoiLeaseSnapshot(string poiKey, string poiName, string ownerId, int ownerEntityId, PoiBounds bounds,
            DateTime expiresAtUtc, bool isManual, int activeSourceCount, bool isPhysicallyLocked)
        {
            PoiKey = poiKey;
            PoiName = poiName;
            OwnerId = ownerId;
            OwnerEntityId = ownerEntityId;
            Bounds = bounds;
            ExpiresAtUtc = expiresAtUtc;
            IsManual = isManual;
            ActiveSourceCount = activeSourceCount;
            IsPhysicallyLocked = isPhysicallyLocked;
        }

        /// <summary>Gets the unique key of the prefab instance.</summary>
        public string PoiKey { get; }
        /// <summary>Gets the display name of the POI.</summary>
        public string PoiName { get; }
        /// <summary>Gets the runtime owner identifier.</summary>
        public string OwnerId { get; }
        /// <summary>Gets the owner's entity identifier.</summary>
        public int OwnerEntityId { get; }
        /// <summary>Gets the prefab bounds.</summary>
        public PoiBounds Bounds { get; }
        /// <summary>Gets the expiry timestamp.</summary>
        public DateTime ExpiresAtUtc { get; }
        /// <summary>Gets whether this lease was created manually by an administrator.</summary>
        public bool IsManual { get; }
        /// <summary>Gets the number of quest sources currently attached to this lease.</summary>
        public int ActiveSourceCount { get; }
        /// <summary>
        /// True when the lease was created by QuestEventManager.QuestLockPOI (physical rally-marker activation)
        /// or is a manual admin lock. Journal-only fallbacks are not considered physically locked.
        /// </summary>
        public bool IsPhysicallyLocked { get; }
    }
}
