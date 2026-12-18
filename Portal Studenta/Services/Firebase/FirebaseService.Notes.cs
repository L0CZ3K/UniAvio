using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Firebase.Database;
using Firebase.Database.Query;
using Portal_Studenta.Models;

namespace Portal_Studenta.Services
{
    public partial class FirebaseService
    {
        // --- NOTATKI WSPÓŁDZIELONE GRUPY ---

        private static DateTime ToUtcForCloud(DateTime value)
        {
            if (value == default) return default;
            return value.Kind switch
            {
                DateTimeKind.Utc => value,
                DateTimeKind.Local => value.ToUniversalTime(),
                _ => DateTime.SpecifyKind(value, DateTimeKind.Local).ToUniversalTime()
            };
        }

        private static Note CreateCloudSafeNoteCopy(Note source)
        {
            DateTime? deletedAtUtc = source.DeletedAt.HasValue ? ToUtcForCloud(source.DeletedAt.Value) : null;
            var copy = new Note
            {
                Id = source.Id,
                Subject = source.Subject ?? string.Empty,
                LessonType = source.LessonType ?? string.Empty,
                GroupName = source.GroupName ?? string.Empty,
                LessonDate = source.LessonDate,
                Title = source.Title ?? string.Empty,
                Content = NoteService.StripHeavyDataUris(source.Content),
                CreatedAt = ToUtcForCloud(source.CreatedAt),
                UpdatedAt = ToUtcForCloud(source.UpdatedAt),
                Author = source.Author ?? string.Empty,
                AuthorAlbum = source.AuthorAlbum ?? string.Empty,
                IsPinned = source.IsPinned,
                IsReadOnlyForGroup = source.IsReadOnlyForGroup,
                IsDeleted = source.IsDeleted,
                DeletedAt = deletedAtUtc,
                SharingMode = source.SharingMode,
                SharedGroupCode = source.SharedGroupCode ?? string.Empty,
                CourseId = source.CourseId ?? string.Empty,
                AttachmentsJson = string.IsNullOrWhiteSpace(source.AttachmentsJson) ? "[]" : source.AttachmentsJson
            };
            NoteService.StripAttachmentLocalPaths(copy);
            return copy;
        }

        public async Task ShareNoteToGroupLobbyAsync(string groupCode, Note note)
        {
            if (string.IsNullOrWhiteSpace(groupCode) || note == null) return;
            try
            {
                var resolvedGroup = await ResolveGroupCodeAsync(groupCode);
                var sGroup = SanitizeKey(resolvedGroup).ToUpperInvariant();
                await SyncMembershipIfGroupRedirectedAsync(groupCode, sGroup);
                var sNoteId = SanitizeKey(note.Id.ToString());
                var safeNote = CreateCloudSafeNoteCopy(note);
                safeNote.SharedGroupCode = sGroup;
                await _firebase.Child("groups").Child(sGroup).Child("shared_notes").Child(sNoteId).PutAsync(safeNote);
                await _firebase.Child("groups").Child(sGroup).Child("deleted_notes").Child(sNoteId).DeleteAsync();
                await _firebase.Child("groups").Child(sGroup).Child("shared_notes_meta").Child("lastModifiedTicks").PutAsync(DateTime.UtcNow.Ticks);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd udostępniania notatki w grupie: {FormatFirebaseError(ex)}");
                throw;
            }
        }

        public async Task UnshareNoteFromGroupLobbyAsync(string groupCode, Guid noteId)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return;
            try
            {
                var resolvedGroup = await ResolveGroupCodeAsync(groupCode);
                var sGroup = SanitizeKey(resolvedGroup).ToUpperInvariant();
                await SyncMembershipIfGroupRedirectedAsync(groupCode, sGroup);
                var sNoteId = SanitizeKey(noteId.ToString());
                await _firebase.Child("groups").Child(sGroup).Child("shared_note_attachments").Child(sNoteId).DeleteAsync();
                await _firebase.Child("groups").Child(sGroup).Child("deleted_notes").Child(sNoteId).PutAsync(new FirebaseNoteTombstone());
                await _firebase.Child("groups").Child(sGroup).Child("shared_notes").Child(sNoteId).DeleteAsync();
                await _firebase.Child("groups").Child(sGroup).Child("shared_notes_meta").Child("lastModifiedTicks").PutAsync(DateTime.UtcNow.Ticks);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania notatki z grupy: {FormatFirebaseError(ex)}");
                throw;
            }
        }

        public async Task<long> GetGroupNotesLastModifiedTicksAsync(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return 0;
            try
            {
                var resolvedGroup = await ResolveGroupCodeAsync(groupCode);
                var sGroup = SanitizeKey(resolvedGroup).ToUpperInvariant();
                return await _firebase.Child("groups").Child(sGroup).Child("shared_notes_meta").Child("lastModifiedTicks").OnceSingleAsync<long>();
            }
            catch
            {
                return 0;
            }
        }

        public async Task UploadGroupNoteAttachmentAsync(string groupCode, Guid noteId, CloudNoteAttachmentPayload payload)
        {
            if (string.IsNullOrWhiteSpace(groupCode) || payload == null || string.IsNullOrWhiteSpace(payload.Id)) return;
            try
            {
                var resolvedGroup = await ResolveGroupCodeAsync(groupCode);
                var sGroup = SanitizeKey(resolvedGroup).ToUpperInvariant();
                await SyncMembershipIfGroupRedirectedAsync(groupCode, sGroup);
                var sNoteId = SanitizeKey(noteId.ToString());
                var sAttId = SanitizeKey(payload.Id);
                await _firebase.Child("groups").Child(sGroup).Child("shared_note_attachments").Child(sNoteId).Child(sAttId).PutAsync(payload);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd wysyłania załącznika notatki grupowej: {FormatFirebaseError(ex)}");
                throw;
            }
        }

        public async Task<CloudNoteAttachmentPayload?> DownloadGroupNoteAttachmentAsync(string groupCode, Guid noteId, string attachmentId)
        {
            if (string.IsNullOrWhiteSpace(groupCode) || string.IsNullOrWhiteSpace(attachmentId)) return null;
            try
            {
                var resolvedGroup = await ResolveGroupCodeAsync(groupCode);
                var sGroup = SanitizeKey(resolvedGroup).ToUpperInvariant();
                var sNoteId = SanitizeKey(noteId.ToString());
                var sAttId = SanitizeKey(attachmentId);
                return await _firebase.Child("groups").Child(sGroup).Child("shared_note_attachments").Child(sNoteId).Child(sAttId).OnceSingleAsync<CloudNoteAttachmentPayload>();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania załącznika notatki grupowej: {FormatFirebaseError(ex)}");
                return null;
            }
        }

        public async Task<HashSet<Guid>> GetGroupDeletedNoteIdsFromCloudAsync(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return new HashSet<Guid>();
            try
            {
                var resolvedGroup = await ResolveGroupCodeAsync(groupCode);
                var sGroup = SanitizeKey(resolvedGroup).ToUpperInvariant();
                var deleted = await _firebase.Child("groups").Child(sGroup).Child("deleted_notes").OnceAsync<FirebaseNoteTombstone>();
                return ExtractRecentDeletedNoteIds(deleted);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania usuniętych notatek grupy: {FormatFirebaseError(ex)}");
                return new HashSet<Guid>();
            }
        }

        public async Task<List<Note>> GetGroupSharedNotesAsync(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return new List<Note>();
            try
            {
                var resolvedGroup = await ResolveGroupCodeAsync(groupCode);
                var sGroup = SanitizeKey(resolvedGroup).ToUpperInvariant();
                var notes = await _firebase.Child("groups").Child(sGroup).Child("shared_notes").OnceAsync<Note>();
                var list = notes?.Select(n => n.Object).Where(n => n != null).ToList() ?? new List<Note>();
                foreach (var item in list)
                {
                    NoteService.StripAttachmentLocalPaths(item);
                }
                return list;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania udostępnionych notatek: {FormatFirebaseError(ex)}");
                throw;
            }
        }

        // --- NOTATKI PRYWATNE UŻYTKOWNIKA ---

        public async Task SyncNoteToCloudAsync(string albumNumber, Note note)
        {
            if (note == null) return;
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return;
                var sNoteId = SanitizeKey(note.Id.ToString());
                var safeNote = CreateCloudSafeNoteCopy(note);
                await _firebase.Child("users").Child(sAlbum).Child("notes").Child(sNoteId).PutAsync(safeNote);
                await _firebase.Child("users").Child(sAlbum).Child("deleted_notes").Child(sNoteId).DeleteAsync();
                await _firebase.Child("users").Child(sAlbum).Child("notes_meta").Child("lastModifiedTicks").PutAsync(DateTime.UtcNow.Ticks);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd synchronizacji notatki w chmurze: {FormatFirebaseError(ex)}");
                throw;
            }
        }

        public async Task DeleteNoteFromCloudAsync(string albumNumber, Guid noteId)
        {
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return;
                var sNoteId = SanitizeKey(noteId.ToString());
                await _firebase.Child("users").Child(sAlbum).Child("notes").Child(sNoteId).DeleteAsync();
                await _firebase.Child("users").Child(sAlbum).Child("note_attachments").Child(sNoteId).DeleteAsync();
                await _firebase.Child("users").Child(sAlbum).Child("deleted_notes").Child(sNoteId).PutAsync(new FirebaseNoteTombstone());
                await _firebase.Child("users").Child(sAlbum).Child("notes_meta").Child("lastModifiedTicks").PutAsync(DateTime.UtcNow.Ticks);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania notatki z chmury: {FormatFirebaseError(ex)}");
                throw;
            }
        }

        /// <summary>
        /// Usuwa notatkę z chmury użytkownika BEZ wstawiania tombstona (znacznika trwałego usunięcia).
        /// Używane przy przełączaniu notatki na tryb lokalny (LocalOnly), aby nie została skasowana z urządzenia.
        /// </summary>
        public async Task UnsyncNoteFromCloudAsync(string albumNumber, Guid noteId)
        {
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return;
                var sNoteId = SanitizeKey(noteId.ToString());
                await _firebase.Child("users").Child(sAlbum).Child("notes").Child(sNoteId).DeleteAsync();
                await _firebase.Child("users").Child(sAlbum).Child("note_attachments").Child(sNoteId).DeleteAsync();
                await _firebase.Child("users").Child(sAlbum).Child("deleted_notes").Child(sNoteId).DeleteAsync();
                await _firebase.Child("users").Child(sAlbum).Child("notes_meta").Child("lastModifiedTicks").PutAsync(DateTime.UtcNow.Ticks);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd wycofywania notatki z chmury: {FormatFirebaseError(ex)}");
                throw;
            }
        }

        public async Task<long> GetUserNotesLastModifiedTicksAsync(string albumNumber)
        {
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return 0;
                return await _firebase.Child("users").Child(sAlbum).Child("notes_meta").Child("lastModifiedTicks").OnceSingleAsync<long>();
            }
            catch
            {
                return 0;
            }
        }

        public async Task UploadUserNoteAttachmentAsync(string albumNumber, Guid noteId, CloudNoteAttachmentPayload payload)
        {
            if (payload == null || string.IsNullOrWhiteSpace(payload.Id)) return;
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return;
                var sNoteId = SanitizeKey(noteId.ToString());
                var sAttId = SanitizeKey(payload.Id);
                await _firebase.Child("users").Child(sAlbum).Child("note_attachments").Child(sNoteId).Child(sAttId).PutAsync(payload);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd wysyłania załącznika notatki użytkownika: {FormatFirebaseError(ex)}");
                throw;
            }
        }

        public async Task<CloudNoteAttachmentPayload?> DownloadUserNoteAttachmentAsync(string albumNumber, Guid noteId, string attachmentId)
        {
            if (string.IsNullOrWhiteSpace(attachmentId)) return null;
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return null;
                var sNoteId = SanitizeKey(noteId.ToString());
                var sAttId = SanitizeKey(attachmentId);
                return await _firebase.Child("users").Child(sAlbum).Child("note_attachments").Child(sNoteId).Child(sAttId).OnceSingleAsync<CloudNoteAttachmentPayload>();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania załącznika notatki użytkownika: {FormatFirebaseError(ex)}");
                return null;
            }
        }

        public async Task<HashSet<Guid>> GetDeletedNoteIdsFromCloudAsync(string albumNumber)
        {
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return new HashSet<Guid>();
                var deleted = await _firebase.Child("users").Child(sAlbum).Child("deleted_notes").OnceAsync<FirebaseNoteTombstone>();
                return ExtractRecentDeletedNoteIds(deleted);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania usuniętych notatek z chmury: {FormatFirebaseError(ex)}");
                return new HashSet<Guid>();
            }
        }

        public async Task<List<Note>> GetUserNotesFromCloudAsync(string albumNumber)
        {
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return new List<Note>();
                var notes = await _firebase.Child("users").Child(sAlbum).Child("notes").OnceAsync<Note>();
                var list = notes?.Select(n => n.Object).Where(n => n != null).ToList() ?? new List<Note>();
                foreach (var item in list)
                {
                    NoteService.StripAttachmentLocalPaths(item);
                }
                return list;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania notatek użytkownika z chmury: {FormatFirebaseError(ex)}");
                throw;
            }
        }

        private static HashSet<Guid> ExtractRecentDeletedNoteIds(IReadOnlyCollection<FirebaseObject<FirebaseNoteTombstone>>? deleted)
        {
            var result = new HashSet<Guid>();
            if (deleted == null) return result;

            var cutoff = DateTime.UtcNow.AddDays(-30);
            foreach (var d in deleted)
            {
                if (Guid.TryParse(d.Key, out var gid))
                {
                    if (d.Object != null && DateTime.TryParse(d.Object.DeletedAt, out var dt))
                    {
                        if (dt >= cutoff) result.Add(gid);
                    }
                    else
                    {
                        result.Add(gid);
                    }
                }
            }
            return result;
        }
    }
}
