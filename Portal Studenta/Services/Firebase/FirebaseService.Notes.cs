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

        public async Task ShareNoteToGroupLobbyAsync(string groupCode, Note note)
        {
            if (string.IsNullOrWhiteSpace(groupCode) || note == null) return;
            try
            {
                var sGroup = SanitizeKey(groupCode).ToUpperInvariant();
                var sNoteId = SanitizeKey(note.Id.ToString());
                await _firebase.Child("groups").Child(sGroup).Child("shared_notes").Child(sNoteId).PutAsync(note);
                await _firebase.Child("groups").Child(sGroup).Child("deleted_notes").Child(sNoteId).DeleteAsync();
                await _firebase.Child("groups").Child(sGroup).Child("shared_notes_meta").Child("lastModifiedTicks").PutAsync(DateTime.UtcNow.Ticks);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd udostępniania notatki w grupie: {ex.Message}");
            }
        }

        public async Task UnshareNoteFromGroupLobbyAsync(string groupCode, Guid noteId)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return;
            try
            {
                var sGroup = SanitizeKey(groupCode).ToUpperInvariant();
                var sNoteId = SanitizeKey(noteId.ToString());
                await _firebase.Child("groups").Child(sGroup).Child("shared_notes").Child(sNoteId).DeleteAsync();
                await _firebase.Child("groups").Child(sGroup).Child("shared_note_attachments").Child(sNoteId).DeleteAsync();
                await _firebase.Child("groups").Child(sGroup).Child("deleted_notes").Child(sNoteId).PutAsync(new FirebaseNoteTombstone());
                await _firebase.Child("groups").Child(sGroup).Child("shared_notes_meta").Child("lastModifiedTicks").PutAsync(DateTime.UtcNow.Ticks);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania notatki z grupy: {ex.Message}");
            }
        }

        public async Task<long> GetGroupNotesLastModifiedTicksAsync(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return 0;
            try
            {
                var sGroup = SanitizeKey(groupCode).ToUpperInvariant();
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
                var sGroup = SanitizeKey(groupCode).ToUpperInvariant();
                var sNoteId = SanitizeKey(noteId.ToString());
                var sAttId = SanitizeKey(payload.Id);
                await _firebase.Child("groups").Child(sGroup).Child("shared_note_attachments").Child(sNoteId).Child(sAttId).PutAsync(payload);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd wysyłania załącznika notatki grupowej: {ex.Message}");
            }
        }

        public async Task<CloudNoteAttachmentPayload?> DownloadGroupNoteAttachmentAsync(string groupCode, Guid noteId, string attachmentId)
        {
            if (string.IsNullOrWhiteSpace(groupCode) || string.IsNullOrWhiteSpace(attachmentId)) return null;
            try
            {
                var sGroup = SanitizeKey(groupCode).ToUpperInvariant();
                var sNoteId = SanitizeKey(noteId.ToString());
                var sAttId = SanitizeKey(attachmentId);
                return await _firebase.Child("groups").Child(sGroup).Child("shared_note_attachments").Child(sNoteId).Child(sAttId).OnceSingleAsync<CloudNoteAttachmentPayload>();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania załącznika notatki grupowej: {ex.Message}");
                return null;
            }
        }

        public async Task<HashSet<Guid>> GetGroupDeletedNoteIdsFromCloudAsync(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return new HashSet<Guid>();
            try
            {
                var sGroup = SanitizeKey(groupCode).ToUpperInvariant();
                var deleted = await _firebase.Child("groups").Child(sGroup).Child("deleted_notes").OnceAsync<FirebaseNoteTombstone>();
                return ExtractRecentDeletedNoteIds(deleted);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania usuniętych notatek grupy: {ex.Message}");
                return new HashSet<Guid>();
            }
        }

        public async Task<List<Note>> GetGroupSharedNotesAsync(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return new List<Note>();
            try
            {
                var sGroup = SanitizeKey(groupCode).ToUpperInvariant();
                var notes = await _firebase.Child("groups").Child(sGroup).Child("shared_notes").OnceAsync<Note>();
                return notes?.Select(n => n.Object).Where(n => n != null).ToList() ?? new List<Note>();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania udostępnionych notatek: {ex.Message}");
                return new List<Note>();
            }
        }

        // --- NOTATKI PRYWATNE UŻYTKOWNIKA ---

        public async Task SyncNoteToCloudAsync(string albumNumber, Note note)
        {
            if (string.IsNullOrWhiteSpace(albumNumber) || note == null) return;
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                var sNoteId = SanitizeKey(note.Id.ToString());
                await _firebase.Child("users").Child(sAlbum).Child("notes").Child(sNoteId).PutAsync(note);
                await _firebase.Child("users").Child(sAlbum).Child("deleted_notes").Child(sNoteId).DeleteAsync();
                await _firebase.Child("users").Child(sAlbum).Child("notes_meta").Child("lastModifiedTicks").PutAsync(DateTime.UtcNow.Ticks);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd synchronizacji notatki w chmurze: {ex.Message}");
            }
        }

        public async Task DeleteNoteFromCloudAsync(string albumNumber, Guid noteId)
        {
            if (string.IsNullOrWhiteSpace(albumNumber)) return;
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                var sNoteId = SanitizeKey(noteId.ToString());
                await _firebase.Child("users").Child(sAlbum).Child("notes").Child(sNoteId).DeleteAsync();
                await _firebase.Child("users").Child(sAlbum).Child("note_attachments").Child(sNoteId).DeleteAsync();
                await _firebase.Child("users").Child(sAlbum).Child("deleted_notes").Child(sNoteId).PutAsync(new FirebaseNoteTombstone());
                await _firebase.Child("users").Child(sAlbum).Child("notes_meta").Child("lastModifiedTicks").PutAsync(DateTime.UtcNow.Ticks);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania notatki z chmury: {ex.Message}");
            }
        }

        /// <summary>
        /// Usuwa notatkę z chmury użytkownika BEZ wstawiania tombstona (znacznika trwałego usunięcia).
        /// Używane przy przełączaniu notatki na tryb lokalny (LocalOnly), aby nie została skasowana z urządzenia.
        /// </summary>
        public async Task UnsyncNoteFromCloudAsync(string albumNumber, Guid noteId)
        {
            if (string.IsNullOrWhiteSpace(albumNumber)) return;
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                var sNoteId = SanitizeKey(noteId.ToString());
                await _firebase.Child("users").Child(sAlbum).Child("notes").Child(sNoteId).DeleteAsync();
                await _firebase.Child("users").Child(sAlbum).Child("note_attachments").Child(sNoteId).DeleteAsync();
                await _firebase.Child("users").Child(sAlbum).Child("deleted_notes").Child(sNoteId).DeleteAsync();
                await _firebase.Child("users").Child(sAlbum).Child("notes_meta").Child("lastModifiedTicks").PutAsync(DateTime.UtcNow.Ticks);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd wycofywania notatki z chmury: {ex.Message}");
            }
        }

        public async Task<long> GetUserNotesLastModifiedTicksAsync(string albumNumber)
        {
            if (string.IsNullOrWhiteSpace(albumNumber)) return 0;
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                return await _firebase.Child("users").Child(sAlbum).Child("notes_meta").Child("lastModifiedTicks").OnceSingleAsync<long>();
            }
            catch
            {
                return 0;
            }
        }

        public async Task UploadUserNoteAttachmentAsync(string albumNumber, Guid noteId, CloudNoteAttachmentPayload payload)
        {
            if (string.IsNullOrWhiteSpace(albumNumber) || payload == null || string.IsNullOrWhiteSpace(payload.Id)) return;
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                var sNoteId = SanitizeKey(noteId.ToString());
                var sAttId = SanitizeKey(payload.Id);
                await _firebase.Child("users").Child(sAlbum).Child("note_attachments").Child(sNoteId).Child(sAttId).PutAsync(payload);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd wysyłania załącznika notatki użytkownika: {ex.Message}");
            }
        }

        public async Task<CloudNoteAttachmentPayload?> DownloadUserNoteAttachmentAsync(string albumNumber, Guid noteId, string attachmentId)
        {
            if (string.IsNullOrWhiteSpace(albumNumber) || string.IsNullOrWhiteSpace(attachmentId)) return null;
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                var sNoteId = SanitizeKey(noteId.ToString());
                var sAttId = SanitizeKey(attachmentId);
                return await _firebase.Child("users").Child(sAlbum).Child("note_attachments").Child(sNoteId).Child(sAttId).OnceSingleAsync<CloudNoteAttachmentPayload>();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania załącznika notatki użytkownika: {ex.Message}");
                return null;
            }
        }

        public async Task<HashSet<Guid>> GetDeletedNoteIdsFromCloudAsync(string albumNumber)
        {
            if (string.IsNullOrWhiteSpace(albumNumber)) return new HashSet<Guid>();
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                var deleted = await _firebase.Child("users").Child(sAlbum).Child("deleted_notes").OnceAsync<FirebaseNoteTombstone>();
                return ExtractRecentDeletedNoteIds(deleted);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania usuniętych notatek z chmury: {ex.Message}");
                return new HashSet<Guid>();
            }
        }

        public async Task<List<Note>> GetUserNotesFromCloudAsync(string albumNumber)
        {
            if (string.IsNullOrWhiteSpace(albumNumber)) return new List<Note>();
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                var notes = await _firebase.Child("users").Child(sAlbum).Child("notes").OnceAsync<Note>();
                return notes?.Select(n => n.Object).Where(n => n != null).ToList() ?? new List<Note>();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania notatek użytkownika z chmury: {ex.Message}");
                return new List<Note>();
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
