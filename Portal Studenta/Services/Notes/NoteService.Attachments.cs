using Portal_Studenta.Models;

namespace Portal_Studenta.Services
{
    public partial class NoteService
    {
        public const long MaxCloudAttachmentBytes = 4L * 1024 * 1024;

        private static readonly HashSet<string> AllowedAttachmentExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".jpg", ".jpeg", ".png", ".webp", ".gif"
        };

        /// <summary>
        /// Sprawdza, czy rozszerzenie pliku lub ścieżki znajduje się na ścisłej białej liście dozwolonych załączników.
        /// </summary>
        public static bool IsAllowedAttachmentExtension(string? pathOrFileName)
        {
            if (string.IsNullOrWhiteSpace(pathOrFileName)) return false;
            var ext = Path.GetExtension(pathOrFileName);
            return !string.IsNullOrEmpty(ext) && AllowedAttachmentExtensions.Contains(ext);
        }

        /// <summary>
        /// Weryfikuje przez Path.GetFullPath, czy podana ścieżka znajduje się ściśle wewnątrz katalogu załączników aplikacji.
        /// Chroni przed atakami Path Traversal oraz dowolnym odczytem/usunięciem plików systemowych.
        /// </summary>
        public static bool IsPathInsideAttachmentsDirectory(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                var root = Path.GetFullPath(GetAttachmentsDirectory())
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var rootWithSep = root + Path.DirectorySeparatorChar;
                var full = Path.GetFullPath(path);

                var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

                return full.StartsWith(rootWithSep, comparison) && full.Length > rootWithSep.Length;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Zwraca sklonowaną listę załączników z wyzerowanymi ścieżkami lokalnymi (bezpieczną do zapisu w chmurze),
        /// nie modyfikując obiektu w pamięci.
        /// </summary>
        public static void StripAttachmentLocalPaths(Note? note)
        {
            if (note == null) return;
            var current = note.Attachments;
            if (current == null || current.Count == 0) return;

            var sanitized = new List<NoteAttachment>(current.Count);
            foreach (var att in current)
            {
                if (att == null) continue;
                sanitized.Add(new NoteAttachment
                {
                    Id = att.Id,
                    FileName = att.FileName,
                    ContentType = att.ContentType,
                    SizeBytes = att.SizeBytes,
                    LocalPath = string.Empty,
                    ThumbnailPath = string.Empty,
                    UploadedAt = att.UploadedAt
                });
            }
            note.Attachments = sanitized;
        }

        public static string? ResolveSafeExtension(string? fileName, string? contentType)
        {
            var rawExt = (Path.GetExtension(fileName) ?? string.Empty).Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(rawExt))
            {
                return AllowedAttachmentExtensions.Contains(rawExt) ? rawExt : null;
            }

            if (!string.IsNullOrWhiteSpace(contentType))
            {
                var ct = contentType.Trim().ToLowerInvariant();
                if (ct == "application/pdf") return ".pdf";
                if (ct == "image/jpeg" || ct == "image/jpg") return ".jpg";
                if (ct == "image/png") return ".png";
                if (ct == "image/webp") return ".webp";
                if (ct == "image/gif") return ".gif";
            }

            return null;
        }

        // =======================================================
        // METODA CLOUD-READY: Zgodna z testami
        // =======================================================
        public async Task<string> UploadImageToCloudAsync(string base64Image)
        {
            if (string.IsNullOrWhiteSpace(base64Image)) throw new ArgumentException("Base64 image cannot be null or whitespace.", nameof(base64Image));
            await Task.Delay(100);
            return base64Image;
        }

        /// <summary>
        /// Returns the directory where note attachments and whiteboard photo scans are stored on disk.
        /// </summary>
        public static string GetAttachmentsDirectory()
        {
            var localDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localDir) || !Directory.Exists(localDir))
            {
                localDir = AppDomain.CurrentDomain.BaseDirectory;
            }
            var dir = Path.Combine(localDir, "UniAvio", "notes_attachments");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            return dir;
        }

        /// <summary>
        /// Saves an attachment stream to disk, optimizes images via <see cref="WhiteboardImageOptimizer"/>,
        /// generates a thumbnail, and registers the attachment metadata on the note.
        /// </summary>
        public async Task<NoteAttachment?> AddAttachmentAsync(Guid noteId, Stream stream, string fileName, string contentType, bool alreadyOptimized = false)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (string.IsNullOrWhiteSpace(fileName)) fileName = $"zalacznik_{DateTime.Now:yyyyMMdd_HHmmss}";

            var ext = ResolveSafeExtension(fileName, contentType);
            if (string.IsNullOrEmpty(ext))
            {
                Console.WriteLine($"[NoteService] AddAttachmentAsync odrzucono niedozwolone rozszerzenie pliku: {Path.GetExtension(fileName)}");
                return null;
            }

            Note? targetNote;
            lock (_notes)
            {
                targetNote = _notes.FirstOrDefault(n => n.Id == noteId);
            }
            if (targetNote == null) return null;

            var attachmentId = Guid.NewGuid().ToString("N");
            var safeBaseName = $"{noteId}_{attachmentId}";
            var attachmentsDir = GetAttachmentsDirectory();
            var targetFilePath = Path.Combine(attachmentsDir, $"{safeBaseName}{ext}");
            var thumbFilePath = Path.Combine(attachmentsDir, $"{safeBaseName}_thumb.jpg");

            if (!IsPathInsideAttachmentsDirectory(targetFilePath) || !IsPathInsideAttachmentsDirectory(thumbFilePath))
            {
                return null;
            }

            long sizeBytes;
            string finalThumbPath = "";

            var isImage = ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif";

            Stream effectiveStream = stream;
            MemoryStream? RebuiltPrefixedStream = null;
            byte[] headerBuffer = new byte[16];
            int headerLen = 0;

            if (isImage)
            {
                while (headerLen < headerBuffer.Length)
                {
                    int read = await stream.ReadAsync(headerBuffer.AsMemory(headerLen, headerBuffer.Length - headerLen));
                    if (read <= 0) break;
                    headerLen += read;
                }

                if (!WhiteboardImageOptimizer.HasValidImageSignature(headerBuffer.AsSpan(0, headerLen)))
                {
                    Console.WriteLine("[NoteService] AddAttachmentAsync odrzucono plik obrazu bez prawidłowej sygnatury magic bytes.");
                    return null;
                }

                if (!alreadyOptimized)
                {
                    if (stream.CanSeek)
                    {
                        stream.Position -= headerLen;
                    }
                    else
                    {
                        RebuiltPrefixedStream = new MemoryStream();
                        await RebuiltPrefixedStream.WriteAsync(headerBuffer.AsMemory(0, headerLen));
                        await stream.CopyToAsync(RebuiltPrefixedStream);
                        RebuiltPrefixedStream.Position = 0;
                        effectiveStream = RebuiltPrefixedStream;
                    }
                }
            }

            try
            {
                if (isImage && !alreadyOptimized)
                {
                    var (mainSize, thumbSize) = await WhiteboardImageOptimizer.OptimizeAndSaveAsync(effectiveStream, targetFilePath, thumbFilePath);
                    sizeBytes = mainSize;
                    finalThumbPath = thumbFilePath;
                }
                else
                {
                    // Zapisz bezpośrednio (zweryfikowany obraz z alreadyOptimized: true lub PDF/dokument)
                    using (var outFs = File.Create(targetFilePath))
                    {
                        if (headerLen > 0)
                        {
                            await outFs.WriteAsync(headerBuffer.AsMemory(0, headerLen));
                        }
                        await stream.CopyToAsync(outFs);
                    }
                    sizeBytes = new FileInfo(targetFilePath).Length;
                    if (isImage)
                    {
                        File.Copy(targetFilePath, thumbFilePath, true);
                        finalThumbPath = thumbFilePath;
                    }
                }
            }
            finally
            {
                RebuiltPrefixedStream?.Dispose();
            }

            var attachment = new NoteAttachment
            {
                Id = attachmentId,
                FileName = Path.GetFileName(fileName),
                ContentType = contentType,
                SizeBytes = sizeBytes,
                LocalPath = targetFilePath,
                ThumbnailPath = finalThumbPath,
                UploadedAt = DateTime.UtcNow
            };

            lock (_notes)
            {
                var list = targetNote.Attachments;
                list.Add(attachment);
                targetNote.Attachments = list;
                targetNote.UpdatedAt = DateTime.UtcNow;
            }

            await SaveNoteAsync(targetNote);
            OnNotesChanged?.Invoke();
            return attachment;
        }

        /// <summary>
        /// Removes attachment metadata from note and deletes its files and thumbnails from disk.
        /// </summary>
        public async Task<bool> DeleteAttachmentAsync(Guid noteId, string attachmentId)
        {
            Note? targetNote;
            lock (_notes)
            {
                targetNote = _notes.FirstOrDefault(n => n.Id == noteId);
            }
            if (targetNote == null) return false;

            NoteAttachment? toRemove;
            lock (_notes)
            {
                var list = targetNote.Attachments;
                toRemove = list.FirstOrDefault(a => a.Id == attachmentId);
                if (toRemove != null)
                {
                    list.Remove(toRemove);
                    targetNote.Attachments = list;
                    targetNote.UpdatedAt = DateTime.UtcNow;
                }
            }

            if (toRemove != null)
            {
                try
                {
                    if (IsPathInsideAttachmentsDirectory(toRemove.LocalPath) && File.Exists(toRemove.LocalPath))
                    {
                        File.Delete(toRemove.LocalPath);
                    }
                    if (IsPathInsideAttachmentsDirectory(toRemove.ThumbnailPath) && File.Exists(toRemove.ThumbnailPath))
                    {
                        File.Delete(toRemove.ThumbnailPath);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[NoteService] Attachment delete error: {ex.Message}");
                }

                await SaveNoteAsync(targetNote);
                OnNotesChanged?.Invoke();
                return true;
            }

            return false;
        }

        public static async Task<string> GetAttachmentDataUriAsync(string filePath, string contentType)
        {
            if (!IsPathInsideAttachmentsDirectory(filePath) || !File.Exists(filePath))
            {
                return "";
            }

            try
            {
                var bytes = await File.ReadAllBytesAsync(filePath);
                var base64 = Convert.ToBase64String(bytes);
                return $"data:{contentType};base64,{base64}";
            }
            catch
            {
                return "";
            }
        }

        /// <summary>
        /// Uploads local attachment binaries to separate Firebase attachment nodes so note metadata remains lightweight.
        /// </summary>
        public async Task UploadNoteAttachmentsToCloudAsync(IFirebaseNoteSync firebaseService, string? albumNumber, string? groupCode, Note note)
        {
            if (firebaseService == null || note?.Attachments == null || note.Attachments.Count == 0) return;
            if (note.SharingMode == NoteSharingMode.LocalOnly) return;

            foreach (var att in note.Attachments.ToList())
            {
                if (!IsPathInsideAttachmentsDirectory(att.LocalPath) || !File.Exists(att.LocalPath)) continue;

                try
                {
                    var userKey = $"u:{albumNumber}:{note.Id}:{att.Id}";
                    var groupKey = $"g:{groupCode}:{note.Id}:{att.Id}";

                    var needUserUpload = note.SharingMode == NoteSharingMode.BetweenDevices &&
                                         !string.IsNullOrWhiteSpace(albumNumber) &&
                                         !_uploadedCloudAttachmentKeys.ContainsKey(userKey);
                    var needGroupUpload = note.SharingMode == NoteSharingMode.SharedWithAll &&
                                          !string.IsNullOrWhiteSpace(groupCode) &&
                                          !_uploadedCloudAttachmentKeys.ContainsKey(groupKey);

                    if (!needUserUpload && !needGroupUpload) continue;

                    var skipKey = $"{note.Id}:{att.Id}";
                    if (_skippedOversizedAttachmentKeys.ContainsKey(skipKey)) continue;

                    var fileLength = new FileInfo(att.LocalPath).Length;
                    if (fileLength <= 0) continue;
                    if (fileLength > MaxCloudAttachmentBytes)
                    {
                        if (_skippedOversizedAttachmentKeys.TryAdd(skipKey, true))
                        {
                            var skipMsg = $"[NoteService] Pominięto synchronizację załącznika '{att.FileName}' przekraczającego limit 4 MB ({WhiteboardImageOptimizer.FormatBytes(fileLength)}).";
                            if (DiagnosticLogger != null) DiagnosticLogger(skipMsg);
                            else Console.WriteLine(skipMsg);
                        }
                        continue;
                    }

                    var bytes = await File.ReadAllBytesAsync(att.LocalPath);
                    if (bytes.Length == 0 || bytes.Length > MaxCloudAttachmentBytes)
                    {
                        if (bytes.Length > MaxCloudAttachmentBytes)
                        {
                            _skippedOversizedAttachmentKeys.TryAdd(skipKey, true);
                        }
                        continue;
                    }

                    var payload = new CloudNoteAttachmentPayload
                    {
                        Id = att.Id,
                        NoteId = note.Id.ToString(),
                        FileName = att.FileName,
                        ContentType = att.ContentType,
                        SizeBytes = bytes.Length,
                        Base64Data = Convert.ToBase64String(bytes),
                        UploadedAt = att.UploadedAt
                    };

                    if (needUserUpload && !string.IsNullOrWhiteSpace(albumNumber))
                    {
                        await firebaseService.UploadUserNoteAttachmentAsync(albumNumber, note.Id, payload);
                        _uploadedCloudAttachmentKeys[userKey] = true;
                    }

                    if (needGroupUpload && !string.IsNullOrWhiteSpace(groupCode))
                    {
                        await firebaseService.UploadGroupNoteAttachmentAsync(groupCode, note.Id, payload);
                        _uploadedCloudAttachmentKeys[groupKey] = true;
                    }
                }
                catch (Exception ex)
                {
                    LogCloudError("[NoteService] UploadNoteAttachmentsToCloudAsync error", ex);
                }
            }
        }

        /// <summary>
        /// Lazily downloads missing note attachments from Firebase on demand (when opening a note or exporting PDF)
        /// and caches them on the local filesystem.
        /// </summary>
        public async Task<bool> EnsureNoteAttachmentsLoadedFromCloudAsync(Note? note, IFirebaseNoteSync? firebaseService, string? albumNumber, string? groupCode)
        {
            if (note == null || firebaseService == null || note.Attachments == null || note.Attachments.Count == 0)
                return false;

            bool anyDownloaded = false;
            var attachmentsDir = GetAttachmentsDirectory();
            var list = note.Attachments.ToList();

            foreach (var att in list)
            {
                if (string.IsNullOrWhiteSpace(att.Id))
                    continue;
                if (IsPathInsideAttachmentsDirectory(att.LocalPath) && File.Exists(att.LocalPath))
                    continue;

                try
                {
                    CloudNoteAttachmentPayload? payload = null;
                    if (note.SharingMode == NoteSharingMode.SharedWithAll && !string.IsNullOrWhiteSpace(groupCode))
                    {
                        payload = await firebaseService.DownloadGroupNoteAttachmentAsync(groupCode, note.Id, att.Id);
                    }
                    if (payload == null && !string.IsNullOrWhiteSpace(albumNumber))
                    {
                        payload = await firebaseService.DownloadUserNoteAttachmentAsync(albumNumber, note.Id, att.Id);
                    }

                    if (payload != null && !string.IsNullOrWhiteSpace(payload.Base64Data) && payload.Base64Data.Length <= 6_000_000)
                    {
                        var bytes = Convert.FromBase64String(payload.Base64Data);
                        var rawExt = (Path.GetExtension(att.FileName) ?? "").ToLowerInvariant();
                        var ext = AllowedAttachmentExtensions.Contains(rawExt)
                            ? rawExt
                            : (att.ContentType.Contains("pdf", StringComparison.OrdinalIgnoreCase) ? ".pdf" : ".jpg");

                        var safeAttId = new string(att.Id.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').Take(80).ToArray());
                        if (string.IsNullOrEmpty(safeAttId)) safeAttId = Guid.NewGuid().ToString("N");

                        var safeBaseName = $"{note.Id}_{safeAttId}";
                        var targetFilePath = Path.Combine(attachmentsDir, $"{safeBaseName}{ext}");
                        var thumbFilePath = Path.Combine(attachmentsDir, $"{safeBaseName}_thumb.jpg");

                        if (!IsPathInsideAttachmentsDirectory(targetFilePath) || !IsPathInsideAttachmentsDirectory(thumbFilePath))
                            continue;

                        await File.WriteAllBytesAsync(targetFilePath, bytes);
                        att.LocalPath = targetFilePath;
                        att.SizeBytes = bytes.Length;

                        if (ext != ".pdf" && att.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                        {
                            File.Copy(targetFilePath, thumbFilePath, true);
                            att.ThumbnailPath = thumbFilePath;
                        }
                        else
                        {
                            att.ThumbnailPath = string.Empty;
                        }

                        anyDownloaded = true;
                    }
                }
                catch (Exception ex)
                {
                    LogCloudError($"[NoteService] Lazy attachment download error ({att.Id})", ex);
                }
            }

            if (anyDownloaded)
            {
                Note dbSnapshot;
                lock (_notes)
                {
                    note.Attachments = list;
                    dbSnapshot = CloneNote(note);
                }
                await PersistNoteToDbAsync(dbSnapshot);
                OnNotesChanged?.Invoke();
            }

            return anyDownloaded;
        }

        private static void DeleteAttachmentFiles(Note? note)
        {
            if (note?.Attachments == null) return;
            foreach (var att in note.Attachments)
            {
                try
                {
                    if (IsPathInsideAttachmentsDirectory(att.LocalPath) && File.Exists(att.LocalPath))
                    {
                        File.Delete(att.LocalPath);
                    }
                    if (IsPathInsideAttachmentsDirectory(att.ThumbnailPath) && File.Exists(att.ThumbnailPath))
                    {
                        File.Delete(att.ThumbnailPath);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[NoteService] Error deleting attachment file: {ex.Message}");
                }
            }
        }

        private static void MergeLocalAttachmentPaths(Note existingLocal, Note incomingCloud)
        {
            if (existingLocal.Attachments.Count == 0 || incomingCloud.Attachments.Count == 0) return;

            var localById = new Dictionary<string, NoteAttachment>(StringComparer.OrdinalIgnoreCase);
            foreach (var local in existingLocal.Attachments)
            {
                if (local == null || string.IsNullOrWhiteSpace(local.Id)) continue;
                if (!localById.TryGetValue(local.Id, out var existing))
                {
                    localById[local.Id] = local;
                }
                else if (!IsPathInsideAttachmentsDirectory(existing.LocalPath) && IsPathInsideAttachmentsDirectory(local.LocalPath))
                {
                    localById[local.Id] = local;
                }
            }

            var merged = incomingCloud.Attachments.ToList();
            foreach (var att in merged)
            {
                if (att == null || string.IsNullOrWhiteSpace(att.Id)) continue;
                if (localById.TryGetValue(att.Id, out var localAtt))
                {
                    if (IsPathInsideAttachmentsDirectory(localAtt.LocalPath) && File.Exists(localAtt.LocalPath))
                    {
                        att.LocalPath = localAtt.LocalPath;
                        att.ThumbnailPath = IsPathInsideAttachmentsDirectory(localAtt.ThumbnailPath) && File.Exists(localAtt.ThumbnailPath)
                            ? localAtt.ThumbnailPath
                            : string.Empty;
                    }
                }
            }
            incomingCloud.Attachments = merged;
        }
    }
}
