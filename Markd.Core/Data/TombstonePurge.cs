using Markd.Core.Sync;
using Microsoft.EntityFrameworkCore;

namespace Markd.Core.Data
{
    /// <summary>
    /// Deleted records stay as tombstones only so the delete can reach the other synced devices. Startup removes
    /// tombstones past <see cref="SyncMerger.TombstoneRetention"/>, and on a device without sync state every one: no
    /// other device needs to learn of those deletes. A sync purges past the retention as well; this covers a device
    /// that no longer syncs. Undo within a session is unaffected, it only needs the tombstones of that session.
    /// Accepted trade-off: a device without sync state that later connects to a cloud file still holding a record it
    /// deleted locally (its delete never reached the cloud) gets that record back without a prompt. A resurrection,
    /// never a loss.
    /// </summary>
    public static class TombstonePurge
    {
        /// <summary>Returns the rows removed (milestones, occasions and categories).</summary>
        public static int Run(MarkdDbContext db, DateTime nowUtc)
        {
            var synced = db.SyncStates.AsNoTracking().Any(s => s.ProviderId != null);
            var cutoff = synced ? nowUtc - SyncMerger.TombstoneRetention : DateTime.MaxValue;

            // Milestones first: an occasion's delete would cascade them uncounted. A live milestone under a removed
            // occasion goes with it, as it would with any purge.
            using var transaction = db.Database.BeginTransaction();
            var removed = db.Milestones.IgnoreQueryFilters().Where(m => m.DeletedAt != null && m.DeletedAt < cutoff).ExecuteDelete()
                + db.Occasions.IgnoreQueryFilters().Where(o => o.DeletedAt != null && o.DeletedAt < cutoff).ExecuteDelete()
                + db.Categories.IgnoreQueryFilters().Where(c => c.DeletedAt != null && c.DeletedAt < cutoff).ExecuteDelete();
            transaction.Commit();
            return removed;
        }
    }
}
