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
                return _notes.ToList();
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
        /// Adds or updates a note in memory and triggers background persistence to SQLite.
        /// </summary>
        public void AddNote(Note note)
        {
            if (note == null) throw new ArgumentNullException(nameof(note), "Note cannot be null.");
            _locallyDeletedNoteIds.TryRemove(note.Id, out _);
            if (note.SharingMode != NoteSharingMode.LocalOnly)
            {
                _pendingCloudUploads[note.Id] = DateTime.UtcNow;
            }
            else
            {
                _pendingCloudUploads.TryRemove(note.Id, out _);
            }
            _hasPendingLocalSyncChanges = true;
            Interlocked.Increment(ref _localChangeVersion);
            note.Content = StripHeavyDataUris(note.Content);

            lock (_notes)
            {
                var existingIndex = _notes.FindIndex(n => n.Id == note.Id);
                if (existingIndex >= 0)
                {
                    _notes[existingIndex] = note;
                }
                else
                {
                    _notes.Add(note);
                }
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await PersistNoteToDbAsync(note);
                    if (note.SharingMode != NoteSharingMode.LocalOnly)
                    {
                        await RecordPendingCloudUploadAsync(note.Id);
                    }
                    else
                    {
                        await RemovePendingCloudUploadAsync(note.Id);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[NoteService] AddNote persist error: {ex.Message}");
                }
            });

            OnNotesChanged?.Invoke();
        }

        public void DeleteNote(Guid id)
        {
            _locallyDeletedNoteIds[id] = DateTime.UtcNow;
            _pendingCloudUploads.TryRemove(id, out _);
            ClearUploadedAttachmentKeysForNote(id);
            Interlocked.Increment(ref _localChangeVersion);
            Note? note;
            lock (_notes)
            {
                note = _notes.FirstOrDefault(n => n.Id == id);
                if (note != null) _notes.Remove(note);
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await RecordLocalTombstoneAsync(id);
                    await RemovePendingCloudUploadAsync(id);
                    DeleteAttachmentFiles(note);
                    await EnsureInitializedAsync();
                    if (_db != null)
                    {
                        await _dbLock.WaitAsync();
                        try
                        {
                            await _db.DeleteAsync<Note>(id);
                        }
                        finally
                        {
                            _dbLock.Release();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[NoteService] DeleteNote persist error: {ex.Message}");
                }
            });

            OnNotesChanged?.Invoke();
        }

        /// <summary>
        /// Saves note changes to memory and writes them synchronously/asynchronously to the local SQLite database.
        /// Automatically strips raw Base64 data URIs from HTML content to prevent database bloating.
        /// </summary>
        public async Task SaveNoteAsync(Note note)
        {
            if (note == null) throw new ArgumentNullException(nameof(note));
            _locallyDeletedNoteIds.TryRemove(note.Id, out _);
            _hasPendingLocalSyncChanges = true;
            Interlocked.Increment(ref _localChangeVersion);
            _ = RemoveLocalTombstoneAsync(note.Id);
            note.UpdatedAt = DateTime.UtcNow;
            note.Content = StripHeavyDataUris(note.Content);

            lock (_notes)
            {
                var idx = _notes.FindIndex(n => n.Id == note.Id);
                if (idx >= 0) _notes[idx] = note;
                else _notes.Add(note);
            }

            await PersistNoteToDbAsync(note);
            if (note.SharingMode != NoteSharingMode.LocalOnly)
            {
                await RecordPendingCloudUploadAsync(note.Id);
            }
            else
            {
                await RemovePendingCloudUploadAsync(note.Id);
            }
            OnNotesChanged?.Invoke();
        }

        /// <summary>
        /// Soft-deletes a note by moving it to the 7-day Trash folder.
        /// </summary>
        public async Task MoveToTrashAsync(Guid id)
        {
            Note? note;
            lock (_notes)
            {
                note = _notes.FirstOrDefault(n => n.Id == id);
                if (note != null)
                {
                    note.IsDeleted = true;
                    note.DeletedAt = DateTime.UtcNow;
                    note.IsPinned = false;
                    note.UpdatedAt = DateTime.UtcNow;
                }
            }

            if (note != null)
            {
                _hasPendingLocalSyncChanges = true;
                Interlocked.Increment(ref _localChangeVersion);
                await PersistNoteToDbAsync(note);
                OnNotesChanged?.Invoke();
            }
        }

        /// <summary>
        /// Restores a soft-deleted note from the Trash folder back to active notes.
        /// </summary>
        public async Task RestoreFromTrashAsync(Guid id)
        {
            Note? note;
            lock (_notes)
            {
                note = _notes.FirstOrDefault(n => n.Id == id);
                if (note != null)
                {
                    note.IsDeleted = false;
                    note.DeletedAt = null;
                    note.UpdatedAt = DateTime.UtcNow;
                }
            }

            if (note != null)
            {
                _hasPendingLocalSyncChanges = true;
                Interlocked.Increment(ref _localChangeVersion);
                await RemoveLocalTombstoneAsync(id);
                await PersistNoteToDbAsync(note);
                if (note.SharingMode != NoteSharingMode.LocalOnly)
                {
                    await RecordPendingCloudUploadAsync(note.Id);
                }
                OnNotesChanged?.Invoke();
            }
        }

        /// <summary>
        /// Permanently deletes all notes currently in the Trash folder.
        /// </summary>
        public async Task<List<Note>> EmptyTrashAsync()
        {
            var trashed = GetTrashedNotes();
            foreach (var n in trashed)
            {
                await DeleteNoteAsync(n.Id);
            }
            return trashed;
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
            _locallyDeletedNoteIds[id] = DateTime.UtcNow;
            _pendingCloudUploads.TryRemove(id, out _);
            ClearUploadedAttachmentKeysForNote(id);
            _hasPendingLocalSyncChanges = true;
            Interlocked.Increment(ref _localChangeVersion);
            Note? n;
            lock (_notes)
            {
                n = _notes.FirstOrDefault(x => x.Id == id);
                if (n != null) _notes.Remove(n);
            }

            DeleteAttachmentFiles(n);
            await RecordLocalTombstoneAsync(id);
            await RemovePendingCloudUploadAsync(id);

            await EnsureInitializedAsync();
            if (_db != null)
            {
                await _dbLock.WaitAsync();
                try
                {
                    await _db.DeleteAsync<Note>(id);
                }
                finally
                {
                    _dbLock.Release();
                }
            }

            OnNotesChanged?.Invoke();
        }

        /// <summary>
        /// Toggles pinned state of a note, keeping it pinned to top of the list.
        /// </summary>
        public async Task TogglePinAsync(Guid id)
        {
            Note? note;
            lock (_notes)
            {
                note = _notes.FirstOrDefault(n => n.Id == id);
                if (note != null)
                {
                    note.IsPinned = !note.IsPinned;
                    note.UpdatedAt = DateTime.UtcNow;
                }
            }

            if (note != null)
            {
                _hasPendingLocalSyncChanges = true;
                Interlocked.Increment(ref _localChangeVersion);
                await PersistNoteToDbAsync(note);
                if (note.SharingMode != NoteSharingMode.LocalOnly)
                {
                    await RecordPendingCloudUploadAsync(note.Id);
                }
                OnNotesChanged?.Invoke();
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
