using CommunityToolkit.Mvvm.Messaging;
using Markd.Core.Services;
using Markd.Services;
using Markd.Services.Sync;
using Markd.ViewModels;

namespace Markd
{
    public partial class App : Application
    {
        private readonly IServiceProvider _services;
        private readonly NotificationService _notificationService;
        private readonly Queue<MilestoneMoment> _moments = new();
        private bool _showingMoment;
        private bool _syncStarted;
        private Window? _window;   // the newest one

        public App(IServiceProvider services, NotificationService notificationService)
        {
            InitializeComponent();

            _services = services;
            _notificationService = notificationService;
            _notificationService.MilestoneReached += (_, e) =>
                EnqueueMoment(new MilestoneMoment(e.Occasion, e.Milestone, e.NextMilestone, e.Days));
            _notificationService.OpenOccasionRequested += (_, id) => OpenOccasion(id);
        }

        protected override Window CreateWindow(IActivationState? activationState)
        {
            // Apply the saved theme before the first page renders. SQLite access is synchronous under the hood.
            var settings = _services.GetRequiredService<IAppSettingsService>().GetAsync().GetAwaiter().GetResult();
            ThemeService.Apply(settings.Theme);
            var hadWindow = _window is not null;
            // A new window over a running app, for example when Android recreates the activity after the device
            // language changed ("system" then resolves to the new one): the view models that already exist re-render.
            if (LanguageService.Apply(settings.Language) && hadWindow)
                Dispatcher.Dispatch(() => WeakReferenceMessenger.Default.Send(new LanguageChangedMessage()));

#if WINDOWS
            var window = Desktop.DesktopWindow.Create(_services);
            window.Destroying += (_, _) => Platforms.Windows.WindowsToastActivation.Shutdown();
#else
            var window = new Window(_services.GetRequiredService<AppShell>());
#endif
            _window = window;
            window.Resumed += OnWindowResumed;
            // Android closes the window on Back but keeps the app running. The next window is neither a start nor a
            // resume, so without this the sync triggers its predecessor stopped would stay off.
            if (hadWindow)
                window.Created += OnWindowResumed;
            // An edit still inside the sync debounce is sent now: the app may not come back (or not soon).
            window.Stopped += (_, _) =>
            {
                FlushSync();
                // The once-a-minute time zone check pauses in the background; a resume checks at once.
                _services.GetRequiredService<TimeZoneRealigner>().Stop();
            };
            window.Deactivated += (_, _) => FlushSync();
            window.Destroying += (_, _) =>
            {
                FlushSync();
                // The next window may already be there, and it needs the triggers.
                if (ReferenceEquals(_window, window))
                    StopSync();
            };
            return window;
        }

        protected override async void OnStart()
        {
            base.OnStart();
            // Started first: it takes the coordinator's gate before anything yields, and a connect only stores its
            // passphrase after taking that gate, so forgetting an unlinked passphrase can never hit a new connect.
            var syncInitialized = InitializeSyncAsync();
            ShareSheet.ClearStaged();
#if WINDOWS
            // A toast click that launched the app is delivered here, once the shell exists to navigate.
            Platforms.Windows.WindowsToastActivation.Attach(OpenOccasion);
#endif
            _notificationService.StartClock();
            await _notificationService.CheckOnOpenAsync();
            await _notificationService.RescheduleAsync();
            await StartSyncAsync(syncInitialized);
        }

        private Task InitializeSyncAsync()
        {
            try
            {
                return _services.GetRequiredService<SyncCoordinator>().InitializeAsync();
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }

        /// <summary>Waits for the stored sync state, starts the triggers and runs the start-up sync. Never breaks startup.</summary>
        private async Task StartSyncAsync(Task initialized)
        {
            try
            {
                await initialized;
                var scheduler = _services.GetRequiredService<SyncScheduler>();
                scheduler.Start();
                _syncStarted = true;
                await scheduler.OnAppStartAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Starting sync failed: {ex}");
            }
        }

        /// <summary>Starts the run of a pending local change; never waits for it and never throws.</summary>
        private async void FlushSync()
        {
            if (!_syncStarted)
                return;

            try
            {
                await _services.GetRequiredService<SyncScheduler>().FlushPendingAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Flushing the pending sync failed: {ex}");
            }
        }

        private void StopSync()
        {
            try
            {
                _services.GetRequiredService<SyncScheduler>().Stop();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Stopping sync failed: {ex}");
            }
        }

        private async void OpenOccasion(int id)
        {
            await _services.GetRequiredService<IAppShellService>().GoToAsync($"{nameof(OccasionDetailPage)}?id={id}");
        }

        private async void OnWindowResumed(object? sender, EventArgs e)
        {
            try
            {
                // First: the milestone check and the sync below count days in the zone the device is in now.
                var realigner = _services.GetRequiredService<TimeZoneRealigner>();
                await realigner.CheckAsync();
                realigner.Start();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Realigning to the new time zone failed: {ex}");
            }

            await _notificationService.CheckOnOpenAsync();
            try
            {
                var scheduler = _services.GetRequiredService<SyncScheduler>();
                // A window destroyed and recreated by the platform (Android) stopped the triggers; Start is idempotent.
                if (_syncStarted)
                    scheduler.Start();
                await scheduler.OnAppResumedAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"The resume sync failed: {ex}");
            }
        }

        private void EnqueueMoment(MilestoneMoment moment)
        {
            _moments.Enqueue(moment);
            Dispatcher.Dispatch(async () =>
            {
                if (_showingMoment)
                    return;

                _showingMoment = true;
                try
                {
                    var presenter = _services.GetRequiredService<IMilestoneMomentPresenter>();
                    while (_moments.TryDequeue(out var next))
                        await presenter.ShowAsync(next);
                }
                finally
                {
                    _showingMoment = false;
                }
            });
        }
    }
}
