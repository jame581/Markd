using Markd.Core.Domain;
using Markd.Core.Services;

namespace Markd.Core.Sync
{
    public sealed class SyncService(
        ISnapshotService snapshots, ISyncStateStore store, ISyncSecretStore secrets, TimeProvider clock, SyncOptions options,
        SyncGate gate)
        : ISyncService
    {
        public async Task<SyncResult> SyncAsync(
            ICloudSyncProvider provider, IReadOnlyCollection<ConflictResolution>? resolutions = null, CancellationToken ct = default)
        {
            await gate.WaitAsync(ct);
            try
            {
                var call = new CallScope { AttemptsLeft = Math.Max(1, options.MaxUploadAttempts) };
                var syncResult = await RunAsync(() => SyncCoreAsync(provider, resolutions, call, ct), ct);
                await RecordAttemptAsync(syncResult);
                return syncResult with { LocalDataChanged = call.LocalDataChanged };
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>The sync loop with the stored passphrase. The caller holds the gate and maps exceptions (RunAsync).</summary>
        private async Task<SyncResult> SyncCoreAsync(
            ICloudSyncProvider provider, IReadOnlyCollection<ConflictResolution>? resolutions, CallScope call, CancellationToken ct)
        {
            // Signed out comes first: a restored database brings the link without the sign-in or the passphrase, and
            // asking for the passphrase there would loop, since proving it needs the sign-in.
            if (IsSignedOut(await store.LoadAsync(), provider))
                return new SyncResult(SyncOutcome.AuthExpired);

            var passphrase = await secrets.GetPassphraseAsync();
            if (string.IsNullOrEmpty(passphrase))
                return new SyncResult(SyncOutcome.NeedsPassphrase);

            var retry = RetryReason.RemoteChanged;
            while (call.AttemptsLeft > 0)
            {
                call.AttemptsLeft--;
                (var result, retry) = await TryOnceAsync(provider, passphrase, resolutions, call, ct);
                if (result is not null)
                    return result;
            }

            return new SyncResult(SyncOutcome.Failed, Detail: retry == RetryReason.LocalChanged
                ? "Local data kept changing during the sync."
                : "The remote file kept changing.");
        }

        public async Task<SyncResult> ChangePassphraseAsync(ICloudSyncProvider provider, string newPassphrase, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(newPassphrase))
                return new SyncResult(SyncOutcome.NeedsPassphrase);

            await gate.WaitAsync(ct);
            try
            {
                // One budget for the whole change, shared with the syncs inside it: each round trip derives a key,
                // so retries nested in retries would multiply (two per allowed upload: a sync and a re-encryption).
                var call = new CallScope { AttemptsLeft = 2 * Math.Max(1, options.MaxUploadAttempts) };
                var changeResult = await RunAsync(async () =>
                {
                    while (call.AttemptsLeft > 0)
                    {
                        // Bring both sides level first: after a successful sync the base holds the same live data as
                        // the cloud file at RemoteRevision (tombstones and timestamps may differ from the cloud copy),
                        // so re-encrypting it changes no record another device can see.
                        var synced = await SyncCoreAsync(provider, resolutions: null, call, ct);
                        if (synced.Outcome is not (SyncOutcome.Synced or SyncOutcome.NoChanges))
                            return synced;

                        var state = await store.LoadAsync();
                        var content = ParseBase(state.BaseSnapshotJson);
                        if (content is null || state.RemoteRevision is null)
                            return new SyncResult(SyncOutcome.Failed, Detail: "No synced content to re-encrypt.");

                        if (call.AttemptsLeft == 0)
                            break;
                        call.AttemptsLeft--;

                        content.SyncEpoch = state.Epoch;   // same lineage: other devices keep their base
                        var bytes = await Task.Run(() => SyncSnapshotCodec.Encode(content, newPassphrase, options.KdfIterations), ct);
                        string revision;
                        try
                        {
                            // Expecting the synced revision means an edit uploaded meanwhile by another device is never
                            // overwritten: the upload fails and the next round merges that edit first.
                            revision = await provider.UploadAsync(bytes, state.RemoteRevision, ct);
                        }
                        catch (RevisionConflictException)
                        {
                            continue;
                        }

                        try
                        {
                            await secrets.SetPassphraseAsync(newPassphrase);
                        }
                        catch (Exception)
                        {
                            // The cloud already uses the new passphrase. The state stays as it was, so the next sync
                            // downloads the file and asks for the passphrase instead of uploading under the old one.
                            return new SyncResult(SyncOutcome.Failed, Detail: SyncResult.PassphraseNotStoredDetail);
                        }

                        state.RemoteRevision = revision;
                        state.LastSyncUtc = clock.GetUtcNow().UtcDateTime;
                        state.LastResult = nameof(SyncOutcome.Synced);
                        state.IsConnected = true;
                        await store.SaveAsync(state);
                        return new SyncResult(SyncOutcome.Synced);
                    }

                    return new SyncResult(SyncOutcome.Failed, Detail: "The remote file kept changing.");
                }, ct);
                await RecordAttemptAsync(changeResult);
                return changeResult with { LocalDataChanged = call.LocalDataChanged };
            }
            finally
            {
                gate.Release();
            }
        }

        private enum RetryReason { RemoteChanged, LocalChanged }

        /// <summary>
        /// What one public call did across its retries, kept outside the results so it survives an exception that
        /// RunAsync maps to an outcome (an apply followed by an offline upload).
        /// </summary>
        private sealed class CallScope
        {
            public bool LocalDataChanged { get; set; }

            /// <summary>Round trips this call may still make, across every retry loop inside it.</summary>
            public int AttemptsLeft { get; set; }
        }

        /// <summary>
        /// Returns a null result when the attempt must be repeated, with the reason: the upload lost a race, or the
        /// user edited while the sync was running.
        /// </summary>
        private async Task<(SyncResult? Result, RetryReason Retry)> TryOnceAsync(
            ICloudSyncProvider provider, string passphrase, IReadOnlyCollection<ConflictResolution>? resolutions, CallScope call,
            CancellationToken ct)
        {
            var now = clock.GetUtcNow().UtcDateTime;
            var state = await store.LoadAsync();
            // No account id for a linked provider means signed out, not another account: change nothing.
            if (IsSignedOut(state, provider))
                return Done(new SyncResult(SyncOutcome.AuthExpired));

            // Another provider or another account on the same provider is another file: its revision strings say
            // nothing about ours, so start over as a first sync (no base, no revision, no epoch) and merge.
            if (!string.Equals(state.ProviderId, provider.Id, StringComparison.Ordinal)
                || !string.Equals(state.AccountName, provider.AccountName, StringComparison.Ordinal))
                state = new SyncState { ProviderId = provider.Id, AccountName = provider.AccountName };
            // The label is display only and may change while the id stays. A call that could not read it keeps the old one.
            state.AccountLabel = provider.AccountLabel ?? state.AccountLabel;

            var info = await provider.GetInfoAsync(ct);
            var local = await snapshots.ReadForSyncAsync();

            // A missing cloud file must never look like "everything was deleted": drop the base so the
            // merge re-uploads local data instead of wiping it.
            var baseModel = info is null ? null : ParseBase(state.BaseSnapshotJson);

            var localChanged = baseModel is null || SyncContent.Fingerprint(local) != SyncContent.Fingerprint(baseModel);
            var remoteChanged = info is not null && info.Revision != state.RemoteRevision;
            // After a disconnect the passphrase was typed again: decode the file to prove it before anything is
            // uploaded under the same epoch (an unchanged revision would otherwise skip the download). The base stays.
            var mustDecode = !state.IsConnected;
            if (info is not null && baseModel is not null && !localChanged && !remoteChanged && !mustDecode)
            {
                state.LastSyncUtc = now;
                state.LastResult = nameof(SyncOutcome.NoChanges);
                state.IsConnected = true;
                await store.SaveAsync(state);
                return Done(new SyncResult(SyncOutcome.NoChanges));
            }

            var remoteMissing = info is null;
            ExportModel remote;
            string? remoteRevision = info?.Revision;
            if (info is null)
            {
                remote = SyncMerger.Empty();
            }
            else if (remoteChanged || baseModel is null || mustDecode)
            {
                var file = await provider.DownloadAsync(ct);
                if (file is null)
                {
                    remote = SyncMerger.Empty();
                    remoteRevision = null;
                    remoteMissing = true;
                    baseModel = null;
                }
                else
                {
                    remote = await Task.Run(() => SyncSnapshotCodec.Decode(file.Data, passphrase), ct);
                    remoteRevision = file.Revision;

                    // A different epoch means the cloud data was replaced (forgotten passphrase, reset): our base
                    // describes another lineage, so it must not turn the replacement into "everything was deleted".
                    if (baseModel is not null && remote.SyncEpoch != state.Epoch)
                        baseModel = null;
                }
            }
            else
            {
                remote = baseModel;
            }

            var merge = SyncMerger.Merge(baseModel, local, remote, now, resolutions);
            if (merge.Conflicts.Count > 0)
                return Done(new SyncResult(SyncOutcome.NeedsConflictResolution, merge.Conflicts));

            var merged = merge.Merged;
            // A missing cloud file starts a new lineage: reusing the old epoch would let other devices keep their
            // base and read everything this device never saw as "deleted remotely".
            merged.SyncEpoch = remoteMissing ? Guid.NewGuid() : (remote.SyncEpoch ?? state.Epoch ?? Guid.NewGuid());
            var mergedPrint = SyncContent.Fingerprint(merged);

            if (mergedPrint != SyncContent.Fingerprint(local) || merge.SyncIdRemaps.Count > 0)
            {
                try
                {
                    await snapshots.ApplyAsync(merged, new SnapshotApplyOptions(
                        TakeNotifiedFromTarget: false, SyncIdRemaps: merge.SyncIdRemaps, NowUtc: now,
                        ExpectedLocalFingerprint: SyncContent.Fingerprint(local)));
                    call.LocalDataChanged = true;
                }
                catch (SnapshotChangedException)
                {
                    return (null, RetryReason.LocalChanged);   // the user edited while we were talking to the cloud: merge again from fresh data
                }
            }

            string newRevision;
            if (remoteRevision is null || mergedPrint != SyncContent.Fingerprint(remote))
            {
                if (!remoteMissing)
                {
                    // Local data now holds everything the remote had at remoteRevision, so that remote is the common
                    // ancestor. Store it before uploading: if the upload loses a race (or the network drops), the next
                    // merge must not read the records this device just adopted as its own edits.
                    state.BaseSnapshotJson = ExportModelJson.Serialize(remote, indented: false);
                    state.RemoteRevision = remoteRevision;
                    state.Epoch = merged.SyncEpoch;
                    await store.SaveAsync(state);
                }

                var bytes = await Task.Run(() => SyncSnapshotCodec.Encode(merged, passphrase, options.KdfIterations), ct);
                try
                {
                    newRevision = await provider.UploadAsync(bytes, remoteRevision, ct);
                }
                catch (RevisionConflictException)
                {
                    return (null, RetryReason.RemoteChanged);
                }
            }
            else
            {
                newRevision = remoteRevision;
            }

            await snapshots.PurgeTombstonesAsync(now - SyncMerger.TombstoneRetention);

            state.RemoteRevision = newRevision;
            state.Epoch = merged.SyncEpoch;
            state.LastSyncUtc = now;
            state.LastResult = nameof(SyncOutcome.Synced);
            state.IsConnected = true;
            state.BaseSnapshotJson = ExportModelJson.Serialize(merged, indented: false);
            await store.SaveAsync(state);
            return Done(new SyncResult(SyncOutcome.Synced));
        }

        /// <summary>
        /// Writes only the two attempt fields onto whatever state row exists (a new empty one otherwise): it never links
        /// or connects. A failure here is swallowed so it cannot replace the real outcome.
        /// </summary>
        private async Task RecordAttemptAsync(SyncResult result)
        {
            try
            {
                var state = await store.LoadAsync();
                state.LastAttemptUtc = clock.GetUtcNow().UtcDateTime;
                state.LastAttemptResult = result.Outcome.ToString();
                await store.SaveAsync(state);
            }
            catch (Exception)
            {
                // best effort, see above
            }
        }

        /// <summary>
        /// True when this device is linked to the provider's account but the provider reports no account id now (the
        /// user is signed out). That must never be read as "another account", which would reset the link.
        /// </summary>
        private static bool IsSignedOut(SyncState state, ICloudSyncProvider provider) =>
            state.AccountName is not null && provider.AccountName is null
            && string.Equals(state.ProviderId, provider.Id, StringComparison.Ordinal);

        private static (SyncResult? Result, RetryReason Retry) Done(SyncResult result) => (result, default);

        private static ExportModel? ParseBase(string? json)
        {
            if (string.IsNullOrEmpty(json))
                return null;
            try { return ExportModelJson.Deserialize(json); }
            catch (InvalidOperationException) { return null; }
        }

        public async Task<SyncResult> ReplaceRemoteAsync(ICloudSyncProvider provider, string newPassphrase, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(newPassphrase))
                return new SyncResult(SyncOutcome.NeedsPassphrase);

            await gate.WaitAsync(ct);
            try
            {
                var replaceResult = await RunAsync(async () =>
                {
                    if (IsSignedOut(await store.LoadAsync(), provider))
                        return new SyncResult(SyncOutcome.AuthExpired);

                    var now = clock.GetUtcNow().UtcDateTime;
                    var info = await provider.GetInfoAsync(ct);
                    var local = await snapshots.ReadForSyncAsync();
                    local.SyncEpoch = Guid.NewGuid();   // a new lineage: other devices must not merge against their old base
                    var bytes = await Task.Run(() => SyncSnapshotCodec.Encode(local, newPassphrase, options.KdfIterations), ct);
                    var revision = await provider.UploadAsync(bytes, info?.Revision, ct);

                    var stored = true;
                    try
                    {
                        await secrets.SetPassphraseAsync(newPassphrase);
                    }
                    catch (Exception)
                    {
                        stored = false;
                    }

                    var state = await store.LoadAsync();
                    var sameAccount = string.Equals(state.ProviderId, provider.Id, StringComparison.Ordinal)
                        && string.Equals(state.AccountName, provider.AccountName, StringComparison.Ordinal);
                    state.ProviderId = provider.Id;
                    state.AccountName = provider.AccountName;
                    state.AccountLabel = provider.AccountLabel ?? (sameAccount ? state.AccountLabel : null);
                    // The cloud now holds the new lineage, so the link follows it either way. Without the passphrase
                    // stored, no revision is kept: the next sync downloads the file and asks for the passphrase instead
                    // of uploading under whatever this device still has.
                    state.RemoteRevision = stored ? revision : null;
                    state.LastSyncUtc = now;
                    state.LastResult = nameof(SyncOutcome.Synced);
                    state.IsConnected = true;
                    state.Epoch = local.SyncEpoch;
                    state.BaseSnapshotJson = ExportModelJson.Serialize(local, indented: false);
                    await store.SaveAsync(state);
                    return stored
                        ? new SyncResult(SyncOutcome.Synced)
                        : new SyncResult(SyncOutcome.Failed, Detail: SyncResult.PassphraseNotStoredDetail);
                }, ct);
                await RecordAttemptAsync(replaceResult);
                return replaceResult;
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// Forgets the passphrase and keeps the base (marked disconnected), or with deleteRemote deletes the cloud file
        /// and forgets the whole state. Local data is never touched. When deleting the cloud file fails, nothing is
        /// forgotten and the failure is the outcome.
        /// </summary>
        public async Task<SyncResult> DisconnectAsync(ICloudSyncProvider? provider, bool deleteRemote, CancellationToken ct = default)
        {
            await gate.WaitAsync(ct);
            try
            {
                var disconnectResult = await RunAsync(async () =>
                {
                    if (deleteRemote && provider is not null && IsSignedOut(await store.LoadAsync(), provider))
                        return new SyncResult(SyncOutcome.AuthExpired);

                    // A failed delete throws before anything is forgotten: the link, the state and the passphrase stay.
                    if (deleteRemote && provider is not null)
                        await provider.DeleteAsync(ct);

                    if (deleteRemote)
                    {
                        await store.ClearAsync();
                    }
                    else
                    {
                        // Keep the base: a later reconnect to the same file merges against it instead of asking
                        // about every record both sides changed meanwhile.
                        var state = await store.LoadAsync();
                        state.IsConnected = false;
                        await store.SaveAsync(state);
                    }

                    return await DisconnectedAfterClearingPassphraseAsync();
                }, ct);

                // The kept row would otherwise show the last sync attempt (say, Offline) next to a disconnected link.
                // After a delete there is no row, and recording would create one.
                if (!deleteRemote && disconnectResult.Outcome == SyncOutcome.Disconnected)
                    await RecordAttemptAsync(disconnectResult);
                return disconnectResult;
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// Proves a typed passphrase against the cloud file before storing it. Never uploads and never touches local
        /// data or the sync state, so it records no attempt.
        /// </summary>
        public async Task<SyncResult> UnlockAsync(ICloudSyncProvider provider, string passphrase, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(passphrase))
                return new SyncResult(SyncOutcome.NeedsPassphrase);

            await gate.WaitAsync(ct);
            try
            {
                return await RunAsync(async () =>
                {
                    if (IsSignedOut(await store.LoadAsync(), provider))
                        return new SyncResult(SyncOutcome.AuthExpired);

                    // No file proves nothing: a single typed field must not become the passphrase of the next upload.
                    if (await provider.DownloadAsync(ct) is not { } file)
                        return new SyncResult(SyncOutcome.NoCloudFile);

                    // A wrong passphrase throws here and RunAsync maps it to WrongPassphrase: nothing is stored.
                    await Task.Run(() => SyncSnapshotCodec.Decode(file.Data, passphrase), ct);

                    await secrets.SetPassphraseAsync(passphrase);
                    return new SyncResult(SyncOutcome.NoChanges);
                }, ct);
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// Forgets the whole sync state, then the passphrase, without contacting the cloud. No attempt is recorded,
        /// since recording would create a row again.
        /// </summary>
        public async Task<SyncResult> ForgetLinkAsync(CancellationToken ct = default)
        {
            await gate.WaitAsync(ct);
            try
            {
                return await RunAsync(async () =>
                {
                    await store.ClearAsync();
                    return await DisconnectedAfterClearingPassphraseAsync();
                }, ct);
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// The link is already gone: a passphrase the store could not clear does not undo that, it is reported in the
        /// detail and forgotten at the next start.
        /// </summary>
        private async Task<SyncResult> DisconnectedAfterClearingPassphraseAsync()
        {
            try
            {
                await secrets.SetPassphraseAsync(null);
                return new SyncResult(SyncOutcome.Disconnected);
            }
            catch (Exception)
            {
                return new SyncResult(SyncOutcome.Disconnected, Detail: SyncResult.PassphraseNotClearedDetail);
            }
        }

        private static async Task<SyncResult> RunAsync(Func<Task<SyncResult>> body, CancellationToken ct)
        {
            try
            {
                return await body();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;   // the caller cancelled
            }
            catch (SyncAuthException)
            {
                return new SyncResult(SyncOutcome.AuthExpired);
            }
            catch (Exception ex) when (ex is SyncOfflineException or HttpRequestException or OperationCanceledException)
            {
                // OperationCanceledException here is a timeout (HttpClient reports one as TaskCanceledException).
                return new SyncResult(SyncOutcome.Offline);
            }
            catch (MarkdPackageException ex) when (ex.Error is PackageError.WrongPassword or PackageError.PasswordRequired)
            {
                return new SyncResult(SyncOutcome.WrongPassphrase);
            }
            catch (SnapshotTooNewException)
            {
                return new SyncResult(SyncOutcome.RemoteTooNew);
            }
            catch (SnapshotFormatException ex)
            {
                return new SyncResult(SyncOutcome.RemoteUnreadable, Detail: ex.Message);   // Detail is for logging only
            }
            catch (RevisionConflictException)
            {
                return new SyncResult(SyncOutcome.Failed, Detail: "The remote file changed while replacing it.");
            }
            catch (Exception ex)
            {
                // Detail is logged: only the type, since a provider's message may carry the account's email.
                return new SyncResult(SyncOutcome.Failed, Detail: ex.GetType().Name);
            }
        }
    }
}
