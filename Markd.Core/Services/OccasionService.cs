using Markd.Core.Data;
using Markd.Core.Domain;
using Markd.Core.Localization;
using Microsoft.EntityFrameworkCore;

namespace Markd.Core.Services
{
    /// <param name="zone">The device's time zone, which fixes the calendar day of a chosen anchor. Defaults to local.</param>
    /// <param name="contextGate">Shared with the sync refresh in the app. Defaults to a gate of its own.</param>
    public class OccasionService(MarkdDbContext db, TimeZoneInfo? zone = null, UiContextGate? contextGate = null) : IOccasionService
    {
        private readonly UiContextGate gate = contextGate ?? new();

        // Read each time, not kept: the app holds this service for its lifetime and the device may change zone.
        private TimeZoneInfo Zone => zone ?? TimeZoneInfo.Local;

        public async Task<Occasion> CreateAsync(Occasion occasion)
        {
            using var entered = await gate.EnterAsync();
            occasion.CreatedAt = DateTime.UtcNow;
            occasion.AnchorDay = OccasionDates.ToLocalDay(occasion.AnchorDate, Zone);

            db.Occasions.Add(occasion);
            await SaveAsync(occasion);
            return occasion;
        }

        public async Task<Occasion> RestoreAsync(Occasion snapshot)
        {
            using var entered = await gate.EnterAsync();
            // Already live again (undo pressed twice, or a sync brought it back): nothing to restore, never a copy.
            var live = await db.Occasions.FirstOrDefaultAsync(o => o.SyncId == snapshot.SyncId);
            if (live is not null)
                return live;

            var tombstone = await db.Occasions.IgnoreQueryFilters().Include(o => o.Milestones)
                .FirstOrDefaultAsync(o => o.SyncId == snapshot.SyncId && o.DeletedAt != null);
            if (tombstone is not null)
                return await ReviveAsync(tombstone);

            var occasion = new Occasion
            {
                Title = snapshot.Title,
                Emoji = snapshot.Emoji,
                ColorHex = snapshot.ColorHex,
                IsPinned = snapshot.IsPinned,
                AnchorDate = snapshot.AnchorDate,
                AnchorDay = snapshot.AnchorDay ?? OccasionDates.ToLocalDay(snapshot.AnchorDate, Zone),
                Direction = snapshot.Direction,
                Notes = snapshot.Notes,
                CreatedAt = snapshot.CreatedAt == default ? DateTime.UtcNow : snapshot.CreatedAt,
                CategoryId = snapshot.CategoryId is { } categoryId && await db.Categories.AnyAsync(c => c.Id == categoryId)
                    ? categoryId
                    : null,
                Milestones = snapshot.Milestones
                    .Select(m => new Milestone { ThresholdDays = m.ThresholdDays, Label = m.Label, Notified = m.Notified })
                    .ToList()
            };

            db.Occasions.Add(occasion);
            await SaveAsync(occasion);
            return occasion;
        }

        /// <summary>Undo: bring the deleted record back as itself, with the milestones that were deleted with it.</summary>
        private async Task<Occasion> ReviveAsync(Occasion tombstone)
        {
            var deletedAt = tombstone.DeletedAt;
            await SaveAtomicallyAsync(async () =>
            {
                if (tombstone.IsPinned)
                {
                    // Saved on its own first: within one SaveChanges the update order is not guaranteed, and the
                    // unique pin index would reject the revived pin landing before the old one is cleared.
                    await UnpinAllAsync(tombstone.Id);
                    await db.SaveChangesAsync();
                }

                tombstone.DeletedAt = null;
                tombstone.CategoryId = tombstone.CategoryId is { } categoryId && await db.Categories.AnyAsync(c => c.Id == categoryId)
                    ? categoryId
                    : null;
                foreach (var milestone in tombstone.Milestones.Where(m => m.DeletedAt == deletedAt))
                    milestone.DeletedAt = null;

                await db.SaveChangesAsync();
            });

            // The unfiltered load also attached milestones deleted before the occasion; they stay tombstoned.
            Forget(tombstone, tombstone.Milestones.Where(m => m.DeletedAt != null).ToList());
            return tombstone;
        }

        public async Task DeleteAsync(int id)
        {
            using var entered = await gate.EnterAsync();
            var occasion = await db.Occasions.Include(o => o.Milestones).FirstOrDefaultAsync(o => o.Id == id);
            if (occasion == null)
                return;

            var milestones = occasion.Milestones.ToList();
            Tombstone(occasion, milestones, DateTime.UtcNow);
            await db.SaveChangesAsync();
            Forget(occasion, milestones);
        }

        public async Task PurgeOccasionsAsync()
        {
            using var entered = await gate.EnterAsync();
            // One transaction: a failure part way must not leave events without their milestones.
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                await db.Milestones.IgnoreQueryFilters().ExecuteDeleteAsync();
                await db.Occasions.IgnoreQueryFilters().ExecuteDeleteAsync();
                await db.Categories.IgnoreQueryFilters().Where(c => c.DeletedAt != null).ExecuteDeleteAsync();
                await transaction.CommitAsync();
            }

            DetachPurged(includeLiveCategories: false);
        }

        public async Task PurgeAllAsync()
        {
            using var entered = await gate.EnterAsync();
            // One transaction: a failure part way must not leave events without their milestones or categories.
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                await db.Milestones.IgnoreQueryFilters().ExecuteDeleteAsync();
                await db.Occasions.IgnoreQueryFilters().ExecuteDeleteAsync();
                await db.Categories.IgnoreQueryFilters().ExecuteDeleteAsync();
                await transaction.CommitAsync();
            }

            DetachPurged(includeLiveCategories: true);
        }

        /// <summary>
        /// ExecuteDelete bypasses the change tracker: detach everything it removed, or the app's long-lived context
        /// would keep serving (and could save back) rows that no longer exist.
        /// </summary>
        private void DetachPurged(bool includeLiveCategories)
        {
            foreach (var entry in db.ChangeTracker.Entries()
                         .Where(e => e.Entity is Milestone or Occasion
                                     || (e.Entity is Category c && (includeLiveCategories || c.DeletedAt != null)))
                         .ToList())
                entry.State = EntityState.Detached;
        }

        /// <summary>
        /// Soft delete. IsPinned is left alone on purpose: the pin index ignores tombstones, and undo restores
        /// the pin from the record itself.
        /// </summary>
        private static void Tombstone(Occasion occasion, IEnumerable<Milestone> milestones, DateTime now)
        {
            occasion.DeletedAt = now;
            foreach (var milestone in milestones)
                milestone.DeletedAt ??= now;
        }

        /// <summary>
        /// Query filters hide tombstones from queries but never from entities the context already tracks, and the
        /// app keeps one context for its whole session. Detach first, then drop from the parent's collection
        /// (removing a tracked required dependent from its collection would delete it).
        /// </summary>
        private void Forget(Occasion occasion, IEnumerable<Milestone> milestones)
        {
            foreach (var milestone in milestones.ToList())
            {
                db.Entry(milestone).State = EntityState.Detached;
                occasion.Milestones.Remove(milestone);
            }
        }

        public async Task<List<Occasion>> GetAllAsync()
        {
            using var entered = await gate.EnterAsync();
            return await db.Occasions
                .Include(o => o.Category)
                .Include(o => o.Milestones)
                .OrderBy(o => o.Title)
                .ToListAsync();
        }

        public async Task<Occasion?> GetByIdAsync(int id)
        {
            using var entered = await gate.EnterAsync();
            return await db.Occasions
                .Include(o => o.Category)
                .Include(o => o.Milestones)
                .FirstOrDefaultAsync(o => o.Id == id);
        }

        public int GetDays(Occasion occasion) => OccasionDates.GetDays(occasion, DateTime.Now);

        public async Task<List<(Occasion, Milestone)>> GetPendingMilestonesAsync()
        {
            using var entered = await gate.EnterAsync();
            var occasions = await db.Occasions
                .Include(o => o.Milestones)
                .ToListAsync();

            var pending = new List<(Occasion, Milestone)>();

            foreach (var occasion in occasions)
            {
                var days = GetDays(occasion);
                var hit = occasion.Milestones
                    .Where(m => !m.Notified && OccasionDates.IsMilestoneReached(occasion, m, days))
                    .OrderBy(m => m.ThresholdDays);

                foreach (var milestone in hit)
                    pending.Add((occasion, milestone));
            }

            return pending;
        }

        public async Task<IReadOnlyList<CalendarMark>> GetCalendarMarksAsync(int year, int month)
        {
            using var entered = await gate.EnterAsync();
            var monthStartLocal = DateTime.SpecifyKind(new DateTime(year, month, 1), DateTimeKind.Local);
            var monthEndLocal = monthStartLocal.AddMonths(1);
            var monthStartUtc = monthStartLocal.ToUniversalTime();
            var monthEndUtc = monthEndLocal.ToUniversalTime();

            var anchorMarks = await db.Occasions
                .AsNoTracking()
                .Where(o => o.AnchorDate >= monthStartUtc && o.AnchorDate < monthEndUtc)
                .Select(o => new
                {
                    o.Id,
                    o.Title,
                    o.Emoji,
                    o.ColorHex,
                    o.AnchorDate
                })
                .ToListAsync();

            // Milestone dates are local calendar dates (anchor date ± threshold). Adding days to the stored UTC instant
            // drifts by a day across a daylight-saving change, so the dates are computed in memory, not in SQL.
            var monthStart = DateOnly.FromDateTime(monthStartLocal);
            var monthEnd = DateOnly.FromDateTime(monthEndLocal);
            var milestoneMarks = (await db.Milestones
                    .AsNoTracking()
                    .Include(m => m.Occasion)
                    .ToListAsync())
                .Select(milestone => new
                {
                    milestone.Occasion!.Id,
                    milestone.Occasion.Title,
                    milestone.Occasion.Emoji,
                    milestone.Occasion.ColorHex,
                    Date = DateOnly.FromDateTime(OccasionDates.GetMilestoneDate(milestone.Occasion, milestone)),
                    milestone.Label,
                    milestone.ThresholdDays,
                    milestone.Notified
                })
                .Where(mark => mark.Date >= monthStart && mark.Date < monthEnd)
                .ToList();

            var marks = anchorMarks
                .Select(mark => new CalendarMark(
                    DateOnly.FromDateTime(DateTime.SpecifyKind(mark.AnchorDate, DateTimeKind.Utc).ToLocalTime()),
                    mark.Id,
                    mark.Title,
                    mark.Emoji,
                    mark.ColorHex,
                    CalendarMarkKind.Anchor,
                    null,
                    null,
                    false))
                .Concat(milestoneMarks.Select(mark => new CalendarMark(
                    mark.Date,
                    mark.Id,
                    mark.Title,
                    mark.Emoji,
                    mark.ColorHex,
                    CalendarMarkKind.Milestone,
                    mark.Label,
                    mark.ThresholdDays,
                    mark.Notified)))
                .OrderBy(mark => mark.Date)
                .ThenBy(mark => mark.Kind)
                .ThenBy(mark => mark.Title)
                .ToList();

            return marks;
        }

        public async Task<Occasion> UpdateAsync(Occasion occasion)
        {
            using var entered = await gate.EnterAsync();
            var existing = await db.Occasions
                .FirstOrDefaultAsync(o => o.Id == occasion.Id);

            if (existing == null)
                throw new InvalidOperationException(string.Format(LocalizationManager.Instance.Culture, Strings.Occasion_NotFoundById, occasion.Id));

            // Compare with the stored values: the caller may pass the tracked entity itself, already edited.
            var entry = db.Entry(existing);
            var anchorChanged = entry.Property(o => o.AnchorDate).OriginalValue != occasion.AnchorDate;
            var datesChanged = anchorChanged || entry.Property(o => o.Direction).OriginalValue != occasion.Direction;

            // The day is fixed when the date is chosen. An edit that keeps the instant keeps the day, even if this
            // device has since moved to a zone where that instant falls on another day.
            if (anchorChanged || existing.AnchorDay is null)
                existing.AnchorDay = OccasionDates.ToLocalDay(occasion.AnchorDate, Zone);

            existing.Title = occasion.Title;
            existing.Emoji = occasion.Emoji;
            existing.ColorHex = occasion.ColorHex;
            existing.AnchorDate = occasion.AnchorDate;
            existing.Direction = occasion.Direction;
            existing.Notes = occasion.Notes;
            existing.IsPinned = occasion.IsPinned;
            existing.CategoryId = occasion.CategoryId;

            // Moving the anchor or flipping the direction re-dates every milestone. Reached ones count as announced
            // (the user just chose the date, as when adding a milestone that has already passed); the rest will
            // notify again when they land.
            if (datesChanged)
            {
                await db.Entry(existing).Collection(o => o.Milestones).LoadAsync();
                var days = GetDays(existing);
                foreach (var milestone in existing.Milestones)
                    milestone.Notified = OccasionDates.IsMilestoneReached(existing, milestone, days);
            }

            await SaveAsync(existing);
            return existing;
        }

        public async Task SetPinnedAsync(int id)
        {
            using var entered = await gate.EnterAsync();
            // Look it up first: unpinning the others for a missing (or just deleted) occasion would leave those
            // changes tracked for the next unrelated save.
            var occasion = await db.Occasions.FirstOrDefaultAsync(o => o.Id == id);
            if (occasion == null)
                return;

            occasion.IsPinned = true;
            await SaveAsync(occasion);
        }

        /// <summary>
        /// Saves pending changes, and when <paramref name="occasion"/> is pinned, makes it the only pin. Clearing the
        /// old pin is saved on its own first, with this one's pin held back: within one SaveChanges EF does not order
        /// updates by the filtered unique pin index, so the new pin could land before the old one is cleared.
        /// </summary>
        private Task SaveAsync(Occasion occasion) => SaveAtomicallyAsync(async () =>
        {
            if (occasion.IsPinned)
            {
                var others = await db.Occasions.Where(o => o.IsPinned && o.Id != occasion.Id).ToListAsync();
                if (others.Count > 0)
                {
                    foreach (var other in others)
                        other.IsPinned = false;
                    occasion.IsPinned = false;
                    await db.SaveChangesAsync();
                    occasion.IsPinned = true;
                }
            }

            await db.SaveChangesAsync();
        });

        /// <summary>
        /// Runs one or more saves as one: a failure rolls them all back and forgets everything tracked, since the
        /// tracker would otherwise hold a half-applied change (an old pin cleared, a revive) for the next unrelated
        /// save to write. Callers read again by id, so a detached entity they still hold does no harm.
        /// </summary>
        private async Task SaveAtomicallyAsync(Func<Task> saves)
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            try
            {
                await saves();
                await transaction.CommitAsync();
            }
            catch
            {
                db.ChangeTracker.Clear();
                throw;
            }
        }

        public async Task<Milestone> AddMilestoneAsync(int occasionId, int thresholdDays, string label)
        {
            using var entered = await gate.EnterAsync();
            if (!await db.Occasions.AnyAsync(o => o.Id == occasionId))
                throw new InvalidOperationException(string.Format(LocalizationManager.Instance.Culture, Strings.Occasion_NotFoundById, occasionId));

            var milestone = new Milestone
            {
                OccasionId = occasionId,
                ThresholdDays = thresholdDays,
                Label = label
            };

            db.Milestones.Add(milestone);
            await db.SaveChangesAsync();
            return milestone;
        }

        public async Task RemoveMilestoneAsync(int milestoneId)
        {
            using var entered = await gate.EnterAsync();
            var milestone = await db.Milestones.Include(m => m.Occasion).FirstOrDefaultAsync(m => m.Id == milestoneId);
            if (milestone == null)
                return;

            var parent = milestone.Occasion;
            milestone.DeletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();

            db.Entry(milestone).State = EntityState.Detached;
            parent?.Milestones.Remove(milestone);
        }

        private async Task UnpinAllAsync(int? keepId = null)
        {
            var pinned = await db.Occasions
                .Where(o => o.IsPinned && (!keepId.HasValue || o.Id != keepId.Value))
                .ToListAsync();

            foreach (var occasion in pinned)
                occasion.IsPinned = false;
        }

        public async Task MarkMilestoneNotifiedAsync(int milestoneId)
        {
            using var entered = await gate.EnterAsync();
            var milestone = await db.Milestones.FirstOrDefaultAsync(m => m.Id == milestoneId);
            if (milestone is null) return;
            milestone.Notified = true;
            await db.SaveChangesAsync();
        }
    }
}
