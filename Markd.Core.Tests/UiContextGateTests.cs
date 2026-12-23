using Markd.Core.Data;
using Markd.Core.Domain;
using Markd.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Markd.Core.Tests;

public class UiContextGateTests
{
    [Fact]
    public async Task A_refresh_waits_for_an_edit_between_its_read_and_its_save()
    {
        var pause = new PausingInterceptor();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new MarkdDbContext(new DbContextOptionsBuilder<MarkdDbContext>()
            .UseSqlite(connection).AddInterceptors(pause).Options);
        db.Database.EnsureCreated();
        var gate = new UiContextGate();
        var occasions = new OccasionService(db, contextGate: gate);
        var saved = await occasions.CreateAsync(new Occasion { Title = "Trip", AnchorDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) });

        // The edit has read the row and stops at its save; a sync refresh arrives right then.
        var resume = pause.PauseNextSave();
        var edit = occasions.UpdateAsync(new Occasion { Id = saved.Id, Title = "Trip edited", AnchorDate = saved.AnchorDate });
        await pause.Paused;
        var refresh = ClearAsync(db, gate);
        Assert.False(refresh.IsCompleted);

        resume.SetResult();
        await edit;
        await refresh;

        Assert.Equal("Trip edited", await db.Occasions.AsNoTracking().Select(o => o.Title).SingleAsync());
    }

    [Fact]
    public async Task A_service_call_waits_for_a_refresh_in_progress()
    {
        var (db, connection) = TestDbFactory.CreateSqliteInMemoryContext();
        using var _ = connection;
        using var __ = db;
        var gate = new UiContextGate();
        var categories = new CategoryService(db, gate);

        var refresh = await gate.EnterAsync();
        var read = categories.GetAllAsync();
        Assert.False(read.IsCompleted);

        refresh.Dispose();
        Assert.Empty(await read);
    }

    /// <summary>What the app's sync refresh does to the UI context.</summary>
    private static async Task ClearAsync(MarkdDbContext db, UiContextGate gate)
    {
        using (await gate.EnterAsync())
            db.ChangeTracker.Clear();
    }

    private sealed class PausingInterceptor : SaveChangesInterceptor
    {
        private TaskCompletionSource? _resume;
        private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Paused => _paused.Task;

        public TaskCompletionSource PauseNextSave()
        {
            _resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _resume;
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _resume, null) is { } resume)
            {
                _paused.SetResult();
                await resume.Task;
            }

            return result;
        }
    }
}
