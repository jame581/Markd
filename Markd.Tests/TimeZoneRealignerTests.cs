using CommunityToolkit.Mvvm.Messaging;
using Markd.Core.Data;
using Markd.Core.Domain;
using Markd.Core.Services;
using Markd.Core.Sync;
using Markd.Services;
using Markd.Services.Sync;
using Markd.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Markd.Tests;

public class TimeZoneRealignerTests
{
    private static TimeZoneInfo Utc(int hours)
    {
        var name = hours >= 0 ? $"UTC+{hours}" : $"UTC{hours}";
        return TimeZoneInfo.CreateCustomTimeZone(name, TimeSpan.FromHours(hours), name, name);
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public Task InvokeAsync(Func<Task> action) => action();
    }

    private sealed class Recipient
    {
        public List<OccasionsChangedMessage> Messages { get; } = [];
    }

    [Fact]
    public async Task A_resume_in_a_new_zone_realigns_and_reloads_once()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var services = new ServiceCollection()
            .AddDbContext<MarkdDbContext>(o => o.UseSqlite(connection))
            .BuildServiceProvider();
        var root = services.GetRequiredService<MarkdDbContext>();
        root.Database.EnsureCreated();

        var budapest = Utc(1);
        var day = new DateOnly(2026, 12, 1);
        var saved = await new OccasionService(root, budapest).CreateAsync(
            new Occasion { Title = "trip", AnchorDate = OccasionDates.LocalMidnightUtc(day, budapest) });
        var updatedAt = saved.UpdatedAt;

        var zone = budapest;
        var realigner = new TimeZoneRealigner(services, new InlineDispatcher(), new SyncGate(), () => zone);
        realigner.Start();
        var recipient = new Recipient();
        WeakReferenceMessenger.Default.Register<Recipient, OccasionsChangedMessage>(recipient, (r, m) =>
        {
            if (m.Source is TimeZoneRealigner)   // other tests send on the same messenger
                r.Messages.Add(m);
        });
        try
        {
            Assert.False(await realigner.CheckAsync());   // same zone: nothing to do
            Assert.Empty(recipient.Messages);

            zone = Utc(-10);
            Assert.True(await realigner.CheckAsync());
            Assert.False(await realigner.CheckAsync());   // handled once

            var message = Assert.Single(recipient.Messages);
            Assert.Same(realigner, message.Source);
            Assert.Empty(root.ChangeTracker.Entries());   // the UI context reads the new instants

            var stored = await root.Occasions.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(day, OccasionDates.ToLocalDay(stored.AnchorDate, zone));
            Assert.Equal(updatedAt, stored.UpdatedAt);
        }
        finally
        {
            WeakReferenceMessenger.Default.UnregisterAll(recipient);
        }
    }

    [Fact]
    public async Task In_the_foreground_the_zone_is_checked_once_a_minute_and_a_change_is_realigned()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var services = new ServiceCollection()
            .AddDbContext<MarkdDbContext>(o => o.UseSqlite(connection))
            .BuildServiceProvider();
        var root = services.GetRequiredService<MarkdDbContext>();
        root.Database.EnsureCreated();
        var budapest = Utc(1);
        var day = new DateOnly(2026, 12, 1);
        await new OccasionService(root, budapest).CreateAsync(
            new Occasion { Title = "trip", AnchorDate = OccasionDates.LocalMidnightUtc(day, budapest) });

        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var zone = budapest;
        var reads = 0;
        var realigner = new TimeZoneRealigner(services, new InlineDispatcher(), new SyncGate(), () =>
        {
            reads++;
            return zone;
        }, time);
        realigner.Start();
        Assert.Equal(1, reads);

        time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(1, reads);   // not every second

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(await realigner.LastCheck!);   // same zone
        Assert.Equal(2, reads);

        zone = Utc(-10);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await realigner.LastCheck!);
        var stored = await root.Occasions.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(day, OccasionDates.ToLocalDay(stored.AnchorDate, zone));

        realigner.Stop();
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(3, reads);
    }

    [Fact]
    public async Task A_minute_check_still_waiting_for_a_sync_is_not_started_again()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var gate = new SyncGate();
        var reads = 0;
        var realigner = new TimeZoneRealigner(services, new InlineDispatcher(), gate, () =>
        {
            reads++;
            return Utc(1);
        }, time);
        realigner.Start();
        Assert.Equal(1, reads);

        await gate.WaitAsync(TestContext.Current.CancellationToken);   // a long sync
        time.Advance(TimeSpan.FromMinutes(1));
        var waiting = realigner.LastCheck;
        time.Advance(TimeSpan.FromMinutes(1));

        Assert.Same(waiting, realigner.LastCheck);   // the second tick was skipped
        Assert.Equal(1, reads);                      // and nothing read the zone while the sync ran

        gate.Release();
        Assert.False(await waiting!);
        Assert.Equal(2, reads);
        realigner.Stop();
    }

    [Fact]
    public async Task A_realignment_waits_for_a_running_sync()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var services = new ServiceCollection()
            .AddDbContext<MarkdDbContext>(o => o.UseSqlite(connection))
            .BuildServiceProvider();
        var root = services.GetRequiredService<MarkdDbContext>();
        root.Database.EnsureCreated();
        var budapest = Utc(1);
        var day = new DateOnly(2026, 12, 1);
        await new OccasionService(root, budapest).CreateAsync(
            new Occasion { Title = "trip", AnchorDate = OccasionDates.LocalMidnightUtc(day, budapest) });

        var gate = new SyncGate();
        var zone = budapest;
        var zoneReads = 0;
        var realigner = new TimeZoneRealigner(services, new InlineDispatcher(), gate, () =>
        {
            zoneReads++;
            return zone;
        });
        realigner.Start();
        zone = Utc(-10);

        await gate.WaitAsync(TestContext.Current.CancellationToken);   // a sync is running
        var resumed = realigner.CheckAsync();
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.False(resumed.IsCompleted);
        Assert.Equal(1, zoneReads);   // not even the zone is read while the sync runs
        var during = await root.Occasions.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(day.AddDays(-1), OccasionDates.ToLocalDay(during.AnchorDate, zone));

        gate.Release();
        Assert.True(await resumed);
        var after = await root.Occasions.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(day, OccasionDates.ToLocalDay(after.AnchorDate, zone));
    }
}
