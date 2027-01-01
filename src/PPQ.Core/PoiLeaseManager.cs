using System;
using System.Collections.Generic;
using System.Linq;

namespace POIProtectionQuest.Core
{
    /// <summary>Manages in-memory POI leases with automatic renewal and completion grace periods.</summary>
    public sealed class PoiLeaseManager
    {
        private readonly object _sync = new object();
        private readonly Dictionary<string, Lease> _leases = new Dictionary<string, Lease>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SourceReference> _sourceIndex = new Dictionary<string, SourceReference>(StringComparer.Ordinal);

        /// <summary>Renews a quest-backed lease. A lease owned by another player is never overwritten.</summary>
        public bool RefreshQuestSource(string sourceId, string poiKey, string poiName, string ownerId,
            int ownerEntityId, PoiBounds bounds, DateTime nowUtc, TimeSpan leaseDuration)
        {
            if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("Source ID is required.", nameof(sourceId));
            if (string.IsNullOrWhiteSpace(poiKey)) throw new ArgumentException("POI key is required.", nameof(poiKey));
            if (string.IsNullOrWhiteSpace(ownerId)) throw new ArgumentException("Owner ID is required.", nameof(ownerId));
            if (bounds == null) throw new ArgumentNullException(nameof(bounds));
            if (leaseDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(leaseDuration));

            lock (_sync)
            {
                if (_sourceIndex.TryGetValue(sourceId, out SourceReference? previousReference)
                    && !string.Equals(previousReference.PoiKey, poiKey, StringComparison.OrdinalIgnoreCase))
                {
                    if (_leases.TryGetValue(previousReference.PoiKey, out Lease? previousLease))
                    {
                        previousLease.Sources.Remove(sourceId);
                        if (previousLease.Sources.Count == 0) RemoveLease(previousReference.PoiKey);
                        else UpdateLeaseExpiry(previousLease);
                    }
                    _sourceIndex.Remove(sourceId);
                }

                if (!_leases.TryGetValue(poiKey, out Lease? lease))
                {
                    lease = new Lease(poiKey, poiName, ownerId, ownerEntityId, bounds, false);
                    _leases.Add(poiKey, lease);
                }
                else if (lease.IsManual || !string.Equals(lease.OwnerId, ownerId, StringComparison.Ordinal))
                {
                    return false;
                }

                lease.PoiName = poiName;
                lease.Bounds = bounds;

                if (!lease.Sources.TryGetValue(sourceId, out SourceLease? source))
                {
                    source = new SourceLease(sourceId);
                    lease.Sources.Add(sourceId, source);
                    _sourceIndex[sourceId] = new SourceReference(poiKey, sourceId);
                }

                source.LastSeenAtUtc = nowUtc;
                source.ExpiresAtUtc = nowUtc.Add(leaseDuration);
                source.IsInGracePeriod = false;
                UpdateLeaseExpiry(lease);
                return true;
            }
        }

        /// <summary>Renews a previously resolved source when its quest remains active but its POI lookup is temporarily unavailable.</summary>
        public bool KeepAliveExistingSource(string sourceId, DateTime nowUtc, TimeSpan leaseDuration)
        {
            lock (_sync)
            {
                if (!_sourceIndex.TryGetValue(sourceId, out SourceReference? reference)
                    || !_leases.TryGetValue(reference.PoiKey, out Lease? lease)
                    || !lease.Sources.TryGetValue(sourceId, out SourceLease? source)
                    || source.IsInGracePeriod)
                {
                    return false;
                }

                source.LastSeenAtUtc = nowUtc;
                source.ExpiresAtUtc = nowUtc.Add(leaseDuration);
                UpdateLeaseExpiry(lease);
                return true;
            }
        }

        /// <summary>Starts the completion grace period for a quest source.</summary>
        public bool EndQuestSource(string sourceId, DateTime nowUtc, TimeSpan gracePeriod)
        {
            lock (_sync)
            {
                if (!_sourceIndex.TryGetValue(sourceId, out SourceReference? reference)
                    || !_leases.TryGetValue(reference.PoiKey, out Lease? lease)
                    || !lease.Sources.TryGetValue(sourceId, out SourceLease? source))
                {
                    return false;
                }

                if (!source.IsInGracePeriod)
                {
                    source.IsInGracePeriod = true;
                    source.ExpiresAtUtc = nowUtc.Add(gracePeriod);
                    UpdateLeaseExpiry(lease);
                }

                return true;
            }
        }

        /// <summary>Marks all unseen quest sources as ended and starts their grace periods.</summary>
        public void ReconcileSources(ISet<string> activeSourceIds, DateTime nowUtc, TimeSpan gracePeriod)
        {
            if (activeSourceIds == null) throw new ArgumentNullException(nameof(activeSourceIds));

            lock (_sync)
            {
                foreach (Lease lease in _leases.Values.ToArray())
                {
                    foreach (SourceLease source in lease.Sources.Values)
                    {
                        if (activeSourceIds.Contains(source.SourceId) || source.IsInGracePeriod)
                        {
                            continue;
                        }

                        source.IsInGracePeriod = true;
                        source.ExpiresAtUtc = nowUtc.Add(gracePeriod);
                    }

                    UpdateLeaseExpiry(lease);
                }
            }
        }

        /// <summary>Creates a temporary in-memory lease requested by an administrator.</summary>
        public bool AddManualLease(string poiKey, string poiName, string ownerId, int ownerEntityId,
            PoiBounds bounds, DateTime nowUtc, TimeSpan duration)
        {
            if (duration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration));

            lock (_sync)
            {
                if (_leases.ContainsKey(poiKey)) return false;
                Lease lease = new Lease(poiKey, poiName, ownerId, ownerEntityId, bounds, true)
                {
                    ExpiresAtUtc = nowUtc.Add(duration)
                };
                _leases.Add(poiKey, lease);
                return true;
            }
        }

        /// <summary>Immediately releases every lease owned by the supplied runtime owner ID.</summary>
        public int ReleaseOwner(string ownerId)
        {
            lock (_sync)
            {
                string[] keys = _leases.Values
                    .Where(lease => string.Equals(lease.OwnerId, ownerId, StringComparison.Ordinal))
                    .Select(lease => lease.PoiKey)
                    .ToArray();

                foreach (string key in keys) RemoveLease(key);
                return keys.Length;
            }
        }

        /// <summary>Immediately releases a specific POI lease. Returns false for active quest leases (admin cannot force-release them).</summary>
        public bool ReleasePoi(string poiKey)
        {
            lock (_sync)
            {
                if (!_leases.TryGetValue(poiKey, out Lease? lease)) return false;
                // Active quest leases (non-manual) cannot be force-released by admin.
                if (!lease.IsManual) return false;
                RemoveLease(poiKey);
                return true;
            }
        }

        /// <summary>Removes expired sources and leases. All data is memory-only and is cleared on process restart.</summary>
        public int CleanupExpired(DateTime nowUtc)
        {
            lock (_sync)
            {
                int removed = 0;
                foreach (Lease lease in _leases.Values.ToArray())
                {
                    foreach (SourceLease source in lease.Sources.Values.ToArray())
                    {
                        if (source.ExpiresAtUtc <= nowUtc)
                        {
                            lease.Sources.Remove(source.SourceId);
                            _sourceIndex.Remove(source.SourceId);
                        }
                    }

                    if (lease.IsManual)
                    {
                        if (lease.ExpiresAtUtc <= nowUtc)
                        {
                            RemoveLease(lease.PoiKey);
                            removed++;
                        }
                    }
                    else if (lease.Sources.Count == 0)
                    {
                        RemoveLease(lease.PoiKey);
                        removed++;
                    }
                    else
                    {
                        UpdateLeaseExpiry(lease);
                    }
                }

                return removed;
            }
        }

        /// <summary>Finds the first unexpired POI lease containing the supplied block position.</summary>
        public bool TryFindAt(int x, int y, int z, DateTime nowUtc, out PoiLeaseSnapshot? snapshot)
        {
            lock (_sync)
            {
                Lease? lease = _leases.Values.FirstOrDefault(item => item.ExpiresAtUtc > nowUtc && item.Bounds.Contains(x, y, z));
                snapshot = lease == null ? null : ToSnapshot(lease);
                return snapshot != null;
            }
        }

        /// <summary>Gets a snapshot of all current leases.</summary>
        public IReadOnlyList<PoiLeaseSnapshot> GetSnapshots(DateTime nowUtc)
        {
            lock (_sync)
            {
                return _leases.Values
                    .Where(lease => lease.ExpiresAtUtc > nowUtc)
                    .Select(ToSnapshot)
                    .OrderBy(item => item.PoiName, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
        }

        /// <summary>Clears every in-memory lease, normally when the world shuts down.</summary>
        public void Clear()
        {
            lock (_sync)
            {
                _leases.Clear();
                _sourceIndex.Clear();
            }
        }

        private void RemoveLease(string poiKey)
        {
            if (!_leases.TryGetValue(poiKey, out Lease? lease)) return;
            foreach (string sourceId in lease.Sources.Keys) _sourceIndex.Remove(sourceId);
            _leases.Remove(poiKey);
        }

        private static void UpdateLeaseExpiry(Lease lease)
        {
            lease.ExpiresAtUtc = lease.IsManual
                ? lease.ExpiresAtUtc
                : lease.Sources.Values.Max(source => source.ExpiresAtUtc);
        }

        private static PoiLeaseSnapshot ToSnapshot(Lease lease)
        {
            bool physicallyLocked = lease.IsManual
                || lease.Sources.Keys.Any(id => id.StartsWith("vanilla:", StringComparison.OrdinalIgnoreCase));
            return new PoiLeaseSnapshot(lease.PoiKey, lease.PoiName, lease.OwnerId,
                lease.OwnerEntityId, lease.Bounds, lease.ExpiresAtUtc, lease.IsManual,
                lease.Sources.Count(source => !source.Value.IsInGracePeriod),
                physicallyLocked);
        }

        private sealed class Lease
        {
            public Lease(string poiKey, string poiName, string ownerId, int ownerEntityId, PoiBounds bounds, bool isManual)
            {
                PoiKey = poiKey;
                PoiName = poiName;
                OwnerId = ownerId;
                OwnerEntityId = ownerEntityId;
                Bounds = bounds;
                IsManual = isManual;
            }

            public string PoiKey { get; }
            public string PoiName { get; set; }
            public string OwnerId { get; }
            public int OwnerEntityId { get; }
            public PoiBounds Bounds { get; set; }
            public bool IsManual { get; }
            public DateTime ExpiresAtUtc { get; set; }
            public Dictionary<string, SourceLease> Sources { get; } = new Dictionary<string, SourceLease>(StringComparer.Ordinal);
        }

        private sealed class SourceLease
        {
            public SourceLease(string sourceId) { SourceId = sourceId; }
            public string SourceId { get; }
            public DateTime LastSeenAtUtc { get; set; }
            public DateTime ExpiresAtUtc { get; set; }
            public bool IsInGracePeriod { get; set; }
        }

        private sealed class SourceReference
        {
            public SourceReference(string poiKey, string sourceId) { PoiKey = poiKey; SourceId = sourceId; }
            public string PoiKey { get; }
            public string SourceId { get; }
        }
    }
}
