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
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return null;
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
                Console.WriteLine($"[FirebaseService] Błąd ustawiania {errorContext}: {FormatFirebaseError(ex)}");
                return null;
            }
        }

        public async Task<RemoteCameraSession?> GetPermanentRemoteCameraSessionAsync(string albumNumber)
        {
            return await GetRemoteCameraSessionAsync(albumNumber, PermanentCameraSessionId);
        }

        public async Task SetPermanentRemoteCameraOfflineAsync(string albumNumber)
        {
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return;
                var session = await GetPermanentRemoteCameraSessionAsync(sAlbum);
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
                Console.WriteLine($"[FirebaseService] Błąd oznaczania sesji aparatu jako offline: {FormatFirebaseError(ex)}");
            }
        }

        public async Task UpdatePermanentRemoteCameraHeartbeatAsync(string albumNumber)
        {
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return;
                var session = await GetPermanentRemoteCameraSessionAsync(sAlbum);
                if (session != null && session.Status != "offline")
                {
                    session.UpdatedAt = DateTime.UtcNow;
                    await _firebase.Child("users").Child(sAlbum).Child("camera_sessions").Child(PermanentCameraSessionId).PutAsync(session);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd heartbeat aparatu: {FormatFirebaseError(ex)}");
            }
        }

        public async Task<RemoteCameraSession?> CreateRemoteCameraSessionAsync(string albumNumber, string noteId, string noteTitle)
        {
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return null;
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
                Console.WriteLine($"[FirebaseService] Błąd tworzenia sesji aparatu zdalnego: {FormatFirebaseError(ex)}");
                return null;
            }
        }

        public async Task<bool> UploadRemoteCameraPhotoAsync(string albumNumber, string sessionId, string base64Photo, string contentType = "image/jpeg")
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return false;
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return false;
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
                Console.WriteLine($"[FirebaseService] Błąd przesyłania zdjęcia ze zdalnego aparatu: {FormatFirebaseError(ex)}");
                return false;
            }
        }

        public async Task ClearRemoteCameraPhotoAsync(string albumNumber, string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return;
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return;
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
                Console.WriteLine($"[FirebaseService] Błąd czyszczenia zdjęcia ze zdalnego aparatu: {FormatFirebaseError(ex)}");
            }
        }

        public async Task<RemoteCameraSession?> GetRemoteCameraSessionAsync(string albumNumber, string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return null;
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return null;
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
            if (string.IsNullOrWhiteSpace(sessionId)) return;
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return;
                var sSession = SanitizeKey(sessionId);
                await _firebase.Child("users").Child(sAlbum).Child("camera_sessions").Child(sSession).DeleteAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania sesji aparatu: {FormatFirebaseError(ex)}");
            }
        }

        // ==============================================================================
        // USUWANIE KONTA I TOMBSTONY (DELETED_ACCOUNTS)
        // ==============================================================================

        public async Task DeleteUserAccountAsync(string albumNumber, string? secondaryId = null)
        {
            var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
            if (string.IsNullOrEmpty(sAlbum)) return;

            try
            {
                // 1. Sprawdź, czy użytkownik ma grupę i zaktualizuj grupę
                var mem = await GetUserMembershipAsync(sAlbum);
                if (mem != null && !string.IsNullOrWhiteSpace(mem.GroupCode))
                {
                    var resolvedCode = await ResolveGroupCodeAsync(mem.GroupCode);
                    var group = await GetGroupAsync(resolvedCode);
                    if (group != null)
                    {
                        if (!string.IsNullOrEmpty(group.OwnerId) && group.OwnerId.Trim().Equals(sAlbum, StringComparison.OrdinalIgnoreCase))
                        {
                            await DeleteGroupAsync(resolvedCode);
                        }
                        else
                        {
                            group.NormalizeRolesFromCloud();
                            var rolesToRemove = new List<string> { sAlbum };
                            if (!string.IsNullOrWhiteSpace(secondaryId)) rolesToRemove.Add(secondaryId.Trim());
                            bool modified = group.RemoveMemberFromAllRoles(rolesToRemove);
                            if (modified)
                            {
                                await _firebase.Child("groups").Child(resolvedCode).PatchAsync(group);
                                await DeleteEmptyRoleMapNodesAsync(resolvedCode, group);
                            }
                        }
                    }
                }

                // 2. Usuń wszystkie dane prywatne użytkownika pod users/{auth.uid}
                await _firebase.Child("users").Child(sAlbum).DeleteAsync();

                // 3. Zapisz tombstone w deleted_accounts/{auth.uid}, aby natychmiast poinformować inne urządzenia
                await _firebase.Child("deleted_accounts").Child(sAlbum).PutAsync(new
                {
                    DeletedAt = DateTime.UtcNow,
                    Album = sAlbum
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pełnego usuwania konta: {FormatFirebaseError(ex)}");
            }
        }

        public async Task<bool> IsUserAccountDeletedAsync(string? albumNumber, string? secondaryId = null, DateTime? sessionStartedAt = null)
        {
            var uid = await ResolveCurrentUserUidAsync(albumNumber);
            if (string.IsNullOrEmpty(uid)) return false;

            try
            {
                var tombstone = await _firebase.Child("deleted_accounts").Child(uid).OnceSingleAsync<DeletedAccountTombstone>();
                if (tombstone != null)
                {
                    if (sessionStartedAt.HasValue && tombstone.DeletedAt.HasValue)
                    {
                        // Jeśli konto usunięto przed zalogowaniem w bieżącej sesji, ignorujemy stary tombstone i go usuwamy
                        if (ScheduleLogic.IsTombstoneObsolete(tombstone.DeletedAt, sessionStartedAt))
                        {
                            _ = ClearUserAccountDeletedAsync(uid);
                            return false;
                        }
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd sprawdzania statusu usunięcia konta: {FormatFirebaseError(ex)}");
            }

            return false;
        }

        public async Task ClearUserAccountDeletedAsync(string? albumNumber, string? secondaryId = null)
        {
            var uid = await ResolveCurrentUserUidAsync(albumNumber);
            if (string.IsNullOrEmpty(uid)) return;

            try
            {
                await _firebase.Child("deleted_accounts").Child(uid).DeleteAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd czyszczenia flagi usunięcia konta: {FormatFirebaseError(ex)}");
            }
        }

        public void SubscribeToUserAccountDeletion(string albumNumber, Action onDeleted, string? secondaryId = null, DateTime? sessionStartedAt = null)
        {
            var uid = ResolveCurrentUserUid(albumNumber);
            if (string.IsNullOrEmpty(uid)) return;

            lock (_deletionSubscriptions)
            {
                if (_deletionSubscriptions.ContainsKey(uid)) return;
                _deletionSubscriptions[uid] = new DeletionSubscription(uid, uid, sessionStartedAt, onDeleted);
            }
        }

        public void UnsubscribeUserAccountDeletion(string albumNumber, string? secondaryId = null)
        {
            var uid = ResolveCurrentUserUid(albumNumber);
            if (string.IsNullOrEmpty(uid)) return;

            lock (_deletionSubscriptions)
            {
                _deletionSubscriptions.Remove(uid);
            }
        }
    }
}
