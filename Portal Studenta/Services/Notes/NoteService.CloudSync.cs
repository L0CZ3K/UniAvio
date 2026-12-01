using Portal_Studenta.Models;

namespace Portal_Studenta.Services
{
    public partial class NoteService
    {
        internal Action<string>? DiagnosticLogger { get; set; }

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
            var effectiveGroupCode = normalizedGroupCode;
            lock (_notes)
            {
                oldScope = note.SharingMode;
                note.SharingMode = newScope;
                note.SharedGroupCode = newScope == NoteSharingMode.SharedWithAll ? effectiveGroupCode : string.Empty;
                note.UpdatedAt = DateTime.UtcNow;
            }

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
                bool targetUploadSucceeded = true;

                if (cloudSnapshot.SharingMode == NoteSharingMode.BetweenDevices)
                {
                    if (!string.IsNullOrWhiteSpace(albumNumber))
                    {
                        try
                        {
                            await firebaseService.SyncNoteToCloudAsync(albumNumber, cloudSnapshot);
                            await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, effectiveGroupCode, cloudSnapshot);
                            await RemovePendingCloudUploadIfUnchangedAsync(cloudSnapshot);
                        }
                        catch (Exception ex)
                        {
                            targetUploadSucceeded = false;
                            LogCloudError("[NoteService] ChangeNoteSharingModeAsync user cloud upload error", ex);
                        }
                    }
                    else
                    {
                        targetUploadSucceeded = false;
                        Console.WriteLine("[NoteService] ChangeNoteSharingModeAsync user cloud skipped: missing user UID/album.");
                    }
                }
                else if (cloudSnapshot.SharingMode == NoteSharingMode.SharedWithAll)
                {
                    try
                    {
                        await firebaseService.ShareNoteToGroupLobbyAsync(effectiveGroupCode, cloudSnapshot);
                        await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, effectiveGroupCode, cloudSnapshot);
                        await RemovePendingCloudUploadIfUnchangedAsync(cloudSnapshot);
                    }
                    catch (Exception ex)
                    {
                        targetUploadSucceeded = false;
                        LogCloudError("[NoteService] ChangeNoteSharingModeAsync group cloud upload error", ex);
                    }
                }

                if (oldScope != cloudSnapshot.SharingMode && (cloudSnapshot.SharingMode == NoteSharingMode.LocalOnly || targetUploadSucceeded))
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
                    }
                    else if (oldScope == NoteSharingMode.SharedWithAll)
                    {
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
                }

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
                bool userCloudFetched = false;
                HashSet<Guid> cloudDeletedIds = new();
                Dictionary<Guid, Note> cloudUserMap = new();

                if (!string.IsNullOrWhiteSpace(albumNumber))
                {
                    var remoteUserTicks = await firebaseService.GetUserNotesLastModifiedTicksAsync(albumNumber);
                    cancellationToken.ThrowIfCancellationRequested();
                    bool shouldSyncUser = forceFullSync ||
                                          hadPendingLocal ||
                                          _lastSyncedUserCloudTicks == 0 ||
                                          remoteUserTicks == 0 ||
                                          remoteUserTicks != _lastSyncedUserCloudTicks;

                    if (shouldSyncUser)
                    {
                        try
                        {
                            cloudDeletedIds = await firebaseService.GetDeletedNoteIdsFromCloudAsync(albumNumber);
                            cancellationToken.ThrowIfCancellationRequested();
                            var cloudUserNotes = await firebaseService.GetUserNotesFromCloudAsync(albumNumber);
                            cancellationToken.ThrowIfCancellationRequested();
                            cloudUserMap = DeduplicateNotesById(cloudUserNotes);
                            userCloudFetched = true;
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            LogCloudError("[NoteService] SyncWithCloudAsync user cloud fetch error", ex);
                        }
                    }
                }

                bool groupCloudFetched = false;
                HashSet<Guid> groupDeletedIds = new();
                Dictionary<Guid, Note> cloudGroupMap = new();

                if (!string.IsNullOrWhiteSpace(groupCode))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var remoteGroupTicks = await firebaseService.GetGroupNotesLastModifiedTicksAsync(groupCode);
                    cancellationToken.ThrowIfCancellationRequested();
                    bool shouldSyncGroup = forceFullSync ||
                                           hadPendingLocal ||
                                           _lastSyncedGroupCloudTicks == 0 ||
                                           remoteGroupTicks == 0 ||
                                           remoteGroupTicks != _lastSyncedGroupCloudTicks;

                    if (shouldSyncGroup)
                    {
                        try
                        {
                            groupDeletedIds = await firebaseService.GetGroupDeletedNoteIdsFromCloudAsync(groupCode);
                            cancellationToken.ThrowIfCancellationRequested();
                            var groupNotes = await firebaseService.GetGroupSharedNotesAsync(groupCode);
                            cancellationToken.ThrowIfCancellationRequested();
                            cloudGroupMap = DeduplicateNotesById(groupNotes);
                            groupCloudFetched = true;
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            LogCloudError("[NoteService] SyncWithCloudAsync group cloud fetch error", ex);
                        }
                    }
                }

                // 2. Uzgadnianie chmury prywatnej użytkownika (BetweenDevices)
                if (userCloudFetched)
                {
                    var localNotesSnapshot = GetAllNotesIncludingTrash();

                    // A. Usuń notatki trwale skasowane w chmurze użytkownika
                    foreach (var localNote in localNotesSnapshot)
                    {
                        // Notatki LocalOnly są wyłącznie lokalne; notatki aktywne w lobby grupy należą do fazy grupowej
                        if (localNote.SharingMode == NoteSharingMode.LocalOnly)
                            continue;
                        if (localNote.SharingMode == NoteSharingMode.SharedWithAll && groupCloudFetched && cloudGroupMap.ContainsKey(localNote.Id))
                            continue;

                        if (cloudDeletedIds.Contains(localNote.Id) || _locallyDeletedNoteIds.ContainsKey(localNote.Id))
                        {
                            await DeleteNoteAsync(localNote.Id);
                            anyChangesApplied = true;
                        }
                    }

                    // B. Scal notatki pobrane z chmury użytkownika
                    foreach (var cloudNote in cloudUserMap.Values)
                    {
                        if (_locallyDeletedNoteIds.ContainsKey(cloudNote.Id) || cloudDeletedIds.Contains(cloudNote.Id))
                        {
                            await firebaseService.DeleteNoteFromCloudAsync(albumNumber!, cloudNote.Id);
                            continue;
                        }

                        Note? localMatch;
                        lock (_notes)
                        {
                            var match = _notes.FirstOrDefault(l => l.Id == cloudNote.Id);
                            localMatch = match != null ? CloneNote(match) : null;
                        }

                        if (localMatch == null)
                        {
                            // Jeśli ta sama notatka ma nowszą wersję w lobby grupy, oddaj ją fazie grupowej
                            if (groupCloudFetched &&
                                cloudGroupMap.TryGetValue(cloudNote.Id, out var newerGroupCopy) &&
                                newerGroupCopy.UpdatedAt.ToUniversalTime() >= cloudNote.UpdatedAt.ToUniversalTime())
                            {
                                continue;
                            }

                            if (await ApplyCloudNoteAsync(cloudNote))
                            {
                                anyChangesApplied = true;
                            }
                        }
                        else
                        {
                            var cloudUtc = cloudNote.UpdatedAt.ToUniversalTime();
                            var localUtc = localMatch.UpdatedAt.ToUniversalTime();
                            if (cloudUtc > localUtc)
                            {
                                if (await ApplyCloudNoteAsync(cloudNote, localMatch))
                                {
                                    anyChangesApplied = true;
                                }
                            }
                            else if (localUtc > cloudUtc && localMatch.SharingMode == NoteSharingMode.BetweenDevices)
                            {
                                await firebaseService.SyncNoteToCloudAsync(albumNumber!, localMatch);
                                await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, groupCode, localMatch);
                                await RemovePendingCloudUploadIfUnchangedAsync(localMatch);
                            }
                            else if (localUtc == cloudUtc)
                            {
                                await RemovePendingCloudUploadIfUnchangedAsync(localMatch);
                            }
                        }
                    }

                    // C. Uzgodnij lokalne notatki BetweenDevices, których nie ma w chmurze użytkownika
                    var remainingUserNotes = GetAllNotesIncludingTrash()
                        .Where(n => n.SharingMode == NoteSharingMode.BetweenDevices)
                        .ToList();

                    foreach (var localNote in remainingUserNotes)
                    {
                        if (cloudUserMap.ContainsKey(localNote.Id) ||
                            cloudDeletedIds.Contains(localNote.Id) ||
                            _locallyDeletedNoteIds.ContainsKey(localNote.Id))
                        {
                            continue;
                        }

                        // Jeśli notatka została przeniesiona do grupy na innym urządzeniu, zaktualizuje ją faza grupowa
                        if (groupCloudFetched && cloudGroupMap.ContainsKey(localNote.Id))
                        {
                            continue;
                        }

                        if (_pendingCloudUploads.ContainsKey(localNote.Id))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            try
                            {
                                await firebaseService.SyncNoteToCloudAsync(albumNumber!, localNote);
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
                            }
                        }
                        else
                        {
                            // Notatka zniknęła z chmury (np. zmieniona na LocalOnly na innym urządzeniu) -> usuń z cache'u bez tombstona
                            await PurgeNoteFromLocalCacheAsync(localNote.Id);
                            anyChangesApplied = true;
                        }
                    }

                    var refreshedUserTicks = await firebaseService.GetUserNotesLastModifiedTicksAsync(albumNumber!);
                    if (refreshedUserTicks > 0) _lastSyncedUserCloudTicks = refreshedUserTicks;
                }

                // 3. Uzgadnianie notatek grupowych (SharedWithAll) na świeżej migawce
                if (groupCloudFetched)
                {
                    var groupSnapshot = GetAllNotesIncludingTrash();

                    // A. Usuń z cache'u notatki wycofane lub usunięte z lobby grupy (bez dodawania blokującego tombstona)
                    foreach (var localNote in groupSnapshot.Where(n => n.SharingMode == NoteSharingMode.SharedWithAll))
                    {
                        if (groupDeletedIds.Contains(localNote.Id))
                        {
                            await PurgeNoteFromLocalCacheAsync(localNote.Id);
                            anyChangesApplied = true;
                        }
                    }

                    // B. Scal notatki z lobby grupy
                    foreach (var gNote in cloudGroupMap.Values)
                    {
                        if (groupDeletedIds.Contains(gNote.Id) || _locallyDeletedNoteIds.ContainsKey(gNote.Id))
                        {
                            continue;
                        }

                        Note? localMatch;
                        lock (_notes)
                        {
                            var match = _notes.FirstOrDefault(l => l.Id == gNote.Id);
                            localMatch = match != null ? CloneNote(match) : null;
                        }

                        if (localMatch == null)
                        {
                            var incomingGroupNote = CloneNote(gNote);
                            incomingGroupNote.SharingMode = NoteSharingMode.SharedWithAll;
                            if (string.IsNullOrWhiteSpace(incomingGroupNote.SharedGroupCode)) incomingGroupNote.SharedGroupCode = groupCode!;
                            if (await ApplyCloudNoteAsync(incomingGroupNote))
                            {
                                anyChangesApplied = true;
                            }
                        }
                        else
                        {
                            var groupUtc = gNote.UpdatedAt.ToUniversalTime();
                            var localUtc = localMatch.UpdatedAt.ToUniversalTime();

                            bool allowTransitionFromBetweenDevices =
                                localMatch.SharingMode == NoteSharingMode.BetweenDevices &&
                                userCloudFetched &&
                                !cloudUserMap.ContainsKey(gNote.Id) &&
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
                                if (string.IsNullOrWhiteSpace(incomingGroupNote.SharedGroupCode)) incomingGroupNote.SharedGroupCode = groupCode!;
                                if (await ApplyCloudNoteAsync(incomingGroupNote, localMatch))
                                {
                                    anyChangesApplied = true;
                                }
                            }
                            else if (localUtc > groupUtc &&
                                     localMatch.SharingMode == NoteSharingMode.SharedWithAll &&
                                     _pendingCloudUploads.ContainsKey(localMatch.Id))
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                try
                                {
                                    await firebaseService.ShareNoteToGroupLobbyAsync(groupCode!, localMatch);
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
                                }
                            }
                            else if (localUtc == groupUtc && localMatch.SharingMode == NoteSharingMode.SharedWithAll)
                            {
                                await RemovePendingCloudUploadIfUnchangedAsync(localMatch);
                            }
                        }
                    }

                    // C. Uzgodnij lokalne notatki SharedWithAll, których nie ma w lobby grupy
                    var remainingGroupNotes = GetAllNotesIncludingTrash()
                        .Where(n => n.SharingMode == NoteSharingMode.SharedWithAll)
                        .ToList();

                    foreach (var localNote in remainingGroupNotes)
                    {
                        if (cloudGroupMap.ContainsKey(localNote.Id) ||
                            groupDeletedIds.Contains(localNote.Id) ||
                            _locallyDeletedNoteIds.ContainsKey(localNote.Id))
                        {
                            continue;
                        }

                        if (_pendingCloudUploads.ContainsKey(localNote.Id))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            try
                            {
                                await firebaseService.ShareNoteToGroupLobbyAsync(groupCode!, localNote);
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
                            }
                        }
                        else
                        {
                            // Notatka zniknęła z lobby grupy na innym urządzeniu -> usuń z lokalnego cache'u
                            await PurgeNoteFromLocalCacheAsync(localNote.Id);
                            anyChangesApplied = true;
                        }
                    }

                    var refreshedGroupTicks = await firebaseService.GetGroupNotesLastModifiedTicksAsync(groupCode!);
                    if (refreshedGroupTicks > 0) _lastSyncedGroupCloudTicks = refreshedGroupTicks;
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
