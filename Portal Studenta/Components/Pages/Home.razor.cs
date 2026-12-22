using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Microsoft.Maui.Storage;
using Portal_Studenta.Components.Layout;
using Portal_Studenta.Models;
using Portal_Studenta.Services;

namespace Portal_Studenta.Components.Pages;

public partial class Home : ComponentBase, IDisposable
{
    [Inject] public ScheduleService ScheduleService { get; set; } = default!;
    [Inject] public AnnouncementService AnnouncementService { get; set; } = default!;
    [Inject] public NavigationManager NavigationManager { get; set; } = default!;
    [Inject] public AppState AppState { get; set; } = default!;
    [Inject] public UsosApiService UsosApiService { get; set; } = default!;
    [Inject] public ProfileService ProfileService { get; set; } = default!;
    [Inject] public FirebaseService FirebaseService { get; set; } = default!;
    [Inject] public NotificationService NotificationService { get; set; } = default!;
    [Inject] public BackgroundSyncService BackgroundSyncService { get; set; } = default!;
    [Inject] public GitHubReleaseService GitHubReleaseService { get; set; } = default!;
    [Inject] public IJSRuntime JS { get; set; } = default!;

    [CascadingParameter] public MainLayout? Layout { get; set; }

    private bool IsGridView = false;
    private bool isSkeletonVisible = true;
    private string CurrentLang = "pl-PL";

    private List<AnnouncementItem> PriorityNews = new();
    private List<AnnouncementItem> RecentAnnouncements = new();
    private Lesson? OngoingEvent;
    private Lesson? UpcomingEvent;
    private List<Lesson> UpcomingLessons = new();

    // Aktywna ankieta grupy
    private GroupPoll? ActivePoll;

    // Najnowsze wydanie z GitHub Releases
    private GitHubReleaseSummary? LatestRelease;
    private bool isReleaseLoading = true;

    private Lesson? SelectedLesson;
    private string? _selectedLessonKey;
    private AnnouncementItem? SelectedAnnouncement;
    private bool IsLessonModalOpen = false;
    private bool IsNewsModalOpen = false;

    private bool IsMoveModalOpen = false;
    private DateOnly moveDate = DateOnly.FromDateTime(DateTime.Today);
    private TimeOnly moveStartTime = new(10, 0);
    private TimeOnly moveEndTime = new(11, 30);
    private bool IsRoomModalOpen = false;
    private string newRoom = "";

    protected override async Task OnInitializedAsync()
    {
        CurrentLang = AppState.Language;
        AppState.OnChange += OnAppStateChanged;
        ScheduleService.OnScheduleLoaded += OnScheduleDataChanged;
        BackgroundSyncService.OnUiTick += OnBackgroundUiTick;
        BackgroundSyncService.OnPollsUpdated += OnPollsUpdated;
        BackgroundSyncService.Start();

        // Natychmiastowe wyświetlenie danych z pamięci podręcznej bez czekania na sieć (0 ms delay)
        var cachedEvents = ScheduleService.GetAllEvents();
        if (cachedEvents.Any())
        {
            isSkeletonVisible = false;
            RecalculateScheduleView();
        }
        else
        {
            isSkeletonVisible = true;
        }

        if (BackgroundSyncService.HasCachedPollsForCurrentGroup())
        {
            ApplyPolls(BackgroundSyncService.LatestPolls);
        }

        LatestRelease = GitHubReleaseService.TryGetCachedRelease();
        if (LatestRelease != null)
        {
            isReleaseLoading = false;
        }

        // Asynchroniczne pobieranie danych, ankiet i changeloga w tle bez blokowania pierwszego renderu
        _ = LoadDataAsync();
        _ = LoadLatestReleaseAsync();
        _ = BackgroundSyncService.RefreshPollsNowAsync();

        await Task.CompletedTask;
    }

    private void OnBackgroundUiTick()
    {
        _ = InvokeAsync(() =>
        {
            try
            {
                RecalculateScheduleView();
                StateHasChanged();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Home] Background UI tick error: {ex.Message}");
            }
        });
    }

    private void OnPollsUpdated(IReadOnlyList<GroupPoll> polls)
    {
        _ = InvokeAsync(() =>
        {
            try
            {
                ApplyPolls(polls);
                StateHasChanged();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Home] OnPollsUpdated error: {ex.Message}");
            }
        });
    }

    private void OnScheduleDataChanged()
    {
        InvokeAsync(() =>
        {
            RecalculateScheduleView();
            StateHasChanged();
        });
    }

    private void OnAppStateChanged()
    {
        CurrentLang = AppState.Language;
        if (string.IsNullOrEmpty(AppState.GroupCode))
        {
            ActivePoll = null;
        }
        else
        {
            _ = BackgroundSyncService.RefreshPollsNowAsync();
        }
        InvokeAsync(() =>
        {
            RecalculateScheduleView();
            StateHasChanged();
        });
    }

    private async Task LoadDataAsync()
    {
        if (!ProfileService.IsLoaded)
        {
            _ = Task.Run(async () =>
            {
                try { await ProfileService.LoadProfileAsync(); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Home] LoadProfileAsync error: {ex.Message}"); }
            });
        }

        var thisMonday = ScheduleLogic.GetMondayOfWeek(DateTime.Today);

        var allEvents = ScheduleService.GetAllEvents();

        if (!allEvents.Any())
        {
            // Brak danych w pamięci podręcznej (np. po pierwszym logowaniu) -> pobieramy z USOS z widocznym skeletonem
            isSkeletonVisible = true;
            await InvokeAsync(StateHasChanged);

            try
            {
                await ScheduleService.EnsureDataLoadedAsync(UsosApiService, thisMonday, 35, force: true);
            }
            catch (UnauthorizedAccessException authEx)
            {
                Console.WriteLine($"[Home] Błąd autoryzacji USOS: {authEx.Message}");
                Layout?.ShowToast(ScheduleLogic.FormatUsosErrorMessage(authEx.Message, CurrentLang), MainLayout.ToastType.Error);
                UsosAuthService.NotifySessionExpired();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Home] Błąd pierwszego pobierania USOS: {ex.Message}");
            }
        }
        else
        {
            // Mamy dane w pamięci podręcznej urządzenia -> natychmiast pokazujemy bez opóźnień
            isSkeletonVisible = false;
            RecalculateScheduleView();
            await InvokeAsync(StateHasChanged);

            _ = Task.Run(async () =>
            {
                try
                {
                    await ScheduleService.SyncCloudEventsAsync();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Home] SyncCloudEventsAsync error: {ex.Message}");
                }
            });

            // Jeśli minęła ponad godzina od ostatniego pobrania, odświeżamy w tle
            _ = BackgroundSyncService.TriggerHourlyUsosRefreshIfNeededAsync();
        }

        // Pobranie ogłoszeń z Firebase
        try
        {
            var allAnnouncements = await AnnouncementService.GetAnnouncementsAsync();
            PriorityNews = AnnouncementLogic.FilterAndSort(allAnnouncements.Where(a => a.IsSystem), DateTime.Now);
            // W sekcji „Tablica ogłoszeń” pokazujemy wiadomości od starosty/wydziału (wykluczamy dev/system, bo są u góry)
            RecentAnnouncements = AnnouncementLogic.GetDashboardAnnouncements(allAnnouncements, DateTime.Now, 3);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Home] Błąd pobierania ogłoszeń: {ex.Message}");
        }

        RecalculateScheduleView();
        isSkeletonVisible = false;
        await InvokeAsync(StateHasChanged);
    }

    private void RecalculateScheduleView()
    {
        var allEvents = ScheduleLogic.IsChangesModeAvailable(AppState.GroupCode)
            ? ScheduleService.GetAllEvents()
            : ScheduleService.GetUsosWithPersonalEvents();
        if (!string.IsNullOrEmpty(_selectedLessonKey))
        {
            var relinked = allEvents.FirstOrDefault(e => ScheduleLogic.GetLessonKey(e) == _selectedLessonKey);
            if (relinked != null)
            {
                SelectedLesson = relinked;
            }
        }
        var now = DateTime.Now;

        OngoingEvent = allEvents.FirstOrDefault(e => !e.IsCanceled && e.Start <= now && e.End > now);

        var todayEvents = allEvents
            .Where(e => !e.IsCanceled && e.Start > now && e.Start.Date == now.Date)
            .OrderBy(e => e.Start)
            .ToList();
        UpcomingEvent = todayEvents.FirstOrDefault();

        var excluded = new List<Lesson>();
        if (OngoingEvent != null) excluded.Add(OngoingEvent);
        if (UpcomingEvent != null) excluded.Add(UpcomingEvent);

        UpcomingLessons = ScheduleLogic.GetDashboardUpcomingLessons(allEvents, now, excluded);
    }

    private int GetOngoingMinutes()
    {
        if (OngoingEvent == null) return 0;
        return Math.Max(0, (int)(DateTime.Now - OngoingEvent.Start).TotalMinutes);
    }

    private string GetCountdownText()
    {
        if (UpcomingEvent == null) return "";
        var diff = UpcomingEvent.Start - DateTime.Now;
        if (diff.TotalHours >= 1)
            return CurrentLang == "en-US" ? $"In {(int)diff.TotalHours}h {diff.Minutes}m" : $"Za {(int)diff.TotalHours}h {diff.Minutes}m";
        return CurrentLang == "en-US" ? $"In {Math.Max(1, diff.Minutes)}m" : $"Za {Math.Max(1, diff.Minutes)}m";
    }

    private string GetAccentClass(Lesson l) => ScheduleLogic.GetLessonAccentClass(l);

    private string GetTypePillClass(Lesson l) => ScheduleLogic.GetLessonTypePillClass(l.Type);

    private void NavigateToAnnouncements() => NavigationManager.NavigateTo("announcements");

    private async Task LoadLatestReleaseAsync()
    {
        try
        {
            LatestRelease = await GitHubReleaseService.GetLatestReleaseAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Home] LoadLatestReleaseAsync error: {ex.Message}");
        }
        finally
        {
            isReleaseLoading = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    private async Task OpenGitHubReleaseAsync(string? url)
    {
        try
        {
            var safeUrl = GitHubReleaseService.SanitizeReleaseUrl(url);
            await Launcher.Default.OpenAsync(new Uri(safeUrl));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Home] OpenGitHubReleaseAsync error: {ex.Message}");
        }
    }

    private void HandleNewsKeyDown(Microsoft.AspNetCore.Components.Web.KeyboardEventArgs e, AnnouncementItem news)
    {
        if (e.Key is "Enter" or " " or "Spacebar")
        {
            OpenNewsModal(news);
        }
    }

    private void OpenLessonModal(Lesson lesson)
    {
        SelectedLesson = lesson;
        _selectedLessonKey = ScheduleLogic.GetLessonKey(lesson);
        IsLessonModalOpen = true;
    }
    private void OpenNewsModal(AnnouncementItem item) { SelectedAnnouncement = item; IsNewsModalOpen = true; }

    private void OpenMoveModal()
    {
        if (SelectedLesson != null)
        {
            var initial = ScheduleLogic.ResolveInitialMoveDateTime(SelectedLesson, DateTime.Now);
            moveDate = initial.Date;
            moveStartTime = initial.Start;
            moveEndTime = initial.End;
        }
        IsLessonModalOpen = false;
        IsMoveModalOpen = true;
    }

    private void OpenRoomModal()
    {
        if (SelectedLesson != null)
        {
            newRoom = SelectedLesson.Place ?? "";
        }
        IsLessonModalOpen = false;
        IsRoomModalOpen = true;
    }

    private void CloseModals()
    {
        IsLessonModalOpen = false;
        IsNewsModalOpen = false;
        IsMoveModalOpen = false;
        IsRoomModalOpen = false;
        _selectedLessonKey = null;
    }

    private async Task ToggleCancelLesson()
    {
        if (SelectedLesson != null)
        {
            if (SelectedLesson.IsCanceled)
            {
                await ScheduleService.RestoreLessonAsync(SelectedLesson);
            }
            else
            {
                await ScheduleService.CancelLessonAsync(SelectedLesson);
            }
            await LoadDataAsync();
        }
    }

    private async Task ActionMove((DateOnly Date, TimeOnly Start, TimeOnly End) request)
    {
        moveDate = request.Date;
        moveStartTime = request.Start;
        moveEndTime = request.End;

        if (SelectedLesson != null)
        {
            var newStart = request.Date.ToDateTime(request.Start);
            var newEnd = request.Date.ToDateTime(request.End);

            if (newEnd <= newStart)
            {
                Layout?.ShowToast(CurrentLang == "en-US" ? "End time must be after start time!" : "Godzina zakończenia musi być późniejsza niż start!", MainLayout.ToastType.Warning);
                return;
            }

            await ScheduleService.RescheduleLessonAsync(SelectedLesson, newStart, newEnd);
            Layout?.ShowToast(CurrentLang == "en-US" ? "Class rescheduled." : "Termin zajęć został przesunięty.", MainLayout.ToastType.Success);
            CloseModals();
            await LoadDataAsync();
        }
    }

    private async Task ActionRoom(string room)
    {
        newRoom = room;
        if (SelectedLesson != null && !string.IsNullOrWhiteSpace(room))
        {
            await ScheduleService.ChangeRoomAsync(SelectedLesson, room);
            CloseModals();
            await LoadDataAsync();
        }
    }

    private async Task ActionRemoveTaskOrExam(bool isExam)
    {
        if (SelectedLesson == null) return;
        bool removed = await ScheduleService.RemoveTaskOrExamAsync(SelectedLesson, isExam);
        if (!removed)
        {
            Layout?.ShowToast(
                CurrentLang == "en-US"
                    ? "You do not have permission to delete a group entry."
                    : "Brak uprawnień do usunięcia wpisu grupowego starosty.",
                MainLayout.ToastType.Warning);
            return;
        }

        Layout?.ShowToast(
            isExam
                ? (CurrentLang == "en-US" ? "Exam removed." : "Kolokwium zostało usunięte.")
                : (CurrentLang == "en-US" ? "Task removed." : "Zadanie zostało usunięte."),
            MainLayout.ToastType.Info);
        await LoadDataAsync();
        AppState.NotifyStateChanged();
    }

    private async Task ActionDelete()
    {
        if (SelectedLesson != null)
        {
            bool isPersonalCustomEvent = SelectedLesson.IsPersonal || SelectedLesson.Type == "WŁASNE";
            if (!isPersonalCustomEvent && !AppState.HasManagementPrivileges)
            {
                Layout?.ShowToast(
                    CurrentLang == "en-US"
                        ? "Only Starosta or Admin can delete group events."
                        : "Tylko Starosta lub Admin może usunąć wydarzenie grupowe.",
                    MainLayout.ToastType.Warning);
                return;
            }

            await ScheduleService.DeleteCustomEventAsync(SelectedLesson);
            CloseModals();
            await LoadDataAsync();
            AppState.NotifyStateChanged();
            Layout?.ShowToast(CurrentLang == "en-US" ? "Event deleted." : "Wydarzenie zostało usunięte.", MainLayout.ToastType.Info);
        }
    }

    private void OpenNotesForLesson()
    {
        if (SelectedLesson != null)
        {
            CloseModals();
            NavigationManager.NavigateTo("/notes");
        }
    }

    private async Task DeleteAnnouncement()
    {
        if (SelectedAnnouncement != null)
        {
            bool isProtected = SelectedAnnouncement.IsSystem;
            if (AppState.HasManagementPrivileges && !isProtected)
            {
                await AnnouncementService.DeleteAnnouncementAsync(SelectedAnnouncement);
                Layout?.ShowToast(CurrentLang == "en-US" ? "Announcement deleted." : "Ogłoszenie zostało usunięte.", MainLayout.ToastType.Warning);
            }
            CloseModals();
            await LoadDataAsync();
        }
    }

    private void ApplyPolls(IReadOnlyList<GroupPoll> polls)
    {
        if (string.IsNullOrEmpty(AppState.GroupCode))
        {
            ActivePoll = null;
            return;
        }

        try
        {
            ActivePoll = polls.FirstOrDefault(p => !p.IsClosed);
            NotificationService.ProcessIncomingGroupPolls(AppState.GroupCode, polls);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Home] Błąd ApplyPolls: {ex.Message}");
        }
    }

    private async Task VoteInPollAsync(int optionIndex)
    {
        if (ActivePoll == null) return;
        string myAlbum = FirebaseService.ResolveCurrentUserUid(ProfileService.StudentNumber);
        if (string.IsNullOrEmpty(myAlbum))
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "Please sign in to vote!" : "Zaloguj się, aby oddać głos!", MainLayout.ToastType.Warning);
            return;
        }

        string safeAlbum = FirebaseService.SanitizeKey(myAlbum.Trim());
        if (ActivePoll.Votes == null) ActivePoll.Votes = new Dictionary<string, int>();
        ActivePoll.Votes[safeAlbum] = optionIndex;
        StateHasChanged();

        bool success = await FirebaseService.VoteGroupPollAsync(AppState.GroupCode, ActivePoll.Id, myAlbum, optionIndex);
        if (success)
        {
            HapticHelper.TriggerSuccess();
            Layout?.ShowToast(CurrentLang == "en-US" ? "Vote recorded!" : "Twój głos został zapisany!", MainLayout.ToastType.Success);
        }
    }

    public void Dispose()
    {
        BackgroundSyncService.OnUiTick -= OnBackgroundUiTick;
        BackgroundSyncService.OnPollsUpdated -= OnPollsUpdated;
        AppState.OnChange -= OnAppStateChanged;
        ScheduleService.OnScheduleLoaded -= OnScheduleDataChanged;
    }
}
