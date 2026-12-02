using Markd.Core.Data;
using Markd.Core.Domain;
using Markd.Core.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Markd.Core.Tests;

public class AnchorRealignmentTests
{
    [Fact]
    public async Task Moving_west_keeps_every_occasion_on_its_calendar_day_without_an_edit()
    {
        var (db, conn) = TestDbFactory.CreateSqliteInMemoryContext();
        using var _ = conn; using var __ = db;
        var budapest = Zones.Utc(1);
        var honolulu = Zones.Utc(-10);
        var day = new DateOnly(2026, 12, 1);

        // Saved in UTC+1: the anchor is 30 Nov 23:00 UTC, which is 30 Nov in UTC-10.
        var occasions = new OccasionService(db, budapest);
        var live = await occasions.CreateAsync(new Occasion { Title = "live", AnchorDate = OccasionDates.LocalMidnightUtc(day, budapest) });
        var dead = await occasions.CreateAsync(new Occasion { Title = "dead", AnchorDate = OccasionDates.LocalMidnightUtc(day, budapest) });
        await occasions.DeleteAsync(dead.Id);
        db.ChangeTracker.Clear();
        var before = await db.Occasions.IgnoreQueryFilters().AsNoTracking().OrderBy(o => o.Id).ToListAsync(TestContext.Current.CancellationToken);
        Assert.All(before, o => Assert.Equal(day.AddDays(-1), OccasionDates.ToLocalDay(o.AnchorDate, honolulu)));

        Assert.Equal(2, AnchorRealignment.Run(db, honolulu));
        Assert.Equal(0, AnchorRealignment.Run(db, honolulu));

        var after = await db.Occasions.IgnoreQueryFilters().AsNoTracking().OrderBy(o => o.Id).ToListAsync(TestContext.Current.CancellationToken);
        Assert.All(after, o => Assert.Equal(day, OccasionDates.ToLocalDay(o.AnchorDate, honolulu)));
        Assert.All(after, o => Assert.Equal(day, o.AnchorDay));
        Assert.Equal(1, OccasionDates.GetDays(after.Single(o => o.Id == live.Id), new DateTime(2026, 12, 2), honolulu));
        Assert.Equal(before.Select(o => o.UpdatedAt), after.Select(o => o.UpdatedAt));   // not an edit to sync
        Assert.Equal(before.Select(o => o.DeletedAt), after.Select(o => o.DeletedAt));
    }

    [Fact]
    public async Task Rows_already_on_their_day_are_left_alone()
    {
        var (db, conn) = TestDbFactory.CreateSqliteInMemoryContext();
        using var _ = conn; using var __ = db;
        var zone = Zones.Utc(1);
        await new OccasionService(db, zone).CreateAsync(
            new Occasion { Title = "here", AnchorDate = OccasionDates.LocalMidnightUtc(new DateOnly(2026, 12, 1), zone) });
        db.ChangeTracker.Clear();

        Assert.Equal(0, AnchorRealignment.Run(db, zone));
    }
}
