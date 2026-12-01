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

            var normalizedGroupCode = string.IsNullOrWhiteSpace(groupCode) ? string.Empty : groupCode.Trim();
            if (newScope == NoteSharingMode.SharedWithAll && string.IsNullOrEmpty(normalizedGroupCode))
            {
                Console.WriteLine("[NoteService] ChangeNoteSharingModeAsync blocked: user is not a member of any group.");
                return false;
            }

            var oldScope = note.SharingMode;
            var effectiveGroupCode = normalizedGroupCode;

            note.SharingMode = newScope;
            note.SharedGroupCode = newScope == NoteSharingMode.SharedWithAll ? effectiveGroupCode : string.Empty;
            note.UpdatedAt = DateTime.UtcNow;

            if (oldScope != newScope)
            {
                ClearUploadedAttachmentKeysForNote(note.Id);
            }

            await SaveNoteAsync(note);

            if (firebaseService == null) return true;

            await _syncLock.WaitAsync();
            try
            {
                bool targetUploadSucceeded = true;

                if (newScope == NoteSharingMode.BetweenDevices)
                {
                    if (!string.IsNullOrWhiteSpace(albumNumber))
                    {
                        try
                        {
                            await firebaseService.SyncNoteToCloudAsync(albumNumber, note);
                            await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, effectiveGroupCode, note);
                            await RemovePendingCloudUploadAsync(note.Id);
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
                else if (newScope == NoteSharingMode.SharedWithAll)
                {
                    try
                    {
                        await firebaseService.ShareNoteToGroupLobbyAsync(effectiveGroupCode, note);
                        await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, effectiveGroupCode, note);
                        await RemovePendingCloudUploadAsync(note.Id);
                    }
                    catch (Exception ex)
                    {
                        targetUploadSucceeded = false;
                        LogCloudError("[NoteService] ChangeNoteSharingModeAsync group cloud upload error", ex);
                    }
                }

                if (oldScope != newScope && (newScope == NoteSharingMode.LocalOnly || targetUploadSucceeded))
                {
                    if (oldScope == NoteSharingMode.BetweenDevices && !string.IsNullOrWhiteSpace(albumNumber))
                    {
                        try
                        {
                            await firebaseService.UnsyncNoteFromCloudAsync(albumNumber, note.Id);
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
                                await firebaseService.UnshareNoteFromGroupLobbyAsync(normalizedGroupCode, note.Id);
                            }
                            catch (Exception ex)
                            {
                                LogCloudError("[NoteService] ChangeNoteSharingModeAsync group cloud delete error", ex);
                            }
                        }

                        if (newScope == NoteSharingMode.LocalOnly && !string.IsNullOrWhiteSpace(albumNumber))
                        {
                            try
                            {
                                await firebaseService.UnsyncNoteFromCloudAsync(albumNumber, note.Id);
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
            finally
            {
                _syncLock.Release();
            }

            return true;
        }

        /// <summary>
        /// Immediately pushes a single cloud-enabled note (and its attachments) to its designated Firebase RTDB node.
        /// </summary>
        public async Task SyncSingleNoteToCloudAsync(Note note, IFirebaseNoteSync? firebaseService, string? albumNumber, string? groupCode)
        {
            if (note == null || firebaseService == null || note.SharingMode == NoteSharingMode.LocalOnly) return;

            if (note.SharingMode == NoteSharingMode.SharedWithAll && string.IsNullOrWhiteSpace(groupCode))
            {
                Console.WriteLine("[NoteService] SyncSingleNoteToCloudAsync skipped: user is not a member of any group.");
                return;
            }

            await _syncLock.WaitAsync();
            try
            {
                if (note.SharingMode == NoteSharingMode.BetweenDevices)
                {
                    if (string.IsNullOrWhiteSpace(albumNumber)) return;
                    await firebaseService.SyncNoteToCloudAsync(albumNumber, note);
                    await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, groupCode, note);
                    await RemovePendingCloudUploadAsync(note.Id);
                    var uTicks = await firebaseService.GetUserNotesLastModifiedTicksAsync(albumNumber);
                    if (uTicks > 0) _lastSyncedUserCloudTicks = uTicks;
                }
                else if (note.SharingMode == NoteSharingMode.SharedWithAll)
                {
                    var targetGroup = groupCode!.Trim();
                    await firebaseService.ShareNoteToGroupLobbyAsync(targetGroup, note);
                    await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, targetGroup, note);
                    await RemovePendingCloudUploadAsync(note.Id);
                    var gTicks = await firebaseService.GetGroupNotesLastModifiedTicksAsync(targetGroup);
                    if (gTicks > 0) _lastSyncedGroupCloudTicks = gTicks;
                }
            }
            catch (Exception ex)
            {
                LogCloudError("[NoteService] SyncSingleNoteToCloudAsync error", ex);
            }
            finally
            {
                _syncLock.Release();
            }
        }

        /// <summary>
        /// Synchronizes notes between current device, user's private cloud (BetweenDevices),
        /// and university group shared notes (SharedWithAll) using Delta Sync timestamp checks.
        /// </summary>
        public async Task SyncWithCloudAsync(IFirebaseNoteSync firebaseService, string? albumNumber, string? groupCode, bool forceFullSync = false)
        {
            if (firebaseService == null) return;

            if (forceFullSync)
            {
                if (!await _syncLock.WaitAsync(TimeSpan.FromSeconds(10))) return;
            }
            else
            {
                if (!await _syncLock.WaitAsync(0)) return;
            }

            try
            {
                await EnsureInitializedAsync();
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
                            var cloudUserNotes = await firebaseService.GetUserNotesFromCloudAsync(albumNumber);
                            cloudUserMap = DeduplicateNotesById(cloudUserNotes);
                            userCloudFetched = true;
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
                    var remoteGroupTicks = await firebaseService.GetGroupNotesLastModifiedTicksAsync(groupCode);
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
                            var groupNotes = await firebaseService.GetGroupSharedNotesAsync(groupCode);
                            cloudGroupMap = DeduplicateNotesById(groupNotes);
                            groupCloudFetched = true;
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
                            localMatch = _notes.FirstOrDefault(l => l.Id == cloudNote.Id);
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

                            await ApplyCloudNoteAsync(cloudNote);
                            anyChangesApplied = true;
                        }
                        else
                        {
                            var cloudUtc = cloudNote.UpdatedAt.ToUniversalTime();
                            var localUtc = localMatch.UpdatedAt.ToUniversalTime();
                            if (cloudUtc > localUtc)
                            {
                                await ApplyCloudNoteAsync(cloudNote, localMatch);
                                anyChangesApplied = true;
                            }
                            else if (localUtc > cloudUtc && localMatch.SharingMode == NoteSharingMode.BetweenDevices)
                            {
                                await firebaseService.SyncNoteToCloudAsync(albumNumber!, localMatch);
                                await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, groupCode, localMatch);
                                await RemovePendingCloudUploadAsync(localMatch.Id);
                            }
                            else if (localUtc == cloudUtc)
                            {
                                await RemovePendingCloudUploadAsync(localMatch.Id);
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
                            try
                            {
                                await firebaseService.SyncNoteToCloudAsync(albumNumber!, localNote);
                                await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, groupCode, localNote);
                                await RemovePendingCloudUploadAsync(localNote.Id);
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
                            localMatch = _notes.FirstOrDefault(l => l.Id == gNote.Id);
                        }

                        if (localMatch == null)
                        {
                            gNote.SharingMode = NoteSharingMode.SharedWithAll;
                            if (string.IsNullOrWhiteSpace(gNote.SharedGroupCode)) gNote.SharedGroupCode = groupCode!;
                            await ApplyCloudNoteAsync(gNote);
                            anyChangesApplied = true;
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
                                gNote.SharingMode = NoteSharingMode.SharedWithAll;
                                if (string.IsNullOrWhiteSpace(gNote.SharedGroupCode)) gNote.SharedGroupCode = groupCode!;
                                await ApplyCloudNoteAsync(gNote, localMatch);
                                anyChangesApplied = true;
                            }
                            else if (localUtc > groupUtc &&
                                     localMatch.SharingMode == NoteSharingMode.SharedWithAll &&
                                     _pendingCloudUploads.ContainsKey(localMatch.Id))
                            {
                                try
                                {
                                    await firebaseService.ShareNoteToGroupLobbyAsync(groupCode!, localMatch);
                                    await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, groupCode, localMatch);
                                    await RemovePendingCloudUploadAsync(localMatch.Id);
                                }
                                catch (Exception ex)
                                {
                                    LogCloudError("[NoteService] Pending group update error", ex);
                                }
                            }
                            else if (localUtc == groupUtc && localMatch.SharingMode == NoteSharingMode.SharedWithAll)
                            {
                                await RemovePendingCloudUploadAsync(localMatch.Id);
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
                            try
                            {
                                await firebaseService.ShareNoteToGroupLobbyAsync(groupCode!, localNote);
                                await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, groupCode, localNote);
                                await RemovePendingCloudUploadAsync(localNote.Id);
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
                if (anyChangesApplied)
                {
                    OnNotesChanged?.Invoke();
                }
            }
            catch (Exception ex)
            {
                LogCloudError("[NoteService] SyncWithCloudAsync error", ex);
            }
            finally
            {
                _syncLock.Release();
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

        private async Task ApplyCloudNoteAsync(Note cloudNote, Note? existingLocalForMerge = null)
        {
            if (cloudNote == null) return;
            cloudNote.Content = StripHeavyDataUris(cloudNote.Content);

            // Bezwarunkowo wyzeruj ścieżki dyskowe pochodzące z chmury przed ewentualnym odtworzeniem lokalnych
            StripAttachmentLocalPaths(cloudNote);
            if (existingLocalForMerge != null)
            {
                MergeLocalAttachmentPaths(existingLocalForMerge, cloudNote);
            }

            lock (_notes)
            {
                var idx = _notes.FindIndex(n => n.Id == cloudNote.Id);
                if (idx >= 0) _notes[idx] = cloudNote;
                else _notes.Add(cloudNote);
            }

            await PersistNoteToDbAsync(cloudNote);
            await RemovePendingCloudUploadAsync(cloudNote.Id);
        }
    }
}
