using Portal_Studenta.Models;

namespace Portal_Studenta.Services
{
    public partial class NoteService
    {
        /// <summary>
        /// Synchronizes notes between current device, user's private cloud (BetweenDevices),
        /// and university group shared notes (SharedWithAll) using Delta Sync timestamp checks.
        /// </summary>
        public async Task SyncWithCloudAsync(IFirebaseNoteSync firebaseService, string? albumNumber, string? groupCode, bool forceFullSync = false)
        {
            if (firebaseService == null) return;
            if (!await _syncLock.WaitAsync(0)) return;

            try
            {
                await EnsureInitializedAsync();
                long syncStartVersion = Interlocked.Read(ref _localChangeVersion);
                var localNotesSnapshot = GetAllNotesIncludingTrash();
                bool anyChangesApplied = false;
                bool hadPendingLocal = _hasPendingLocalSyncChanges;

                // 1. Synchronizacja prywatna (Moje urządzenia - BetweenDevices & SharedWithAll)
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
                        var cloudDeletedIds = await firebaseService.GetDeletedNoteIdsFromCloudAsync(albumNumber);

                        // A. Usuń notatki trwale skasowane w chmurze
                        foreach (var localNote in localNotesSnapshot)
                        {
                            // Notatki oznaczone jako LocalOnly są przechowywane wyłącznie na tym urządzeniu i nie mogą być usuwane przez zdalny tombstone
                            if (localNote.SharingMode == NoteSharingMode.LocalOnly)
                                continue;

                            if (cloudDeletedIds.Contains(localNote.Id) || _locallyDeletedNoteIds.ContainsKey(localNote.Id))
                            {
                                await DeleteNoteAsync(localNote.Id);
                                anyChangesApplied = true;
                            }
                        }

                        var cloudUserNotes = await firebaseService.GetUserNotesFromCloudAsync(albumNumber);
                        var cloudMap = cloudUserNotes.ToDictionary(n => n.Id, n => n);

                        // Odśwież migawkę po usunięciach
                        localNotesSnapshot = GetAllNotesIncludingTrash();

                        foreach (var cloudNote in cloudUserNotes)
                        {
                            // Jeśli notatka została trwale skasowana lokalnie, ale jeszcze wisi w chmurze, usuń z chmury i pomiń
                            if (_locallyDeletedNoteIds.ContainsKey(cloudNote.Id) || cloudDeletedIds.Contains(cloudNote.Id))
                            {
                                await firebaseService.DeleteNoteFromCloudAsync(albumNumber, cloudNote.Id);
                                continue;
                            }

                            Note? localMatch;
                            lock (_notes)
                            {
                                localMatch = _notes.FirstOrDefault(l => l.Id == cloudNote.Id);
                            }

                            if (localMatch == null)
                            {
                                if (_locallyDeletedNoteIds.ContainsKey(cloudNote.Id))
                                {
                                    await firebaseService.DeleteNoteFromCloudAsync(albumNumber, cloudNote.Id);
                                    continue;
                                }
                                // Nowa notatka z drugiego urządzenia (np. utworzona na telefonie)
                                await ApplyCloudNoteAsync(cloudNote);
                                anyChangesApplied = true;
                            }
                            else
                            {
                                var cloudUtc = cloudNote.UpdatedAt.ToUniversalTime();
                                var localUtc = localMatch.UpdatedAt.ToUniversalTime();
                                if (cloudUtc > localUtc)
                                {
                                    // Zachowaj lokalne ścieżki załączników, jeśli są już pobrane na tym urządzeniu
                                    MergeLocalAttachmentPaths(localMatch, cloudNote);
                                    await ApplyCloudNoteAsync(cloudNote);
                                    anyChangesApplied = true;
                                }
                                else if (localUtc > cloudUtc && localMatch.SharingMode != NoteSharingMode.LocalOnly)
                                {
                                    // Notatka lokalna jest nowsza – zaktualizuj chmurę oraz wyślij załączniki
                                    await firebaseService.SyncNoteToCloudAsync(albumNumber, localMatch);
                                    await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, groupCode, localMatch);
                                }
                            }
                        }

                        // Wyślij lokalne notatki BetweenDevices/SharedWithAll, których jeszcze nie ma w chmurze
                        foreach (var localNote in localNotesSnapshot.Where(n => n.SharingMode is NoteSharingMode.BetweenDevices or NoteSharingMode.SharedWithAll))
                        {
                            if (!cloudMap.ContainsKey(localNote.Id) &&
                                !cloudDeletedIds.Contains(localNote.Id) &&
                                !_locallyDeletedNoteIds.ContainsKey(localNote.Id))
                            {
                                await firebaseService.SyncNoteToCloudAsync(albumNumber, localNote);
                                await UploadNoteAttachmentsToCloudAsync(firebaseService, albumNumber, groupCode, localNote);
                            }
                        }

                        _lastSyncedUserCloudTicks = await firebaseService.GetUserNotesLastModifiedTicksAsync(albumNumber);
                    }
                }

                // 2. Synchronizacja grupowa (Udostępnione wszystkim - SharedWithAll)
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
                        var groupDeletedIds = await firebaseService.GetGroupDeletedNoteIdsFromCloudAsync(groupCode);

                        // Usuń lokalnie notatki usunięte z lobby grupy
                        foreach (var localNote in localNotesSnapshot.Where(n => n.SharingMode == NoteSharingMode.SharedWithAll))
                        {
                            if (groupDeletedIds.Contains(localNote.Id))
                            {
                                await DeleteNoteAsync(localNote.Id);
                                anyChangesApplied = true;
                            }
                        }

                        var groupNotes = await firebaseService.GetGroupSharedNotesAsync(groupCode);

                        foreach (var gNote in groupNotes)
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
                                if (_locallyDeletedNoteIds.ContainsKey(gNote.Id))
                                {
                                    continue;
                                }
                                gNote.SharingMode = NoteSharingMode.SharedWithAll;
                                await ApplyCloudNoteAsync(gNote);
                                anyChangesApplied = true;
                            }
                            else if (gNote.UpdatedAt.ToUniversalTime() > localMatch.UpdatedAt.ToUniversalTime())
                            {
                                gNote.SharingMode = NoteSharingMode.SharedWithAll;
                                MergeLocalAttachmentPaths(localMatch, gNote);
                                await ApplyCloudNoteAsync(gNote);
                                anyChangesApplied = true;
                            }
                        }

                        _lastSyncedGroupCloudTicks = await firebaseService.GetGroupNotesLastModifiedTicksAsync(groupCode);
                    }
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
                Console.WriteLine($"[NoteService] SyncWithCloudAsync error: {ex.Message}");
            }
            finally
            {
                _syncLock.Release();
            }
        }

        private async Task ApplyCloudNoteAsync(Note cloudNote)
        {
            if (cloudNote == null) return;
            cloudNote.Content = StripHeavyDataUris(cloudNote.Content);

            lock (_notes)
            {
                var idx = _notes.FindIndex(n => n.Id == cloudNote.Id);
                if (idx >= 0) _notes[idx] = cloudNote;
                else _notes.Add(cloudNote);
            }

            await PersistNoteToDbAsync(cloudNote);
        }
    }
}
