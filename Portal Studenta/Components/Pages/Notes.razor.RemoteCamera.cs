using Microsoft.JSInterop;
using Portal_Studenta.Services;

namespace Portal_Studenta.Components.Pages;

public partial class Notes
{
    // ==============================================================================
    // APARAT ZDALNY (CROSS-DEVICE CAMERA & WI-FI DIRECT)
    // ==============================================================================

    private LocalNetworkCameraServer? wifiServer;
    private string remoteTargetNoteTitle = "";
    private string remoteTargetLocalEndpoint = "";
    private string remoteTargetAuthToken = "";
    private bool isCameraPermissionDenied = false;

    private async Task InitLocalCameraServerAsync()
    {
        if (!IsDesktop || wifiServer != null) return;
        try
        {
            wifiServer = new LocalNetworkCameraServer();
            wifiServer.OnPhotoReceived += HandlePhotoReceivedFromPhoneAsync;
            var started = await wifiServer.StartAsync();
            if (started)
            {
                await BroadcastCameraStateAsync();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] InitLocalCameraServer error: {ex.Message}");
        }
    }

    private async Task BroadcastCameraStateAsync()
    {
        if (!IsDesktop) return;
        try
        {
            var album = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
            var noteId = activeNote?.Id.ToString() ?? "";
            var noteTitle = activeNote?.Title ?? "Nowa notatka";
            var endpoint = wifiServer?.EndpointUrl;
            var authToken = wifiServer?.AuthToken;

            if (wifiServer != null)
            {
                wifiServer.IsAcceptingPhotos = showRemoteCameraModal;
            }

            if (showRemoteCameraModal)
            {
                await FirebaseService.SetPermanentRemoteCameraReadyAsync(album, noteId, noteTitle, endpoint, authToken);
            }
            else
            {
                await FirebaseService.SetPermanentRemoteCameraStandbyAsync(album, noteId, noteTitle, endpoint, authToken);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] BroadcastCameraState error: {ex.Message}");
        }
    }

    private async Task HandlePhotoReceivedFromPhoneAsync(byte[] bytes, string contentType)
    {
        try
        {
            if (activeNote == null || !CanModifyNote(activeNote) || activeNote.IsDeleted)
            {
                Console.WriteLine("[Notes] Odrzucono zdalne zdjęcie: brak modyfikowalnej aktywnej notatki.");
                return;
            }

            if (!LocalNetworkCameraServer.IsAllowedImageContentType(contentType))
            {
                Console.WriteLine($"[Notes] Odrzucono zdalne zdjęcie z niedozwolonym typem MIME: {contentType}");
                return;
            }

            if (bytes == null || bytes.Length == 0 || !WhiteboardImageOptimizer.HasValidImageSignature(bytes))
            {
                Console.WriteLine("[Notes] Odrzucono zdalne zdjęcie: nieprawidłowa sygnatura pliku obrazu.");
                return;
            }

            var resolvedExt = NoteService.ResolveSafeExtension(null, contentType);
            if (string.IsNullOrEmpty(resolvedExt) || string.Equals(resolvedExt, ".pdf", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"[Notes] Odrzucono zdalne zdjęcie: nieobsługiwane rozszerzenie dla MIME {contentType}");
                return;
            }

            {
                var targetNote = activeNote;
                var fileName = $"tablica_{DateTime.Now:yyyyMMdd_HHmmss}{resolvedExt}";
                string? dataUri = null;
                string? attachmentId = null;

                await Task.Run(async () =>
                {
                    using var ms = new MemoryStream(bytes);
                    // Zdjęcie z telefonu zostało już zoptymalizowane — zapis bezpośredni z wymuszoną walidacją magic bytes
                    var savedAtt = await NoteService.AddAttachmentAsync(targetNote.Id, ms, fileName, contentType, alreadyOptimized: true);
                    if (savedAtt != null)
                    {
                        attachmentId = savedAtt.Id;
                        var base64 = Convert.ToBase64String(bytes);
                        dataUri = $"data:{contentType};base64,{base64}";
                        lock (targetNote)
                        {
                            var attList = targetNote.Attachments;
                            if (!attList.Any(a => a.Id == savedAtt.Id))
                            {
                                attList.Add(savedAtt);
                                targetNote.Attachments = attList;
                            }
                        }
                    }
                });

                if (!string.IsNullOrEmpty(dataUri) && !string.IsNullOrEmpty(attachmentId))
                {
                    await InvokeAsync(async () =>
                    {
                        bool inserted = false;
                        try
                        {
                            if (!isJsInitialized && dotNetHelper != null && activeNote != null)
                            {
                                await JS.InvokeVoidAsync("notesEditor.init", editorElementRef, dotNetHelper, activeNote.Id.ToString());
                                isJsInitialized = true;
                            }

                            inserted = await JS.InvokeAsync<bool>("notesEditor.insertInlineImage", attachmentId, dataUri, fileName);
                        }
                        catch (Exception jsEx)
                        {
                            Console.WriteLine($"[Notes] Remote camera insertInlineImage JS fallback: {jsEx.Message}");
                            inserted = false;
                        }

                        if (!inserted)
                        {
                            var encodedAlt = System.Net.WebUtility.HtmlEncode(fileName);
                            targetNote.Content = (targetNote.Content ?? string.Empty) +
                                                 $"<p><img data-attachment-id=\"{attachmentId}\" class=\"note-inline-image\" alt=\"{encodedAlt}\" /></p><p><br></p>";
                            await NoteService.SaveNoteAsync(targetNote);
                            if (activeNote?.Id == targetNote.Id)
                            {
                                lastLoadedNoteId = null;
                            }
                        }

                        SyncNoteIfCloudEnabled(targetNote);
                        await LoadThumbnailsForActiveNoteAsync();
                        isCameraWaiting = false;
                        if (wifiServer != null) wifiServer.IsAcceptingPhotos = showRemoteCameraModal;
                        await BroadcastCameraStateAsync();
                        StateHasChanged();
                    });

                    // Zresetuj zdjęcie w Firebase, aby umożliwić przesyłanie kolejnych zdjęć
                    var alb = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
                    if (!string.IsNullOrWhiteSpace(alb))
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await FirebaseService.ClearRemoteCameraPhotoAsync(alb, FirebaseService.PermanentCameraSessionId);
                            }
                            catch { }
                        });
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] HandlePhotoReceived error: {ex.Message}");
        }
    }

    private async Task StartRemoteCameraSessionAsync()
    {
        if (activeNote == null) return;
        var album = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);

        await InitLocalCameraServerAsync();
        showRemoteCameraModal = true;
        isCameraWaiting = true;
        if (wifiServer != null) wifiServer.IsAcceptingPhotos = true;
        await BroadcastCameraStateAsync();

        pcHeartbeatTimer?.Stop();
        pcHeartbeatTimer?.Dispose();
        pcHeartbeatTimer = new System.Timers.Timer(12000);
        pcHeartbeatTimer.Elapsed += async (s, e) =>
        {
            if (_isDisposed || !showRemoteCameraModal || BackgroundSyncService.IsAppPaused || !BackgroundSyncService.IsOnline()) return;
            if (Interlocked.CompareExchange(ref _isCheckingPcHeartbeat, 1, 0) != 0) return;
            try
            {
                var alb = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
                await FirebaseService.UpdatePermanentRemoteCameraHeartbeatAsync(alb);
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _isCheckingPcHeartbeat, 0);
            }
        };
        pcHeartbeatTimer.AutoReset = true;
        if (!BackgroundSyncService.IsAppPaused)
        {
            pcHeartbeatTimer.Start();
        }

        cameraPollTimer?.Stop();
        cameraPollTimer?.Dispose();
        cameraPollTimer = new System.Timers.Timer(2000);
        cameraPollTimer.Elapsed += async (s, e) =>
        {
            if (_isDisposed || !showRemoteCameraModal || BackgroundSyncService.IsAppPaused || !BackgroundSyncService.IsOnline()) return;
            if (Interlocked.CompareExchange(ref _isCheckingRemoteCamera, 1, 0) != 0) return;
            try
            {
                await CheckRemoteCameraUploadAsync(album);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Notes] Remote camera poll timer error: {FirebaseSecurityHelper.FormatSafeError(ex)}");
            }
            finally
            {
                Interlocked.Exchange(ref _isCheckingRemoteCamera, 0);
            }
        };
        cameraPollTimer.AutoReset = true;
        if (!BackgroundSyncService.IsAppPaused)
        {
            cameraPollTimer.Start();
        }
        StateHasChanged();
    }

    private async Task CheckRemoteCameraUploadAsync(string album)
    {
        try
        {
            var session = await FirebaseService.GetPermanentRemoteCameraSessionAsync(album);
            if (session != null && session.Status == "uploaded" && !string.IsNullOrWhiteSpace(session.PhotoDataBase64))
            {
                isCameraWaiting = false;

                var bytes = Convert.FromBase64String(session.PhotoDataBase64);
                await HandlePhotoReceivedFromPhoneAsync(bytes, session.ContentType ?? "image/jpeg");
                await BroadcastCameraStateAsync();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] Remote camera check error: {FirebaseSecurityHelper.FormatSafeError(ex)}");
        }
    }

    private void CloseRemoteCameraModal()
    {
        pcHeartbeatTimer?.Stop();
        pcHeartbeatTimer?.Dispose();
        pcHeartbeatTimer = null;
        cameraPollTimer?.Stop();
        cameraPollTimer?.Dispose();
        cameraPollTimer = null;
        showRemoteCameraModal = false;
        isCameraWaiting = false;
        if (wifiServer != null) wifiServer.IsAcceptingPhotos = false;
        _ = BroadcastCameraStateAsync();
        StateHasChanged();
    }

    private void HandleAppPauseStateChanged(bool isPaused)
    {
        if (isPaused)
        {
            pcHeartbeatTimer?.Stop();
            cameraPollTimer?.Stop();
            phoneStatusPollTimer?.Stop();
            return;
        }

        if (_isDisposed) return;

        if (showRemoteCameraModal)
        {
            pcHeartbeatTimer?.Start();
            cameraPollTimer?.Start();
        }

        if (showPhoneTransmitModal && !isTransmittingPhoto)
        {
            phoneStatusPollTimer?.Start();
        }
    }

    private void OpenDeviceSettings()
    {
        try
        {
            AppInfo.Current.ShowSettingsUI();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] Could not open Settings: {ex.Message}");
        }
    }

    private async Task OpenPhoneTransmitModal()
    {
        isCheckingPcStatus = true;
        isTargetPcOnline = false;
        isTargetPcListening = false;
        targetPcConnectionMode = "offline";
        isCameraPermissionDenied = false;
        isTransmittingPhoto = false;
        transmitStatusMessage = "";
        showPhoneTransmitModal = true;
        StateHasChanged();

        await CheckPcStatusAsync();

        phoneStatusPollTimer?.Stop();
        phoneStatusPollTimer?.Dispose();
        phoneStatusPollTimer = new System.Timers.Timer(2500);
        phoneStatusPollTimer.Elapsed += async (s, e) =>
        {
            if (_isDisposed || !showPhoneTransmitModal || isTransmittingPhoto || BackgroundSyncService.IsAppPaused) return;
            if (Interlocked.CompareExchange(ref _isCheckingPhonePcStatus, 1, 0) != 0) return;
            try
            {
                await InvokeAsync(CheckPcStatusAsync);
            }
            catch (ObjectDisposedException)
            {
                // Komponent został zamknięty podczas oczekiwania na tick timera
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Notes] Phone status poll timer error: {FirebaseSecurityHelper.FormatSafeError(ex)}");
            }
            finally
            {
                Interlocked.Exchange(ref _isCheckingPhonePcStatus, 0);
            }
        };
        phoneStatusPollTimer.AutoReset = true;
        if (!BackgroundSyncService.IsAppPaused)
        {
            phoneStatusPollTimer.Start();
        }
    }

    private void ClosePhoneTransmitModal()
    {
        phoneStatusPollTimer?.Stop();
        phoneStatusPollTimer?.Dispose();
        phoneStatusPollTimer = null;
        showPhoneTransmitModal = false;
        StateHasChanged();
    }

    private async Task CheckPcStatusAsync()
    {
        try
        {
            var album = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
            var session = await FirebaseService.GetPermanentRemoteCameraSessionAsync(album);

            if (session == null || session.Status == "offline")
            {
                isTargetPcOnline = false;
                isTargetPcListening = false;
                targetPcConnectionMode = "offline";
                remoteTargetNoteTitle = "";
                remoteTargetLocalEndpoint = "";
                remoteTargetAuthToken = "";
            }
            else
            {
                remoteTargetNoteTitle = !string.IsNullOrWhiteSpace(session.NoteTitle) ? session.NoteTitle : "Aktywna notatka na PC";
                remoteTargetLocalEndpoint = session.LocalEndpoint ?? "";
                remoteTargetAuthToken = session.AuthToken ?? "";

                // Sprawdź czy heartbeat z Firebase nie jest przestarzały (np. Mac uśpiony/wyłączony > 25 sekund)
                var isHeartbeatFresh = (DateTime.UtcNow - session.UpdatedAt) <= TimeSpan.FromSeconds(25);

                // 1. Sprawdź Wi-Fi ze statusem nasłuchiwania
                bool wifiAlive = false;
                bool wifiListening = false;
                if (!string.IsNullOrEmpty(remoteTargetLocalEndpoint))
                {
                    (wifiAlive, wifiListening) = await LocalNetworkCameraServer.PingWithStatusAsync(remoteTargetLocalEndpoint);
                }

                if (wifiAlive)
                {
                    isTargetPcOnline = true;
                    targetPcConnectionMode = "wifi";
                    isTargetPcListening = wifiListening || (session.Status == "ready" && session.IsListening);
                }
                else if (isHeartbeatFresh)
                {
                    isTargetPcOnline = true;
                    targetPcConnectionMode = "cloud";
                    isTargetPcListening = session.Status == "ready" && session.IsListening;
                }
                else
                {
                    isTargetPcOnline = false;
                    isTargetPcListening = false;
                    targetPcConnectionMode = "offline";
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] CheckPcStatusAsync error: {ex.Message}");
            isTargetPcOnline = false;
            isTargetPcListening = false;
            targetPcConnectionMode = "offline";
        }
        finally
        {
            isCheckingPcStatus = false;
            StateHasChanged();
        }
    }

    private async Task PickAndTransmitFromGalleryAsync()
    {
        if (!isTargetPcListening)
        {
            transmitStatusMessage = "Kliknij najpierw «Z telefonu» na komputerze.";
            StateHasChanged();
            return;
        }

        try
        {
            isTransmittingPhoto = true;
            transmitStatusMessage = "Wybieranie zdjęcia z galerii...";

            FileResult? photo = null;
            if (DeviceInfo.Current.Platform == DevicePlatform.MacCatalyst || DeviceInfo.Current.Idiom == DeviceIdiom.Desktop)
            {
                photo = await FilePicker.Default.PickAsync(new PickOptions
                {
                    PickerTitle = CurrentLang == "en-US" ? "Select photo to transmit" : "Wybierz zdjęcie do przesłania",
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

            if (photo == null)
            {
                isTransmittingPhoto = false;
                transmitStatusMessage = "Anulowano wybór zdjęcia.";
                return;
            }

            await ProcessAndUploadTransmittedPhotoAsync(photo);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TaskCanceledException)
        {
            transmitStatusMessage = "Anulowano wybór zdjęcia.";
        }
        catch (Exception ex)
        {
            transmitStatusMessage = $"Błąd: {ex.Message}";
        }
        finally
        {
            isTransmittingPhoto = false;
            StateHasChanged();
        }
    }

    private async Task TransmitPhotoFromCurrentDeviceAsync()
    {
        if (!isTargetPcListening)
        {
            transmitStatusMessage = "Kliknij najpierw «Z telefonu» na komputerze.";
            StateHasChanged();
            return;
        }

        try
        {
            isTransmittingPhoto = true;
            transmitStatusMessage = "Otwieranie aparatu...";

            FileResult? photo = null;

            if (DeviceInfo.Current.Platform == DevicePlatform.MacCatalyst || DeviceInfo.Current.Idiom == DeviceIdiom.Desktop)
            {
                photo = await FilePicker.Default.PickAsync(new PickOptions
                {
                    PickerTitle = CurrentLang == "en-US" ? "Select whiteboard photo to transmit" : "Wybierz zdjęcie tablicy do przesłania",
                    FileTypes = FilePickerFileType.Images
                });
            }
            else
            {
                photo = await MainThread.InvokeOnMainThreadAsync(async () =>
                {
                    var status = await Permissions.CheckStatusAsync<Permissions.Camera>();
                    if (status != PermissionStatus.Granted)
                    {
                        status = await Permissions.RequestAsync<Permissions.Camera>();
                    }

                    if (status == PermissionStatus.Granted && MediaPicker.Default.IsCaptureSupported)
                    {
                        isCameraPermissionDenied = false;
                        return await MediaPicker.Default.CapturePhotoAsync();
                    }

                    if (status != PermissionStatus.Granted)
                    {
                        isCameraPermissionDenied = true;
                        transmitStatusMessage = CurrentLang == "en-US"
                            ? "Camera permission denied. Tap 'Open Settings' below."
                            : "Brak uprawnień do aparatu. Kliknij poniżej, aby otworzyć Ustawienia.";
                        await InvokeAsync(StateHasChanged);
                        return null;
                    }

                    return await PickSinglePhotoAsync();
                });
            }

            if (photo == null)
            {
                isTransmittingPhoto = false;
                if (!isCameraPermissionDenied)
                {
                    transmitStatusMessage = "Anulowano robienie zdjęcia.";
                }
                return;
            }

            await ProcessAndUploadTransmittedPhotoAsync(photo);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TaskCanceledException)
        {
            transmitStatusMessage = "Anulowano robienie zdjęcia.";
        }
        catch (Exception ex)
        {
            transmitStatusMessage = $"Błąd: {ex.Message}";
        }
        finally
        {
            isTransmittingPhoto = false;
            StateHasChanged();
        }
    }

    private async Task ProcessAndUploadTransmittedPhotoAsync(FileResult photo)
    {
        isTransmittingPhoto = true;
        transmitStatusMessage = "Przygotowywanie tablicy...";
        await InvokeAsync(StateHasChanged);
        await Task.Yield();

        var tempTarget = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.jpg");
        var tempThumb = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}_thumb.jpg");

        try
        {
            // KROK 1: Bezpieczny odczyt bajtów na MainThread (na iOS odczyt strumienia z FileResult wymaga wątku UI)
            byte[] photoBytes;
            using (var rawStream = await MainThread.InvokeOnMainThreadAsync(async () => await photo.OpenReadAsync()))
            using (var ms = new MemoryStream())
            {
                await rawStream.CopyToAsync(ms);
                photoBytes = ms.ToArray();
            }

            await InvokeAsync(() =>
            {
                transmitStatusMessage = "Optymalizacja tablicy...";
                StateHasChanged();
            });

            // KROK 2: Sprzętowa optymalizacja tablicy (WhiteboardImageOptimizer)
            using (var inStream = new MemoryStream(photoBytes))
            {
                await WhiteboardImageOptimizer.OptimizeAndSaveAsync(inStream, tempTarget, tempThumb);
            }

            // KROK 3: Bezpieczne asynchroniczne przesyłanie sieciowe w tle (Task.Run)
            await Task.Run(async () =>
            {
                var bytes = await File.ReadAllBytesAsync(tempTarget);
                var base64 = Convert.ToBase64String(bytes);

                // Krok 3a: Próba przesłania bezpośrednio przez Wi-Fi (jeśli w jednej sieci)
                if (!string.IsNullOrEmpty(remoteTargetLocalEndpoint) && isTargetPcOnline && targetPcConnectionMode == "wifi")
                {
                    await InvokeAsync(() =>
                    {
                        transmitStatusMessage = "⚡ Błyskawiczne przesyłanie przez Wi-Fi...";
                        StateHasChanged();
                    });

                    var wifiSuccess = await LocalNetworkCameraServer.SendPhotoOverWifiAsync(remoteTargetLocalEndpoint, base64, "image/jpeg", remoteTargetAuthToken);
                    if (wifiSuccess)
                    {
                        await InvokeAsync(() =>
                        {
                            transmitStatusMessage = "Przesłano błyskawicznie przez Wi-Fi! ✓";
                            StateHasChanged();
                        });
                        await Task.Delay(800);
                        await InvokeAsync(ClosePhoneTransmitModal);
                        return;
                    }
                }

                // Krok 3b: Fallback na stałą sesję w chmurze Firebase (jeśli Wi-Fi P2P niedostępne)
                await InvokeAsync(() =>
                {
                    transmitStatusMessage = "☁️ Przesyłanie przez chmurę...";
                    StateHasChanged();
                });

                var album = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
                var success = await FirebaseService.UploadRemoteCameraPhotoAsync(album, FirebaseService.PermanentCameraSessionId, base64, "image/jpeg");

                if (success)
                {
                    await InvokeAsync(() =>
                    {
                        transmitStatusMessage = "Zdjęcie pomyślnie wysłane do komputera! ✓";
                        StateHasChanged();
                    });
                    await Task.Delay(800);
                    await InvokeAsync(ClosePhoneTransmitModal);
                }
                else
                {
                    await InvokeAsync(() =>
                    {
                        transmitStatusMessage = "Błąd wysyłania: Upewnij się, że komputer ma otwartą aplikację.";
                        StateHasChanged();
                    });
                }
            });
        }
        catch (Exception ex)
        {
            transmitStatusMessage = $"Błąd przesyłania: {ex.Message}";
            await InvokeAsync(StateHasChanged);
        }
        finally
        {
            try { if (File.Exists(tempTarget)) File.Delete(tempTarget); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Notes] Temp file cleanup: {ex.Message}"); }
            try { if (File.Exists(tempThumb)) File.Delete(tempThumb); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Notes] Temp thumb cleanup: {ex.Message}"); }
            isTransmittingPhoto = false;
            await InvokeAsync(StateHasChanged);
        }
    }
}
