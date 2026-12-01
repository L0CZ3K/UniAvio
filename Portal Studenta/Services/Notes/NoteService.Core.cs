using System.Collections.Concurrent;
using Portal_Studenta.Models;
using SQLite;

namespace Portal_Studenta.Services
{
    public interface IFirebaseNoteSync
    {
        Task<List<Note>> GetUserNotesFromCloudAsync(string albumNumber);
        Task SyncNoteToCloudAsync(string albumNumber, Note note);
        Task DeleteNoteFromCloudAsync(string albumNumber, Guid noteId);
        Task UnsyncNoteFromCloudAsync(string albumNumber, Guid noteId);
        Task<HashSet<Guid>> GetDeletedNoteIdsFromCloudAsync(string albumNumber);
        Task<long> GetUserNotesLastModifiedTicksAsync(string albumNumber);
        Task UploadUserNoteAttachmentAsync(string albumNumber, Guid noteId, CloudNoteAttachmentPayload payload);
        Task<CloudNoteAttachmentPayload?> DownloadUserNoteAttachmentAsync(string albumNumber, Guid noteId, string attachmentId);

        Task<List<Note>> GetGroupSharedNotesAsync(string groupCode);
        Task ShareNoteToGroupLobbyAsync(string groupCode, Note note);
        Task UnshareNoteFromGroupLobbyAsync(string groupCode, Guid noteId);
        Task<HashSet<Guid>> GetGroupDeletedNoteIdsFromCloudAsync(string groupCode);
        Task<long> GetGroupNotesLastModifiedTicksAsync(string groupCode);
        Task UploadGroupNoteAttachmentAsync(string groupCode, Guid noteId, CloudNoteAttachmentPayload payload);
        Task<CloudNoteAttachmentPayload?> DownloadGroupNoteAttachmentAsync(string groupCode, Guid noteId, string attachmentId);
    }

    [Table("DeletedNoteTombstones")]
    public class DeletedNoteTombstone
    {
        [PrimaryKey]
        public Guid NoteId { get; set; }
        public DateTime DeletedAt { get; set; } = DateTime.UtcNow;
    }

    [Table("PendingCloudNoteUploads")]
    public class PendingCloudNoteUpload
    {
        [PrimaryKey]
        public Guid NoteId { get; set; }
        public DateTime QueuedAtUtc { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Service managing student academic notes, folder hierarchies, SQLite persistence,
    /// and tokenized inline attachments (whiteboard scans, photos, documents).
    /// Thread-safe via internal locking and asynchronous SQLite SemaphoreSlim locks.
    /// </summary>
    public partial class NoteService : IDisposable
    {
        private readonly SemaphoreSlim _dbLock = new(1, 1);
        private readonly SemaphoreSlim _syncLock = new(1, 1);
        private readonly ConcurrentDictionary<Guid, DateTime> _locallyDeletedNoteIds = new();
        private readonly ConcurrentDictionary<Guid, DateTime> _pendingCloudUploads = new();
        private readonly ConcurrentDictionary<string, bool> _uploadedCloudAttachmentKeys = new();
        private readonly List<Note> _notes = new();
        private SQLiteAsyncConnection? _db;
        private bool _isInitialized;
        private long _lastSyncedUserCloudTicks;
        private long _lastSyncedGroupCloudTicks;
        private volatile bool _hasPendingLocalSyncChanges = true;
        private long _localChangeVersion;

        /// <summary>
        /// Event fired whenever notes collection is modified (created, edited, deleted, pinned).
        /// </summary>
        public event Action? OnNotesChanged;

        public NoteService()
        {
            // Próba wczytania notatek z lokalnej bazy SQLite w tle
            _ = Task.Run(async () =>
            {
                try
                {
                    await EnsureInitializedAsync();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[NoteService] Błąd inicjalizacji bazy SQLite: {ex.Message}");
                }
            });
        }

        private string GetDatabasePath()
        {
            try
            {
                var localDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(localDir) || !Directory.Exists(localDir))
                {
                    localDir = AppDomain.CurrentDomain.BaseDirectory;
                }
                var appFolder = Path.Combine(localDir, "UniAvio");
                Directory.CreateDirectory(appFolder);
                return Path.Combine(appFolder, "student_notes.db3");
            }
            catch
            {
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "student_notes.db3");
            }
        }

        /// <summary>
        /// Ensures SQLite database connection is established and the Note table exists.
        /// Automatically purges soft-deleted notes in Trash older than 7 days.
        /// </summary>
        public async Task EnsureInitializedAsync()
        {
            if (_isInitialized) return;

            var expiredIds = new List<Guid>();
            await _dbLock.WaitAsync();
            try
            {
                if (_isInitialized) return;

                var dbPath = GetDatabasePath();
                _db = new SQLiteAsyncConnection(dbPath, SQLiteOpenFlags.Create | SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex);
                await _db.CreateTableAsync<Note>();
                await _db.CreateTableAsync<DeletedNoteTombstone>();
                await _db.CreateTableAsync<PendingCloudNoteUpload>();

                var cutoff = DateTime.UtcNow.AddDays(-30);
                var tombstones = await _db.Table<DeletedNoteTombstone>().ToListAsync();
                foreach (var t in tombstones)
                {
                    if (t.DeletedAt >= cutoff)
                    {
                        _locallyDeletedNoteIds[t.NoteId] = t.DeletedAt;
                    }
                }

                var pendingUploads = await _db.Table<PendingCloudNoteUpload>().ToListAsync();
                foreach (var p in pendingUploads)
                {
                    if (!_locallyDeletedNoteIds.ContainsKey(p.NoteId))
                    {
                        _pendingCloudUploads[p.NoteId] = p.QueuedAtUtc;
                    }
                }

                var trashCutoff = DateTime.UtcNow.AddDays(-7);
                var persisted = await _db.Table<Note>().ToListAsync();
                lock (_notes)
                {
                    // Scal z pamięcią (np. jeśli dodano notatki w testach przed inicjalizacją bazy)
                    var existingIds = _notes.Select(n => n.Id).ToHashSet();
                    foreach (var note in persisted)
                    {
                        // Nie przywracaj notatek, które zostały trwale usunięte
                        if (_locallyDeletedNoteIds.ContainsKey(note.Id))
                        {
                            continue;
                        }

                        // Automatyczne czyszczenie kosza po 7 dniach
                        if (note.IsDeleted && note.DeletedAt.HasValue && note.DeletedAt.Value.ToUniversalTime() < trashCutoff)
                        {
                            expiredIds.Add(note.Id);
                            DeleteAttachmentFiles(note);
                            continue;
                        }

                        if (!existingIds.Contains(note.Id))
                        {
                            _notes.Add(note);
                        }
                    }
                }

                foreach (var expId in expiredIds)
                {
                    try
                    {
                        await _db.DeleteAsync<Note>(expId);
                        await _db.InsertOrReplaceAsync(new DeletedNoteTombstone { NoteId = expId, DeletedAt = DateTime.UtcNow });
                        _locallyDeletedNoteIds[expId] = DateTime.UtcNow;
                    }
                    catch { }
                }

                _isInitialized = true;
                OnNotesChanged?.Invoke();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task RecordLocalTombstoneAsync(Guid id)
        {
            _locallyDeletedNoteIds[id] = DateTime.UtcNow;
            if (_db != null)
            {
                await _dbLock.WaitAsync();
                try
                {
                    await _db.InsertOrReplaceAsync(new DeletedNoteTombstone { NoteId = id, DeletedAt = DateTime.UtcNow });
                }
                catch { }
                finally
                {
                    _dbLock.Release();
                }
            }
        }

        public async Task RemoveLocalTombstoneAsync(Guid id)
        {
            _locallyDeletedNoteIds.TryRemove(id, out _);
            if (_db != null)
            {
                await _dbLock.WaitAsync();
                try
                {
                    await _db.DeleteAsync<DeletedNoteTombstone>(id);
                }
                catch { }
                finally
                {
                    _dbLock.Release();
                }
            }
        }

        internal async Task RecordPendingCloudUploadAsync(Guid id)
        {
            var queuedAt = DateTime.UtcNow;
            _pendingCloudUploads[id] = queuedAt;
            await EnsureInitializedAsync();
            if (_db != null)
            {
                await _dbLock.WaitAsync();
                try
                {
                    await _db.InsertOrReplaceAsync(new PendingCloudNoteUpload { NoteId = id, QueuedAtUtc = queuedAt });
                }
                catch { }
                finally
                {
                    _dbLock.Release();
                }
            }
        }

        internal async Task RemovePendingCloudUploadAsync(Guid id)
        {
            _pendingCloudUploads.TryRemove(id, out _);
            if (_db != null)
            {
                await _dbLock.WaitAsync();
                try
                {
                    await _db.DeleteAsync<PendingCloudNoteUpload>(id);
                }
                catch { }
                finally
                {
                    _dbLock.Release();
                }
            }
        }

        internal void ClearUploadedAttachmentKeysForNote(Guid noteId)
        {
            var token = $":{noteId}:";
            foreach (var key in _uploadedCloudAttachmentKeys.Keys)
            {
                if (key.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    _uploadedCloudAttachmentKeys.TryRemove(key, out _);
                }
            }
        }

        internal async Task PurgeNoteFromLocalCacheAsync(Guid id)
        {
            Note? existing;
            lock (_notes)
            {
                existing = _notes.FirstOrDefault(x => x.Id == id);
                if (existing != null)
                {
                    _notes.Remove(existing);
                }
            }

            _pendingCloudUploads.TryRemove(id, out _);
            ClearUploadedAttachmentKeysForNote(id);
            DeleteAttachmentFiles(existing);

            await EnsureInitializedAsync();
            if (_db != null)
            {
                await _dbLock.WaitAsync();
                try
                {
                    await _db.DeleteAsync<Note>(id);
                    await _db.DeleteAsync<PendingCloudNoteUpload>(id);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[NoteService] PurgeNoteFromLocalCacheAsync DB error: {ex.Message}");
                }
                finally
                {
                    _dbLock.Release();
                }
            }
        }

        private async Task PersistNoteToDbAsync(Note note)
        {
            try
            {
                note.Content = StripHeavyDataUris(note.Content);
                await EnsureInitializedAsync();
                if (_db != null)
                {
                    await _dbLock.WaitAsync();
                    try
                    {
                        await _db.InsertOrReplaceAsync(note);
                    }
                    finally
                    {
                        _dbLock.Release();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NoteService] PersistNoteToDb error: {ex.Message}");
            }
        }

        /// <summary>
        /// Czyści wszystkie lokalne dane sesji notatek z pamięci RAM, bazy SQLite oraz plików załączników na dysku
        /// podczas wylogowania lub usunięcia konta (izolacja danych między użytkownikami).
        /// </summary>
        public async Task ClearLocalSessionDataAsync()
        {
            await _syncLock.WaitAsync();
            try
            {
                await _dbLock.WaitAsync();
                try
                {
                    lock (_notes)
                    {
                        _notes.Clear();
                    }

                    _locallyDeletedNoteIds.Clear();
                    _pendingCloudUploads.Clear();
                    _uploadedCloudAttachmentKeys.Clear();
                    _lastSyncedUserCloudTicks = 0;
                    _lastSyncedGroupCloudTicks = 0;
                    _hasPendingLocalSyncChanges = true;
                    Interlocked.Increment(ref _localChangeVersion);

                    try
                    {
                        if (_db == null)
                        {
                            var dbPath = GetDatabasePath();
                            if (File.Exists(dbPath))
                            {
                                _db = new SQLiteAsyncConnection(dbPath, SQLiteOpenFlags.Create | SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex);
                            }
                        }

                        if (_db != null)
                        {
                            await _db.CreateTableAsync<Note>();
                            await _db.CreateTableAsync<DeletedNoteTombstone>();
                            await _db.CreateTableAsync<PendingCloudNoteUpload>();
                            await _db.DeleteAllAsync<Note>();
                            await _db.DeleteAllAsync<DeletedNoteTombstone>();
                            await _db.DeleteAllAsync<PendingCloudNoteUpload>();
                        }
                    }
                    catch (Exception dbEx)
                    {
                        Console.WriteLine($"[NoteService] ClearLocalSessionDataAsync DB error: {dbEx.Message}");
                    }

                    try
                    {
                        var attachmentsDir = GetAttachmentsDirectory();
                        if (Directory.Exists(attachmentsDir))
                        {
                            foreach (var file in Directory.GetFiles(attachmentsDir))
                            {
                                if (IsPathInsideAttachmentsDirectory(file))
                                {
                                    File.Delete(file);
                                }
                            }
                        }
                    }
                    catch (Exception ioEx)
                    {
                        Console.WriteLine($"[NoteService] ClearLocalSessionDataAsync attachment cleanup error: {ioEx.Message}");
                    }
                }
                finally
                {
                    _dbLock.Release();
                }
            }
            finally
            {
                _syncLock.Release();
            }

            OnNotesChanged?.Invoke();
        }

        public void Dispose()
        {
            _dbLock.Dispose();
            _syncLock.Dispose();
        }
    }
}
