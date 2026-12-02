using Markd.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace Markd.Core.Data
{
    /// <summary>
    /// An occasion's calendar day (<see cref="Occasion.AnchorDay"/>) is what it stands for; the stored instant
    /// (<see cref="Occasion.AnchorDate"/>) is that day's local midnight in the zone it was saved in, and is what the
    /// app counts from. After the device moves to another time zone that instant can fall on another day, so startup
    /// and a resume after a zone change move it back to the day's midnight in the current zone.
    /// </summary>
    public static class AnchorRealignment
    {
        /// <summary>Realigns every occasion with a calendar day, tombstones included. Returns rows changed; a no-op when aligned.</summary>
        public static int Run(MarkdDbContext db, TimeZoneInfo? zone = null)
        {
            zone ??= TimeZoneInfo.Local;

            // One transaction around the read and the write (SQLite takes the write lock at its start), so nothing
            // another context commits in between is overwritten with a stale day's midnight.
            using var transaction = db.Database.BeginTransaction();
            var changed = new List<Occasion>();
            foreach (var occasion in db.Occasions.IgnoreQueryFilters().Where(o => o.AnchorDay != null).ToList())
            {
                var aligned = OccasionDates.LocalMidnightUtc(occasion.AnchorDay!.Value, zone);
                if (occasion.AnchorDate == aligned)
                    continue;
                occasion.AnchorDate = aligned;
                changed.Add(occasion);
            }

            if (changed.Count == 0)
                return 0;   // the transaction rolls back: nothing was written

            // A derived value, not an edit: UpdatedAt stays, and sync carries the day, not the instant, so no other
            // device sees a change.
            var stamp = db.StampTimestamps;
            db.StampTimestamps = false;
            try
            {
                db.SaveChanges();
                transaction.Commit();
            }
            finally
            {
                db.StampTimestamps = stamp;
            }

            return changed.Count;
        }
    }
}
