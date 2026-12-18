using Microsoft.JSInterop;
using Portal_Studenta.Models;
using Portal_Studenta.Services;

namespace Portal_Studenta.Components.Pages;

public partial class Notes
{
    private async Task ExportActiveNoteToPdfAsync()
    {
        if (activeNote == null || isExportingPdf) return;
        isExportingPdf = true;
        StateHasChanged();

        try
        {
            if (CanModifyNote(activeNote) && !activeNote.IsDeleted)
            {
                try
                {
                    var currentContent = await JS.InvokeAsync<string>("notesEditor.getCleanContent");
                    if (!string.IsNullOrEmpty(currentContent))
                    {
                        activeNote.Content = currentContent;
                        await NoteService.SaveNoteAsync(activeNote);
                    }
                }
                catch (Exception jsEx)
                {
                    Console.WriteLine($"[Notes] Could not sync latest editor HTML before PDF export: {jsEx.Message}");
                }
            }

            await NoteService.EnsureNoteAttachmentsLoadedFromCloudAsync(activeNote, FirebaseService, FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber), AppState.GroupCode);
            var pdfPath = await PdfExportService.ExportAndOpenPdfAsync(activeNote, NoteService);
            if (string.IsNullOrEmpty(pdfPath))
            {
                Console.WriteLine("[Notes] PDF export returned null or failed.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] ExportActiveNoteToPdfAsync error: {ex.Message}");
        }
        finally
        {
            isExportingPdf = false;
            StateHasChanged();
        }
    }

    private async Task ExportSubjectScriptPdfAsync()
    {
        var notesToExport = FilteredNotes.ToList();
        if (notesToExport.Count == 0 || isExportingSubjectPdf) return;
        isExportingSubjectPdf = true;
        StateHasChanged();

        try
        {
            var alb = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
            var grp = AppState.GroupCode;
            foreach (var n in notesToExport)
            {
                await NoteService.EnsureNoteAttachmentsLoadedFromCloudAsync(n, FirebaseService, alb, grp);
            }

            var folderTitle = selectedFolder?.Subject ?? selectedFolder?.Name ?? "Skrypt Akademicki";
            await PdfExportService.ExportSubjectNotesToPdfAsync(folderTitle, notesToExport, NoteService);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] ExportSubjectScriptPdfAsync error: {ex.Message}");
        }
        finally
        {
            isExportingSubjectPdf = false;
            StateHasChanged();
        }
    }

    // ==============================================================================
    // OBSŁUGA ZAŁĄCZNIKÓW I LIGHTBOX
    // ==============================================================================

    private async Task LoadThumbnailAsync(NoteAttachment att)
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

        if (!string.IsNullOrEmpty(path))
        {
            var uri = await NoteService.GetAttachmentDataUriAsync(path, att.ContentType);
            if (!string.IsNullOrEmpty(uri))
            {
                _thumbnailCache[att.Id] = uri;
                await InvokeAsync(StateHasChanged);
            }
        }
    }

    private async Task LoadThumbnailsForActiveNoteAsync()
    {
        if (activeNote?.Attachments == null) return;
        foreach (var att in activeNote.Attachments)
        {
            if (!_thumbnailCache.ContainsKey(att.Id))
            {
                await LoadThumbnailAsync(att);
            }
        }
    }

    private static async Task<FileResult?> PickSinglePhotoAsync()
    {
        var photos = await MediaPicker.Default.PickPhotosAsync();
        return photos?.FirstOrDefault();
    }

    private async Task CaptureWhiteboardPhotoAsync()
    {
        if (activeNote == null || !CanModifyNote(activeNote) || activeNote.IsDeleted) return;
        try
        {
            // Na komputerze (Mac Catalyst, Desktop, Windows) uruchamiamy bezpośredni podgląd kamery / kamery internetowej (Webcam)
            if (DeviceInfo.Current.Platform == DevicePlatform.MacCatalyst || DeviceInfo.Current.Idiom == DeviceIdiom.Desktop || DeviceInfo.Current.Platform == DevicePlatform.WinUI)
            {
                showDesktopCameraModal = true;
                isWebcamInitializing = true;
                webcamError = false;
                StateHasChanged();

                _ = Task.Run(async () =>
                {
                    await Task.Delay(200);
                    try
                    {
                        bool cameraPermissionOk = true;
                        try
                        {
                            var camStatus = await MainThread.InvokeOnMainThreadAsync(async () =>
                            {
                                var current = await Permissions.CheckStatusAsync<Permissions.Camera>();
                                if (current != PermissionStatus.Granted)
                                {
                                    current = await Permissions.RequestAsync<Permissions.Camera>();
                                }
                                return current;
                            });
                            cameraPermissionOk = camStatus == PermissionStatus.Granted || camStatus == PermissionStatus.Limited;
                        }
                        catch (FeatureNotSupportedException)
                        {
                        }
                        catch (NotImplementedException)
                        {
                        }

                        bool ok = cameraPermissionOk && await JS.InvokeAsync<bool>("window.notesEditor.startWebcamPreview", "notes-webcam-video");
                        await InvokeAsync(() =>
                        {
                            isWebcamInitializing = false;
                            webcamError = !ok;
                            StateHasChanged();
                        });
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[Notes] Webcam init error: {ex.Message}");
                        await InvokeAsync(() =>
                        {
                            isWebcamInitializing = false;
                            webcamError = true;
                            StateHasChanged();
                        });
                    }
                });
                return;
            }

            // Mobile platforms (iOS / Android) — muszą być wywołane na MainThread dla UIKit
            FileResult? photo = await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                var status = await Permissions.CheckStatusAsync<Permissions.Camera>();
                if (status != PermissionStatus.Granted)
                {
                    status = await Permissions.RequestAsync<Permissions.Camera>();
                }

                if (status == PermissionStatus.Granted && MediaPicker.Default.IsCaptureSupported)
                {
                    return await MediaPicker.Default.CapturePhotoAsync();
                }

                if (status != PermissionStatus.Granted)
                {
                    bool openSettings = false;
                    if (Application.Current?.Windows.FirstOrDefault()?.Page != null)
                    {
                        openSettings = await Application.Current.Windows[0].Page!.DisplayAlertAsync(
                            CurrentLang == "en-US" ? "Camera Access Required" : "Dostęp do aparatu",
                            CurrentLang == "en-US"
                                ? "UniAvio needs camera access to take whiteboard photos. Please enable Camera for UniAvio in system Settings."
                                : "UniAvio potrzebuje dostępu do aparatu, aby robić zdjęcia tablicy. Włącz aparat dla UniAvio w ustawieniach systemu.",
                            CurrentLang == "en-US" ? "Open Settings" : "Otwórz Ustawienia",
                            CurrentLang == "en-US" ? "Use Gallery" : "Użyj galerii"
                        );
                    }

                    if (openSettings)
                    {
                        AppInfo.Current.ShowSettingsUI();
                        return null;
                    }

                    return await PickSinglePhotoAsync();
                }

                return await PickSinglePhotoAsync();
            });

            if (photo != null)
            {
                byte[] photoBytes;
                using (var rawStream = await MainThread.InvokeOnMainThreadAsync(async () => await photo.OpenReadAsync()))
                using (var ms = new MemoryStream())
                {
                    await rawStream.CopyToAsync(ms);
                    photoBytes = ms.ToArray();
                }
                await InsertPhotoBytesIntoActiveNoteAsync(photoBytes, photo.FileName, photo.ContentType);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or TaskCanceledException)
        {
            Console.WriteLine("[Notes] Photo picking cancelled by user.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] CaptureWhiteboardPhoto error: {ex.Message}");
        }
    }

    private async Task CaptureDesktopWebcamPhotoAsync()
    {
        if (activeNote == null) return;
        try
        {
            var dataUri = await JS.InvokeAsync<string>("window.notesEditor.captureWebcamFrame", "notes-webcam-video");
            showDesktopCameraModal = false;
            StateHasChanged();

            if (!string.IsNullOrEmpty(dataUri))
            {
                var base64Part = dataUri;
                var commaIdx = dataUri.IndexOf(',');
                if (commaIdx >= 0) base64Part = dataUri.Substring(commaIdx + 1);

                byte[] photoBytes = Convert.FromBase64String(base64Part);
                var fileName = $"zdjecie_kam_{DateTime.Now:yyyyMMdd_HHmmss}.jpg";
                await InsertPhotoBytesIntoActiveNoteAsync(photoBytes, fileName, "image/jpeg");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] CaptureDesktopWebcamPhoto error: {ex.Message}");
            showDesktopCameraModal = false;
            StateHasChanged();
        }
    }

    private async Task PickWhiteboardPhotoFromDesktopDialogAsync()
    {
        CloseDesktopCameraModal();
        try
        {
            var photo = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = CurrentLang == "en-US" ? "Select whiteboard photo" : "Wybierz zdjęcie tablicy",
                FileTypes = FilePickerFileType.Images
            });
            if (photo != null)
            {
                byte[] bytes;
                using (var s = await photo.OpenReadAsync())
                using (var ms = new MemoryStream())
                {
                    await s.CopyToAsync(ms);
                    bytes = ms.ToArray();
                }
                await InsertPhotoBytesIntoActiveNoteAsync(bytes, photo.FileName, photo.ContentType);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] Desktop photo filepicker error: {ex.Message}");
        }
    }

    private void CloseDesktopCameraModal()
    {
        showDesktopCameraModal = false;
        isWebcamInitializing = false;
        webcamError = false;
        _ = JS.InvokeVoidAsync("window.notesEditor.stopWebcamPreview", "notes-webcam-video");
        StateHasChanged();
    }

    private async Task InsertPhotoBytesIntoActiveNoteAsync(byte[] photoBytes, string fileName, string contentType)
    {
        if (activeNote == null || photoBytes.Length == 0) return;

        var safeFileName = string.IsNullOrWhiteSpace(fileName)
            ? $"zdjecie_{DateTime.Now:yyyyMMdd_HHmmss}.jpg"
            : fileName.Trim();
        var rawExt = (Path.GetExtension(safeFileName) ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(rawExt) || rawExt == ".heic" || rawExt == ".heif")
        {
            safeFileName = Path.ChangeExtension(safeFileName, ".jpg");
        }

        var safeContentType = string.IsNullOrWhiteSpace(contentType) ||
                              contentType.Contains("heic", StringComparison.OrdinalIgnoreCase) ||
                              contentType.Contains("heif", StringComparison.OrdinalIgnoreCase)
            ? "image/jpeg"
            : contentType;

        string? dataUri = null;
        string? attachmentId = null;

        await Task.Run(async () =>
        {
            using var stream = new MemoryStream(photoBytes);
            var savedAtt = await NoteService.AddAttachmentAsync(activeNote.Id, stream, safeFileName, safeContentType);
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

        await InvokeAsync(async () =>
        {
            if (activeNote == null) return;

            if (!string.IsNullOrEmpty(dataUri) && !string.IsNullOrEmpty(attachmentId))
            {
                bool inserted = false;
                try
                {
                    if (!isJsInitialized && dotNetHelper != null)
                    {
                        await JS.InvokeVoidAsync("notesEditor.init", editorElementRef, dotNetHelper, activeNote.Id.ToString());
                        isJsInitialized = true;
                    }

                    inserted = await JS.InvokeAsync<bool>("notesEditor.insertInlineImage", attachmentId, dataUri, safeFileName);
                }
                catch (Exception jsEx)
                {
                    Console.WriteLine($"[Notes] insertInlineImage JS fallback: {jsEx.Message}");
                    inserted = false;
                }

                if (!inserted)
                {
                    var encodedAlt = System.Net.WebUtility.HtmlEncode(safeFileName);
                    activeNote.Content = (activeNote.Content ?? string.Empty) +
                                         $"<p><img data-attachment-id=\"{attachmentId}\" class=\"note-inline-image\" alt=\"{encodedAlt}\" /></p><p><br></p>";
                    await NoteService.SaveNoteAsync(activeNote);
                    lastLoadedNoteId = null;
                }
            }

            SyncNoteIfCloudEnabled(activeNote);
            await LoadThumbnailsForActiveNoteAsync();
            StateHasChanged();
        });
    }

    private async Task PickWhiteboardPhotoAsync()
    {
        if (activeNote == null || !CanModifyNote(activeNote) || activeNote.IsDeleted) return;
        try
        {
            FileResult? photo = null;
            if (DeviceInfo.Current.Platform == DevicePlatform.MacCatalyst || DeviceInfo.Current.Idiom == DeviceIdiom.Desktop)
            {
                photo = await FilePicker.Default.PickAsync(new PickOptions
                {
                    PickerTitle = CurrentLang == "en-US" ? "Select photo from gallery" : "Wybierz zdjęcie z galerii",
                    FileTypes = FilePickerFileType.Images
                });
            }
            else
            {
                photo = await MainThread.InvokeOnMainThreadAsync(async () =>
                {
                    return await PickSinglePhotoAsync();
                });
            }

            if (photo != null)
            {
                byte[] photoBytes;
                using (var rawStream = await MainThread.InvokeOnMainThreadAsync(async () => await photo.OpenReadAsync()))
                using (var ms = new MemoryStream())
                {
                    await rawStream.CopyToAsync(ms);
                    photoBytes = ms.ToArray();
                }
                await InsertPhotoBytesIntoActiveNoteAsync(photoBytes, photo.FileName, photo.ContentType);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or TaskCanceledException)
        {
            // Cancelled cleanly
            Console.WriteLine("[Notes] Photo gallery picking cancelled by user.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] PickWhiteboardPhoto error: {ex.Message}");
        }
    }

    private async Task PickDocumentAsync()
    {
        if (activeNote == null || !CanModifyNote(activeNote) || activeNote.IsDeleted) return;
        try
        {
            var result = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = CurrentLang == "en-US" ? "Select PDF file" : "Wybierz plik PDF do notatki",
                FileTypes = FilePickerFileType.Pdf
            });
            if (result != null)
            {
                using var stream = await result.OpenReadAsync();
                var addedAtt = await NoteService.AddAttachmentAsync(activeNote.Id, stream, result.FileName, result.ContentType ?? "application/pdf");
                if (addedAtt != null && addedAtt.SizeBytes > NoteService.MaxCloudAttachmentBytes)
                {
                    Layout?.ShowToast(
                        CurrentLang == "en-US"
                            ? "PDF attached locally. Files over 4 MB are not synced to the cloud."
                            : "Dodano PDF lokalnie. Pliki powyżej 4 MB nie są synchronizowane z chmurą.",
                        Portal_Studenta.Components.Layout.MainLayout.ToastType.Warning);
                }
                SyncNoteIfCloudEnabled(activeNote);
                await LoadThumbnailsForActiveNoteAsync();
                await InvokeAsync(StateHasChanged);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or TaskCanceledException)
        {
            // Cancelled cleanly
            Console.WriteLine("[Notes] Document picking cancelled by user.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] PickDocument error: {ex.Message}");
        }
    }

    private async Task OnAttachmentClick(NoteAttachment att, string? fallbackSrc = null)
    {
        try
        {
            var isImg = att.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
                        att.FileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                        att.FileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                        att.FileName.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                        att.FileName.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ||
                        att.FileName.EndsWith(".heic", StringComparison.OrdinalIgnoreCase);

            if (isImg)
            {
                activeLightboxAttachment = att;
                lightboxImageUri = "";
                await InvokeAsync(StateHasChanged);

                string uri = "";
                if (NoteService.IsPathInsideAttachmentsDirectory(att.LocalPath) && File.Exists(att.LocalPath))
                {
                    uri = await NoteService.GetAttachmentDataUriAsync(att.LocalPath, att.ContentType);
                }

                if (string.IsNullOrEmpty(uri))
                {
                    var candidate = FindExactLocalAttachmentFile(activeNote, att.Id);
                    if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate))
                    {
                        att.LocalPath = candidate;
                        uri = await NoteService.GetAttachmentDataUriAsync(candidate, att.ContentType);
                    }
                }

                if (string.IsNullOrEmpty(uri))
                {
                    if (NoteService.IsPathInsideAttachmentsDirectory(att.ThumbnailPath) && File.Exists(att.ThumbnailPath))
                    {
                        uri = await NoteService.GetAttachmentDataUriAsync(att.ThumbnailPath, "image/jpeg");
                    }
                    else if (_thumbnailCache.TryGetValue(att.Id, out var cachedUri) && !string.IsNullOrEmpty(cachedUri))
                    {
                        uri = cachedUri;
                    }
                    else if (IsAllowedInlineImageDataUri(fallbackSrc))
                    {
                        uri = fallbackSrc!;
                    }
                }

                // Jeśli plik lokalny z jakiegoś powodu nie istniał, a mamy bezpieczne dane obrazu, przywróć go na dysk
                if ((!NoteService.IsPathInsideAttachmentsDirectory(att.LocalPath) || !File.Exists(att.LocalPath)) &&
                    IsAllowedInlineImageDataUri(uri))
                {
                    try
                    {
                        var restoredPath = await SaveDataUriToTempFileAsync(uri, att.FileName);
                        if (NoteService.IsPathInsideAttachmentsDirectory(restoredPath) && File.Exists(restoredPath))
                        {
                            att.LocalPath = restoredPath;
                        }
                    }
                    catch { }
                }

                lightboxImageUri = uri;
                await InvokeAsync(StateHasChanged);
            }
            else
            {
                await OpenAttachmentInSystem(att);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] OnAttachmentClick error: {ex.Message}");
        }
    }

    private async Task CloseLightbox()
    {
        activeLightboxAttachment = null;
        lightboxImageUri = "";
        await InvokeAsync(StateHasChanged);
    }

    private static async Task<string> SaveDataUriToTempFileAsync(string dataUri, string? suggestedFileName)
    {
        if (!IsAllowedInlineImageDataUri(dataUri))
        {
            return "";
        }

        try
        {
            var commaIdx = dataUri.IndexOf(',');
            if (commaIdx < 0) return "";

            var header = dataUri.Substring(0, commaIdx);
            var base64 = dataUri.Substring(commaIdx + 1);
            var bytes = Convert.FromBase64String(base64);

            var ext = ".jpg";
            if (header.Contains("image/png", StringComparison.OrdinalIgnoreCase)) ext = ".png";
            else if (header.Contains("image/webp", StringComparison.OrdinalIgnoreCase)) ext = ".webp";
            else if (header.Contains("image/gif", StringComparison.OrdinalIgnoreCase)) ext = ".gif";

            var rawBaseName = !string.IsNullOrWhiteSpace(suggestedFileName)
                ? Path.GetFileNameWithoutExtension(suggestedFileName)
                : "";
            var safeBaseName = new string(rawBaseName.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').Take(60).ToArray());
            if (string.IsNullOrWhiteSpace(safeBaseName))
            {
                safeBaseName = $"zdjecie_{DateTime.Now:yyyyMMdd_HHmmss}";
            }

            var attachmentsDir = NoteService.GetAttachmentsDirectory();
            var targetPath = Path.Combine(attachmentsDir, $"{safeBaseName}_{Guid.NewGuid():N}{ext}");
            if (!NoteService.IsPathInsideAttachmentsDirectory(targetPath))
            {
                return "";
            }

            await File.WriteAllBytesAsync(targetPath, bytes);
            return targetPath;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] SaveDataUriToTempFileAsync error: {ex.Message}");
            return "";
        }
    }

    private async Task OpenAttachmentInSystem(NoteAttachment? att)
    {
        if (att == null) return;

        try
        {
            var filePath = att.LocalPath;

            // Jeśli ścieżka lokalna jest poza katalogiem załączników lub nie istnieje, spróbuj bezpiecznie odtworzyć z inline Data URI
            if (!NoteService.IsPathInsideAttachmentsDirectory(filePath) || !File.Exists(filePath))
            {
                filePath = "";
                if (IsAllowedInlineImageDataUri(lightboxImageUri))
                {
                    filePath = await SaveDataUriToTempFileAsync(lightboxImageUri, att.FileName);
                    if (NoteService.IsPathInsideAttachmentsDirectory(filePath) && File.Exists(filePath))
                    {
                        att.LocalPath = filePath;
                    }
                }
            }

            if (!NoteService.IsPathInsideAttachmentsDirectory(filePath) ||
                !NoteService.IsAllowedAttachmentExtension(filePath) ||
                !File.Exists(filePath))
            {
                Console.WriteLine("[Notes] OpenAttachmentInSystem: Plik załącznika nie istnieje lub ma niedozwoloną ścieżkę/rozszerzenie.");
                return;
            }

            var mimeType = !string.IsNullOrEmpty(att.ContentType) ? att.ContentType : "image/jpeg";
            var fileName = !string.IsNullOrWhiteSpace(att.FileName) ? att.FileName : Path.GetFileName(filePath);

            bool opened = false;

            // Krok 1: Launcher MAUI (OpenFileRequest)
            try
            {
                opened = await Launcher.Default.OpenAsync(new OpenFileRequest
                {
                    Title = fileName,
                    File = new ReadOnlyFile(filePath, mimeType)
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Notes] Launcher.OpenAsync(OpenFileRequest) failed: {ex.Message}");
            }

            // Krok 2: Launcher MAUI (file:// URI)
            if (!opened)
            {
                try
                {
                    opened = await Launcher.Default.OpenAsync(new Uri($"file://{filePath}"));
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Notes] Launcher.OpenAsync(Uri) failed: {ex.Message}");
                }
            }

#if MACCATALYST
            // Krok 3: Natywne wywołanie /usr/bin/open na macOS (Podgląd / Preview) z ArgumentList (ochrona przed Argument Injection)
            if (!opened)
            {
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "/usr/bin/open",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    psi.ArgumentList.Add(filePath);
                    using var proc = System.Diagnostics.Process.Start(psi);
                    opened = proc != null;
                }
                catch (Exception pEx)
                {
                    Console.WriteLine($"[Notes] Process.Start /usr/bin/open failed: {pEx.Message}");
                }
            }
#elif WINDOWS
            // Krok 3: Natywne otwarcie pliku w domyślnym programie systemu Windows (Zdjęcia / Edge / Czytnik PDF)
            if (!opened)
            {
                try
                {
                    using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = filePath,
                        UseShellExecute = true
                    });
                    opened = true;
                }
                catch (Exception pEx)
                {
                    Console.WriteLine($"[Notes] Process.Start Windows shell failed: {pEx.Message}");
                }
            }
#endif

            // Krok 4: Arkusz udostępniania systemowego (Share Sheet / Photos / Files)
            if (!opened)
            {
                try
                {
                    await Share.Default.RequestAsync(new ShareFileRequest
                    {
                        Title = fileName,
                        File = new ShareFile(filePath, mimeType)
                    });
                    opened = true;
                }
                catch (Exception shareEx)
                {
                    Console.WriteLine($"[Notes] Share.RequestAsync failed: {shareEx.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] OpenAttachmentInSystem error: {ex.Message}");
        }
    }

    private async Task DeleteAttachment(NoteAttachment att)
    {
        if (activeNote != null && CanModifyNote(activeNote) && !activeNote.IsDeleted)
        {
            await NoteService.DeleteAttachmentAsync(activeNote.Id, att.Id);
            _thumbnailCache.TryRemove(att.Id, out _);
            SyncNoteIfCloudEnabled(activeNote);
            await InvokeAsync(StateHasChanged);
        }
    }
}
