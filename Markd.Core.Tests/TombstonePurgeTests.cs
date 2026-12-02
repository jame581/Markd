using Markd.Core.Data;
using Markd.Core.Domain;
using Markd.Core.Services;
using Markd.Core.Sync;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Markd.Core.Tests;

public class TombstonePurgeTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private static Occasion NewOccasion(string title) =>
        new() { Title = title, AnchorDate = DateTime.UtcNow.AddDays(-5), Direction = OccasionDirection.Since };

    /// <summary>A live occasion with a milestone, a fresh tombstone with a milestone, an old one and a deleted category.</summary>
    private static async Task SeedAsync(MarkdDbContext db)
    {
        var occasions = new OccasionService(db);
        var categories = new CategoryService(db);
        var live = await occasions.CreateAsync(NewOccasion("live"));
        await occasions.AddMilestoneAsync(live.Id, 3, "three");
        var fresh = await occasions.CreateAsync(NewOccasion("fresh"));
        await occasions.AddMilestoneAsync(fresh.Id, 3, "three");
        var old = await occasions.CreateAsync(NewOccasion("old"));
        await occasions.DeleteAsync(fresh.Id);
        await occasions.DeleteAsync(old.Id);
        var category = await categories.CreateAsync(new Category { Name = "Gone" });
        await categories.DeleteAsync(category.Id);

        var oldRow = await db.Occasions.IgnoreQueryFilters().SingleAsync(o => o.Title == "old");
        oldRow.DeletedAt = Now - SyncMerger.TombstoneRetention - TimeSpan.FromDays(1);
        foreach (var row in db.Occasions.IgnoreQueryFilters().Where(o => o.Title == "fresh"))
            row.DeletedAt = Now.AddDays(-1);
        foreach (var row in db.Milestones.IgnoreQueryFilters().Where(m => m.DeletedAt != null))
            row.DeletedAt = Now.AddDays(-1);
        foreach (var row in db.Categories.IgnoreQueryFilters())
            row.DeletedAt = Now.AddDays(-1);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Without_sync_state_every_tombstone_is_removed_and_live_data_stays()
    {
        var (db, conn) = TestDbFactory.CreateSqliteInMemoryContext();
        using var _ = conn; using var __ = db;
        await SeedAsync(db);

        var removed = TombstonePurge.Run(db, Now);

        Assert.Equal(4, removed);   // two occasions, the fresh one's milestone, the category
        Assert.Equal("live", (await db.Occasions.IgnoreQueryFilters().SingleAsync()).Title);
        Assert.Null((await db.Milestones.IgnoreQueryFilters().SingleAsync()).DeletedAt);
        Assert.Empty(db.Categories.IgnoreQueryFilters());
    }

    [Fact]
    public async Task With_sync_state_only_tombstones_past_the_retention_are_removed()
    {
        var (db, conn) = TestDbFactory.CreateSqliteInMemoryContext();
        using var _ = conn; using var __ = db;
        await SeedAsync(db);
        await new SyncStateStore(db).SaveAsync(new SyncState { ProviderId = "folder", IsConnected = false });
        db.ChangeTracker.Clear();

        var removed = TombstonePurge.Run(db, Now);

        Assert.Equal(1, removed);
        Assert.DoesNotContain(db.Occasions.IgnoreQueryFilters(), o => o.Title == "old");
        Assert.Contains(db.Occasions.IgnoreQueryFilters(), o => o.Title == "fresh" && o.DeletedAt != null);
        Assert.Equal(2, await db.Milestones.IgnoreQueryFilters().CountAsync());
        Assert.Single(db.Categories.IgnoreQueryFilters());
    }

    [Fact]
    public async Task Tombstones_left_by_a_replace_import_on_an_unsynced_device_are_removed()
    {
        var (db, conn) = TestDbFactory.CreateSqliteInMemoryContext();
        using var _ = conn; using var __ = db;
        await new OccasionService(db).CreateAsync(NewOccasion("replaced"));
        await new ImportService(db).ApplyImportAsync(new ExportModel
        {
            SchemaVersion = "1",
            Occasions = { new OccasionDto { SourceId = 1, Title = "imported", AnchorDate = DateTime.UtcNow.Date, Direction = "Since" } }
        });
        Assert.Contains(db.Occasions.IgnoreQueryFilters(), o => o.Title == "replaced" && o.DeletedAt != null);
        db.ChangeTracker.Clear();

        TombstonePurge.Run(db, DateTime.UtcNow);

        Assert.Equal("imported", (await db.Occasions.IgnoreQueryFilters().SingleAsync()).Title);
    }
}
