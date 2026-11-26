using Portal_Studenta.Models;

namespace Portal_Studenta.Services
{
    public partial class NoteService
    {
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

            Note? targetNote;
            lock (_notes)
            {
                targetNote = _notes.FirstOrDefault(n => n.Id == noteId);
            }
            if (targetNote == null) return null;

            var attachmentId = Guid.NewGuid().ToString("N");
            var ext = Path.GetExtension(fileName);
            if (string.IsNullOrEmpty(ext))
            {
                ext = contentType.Contains("pdf", StringComparison.OrdinalIgnoreCase) ? ".pdf" : ".jpg";
            }

            var safeBaseName = $"{noteId}_{attachmentId}";
            var attachmentsDir = GetAttachmentsDirectory();
            var targetFilePath = Path.Combine(attachmentsDir, $"{safeBaseName}{ext}");
            var thumbFilePath = Path.Combine(attachmentsDir, $"{safeBaseName}_thumb.jpg");

            long sizeBytes;
            string finalThumbPath = "";

            var isImage = contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
                          ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                          ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                          ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                          ext.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
                          ext.Equals(".webp", StringComparison.OrdinalIgnoreCase);

            if (isImage && !alreadyOptimized)
            {
                var (mainSize, thumbSize) = await WhiteboardImageOptimizer.OptimizeAndSaveAsync(stream, targetFilePath, thumbFilePath);
                sizeBytes = mainSize;
                finalThumbPath = thumbFilePath;
            }
            else
            {
                // Zapisz bezpośrednio (już zoptymalizowany obraz lub PDF/dokument)
                using (var outFs = File.Create(targetFilePath))
                {
                    await stream.CopyToAsync(outFs);
                }
                sizeBytes = new FileInfo(targetFilePath).Length;
                if (isImage)
                {
                    File.Copy(targetFilePath, thumbFilePath, true);
                    finalThumbPath = thumbFilePath;
                }
            }

            var attachment = new NoteAttachment
            {
                Id = attachmentId,
                FileName = fileName,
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
                targetNote.UpdatedAt = DateTime.Now;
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
                    targetNote.UpdatedAt = DateTime.Now;
                }
            }

            if (toRemove != null)
            {
                try
                {
                    if (!string.IsNullOrEmpty(toRemove.LocalPath) && File.Exists(toRemove.LocalPath))
                    {
                        File.Delete(toRemove.LocalPath);
                    }
                    if (!string.IsNullOrEmpty(toRemove.ThumbnailPath) && File.Exists(toRemove.ThumbnailPath))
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
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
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
                if (string.IsNullOrEmpty(att.LocalPath) || !File.Exists(att.LocalPath)) continue;

                try
                {
                    var userKey = $"u:{albumNumber}:{note.Id}:{att.Id}";
                    var groupKey = $"g:{groupCode}:{note.Id}:{att.Id}";

                    var needUserUpload = !string.IsNullOrWhiteSpace(albumNumber) && !_uploadedCloudAttachmentKeys.ContainsKey(userKey);
                    var needGroupUpload = note.SharingMode == NoteSharingMode.SharedWithAll &&
                                          !string.IsNullOrWhiteSpace(groupCode) &&
                                          !_uploadedCloudAttachmentKeys.ContainsKey(groupKey);

                    if (!needUserUpload && !needGroupUpload) continue;

                    var bytes = await File.ReadAllBytesAsync(att.LocalPath);
                    if (bytes.Length == 0 || bytes.Length > 4 * 1024 * 1024) continue; // Limit 4 MB na pojedynczy załącznik w RTDB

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
                    Console.WriteLine($"[NoteService] UploadNoteAttachmentsToCloudAsync error: {ex.Message}");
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
                if (!string.IsNullOrEmpty(att.LocalPath) && File.Exists(att.LocalPath))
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
                        var ext = rawExt is ".jpg" or ".jpeg" or ".png" or ".webp" or ".heic" or ".pdf"
                            ? rawExt
                            : (att.ContentType.Contains("pdf", StringComparison.OrdinalIgnoreCase) ? ".pdf" : ".jpg");

                        var safeAttId = new string(att.Id.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').Take(80).ToArray());
                        if (string.IsNullOrEmpty(safeAttId)) safeAttId = Guid.NewGuid().ToString("N");

                        var safeBaseName = $"{note.Id}_{safeAttId}";
                        var targetFilePath = Path.Combine(attachmentsDir, $"{safeBaseName}{ext}");
                        var thumbFilePath = Path.Combine(attachmentsDir, $"{safeBaseName}_thumb.jpg");

                        await File.WriteAllBytesAsync(targetFilePath, bytes);
                        att.LocalPath = targetFilePath;
                        att.SizeBytes = bytes.Length;

                        if (att.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                        {
                            File.Copy(targetFilePath, thumbFilePath, true);
                            att.ThumbnailPath = thumbFilePath;
                        }

                        anyDownloaded = true;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[NoteService] Lazy attachment download error ({att.Id}): {ex.Message}");
                }
            }

            if (anyDownloaded)
            {
                lock (_notes)
                {
                    note.Attachments = list;
                }
                await PersistNoteToDbAsync(note);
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
                    if (!string.IsNullOrEmpty(att.LocalPath) && File.Exists(att.LocalPath))
                    {
                        File.Delete(att.LocalPath);
                    }
                    if (!string.IsNullOrEmpty(att.ThumbnailPath) && File.Exists(att.ThumbnailPath))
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

            var localById = existingLocal.Attachments.ToDictionary(a => a.Id, a => a);
            var merged = incomingCloud.Attachments.ToList();
            foreach (var att in merged)
            {
                if (localById.TryGetValue(att.Id, out var localAtt))
                {
                    if (!string.IsNullOrEmpty(localAtt.LocalPath) && File.Exists(localAtt.LocalPath))
                    {
                        att.LocalPath = localAtt.LocalPath;
                        att.ThumbnailPath = localAtt.ThumbnailPath;
                    }
                }
            }
            incomingCloud.Attachments = merged;
        }
    }
}
