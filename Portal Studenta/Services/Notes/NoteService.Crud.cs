using System.Text.RegularExpressions;
using Portal_Studenta.Models;

namespace Portal_Studenta.Services
{
    public partial class NoteService
    {
        // =======================================================
        // METODY ZGODNE Z ISTNIEJĄCYMI TESTAMI I KODEM
        // =======================================================

        /// <summary>
        /// Returns all active (non-deleted) notes ordered with pinned notes first, then descending by last update timestamp.
        /// </summary>
        public List<Note> GetAllNotes()
        {
            lock (_notes)
            {
                return _notes.Where(n => !n.IsDeleted)
                             .OrderByDescending(n => n.IsPinned)
                             .ThenByDescending(n => n.UpdatedAt.ToUniversalTime())
                             .ToList();
            }
        }

        /// <summary>
        /// Returns all soft-deleted notes currently in the Trash folder (kept for 7 days).
        /// </summary>
        public List<Note> GetTrashedNotes()
        {
            lock (_notes)
            {
                return _notes.Where(n => n.IsDeleted)
                             .OrderByDescending(n => n.DeletedAt ?? n.UpdatedAt)
                             .ToList();
            }
        }

        private List<Note> GetAllNotesIncludingTrash()
        {
            lock (_notes)
            {
                return _notes.Select(CloneNote).ToList();
            }
        }

        /// <summary>
        /// Returns notes associated with a specific university lesson.
        /// </summary>
        public List<Note> GetNotesForLesson(string subject, string type, DateTime date)
        {
            if (string.IsNullOrWhiteSpace(subject)) throw new ArgumentException("Subject cannot be null or whitespace.", nameof(subject));
            if (string.IsNullOrWhiteSpace(type)) throw new ArgumentException("Type cannot be null or whitespace.", nameof(type));

            lock (_notes)
            {
                return _notes.Where(n =>
                    !n.IsDeleted &&
                    string.Equals(n.Subject, subject, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(n.LessonType, type, StringComparison.OrdinalIgnoreCase) &&
                    n.LessonDate.Date == date.Date)
                    .OrderByDescending(n => n.CreatedAt)
                    .ToList();
            }
        }

        /// <summary>
        /// Adds or updates a note in memory and enqueues ordered background persistence to SQLite.
        /// </summary>
        public void AddNote(Note note)
        {
            if (note == null) throw new ArgumentNullException(nameof(note), "Note cannot be null.");
            if (IsDisposed) return;

            var queuedAt = DateTime.UtcNow;
            _locallyDeletedNoteIds.TryRemove(note.Id, out _);
            if (note.SharingMode != NoteSharingMode.LocalOnly)
            {
                _pendingCloudUploads[note.Id] = queuedAt;
            }
            else
            {
                _pendingCloudUploads.TryRemove(note.Id, out _);
            }
            _hasPendingLocalSyncChanges = true;
            Interlocked.Increment(ref _localChangeVersion);

            Note dbSnapshot;
            lock (_notes)
            {
                note.Content = StripHeavyDataUris(note.Content);
                var existingIndex = _notes.FindIndex(n => n.Id == note.Id);
                if (existingIndex >= 0)
                {
                    _notes[existingIndex] = note;
                }
                else
                {
                    _notes.Add(note);
                }
                dbSnapshot = CloneNote(note);
            }

            EnqueuePersistence(async () =>
            {
                await RemoveLocalTombstoneCoreAsync(dbSnapshot.Id).ConfigureAwait(false);
                await PersistNoteCoreAsync(dbSnapshot).ConfigureAwait(false);
                if (dbSnapshot.SharingMode != NoteSharingMode.LocalOnly)
                {
                    await RecordPendingCloudUploadCoreAsync(dbSnapshot.Id, queuedAt).ConfigureAwait(false);
                }
                else
                {
                    await RemovePendingCloudUploadCoreAsync(dbSnapshot.Id).ConfigureAwait(false);
                }
            });

            OnNotesChanged?.Invoke();
        }

        public void DeleteNote(Guid id)
        {
            if (IsDisposed) return;

            var deletedAt = DateTime.UtcNow;
            _locallyDeletedNoteIds[id] = deletedAt;
            _pendingCloudUploads.TryRemove(id, out _);
            ClearUploadedAttachmentKeysForNote(id);
            _hasPendingLocalSyncChanges = true;
            Interlocked.Increment(ref _localChangeVersion);

            Note? noteSnapshot;
            lock (_notes)
            {
                var existing = _notes.FirstOrDefault(n => n.Id == id);
                noteSnapshot = existing != null ? CloneNote(existing) : null;
                if (existing != null) _notes.Remove(existing);
            }

            EnqueuePersistence(async () =>
            {
                await RecordLocalTombstoneCoreAsync(id, deletedAt).ConfigureAwait(false);
                await RemovePendingCloudUploadCoreAsync(id).ConfigureAwait(false);
                DeleteAttachmentFiles(noteSnapshot);
                await DeleteNoteCoreAsync(id).ConfigureAwait(false);
            });

            OnNotesChanged?.Invoke();
        }

        /// <summary>
        /// Saves note changes to memory and writes an isolated snapshot synchronously/asynchronously to the local SQLite database.
        /// Automatically strips raw Base64 data URIs from HTML content to prevent database bloating.
        /// </summary>
        public async Task SaveNoteAsync(Note note)
        {
            if (note == null) throw new ArgumentNullException(nameof(note));
            if (IsDisposed) return;

            var queuedAt = DateTime.UtcNow;
            _locallyDeletedNoteIds.TryRemove(note.Id, out _);
            _hasPendingLocalSyncChanges = true;
            Interlocked.Increment(ref _localChangeVersion);

            Note dbSnapshot;
            lock (_notes)
            {
                note.UpdatedAt = queuedAt;
                note.Content = StripHeavyDataUris(note.Content);
                var idx = _notes.FindIndex(n => n.Id == note.Id);
                if (idx >= 0) _notes[idx] = note;
                else _notes.Add(note);
                dbSnapshot = CloneNote(note);
            }

            if (dbSnapshot.SharingMode != NoteSharingMode.LocalOnly)
            {
                _pendingCloudUploads[dbSnapshot.Id] = queuedAt;
            }
            else
            {
                _pendingCloudUploads.TryRemove(dbSnapshot.Id, out _);
            }

            await ExecutePersistenceAsync(async () =>
            {
                await RemoveLocalTombstoneCoreAsync(dbSnapshot.Id).ConfigureAwait(false);
                await PersistNoteCoreAsync(dbSnapshot).ConfigureAwait(false);
                if (dbSnapshot.SharingMode != NoteSharingMode.LocalOnly)
                {
                    await RecordPendingCloudUploadCoreAsync(dbSnapshot.Id, queuedAt).ConfigureAwait(false);
                }
                else
                {
                    await RemovePendingCloudUploadCoreAsync(dbSnapshot.Id).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);

            if (!IsDisposed)
            {
                OnNotesChanged?.Invoke();
            }
        }

        /// <summary>
        /// Soft-deletes a note by moving it to the 7-day Trash folder.
        /// </summary>
        public async Task MoveToTrashAsync(Guid id)
        {
            if (IsDisposed) return;

            Note? dbSnapshot = null;
            lock (_notes)
            {
                var note = _notes.FirstOrDefault(n => n.Id == id);
                if (note != null)
                {
                    var now = DateTime.UtcNow;
                    note.IsDeleted = true;
                    note.DeletedAt = now;
                    note.IsPinned = false;
                    note.UpdatedAt = now;
                    dbSnapshot = CloneNote(note);
                }
            }

            if (dbSnapshot != null)
            {
                _hasPendingLocalSyncChanges = true;
                Interlocked.Increment(ref _localChangeVersion);
                await ExecutePersistenceAsync(() => PersistNoteCoreAsync(dbSnapshot)).ConfigureAwait(false);
                if (!IsDisposed)
                {
                    OnNotesChanged?.Invoke();
                }
            }
        }

        /// <summary>
        /// Restores a soft-deleted note from the Trash folder back to active notes.
        /// </summary>
        public async Task RestoreFromTrashAsync(Guid id)
        {
            if (IsDisposed) return;

            var queuedAt = DateTime.UtcNow;
            Note? dbSnapshot = null;
            lock (_notes)
            {
                var note = _notes.FirstOrDefault(n => n.Id == id);
                if (note != null)
                {
                    note.IsDeleted = false;
                    note.DeletedAt = null;
                    note.UpdatedAt = queuedAt;
                    dbSnapshot = CloneNote(note);
                }
            }

            if (dbSnapshot != null)
            {
                _locallyDeletedNoteIds.TryRemove(id, out _);
                _hasPendingLocalSyncChanges = true;
                Interlocked.Increment(ref _localChangeVersion);
                if (dbSnapshot.SharingMode != NoteSharingMode.LocalOnly)
                {
                    _pendingCloudUploads[dbSnapshot.Id] = queuedAt;
                }

                await ExecutePersistenceAsync(async () =>
                {
                    await RemoveLocalTombstoneCoreAsync(id).ConfigureAwait(false);
                    await PersistNoteCoreAsync(dbSnapshot).ConfigureAwait(false);
                    if (dbSnapshot.SharingMode != NoteSharingMode.LocalOnly)
                    {
                        await RecordPendingCloudUploadCoreAsync(dbSnapshot.Id, queuedAt).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);

                if (!IsDisposed)
                {
                    OnNotesChanged?.Invoke();
                }
            }
        }

        /// <summary>
        /// Permanently deletes notes currently in the Trash folder, optionally filtered by a modification permission predicate.
        /// </summary>
        public async Task<List<Note>> EmptyTrashAsync(Func<Note, bool>? canDeletePredicate = null)
        {
            var trashed = GetTrashedNotes();
            var deleted = new List<Note>(trashed.Count);
            foreach (var n in trashed)
            {
                if (canDeletePredicate != null && !canDeletePredicate(n))
                {
                    continue;
                }
                await DeleteNoteAsync(n.Id);
                deleted.Add(n);
            }
            return deleted;
        }

        /// <summary>
        /// Usuwa z urządzenia notatki powiązane z grupą, które nie zostały utworzone przez bieżącego użytkownika (czyszczenie po opuszczeniu grupy).
        /// </summary>
        public async Task PurgeGroupNotesAsync(string? currentAlbumNumber)
        {
            var idsToDelete = new List<Guid>();
            lock (_notes)
            {
                foreach (var note in _notes)
                {
                    bool isMyNote = (!string.IsNullOrWhiteSpace(currentAlbumNumber) && string.Equals(note.AuthorAlbum?.Trim(), currentAlbumNumber.Trim(), StringComparison.OrdinalIgnoreCase))
                                 || string.Equals(note.Author?.Trim(), "Ja", StringComparison.OrdinalIgnoreCase);

                    if (!isMyNote && (note.SharingMode == NoteSharingMode.SharedWithAll || note.IsSharedWithGroup))
                    {
                        idsToDelete.Add(note.Id);
                    }
                }
            }

            foreach (var id in idsToDelete)
            {
                await DeleteNoteAsync(id);
            }
        }

        /// <summary>
        /// Checks whether the current user is allowed to edit or delete a note.
        /// Notes shared with the group that have IsReadOnlyForGroup enabled can only be modified by their author or Starosta/Admin.
        /// </summary>
        public static bool CanUserModifyNote(Note? note, string? currentAlbum, string? currentUserName, bool isStarostaOrAdmin)
        {
            if (note == null) return false;
            if (note.SharingMode != NoteSharingMode.SharedWithAll || !note.IsReadOnlyForGroup) return true;
            if (isStarostaOrAdmin) return true;

            if (!string.IsNullOrWhiteSpace(note.AuthorAlbum) && !string.IsNullOrWhiteSpace(currentAlbum))
            {
                return string.Equals(note.AuthorAlbum.Trim(), currentAlbum.Trim(), StringComparison.OrdinalIgnoreCase);
            }

            if (!string.IsNullOrWhiteSpace(note.Author) && !string.IsNullOrWhiteSpace(currentUserName))
            {
                return string.Equals(note.Author.Trim(), currentUserName.Trim(), StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(note.Author.Trim(), "Ja", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        /// <summary>
        /// Permanently deletes note from memory and removes its record from the SQLite database.
        /// </summary>
        public async Task DeleteNoteAsync(Guid id)
        {
            if (IsDisposed) return;

            var deletedAt = DateTime.UtcNow;
            _locallyDeletedNoteIds[id] = deletedAt;
            _pendingCloudUploads.TryRemove(id, out _);
            ClearUploadedAttachmentKeysForNote(id);
            _hasPendingLocalSyncChanges = true;
            Interlocked.Increment(ref _localChangeVersion);

            Note? noteSnapshot;
            lock (_notes)
            {
                var existing = _notes.FirstOrDefault(x => x.Id == id);
                noteSnapshot = existing != null ? CloneNote(existing) : null;
                if (existing != null) _notes.Remove(existing);
            }

            await ExecutePersistenceAsync(async () =>
            {
                DeleteAttachmentFiles(noteSnapshot);
                await RecordLocalTombstoneCoreAsync(id, deletedAt).ConfigureAwait(false);
                await RemovePendingCloudUploadCoreAsync(id).ConfigureAwait(false);
                await DeleteNoteCoreAsync(id).ConfigureAwait(false);
            }).ConfigureAwait(false);

            if (!IsDisposed)
            {
                OnNotesChanged?.Invoke();
            }
        }

        /// <summary>
        /// Toggles pinned state of a note, keeping it pinned to top of the list.
        /// </summary>
        public async Task TogglePinAsync(Guid id)
        {
            if (IsDisposed) return;

            var queuedAt = DateTime.UtcNow;
            Note? dbSnapshot = null;
            lock (_notes)
            {
                var note = _notes.FirstOrDefault(n => n.Id == id);
                if (note != null)
                {
                    note.IsPinned = !note.IsPinned;
                    note.UpdatedAt = queuedAt;
                    dbSnapshot = CloneNote(note);
                }
            }

            if (dbSnapshot != null)
            {
                _hasPendingLocalSyncChanges = true;
                Interlocked.Increment(ref _localChangeVersion);
                if (dbSnapshot.SharingMode != NoteSharingMode.LocalOnly)
                {
                    _pendingCloudUploads[dbSnapshot.Id] = queuedAt;
                }

                await ExecutePersistenceAsync(async () =>
                {
                    await PersistNoteCoreAsync(dbSnapshot).ConfigureAwait(false);
                    if (dbSnapshot.SharingMode != NoteSharingMode.LocalOnly)
                    {
                        await RecordPendingCloudUploadCoreAsync(dbSnapshot.Id, queuedAt).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);

                if (!IsDisposed)
                {
                    OnNotesChanged?.Invoke();
                }
            }
        }

        /// <summary>
        /// Sanitizes HTML note content by stripping inline Base64 data URIs from images associated
        /// with attachments (preserving data-attachment-id) and removing oversized pasted data URIs.
        /// </summary>
        public static string StripHeavyDataUris(string? html)
        {
            if (string.IsNullOrWhiteSpace(html)) return string.Empty;

            // Defense-in-Depth: Usuń niebezpieczne tagi wykonywalne, handlery zdarzeń i pseudoprotokoły
            var result = NoteHtmlSanitizer.Sanitize(html);

            if (!result.Contains("data:image", StringComparison.OrdinalIgnoreCase)) return result;

            // Zdejmij atrybuty src="data:image/..." z tagów z data-attachment-id
            result = Regex.Replace(
                result,
                @"(<img[^>]*\bdata-attachment-id=[^>]*?)\s*src=""data:image\/[^""]*""",
                "$1",
                RegexOptions.IgnoreCase
            );

            result = Regex.Replace(
                result,
                @"(<img[^>]*?)\s*src=""data:image\/[^""]*""([^>]*\bdata-attachment-id=)",
                "$1$2",
                RegexOptions.IgnoreCase
            );

            // Zabezpieczenie przed gigantycznymi ciągami wklejonymi bezpośrednio bez data-attachment-id (>1000 znaków)
            result = Regex.Replace(
                result,
                @"\s*src=""data:image\/[^""]{1000,}""",
                "",
                RegexOptions.IgnoreCase
            );

            return result;
        }
    }
}
