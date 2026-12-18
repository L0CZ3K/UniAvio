using Portal_Studenta.Models;

namespace Portal_Studenta.Services
{
    public partial class NoteService
    {
        internal Action<string>? DiagnosticLogger { get; set; }

        /// <summary>
        /// Ostatni komunikat błędu autoryzacji/synchronizacji chmury (np. HTTP 401/403 przy zmianie trybu udostępniania).
        /// </summary>
        public string? LastCloudSyncError { get; private set; }

        internal bool HasPendingCloudUpload(Guid noteId) => _pendingCloudUploads.ContainsKey(noteId);

        private readonly record struct TargetScopeUploadOutcome(
            bool Succeeded,
            bool AuthorizationDenied,
            string? ErrorMessage);

        private void LogCloudError(string context, Exception ex)
        {
            var formatted = $"{context}: {FirebaseSecurityHelper.FormatSafeError(ex)}";
            if (DiagnosticLogger != null)
            {
                DiagnosticLogger(formatted);
            }
            else
            {
                Console.WriteLine(formatted);
            }
        }

        private async Task RemovePendingCloudUploadIfUnchangedAsync(Note uploadedSnapshot)
        {
            bool shouldClear;
            lock (_notes)
            {
                var current = _notes.FirstOrDefault(n => n.Id == uploadedSnapshot.Id);
                shouldClear = current == null || current.UpdatedAt.ToUniversalTime() <= uploadedSnapshot.UpdatedAt.ToUniversalTime();
            }

            if (shouldClear)
            {
                await RemovePendingCloudUploadAsync(uploadedSnapshot.Id);
            }
        }

        private sealed record CloudNotesFetchResult(
            bool Fetched,
            HashSet<Guid> DeletedIds,
            Dictionary<Guid, Note> NotesById)
        {
            public static CloudNotesFetchResult NotFetched { get; } = new(false, new HashSet<Guid>(), new Dictionary<Guid, Note>());
        }

        /// <summary>
        /// Changes the sharing scope of a note, saves it locally with UTC timestamp,
        /// pushes the full note to the target Firebase RTDB path, and explicitly deletes
        /// any copy from the previous cloud path when moving across scopes.
        /// Returns false without modifying the note if switching to SharedWithAll without an active group.
        /// </summary>
        public async Task<bool> ChangeNoteSharingModeAsync(
            Note note,
            NoteSharingMode newScope,
            IFirebaseNoteSync? firebaseService,
            string? albumNumber,
            string? groupCode)
        {
            if (note == null) throw new ArgumentNullException(nameof(note));
            if (IsDisposed) return false;

            var normalizedGroupCode = string.IsNullOrWhiteSpace(groupCode) ? string.Empty : groupCode.Trim();
            if (newScope == NoteSharingMode.SharedWithAll && string.IsNullOrEmpty(normalizedGroupCode))
            {
                Console.WriteLine("[NoteService] ChangeNoteSharingModeAsync blocked: user is not a member of any group.");
                return false;
            }

            NoteSharingMode oldScope;
            string oldSharedGroupCode;
            string oldAuthorAlbum;
            var effectiveGroupCode = normalizedGroupCode;
            lock (_notes)
            {
                oldScope = note.SharingMode;
                oldSharedGroupCode = note.SharedGroupCode ?? string.Empty;
                oldAuthorAlbum = note.AuthorAlbum ?? string.Empty;
                note.SharingMode = newScope;
                note.SharedGroupCode = newScope == NoteSharingMode.SharedWithAll ? effectiveGroupCode : string.Empty;
                if (newScope == NoteSharingMode.SharedWithAll &&
                    string.IsNullOrWhiteSpace(note.AuthorAlbum) &&
                    !string.IsNullOrWhiteSpace(albumNumber))
                {
                    note.AuthorAlbum = albumNumber.Trim();
                }
                note.UpdatedAt = DateTime.UtcNow;
            }

            LastCloudSyncError = null;

            if (oldScope != newScope)
            {
                ClearUploadedAttachmentKeysForNote(note.Id);
            }

            await SaveNoteAsync(note);

            if (firebaseService == null || IsDisposed) return true;

            bool syncLockAcquired = false;
            try
            {
                await _syncLock.WaitAsync();
                syncLockAcquired = true;
                if (IsDisposed) return true;

                var cloudSnapshot = CaptureNoteSnapshot(note.Id) ?? CloneNote(note);
                var uploadOutcome = await UploadNoteForTargetScopeAsync(firebaseService, cloudSnapshot, albumNumber, effectiveGroupCode);

                if (uploadOutcome.AuthorizationDenied)
                {
                    Note? rollbackSnapshot;
                    lock (_notes)
                    {
                        note.SharingMode = oldScope;
                        note.SharedGroupCode = oldSharedGroupCode;
                        note.AuthorAlbum = oldAuthorAlbum;
                        var existing = _notes.FirstOrDefault(n => n.Id == note.Id);
                        if (existing != null)
                        {
                            existing.SharingMode = oldScope;
                            existing.SharedGroupCode = oldSharedGroupCode;
                            existing.AuthorAlbum = oldAuthorAlbum;
                            rollbackSnapshot = CloneNote(existing);
                        }
                        else
                        {
                            rollbackSnapshot = CloneNote(note);
                        }
                    }

                    await RemovePendingCloudUploadAsync(note.Id);
                    if (_pendingCloudUploads.IsEmpty)
                    {
                        _hasPendingLocalSyncChanges = false;
                    }
                    await PersistNoteToDbAsync(rollbackSnapshot);

                    LastCloudSyncError = uploadOutcome.ErrorMessage;
                    if (!IsDisposed)
                    {
                        OnNotesChanged?.Invoke();
                    }
                    return false;
                }

                if (oldScope != cloudSnapshot.SharingMode && (cloudSnapshot.SharingMode == NoteSharingMode.LocalOnly || uploadOutcome.Succeeded))
                {
                    await CleanupPreviousCloudScopeAsync(firebaseService, oldScope, cloudSnapshot, albumNumber, normalizedGroupCode);
                }

                await RefreshCloudTicksAfterScopeChangeAsync(firebaseService, albumNumber, effectiveGroupCode);
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
            finally
            {
                if (syncLockAcquired)
                {
                    ReleaseLockSafely(_syncLock);
                }
            }

            return true;
        }

        private async Task<TargetScopeUploadOutcome> UploadNoteForTargetScopeAsync(
            IFirebaseNoteSync firebaseService,
            Note cloudSnapshot,
            string? albumNumber,
            string effectiveGroupCode)
        {
            if (cloudSnapshot.SharingMode == NoteSharingMode.BetweenDevices)
            {
                if (string.IsNullOrWhiteSpace(albumNumber))
                {
                    Console.WriteLine("[NoteService] ChangeNoteSharingModeAsync user cloud skipped: missing user UID/album.");
                    return new TargetScopeUploadOutcome(false, false, null);
                }

                try
                {
                    await firebaseService.SyncNoteToCloudAsync(albumNumber, cloudSnapshot);
                    await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, effectiveGroupCode, cloudSnapshot);
                    await RemovePendingCloudUploadIfUnchangedAsync(cloudSnapshot);
                    return new TargetScopeUploadOutcome(true, false, null);
                }
                catch (Exception ex)
                {
                    LogCloudError("[NoteService] ChangeNoteSharingModeAsync user cloud upload error", ex);
                    if (FirebaseSecurityHelper.IsAuthorizationDeniedError(ex))
                    {
                        await RemovePendingCloudUploadAsync(cloudSnapshot.Id);
                        return new TargetScopeUploadOutcome(false, true, FirebaseSecurityHelper.FormatSafeError(ex));
                    }
                    return new TargetScopeUploadOutcome(false, false, FirebaseSecurityHelper.FormatSafeError(ex));
                }
            }

            if (cloudSnapshot.SharingMode == NoteSharingMode.SharedWithAll)
            {
                try
                {
                    await firebaseService.ShareNoteToGroupLobbyAsync(effectiveGroupCode, cloudSnapshot);
                    await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, effectiveGroupCode, cloudSnapshot);
                    await RemovePendingCloudUploadIfUnchangedAsync(cloudSnapshot);
                    return new TargetScopeUploadOutcome(true, false, null);
                }
                catch (Exception ex)
                {
                    LogCloudError("[NoteService] ChangeNoteSharingModeAsync group cloud upload error", ex);
                    if (FirebaseSecurityHelper.IsAuthorizationDeniedError(ex))
                    {
                        await RemovePendingCloudUploadAsync(cloudSnapshot.Id);
                        return new TargetScopeUploadOutcome(false, true, FirebaseSecurityHelper.FormatSafeError(ex));
                    }
                    return new TargetScopeUploadOutcome(false, false, FirebaseSecurityHelper.FormatSafeError(ex));
                }
            }

            return new TargetScopeUploadOutcome(true, false, null);
        }

        private async Task CleanupPreviousCloudScopeAsync(
            IFirebaseNoteSync firebaseService,
            NoteSharingMode oldScope,
            Note cloudSnapshot,
            string? albumNumber,
            string normalizedGroupCode)
        {
            if (oldScope == NoteSharingMode.BetweenDevices && !string.IsNullOrWhiteSpace(albumNumber))
            {
                try
                {
                    await firebaseService.UnsyncNoteFromCloudAsync(albumNumber, cloudSnapshot.Id);
                }
                catch (Exception ex)
                {
                    LogCloudError("[NoteService] ChangeNoteSharingModeAsync user cloud delete error", ex);
                }
                return;
            }

            if (oldScope != NoteSharingMode.SharedWithAll) return;

            if (!string.IsNullOrEmpty(normalizedGroupCode))
            {
                try
                {
                    await firebaseService.UnshareNoteFromGroupLobbyAsync(normalizedGroupCode, cloudSnapshot.Id);
                }
                catch (Exception ex)
                {
                    LogCloudError("[NoteService] ChangeNoteSharingModeAsync group cloud delete error", ex);
                }
            }

            if (cloudSnapshot.SharingMode == NoteSharingMode.LocalOnly && !string.IsNullOrWhiteSpace(albumNumber))
            {
                try
                {
                    await firebaseService.UnsyncNoteFromCloudAsync(albumNumber, cloudSnapshot.Id);
                }
                catch (Exception ex)
                {
                    LogCloudError("[NoteService] ChangeNoteSharingModeAsync legacy user cloud cleanup error", ex);
                }
            }
        }

        private async Task RefreshCloudTicksAfterScopeChangeAsync(
            IFirebaseNoteSync firebaseService,
            string? albumNumber,
            string effectiveGroupCode)
        {
            if (!string.IsNullOrWhiteSpace(albumNumber))
            {
                var uTicks = await firebaseService.GetUserNotesLastModifiedTicksAsync(albumNumber);
                if (uTicks > 0) _lastSyncedUserCloudTicks = uTicks;
            }
            if (!string.IsNullOrEmpty(effectiveGroupCode))
            {
                var gTicks = await firebaseService.GetGroupNotesLastModifiedTicksAsync(effectiveGroupCode);
                if (gTicks > 0) _lastSyncedGroupCloudTicks = gTicks;
            }
        }

        /// <summary>
        /// Immediately pushes a single cloud-enabled note (and its attachments) to its designated Firebase RTDB node.
        /// </summary>
        public async Task SyncSingleNoteToCloudAsync(Note note, IFirebaseNoteSync? firebaseService, string? albumNumber, string? groupCode)
        {
            if (IsDisposed || note == null || firebaseService == null) return;

            var initialSnapshot = CaptureNoteSnapshot(note.Id) ?? CloneNote(note);
            if (initialSnapshot.SharingMode == NoteSharingMode.LocalOnly) return;

            if (initialSnapshot.SharingMode == NoteSharingMode.SharedWithAll && string.IsNullOrWhiteSpace(groupCode))
            {
                Console.WriteLine("[NoteService] SyncSingleNoteToCloudAsync skipped: user is not a member of any group.");
                return;
            }

            bool syncLockAcquired = false;
            try
            {
                await _syncLock.WaitAsync();
                syncLockAcquired = true;
                if (IsDisposed) return;

                var cloudSnapshot = CaptureNoteSnapshot(initialSnapshot.Id) ?? initialSnapshot;
                if (cloudSnapshot.SharingMode == NoteSharingMode.BetweenDevices)
                {
                    if (string.IsNullOrWhiteSpace(albumNumber)) return;
                    await firebaseService.SyncNoteToCloudAsync(albumNumber, cloudSnapshot);
                    await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, groupCode, cloudSnapshot);
                    await RemovePendingCloudUploadIfUnchangedAsync(cloudSnapshot);
                    var uTicks = await firebaseService.GetUserNotesLastModifiedTicksAsync(albumNumber);
                    if (uTicks > 0) _lastSyncedUserCloudTicks = uTicks;
                }
                else if (cloudSnapshot.SharingMode == NoteSharingMode.SharedWithAll && !string.IsNullOrWhiteSpace(groupCode))
                {
                    var targetGroup = groupCode.Trim();
                    await firebaseService.ShareNoteToGroupLobbyAsync(targetGroup, cloudSnapshot);
                    await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, targetGroup, cloudSnapshot);
                    await RemovePendingCloudUploadIfUnchangedAsync(cloudSnapshot);
                    var gTicks = await firebaseService.GetGroupNotesLastModifiedTicksAsync(targetGroup);
                    if (gTicks > 0) _lastSyncedGroupCloudTicks = gTicks;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                LogCloudError("[NoteService] SyncSingleNoteToCloudAsync error", ex);
                if (FirebaseSecurityHelper.IsAuthorizationDeniedError(ex))
                {
                    await RemovePendingCloudUploadAsync(initialSnapshot.Id);
                    if (_pendingCloudUploads.IsEmpty)
                    {
                        _hasPendingLocalSyncChanges = false;
                    }
                    LastCloudSyncError = FirebaseSecurityHelper.FormatSafeError(ex);
                }
            }
            finally
            {
                if (syncLockAcquired)
                {
                    ReleaseLockSafely(_syncLock);
                }
            }
        }

        /// <summary>
        /// Synchronizes notes between current device, user's private cloud (BetweenDevices),
        /// and university group shared notes (SharedWithAll) using Delta Sync timestamp checks.
        /// </summary>
        public async Task SyncWithCloudAsync(IFirebaseNoteSync firebaseService, string? albumNumber, string? groupCode, bool forceFullSync = false, CancellationToken cancellationToken = default)
        {
            if (IsDisposed || firebaseService == null) return;
            cancellationToken.ThrowIfCancellationRequested();

            bool syncLockAcquired = false;
            try
            {
                syncLockAcquired = forceFullSync
                    ? await _syncLock.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)
                    : await _syncLock.WaitAsync(0, cancellationToken);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (!syncLockAcquired) return;

            try
            {
                if (IsDisposed) return;
                cancellationToken.ThrowIfCancellationRequested();
                await EnsureInitializedAsync();
                cancellationToken.ThrowIfCancellationRequested();

                long syncStartVersion = Interlocked.Read(ref _localChangeVersion);
                bool anyChangesApplied = false;
                bool hadPendingLocal = _hasPendingLocalSyncChanges || !_pendingCloudUploads.IsEmpty;

                // 1. Pobierz stan obu ścieżek chmurowych (niezależne bloki try/catch, aby błąd sieci nigdy nie wymazał cache'u)
                var userCloud = await FetchUserCloudStateAsync(firebaseService, albumNumber, forceFullSync, hadPendingLocal, cancellationToken);
                var groupCloud = await FetchGroupCloudStateAsync(firebaseService, groupCode, forceFullSync, hadPendingLocal, cancellationToken);

                // 2. Uzgadnianie chmury prywatnej użytkownika (BetweenDevices)
                if (userCloud.Fetched)
                {
                    anyChangesApplied |= await ReconcileUserCloudNotesAsync(firebaseService, albumNumber!, groupCode, userCloud, groupCloud, cancellationToken);
                }

                // 3. Uzgadnianie notatek grupowych (SharedWithAll) na świeżej migawce
                if (groupCloud.Fetched)
                {
                    anyChangesApplied |= await ReconcileGroupCloudNotesAsync(firebaseService, albumNumber, groupCode!, userCloud, groupCloud, cancellationToken);
                }

                if (Interlocked.Read(ref _localChangeVersion) == syncStartVersion)
                {
                    _hasPendingLocalSyncChanges = false;
                }
                if (anyChangesApplied && !IsDisposed)
                {
                    OnNotesChanged?.Invoke();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                LogCloudError("[NoteService] SyncWithCloudAsync error", ex);
            }
            finally
            {
                ReleaseLockSafely(_syncLock);
            }
        }

        private async Task<CloudNotesFetchResult> FetchUserCloudStateAsync(
            IFirebaseNoteSync firebaseService,
            string? albumNumber,
            bool forceFullSync,
            bool hadPendingLocal,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(albumNumber))
            {
                return CloudNotesFetchResult.NotFetched;
            }

            var remoteUserTicks = await firebaseService.GetUserNotesLastModifiedTicksAsync(albumNumber);
            cancellationToken.ThrowIfCancellationRequested();
            bool shouldSyncUser = forceFullSync ||
                                  hadPendingLocal ||
                                  _lastSyncedUserCloudTicks == 0 ||
                                  remoteUserTicks == 0 ||
                                  remoteUserTicks != _lastSyncedUserCloudTicks;
            if (!shouldSyncUser)
            {
                return CloudNotesFetchResult.NotFetched;
            }

            try
            {
                var deletedIds = await firebaseService.GetDeletedNoteIdsFromCloudAsync(albumNumber);
                cancellationToken.ThrowIfCancellationRequested();
                var cloudUserNotes = await firebaseService.GetUserNotesFromCloudAsync(albumNumber);
                cancellationToken.ThrowIfCancellationRequested();
                return new CloudNotesFetchResult(true, deletedIds, DeduplicateNotesById(cloudUserNotes));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogCloudError("[NoteService] SyncWithCloudAsync user cloud fetch error", ex);
                return CloudNotesFetchResult.NotFetched;
            }
        }

        private async Task<CloudNotesFetchResult> FetchGroupCloudStateAsync(
            IFirebaseNoteSync firebaseService,
            string? groupCode,
            bool forceFullSync,
            bool hadPendingLocal,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(groupCode))
            {
                return CloudNotesFetchResult.NotFetched;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var remoteGroupTicks = await firebaseService.GetGroupNotesLastModifiedTicksAsync(groupCode);
            cancellationToken.ThrowIfCancellationRequested();
            bool shouldSyncGroup = forceFullSync ||
                                   hadPendingLocal ||
                                   _lastSyncedGroupCloudTicks == 0 ||
                                   remoteGroupTicks == 0 ||
                                   remoteGroupTicks != _lastSyncedGroupCloudTicks;
            if (!shouldSyncGroup)
            {
                return CloudNotesFetchResult.NotFetched;
            }

            try
            {
                var deletedIds = await firebaseService.GetGroupDeletedNoteIdsFromCloudAsync(groupCode);
                cancellationToken.ThrowIfCancellationRequested();
                var groupNotes = await firebaseService.GetGroupSharedNotesAsync(groupCode);
                cancellationToken.ThrowIfCancellationRequested();
                return new CloudNotesFetchResult(true, deletedIds, DeduplicateNotesById(groupNotes));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogCloudError("[NoteService] SyncWithCloudAsync group cloud fetch error", ex);
                return CloudNotesFetchResult.NotFetched;
            }
        }

        private async Task<bool> ReconcileUserCloudNotesAsync(
            IFirebaseNoteSync firebaseService,
            string albumNumber,
            string? groupCode,
            CloudNotesFetchResult userCloud,
            CloudNotesFetchResult groupCloud,
            CancellationToken cancellationToken)
        {
            bool changed = false;

            // A. Usuń notatki trwale skasowane w chmurze użytkownika
            changed |= await DeleteCloudTombstonedUserNotesAsync(userCloud, groupCloud);

            // B. Scal notatki pobrane z chmury użytkownika
            changed |= await MergeIncomingUserCloudNotesAsync(firebaseService, albumNumber, groupCode, userCloud, groupCloud);

            // C. Uzgodnij lokalne notatki BetweenDevices, których nie ma w chmurze użytkownika
            changed |= await ReconcileMissingUserCloudNotesAsync(firebaseService, albumNumber, groupCode, userCloud, groupCloud, cancellationToken);

            var refreshedUserTicks = await firebaseService.GetUserNotesLastModifiedTicksAsync(albumNumber);
            if (refreshedUserTicks > 0) _lastSyncedUserCloudTicks = refreshedUserTicks;
            return changed;
        }

        private async Task<bool> DeleteCloudTombstonedUserNotesAsync(CloudNotesFetchResult userCloud, CloudNotesFetchResult groupCloud)
        {
            bool changed = false;
            foreach (var localNote in GetAllNotesIncludingTrash())
            {
                // Notatki LocalOnly są wyłącznie lokalne; notatki aktywne w lobby grupy należą do fazy grupowej
                if (localNote.SharingMode == NoteSharingMode.LocalOnly)
                    continue;
                if (localNote.SharingMode == NoteSharingMode.SharedWithAll && groupCloud.Fetched && groupCloud.NotesById.ContainsKey(localNote.Id))
                    continue;

                if (userCloud.DeletedIds.Contains(localNote.Id) || _locallyDeletedNoteIds.ContainsKey(localNote.Id))
                {
                    await DeleteNoteAsync(localNote.Id);
                    changed = true;
                }
            }
            return changed;
        }

        private async Task<bool> MergeIncomingUserCloudNotesAsync(
            IFirebaseNoteSync firebaseService,
            string albumNumber,
            string? groupCode,
            CloudNotesFetchResult userCloud,
            CloudNotesFetchResult groupCloud)
        {
            bool changed = false;
            foreach (var cloudNote in userCloud.NotesById.Values)
            {
                if (_locallyDeletedNoteIds.ContainsKey(cloudNote.Id) || userCloud.DeletedIds.Contains(cloudNote.Id))
                {
                    await firebaseService.DeleteNoteFromCloudAsync(albumNumber, cloudNote.Id);
                    continue;
                }

                var localMatch = CaptureNoteSnapshot(cloudNote.Id);
                if (localMatch == null)
                {
                    // Jeśli ta sama notatka ma nowszą wersję w lobby grupy, oddaj ją fazie grupowej
                    if (groupCloud.Fetched &&
                        groupCloud.NotesById.TryGetValue(cloudNote.Id, out var newerGroupCopy) &&
                        newerGroupCopy.UpdatedAt.ToUniversalTime() >= cloudNote.UpdatedAt.ToUniversalTime())
                    {
                        continue;
                    }

                    if (await ApplyCloudNoteAsync(cloudNote))
                    {
                        changed = true;
                    }
                    continue;
                }

                var cloudUtc = cloudNote.UpdatedAt.ToUniversalTime();
                var localUtc = localMatch.UpdatedAt.ToUniversalTime();
                if (cloudUtc > localUtc)
                {
                    if (await ApplyCloudNoteAsync(cloudNote, localMatch))
                    {
                        changed = true;
                    }
                }
                else if (localUtc > cloudUtc && localMatch.SharingMode == NoteSharingMode.BetweenDevices)
                {
                    await firebaseService.SyncNoteToCloudAsync(albumNumber, localMatch);
                    await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, groupCode, localMatch);
                    await RemovePendingCloudUploadIfUnchangedAsync(localMatch);
                }
                else if (localUtc == cloudUtc)
                {
                    await RemovePendingCloudUploadIfUnchangedAsync(localMatch);
                }
            }
            return changed;
        }

        private async Task<bool> ReconcileMissingUserCloudNotesAsync(
            IFirebaseNoteSync firebaseService,
            string albumNumber,
            string? groupCode,
            CloudNotesFetchResult userCloud,
            CloudNotesFetchResult groupCloud,
            CancellationToken cancellationToken)
        {
            bool changed = false;
            var remainingUserNotes = GetAllNotesIncludingTrash()
                .Where(n => n.SharingMode == NoteSharingMode.BetweenDevices)
                .ToList();

            foreach (var localNote in remainingUserNotes)
            {
                if (userCloud.NotesById.ContainsKey(localNote.Id) ||
                    userCloud.DeletedIds.Contains(localNote.Id) ||
                    _locallyDeletedNoteIds.ContainsKey(localNote.Id))
                {
                    continue;
                }

                // Jeśli notatka została przeniesiona do grupy na innym urządzeniu, zaktualizuje ją faza grupowa
                if (groupCloud.Fetched && groupCloud.NotesById.ContainsKey(localNote.Id))
                {
                    continue;
                }

                if (_pendingCloudUploads.ContainsKey(localNote.Id))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        await firebaseService.SyncNoteToCloudAsync(albumNumber, localNote);
                        cancellationToken.ThrowIfCancellationRequested();
                        await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, groupCode, localNote);
                        await RemovePendingCloudUploadIfUnchangedAsync(localNote);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogCloudError("[NoteService] Pending user upload error", ex);
                        if (FirebaseSecurityHelper.IsAuthorizationDeniedError(ex))
                        {
                            await DowngradeDeniedMissingNoteToLocalOnlyAsync(localNote.Id);
                            changed = true;
                        }
                    }
                }
                else
                {
                    // Notatka zniknęła z chmury (np. zmieniona na LocalOnly na innym urządzeniu) -> usuń z cache'u bez tombstona
                    await PurgeNoteFromLocalCacheAsync(localNote.Id);
                    changed = true;
                }
            }

            return changed;
        }

        private async Task<bool> ReconcileGroupCloudNotesAsync(
            IFirebaseNoteSync firebaseService,
            string? albumNumber,
            string groupCode,
            CloudNotesFetchResult userCloud,
            CloudNotesFetchResult groupCloud,
            CancellationToken cancellationToken)
        {
            bool changed = false;

            // A. Usuń z cache'u notatki wycofane lub usunięte z lobby grupy (bez dodawania blokującego tombstona)
            changed |= await PurgeCloudDeletedGroupNotesAsync(groupCloud);

            // B. Scal notatki z lobby grupy
            changed |= await MergeIncomingGroupCloudNotesAsync(firebaseService, albumNumber, groupCode, userCloud, groupCloud, cancellationToken);

            // C. Uzgodnij lokalne notatki SharedWithAll, których nie ma w lobby grupy
            changed |= await ReconcileMissingGroupCloudNotesAsync(firebaseService, albumNumber, groupCode, groupCloud, cancellationToken);

            var refreshedGroupTicks = await firebaseService.GetGroupNotesLastModifiedTicksAsync(groupCode);
            if (refreshedGroupTicks > 0) _lastSyncedGroupCloudTicks = refreshedGroupTicks;
            return changed;
        }

        private async Task<bool> PurgeCloudDeletedGroupNotesAsync(CloudNotesFetchResult groupCloud)
        {
            bool changed = false;
            foreach (var localNote in GetAllNotesIncludingTrash().Where(n => n.SharingMode == NoteSharingMode.SharedWithAll))
            {
                if (groupCloud.DeletedIds.Contains(localNote.Id))
                {
                    await PurgeNoteFromLocalCacheAsync(localNote.Id);
                    changed = true;
                }
            }
            return changed;
        }

        private async Task<bool> MergeIncomingGroupCloudNotesAsync(
            IFirebaseNoteSync firebaseService,
            string? albumNumber,
            string groupCode,
            CloudNotesFetchResult userCloud,
            CloudNotesFetchResult groupCloud,
            CancellationToken cancellationToken)
        {
            bool changed = false;

            foreach (var gNote in groupCloud.NotesById.Values)
            {
                if (groupCloud.DeletedIds.Contains(gNote.Id) || _locallyDeletedNoteIds.ContainsKey(gNote.Id))
                {
                    continue;
                }

                var localMatch = CaptureNoteSnapshot(gNote.Id);
                if (localMatch == null)
                {
                    var incomingGroupNote = CloneNote(gNote);
                    incomingGroupNote.SharingMode = NoteSharingMode.SharedWithAll;
                    if (string.IsNullOrWhiteSpace(incomingGroupNote.SharedGroupCode)) incomingGroupNote.SharedGroupCode = groupCode;
                    if (await ApplyCloudNoteAsync(incomingGroupNote))
                    {
                        changed = true;
                    }
                    continue;
                }

                var groupUtc = gNote.UpdatedAt.ToUniversalTime();
                var localUtc = localMatch.UpdatedAt.ToUniversalTime();

                bool allowTransitionFromBetweenDevices =
                    localMatch.SharingMode == NoteSharingMode.BetweenDevices &&
                    userCloud.Fetched &&
                    !userCloud.NotesById.ContainsKey(gNote.Id) &&
                    !_pendingCloudUploads.ContainsKey(gNote.Id) &&
                    groupUtc > localUtc;

                // Nigdy nie nadpisuj aktywnej notatki prywatnej (LocalOnly lub BetweenDevices) treścią z lobby grupy
                if (localMatch.SharingMode != NoteSharingMode.SharedWithAll && !allowTransitionFromBetweenDevices)
                {
                    continue;
                }

                if (groupUtc > localUtc)
                {
                    var incomingGroupNote = CloneNote(gNote);
                    incomingGroupNote.SharingMode = NoteSharingMode.SharedWithAll;
                    if (string.IsNullOrWhiteSpace(incomingGroupNote.SharedGroupCode)) incomingGroupNote.SharedGroupCode = groupCode;
                    if (await ApplyCloudNoteAsync(incomingGroupNote, localMatch))
                    {
                        changed = true;
                    }
                }
                else if (localUtc > groupUtc &&
                         localMatch.SharingMode == NoteSharingMode.SharedWithAll &&
                         _pendingCloudUploads.ContainsKey(localMatch.Id))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        await firebaseService.ShareNoteToGroupLobbyAsync(groupCode, localMatch);
                        cancellationToken.ThrowIfCancellationRequested();
                        await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, groupCode, localMatch);
                        await RemovePendingCloudUploadIfUnchangedAsync(localMatch);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogCloudError("[NoteService] Pending group update error", ex);
                        if (FirebaseSecurityHelper.IsAuthorizationDeniedError(ex))
                        {
                            await RemovePendingCloudUploadAsync(localMatch.Id);
                        }
                    }
                }
                else if (localUtc == groupUtc && localMatch.SharingMode == NoteSharingMode.SharedWithAll)
                {
                    await RemovePendingCloudUploadIfUnchangedAsync(localMatch);
                }
            }

            return changed;
        }

        private async Task<bool> ReconcileMissingGroupCloudNotesAsync(
            IFirebaseNoteSync firebaseService,
            string? albumNumber,
            string groupCode,
            CloudNotesFetchResult groupCloud,
            CancellationToken cancellationToken)
        {
            bool changed = false;
            var remainingGroupNotes = GetAllNotesIncludingTrash()
                .Where(n => n.SharingMode == NoteSharingMode.SharedWithAll)
                .ToList();

            foreach (var localNote in remainingGroupNotes)
            {
                if (groupCloud.NotesById.ContainsKey(localNote.Id) ||
                    groupCloud.DeletedIds.Contains(localNote.Id) ||
                    _locallyDeletedNoteIds.ContainsKey(localNote.Id))
                {
                    continue;
                }

                if (_pendingCloudUploads.ContainsKey(localNote.Id))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        await firebaseService.ShareNoteToGroupLobbyAsync(groupCode, localNote);
                        cancellationToken.ThrowIfCancellationRequested();
                        await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, groupCode, localNote);
                        await RemovePendingCloudUploadIfUnchangedAsync(localNote);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogCloudError("[NoteService] Pending group upload error", ex);
                        if (FirebaseSecurityHelper.IsAuthorizationDeniedError(ex))
                        {
                            await DowngradeDeniedMissingNoteToLocalOnlyAsync(localNote.Id);
                            changed = true;
                        }
                    }
                }
                else
                {
                    // Notatka zniknęła z lobby grupy na innym urządzeniu -> usuń z lokalnego cache'u
                    await PurgeNoteFromLocalCacheAsync(localNote.Id);
                    changed = true;
                }
            }

            return changed;
        }

        private async Task DowngradeDeniedMissingNoteToLocalOnlyAsync(Guid noteId)
        {
            Note? snapshot = null;
            lock (_notes)
            {
                var existing = _notes.FirstOrDefault(n => n.Id == noteId);
                if (existing != null)
                {
                    existing.SharingMode = NoteSharingMode.LocalOnly;
                    existing.SharedGroupCode = string.Empty;
                    snapshot = CloneNote(existing);
                }
            }

            await RemovePendingCloudUploadAsync(noteId);
            if (_pendingCloudUploads.IsEmpty)
            {
                _hasPendingLocalSyncChanges = false;
            }
            if (snapshot != null)
            {
                await PersistNoteToDbAsync(snapshot);
            }
        }

        /// <summary>
        /// Propaguje trwałe usunięcie notatki do właściwej przestrzeni chmurowej zgodnie z trybem udostępniania.
        /// Notatki <see cref="NoteSharingMode.LocalOnly"/> nigdy nie wysyłają tombstone'ów do chmury,
        /// a tombstone grupowy jest zapisywany wyłącznie dla notatek <see cref="NoteSharingMode.SharedWithAll"/>.
        /// </summary>
        public async Task PropagatePermanentDeleteToCloudAsync(
            Note? deletedNote,
            IFirebaseNoteSync? firebaseService,
            string? albumNumber,
            string? groupCode)
        {
            if (deletedNote == null || firebaseService == null) return;

            if (deletedNote.SharingMode == NoteSharingMode.LocalOnly)
            {
                return;
            }

            if (deletedNote.SharingMode == NoteSharingMode.BetweenDevices)
            {
                if (!string.IsNullOrWhiteSpace(albumNumber))
                {
                    await firebaseService.DeleteNoteFromCloudAsync(albumNumber, deletedNote.Id);
                }
                return;
            }

            if (deletedNote.SharingMode == NoteSharingMode.SharedWithAll)
            {
                var targetGroup = !string.IsNullOrWhiteSpace(groupCode)
                    ? groupCode
                    : deletedNote.SharedGroupCode;
                if (!string.IsNullOrWhiteSpace(targetGroup))
                {
                    await firebaseService.UnshareNoteFromGroupLobbyAsync(targetGroup, deletedNote.Id);
                }
            }
        }

        private static Dictionary<Guid, Note> DeduplicateNotesById(IEnumerable<Note>? notes)
        {
            var map = new Dictionary<Guid, Note>();
            if (notes == null) return map;

            foreach (var note in notes)
            {
                if (note == null || note.Id == Guid.Empty) continue;
                if (!map.TryGetValue(note.Id, out var existing) ||
                    note.UpdatedAt.ToUniversalTime() > existing.UpdatedAt.ToUniversalTime())
                {
                    map[note.Id] = note;
                }
            }
            return map;
        }

        private async Task<bool> ApplyCloudNoteAsync(Note cloudNote, Note? existingLocalForMerge = null)
        {
            if (IsDisposed || cloudNote == null) return false;

            var incoming = CloneNote(cloudNote);
            incoming.Content = StripHeavyDataUris(incoming.Content);

            // Bezwarunkowo wyzeruj ścieżki dyskowe pochodzące z chmury przed ewentualnym odtworzeniem lokalnych
            StripAttachmentLocalPaths(incoming);
            if (existingLocalForMerge != null)
            {
                MergeLocalAttachmentPaths(existingLocalForMerge, incoming);
            }

            Note dbSnapshot;
            lock (_notes)
            {
                var idx = _notes.FindIndex(n => n.Id == incoming.Id);
                if (idx >= 0)
                {
                    if (_notes[idx].UpdatedAt.ToUniversalTime() > incoming.UpdatedAt.ToUniversalTime())
                    {
                        return false;
                    }
                    _notes[idx] = incoming;
                }
                else
                {
                    _notes.Add(incoming);
                }
                dbSnapshot = CloneNote(incoming);
            }

            await PersistNoteToDbAsync(dbSnapshot).ConfigureAwait(false);
            await RemovePendingCloudUploadIfUnchangedAsync(dbSnapshot).ConfigureAwait(false);
            return true;
        }
    }
}
