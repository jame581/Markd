using CommunityToolkit.Mvvm.Messaging;
using Markd.Core.Domain;
using Markd.Core.Localization;
using Markd.Core.Services;
using Markd.ViewModels;
#if ANDROID || IOS
using Plugin.LocalNotification;
using Plugin.LocalNotification.Core.Models;
using Plugin.LocalNotification.Core.Models.AndroidOption;
using Plugin.LocalNotification.EventArgs;
#endif

namespace Markd.Services
{
    /// <summary>
    /// Milestone alerts. While the app is open, reached milestones surface as the in-app milestone moment.
    /// On phones, upcoming milestones are also scheduled as system notifications at the chosen time of day,
    /// with OPEN and SNOOZE actions, and the schedule is rebuilt whenever occasions change. Packaged Windows
    /// builds schedule system toasts the same way. Unpackaged Windows builds have no package identity and so
    /// no scheduled toasts, which is why the daily in-app check remains the path there: it is also the
    /// documented backstop everywhere else, since Windows drops any toast whose delivery time passed while
    /// the machine was off for more than 5 minutes.
    /// </summary>
    public class NotificationService
    {
        public const int OpenActionId = 100;
        public const int SnoozeActionId = 101;
        private const int MaxScheduled = 48;
#if ANDROID || IOS
        private const string PermissionAskedKey = "notification_permission_asked";
#endif

        private readonly IOccasionService _occasionService;
        private readonly IAppSettingsService _appSettingsService;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private IDispatcherTimer? _clock;
        private DateTime _lastTick = DateTime.Now;
#if ANDROID || IOS || WINDOWS
        private CancellationTokenSource? _rescheduleDelay;
#endif

        public event EventHandler<MilestoneReachedEventArgs>? MilestoneReached;

        /// <summary>Raised when a notification (or its OPEN action) asks to show an occasion.</summary>
#pragma warning disable CS0067 // Only phones post notifications with an OPEN action; the desktop never raises it.
        public event EventHandler<int>? OpenOccasionRequested;
#pragma warning restore CS0067

        public NotificationService(IOccasionService occasionService, IAppSettingsService appSettingsService)
        {
            _occasionService = occasionService;
            _appSettingsService = appSettingsService;
#if ANDROID || IOS
            LocalNotificationCenter.Current.NotificationActionTapped += OnNotificationActionTapped;
#endif
#if ANDROID || IOS || WINDOWS
            WeakReferenceMessenger.Default.Register<NotificationService, OccasionsChangedMessage>(this, (service, message) => service.OnOccasionsChanged(message));
#endif
        }

        /// <summary>
        /// The check made when the app opens or resumes. The desktop waits for the daily check time;
        /// phones check straight away because their notifications already fired at that time.
        /// </summary>
        public async Task CheckOnOpenAsync()
        {
#if WINDOWS
            var settings = await _appSettingsService.GetAsync();
            if (DateTime.Now.TimeOfDay < settings.NotificationTimeOfDay)
                return;
#endif
            await CheckAndNotifyAsync();
        }

        /// <summary>
        /// Watches the clock while the app runs. At local midnight every view reloads its counts; the milestone
        /// check then runs at midnight on phones, or once the daily check time passes on the desktop.
        /// </summary>
        public void StartClock()
        {
            if (_clock is not null || Application.Current is null)
                return;

            _lastTick = DateTime.Now;
            _clock = Application.Current.Dispatcher.CreateTimer();
            _clock.Interval = TimeSpan.FromSeconds(30);
            _clock.Tick += OnClockTick;
            _clock.Start();
        }

        private async void OnClockTick(object? sender, EventArgs e)
        {
            var previous = _lastTick;
            var now = DateTime.Now;
            _lastTick = now;

            var dayChanged = now.Date != previous.Date;
            if (dayChanged)
                WeakReferenceMessenger.Default.Send(new OccasionsChangedMessage(null, this));

#if WINDOWS
            var settings = await _appSettingsService.GetAsync();
            var checkAt = now.Date + settings.NotificationTimeOfDay;
            if (previous < checkAt && now >= checkAt)
                await CheckAndNotifyAsync();
#else
            if (dayChanged)
                await CheckAndNotifyAsync();
#endif
        }

        /// <summary>
        /// Marks every reached-but-unannounced milestone as notified and, when alerts are on,
        /// raises <see cref="MilestoneReached"/> for each so the app can show the milestone moment.
        /// </summary>
        public async Task CheckAndNotifyAsync()
        {
            await _gate.WaitAsync();
            try
            {
                var settings = await _appSettingsService.GetAsync();
                var pending = await _occasionService.GetPendingMilestonesAsync();
                if (pending.Count == 0)
                    return;

                foreach (var (occasion, milestone) in pending)
                {
                    await _occasionService.MarkMilestoneNotifiedAsync(milestone.Id);
                    if (!settings.NotificationsEnabled)
                        continue;

                    var days = _occasionService.GetDays(occasion);
                    var next = OccasionMath.GetNextMilestone(occasion, days)?.Milestone;
                    MilestoneReached?.Invoke(this, new MilestoneReachedEventArgs(occasion, milestone, next, days));
                }

                WeakReferenceMessenger.Default.Send(new OccasionsChangedMessage(null, this));
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Rebuilds the schedule of system notifications for upcoming milestones.</summary>
        public async Task RescheduleAsync(bool requestPermission = false)
        {
#if ANDROID || IOS
            try
            {
                var center = LocalNotificationCenter.Current;
                center.CancelAll();

                var settings = await _appSettingsService.GetAsync();
                if (!settings.NotificationsEnabled)
                    return;

                var upcoming = await GetUpcomingAsync(settings);

                // The plugin schedules nothing without the permission, so ask before scheduling.
                if (!await center.AreNotificationsEnabled()
                    && MilestoneSchedule.ShouldAskPermission(
                        requestPermission, upcoming.Count > 0, Preferences.Default.Get(PermissionAskedKey, false)))
                {
                    // Set first: another rebuild can run while the system dialog is open and must not ask again.
                    Preferences.Default.Set(PermissionAskedKey, true);
                    await center.RequestNotificationPermission();

                    // Occasions may have changed while the dialog was open.
                    upcoming = await GetUpcomingAsync(settings);
                }

                foreach (var entry in upcoming)
                    await center.Show(CreateRequest(entry.Occasion, entry.Milestone, entry.When));
            }
            catch (Exception)
            {
                // Scheduling is best effort; the in-app check still runs on start and resume.
            }
#elif WINDOWS
            try
            {
                if (!Platforms.Windows.WindowsToastScheduler.IsAvailable)
                    return;

                var settings = await _appSettingsService.GetAsync();
                var upcoming = MilestoneSchedule.Upcoming(
                    await _occasionService.GetAllAsync(), settings, DateTime.Now, MaxScheduled);

                // Clear only after the awaits: two overlapping rebuilds (start plus a debounced change) would
                // otherwise both clear first and then both schedule, and Windows keeps duplicate entries.
                Platforms.Windows.WindowsToastScheduler.Clear();
                Platforms.Windows.WindowsToastScheduler.Schedule(upcoming, LocalizationManager.Instance.Culture);
            }
            catch (Exception)
            {
                // Best effort, exactly as on phones: the in-app check still runs on start and resume.
            }
#else
            await Task.CompletedTask;
#endif
        }

#if ANDROID || IOS || WINDOWS
        // Deleted, edited, restored or newly added milestones all change the schedule; a burst of changes rebuilds it once.
        private void OnOccasionsChanged(OccasionsChangedMessage message)
        {
            if (ReferenceEquals(message.Source, this))
                return;

            _rescheduleDelay?.Cancel();
            var delay = _rescheduleDelay = new CancellationTokenSource();
            _ = Task.Delay(TimeSpan.FromSeconds(1.5), delay.Token).ContinueWith(
                _ => MainThread.BeginInvokeOnMainThread(async () => await RescheduleAsync()),
                delay.Token,
                TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.Default);
        }
#endif

#if ANDROID || IOS
        private async Task<IReadOnlyList<ScheduledMilestone>> GetUpcomingAsync(AppSettings settings) =>
            MilestoneSchedule.Upcoming(await _occasionService.GetAllAsync(), settings, DateTime.Now, MaxScheduled);

        private static NotificationRequestSchedule CreateSchedule(DateTime when)
        {
            var schedule = new NotificationRequestSchedule { NotifyTime = when };
            schedule.Android.ScheduleMode = AndroidScheduleMode.InexactAllowWhileIdle;
            // The plugin drops an alert that arrives more than a minute late by default, and an inexact alarm can.
            schedule.Android.AllowedDelay = MilestoneSchedule.AllowedDelay(when);
            return schedule;
        }

        private static NotificationRequest CreateRequest(Occasion occasion, Milestone milestone, DateTime when)
        {
            var since = occasion.Direction == OccasionDirection.Since;
            var culture = LocalizationManager.Instance.Culture;
            var titleKey = since ? "Notification_TitleSince" : "Notification_TitleUntil";
            var titlePattern = Strings.ResourceManager.GetString($"{titleKey}_{Plural.Select(milestone.ThresholdDays, culture)}", culture) ?? titleKey;
            return new NotificationRequest
            {
                NotificationId = milestone.Id,
                Title = string.Format(culture, titlePattern, milestone.ThresholdDays, occasion.Emoji).Trim(),
                Description = since
                    ? string.Format(culture, Strings.Notification_DescriptionSince, occasion.Title, milestone.Label)
                    : string.Format(culture, Strings.Notification_DescriptionUntil, occasion.Title, milestone.Label, Plural.Format("Notification_DaysLeft", milestone.ThresholdDays, culture)),
                CategoryType = NotificationCategoryType.Event,
                ReturningData = occasion.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Schedule = CreateSchedule(when)
            };
        }

        private void OnNotificationActionTapped(NotificationActionEventArgs e)
        {
            if (e.Request is null)
                return;

            // Android removes a notification when its body is tapped, but not when one of its buttons is.
            if (e.ActionId is SnoozeActionId or OpenActionId)
                LocalNotificationCenter.Current.Clear(e.Request.NotificationId);

            if (e.ActionId == SnoozeActionId)
            {
                e.Request.Schedule = CreateSchedule(DateTime.Now.AddHours(1));
                _ = LocalNotificationCenter.Current.Show(e.Request);
                return;
            }

            if ((e.IsTapped || e.ActionId == OpenActionId)
                && int.TryParse(e.Request.ReturningData, out var occasionId))
            {
                MainThread.BeginInvokeOnMainThread(() => OpenOccasionRequested?.Invoke(this, occasionId));
            }
        }
#endif
    }

    public sealed record MilestoneReachedEventArgs(Occasion Occasion, Milestone Milestone, Milestone? NextMilestone, int Days);
}
