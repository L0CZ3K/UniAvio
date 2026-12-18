using System.Collections.Concurrent;
using System.Threading.Channels;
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
    /// Thread-safe via internal locking, serialized persistence worker channel, and SQLite locks.
    /// </summary>
    public partial class NoteService : IDisposable, IAsyncDisposable
    {
        private sealed record DbWorkItem(Func<Task> Work, TaskCompletionSource? Completion);

        private readonly SemaphoreSlim _dbLock = new(1, 1);
        private readonly SemaphoreSlim _syncLock = new(1, 1);
        private readonly Channel<DbWorkItem> _persistenceChannel = Channel.CreateUnbounded<DbWorkItem>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        private readonly Task _persistenceWorkerTask;
        private readonly ConcurrentDictionary<Guid, DateTime> _locallyDeletedNoteIds = new();
        private readonly ConcurrentDictionary<Guid, DateTime> _pendingCloudUploads = new();
        private readonly ConcurrentDictionary<string, bool> _uploadedCloudAttachmentKeys = new();
        private readonly ConcurrentDictionary<string, bool> _skippedOversizedAttachmentKeys = new();

        internal bool IsAttachmentMarkedOversized(Guid noteId, string attachmentId)
            => _skippedOversizedAttachmentKeys.ContainsKey($"{noteId}:{attachmentId}");
        private readonly List<Note> _notes = new();
        private SQLiteAsyncConnection? _db;
        private bool _isInitialized;
        private long _lastSyncedUserCloudTicks;
        private long _lastSyncedGroupCloudTicks;
        private volatile bool _hasPendingLocalSyncChanges = true;
        private long _localChangeVersion;
        private int _disposed;

        private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>
        /// Event fired whenever notes collection is modified (created, edited, deleted, pinned).
        /// </summary>
        public event Action? OnNotesChanged;

        public NoteService()
        {
            _persistenceWorkerTask = Task.Run(RunPersistenceWorkerAsync);
            EnqueuePersistence(() => EnsureInitializedCoreAsync());
        }

        private void EnqueuePersistence(Func<Task> work)
        {
            if (IsDisposed) return;
            _persistenceChannel.Writer.TryWrite(new DbWorkItem(work, null));
        }

        private Task ExecutePersistenceAsync(Func<Task> work)
        {
            if (IsDisposed) return Task.CompletedTask;
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_persistenceChannel.Writer.TryWrite(new DbWorkItem(work, tcs)))
            {
                return Task.CompletedTask;
            }
            return tcs.Task;
        }

        internal Task FlushPendingPersistenceAsync()
        {
            return ExecutePersistenceAsync(static () => Task.CompletedTask);
        }

        private async Task RunPersistenceWorkerAsync()
        {
            await foreach (var item in _persistenceChannel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    if (!IsDisposed)
                    {
                        await item.Work().ConfigureAwait(false);
                    }
                }
                catch (ObjectDisposedException)
                {
                    // Serwis został zamknięty w trakcie wykonywania zadania kolejki
                }
                catch (Exception ex)
                {
                    LogCloudError("[NoteService] Persistence queue worker error", ex);
                }
                finally
                {
                    item.Completion?.TrySetResult();
                }
            }
        }

        internal static Note CloneNote(Note source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));

            return new Note
            {
                Id = source.Id,
                Subject = source.Subject ?? string.Empty,
                LessonType = source.LessonType ?? string.Empty,
                GroupName = source.GroupName ?? string.Empty,
                LessonDate = source.LessonDate,
                Title = source.Title ?? string.Empty,
                Content = source.Content ?? string.Empty,
                CreatedAt = source.CreatedAt,
                UpdatedAt = source.UpdatedAt,
                Author = source.Author ?? string.Empty,
                AuthorAlbum = source.AuthorAlbum ?? string.Empty,
                IsPinned = source.IsPinned,
                IsReadOnlyForGroup = source.IsReadOnlyForGroup,
                IsDeleted = source.IsDeleted,
                DeletedAt = source.DeletedAt,
                SharingMode = source.SharingMode,
                SharedGroupCode = source.SharedGroupCode ?? string.Empty,
                CourseId = source.CourseId ?? string.Empty,
                AttachmentsJson = string.IsNullOrWhiteSpace(source.AttachmentsJson) ? "[]" : source.AttachmentsJson
            };
        }

        private Note? CaptureNoteSnapshot(Guid id)
        {
            lock (_notes)
            {
                var match = _notes.FirstOrDefault(n => n.Id == id);
                return match != null ? CloneNote(match) : null;
            }
        }

        private static void ReleaseLockSafely(SemaphoreSlim semaphore)
        {
            try
            {
                semaphore.Release();
            }
            catch (ObjectDisposedException)
            {
            }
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
            catch (Exception ex)
            {
                LogCloudError("[NoteService] GetDatabasePath fallback error", ex);
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "student_notes.db3");
            }
        }

        /// <summary>
        /// Ensures SQLite database connection is established and the Note table exists.
        /// Automatically purges soft-deleted notes in Trash older than 7 days.
        /// </summary>
        public async Task EnsureInitializedAsync()
        {
            if (_isInitialized || IsDisposed) return;
            await ExecutePersistenceAsync(() => EnsureInitializedCoreAsync()).ConfigureAwait(false);
        }

        private async Task EnsureInitializedCoreAsync()
        {
            if (_isInitialized || IsDisposed) return;

            var expiredIds = new List<Guid>();
            bool dbLockAcquired = false;
            bool didInitialize = false;

            try
            {
                await _dbLock.WaitAsync().ConfigureAwait(false);
                dbLockAcquired = true;

                if (_isInitialized || IsDisposed) return;

                var dbPath = GetDatabasePath();
                _db = new SQLiteAsyncConnection(dbPath, SQLiteOpenFlags.Create | SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.FullMutex);
                await _db.CreateTableAsync<Note>().ConfigureAwait(false);
                await _db.CreateTableAsync<DeletedNoteTombstone>().ConfigureAwait(false);
                await _db.CreateTableAsync<PendingCloudNoteUpload>().ConfigureAwait(false);

                HashSet<Guid> activeMemoryIds;
                lock (_notes)
                {
                    activeMemoryIds = _notes.Select(n => n.Id).ToHashSet();
                }

                var cutoff = DateTime.UtcNow.AddDays(-30);
                var tombstones = await _db.Table<DeletedNoteTombstone>().ToListAsync().ConfigureAwait(false);
                foreach (var t in tombstones)
                {
                    if (t.DeletedAt >= cutoff && !activeMemoryIds.Contains(t.NoteId))
                    {
                        _locallyDeletedNoteIds.TryAdd(t.NoteId, t.DeletedAt);
                    }
                }

                var pendingUploads = await _db.Table<PendingCloudNoteUpload>().ToListAsync().ConfigureAwait(false);
                foreach (var p in pendingUploads)
                {
                    if (!_locallyDeletedNoteIds.ContainsKey(p.NoteId))
                    {
                        _pendingCloudUploads.TryAdd(p.NoteId, p.QueuedAtUtc);
                    }
                }

                var trashCutoff = DateTime.UtcNow.AddDays(-7);
                var persisted = await _db.Table<Note>().ToListAsync().ConfigureAwait(false);
                lock (_notes)
                {
                    var existingIds = _notes.Select(n => n.Id).ToHashSet();
                    foreach (var note in persisted)
                    {
                        if (_locallyDeletedNoteIds.ContainsKey(note.Id))
                        {
                            continue;
                        }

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
                        await _db.DeleteAsync<Note>(expId).ConfigureAwait(false);
                        var deletedAt = DateTime.UtcNow;
                        await _db.InsertOrReplaceAsync(new DeletedNoteTombstone { NoteId = expId, DeletedAt = deletedAt }).ConfigureAwait(false);
                        _locallyDeletedNoteIds[expId] = deletedAt;
                    }
                    catch (Exception ex)
                    {
                        LogCloudError($"[NoteService] Expired trash cleanup DB error ({expId})", ex);
                    }
                }

                _isInitialized = true;
                didInitialize = true;
            }
            catch (ObjectDisposedException)
            {
                // Zamknięcie serwisu podczas inicjalizacji bazy
            }
            finally
            {
                if (dbLockAcquired)
                {
                    ReleaseLockSafely(_dbLock);
                }
            }

            if (didInitialize && !IsDisposed)
            {
                OnNotesChanged?.Invoke();
            }
        }

        public async Task RecordLocalTombstoneAsync(Guid id)
        {
            if (IsDisposed) return;
            var deletedAt = DateTime.UtcNow;
            _locallyDeletedNoteIds[id] = deletedAt;
            await ExecutePersistenceAsync(() => RecordLocalTombstoneCoreAsync(id, deletedAt)).ConfigureAwait(false);
        }

        private async Task RecordLocalTombstoneCoreAsync(Guid id, DateTime deletedAtUtc)
        {
            if (IsDisposed) return;
            await EnsureInitializedCoreAsync().ConfigureAwait(false);
            if (_db == null || IsDisposed) return;

            bool dbLockAcquired = false;
            try
            {
                await _dbLock.WaitAsync().ConfigureAwait(false);
                dbLockAcquired = true;
                if (_db != null && !IsDisposed)
                {
                    await _db.InsertOrReplaceAsync(new DeletedNoteTombstone { NoteId = id, DeletedAt = deletedAtUtc }).ConfigureAwait(false);
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                LogCloudError($"[NoteService] RecordLocalTombstone DB error ({id})", ex);
            }
            finally
            {
                if (dbLockAcquired)
                {
                    ReleaseLockSafely(_dbLock);
                }
            }
        }

        public async Task RemoveLocalTombstoneAsync(Guid id)
        {
            if (IsDisposed) return;
            _locallyDeletedNoteIds.TryRemove(id, out _);
            await ExecutePersistenceAsync(() => RemoveLocalTombstoneCoreAsync(id)).ConfigureAwait(false);
        }

        private async Task RemoveLocalTombstoneCoreAsync(Guid id)
        {
            if (_db == null || IsDisposed) return;

            bool dbLockAcquired = false;
            try
            {
                await _dbLock.WaitAsync().ConfigureAwait(false);
                dbLockAcquired = true;
                if (_db != null && !IsDisposed)
                {
                    await _db.DeleteAsync<DeletedNoteTombstone>(id).ConfigureAwait(false);
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                LogCloudError($"[NoteService] RemoveLocalTombstone DB error ({id})", ex);
            }
            finally
            {
                if (dbLockAcquired)
                {
                    ReleaseLockSafely(_dbLock);
                }
            }
        }

        internal async Task RecordPendingCloudUploadAsync(Guid id)
        {
            if (IsDisposed) return;
            var queuedAt = DateTime.UtcNow;
            _pendingCloudUploads[id] = queuedAt;
            await ExecutePersistenceAsync(() => RecordPendingCloudUploadCoreAsync(id, queuedAt)).ConfigureAwait(false);
        }

        private async Task RecordPendingCloudUploadCoreAsync(Guid id, DateTime queuedAtUtc)
        {
            if (IsDisposed) return;
            await EnsureInitializedCoreAsync().ConfigureAwait(false);
            if (_db == null || IsDisposed) return;

            bool dbLockAcquired = false;
            try
            {
                await _dbLock.WaitAsync().ConfigureAwait(false);
                dbLockAcquired = true;
                if (_db != null && !IsDisposed)
                {
                    await _db.InsertOrReplaceAsync(new PendingCloudNoteUpload { NoteId = id, QueuedAtUtc = queuedAtUtc }).ConfigureAwait(false);
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                LogCloudError($"[NoteService] RecordPendingCloudUpload DB error ({id})", ex);
            }
            finally
            {
                if (dbLockAcquired)
                {
                    ReleaseLockSafely(_dbLock);
                }
            }
        }

        internal async Task RemovePendingCloudUploadAsync(Guid id)
        {
            if (IsDisposed) return;
            _pendingCloudUploads.TryRemove(id, out _);
            await ExecutePersistenceAsync(() => RemovePendingCloudUploadCoreAsync(id)).ConfigureAwait(false);
        }

        private async Task RemovePendingCloudUploadCoreAsync(Guid id)
        {
            if (_db == null || IsDisposed) return;

            bool dbLockAcquired = false;
            try
            {
                await _dbLock.WaitAsync().ConfigureAwait(false);
                dbLockAcquired = true;
                if (_db != null && !IsDisposed)
                {
                    await _db.DeleteAsync<PendingCloudNoteUpload>(id).ConfigureAwait(false);
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                LogCloudError($"[NoteService] RemovePendingCloudUpload DB error ({id})", ex);
            }
            finally
            {
                if (dbLockAcquired)
                {
                    ReleaseLockSafely(_dbLock);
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

            var skipPrefix = $"{noteId}:";
            foreach (var key in _skippedOversizedAttachmentKeys.Keys)
            {
                if (key.StartsWith(skipPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    _skippedOversizedAttachmentKeys.TryRemove(key, out _);
                }
            }
        }

        internal async Task PurgeNoteFromLocalCacheAsync(Guid id)
        {
            if (IsDisposed) return;

            Note? snapshot;
            lock (_notes)
            {
                var existing = _notes.FirstOrDefault(x => x.Id == id);
                snapshot = existing != null ? CloneNote(existing) : null;
                if (existing != null)
                {
                    _notes.Remove(existing);
                }
            }

            _pendingCloudUploads.TryRemove(id, out _);
            ClearUploadedAttachmentKeysForNote(id);

            await ExecutePersistenceAsync(async () =>
            {
                DeleteAttachmentFiles(snapshot);
                await PurgeNoteCoreAsync(id).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        private async Task PurgeNoteCoreAsync(Guid id)
        {
            if (IsDisposed) return;
            await EnsureInitializedCoreAsync().ConfigureAwait(false);
            if (_db == null || IsDisposed) return;

            bool dbLockAcquired = false;
            try
            {
                await _dbLock.WaitAsync().ConfigureAwait(false);
                dbLockAcquired = true;
                if (_db != null && !IsDisposed)
                {
                    await _db.DeleteAsync<Note>(id).ConfigureAwait(false);
                    await _db.DeleteAsync<PendingCloudNoteUpload>(id).ConfigureAwait(false);
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                LogCloudError($"[NoteService] PurgeNoteFromLocalCacheAsync DB error ({id})", ex);
            }
            finally
            {
                if (dbLockAcquired)
                {
                    ReleaseLockSafely(_dbLock);
                }
            }
        }

        private Task PersistNoteToDbAsync(Note note)
        {
            if (IsDisposed || note == null) return Task.CompletedTask;
            var snapshot = CloneNote(note);
            return ExecutePersistenceAsync(() => PersistNoteCoreAsync(snapshot));
        }

        private async Task PersistNoteCoreAsync(Note snapshot)
        {
            if (IsDisposed) return;

            bool dbLockAcquired = false;
            try
            {
                snapshot.Content = StripHeavyDataUris(snapshot.Content);
                await EnsureInitializedCoreAsync().ConfigureAwait(false);
                if (_db == null || IsDisposed) return;

                await _dbLock.WaitAsync().ConfigureAwait(false);
                dbLockAcquired = true;
                if (_db != null && !IsDisposed)
                {
                    await _db.InsertOrReplaceAsync(snapshot).ConfigureAwait(false);
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                LogCloudError("[NoteService] PersistNoteToDb error", ex);
            }
            finally
            {
                if (dbLockAcquired)
                {
                    ReleaseLockSafely(_dbLock);
                }
            }
        }

        private async Task DeleteNoteCoreAsync(Guid id)
        {
            if (IsDisposed) return;
            await EnsureInitializedCoreAsync().ConfigureAwait(false);
            if (_db == null || IsDisposed) return;

            bool dbLockAcquired = false;
            try
            {
                await _dbLock.WaitAsync().ConfigureAwait(false);
                dbLockAcquired = true;
                if (_db != null && !IsDisposed)
                {
                    await _db.DeleteAsync<Note>(id).ConfigureAwait(false);
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                LogCloudError($"[NoteService] DeleteNote DB error ({id})", ex);
            }
            finally
            {
                if (dbLockAcquired)
                {
                    ReleaseLockSafely(_dbLock);
                }
            }
        }

        /// <summary>
        /// Czyści wszystkie lokalne dane sesji notatek z pamięci RAM, bazy SQLite oraz plików załączników na dysku
        /// podczas wylogowania lub usunięcia konta (izolacja danych między użytkownikami).
        /// </summary>
        public async Task ClearLocalSessionDataAsync()
        {
            if (IsDisposed) return;

            bool syncLockAcquired = false;
            try
            {
                await _syncLock.WaitAsync().ConfigureAwait(false);
                syncLockAcquired = true;
                if (IsDisposed) return;

                await ExecutePersistenceAsync(async () =>
                {
                    if (IsDisposed) return;

                    bool dbLockAcquired = false;
                    try
                    {
                        await _dbLock.WaitAsync().ConfigureAwait(false);
                        dbLockAcquired = true;
                        if (IsDisposed) return;

                        lock (_notes)
                        {
                            _notes.Clear();
                        }

                        _locallyDeletedNoteIds.Clear();
                        _pendingCloudUploads.Clear();
                        _uploadedCloudAttachmentKeys.Clear();
                        _skippedOversizedAttachmentKeys.Clear();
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
                                await _db.CreateTableAsync<Note>().ConfigureAwait(false);
                                await _db.CreateTableAsync<DeletedNoteTombstone>().ConfigureAwait(false);
                                await _db.CreateTableAsync<PendingCloudNoteUpload>().ConfigureAwait(false);
                                await _db.DeleteAllAsync<Note>().ConfigureAwait(false);
                                await _db.DeleteAllAsync<DeletedNoteTombstone>().ConfigureAwait(false);
                                await _db.DeleteAllAsync<PendingCloudNoteUpload>().ConfigureAwait(false);
                            }
                        }
                        catch (Exception dbEx)
                        {
                            LogCloudError("[NoteService] ClearLocalSessionDataAsync DB error", dbEx);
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
                            LogCloudError("[NoteService] ClearLocalSessionDataAsync attachment cleanup error", ioEx);
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                    finally
                    {
                        if (dbLockAcquired)
                        {
                            ReleaseLockSafely(_dbLock);
                        }
                    }
                }).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            finally
            {
                if (syncLockAcquired)
                {
                    ReleaseLockSafely(_syncLock);
                }
            }

            if (!IsDisposed)
            {
                OnNotesChanged?.Invoke();
            }
        }

        private async Task CloseDatabaseAsync()
        {
            SQLiteAsyncConnection? dbToClose = null;
            bool dbLockAcquired = false;
            try
            {
                await _dbLock.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                dbLockAcquired = true;
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                dbToClose = _db;
                _db = null;
                _isInitialized = false;
            }
            finally
            {
                if (dbLockAcquired)
                {
                    ReleaseLockSafely(_dbLock);
                }
            }

            if (dbToClose != null)
            {
                try
                {
                    await dbToClose.CloseAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogCloudError("[NoteService] CloseAsync DB error", ex);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            _persistenceChannel.Writer.TryComplete();
            try
            {
                await _persistenceWorkerTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogCloudError("[NoteService] DisposeAsync worker shutdown error", ex);
            }

            await CloseDatabaseAsync().ConfigureAwait(false);

            bool syncLockAcquired = false;
            try
            {
                syncLockAcquired = await _syncLock.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                if (syncLockAcquired)
                {
                    ReleaseLockSafely(_syncLock);
                }
            }

            _dbLock.Dispose();
            _syncLock.Dispose();
            GC.SuppressFinalize(this);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            _persistenceChannel.Writer.TryComplete();
            try
            {
                _persistenceWorkerTask.Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                LogCloudError("[NoteService] Dispose worker shutdown error", ex);
            }

            try
            {
                CloseDatabaseAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                LogCloudError("[NoteService] Dispose CloseDatabaseAsync error", ex);
            }

            bool syncLockAcquired = false;
            try
            {
                syncLockAcquired = _syncLock.Wait(TimeSpan.FromSeconds(2));
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                if (syncLockAcquired)
                {
                    ReleaseLockSafely(_syncLock);
                }
            }

            _dbLock.Dispose();
            _syncLock.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
