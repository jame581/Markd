using Markd.Core.Data;
using Markd.Core.Domain;
using Markd.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Markd.Core.Tests;

/// <summary>
/// Moving the pin takes two saves (the unique pin index needs the old pin cleared first). A failure in either must
/// leave the data as it was, and must not leave a half-applied change tracked for the next unrelated save to write.
/// </summary>
public sealed class PinSaveFailureTests : IDisposable
{
    private static readonly DateTime Anchor = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly FailingSave _failing = new();
    private readonly MarkdDbContext _db;
    private readonly OccasionService _occasions;

    public PinSaveFailureTests()
    {
        _connection.Open();
        _db = new MarkdDbContext(new DbContextOptionsBuilder<MarkdDbContext>()
            .UseSqlite(_connection).AddInterceptors(_failing).Options);
        _db.Database.EnsureCreated();
        _occasions = new OccasionService(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_failed_pin_move_keeps_the_old_pin(int failingSave)
    {
        var a = await _occasions.CreateAsync(new Occasion { Title = "A", AnchorDate = Anchor, IsPinned = true });
        var b = await _occasions.CreateAsync(new Occasion { Title = "B", AnchorDate = Anchor });
        var c = await _occasions.CreateAsync(new Occasion { Title = "C", AnchorDate = Anchor });

        _failing.FailSave(failingSave);
        await Assert.ThrowsAnyAsync<Exception>(() => _occasions.SetPinnedAsync(b.Id));

        Assert.Equal(new[] { "A" }, await PinnedTitlesAsync());
        // An unrelated save afterwards writes only its own change.
        var edited = (await _occasions.GetByIdAsync(c.Id))!;
        edited.Title = "C edited";
        await _occasions.UpdateAsync(edited);
        Assert.Equal(new[] { "A" }, await PinnedTitlesAsync());
        Assert.True((await _occasions.GetByIdAsync(a.Id))!.IsPinned);
        Assert.False((await _occasions.GetByIdAsync(b.Id))!.IsPinned);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_failed_undo_of_a_pinned_delete_changes_nothing(int failingSave)
    {
        var a = await _occasions.CreateAsync(new Occasion
        {
            Title = "A", AnchorDate = Anchor, IsPinned = true,
            Milestones = [new Milestone { ThresholdDays = 100, Label = "100 days" }]
        });
        var snapshot = (await _occasions.GetByIdAsync(a.Id))!;
        await _occasions.DeleteAsync(a.Id);
        await _occasions.CreateAsync(new Occasion { Title = "B", AnchorDate = Anchor, IsPinned = true });
        var c = await _occasions.CreateAsync(new Occasion { Title = "C", AnchorDate = Anchor });

        _failing.FailSave(failingSave);
        await Assert.ThrowsAnyAsync<Exception>(() => _occasions.RestoreAsync(snapshot));

        var edited = (await _occasions.GetByIdAsync(c.Id))!;
        edited.Title = "C edited";
        await _occasions.UpdateAsync(edited);
        Assert.Equal(new[] { "B" }, await PinnedTitlesAsync());
        Assert.Equal(new[] { "B", "C edited" }, (await _occasions.GetAllAsync()).Select(o => o.Title).Order().ToArray());

        // The undo still works once the failure is gone.
        var revived = await _occasions.RestoreAsync(snapshot);
        Assert.Equal(a.Id, revived.Id);
        Assert.Equal(new[] { "A" }, await PinnedTitlesAsync());
        Assert.Single((await _occasions.GetByIdAsync(a.Id))!.Milestones);
    }

    private Task<string[]> PinnedTitlesAsync() =>
        _db.Occasions.AsNoTracking().Where(o => o.IsPinned).Select(o => o.Title).ToArrayAsync();

    /// <summary>Throws from the n-th SaveChanges after <see cref="FailSave"/>, once.</summary>
    private sealed class FailingSave : SaveChangesInterceptor
    {
        private int _countdown;

        public void FailSave(int n) => _countdown = n;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_countdown > 0 && --_countdown == 0)
                throw new DbUpdateException("Simulated failure");
            return ValueTask.FromResult(result);
        }
    }
}
