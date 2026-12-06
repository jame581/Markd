using CommunityToolkit.Mvvm.Messaging;
using Markd.Core.Data;
using Markd.Core.Sync;
using Markd.Services.Sync;
using Markd.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Markd.Services;

/// <summary>
/// Keeps occasions on their calendar days when the device changes time zone. Startup realigns in
/// <c>InitializeMarkdDatabase</c>; this covers a resume and, once a minute, a change while the app stays in the
/// foreground. The change only moves the stored instant, which sync does not carry, so its refresh message is not a
/// local edit (the sync scheduler ignores it). It runs under the sync gate: a sync applying a moved day between the
/// realignment's read and write would otherwise get the old day's midnight written over it, and the zone cache must not
/// change in the middle of a sync.
/// </summary>
/// <param name="currentZone">Reads the device's zone afresh. Defaults to clearing .NET's cached local zone first.</param>
/// <param name="time">Drives the once-a-minute check. Defaults to the system clock.</param>
/// <param name="contextGate">Guards the UI context, shared with the UI services. Defaults to a gate of its own.</param>
public sealed class TimeZoneRealigner(
    IServiceProvider services, IUiDispatcher dispatcher, SyncGate gate, Func<TimeZoneInfo>? currentZone = null,
    TimeProvider? time = null, UiContextGate? contextGate = null)
{
    private readonly UiContextGate _contextGate = contextGate ?? new();
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    private readonly Func<TimeZoneInfo> _currentZone = currentZone ?? ReadLocalZone;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _timerLock = new();
    private TimeZoneInfo? _zone;
    private ITimer? _timer;
    private int _checking;

    /// <summary>The check the timer started last, if any (tests await it).</summary>
    internal Task<bool>? LastCheck { get; private set; }

    /// <summary>
    /// Takes the zone the stored instants were aligned to at startup, then checks once a minute. Idempotent; the clock
    /// stops with <see cref="Stop"/>.
    /// </summary>
    public void Start()
    {
        _zone ??= _currentZone();
        lock (_timerLock)
            _timer ??= _time.CreateTimer(_ => OnTimer(), null, CheckInterval, CheckInterval);
    }

    public void Stop()
    {
        lock (_timerLock)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    /// <summary>When the zone changed since the last check, realigns the occasions and tells every view to reload.</summary>
    /// <returns>True when the zone changed.</returns>
    public async Task<bool> CheckAsync()
    {
        await gate.WaitAsync(CancellationToken.None);
        try
        {
            var zone = _currentZone();
            if (_zone is { } last && last.Id == zone.Id && last.HasSameRules(zone))
                return false;
            _zone = zone;

            await Task.Run(() =>
            {
                using var scope = services.CreateScope();
                AnchorRealignment.Run(scope.ServiceProvider.GetRequiredService<MarkdDbContext>(), zone);
            });
        }
        finally
        {
            gate.Release();
        }

        // Even with nothing realigned, "today" moved with the zone, so the counts are reloaded either way.
        await dispatcher.InvokeAsync(async () =>
        {
            // Root-resolved: the context the UI services use, which still tracks the old instants. Not in the middle
            // of a UI service call (see UiContextGate).
            using (await _contextGate.EnterAsync())
                services.GetRequiredService<MarkdDbContext>().ChangeTracker.Clear();
            WeakReferenceMessenger.Default.Send(new OccasionsChangedMessage(null, this));
        });
        return true;
    }

    /// <summary>One check at a time: a tick while the previous one waits for a long sync is skipped.</summary>
    private void OnTimer()
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1)
            return;
        LastCheck = RunTimedCheckAsync();
    }

    private async Task<bool> RunTimedCheckAsync()
    {
        try
        {
            return await CheckAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Checking the time zone failed: {ex}");
            return false;
        }
        finally
        {
            Volatile.Write(ref _checking, 0);
        }
    }

    private static TimeZoneInfo ReadLocalZone()
    {
        TimeZoneInfo.ClearCachedData();
        return TimeZoneInfo.Local;
    }
}
