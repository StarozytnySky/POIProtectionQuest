using System;
using System.Collections.Generic;
using POIProtectionQuest.Core;

internal static class Program
{
    private static int Main()
    {
        try
        {
            RefreshKeepsLeaseAlive();
            CompletionStartsFullGracePeriod();
            DisconnectReleasesImmediately();
            ExpiryRemovesLease();
            ConflictingOwnerCannotStealLease();
            QuestTargetChangeReleasesOldPoi();
            MultipleSourcesKeepTheLatestExpiry();
            Console.WriteLine("PPQ.Core smoke tests passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static void RefreshKeepsLeaseAlive()
    {
        PoiLeaseManager manager = new PoiLeaseManager();
        DateTime now = DateTime.UtcNow;
        Add(manager, "q1", "owner-1", now);
        manager.RefreshQuestSource("q1", "poi-1", "Test POI", "owner-1", 10, Bounds(), now.AddSeconds(2), TimeSpan.FromSeconds(10));
        Assert(manager.TryFindAt(5, 5, 5, now.AddSeconds(11), out _), "Refresh should extend the lease.");
    }

    private static void CompletionStartsFullGracePeriod()
    {
        PoiLeaseManager manager = new PoiLeaseManager();
        DateTime now = DateTime.UtcNow;
        Add(manager, "q1", "owner-1", now);
        manager.EndQuestSource("q1", now.AddSeconds(3), TimeSpan.FromSeconds(10));
        Assert(manager.TryFindAt(5, 5, 5, now.AddSeconds(12), out _), "POI should remain protected for the full grace period.");
        manager.CleanupExpired(now.AddSeconds(14));
        Assert(!manager.TryFindAt(5, 5, 5, now.AddSeconds(14), out _), "POI should unlock after the grace period.");
    }

    private static void DisconnectReleasesImmediately()
    {
        PoiLeaseManager manager = new PoiLeaseManager();
        DateTime now = DateTime.UtcNow;
        Add(manager, "q1", "owner-1", now);
        Assert(manager.ReleaseOwner("owner-1") == 1, "Disconnect should release the owner's lease.");
        Assert(!manager.TryFindAt(5, 5, 5, now, out _), "Disconnected owner's POI should unlock immediately.");
    }

    private static void ExpiryRemovesLease()
    {
        PoiLeaseManager manager = new PoiLeaseManager();
        DateTime now = DateTime.UtcNow;
        Add(manager, "q1", "owner-1", now);
        manager.ReconcileSources(new HashSet<string>(), now.AddSeconds(1), TimeSpan.FromSeconds(10));
        manager.CleanupExpired(now.AddSeconds(12));
        Assert(!manager.TryFindAt(5, 5, 5, now.AddSeconds(12), out _), "Unseen source should expire after grace.");
    }

    private static void ConflictingOwnerCannotStealLease()
    {
        PoiLeaseManager manager = new PoiLeaseManager();
        DateTime now = DateTime.UtcNow;
        Add(manager, "q1", "owner-1", now);
        bool acquired = manager.RefreshQuestSource("q2", "poi-1", "Test POI", "owner-2", 20, Bounds(), now.AddSeconds(1), TimeSpan.FromSeconds(10));
        Assert(!acquired, "A second owner must not take over an occupied POI.");
    }


    private static void QuestTargetChangeReleasesOldPoi()
    {
        PoiLeaseManager manager = new PoiLeaseManager();
        DateTime now = DateTime.UtcNow;
        Add(manager, "q1", "owner-1", now);
        bool moved = manager.RefreshQuestSource("q1", "poi-2", "Second POI", "owner-1", 10,
            new PoiBounds(20, 0, 20, 30, 10, 30), now.AddSeconds(1), TimeSpan.FromSeconds(10));
        Assert(moved, "An active quest should be able to move its source lease to a newly resolved target.");
        Assert(!manager.TryFindAt(5, 5, 5, now.AddSeconds(1), out _), "The previous POI must be released when the quest target changes.");
        Assert(manager.TryFindAt(25, 5, 25, now.AddSeconds(1), out _), "The new target POI must be protected.");
    }

    private static void MultipleSourcesKeepTheLatestExpiry()
    {
        PoiLeaseManager manager = new PoiLeaseManager();
        DateTime now = DateTime.UtcNow;
        Add(manager, "q1", "owner-1", now);
        manager.RefreshQuestSource("q2", "poi-1", "Test POI", "owner-1", 10, Bounds(), now.AddSeconds(1), TimeSpan.FromSeconds(10));
        manager.EndQuestSource("q1", now.AddSeconds(2), TimeSpan.FromSeconds(10));
        manager.RefreshQuestSource("q2", "poi-1", "Test POI", "owner-1", 10, Bounds(), now.AddSeconds(5), TimeSpan.FromSeconds(10));
        Assert(manager.TryFindAt(5, 5, 5, now.AddSeconds(13), out _), "One completed quest must not shorten another active quest's lease.");
        Assert(manager.TryFindAt(5, 5, 5, now.AddSeconds(14), out _), "The active source should remain valid until its own refreshed expiry.");
    }

    private static void Add(PoiLeaseManager manager, string sourceId, string ownerId, DateTime now)
    {
        bool added = manager.RefreshQuestSource(sourceId, "poi-1", "Test POI", ownerId, 10, Bounds(), now, TimeSpan.FromSeconds(10));
        Assert(added, "Initial lease should be created.");
    }

    private static PoiBounds Bounds() => new PoiBounds(0, 0, 0, 10, 10, 10);

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
