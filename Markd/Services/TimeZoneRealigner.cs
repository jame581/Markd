using CommunityToolkit.Mvvm.Messaging;
using Markd.Core.Data;
using Markd.Core.Sync;
using Markd.Services.Sync;
using Markd.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Markd.Services;

/// <summary>
/// Keeps occasions on their calendar days when the device changes time zone while the app is in the background.
/// Startup realigns in <c>InitializeMarkdDatabase</c>; this covers a resume. The change only moves the stored instant,
/// which sync does not carry, so its refresh message is not a local edit (the sync scheduler ignores it). It runs under
/// the sync gate: a sync applying a moved day between the realignment's read and write would otherwise get the old
/// day's midnight written over it, and the zone cache must not change in the middle of a sync.
/// </summary>
/// <param name="currentZone">Reads the device's zone afresh. Defaults to clearing .NET's cached local zone first.</param>
public sealed class TimeZoneRealigner(
    IServiceProvider services, IUiDispatcher dispatcher, SyncGate gate, Func<TimeZoneInfo>? currentZone = null)
{
    private readonly Func<TimeZoneInfo> _currentZone = currentZone ?? ReadLocalZone;
    private TimeZoneInfo? _zone;

    /// <summary>The zone the stored instants were last aligned to: startup's.</summary>
    public void Start() => _zone ??= _currentZone();

    /// <summary>When the zone changed since the last check, realigns the occasions and tells every view to reload.</summary>
    /// <returns>True when the zone changed.</returns>
    public async Task<bool> OnResumedAsync()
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
        await dispatcher.InvokeAsync(() =>
        {
            // Root-resolved: the context the UI services use, which still tracks the old instants.
            services.GetRequiredService<MarkdDbContext>().ChangeTracker.Clear();
            WeakReferenceMessenger.Default.Send(new OccasionsChangedMessage(null, this));
            return Task.CompletedTask;
        });
        return true;
    }

    private static TimeZoneInfo ReadLocalZone()
    {
        TimeZoneInfo.ClearCachedData();
        return TimeZoneInfo.Local;
    }
}
