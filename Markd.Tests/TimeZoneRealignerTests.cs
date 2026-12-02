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
            Assert.False(await realigner.OnResumedAsync());   // same zone: nothing to do
            Assert.Empty(recipient.Messages);

            zone = Utc(-10);
            Assert.True(await realigner.OnResumedAsync());
            Assert.False(await realigner.OnResumedAsync());   // handled once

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
        var resumed = realigner.OnResumedAsync();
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
