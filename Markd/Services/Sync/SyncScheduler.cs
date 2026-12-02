using CommunityToolkit.Mvvm.Messaging;
using Markd.ViewModels;

namespace Markd.Services.Sync;

/// <summary>
/// Decides when to ask the sync controller to run: app start and resume, debounced local changes, a periodic
/// timer and the device coming back online. All calls hop through the UI dispatcher.
/// </summary>
public sealed class SyncScheduler(
    ISyncController controller,
    INetworkStatus network,
    TimeProvider time,
    IUiDispatcher dispatcher,
    Func<object?, bool> isIgnoredSource)
{
    public static readonly TimeSpan LocalChangeDebounce = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan TimerInterval = TimeSpan.FromMinutes(15);

    private readonly object _gate = new();
    private ITimer? _debounce;
    private ITimer? _periodic;
    private bool _running;
    private bool _changePending;   // a local change waits for the debounce

    public void Start()
    {
        lock (_gate)
        {
            if (_running)
            {
                return;
            }

            _running = true;
            _debounce = time.CreateTimer(_ => OnDebounceElapsed(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _periodic = time.CreateTimer(_ => Fire(SyncTrigger.Timer), null, TimerInterval, TimerInterval);
        }

        WeakReferenceMessenger.Default.Register<SyncScheduler, OccasionsChangedMessage>(this, static (r, m) => r.OnLocalChange(m.Source));
        WeakReferenceMessenger.Default.Register<SyncScheduler, CategoriesChangedMessage>(this, static (r, m) => r.OnLocalChange(m.Source));
        network.BecameOnline += OnBecameOnline;
    }

    public void Stop()
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
        network.BecameOnline -= OnBecameOnline;

        lock (_gate)
        {
            _running = false;
            _changePending = false;
            _debounce?.Dispose();
            _periodic?.Dispose();
            _debounce = null;
            _periodic = null;
        }
    }

    public Task OnAppStartAsync() => RunIfStartedAsync(SyncTrigger.Start);

    public Task OnAppResumedAsync() => RunIfStartedAsync(SyncTrigger.Resume);

    private Task RunIfStartedAsync(SyncTrigger trigger)
    {
        lock (_gate)
        {
            if (!_running)
            {
                return Task.CompletedTask;
            }
        }

        return RunAsync(trigger);
    }

    private void OnLocalChange(object? source)
    {
        if (isIgnoredSource(source))
        {
            return;
        }

        lock (_gate)
        {
            if (_debounce?.Change(LocalChangeDebounce, Timeout.InfiniteTimeSpan) == true)
                _changePending = true;
        }
    }

    private void OnDebounceElapsed()
    {
        lock (_gate)
        {
            if (!_changePending)
                return;   // flushed meanwhile
            _changePending = false;
        }

        Fire(SyncTrigger.LocalChange);
    }

    /// <summary>
    /// Runs a local change still waiting for its debounce now, so an edit made just before the app goes to the
    /// background or closes is not left unsynced. The run is a <see cref="SyncTrigger.Background"/> one, so it never opens
    /// the conflict list on a window going away. Does nothing when no change is pending or the scheduler is stopped.
    /// </summary>
    public Task FlushPendingAsync()
    {
        lock (_gate)
        {
            if (!_running || !_changePending)
                return Task.CompletedTask;

            _changePending = false;
            _debounce?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        return RunAsync(SyncTrigger.Background);
    }

    private void OnBecameOnline(object? sender, EventArgs e) => Fire(SyncTrigger.Connectivity);

    private void Fire(SyncTrigger trigger)
    {
        lock (_gate)
        {
            if (!_running)
            {
                return;
            }
        }

        _ = RunAsync(trigger);
    }

    private async Task RunAsync(SyncTrigger trigger)
    {
        try
        {
            await dispatcher.InvokeAsync(() => controller.SyncNowAsync(trigger));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Sync scheduler: {trigger} run failed: {ex}");
            // The controller never throws, so only a dispatcher failure lands here and must not crash a timer callback.
        }
    }
}
