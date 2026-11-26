using System;
using System.Linq;
using System.Threading.Tasks;
using Firebase.Database.Query;

namespace Portal_Studenta.Services
{
    public partial class FirebaseService
    {
        // ==============================================================================
        // APARAT ZDALNY (CROSS-DEVICE CAMERA & WI-FI DIRECT)
        // ==============================================================================

        public const string PermanentCameraSessionId = "default";

        public Task<RemoteCameraSession?> SetPermanentRemoteCameraStandbyAsync(string albumNumber, string noteId, string noteTitle, string? localEndpoint = null, string? authToken = null)
        {
            return SetPermanentRemoteCameraStateAsync(albumNumber, noteId, noteTitle, localEndpoint, authToken, "idle", isListening: false, "stanu oczekiwania aparatu");
        }

        public Task<RemoteCameraSession?> SetPermanentRemoteCameraReadyAsync(string albumNumber, string noteId, string noteTitle, string? localEndpoint = null, string? authToken = null)
        {
            return SetPermanentRemoteCameraStateAsync(albumNumber, noteId, noteTitle, localEndpoint, authToken, "ready", isListening: true, "stałej sesji aparatu");
        }

        private async Task<RemoteCameraSession?> SetPermanentRemoteCameraStateAsync(
            string albumNumber,
            string noteId,
            string noteTitle,
            string? localEndpoint,
            string? authToken,
            string status,
            bool isListening,
            string errorContext)
        {
            if (string.IsNullOrWhiteSpace(albumNumber)) return null;
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                var session = new RemoteCameraSession
                {
                    SessionId = PermanentCameraSessionId,
                    NoteId = noteId,
                    NoteTitle = noteTitle,
                    LocalEndpoint = localEndpoint,
                    AuthToken = authToken,
                    Status = status,
                    IsListening = isListening,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };

                await _firebase.Child("users").Child(sAlbum).Child("camera_sessions").Child(PermanentCameraSessionId).PutAsync(session);
                return session;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd ustawiania {errorContext}: {ex.Message}");
                return null;
            }
        }

        public async Task<RemoteCameraSession?> GetPermanentRemoteCameraSessionAsync(string albumNumber)
        {
            return await GetRemoteCameraSessionAsync(albumNumber, PermanentCameraSessionId);
        }

        public async Task SetPermanentRemoteCameraOfflineAsync(string albumNumber)
        {
            if (string.IsNullOrWhiteSpace(albumNumber)) return;
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                var session = await GetPermanentRemoteCameraSessionAsync(albumNumber);
                if (session != null)
                {
                    session.Status = "offline";
                    session.IsListening = false;
                    session.LocalEndpoint = null;
                    session.UpdatedAt = DateTime.UtcNow;
                    await _firebase.Child("users").Child(sAlbum).Child("camera_sessions").Child(PermanentCameraSessionId).PutAsync(session);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd oznaczania sesji aparatu jako offline: {ex.Message}");
            }
        }

        public async Task UpdatePermanentRemoteCameraHeartbeatAsync(string albumNumber)
        {
            if (string.IsNullOrWhiteSpace(albumNumber)) return;
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                var session = await GetPermanentRemoteCameraSessionAsync(albumNumber);
                if (session != null && session.Status != "offline")
                {
                    session.UpdatedAt = DateTime.UtcNow;
                    await _firebase.Child("users").Child(sAlbum).Child("camera_sessions").Child(PermanentCameraSessionId).PutAsync(session);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd heartbeat aparatu: {ex.Message}");
            }
        }

        public async Task<RemoteCameraSession?> CreateRemoteCameraSessionAsync(string albumNumber, string noteId, string noteTitle)
        {
            if (string.IsNullOrWhiteSpace(albumNumber)) return null;
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                var sessionId = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
                var session = new RemoteCameraSession
                {
                    SessionId = sessionId,
                    NoteId = noteId,
                    NoteTitle = noteTitle,
                    Status = "waiting",
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };

                await _firebase.Child("users").Child(sAlbum).Child("camera_sessions").Child(sessionId).PutAsync(session);
                return session;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd tworzenia sesji aparatu zdalnego: {ex.Message}");
                return null;
            }
        }

        public async Task<bool> UploadRemoteCameraPhotoAsync(string albumNumber, string sessionId, string base64Photo, string contentType = "image/jpeg")
        {
            if (string.IsNullOrWhiteSpace(albumNumber) || string.IsNullOrWhiteSpace(sessionId)) return false;
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                var sSession = SanitizeKey(sessionId);

                var session = await _firebase.Child("users").Child(sAlbum).Child("camera_sessions").Child(sSession).OnceSingleAsync<RemoteCameraSession>();
                if (session == null)
                {
                    // Utwórz jeśli to sesja stała
                    session = new RemoteCameraSession
                    {
                        SessionId = sSession,
                        Status = "uploaded",
                        CreatedAt = DateTime.UtcNow
                    };
                }

                session.PhotoDataBase64 = base64Photo;
                session.ContentType = contentType;
                session.Status = "uploaded";
                session.UpdatedAt = DateTime.UtcNow;

                await _firebase.Child("users").Child(sAlbum).Child("camera_sessions").Child(sSession).PutAsync(session);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd przesyłania zdjęcia ze zdalnego aparatu: {ex.Message}");
                return false;
            }
        }

        public async Task ClearRemoteCameraPhotoAsync(string albumNumber, string sessionId)
        {
            if (string.IsNullOrWhiteSpace(albumNumber) || string.IsNullOrWhiteSpace(sessionId)) return;
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                var sSession = SanitizeKey(sessionId);
                var session = await _firebase.Child("users").Child(sAlbum).Child("camera_sessions").Child(sSession).OnceSingleAsync<RemoteCameraSession>();
                if (session != null)
                {
                    session.PhotoDataBase64 = null;
                    session.Status = "ready";
                    session.IsListening = true;
                    session.UpdatedAt = DateTime.UtcNow;
                    await _firebase.Child("users").Child(sAlbum).Child("camera_sessions").Child(sSession).PutAsync(session);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd czyszczenia zdjęcia ze zdalnego aparatu: {ex.Message}");
            }
        }

        public async Task<RemoteCameraSession?> GetRemoteCameraSessionAsync(string albumNumber, string sessionId)
        {
            if (string.IsNullOrWhiteSpace(albumNumber) || string.IsNullOrWhiteSpace(sessionId)) return null;
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                var sSession = SanitizeKey(sessionId);
                return await _firebase.Child("users").Child(sAlbum).Child("camera_sessions").Child(sSession).OnceSingleAsync<RemoteCameraSession>();
            }
            catch
            {
                return null;
            }
        }

        public async Task DeleteRemoteCameraSessionAsync(string albumNumber, string sessionId)
        {
            if (string.IsNullOrWhiteSpace(albumNumber) || string.IsNullOrWhiteSpace(sessionId)) return;
            try
            {
                var sAlbum = SanitizeKey(albumNumber);
                var sSession = SanitizeKey(sessionId);
                await _firebase.Child("users").Child(sAlbum).Child("camera_sessions").Child(sSession).DeleteAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania sesji aparatu: {ex.Message}");
            }
        }

        // ==============================================================================
        // USUWANIE KONTA I TOMBSTONY (DELETED_ACCOUNTS)
        // ==============================================================================

        public async Task DeleteUserAccountAsync(string albumNumber, string? secondaryId = null)
        {
            var ids = CollectSanitizedIds(albumNumber, secondaryId);
            if (!ids.Any()) return;

            try
            {
                foreach (var sAlbum in ids)
                {
                    // 1. Sprawdź, czy użytkownik ma grupę i zaktualizuj grupę
                    var mem = await GetUserMembershipAsync(sAlbum);
                    if (mem != null && !string.IsNullOrWhiteSpace(mem.GroupCode))
                    {
                        var group = await GetGroupAsync(mem.GroupCode);
                        if (group != null)
                        {
                            if (!string.IsNullOrEmpty(group.OwnerId) && group.OwnerId.Trim().Equals(sAlbum, StringComparison.OrdinalIgnoreCase))
                            {
                                await DeleteGroupAsync(mem.GroupCode);
                            }
                            else
                            {
                                group.NormalizeRolesFromCloud();
                                bool modified = group.RemoveMemberFromAllRoles(new[] { sAlbum });
                                if (modified)
                                {
                                    await _firebase.Child("groups").Child(mem.GroupCode).PutAsync(group);
                                }
                            }
                        }
                    }

                    // 2. Usuń dane użytkownika (membership, personal events, personal mods)
                    await _firebase.Child("users").Child(sAlbum).DeleteAsync();
                    await _firebase.Child("personal_events").Child(sAlbum).DeleteAsync();
                    await _firebase.Child("personal_modifications").Child(sAlbum).DeleteAsync();

                    // 3. Zapisz tombstone w deleted_accounts, aby natychmiast poinformować inne urządzenia
                    await _firebase.Child("deleted_accounts").Child(sAlbum).PutAsync(new
                    {
                        DeletedAt = DateTime.UtcNow,
                        Album = sAlbum
                    });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pełnego usuwania konta: {ex.Message}");
            }
        }

        public async Task<bool> IsUserAccountDeletedAsync(string? albumNumber, string? secondaryId = null, DateTime? sessionStartedAt = null)
        {
            var ids = CollectSanitizedIds(albumNumber, secondaryId);
            if (!ids.Any()) return false;

            foreach (var id in ids)
            {
                try
                {
                    var tombstone = await _firebase.Child("deleted_accounts").Child(id).OnceSingleAsync<DeletedAccountTombstone>();
                    if (tombstone != null)
                    {
                        if (sessionStartedAt.HasValue && tombstone.DeletedAt.HasValue)
                        {
                            // Jeśli konto usunięto przed zalogowaniem w bieżącej sesji, ignorujemy stary tombstone i go usuwamy
                            if (ScheduleLogic.IsTombstoneObsolete(tombstone.DeletedAt, sessionStartedAt))
                            {
                                _ = ClearUserAccountDeletedAsync(albumNumber, secondaryId);
                                continue;
                            }
                        }
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[FirebaseService] Błąd sprawdzania statusu usunięcia konta ({id}): {ex.Message}");
                }
            }
            return false;
        }

        public async Task ClearUserAccountDeletedAsync(string? albumNumber, string? secondaryId = null)
        {
            var ids = CollectSanitizedIds(albumNumber, secondaryId);

            foreach (var id in ids)
            {
                try
                {
                    await _firebase.Child("deleted_accounts").Child(id).DeleteAsync();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[FirebaseService] Błąd czyszczenia flagi usunięcia konta ({id}): {ex.Message}");
                }
            }
        }

        public void SubscribeToUserAccountDeletion(string albumNumber, Action onDeleted, string? secondaryId = null, DateTime? sessionStartedAt = null)
        {
            var key = $"{albumNumber}_{secondaryId}";
            if (string.IsNullOrWhiteSpace(albumNumber) && string.IsNullOrWhiteSpace(secondaryId)) return;

            lock (_deletionSubscriptions)
            {
                if (_deletionSubscriptions.ContainsKey(key)) return;
                _deletionSubscriptions[key] = new DeletionSubscription(key, albumNumber, secondaryId, sessionStartedAt, onDeleted);
            }
        }

        public void UnsubscribeUserAccountDeletion(string albumNumber, string? secondaryId = null)
        {
            var key = $"{albumNumber}_{secondaryId}";
            lock (_deletionSubscriptions)
            {
                _deletionSubscriptions.Remove(key);
            }
        }
    }
}
