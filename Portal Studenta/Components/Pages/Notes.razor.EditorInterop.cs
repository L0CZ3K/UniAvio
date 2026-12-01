using System.Text.RegularExpressions;
using Microsoft.JSInterop;
using Portal_Studenta.Models;
using Portal_Studenta.Services;

namespace Portal_Studenta.Components.Pages;

public partial class Notes
{
    private async Task FlushPendingChangesAsync()
    {
        bool hadPendingTitle = CancelTitleDebounce();
        var noteToFlush = activeNote;
        if (noteToFlush == null || !CanModifyNote(noteToFlush) || noteToFlush.IsDeleted)
        {
            return;
        }

        bool hasChanges = hadPendingTitle;

        if (isJsInitialized)
        {
            try
            {
                var latestHtml = await JS.InvokeAsync<string?>("notesEditor.consumeContent", noteToFlush.Id.ToString());
                if (latestHtml != null)
                {
                    var cleanLatest = NoteService.StripHeavyDataUris(latestHtml);
                    var cleanCurrent = NoteService.StripHeavyDataUris(noteToFlush.Content);
                    if (!string.Equals(cleanLatest, cleanCurrent, StringComparison.Ordinal))
                    {
                        noteToFlush.Content = cleanLatest;
                        hasChanges = true;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Notes] FlushPendingChangesAsync JS consumeContent error: {ex.Message}");
            }
        }

        if (hasChanges)
        {
            var freshNote = NoteService.GetAllNotes().FirstOrDefault(n => n.Id == noteToFlush.Id);
            if (freshNote?.Attachments != null && freshNote.Attachments.Count > noteToFlush.Attachments.Count)
            {
                noteToFlush.Attachments = freshNote.Attachments;
            }

            await NoteService.SaveNoteAsync(noteToFlush);
            SyncNoteIfCloudEnabled(noteToFlush);
        }
    }

    private async Task<string> PrepareContentForEditorAsync(Note note)
    {
        if (string.IsNullOrWhiteSpace(note.Content)) return "";

        // Lazy-loading załączników z chmury na żądanie (gdy nie ma ich jeszcze lokalnie na dysku)
        if (note.Attachments != null && note.Attachments.Any(a => string.IsNullOrEmpty(a.LocalPath) || !File.Exists(a.LocalPath)))
        {
            await NoteService.EnsureNoteAttachmentsLoadedFromCloudAsync(note, FirebaseService, FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber), AppState.GroupCode);
        }

        if (!note.Content.Contains("data-attachment-id", StringComparison.OrdinalIgnoreCase)) return note.Content;

        var html = note.Content;
        var attachmentsDir = NoteService.GetAttachmentsDirectory();

        // Krok 1: Wykryj wszystkie atrybuty data-attachment-id obecne w treści HTML
        var regex = new Regex(@"data-attachment-id=[""']([a-zA-Z0-9_\-]+)[""']", RegexOptions.IgnoreCase);
        var matches = regex.Matches(html);

        var noteAttachments = note.Attachments ?? new List<NoteAttachment>();
        bool noteModified = false;

        foreach (Match match in matches)
        {
            var attId = match.Groups[1].Value;
            if (!IsSafeAttachmentId(attId)) continue;

            // Szukaj załącznika na liście notatki
            var att = noteAttachments.FirstOrDefault(a => string.Equals(a.Id, attId, StringComparison.OrdinalIgnoreCase));

            // Self-healing: jedynie dokładny prefiks {note.Id}_{attId}.* dla własnych notatek
            if (att == null)
            {
                var candidate = FindExactLocalAttachmentFile(note, attId);
                if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate))
                {
                    var thumbPath = Path.Combine(attachmentsDir, $"{note.Id}_{attId}_thumb.jpg");
                    att = new NoteAttachment
                    {
                        Id = attId,
                        FileName = Path.GetFileName(candidate),
                        ContentType = candidate.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg",
                        LocalPath = candidate,
                        ThumbnailPath = NoteService.IsPathInsideAttachmentsDirectory(thumbPath) && File.Exists(thumbPath) ? thumbPath : candidate,
                        SizeBytes = new FileInfo(candidate).Length,
                        UploadedAt = File.GetCreationTimeUtc(candidate)
                    };

                    noteAttachments.Add(att);
                    noteModified = true;
                }
            }

            // Pobierz Data URI dla tego obrazu
            string uri = "";
            if (att != null)
            {
                if (_thumbnailCache.TryGetValue(att.Id, out var cached) && !string.IsNullOrEmpty(cached))
                {
                    uri = cached;
                }
                else
                {
                    string? path = null;
                    if (NoteService.IsPathInsideAttachmentsDirectory(att.ThumbnailPath) && File.Exists(att.ThumbnailPath))
                    {
                        path = att.ThumbnailPath;
                    }
                    else if (NoteService.IsPathInsideAttachmentsDirectory(att.LocalPath) && File.Exists(att.LocalPath))
                    {
                        path = att.LocalPath;
                    }

                    // Fallback wyłącznie przez dokładne dopasowanie nazwy pliku (bez wildcardu) dla własnych notatek
                    if (string.IsNullOrEmpty(path))
                    {
                        path = FindExactLocalAttachmentFile(note, attId);
                    }

                    if (!string.IsNullOrEmpty(path) && NoteService.IsPathInsideAttachmentsDirectory(path) && File.Exists(path))
                    {
                        uri = await NoteService.GetAttachmentDataUriAsync(path, att.ContentType);
                        if (!string.IsNullOrEmpty(uri))
                        {
                            _thumbnailCache[att.Id] = uri;
                        }
                    }
                }
            }

            if (!string.IsNullOrEmpty(uri))
            {
                var escapedId = Regex.Escape(attId);
                var pattern = $@"<img([^>]*\bdata-attachment-id=[""']{escapedId}[""'][^>]*)>";
                html = Regex.Replace(html, pattern, m =>
                {
                    var tag = m.Value;
                    if (!tag.Contains("src=", StringComparison.OrdinalIgnoreCase))
                    {
                        return tag.Insert(4, $" src=\"{uri}\"");
                    }
                    return Regex.Replace(tag, @"src=""[^""]*""", $"src=\"{uri}\"");
                }, RegexOptions.IgnoreCase);
            }
        }

        if (noteModified)
        {
            note.Attachments = noteAttachments;
            await NoteService.SaveNoteAsync(note);
        }

        return html;
    }

    [JSInvokable]
    public async Task OnEditorContentChanged(string noteId, string htmlContent)
    {
        if (activeNote != null && activeNote.Id.ToString() == noteId)
        {
            if (!CanModifyNote(activeNote) || activeNote.IsDeleted) return;
            activeNote.Content = htmlContent;

            // Zabezpieczenie: jeśli w serwisie są nowsze załączniki, nie nadpisuj ich przestarzałą listą
            var freshNote = NoteService.GetAllNotes().FirstOrDefault(n => n.Id == activeNote.Id);
            if (freshNote?.Attachments != null && freshNote.Attachments.Count > activeNote.Attachments.Count)
            {
                activeNote.Attachments = freshNote.Attachments;
            }

            await NoteService.SaveNoteAsync(activeNote);
            SyncNoteIfCloudEnabled(activeNote);
        }
        else if (Guid.TryParse(noteId, out var parsedId))
        {
            var note = NoteService.GetAllNotes().FirstOrDefault(n => n.Id == parsedId);
            if (note != null && CanModifyNote(note) && !note.IsDeleted)
            {
                note.Content = htmlContent;
                await NoteService.SaveNoteAsync(note);
                SyncNoteIfCloudEnabled(note);
            }
        }
    }

    [JSInvokable]
    public async Task OnClipboardImagePasted(string dataUriOrBase64, string contentType, string fileName)
    {
        if (activeNote == null || !CanModifyNote(activeNote) || activeNote.IsDeleted) return;
        try
        {
            var base64 = dataUriOrBase64;
            if (base64.Contains(",")) base64 = base64.Substring(base64.IndexOf(",") + 1);
            var bytes = Convert.FromBase64String(base64);

            string? dataUri = null;
            string? attachmentId = null;

            await Task.Run(async () =>
            {
                using var ms = new MemoryStream(bytes);
                var savedAtt = await NoteService.AddAttachmentAsync(activeNote.Id, ms, fileName, contentType);
                if (savedAtt != null && !string.IsNullOrEmpty(savedAtt.LocalPath))
                {
                    attachmentId = savedAtt.Id;
                    dataUri = await NoteService.GetAttachmentDataUriAsync(savedAtt.LocalPath, savedAtt.ContentType);
                    lock (activeNote)
                    {
                        var attList = activeNote.Attachments;
                        if (!attList.Any(a => a.Id == savedAtt.Id))
                        {
                            attList.Add(savedAtt);
                            activeNote.Attachments = attList;
                        }
                    }
                }
            });

            if (!string.IsNullOrEmpty(dataUri) && !string.IsNullOrEmpty(attachmentId))
            {
                await JS.InvokeVoidAsync("notesEditor.insertInlineImage", attachmentId, dataUri, fileName);
            }
            SyncNoteIfCloudEnabled(activeNote);
            await LoadThumbnailsForActiveNoteAsync();
            StateHasChanged();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] OnClipboardImagePasted error: {ex.Message}");
        }
    }

    [JSInvokable]
    public async Task TriggerRemoteCameraShortcut()
    {
        await InvokeAsync(StartRemoteCameraSessionAsync);
    }

    private async Task ExecFormat(string cmd, string? val = null)
    {
        try
        {
            await JS.InvokeVoidAsync("notesEditor.exec", cmd, val);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] ExecFormat error: {ex.Message}");
        }
    }

    private async Task SetHeading(string tag)
    {
        try
        {
            await JS.InvokeVoidAsync("notesEditor.setHeading", tag);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] SetHeading error: {ex.Message}");
        }
    }

    private async Task InsertChecklist()
    {
        try
        {
            await JS.InvokeVoidAsync("notesEditor.insertChecklist");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] InsertChecklist error: {ex.Message}");
        }
    }

    private async Task InsertCodeBlock(string lang)
    {
        try
        {
            await JS.InvokeVoidAsync("notesEditor.insertCodeBlock", lang);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] InsertCodeBlock error: {ex.Message}");
        }
    }

    private static bool IsSafeAttachmentId(string? id)
    {
        return !string.IsNullOrWhiteSpace(id) &&
               id.Length >= 16 &&
               id.Length <= 80 &&
               id.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_');
    }

    private static bool IsAllowedInlineImageDataUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return false;
        return Regex.IsMatch(
            uri.Trim(),
            @"^data:image\/(jpeg|png|webp|gif);base64,[A-Za-z0-9+/=\s]+$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
        );
    }

    private bool IsSharedNoteByOtherAuthor(Note? note)
    {
        if (note == null || note.SharingMode != NoteSharingMode.SharedWithAll) return false;

        var currentAlbum = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
        if (!string.IsNullOrWhiteSpace(note.AuthorAlbum) && !string.IsNullOrWhiteSpace(currentAlbum))
        {
            return !string.Equals(note.AuthorAlbum.Trim(), currentAlbum.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(note.Author))
        {
            if (string.Equals(note.Author.Trim(), "Ja", StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrWhiteSpace(AppState.UserName) &&
                string.Equals(note.Author.Trim(), AppState.UserName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private string? FindExactLocalAttachmentFile(Note? note, string? attId)
    {
        if (note == null || IsSharedNoteByOtherAuthor(note) || !IsSafeAttachmentId(attId))
        {
            return null;
        }

        var attachmentsDir = NoteService.GetAttachmentsDirectory();
        if (!Directory.Exists(attachmentsDir)) return null;

        var candidateFiles = Directory.GetFiles(attachmentsDir, $"{note.Id}_{attId}.*");
        return candidateFiles.FirstOrDefault(f =>
            !f.EndsWith("_thumb.jpg", StringComparison.OrdinalIgnoreCase) &&
            NoteService.IsPathInsideAttachmentsDirectory(f) &&
            NoteService.IsAllowedAttachmentExtension(f));
    }

    [JSInvokable]
    public async Task OnInlineImageClicked(string? attachmentId, string? imageSrc)
    {
        try
        {
            NoteAttachment? matchedAtt = null;
            if (!string.IsNullOrEmpty(attachmentId) && activeNote?.Attachments != null)
            {
                matchedAtt = activeNote.Attachments.FirstOrDefault(a => a.Id == attachmentId);
            }

            if (matchedAtt == null && activeNote?.Attachments != null && !string.IsNullOrEmpty(imageSrc))
            {
                matchedAtt = activeNote.Attachments.FirstOrDefault(a =>
                    (!string.IsNullOrEmpty(a.LocalPath) && imageSrc.Contains(Path.GetFileName(a.LocalPath), StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(a.FileName) && imageSrc.Contains(a.FileName, StringComparison.OrdinalIgnoreCase))
                );
            }

            // Self-healing: przeszukaj dysk wyłącznie dla własnej notatki po pełnym wzorcu {note.Id}_{attId}.*
            if (matchedAtt == null)
            {
                var candidate = FindExactLocalAttachmentFile(activeNote, attachmentId);
                if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate))
                {
                    var thumbPath = Path.Combine(NoteService.GetAttachmentsDirectory(), $"{activeNote!.Id}_{attachmentId}_thumb.jpg");
                    matchedAtt = new NoteAttachment
                    {
                        Id = attachmentId!,
                        FileName = Path.GetFileName(candidate),
                        ContentType = candidate.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg",
                        LocalPath = candidate,
                        ThumbnailPath = NoteService.IsPathInsideAttachmentsDirectory(thumbPath) && File.Exists(thumbPath) ? thumbPath : candidate,
                        SizeBytes = new FileInfo(candidate).Length,
                        UploadedAt = File.GetCreationTimeUtc(candidate)
                    };
                    var list = activeNote.Attachments;
                    list.Add(matchedAtt);
                    activeNote.Attachments = list;
                    _ = NoteService.SaveNoteAsync(activeNote);
                }
            }

            if (matchedAtt != null)
            {
                await OnAttachmentClick(matchedAtt, imageSrc);
                return;
            }

            // Dopuszczaj wyłącznie bezpieczne inline Data URI obrazów (blokuj http:// i https://)
            var finalSrc = imageSrc;
            if (!IsAllowedInlineImageDataUri(finalSrc))
            {
                return;
            }

            lightboxImageUri = finalSrc!;

            var tempFilePath = await SaveDataUriToTempFileAsync(finalSrc!, "zdjecie_notatki.jpg");

            activeLightboxAttachment = new NoteAttachment
            {
                Id = IsSafeAttachmentId(attachmentId) ? attachmentId! : Guid.NewGuid().ToString("N"),
                FileName = "Zdjęcie tablicy",
                ContentType = "image/jpeg",
                LocalPath = tempFilePath,
                SizeBytes = !string.IsNullOrEmpty(tempFilePath) && File.Exists(tempFilePath) ? new FileInfo(tempFilePath).Length : 0
            };

            await InvokeAsync(StateHasChanged);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] OnInlineImageClicked error: {ex.Message}");
        }
    }
}
