using System.Collections.Concurrent;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Portal_Studenta.Components.Layout;
using Portal_Studenta.Models;
using Portal_Studenta.Services;

namespace Portal_Studenta.Components.Pages;

public partial class Notes : ComponentBase, IAsyncDisposable
{
    [CascadingParameter] public MainLayout? Layout { get; set; }
    [Inject] public NoteService NoteService { get; set; } = default!;
    [Inject] public ScheduleService ScheduleService { get; set; } = default!;
    [Inject] public FirebaseService FirebaseService { get; set; } = default!;
    [Inject] public AppState AppState { get; set; } = default!;
    [Inject] public BackgroundSyncService BackgroundSyncService { get; set; } = default!;
    [Inject] public ProfileService ProfileService { get; set; } = default!;
    [Inject] public IJSRuntime JS { get; set; } = default!;

    private bool HasActiveGroup => !string.IsNullOrWhiteSpace(AppState.GroupCode);

    private string CurrentLang = "pl-PL";
    private List<NoteFolderNode> folderHierarchy = new();
    private NoteFolderNode? selectedFolder;
    private Note? activeNote;
    private string searchQuery = "";
    private int mobileDepth = 0; // 0 = Folders, 1 = NotesList, 2 = Editor

    private ElementReference editorElementRef;
    private DotNetObjectReference<Notes>? dotNetHelper;
    private bool isJsInitialized = false;
    private Guid? lastLoadedNoteId = null;
    private volatile bool _isDisposed = false;

    private readonly ConcurrentDictionary<string, string> _thumbnailCache = new();
    private CancellationTokenSource? _titleDebounceCts;
    private NoteAttachment? activeLightboxAttachment;
    private string lightboxImageUri = "";

    private bool showRemoteCameraModal = false;
    private bool isCameraWaiting = false;
    private bool isSyncingNotes = false;
    private System.Timers.Timer? cameraPollTimer;
    private int _isCheckingPcHeartbeat = 0;
    private int _isCheckingRemoteCamera = 0;
    private int _isCheckingPhonePcStatus = 0;

    private bool showDesktopCameraModal = false;
    private bool isWebcamInitializing = false;
    private bool webcamError = false;

    private bool showPhoneTransmitModal = false;
    private string transmitStatusMessage = "";
    private bool isTransmittingPhoto = false;
    private bool isTargetPcOnline = false;
    private bool isTargetPcListening = false;
    private bool isCheckingPcStatus = false;
    private string targetPcConnectionMode = "offline"; // "wifi", "cloud", "offline"
    private System.Timers.Timer? pcHeartbeatTimer;
    private System.Timers.Timer? phoneStatusPollTimer;

    private bool isExportingPdf = false;
    private bool isExportingSubjectPdf = false;

    private bool IsPhone => DeviceInfo.Current.Idiom == DeviceIdiom.Phone;

    private bool IsDesktop => DeviceInfo.Current.Idiom == DeviceIdiom.Desktop
                              || DeviceInfo.Current.Platform == DevicePlatform.MacCatalyst
                              || DeviceInfo.Current.Platform == DevicePlatform.WinUI;

    private bool CanModifyNote(Note? note)
    {
        return NoteService.CanUserModifyNote(
            note,
            FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber),
            AppState.UserName,
            AppState.CanManageSchedule);
    }

    private List<Note> FilteredNotes
    {
        get
        {
            if (selectedFolder?.FolderType == NoteFolderType.Trash)
            {
                var trashed = NoteService.GetTrashedNotes();
                if (!string.IsNullOrWhiteSpace(searchQuery))
                {
                    var q = searchQuery.Trim();
                    trashed = trashed.Where(n =>
                        (n.Title != null && n.Title.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                        (n.Content != null && NoteHtmlSanitizer.StripHtml(n.Content).Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                        (n.Subject != null && n.Subject.Contains(q, StringComparison.OrdinalIgnoreCase))
                    ).ToList();
                }
                return trashed;
            }

            var notes = NoteService.GetAllNotes();

            // Filtr wg folderu
            if (selectedFolder != null)
            {
                notes = selectedFolder.FolderType switch
                {
                    NoteFolderType.All => notes,
                    NoteFolderType.Pinned => notes.Where(n => n.IsPinned).ToList(),
                    NoteFolderType.BetweenDevices => notes.Where(n => n.SharingMode == NoteSharingMode.BetweenDevices).ToList(),
                    NoteFolderType.LocalOnly => notes.Where(n => n.SharingMode == NoteSharingMode.LocalOnly).ToList(),
                    NoteFolderType.Shared => notes.Where(n => n.SharingMode == NoteSharingMode.SharedWithAll || n.IsSharedWithGroup).ToList(),
                    NoteFolderType.Uncategorized => notes.Where(n => string.IsNullOrWhiteSpace(n.Subject)).ToList(),
                    NoteFolderType.Subject => notes.Where(n => string.Equals(n.Subject, selectedFolder.Subject, StringComparison.OrdinalIgnoreCase)).ToList(),
                    NoteFolderType.LessonType => notes.Where(n =>
                        string.Equals(n.Subject, selectedFolder.Subject, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(n.LessonType, selectedFolder.LessonType, StringComparison.OrdinalIgnoreCase)).ToList(),
                    NoteFolderType.Group => notes.Where(n =>
                        string.Equals(n.Subject, selectedFolder.Subject, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(n.LessonType, selectedFolder.LessonType, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(n.GroupName, selectedFolder.GroupName, StringComparison.OrdinalIgnoreCase)).ToList(),
                    _ => notes
                };
            }

            // Filtr wg wyszukiwarki
            if (!string.IsNullOrWhiteSpace(searchQuery))
            {
                var q = searchQuery.Trim();
                notes = notes.Where(n =>
                    (n.Title != null && n.Title.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                    (n.Content != null && NoteHtmlSanitizer.StripHtml(n.Content).Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                    (n.Subject != null && n.Subject.Contains(q, StringComparison.OrdinalIgnoreCase))
                ).ToList();
            }

            return notes;
        }
    }

    protected override void OnInitialized()
    {
        CurrentLang = AppState.Language;
        AppState.OnChange += OnAppStateChanged;
        NoteService.OnNotesChanged += OnNotesServiceChanged;
        ScheduleService.OnScheduleLoaded += OnScheduleServiceLoaded;
        BackgroundSyncService.OnNotesSyncRequested += HandleBackgroundNotesSyncAsync;
        BackgroundSyncService.OnAppPauseStateChanged += HandleAppPauseStateChanged;
        BackgroundSyncService.Start();

        dotNetHelper = DotNetObjectReference.Create(this);

        RefreshHierarchy();
        SelectInitialFolder();
    }

    private async Task HandleBackgroundNotesSyncAsync(CancellationToken ct)
    {
        if (_isDisposed || !BackgroundSyncService.IsOnline()) return;

        try
        {
            ct.ThrowIfCancellationRequested();
            var alb = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
            var grp = AppState.GroupCode;
            if (!string.IsNullOrWhiteSpace(alb) || !string.IsNullOrWhiteSpace(grp))
            {
                await NoteService.SyncWithCloudAsync(FirebaseService, alb, grp, cancellationToken: ct);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] Background cloud sync error: {FirebaseSecurityHelper.FormatSafeError(ex)}");
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            if (IsDesktop)
            {
                _ = Task.Run(async () => await InitLocalCameraServerAsync());
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    if (!BackgroundSyncService.IsOnline()) return;

                    var alb = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
                    var grp = AppState.GroupCode;
                    await NoteService.SyncWithCloudAsync(FirebaseService, alb, grp, forceFullSync: true);
                    await InvokeAsync(() =>
                    {
                        RefreshHierarchy();
                        StateHasChanged();
                    });
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Notes] Initial cloud sync error: {FirebaseSecurityHelper.FormatSafeError(ex)}");
                }
            });
        }

        if (activeNote == null)
        {
            isJsInitialized = false;
            lastLoadedNoteId = null;
            return;
        }

        try
        {
            if (!isJsInitialized)
            {
                var initNoteId = activeNote.Id.ToString();
                await JS.InvokeVoidAsync("notesEditor.init", editorElementRef, dotNetHelper, initNoteId);
                if (activeNote == null || _isDisposed)
                {
                    isJsInitialized = false;
                    lastLoadedNoteId = null;
                    return;
                }
                isJsInitialized = true;
                lastLoadedNoteId = null;
            }

            if (lastLoadedNoteId != activeNote.Id)
            {
                var targetNote = activeNote;
                lastLoadedNoteId = targetNote.Id;
                var displayHtml = await PrepareContentForEditorAsync(targetNote);

                if (_isDisposed || activeNote?.Id != targetNote.Id || !isJsInitialized)
                {
                    return;
                }

                await JS.InvokeVoidAsync("notesEditor.setContent", editorElementRef, displayHtml, targetNote.Id.ToString());
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] JS Init/SetContent error: {ex.Message}");
        }
    }

    private void RefreshHierarchy()
    {
        var scheduleData = ScheduleService.GetPreparedData();
        folderHierarchy = NoteService.BuildFolderHierarchy(scheduleData, CurrentLang);
        if (selectedFolder != null)
        {
            selectedFolder = FindNodeById(folderHierarchy, selectedFolder.Id) ?? folderHierarchy.FirstOrDefault();
        }
    }

    private void SelectInitialFolder()
    {
        if (selectedFolder == null)
        {
            selectedFolder = folderHierarchy.FirstOrDefault(f => f.FolderType == NoteFolderType.All);
        }
        else
        {
            selectedFolder = FindNodeById(folderHierarchy, selectedFolder.Id) ?? folderHierarchy.FirstOrDefault();
        }

        if (AppState.PendingOpenNoteId.HasValue)
        {
            var pendingId = AppState.PendingOpenNoteId.Value;
            AppState.PendingOpenNoteId = null;
            var targetNote = NoteService.GetAllNotes().FirstOrDefault(n => n.Id == pendingId);
            if (targetNote != null)
            {
                selectedFolder = folderHierarchy.FirstOrDefault(f => f.FolderType == NoteFolderType.All) ?? selectedFolder;
                activeNote = targetNote;
                mobileDepth = 2;
                return;
            }
        }

        var firstNote = FilteredNotes.FirstOrDefault();
        if (activeNote == null && firstNote != null)
        {
            activeNote = firstNote;
        }
    }

    private NoteFolderNode? FindNodeById(IEnumerable<NoteFolderNode> nodes, string id)
    {
        foreach (var node in nodes)
        {
            if (node.Id == id) return node;
            var found = FindNodeById(node.Children, id);
            if (found != null) return found;
        }
        return null;
    }

    private async Task SelectFolder(NoteFolderNode folder)
    {
        await FlushPendingChangesAsync();
        selectedFolder = folder;
        mobileDepth = 1;

        if (activeNote == null || !FilteredNotes.Any(n => n.Id == activeNote.Id))
        {
            activeNote = FilteredNotes.FirstOrDefault();
            lastLoadedNoteId = null;
            if (activeNote != null)
            {
                _ = LoadThumbnailsForActiveNoteAsync();
                _ = BroadcastCameraStateAsync();
            }
        }

        if (BackgroundSyncService.IsOnline())
        {
            var alb = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
            var grp = AppState.GroupCode;
            _ = Task.Run(async () =>
            {
                try
                {
                    await NoteService.SyncWithCloudAsync(FirebaseService, alb, grp, forceFullSync: true);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Notes] SelectFolder cloud sync error: {ex.Message}");
                }
            });
        }
    }

    private void ToggleFolderExpanded(NoteFolderNode node)
    {
        node.IsExpanded = !node.IsExpanded;
    }

    private async Task SelectNote(Note note)
    {
        if (activeNote?.Id != note.Id)
        {
            await FlushPendingChangesAsync();
            activeNote = note;
            lastLoadedNoteId = null;
            _ = LoadThumbnailsForActiveNoteAsync();
            _ = BroadcastCameraStateAsync();
        }
        mobileDepth = 2;
    }

    private bool CancelTitleDebounce()
    {
        var oldCts = Interlocked.Exchange(ref _titleDebounceCts, null);
        if (oldCts == null) return false;

        try
        {
            oldCts.Cancel();
        }
        catch (ObjectDisposedException) { }

        try
        {
            oldCts.Dispose();
        }
        catch (ObjectDisposedException) { }

        return true;
    }

    private async Task GoBackToFolders()
    {
        await FlushPendingChangesAsync();
        mobileDepth = 0;
    }

    private async Task GoBackToNotesList()
    {
        await FlushPendingChangesAsync();
        mobileDepth = 1;
    }

    private async Task CreateUncategorizedNote()
    {
        await FlushPendingChangesAsync();
        var newNote = new Note
        {
            Title = CurrentLang == "en-US" ? "Quick Note" : "Nowa notatka",
            Content = "",
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now,
            Author = string.IsNullOrWhiteSpace(AppState.UserName) ? (CurrentLang == "en-US" ? "Me" : "Ja") : AppState.UserName,
            AuthorAlbum = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber),
            SharingMode = selectedFolder?.FolderType == NoteFolderType.LocalOnly
                ? NoteSharingMode.LocalOnly
                : (selectedFolder?.FolderType == NoteFolderType.Shared && HasActiveGroup ? NoteSharingMode.SharedWithAll : NoteSharingMode.BetweenDevices)
        };

        NoteService.AddNote(newNote);
        SyncNoteIfCloudEnabled(newNote);
        activeNote = newNote;
        lastLoadedNoteId = null;
        mobileDepth = 2;
        _ = BroadcastCameraStateAsync();
    }

    private async Task CreateNewNoteInSelectedFolder()
    {
        await FlushPendingChangesAsync();
        var newNote = new Note
        {
            Title = CurrentLang == "en-US" ? "New Note" : "Nowa notatka",
            Content = "",
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now,
            Author = string.IsNullOrWhiteSpace(AppState.UserName) ? (CurrentLang == "en-US" ? "Me" : "Ja") : AppState.UserName,
            AuthorAlbum = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber),
            SharingMode = selectedFolder?.FolderType == NoteFolderType.LocalOnly
                ? NoteSharingMode.LocalOnly
                : (selectedFolder?.FolderType == NoteFolderType.Shared && HasActiveGroup ? NoteSharingMode.SharedWithAll : NoteSharingMode.BetweenDevices)
        };

        if (selectedFolder != null)
        {
            if (!string.IsNullOrWhiteSpace(selectedFolder.Subject)) newNote.Subject = selectedFolder.Subject;
            if (!string.IsNullOrWhiteSpace(selectedFolder.LessonType)) newNote.LessonType = selectedFolder.LessonType;
            if (!string.IsNullOrWhiteSpace(selectedFolder.GroupName)) newNote.GroupName = selectedFolder.GroupName;
        }

        NoteService.AddNote(newNote);
        SyncNoteIfCloudEnabled(newNote);
        activeNote = newNote;
        lastLoadedNoteId = null;
        mobileDepth = 2;
        _ = BroadcastCameraStateAsync();
    }

    private void OnNoteTitleChanged()
    {
        var targetNote = activeNote;
        if (targetNote == null || !CanModifyNote(targetNote) || targetNote.IsDeleted) return;

        var newCts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _titleDebounceCts, newCts);
        if (oldCts != null)
        {
            try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
            try { oldCts.Dispose(); } catch (ObjectDisposedException) { }
        }
        var token = newCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300, token);
                if (token.IsCancellationRequested) return;

                if (!ReferenceEquals(Interlocked.CompareExchange(ref _titleDebounceCts, null, newCts), newCts))
                {
                    return;
                }

                await NoteService.SaveNoteAsync(targetNote);
                SyncNoteIfCloudEnabled(targetNote);
                _ = BroadcastCameraStateAsync();
            }
            catch (TaskCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                Console.WriteLine($"[Notes] OnNoteTitleChanged error: {ex.Message}");
            }
            finally
            {
                try { newCts.Dispose(); } catch (ObjectDisposedException) { }
            }
        });
    }

    private async Task TogglePinActiveNote()
    {
        if (activeNote != null)
        {
            await NoteService.TogglePinAsync(activeNote.Id);
        }
    }

    private async Task ToggleGroupReadOnlyAsync()
    {
        if (activeNote == null || !CanModifyNote(activeNote)) return;
        if (!HasActiveGroup)
        {
            ShowNoGroupForSharedModeToast();
            return;
        }
        activeNote.IsReadOnlyForGroup = !activeNote.IsReadOnlyForGroup;
        if (string.IsNullOrWhiteSpace(activeNote.AuthorAlbum))
        {
            activeNote.AuthorAlbum = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
        }
        await NoteService.SaveNoteAsync(activeNote);
        SyncNoteIfCloudEnabled(activeNote);
        StateHasChanged();
    }

    private void ShowNoGroupForSharedModeToast()
    {
        Layout?.ShowToast(
            CurrentLang == "en-US"
                ? "Join a group to share notes with everyone."
                : "Dołącz do grupy, aby udostępniać notatki wszystkim.",
            MainLayout.ToastType.Warning);
    }

    private void HandleDisabledSharedPillClick()
    {
        if (!HasActiveGroup)
        {
            ShowNoGroupForSharedModeToast();
        }
    }

    private async Task SetSharingModeAsync(NoteSharingMode mode)
    {
        if (mode == NoteSharingMode.SharedWithAll && !HasActiveGroup)
        {
            ShowNoGroupForSharedModeToast();
            return;
        }

        await FlushPendingChangesAsync();
        if (activeNote == null || !CanModifyNote(activeNote) || activeNote.IsDeleted) return;

        var targetNote = activeNote;
        if (string.IsNullOrWhiteSpace(targetNote.AuthorAlbum))
        {
            targetNote.AuthorAlbum = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
        }

        bool changed = await NoteService.ChangeNoteSharingModeAsync(
            targetNote,
            mode,
            FirebaseService,
            FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber),
            AppState.GroupCode);

        if (!changed)
        {
            if (!HasActiveGroup)
            {
                ShowNoGroupForSharedModeToast();
            }
            else
            {
                Layout?.ShowToast(
                    CurrentLang == "en-US"
                        ? "Permission denied while changing note sharing mode."
                        : "Brak uprawnień do zmiany trybu udostępniania tej notatki.",
                    MainLayout.ToastType.Error);
            }
            RefreshHierarchy();
            StateHasChanged();
            return;
        }

        RefreshHierarchy();
        StateHasChanged();
    }

    private void SyncNoteIfCloudEnabled(Note note)
    {
        if (note.SharingMode == NoteSharingMode.LocalOnly) return;
        if (note.SharingMode == NoteSharingMode.SharedWithAll && !HasActiveGroup)
        {
            Console.WriteLine("[Notes] SyncNoteIfCloudEnabled skipped: user is not a member of any group.");
            return;
        }
        var album = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
        var group = AppState.GroupCode;
        _ = Task.Run(async () =>
        {
            try
            {
                await NoteService.SyncSingleNoteToCloudAsync(note, FirebaseService, album, group);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Notes] SyncNoteIfCloudEnabled error: {FirebaseSecurityHelper.FormatSafeError(ex)}");
            }
        });
    }

    private async Task SyncNotesManualAsync()
    {
        if (isSyncingNotes) return;
        isSyncingNotes = true;
        StateHasChanged();

        try
        {
            var alb = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
            var grp = AppState.GroupCode;
            await NoteService.SyncWithCloudAsync(FirebaseService, alb, grp, forceFullSync: true);
            RefreshHierarchy();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Notes] Manual sync error: {FirebaseSecurityHelper.FormatSafeError(ex)}");
        }
        finally
        {
            isSyncingNotes = false;
            StateHasChanged();
        }
    }

    private async Task DeleteActiveNote()
    {
        if (activeNote == null || !CanModifyNote(activeNote)) return;
        if (activeNote.IsDeleted)
        {
            await PermanentDeleteActiveNoteAsync();
            return;
        }

        CancelTitleDebounce();
        var noteToTrash = activeNote;
        await NoteService.MoveToTrashAsync(noteToTrash.Id);

        var alb = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
        var grp = AppState.GroupCode;
        _ = Task.Run(async () =>
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(alb) && noteToTrash.SharingMode == NoteSharingMode.BetweenDevices)
                    await FirebaseService.SyncNoteToCloudAsync(alb, noteToTrash);
                if (!string.IsNullOrWhiteSpace(grp) && noteToTrash.SharingMode == NoteSharingMode.SharedWithAll)
                    await FirebaseService.UnshareNoteFromGroupLobbyAsync(grp, noteToTrash.Id);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Notes] MoveToTrash cloud sync error: {FirebaseSecurityHelper.FormatSafeError(ex)}");
            }
        });

        RefreshHierarchy();
        activeNote = FilteredNotes.FirstOrDefault();
        lastLoadedNoteId = null;
        if (activeNote == null)
        {
            mobileDepth = 1;
        }
        else
        {
            _ = LoadThumbnailsForActiveNoteAsync();
        }
        StateHasChanged();
    }

    private async Task RestoreActiveNoteAsync()
    {
        if (activeNote == null || !activeNote.IsDeleted) return;
        var restoredNote = activeNote;
        await NoteService.RestoreFromTrashAsync(restoredNote.Id);
        SyncNoteIfCloudEnabled(restoredNote);
        RefreshHierarchy();
        activeNote = FilteredNotes.FirstOrDefault();
        lastLoadedNoteId = null;
        if (activeNote == null)
        {
            mobileDepth = 1;
        }
        else
        {
            _ = LoadThumbnailsForActiveNoteAsync();
        }
        StateHasChanged();
    }

    private async Task PermanentDeleteActiveNoteAsync()
    {
        if (activeNote == null || !CanModifyNote(activeNote)) return;
        CancelTitleDebounce();
        var noteToDelete = activeNote;
        activeNote = null;
        lastLoadedNoteId = null;
        await NoteService.DeleteNoteAsync(noteToDelete.Id);

        var alb = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
        var grp = AppState.GroupCode;
        _ = Task.Run(async () =>
        {
            try
            {
                await NoteService.PropagatePermanentDeleteToCloudAsync(noteToDelete, FirebaseService, alb, grp);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Notes] PermanentDelete cloud sync error: {FirebaseSecurityHelper.FormatSafeError(ex)}");
            }
        });

        RefreshHierarchy();
        activeNote = FilteredNotes.FirstOrDefault();
        lastLoadedNoteId = null;
        if (activeNote == null)
        {
            mobileDepth = 1;
        }
        else
        {
            _ = LoadThumbnailsForActiveNoteAsync();
        }
        StateHasChanged();
    }

    private async Task EmptyTrashFolderAsync()
    {
        CancelTitleDebounce();
        var deletedNotes = await NoteService.EmptyTrashAsync(CanModifyNote);
        var alb = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
        var grp = AppState.GroupCode;
        _ = Task.Run(async () =>
        {
            foreach (var n in deletedNotes)
            {
                try
                {
                    await NoteService.PropagatePermanentDeleteToCloudAsync(n, FirebaseService, alb, grp);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Notes] EmptyTrash cloud sync error: {FirebaseSecurityHelper.FormatSafeError(ex)}");
                }
            }
        });

        activeNote = FilteredNotes.FirstOrDefault();
        lastLoadedNoteId = null;
        RefreshHierarchy();
        StateHasChanged();
    }

    // ==============================================================================
    // POMOCNICZE FORMATOWANIE I CYKL ŻYCIA
    // ==============================================================================

    private string GetCleanSnippet(string? html)
    {
        return NoteHtmlSanitizer.CreatePlainTextSnippet(
            html,
            maxLength: 70,
            emptyHtmlFallback: CurrentLang == "en-US" ? "No additional text" : "Brak dodatkowego tekstu",
            emptyTextFallback: CurrentLang == "en-US" ? "No text" : "Brak tekstu",
            imagePlaceholder: " 🖼️ ");
    }

    private static DateTime ToDisplayLocalTime(DateTime date)
        => date.Kind == DateTimeKind.Utc ? date.ToLocalTime() : date;

    private static string FormatNoteTimestamp(DateTime date)
        => ToDisplayLocalTime(date).ToString("dd.MM.yyyy HH:mm");

    private string FormatNoteDate(DateTime date)
    {
        var localDate = ToDisplayLocalTime(date);
        var now = DateTime.Now;
        if (localDate.Date == now.Date) return localDate.ToString("HH:mm");
        if (localDate.Date == now.Date.AddDays(-1)) return CurrentLang == "en-US" ? "Yesterday" : "Wczoraj";
        if (localDate.Year == now.Year) return localDate.ToString("dd.MM");
        return localDate.ToString("dd.MM.yyyy");
    }

    private static string FormatShortBadge(string subject, string? type, string? group)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(subject))
        {
            var shortSubj = subject.Length > 12 ? subject.Substring(0, 10) + "…" : subject;
            parts.Add(shortSubj);
        }
        if (!string.IsNullOrWhiteSpace(type)) parts.Add(type);
        if (!string.IsNullOrWhiteSpace(group)) parts.Add(group);
        return string.Join(" • ", parts);
    }

    private void OnAppStateChanged()
    {
        if (_isDisposed) return;
        _ = InvokeAsync(async () =>
        {
            if (_isDisposed) return;
            try
            {
                CurrentLang = AppState.Language;
                RefreshHierarchy();
                if (AppState.PendingOpenNoteId.HasValue)
                {
                    var pendingId = AppState.PendingOpenNoteId.Value;
                    AppState.PendingOpenNoteId = null;
                    var targetNote = NoteService.GetAllNotes().FirstOrDefault(n => n.Id == pendingId);
                    if (targetNote != null)
                    {
                        selectedFolder = folderHierarchy.FirstOrDefault(f => f.FolderType == NoteFolderType.All) ?? selectedFolder;
                        await SelectNote(targetNote);
                    }
                }
                StateHasChanged();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Notes] OnAppStateChanged error: {ex.Message}");
            }
        });
    }

    private void OnNotesServiceChanged()
    {
        if (_isDisposed) return;
        _ = InvokeAsync(async () =>
        {
            if (_isDisposed) return;
            try
            {
                RefreshHierarchy();
                if (activeNote != null)
                {
                    var currentId = activeNote.Id;
                    var serviceNote = NoteService.GetAllNotes().FirstOrDefault(n => n.Id == currentId)
                                      ?? NoteService.GetTrashedNotes().FirstOrDefault(n => n.Id == currentId);

                    if (serviceNote == null)
                    {
                        activeNote = FilteredNotes.FirstOrDefault();
                        lastLoadedNoteId = null;
                        if (activeNote != null)
                        {
                            _ = LoadThumbnailsForActiveNoteAsync();
                        }
                        else
                        {
                            mobileDepth = 1;
                        }
                    }
                    else if (!ReferenceEquals(serviceNote, activeNote) &&
                             serviceNote.UpdatedAt.ToUniversalTime() > activeNote.UpdatedAt.ToUniversalTime())
                    {
                        bool contentOrTitleChanged = !string.Equals(serviceNote.Content, activeNote.Content, StringComparison.Ordinal) ||
                                                     !string.Equals(serviceNote.Title, activeNote.Title, StringComparison.Ordinal);

                        if (contentOrTitleChanged)
                        {
                            bool hasLocalEdits = Volatile.Read(ref _titleDebounceCts) != null;
                            if (!hasLocalEdits && isJsInitialized)
                            {
                                try
                                {
                                    hasLocalEdits = await JS.InvokeAsync<bool>("notesEditor.hasPendingChanges");
                                }
                                catch (Exception jsEx)
                                {
                                    System.Diagnostics.Debug.WriteLine($"[Notes] hasPendingChanges check error: {jsEx.Message}");
                                }
                            }

                            if (!_isDisposed && !hasLocalEdits && activeNote?.Id == currentId)
                            {
                                activeNote = serviceNote;
                                lastLoadedNoteId = null;
                                _ = LoadThumbnailsForActiveNoteAsync();
                            }
                        }
                        else
                        {
                            activeNote.SharingMode = serviceNote.SharingMode;
                            activeNote.SharedGroupCode = serviceNote.SharedGroupCode;
                            activeNote.IsReadOnlyForGroup = serviceNote.IsReadOnlyForGroup;
                            activeNote.IsPinned = serviceNote.IsPinned;
                            activeNote.IsDeleted = serviceNote.IsDeleted;
                            activeNote.DeletedAt = serviceNote.DeletedAt;
                            activeNote.UpdatedAt = serviceNote.UpdatedAt;
                        }
                    }
                }
                if (!_isDisposed)
                {
                    StateHasChanged();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Notes] OnNotesServiceChanged error: {ex.Message}");
            }
        });
    }

    private void OnScheduleServiceLoaded()
    {
        if (_isDisposed) return;
        _ = InvokeAsync(() =>
        {
            if (_isDisposed) return;
            RefreshHierarchy();
            StateHasChanged();
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        AppState.OnChange -= OnAppStateChanged;
        NoteService.OnNotesChanged -= OnNotesServiceChanged;
        ScheduleService.OnScheduleLoaded -= OnScheduleServiceLoaded;
        BackgroundSyncService.OnNotesSyncRequested -= HandleBackgroundNotesSyncAsync;
        BackgroundSyncService.OnAppPauseStateChanged -= HandleAppPauseStateChanged;

        try
        {
            await FlushPendingChangesAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Notes] DisposeAsync flush error: {ex.Message}");
        }

        try
        {
            await JS.InvokeVoidAsync("notesEditor.detach");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Notes] DisposeAsync detach error: {ex.Message}");
        }

        isJsInitialized = false;
        lastLoadedNoteId = null;

        dotNetHelper?.Dispose();
        dotNetHelper = null;

        CancelTitleDebounce();
        _thumbnailCache.Clear();

        if (cameraPollTimer != null)
        {
            cameraPollTimer.Stop();
            cameraPollTimer.Dispose();
            cameraPollTimer = null;
        }

        if (pcHeartbeatTimer != null)
        {
            pcHeartbeatTimer.Stop();
            pcHeartbeatTimer.Dispose();
            pcHeartbeatTimer = null;
        }

        if (phoneStatusPollTimer != null)
        {
            phoneStatusPollTimer.Stop();
            phoneStatusPollTimer.Dispose();
            phoneStatusPollTimer = null;
        }

        if (wifiServer != null)
        {
            wifiServer.OnPhotoReceived -= HandlePhotoReceivedFromPhoneAsync;
            await wifiServer.DisposeAsync();
            wifiServer = null;
        }

        if (IsDesktop)
        {
            var alb = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
            _ = Task.Run(async () =>
            {
                try
                {
                    await FirebaseService.SetPermanentRemoteCameraOfflineAsync(alb);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Notes] SetPermanentRemoteCameraOfflineAsync error: {ex.Message}");
                }
            });
        }
    }
}
