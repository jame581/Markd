using Markd.Core.Domain;

namespace Markd.Services
{
    /// <summary>One upcoming milestone and the local instant its alert is due.</summary>
    public sealed record ScheduledMilestone(Occasion Occasion, Milestone Milestone, DateTime When);

    /// <summary>
    /// Which milestones get a system alert, and when. Platform-free on purpose: every platform
    /// schedules the same set, and this is the part worth testing.
    /// </summary>
    public static class MilestoneSchedule
    {
        public static IReadOnlyList<ScheduledMilestone> Upcoming(
            IEnumerable<Occasion> occasions, AppSettings settings, DateTime now, int max)
        {
            if (!settings.NotificationsEnabled)
                return [];

            return occasions
                .SelectMany(o => o.Milestones
                    .Where(m => !m.Notified)
                    .Select(m => new ScheduledMilestone(
                        o, m, OccasionDates.GetMilestoneDate(o, m) + settings.NotificationTimeOfDay)))
                .Where(x => x.When > now)
                .OrderBy(x => x.When)
                .Take(max)
                .ToList();
        }

        private static readonly TimeSpan MinAllowedDelay = TimeSpan.FromHours(2);

        /// <summary>
        /// How late an alert due at <paramref name="when"/> may still be shown: for the rest of its day, since the
        /// text says "today". Android may hold an inexact alarm for an hour, so an evening alert gets at least two.
        /// </summary>
        public static TimeSpan AllowedDelay(DateTime when)
        {
            var restOfDay = when.Date.AddDays(1) - when;
            return restOfDay > MinAllowedDelay ? restOfDay : MinAllowedDelay;
        }

        /// <summary>
        /// Whether to ask the system for the notification permission: when the user changes the alert settings
        /// (<paramref name="requested"/>), and once on our own as soon as there is a milestone to alert about.
        /// </summary>
        public static bool ShouldAskPermission(bool requested, bool hasUpcoming, bool askedBefore) =>
            requested || (hasUpcoming && !askedBefore);
    }
}
