using Markd.Core.Domain;
using Markd.Core.Localization;
using Markd.Core.Sync;
using Microsoft.Extensions.Logging;

namespace Markd.Services.Sync;

/// <summary>
/// What asked for a sync. <see cref="Apply"/> stands for the run that applies conflict answers, which only the
/// coordinator makes from its conflict list: <see cref="SyncCoordinator.SyncNowAsync"/> ignores it.
/// <see cref="Background"/> is a pending local change sent because the window is going away: like
/// <see cref="LocalChange"/>, except that conflicts it finds only show in the status, never as the conflict list.
/// </summary>
public enum SyncTrigger { Start, Resume, LocalChange, Timer, Manual, Connectivity, Apply, Background }

/// <summary>
/// Runs syncs for the whole app (singleton): one at a time, triggers during a run coalesce into one follow-up.
/// Maps outcomes to <see cref="Status"/> and walks the user through conflicts, connecting, passphrases, replacing the
/// cloud data and disconnecting. Core calls run off the UI thread; every seam call and <see cref="StatusChanged"/>
/// goes through <see cref="IUiDispatcher"/>.
/// </summary>
public sealed class SyncCoordinator(
    ISyncSession session,
    ICloudProviderCatalog catalog,
    IConflictResolutionService conflictResolver,
    ISyncDataRefresher refresher,
    IUiDispatcher dispatcher,
    ISyncSecretStore secrets,
    ISyncPassphrasePromptService passphrasePrompt,
    ISignInWaitService signInWait,
    IAppShellService shell,
    IFeedbackService feedback,
    ILogger<SyncCoordinator> logger) : ISyncController, ISyncLink
{
    private enum UnlockResult { Unlocked, Cancelled, ForgotIt, SignedOut, Failed }

    private static readonly SyncStatus OffStatus = new(SyncStatusKind.Off, null, 0, null, null);

    private readonly object _lock = new();

    // Serializes every core call: the sync session has one DbContext.
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Guarded by _lock.
    private TaskCompletionSource? _loopDone;
    private SyncTrigger? _followUp;
    private bool _listOpen;

    private volatile SyncStatus _status = OffStatus;
    private volatile bool _isLinked;
    private volatile IReadOnlyList<SyncConflict> _pendingConflicts = [];

    // The provider a connect is linking to, until the device is linked or the connect is abandoned.
    private volatile ICloudSyncProvider? _connecting;

    /// <summary>
    /// The connect in progress chose a new passphrase (no cloud file yet). If its first run then finds a file the
    /// passphrase does not open, another device created that file first.
    /// </summary>
    private volatile bool _connectChoseNewPassphrase;

    /// <summary>Providers whose creation failure is already logged (see <see cref="ProviderOrNull"/>).</summary>
    private readonly HashSet<string> _providerFailuresLogged = [];

    /// <summary>An interactive sign-in still running after this long counts as cancelled.</summary>
    internal TimeSpan SignInTimeout { get; set; } = TimeSpan.FromMinutes(5);

    public SyncStatus Status => _status;

    public event EventHandler? StatusChanged;

    public IReadOnlyList<SyncConflict> PendingConflicts => _pendingConflicts;

    /// <summary>Whether <see cref="SyncState.IsConnected"/> was true at the last read.</summary>
    public bool IsLinked => _isLinked;

    /// <summary>
    /// Reads every provider's stored sign-in, then builds <see cref="Status"/> from the stored sync state, without
    /// touching the network. No run starts before the accounts are read. A device that is not linked keeps no
    /// passphrase: one left by a connect that stopped at its conflicts and was never finished is forgotten. Start it
    /// before anything else at startup: it takes the gate before its first await, and a connect stores a passphrase only
    /// after taking the gate, so the forget never hits a connect of this session. Never throws.
    /// </summary>
    public async Task InitializeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await LoadAccountsAsync();
            var state = await LoadStateAsync();
            _isLinked = state.IsConnected;
            _pendingConflicts = [];
            if (!state.IsConnected)
                await ForgetUnlinkedPassphraseAsync();
            await SetStatusAsync(StatusFromStoredState(state));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Reading the sync state failed");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Syncs now, or queues one follow-up when a run is in progress. Automatic triggers are ignored when the device is
    /// not linked or waits for the user; <see cref="SyncTrigger.Manual"/> and <see cref="SyncTrigger.Start"/> always run
    /// when linked, and <see cref="SyncTrigger.Apply"/> is ignored. Completes when the run (and any follow-up) finished.
    /// Never throws: failures show as <see cref="SyncStatusKind.Failed"/>.
    /// </summary>
    public Task SyncNowAsync(SyncTrigger trigger)
    {
        TaskCompletionSource done;
        lock (_lock)
        {
            if (trigger == SyncTrigger.Apply || !ShouldRun(trigger))
                return Task.CompletedTask;

            if (_loopDone is { } running)
            {
                _followUp = Stronger(_followUp, trigger);
                return running.Task;
            }

            done = _loopDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return RunLoopAsync(trigger, done);
    }

    /// <summary>
    /// Shows the conflict list for <see cref="PendingConflicts"/>, syncing first when none are known yet. Never throws.
    /// </summary>
    public async Task OpenConflictsAsync()
    {
        if (PendingConflicts.Count == 0)
        {
            await SyncNowAsync(SyncTrigger.Manual);
            return;
        }

        try
        {
            await ResolveConflictsAsync();
        }
        catch (Exception ex)
        {
            await ShowFailureAsync(ex);
        }
    }

    /// <summary>
    /// Links this device to a provider's cloud file. Signs in first when the provider has no session, or once when the
    /// stored session is refused; a cancelled or timed-out sign-in is a quiet cancel. No file yet: asks for a new
    /// passphrase and stores it. A file: asks for its passphrase until it opens the file (nothing is stored or uploaded
    /// before that), or leads to <see cref="ReplaceCloudAsync"/> when the user forgot it. Cancelling (the sign-in, a
    /// prompt, the replace confirm or the first run) clears the stored passphrase. Then runs the first sync, which links
    /// the device. A link to a provider this build does not have is forgotten first. Never throws.
    /// </summary>
    public async Task ConnectAsync(string providerId)
    {
        ICloudSyncProvider provider;
        try
        {
            if (catalog.Get(providerId) is not { } available)
                return;
            provider = available;
        }
        catch (Exception ex)
        {
            // Creating the provider failed (a debug sync folder that is a file, say): nothing changed yet.
            logger.LogWarning("Creating the {Provider} provider failed: {Error}", providerId, ex.GetType().Name);
            await ShowErrorAsync(Strings.Sync_ConnectFailed, FailureDetail(ex));
            return;
        }

        var auth = catalog.AuthFor(providerId);
        _connectChoseNewPassphrase = false;
        try
        {
            var signedIn = false;
            if (auth is { Account: null })
            {
                if (await SignInAsync(auth, providerId, null) is null)
                {
                    await CancelConnectAsync();
                    return;
                }

                signedIn = true;
            }

            await ForgetStaleLinkAsync();

            RemoteInfo? info;
            try
            {
                info = await Task.Run(() => provider.GetInfoAsync(CancellationToken.None));
            }
            catch (SyncAuthException) when (auth is not null && !signedIn)
            {
                // The stored session was refused (revoked, or expired for good): one interactive sign-in, one retry.
                logger.LogInformation("The stored sign-in was refused, signing in again");
                if (await SignInAsync(auth, providerId, null) is null)
                {
                    await CancelConnectAsync();
                    return;
                }

                info = await Task.Run(() => provider.GetInfoAsync(CancellationToken.None));
            }

            if (info is null)
            {
                if ((await PromptAsync(PassphrasePromptKind.CreateNew, false)).Passphrase is not { } created)
                {
                    await CancelConnectAsync();
                    return;
                }

                await secrets.SetPassphraseAsync(created);
                _connectChoseNewPassphrase = true;
            }
            else
            {
                switch (await UnlockWithPromptAsync(provider, PassphrasePromptKind.EnterExisting))
                {
                    case UnlockResult.Cancelled:
                        await CancelConnectAsync();
                        return;
                    case UnlockResult.ForgotIt:
                        if (!await ReplaceCloudCoreAsync(provider))
                            await CancelConnectAsync();
                        return;
                    case UnlockResult.SignedOut:
                        await ShowErrorAsync(Strings.Sync_ConnectFailed, FailureDetail(SyncOutcome.AuthExpired));
                        if (!_isLinked)
                            await CancelConnectAsync();
                        return;
                    case UnlockResult.Failed:
                        if (!_isLinked)
                            await CancelConnectAsync();
                        return;
                }
            }

            // Until the device is linked, every run (the conflict apply and a later Resolve included) goes to this
            // provider. RunAsync forgets it once linked, or abandons the connect when a run neither links nor stops
            // at conflicts.
            _connecting = provider;
            await SyncAndResolveAsync();
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Connecting was cancelled");
            try
            {
                await CancelConnectAsync();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Cancelling the connect failed");
            }
        }
        catch (SignInFailedException ex)
        {
            logger.LogWarning("Signing in to {Provider} failed: {Error}", providerId, ex.InnerException?.GetType().Name);
            if (!_isLinked)
                _connecting = null;
            await ShowErrorAsync(Strings.Sync_ConnectFailed, FailureDetail(ex));
        }
        catch (Exception ex)
        {
            logger.LogWarning("Connecting to {Provider} failed: {Error}", providerId, ex.GetType().Name);
            if (!_isLinked)
                _connecting = null;
            await ShowErrorAsync(Strings.Sync_ConnectFailed, FailureDetail(ex));
        }
    }

    /// <summary>
    /// For a passphrase changed on another device, or none stored on this one (a restored phone): asks for it until it
    /// opens the cloud file, then syncs. A device
    /// that is signed out (a restored database brings the link without the sign-in) cannot prove a passphrase, so it
    /// goes to <see cref="SignInAgainAsync"/> instead, before asking or when the cloud refuses the sign-in. Never throws.
    /// </summary>
    public Task EnterPassphraseAsync() => EnterPassphraseCoreAsync(allowSignIn: true);

    /// <param name="allowSignIn">
    /// False when opened right after a sign-in (<see cref="SignInAgainAsync"/>): a refused sign-in then only says so,
    /// instead of signing in and prompting again in a loop.
    /// </param>
    private async Task EnterPassphraseCoreAsync(bool allowSignIn)
    {
        try
        {
            if (await LinkedProviderAsync() is not { } provider)
                return;

            if (catalog.AuthFor(provider.Id) is { Account: null })
            {
                if (allowSignIn)
                    await SignInAgainAsync();
                else
                    await ShowErrorAsync(Strings.Sync_ConnectFailed, FailureDetail(SyncOutcome.AuthExpired));
                return;
            }

            var kind = await secrets.GetPassphraseAsync() is null ? PassphrasePromptKind.EnterMissing : PassphrasePromptKind.EnterChanged;
            switch (await UnlockWithPromptAsync(provider, kind))
            {
                case UnlockResult.ForgotIt:
                    await ReplaceCloudCoreAsync(null);
                    return;
                case UnlockResult.SignedOut:
                    if (allowSignIn)
                        await SignInAgainAsync();
                    else
                        await ShowErrorAsync(Strings.Sync_ConnectFailed, FailureDetail(SyncOutcome.AuthExpired));
                    return;
                case UnlockResult.Unlocked:
                    break;
                default:
                    return;
            }
        }
        catch (Exception ex)
        {
            await ShowFailureAsync(ex);
            return;
        }

        await SyncNowAsync(SyncTrigger.Manual);
    }

    /// <summary>
    /// For <see cref="SyncStatusKind.SignInAgain"/>: an interactive sign-in for the linked provider, hinted with the
    /// stored account label. The same account resumes syncing. Another account is another cloud file: this device is
    /// disconnected first (keeping its base and the cloud data, without asking), then connects as new, so nothing
    /// syncs against the old account's base; when that connect ends without a link, the new account is signed out
    /// again. A cancelled sign-in changes nothing. A provider without a sign-in just
    /// syncs again. Never throws.
    /// </summary>
    public async Task SignInAgainAsync()
    {
        try
        {
            var state = await LoadStateUnderGateAsync();
            if (!state.IsConnected || state.ProviderId is not { } providerId || ProviderOrNull(providerId) is null)
                return;

            if (catalog.AuthFor(providerId) is not { } auth)
            {
                await SyncNowAsync(SyncTrigger.Manual);
                return;
            }

            if (await SignInAsync(auth, providerId, state.AccountLabel) is not { } account)
                return;

            if (string.Equals(account.Id, state.AccountName, StringComparison.Ordinal))
            {
                await SyncNowAsync(SyncTrigger.Manual);
                // Signed in, but this device has no passphrase that opens the file (a restored phone): ask now rather
                // than leave the user to tap "Enter passphrase" next.
                if (Status.Kind == SyncStatusKind.NeedsPassphrase)
                    await EnterPassphraseCoreAsync(allowSignIn: false);
                return;
            }

            logger.LogInformation("Signed in to another account, connecting it as a new link");
            var (result, _) = await DisconnectCoreAsync(deleteRemote: false);
            if (result.Outcome != SyncOutcome.Disconnected)
            {
                logger.LogWarning("Disconnecting the previous account failed: {Outcome} {Detail}", result.Outcome, result.Detail);
                // Still linked to the previous account: its runs must not go to the new one.
                await SignOutQuietlyAsync(auth);
                await ShowErrorAsync(Strings.Sync_ConnectFailed, Strings.Backup_UnexpectedError);
                return;
            }

            await ConnectAsync(providerId);

            // A connect that ended without a link (cancelled or abandoned, not stopped at conflicts) must not leave the
            // new account signed in, or a later Connect would silently reuse it.
            var after = await LoadStateUnderGateAsync();
            if (!after.IsConnected && _connecting is null)
                await SignOutQuietlyAsync(auth);
        }
        catch (SignInFailedException ex)
        {
            logger.LogWarning("Signing in again failed: {Error}", ex.InnerException?.GetType().Name);
            await ShowErrorAsync(Strings.Sync_ConnectFailed, FailureDetail(ex));
        }
        catch (Exception ex)
        {
            await ShowFailureAsync(ex);
        }
    }

    /// <summary>
    /// Re-encrypts the cloud data under a new passphrase. When the cloud took it but this device could not store it,
    /// the status asks for the passphrase and a hint says why. Never throws.
    /// </summary>
    public async Task ChangePassphraseAsync()
    {
        try
        {
            if ((await PromptAsync(PassphrasePromptKind.ChangeOwn, false)).Passphrase is not { } passphrase)
                return;

            var result = await RunAsync((sync, provider) => sync.ChangePassphraseAsync(provider, passphrase));
            if (result is null)
                return;

            if (IsPassphraseNotStored(result))
                await ShowErrorAsync(Strings.Sync_StatusNeedsPassphrase, Strings.Sync_PassphraseNotStored);
            else if (result.Outcome is SyncOutcome.Synced or SyncOutcome.NoChanges)
                await ShowFeedbackAsync(Strings.Sync_PassphraseChanged);
            else if (result.Outcome == SyncOutcome.NeedsConflictResolution)
                await ResolveConflictsAsync();
            else
            {
                logger.LogWarning("Changing the passphrase failed: {Outcome} {Detail}", result.Outcome, result.Detail);
                await ShowErrorAsync(Strings.Sync_PassphraseChangeFailed, FailureDetail(result.Outcome));
            }
        }
        catch (Exception ex)
        {
            await ShowFailureAsync(ex);
        }
    }

    /// <summary>
    /// Overwrites the cloud data with this device's under a new passphrase, after a destructive confirm that says the
    /// other devices add their own events back. For a forgotten passphrase or unreadable cloud data. Never throws.
    /// </summary>
    public async Task ReplaceCloudAsync()
    {
        try
        {
            await ReplaceCloudCoreAsync(null);
        }
        catch (Exception ex)
        {
            await ShowFailureAsync(ex);
        }
    }

    /// <summary>
    /// Disconnects after a confirm, then asks separately whether to delete the cloud file too (default: keep it).
    /// Local data is never touched. Once disconnected, signs this device out of that provider (never revoking, so the
    /// other devices stay signed in). Never throws.
    /// </summary>
    public async Task DisconnectAsync()
    {
        try
        {
            if (!await ConfirmAsync(Strings.Sync_DisconnectConfirmTitle, Strings.Sync_DisconnectConfirmMessage,
                    Strings.Sync_Disconnect, Strings.Common_Cancel, destructive: false))
                return;

            // Without the provider there is no cloud file to reach: disconnect and keep the base.
            var deleteRemote = false;
            if (_status.Kind != SyncStatusKind.ProviderUnavailable)
                deleteRemote = await ConfirmAsync(Strings.Sync_DeleteCloudTitle, Strings.Sync_DeleteCloudMessage,
                    Strings.Sync_DeleteCloud, Strings.Sync_KeepCloud, destructive: true);

            var (result, providerId) = await DisconnectCoreAsync(deleteRemote);
            if (result.Outcome == SyncOutcome.Disconnected)
            {
                if (providerId is not null && catalog.AuthFor(providerId) is { } auth)
                    await SignOutQuietlyAsync(auth);
                return;
            }

            logger.LogWarning("Disconnecting failed: {Outcome} {Detail}", result.Outcome, result.Detail);
            // Signed out, so the cloud file cannot be deleted: the link stays until the user signs in or keeps the file.
            await ShowErrorAsync(Strings.Sync_DisconnectFailed,
                result.Outcome == SyncOutcome.AuthExpired ? Strings.Sync_DisconnectSignInFirst : null);
        }
        catch (Exception ex)
        {
            logger.LogError("Disconnecting failed: {Error}", ex.GetType().Name);
            await ShowErrorAsync(Strings.Sync_DisconnectFailed);
        }
    }

    /// <summary>
    /// The disconnect itself, under the gate and without prompts. Returns the result and the provider id the device was
    /// linked (or connecting) to. On success the status is Off.
    /// </summary>
    private async Task<(SyncResult Result, string? ProviderId)> DisconnectCoreAsync(bool deleteRemote)
    {
        await _gate.WaitAsync();
        try
        {
            var state = await LoadStateAsync();
            var provider = (state.ProviderId is { } id ? ProviderOrNull(id) : null) ?? _connecting;
            if (provider is null)
                deleteRemote = false;
            var result = await Task.Run(() => session.Sync.DisconnectAsync(provider, deleteRemote));
            LogPassphraseNotCleared(result);
            _isLinked = (await LoadStateAsync()).IsConnected;
            if (result.Outcome == SyncOutcome.Disconnected)
            {
                _connecting = null;
                _pendingConflicts = [];
                await SetStatusAsync(OffStatus);
            }

            return (result, state.ProviderId ?? provider?.Id);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>True when a sync state row with a provider exists (linked, or disconnected with a kept base).</summary>
    public async Task<bool> HasSyncStateAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _isLinked = (await LoadStateAsync()).IsConnected;
            return await Task.Run(() => session.State.HasSyncStateAsync());
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Runs a manual sync and tells whether it ended synced. Never throws.</summary>
    public async Task<bool> TrySyncNowAsync()
    {
        await SyncNowAsync(SyncTrigger.Manual);
        return _status.Kind == SyncStatusKind.Idle;
    }

    /// <summary>
    /// Forgets the sync link before an erase (<see cref="ISyncService.ForgetLinkAsync"/>). Throws when it did not
    /// disconnect, so the caller never purges a device that is still linked.
    /// </summary>
    public async Task ForgetLinkForEraseAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var result = await Task.Run(() => session.Sync.ForgetLinkAsync());
            if (result.Outcome != SyncOutcome.Disconnected)
                throw new InvalidOperationException($"Forgetting the sync link failed: {result.Outcome} {result.Detail}");
            LogPassphraseNotCleared(result);

            _isLinked = false;
            _connecting = null;
            _pendingConflicts = [];
            await SetStatusAsync(OffStatus);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Runs the trigger and then each queued follow-up. A failing run is logged and shown as Failed; it never faults
    /// the callers waiting on this loop and never drops the follow-up.
    /// </summary>
    private async Task RunLoopAsync(SyncTrigger trigger, TaskCompletionSource done)
    {
        SyncTrigger? next = trigger;
        while (next is { } current)
        {
            try
            {
                if (ShouldRun(current))
                    await SyncAndResolveAsync(openConflicts: current != SyncTrigger.Background);
            }
            catch (Exception ex)
            {
                await ShowFailureAsync(ex);
            }

            lock (_lock)
            {
                next = _followUp;
                _followUp = null;
                if (next is null)
                    _loopDone = null;
            }
        }

        done.SetResult();
    }

    /// <summary>
    /// After an unexpected exception (not a core sync failure, which is a result): log it and never leave the status
    /// at Syncing. A cancelled run already restored its status.
    /// </summary>
    private async Task ShowFailureAsync(Exception ex)
    {
        if (ex is OperationCanceledException && _status.Kind != SyncStatusKind.Syncing)
        {
            logger.LogInformation("Sync was cancelled");
            return;
        }

        logger.LogError("Sync failed unexpectedly: {Error}", ex.GetType().Name);
        if (_status.Kind == SyncStatusKind.Off)
            return;

        _pendingConflicts = [];
        try
        {
            await SetStatusAsync(_status with { Kind = SyncStatusKind.Failed, ConflictCount = 0 });
        }
        catch (Exception statusEx)
        {
            logger.LogError(statusEx, "Showing the sync failure failed");
        }
    }

    /// <summary>Without <paramref name="openConflicts"/>, conflicts stay in the status for the user to open later.</summary>
    private async Task SyncAndResolveAsync(bool openConflicts = true)
    {
        var result = await RunAsync((sync, provider) => sync.SyncAsync(provider));
        if (openConflicts && result?.Outcome == SyncOutcome.NeedsConflictResolution)
            await ResolveConflictsAsync();
    }

    /// <summary>
    /// The destructive confirm, a new passphrase, then the replace. With <paramref name="connectingTo"/> it is the
    /// first run of a connect. False when the user cancelled the confirm or the prompt.
    /// </summary>
    private async Task<bool> ReplaceCloudCoreAsync(ICloudSyncProvider? connectingTo)
    {
        if (!await ConfirmAsync(Strings.Sync_ReplaceConfirmTitle, Strings.Sync_ReplaceConfirmMessage,
                Strings.Sync_ActionReplaceCloud, Strings.Common_Cancel, destructive: true))
            return false;

        if ((await PromptAsync(PassphrasePromptKind.CreateNew, false)).Passphrase is not { } passphrase)
            return false;

        if (connectingTo is not null)
            _connecting = connectingTo;
        var (result, abandoned) = await RunUnderGateAsync((sync, provider) => sync.ReplaceRemoteAsync(provider, passphrase));
        if (result is null || result.Outcome is SyncOutcome.Synced or SyncOutcome.NoChanges)
            return true;

        // The cloud holds the replacement, but this device could not keep its passphrase: linked, and it asks for it.
        if (!abandoned && IsPassphraseNotStored(result))
        {
            await ShowErrorAsync(Strings.Sync_StatusNeedsPassphrase, Strings.Sync_PassphraseNotStored);
            return true;
        }

        logger.LogWarning("Replacing the cloud data failed: {Outcome} {Detail}", result.Outcome, result.Detail);
        // An abandoned connect says the connect failed; otherwise the link stays and the replace is what failed.
        await ShowErrorAsync(abandoned ? Strings.Sync_ConnectFailed : Strings.Sync_ReplaceFailed, FailureDetail(result.Outcome));
        return true;
    }

    /// <summary>
    /// Asks for the passphrase of an existing cloud file until <see cref="ISyncService.UnlockAsync"/> accepts it,
    /// showing the previous failure on each retry. Any outcome other than a wrong passphrase ends the loop, a refused
    /// sign-in without feedback (the caller decides). When the
    /// file is gone (<see cref="SyncOutcome.NoCloudFile"/>), the typed passphrase proved nothing: asks for a new one
    /// typed twice and stores that.
    /// </summary>
    private async Task<UnlockResult> UnlockWithPromptAsync(ICloudSyncProvider provider, PassphrasePromptKind kind)
    {
        var failed = false;
        while (true)
        {
            var answer = await PromptAsync(kind, failed);
            if (answer.ForgotIt)
                return UnlockResult.ForgotIt;
            if (answer.Passphrase is not { } passphrase)
                return UnlockResult.Cancelled;

            SyncResult result;
            await _gate.WaitAsync();
            try
            {
                result = await Task.Run(() => session.Sync.UnlockAsync(provider, passphrase));
            }
            finally
            {
                _gate.Release();
            }

            switch (result.Outcome)
            {
                case SyncOutcome.NoChanges or SyncOutcome.Synced:
                    return UnlockResult.Unlocked;
                case SyncOutcome.NoCloudFile:
                    if ((await PromptAsync(PassphrasePromptKind.CreateNew, false)).Passphrase is not { } created)
                        return UnlockResult.Cancelled;
                    await secrets.SetPassphraseAsync(created);
                    _connectChoseNewPassphrase = true;
                    return UnlockResult.Unlocked;
                case SyncOutcome.WrongPassphrase:
                    failed = true;
                    continue;
                case SyncOutcome.AuthExpired:
                    logger.LogInformation("Unlocking needs a new sign-in");
                    return UnlockResult.SignedOut;
                default:
                    logger.LogWarning("Unlocking failed: {Outcome} {Detail}", result.Outcome, result.Detail);
                    await ShowErrorAsync(Strings.Sync_ConnectFailed, FailureDetail(result.Outcome));
                    return UnlockResult.Failed;
            }
        }
    }

    /// <summary>Why a connect or unlock failed, in the user's words.</summary>
    private static string FailureDetail(SyncOutcome outcome) => outcome switch
    {
        SyncOutcome.Offline => Strings.Sync_FailOffline,
        SyncOutcome.RemoteUnreadable => Strings.Sync_StatusUnreadable,
        SyncOutcome.RemoteTooNew => Strings.Sync_StatusUpdateApp,
        SyncOutcome.AuthExpired => Strings.Sync_StatusSignInAgain,
        SyncOutcome.WrongPassphrase or SyncOutcome.NeedsPassphrase => Strings.Sync_FailWrongPassphrase,
        _ => Strings.Backup_UnexpectedError,
    };

    /// <summary>
    /// The linked provider, or null when this build lacks it or it cannot be created: either way the link stays and the
    /// status says the provider is unavailable, instead of the failure escaping to the UI thread.
    /// </summary>
    private ICloudSyncProvider? ProviderOrNull(string providerId)
    {
        try
        {
            var provider = catalog.Get(providerId);
            lock (_providerFailuresLogged)
                _providerFailuresLogged.Remove(providerId);
            return provider;
        }
        catch (Exception ex)
        {
            // Tried again on every run (a fixed folder then works), but logged once until it next succeeds: the status
            // is rebuilt often.
            bool first;
            lock (_providerFailuresLogged)
                first = _providerFailuresLogged.Add(providerId);
            if (first)
                logger.LogWarning("Creating the {Provider} provider failed: {Error}", providerId, ex.GetType().Name);
            return null;
        }
    }

    private static string FailureDetail(Exception ex) => ex switch
    {
        SignInFailedException { InnerException: SignInMissingPermissionException } => Strings.Sync_SignInMissingPermission,
        SignInFailedException => Strings.Sync_SignInFailedDetail,
        SyncOfflineException => FailureDetail(SyncOutcome.Offline),
        SyncAuthException => FailureDetail(SyncOutcome.AuthExpired),
        _ => Strings.Backup_UnexpectedError,
    };

    /// <summary>
    /// A cancelled connect on a device that is not linked leaves nothing behind: no provider being connected (an
    /// earlier connect that stopped at conflicts included), no passphrase, and the status shows Off. A linked device
    /// keeps its link and its passphrase.
    /// </summary>
    private async Task CancelConnectAsync()
    {
        if (_isLinked)
            return;

        _connecting = null;
        _pendingConflicts = [];
        await secrets.SetPassphraseAsync(null);
        await SetStatusAsync(OffStatus);
    }

    /// <summary>
    /// A device linked to a provider this build does not have shows Off and drops every run, so a connect would be
    /// silently ignored: forget that link before connecting.
    /// </summary>
    private async Task ForgetStaleLinkAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var state = await LoadStateAsync();
            _isLinked = state.IsConnected;
            if (!state.IsConnected || (state.ProviderId is { } id && ProviderOrNull(id) is not null))
                return;

            var result = await Task.Run(() => session.Sync.ForgetLinkAsync());
            if (result.Outcome != SyncOutcome.Disconnected)
                throw new InvalidOperationException($"Forgetting the stale sync link failed: {result.Outcome} {result.Detail}");

            _isLinked = false;
            _pendingConflicts = [];
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ICloudSyncProvider?> LinkedProviderAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var state = await LoadStateAsync();
            _isLinked = state.IsConnected;
            return state.IsConnected && state.ProviderId is { } id ? ProviderOrNull(id) : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SyncState> LoadStateUnderGateAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var state = await LoadStateAsync();
            _isLinked = state.IsConnected;
            return state;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ForgetUnlinkedPassphraseAsync()
    {
        try
        {
            if (await secrets.GetPassphraseAsync() is not null)
            {
                logger.LogInformation("Forgetting the passphrase of a connect that was never finished");
                await secrets.SetPassphraseAsync(null);
            }
        }
        catch (Exception ex)
        {
            // Tried again on the next start; the status must still show.
            logger.LogWarning("Forgetting the passphrase failed: {Error}", ex.GetType().Name);
        }
    }

    /// <summary>Reads each provider's stored sign-in once (providers may share one).</summary>
    private async Task LoadAccountsAsync()
    {
        foreach (var auth in catalog.Available.Select(o => catalog.AuthFor(o.Id)).OfType<ICloudAuthService>().Distinct())
        {
            try
            {
                await auth.LoadAsync();
            }
            catch (Exception ex)
            {
                // LoadAsync never throws by contract; a broken one must not stop the others or the status. Only the
                // type is logged: auth messages may carry the account's email.
                logger.LogError("Reading a stored sign-in failed: {Error}", ex.GetType().Name);
            }
        }
    }

    /// <summary>Signs this device out of a provider (never revoking). SignOutAsync never throws by contract.</summary>
    private async Task SignOutQuietlyAsync(ICloudAuthService auth)
    {
        try
        {
            await auth.SignOutAsync();
        }
        catch (Exception ex)
        {
            // Only the type: auth messages may carry the account's email.
            logger.LogWarning("Signing out failed: {Error}", ex.GetType().Name);
        }
    }

    /// <summary>
    /// The interactive sign-in, outside the gate and through the dispatcher: behind the waiting panel when it leaves
    /// the app, and cancelled after <see cref="SignInTimeout"/>. Null when cancelled or timed out. Any other failure
    /// is a <see cref="SignInFailedException"/>.
    /// </summary>
    private async Task<CloudAccount?> SignInAsync(ICloudAuthService auth, string providerId, string? loginHint)
    {
        var providerName = catalog.DisplayNameOf(providerId) ?? providerId;
        CloudAccount? account = null;
        try
        {
            await dispatcher.InvokeAsync(async () => account = auth.SignInLeavesApp
                ? await signInWait.RunAsync(providerName, ct => SignInWithTimeoutAsync(auth, loginHint, ct))
                : await SignInWithTimeoutAsync(auth, loginHint, CancellationToken.None));
        }
        catch (OperationCanceledException)
        {
            account = null;
        }
        catch (Exception ex)
        {
            throw new SignInFailedException(ex);
        }

        if (account is null)
            logger.LogInformation("Signing in to {Provider} was cancelled or timed out", providerId);
        return account;
    }

    private async Task<CloudAccount?> SignInWithTimeoutAsync(ICloudAuthService auth, string? loginHint, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SignInTimeout);
        try
        {
            return await auth.SignInAsync(loginHint, timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>An interactive sign-in failed (it was not cancelled).</summary>
    private sealed class SignInFailedException(Exception inner) : Exception("Signing in failed.", inner);

    private async Task<PassphrasePromptResult> PromptAsync(PassphrasePromptKind kind, bool previousAttemptFailed)
    {
        var result = new PassphrasePromptResult(null, false);
        await dispatcher.InvokeAsync(async () => result = await passphrasePrompt.PromptAsync(kind, previousAttemptFailed));
        return result;
    }

    private async Task<bool> ConfirmAsync(string title, string message, string accept, string cancel, bool destructive)
    {
        var confirmed = false;
        await dispatcher.InvokeAsync(async () =>
            confirmed = await shell.DisplayAlertAsync(title, message, accept, cancel, destructive));
        return confirmed;
    }

    private Task ShowFeedbackAsync(string title, string? detail = null) =>
        dispatcher.InvokeAsync(() => feedback.ShowAsync(title, detail));

    private Task ShowErrorAsync(string title, string? detail = null) =>
        dispatcher.InvokeAsync(() => feedback.ShowErrorAsync(title, detail));

    /// <summary>The link is gone; a passphrase left in the store is forgotten at the next start (InitializeAsync).</summary>
    private void LogPassphraseNotCleared(SyncResult result)
    {
        if (result is { Outcome: SyncOutcome.Disconnected, Detail: SyncResult.PassphraseNotClearedDetail })
            logger.LogWarning("Disconnected, but the sync passphrase could not be cleared from this device");
    }

    private static bool IsPassphraseNotStored(SyncResult result) =>
        result is { Outcome: SyncOutcome.Failed, Detail: SyncResult.PassphraseNotStoredDetail };

    /// <summary>
    /// The conflict loop: show the list, apply the answers, and show it again when applying finds new conflicts.
    /// Only one list is open at a time; a run that finds conflicts meanwhile just updates <see cref="PendingConflicts"/>.
    /// </summary>
    private async Task ResolveConflictsAsync()
    {
        lock (_lock)
        {
            if (_listOpen)
                return;
            _listOpen = true;
        }

        try
        {
            while (PendingConflicts is { Count: > 0 } conflicts)
            {
                IReadOnlyList<ConflictResolution>? answers = null;
                await dispatcher.InvokeAsync(async () => answers = await conflictResolver.ResolveAsync(conflicts));
                if (answers is null)
                    return;   // Later: the status stays Conflicts

                var result = await RunAsync((sync, provider) => sync.SyncAsync(provider, answers));
                if (result?.Outcome != SyncOutcome.NeedsConflictResolution)
                    return;
            }
        }
        finally
        {
            lock (_lock)
                _listOpen = false;
        }
    }

    /// <summary>
    /// Runs one core operation under the gate: re-reads the sync state, drops the run when the device is neither
    /// linked nor being connected (<see cref="_connecting"/>) or this build has no such provider, refreshes the UI
    /// when local data changed, and updates <see cref="Status"/>. Null when dropped. A connect run that links the
    /// device ends the connect; one that neither links nor stops at conflicts abandons it: no passphrase is left
    /// behind, the status is Off and the cause is shown.
    /// </summary>
    private async Task<SyncResult?> RunAsync(Func<ISyncService, ICloudSyncProvider, Task<SyncResult>> operation)
    {
        var result = await RunUnderGateAsync(operation);
        if (result is { Abandoned: true, Result: { } failed })
        {
            var detail = failed.Outcome == SyncOutcome.WrongPassphrase && _connectChoseNewPassphrase
                ? Strings.Sync_FailCreateRaceLost
                : FailureDetail(failed.Outcome);
            await ShowErrorAsync(Strings.Sync_ConnectFailed, detail);
        }
        return result.Result;
    }

    private async Task<(SyncResult? Result, bool Abandoned)> RunUnderGateAsync(
        Func<ISyncService, ICloudSyncProvider, Task<SyncResult>> operation)
    {
        await _gate.WaitAsync();
        try
        {
            var state = await LoadStateAsync();
            _isLinked = state.IsConnected;
            var connecting = !state.IsConnected ? _connecting : null;
            var provider = connecting ?? (state.IsConnected && state.ProviderId is { } id ? ProviderOrNull(id) : null);
            if (provider is null)
            {
                _pendingConflicts = [];
                // A link to a provider this device lacks stays (with its base); only the status says so.
                await SetStatusAsync(state.IsConnected && state.ProviderId is { } missingId
                    ? BuildStatus(SyncStatusKind.ProviderUnavailable, state, missingId, 0)
                    : OffStatus);
                return (null, false);
            }

            // Until a connect links the device, the stored row may be a previous link's (kept after a disconnect).
            await SetStatusAsync(BuildStatus(SyncStatusKind.Syncing, state, provider.Id, 0, connecting));

            SyncResult result;
            try
            {
                result = await Task.Run(() => operation(session.Sync, provider));
            }
            catch (OperationCanceledException)
            {
                // A cancelled run loses LocalDataChanged: it may have applied data before stopping.
                await RefreshAsync();
                var stored = await LoadStateAsync();
                _isLinked = stored.IsConnected;
                var restored = StatusFromStoredState(stored);
                if (restored.Kind == SyncStatusKind.Conflicts)
                    restored = restored with { ConflictCount = _pendingConflicts.Count };
                else
                    _pendingConflicts = [];
                await SetStatusAsync(restored);
                throw;
            }
            catch (Exception ex)
            {
                // ISyncService never throws for sync failures; this is a bug, so show Failed and refresh in case.
                logger.LogError("Sync operation threw: {Error}", ex.GetType().Name);
                result = new SyncResult(SyncOutcome.Failed, Detail: ex.GetType().Name) { LocalDataChanged = true };
            }

            if (result.LocalDataChanged)
                await RefreshAsync();

            var after = await LoadStateAsync();
            _isLinked = after.IsConnected;
            _pendingConflicts = result.Outcome == SyncOutcome.NeedsConflictResolution ? result.Conflicts ?? [] : [];

            if (after.IsConnected)
            {
                _connecting = null;
            }
            else if (connecting is not null && result.Outcome != SyncOutcome.NeedsConflictResolution)
            {
                logger.LogWarning("Connecting failed: {Outcome} {Detail}", result.Outcome, result.Detail);
                _connecting = null;
                await secrets.SetPassphraseAsync(null);
                await SetStatusAsync(OffStatus);
                return (result, true);
            }

            // The cloud took a new passphrase this device could not store: the user has to enter it again.
            var kind = IsPassphraseNotStored(result) ? SyncStatusKind.NeedsPassphrase : KindOf(result.Outcome);
            await SetStatusAsync(kind == SyncStatusKind.Off
                ? OffStatus
                : BuildStatus(kind, after, after.ProviderId ?? provider.Id, _pendingConflicts.Count,
                    after.IsConnected ? null : connecting));
            return (result, false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool ShouldRun(SyncTrigger trigger) =>
        IsForced(trigger) || (_isLinked && !NeedsUser(_status.Kind));

    private static bool IsForced(SyncTrigger trigger) =>
        trigger is SyncTrigger.Manual or SyncTrigger.Start;

    private static bool NeedsUser(SyncStatusKind kind) => kind is SyncStatusKind.Conflicts or SyncStatusKind.NeedsPassphrase
        or SyncStatusKind.SignInAgain or SyncStatusKind.UpdateApp or SyncStatusKind.Unreadable
        or SyncStatusKind.ProviderUnavailable;

    /// <summary>The follow-up keeps the first queued trigger unless a later one would run where it would not.</summary>
    private static SyncTrigger Stronger(SyncTrigger? queued, SyncTrigger incoming) =>
        queued is not { } q || (IsForced(incoming) && !IsForced(q)) ? incoming : q;

    private static SyncStatusKind KindOf(SyncOutcome outcome) => outcome switch
    {
        SyncOutcome.Synced or SyncOutcome.NoChanges => SyncStatusKind.Idle,
        SyncOutcome.NeedsConflictResolution => SyncStatusKind.Conflicts,
        SyncOutcome.NeedsPassphrase or SyncOutcome.WrongPassphrase => SyncStatusKind.NeedsPassphrase,
        SyncOutcome.AuthExpired => SyncStatusKind.SignInAgain,
        SyncOutcome.Offline => SyncStatusKind.Offline,
        SyncOutcome.RemoteTooNew => SyncStatusKind.UpdateApp,
        SyncOutcome.RemoteUnreadable => SyncStatusKind.Unreadable,
        SyncOutcome.Disconnected => SyncStatusKind.Off,
        _ => SyncStatusKind.Failed,
    };

    /// <summary>
    /// The status before any run this session: from the last attempt's outcome. Conflicts from a previous session
    /// show with count 0 until the start run finds them again.
    /// </summary>
    private SyncStatus StatusFromStoredState(SyncState state)
    {
        if (!state.IsConnected || state.ProviderId is not { } providerId)
            return OffStatus;

        if (ProviderOrNull(providerId) is null)
            return BuildStatus(SyncStatusKind.ProviderUnavailable, state, providerId, 0);

        var kind = Enum.TryParse<SyncOutcome>(state.LastAttemptResult, out var outcome) ? KindOf(outcome) : SyncStatusKind.Idle;
        return kind == SyncStatusKind.Off ? OffStatus : BuildStatus(kind, state, providerId, 0);
    }

    /// <param name="connecting">The provider of a connect that has not linked the device yet. When
    /// <paramref name="state"/> is a previous link to another provider or account (kept after a disconnect), the
    /// status shows the connecting provider and account, and no last sync. A reconnect of the same account keeps its
    /// last sync and, like SyncService, shows the label the provider reports now. No account id on the same provider
    /// is the same link signed out, as in SyncService.</param>
    private SyncStatus BuildStatus(
        SyncStatusKind kind, SyncState state, string providerId, int conflictCount, ICloudSyncProvider? connecting = null)
    {
        if (connecting is not null
            && (!string.Equals(state.ProviderId, connecting.Id, StringComparison.Ordinal)
                || (connecting.AccountName is not null
                    && !string.Equals(state.AccountName, connecting.AccountName, StringComparison.Ordinal))))
        {
            return new(kind, null, conflictCount, catalog.DisplayNameOf(connecting.Id), connecting.AccountLabel);
        }

        return new(kind, state.LastSyncUtc, conflictCount,
            catalog.DisplayNameOf(providerId) ?? (kind == SyncStatusKind.ProviderUnavailable ? providerId : null),
            connecting?.AccountLabel ?? state.AccountLabel);
    }

    private Task<SyncState> LoadStateAsync() => Task.Run(() => session.State.LoadAsync());

    private async Task RefreshAsync()
    {
        try
        {
            await dispatcher.InvokeAsync(refresher.RefreshAfterSyncAsync);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Refreshing the UI after a sync failed");
        }
    }

    private Task SetStatusAsync(SyncStatus status)
    {
        if (status == _status)
            return Task.CompletedTask;

        _status = status;
        return dispatcher.InvokeAsync(() =>
        {
            // One failing subscriber must not stop the others or the run.
            foreach (var handler in StatusChanged?.GetInvocationList() ?? [])
            {
                try
                {
                    ((EventHandler)handler)(this, EventArgs.Empty);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "A sync status subscriber failed");
                }
            }

            return Task.CompletedTask;
        });
    }
}
