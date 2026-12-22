using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Microsoft.Maui.Networking;
using Portal_Studenta.Components.Layout;
using Portal_Studenta.Components.Schedule;
using Portal_Studenta.Models;
using Portal_Studenta.Services;

namespace Portal_Studenta.Components.Pages;

public partial class Schedule : ComponentBase, IDisposable
{
    [Inject] public ScheduleService ScheduleService { get; set; } = default!;
    [Inject] public IJSRuntime JS { get; set; } = default!;
    [Inject] public AppState AppState { get; set; } = default!;
    [Inject] public UsosApiService UsosApiService { get; set; } = default!;
    [Inject] public CalendarExportService CalendarExportService { get; set; } = default!;
    [Inject] public NavigationManager Navigation { get; set; } = default!;
    [Inject] public BackgroundSyncService BackgroundSyncService { get; set; } = default!;

    // ŁĄCZNIK Z SYSTEMEM TOASTÓW Z MAINLAYOUT
    [CascadingParameter] public MainLayout? Layout { get; set; }

    private bool isLoading = true; // Flaga ekranu ładowania
    private bool isGodModeLoading = false; // Flaga ładowania trybu God Mode
    private bool IsGodMode = false;
    private string CurrentLang = "pl-PL";

    private DateTime CurrentWeekStart;

    private bool IsEvenWeek => AppState.IsWeekEven(CurrentWeekStart);

    private bool _hadGroup = false;
    private bool ShowModified = true;
    private bool HasGroup => ScheduleLogic.IsChangesModeAvailable(AppState.GroupCode);
    private bool EffectiveShowModified => ScheduleLogic.ResolveEffectiveShowModified(ShowModified, AppState.GroupCode);

    private bool ShouldDisplayExamBadge(Lesson ev)
        => EffectiveShowModified || (!HasGroup && !ev.IsExamGlobal);

    private bool ShouldDisplayTaskBadge(Lesson ev)
        => EffectiveShowModified || (!HasGroup && !ev.IsTaskGlobal);

    private string CurrentView = "List";

    private const int CalendarHeaderHeight = 38;

    private bool isFitToScreen = true;
    private int customFitHourHeight = 0;

    private int CalendarHourHeight
    {
        get
        {
            if (customFitHourHeight > 0) return customFitHourHeight;
            if (isFitToScreen)
            {
                int totalHours = Math.Max(1, EndHour - StartHour);
                if (totalHours <= 9) return 48;
                if (totalHours <= 10) return 44;
                if (totalHours <= 11) return 40;
                if (totalHours <= 12) return 37;
                return 34;
            }
            return 56;
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (CurrentView == "Calendar" && isFitToScreen)
        {
            try
            {
                int h = await JS.InvokeAsync<int>("getCalendarFitHourHeight", Math.Max(1, EndHour - StartHour));
                if (h > 0 && h != customFitHourHeight)
                {
                    customFitHourHeight = h;
                    StateHasChanged();
                }
            }
            catch
            {
                // Ignoruj błędy interop w środowisku testowym lub przed podpięciem WebView
            }
        }
    }

    private List<Lesson> LessonsInWeek = new();
    private int StartHour = 8;
    private int EndHour = 18;
    private int DaysToDisplay = 5;
    private List<int> VisibleDayIndices = new() { 0, 1, 2, 3, 4 };
    private int? SelectedMobileDayIndex = null;
    private bool IsExportModalOpen = false;

    private int? GetTodayIndex()
    {
        var today = DateTime.Today;
        var weekStart = CurrentWeekStart.Date;
        if (today >= weekStart && today < weekStart.AddDays(7))
        {
            int diff = (int)today.DayOfWeek - (int)DayOfWeek.Monday;
            if (diff < 0) diff = 6; // Niedziela
            if (VisibleDayIndices.Contains(diff)) return diff;
        }
        return null;
    }

    private void SwitchToList() => CurrentView = "List";
    private void SwitchToGrid() => CurrentView = "Grid";

    private void SwitchToCalendar()
    {
        HapticHelper.TriggerClick();
        CurrentView = "Calendar";
        customFitHourHeight = 0;
    }

    private void SelectMobileDay(int index)
    {
        HapticHelper.TriggerSelection();
        // W widoku listy ponowne kliknięcie przełącza na cały tydzień
        SelectedMobileDayIndex = (SelectedMobileDayIndex == index) ? null : index;
    }

    private void SelectAllDays()
    {
        HapticHelper.TriggerSelection();
        SelectedMobileDayIndex = null;
    }

    private bool IsLessonModalOpen = false;
    private Lesson? SelectedLesson;
    private string? _selectedLessonKey;
    private bool IsAddEventModalOpen = false;
    private bool IsTaskExamModalOpen = false;
    private string TaskType = "";
    private bool IsMoveModalOpen = false;
    private bool IsRoomModalOpen = false;
    private bool isModalActionInProgress = false;

    private bool isOffline = false;
    private string? scheduleErrorMessage = null;
    private bool hasAuthError = false;

    private bool IsCurrentWeek
    {
        get
        {
            return CurrentWeekStart.Date == ScheduleLogic.GetMondayOfWeek(DateTime.Today);
        }
    }

    private async Task JumpToToday()
    {
        HapticHelper.TriggerClick();
        CurrentWeekStart = ScheduleLogic.GetMondayOfWeek(DateTime.Today);
        await LoadWeekDataAsync();
        SelectedMobileDayIndex = GetTodayIndex();
        StateHasChanged();
    }

    private async Task ForceRefreshScheduleAsync()
    {
        if (isLoading) return;
        HapticHelper.TriggerClick();
        scheduleErrorMessage = null;
        hasAuthError = false;
        await LoadWeekDataAsync(force: true);
        if (string.IsNullOrEmpty(scheduleErrorMessage))
        {
            HapticHelper.TriggerSuccess();
            Layout?.ShowToast(CurrentLang == "en-US" ? "Timetable updated from USOS." : "Plan zajęć zaktualizowany z USOS.", MainLayout.ToastType.Success);
        }
    }

    private void NavigateToLogin()
    {
        UsosAuthService.NotifySessionExpired();
        Navigation.NavigateTo("/login", true);
    }

    private void OnConnectivityChanged(object? sender, ConnectivityChangedEventArgs e)
    {
        var wasOffline = isOffline;
        isOffline = e.NetworkAccess != NetworkAccess.Internet;
        if (wasOffline != isOffline)
        {
            if (isOffline)
            {
                HapticHelper.TriggerWarning();
            }
            InvokeAsync(StateHasChanged);
        }
    }

    protected override async Task OnInitializedAsync()
    {
        CurrentLang = AppState.Language;
        _hadGroup = HasGroup;
        ShowModified = _hadGroup;
        CurrentWeekStart = ScheduleLogic.GetMondayOfWeek(DateTime.Today);
        CurrentView = "List";
        RecalculateWeekMetrics();
        SelectedMobileDayIndex = GetTodayIndex(); // Na liście domyślnie zaznaczony dzisiejszy dzień (o ile widoczny)

        AppState.OnChange += OnAppStateChanged;
        ScheduleService.OnScheduleLoaded += OnScheduleDataChanged;

        try
        {
            isOffline = Connectivity.Current.NetworkAccess != NetworkAccess.Internet;
            Connectivity.Current.ConnectivityChanged += OnConnectivityChanged;
        }
        catch
        {
            // Ignoruj na platformach bez monitoringu sieci
        }

        BackgroundSyncService.OnMinuteTick += OnMinuteTick;
        BackgroundSyncService.Start();

        await LoadWeekDataAsync();
    }

    private void OnMinuteTick()
    {
        _ = InvokeAsync(() =>
        {
            try
            {
                StateHasChanged();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Schedule] Minute tick error: {ex.Message}");
            }
        });
    }

    private void OnScheduleDataChanged()
    {
        InvokeAsync(() =>
        {
            RecalculateWeekMetrics();
            StateHasChanged();
        });
    }

    private void OnAppStateChanged()
    {
        CurrentLang = AppState.Language;
        bool nowHasGroup = HasGroup;
        if (!nowHasGroup)
        {
            ShowModified = false;
        }
        else if (!_hadGroup && nowHasGroup)
        {
            ShowModified = true;
        }
        _hadGroup = nowHasGroup;

        InvokeAsync(() =>
        {
            RecalculateWeekMetrics();
            StateHasChanged();
        });
    }

    private async Task OnGodModeToggled()
    {
        if (IsGodMode && !AppState.HasManagementPrivileges)
        {
            IsGodMode = false;
            StateHasChanged();
            return;
        }

        if (!IsGodMode)
        {
            isGodModeLoading = false;
            isLoading = false;
            RecalculateWeekMetrics();
            StateHasChanged();
            return;
        }

        isGodModeLoading = true;
        isLoading = true;
        StateHasChanged();

        try
        {
            await LoadWeekDataAsync(force: true);
        }
        finally
        {
            isGodModeLoading = false;
            isLoading = false;
            RecalculateWeekMetrics();
            StateHasChanged();
        }
    }

    private async Task LoadWeekDataAsync(bool force = false)
    {
        scheduleErrorMessage = null;
        hasAuthError = false;
        try
        {
            var weekEnd = CurrentWeekStart.AddDays(7);
            var prepared = ScheduleService.GetPreparedData(IsGodMode);
            bool hasAnyLessons = prepared.Any();
            bool hasWeekLessons = prepared.Any(l => l.Start >= CurrentWeekStart && l.Start < weekEnd);

            bool isFresh = IsGodMode
                ? ScheduleService.IsGodModeFresh(CurrentWeekStart, 7)
                : ScheduleService.IsCacheFresh;

            // Jeśli mamy dane na ten tydzień w pamięci i są świeże oraz nie wymuszono:
            if (hasWeekLessons && isFresh && !force)
            {
                isLoading = false;
                RecalculateWeekMetrics();
                StateHasChanged();
                return;
            }

            // Jeśli nie ma danych dla tego tygodnia w pamięci/cache:
            if (!hasWeekLessons)
            {
                isLoading = true;
                StateHasChanged();

                // Jeśli pamięć podręczna jest całkowicie pusta (np. po wyczyszczeniu danych) lub wymuszono:
                // Pobieramy 35 dni (5 tygodni), aby zapełnić cały miesiąc!
                int daysToFetch = (!hasAnyLessons || force) ? 35 : 14;
                var fetchStart = (!hasAnyLessons || force) ? CurrentWeekStart.AddDays(-7) : CurrentWeekStart;

                await ScheduleService.EnsureDataLoadedAsync(UsosApiService, fetchStart, daysToFetch, force: force, godMode: IsGodMode);
                RecalculateWeekMetrics();
            }
            else
            {
                // Mamy dane w pamięci podręcznej, ale minął czas ważności lub wymuszono:
                // Natychmiast pokazujemy lokalne dane, a w tle odświeżamy
                isLoading = false;
                RecalculateWeekMetrics();
                StateHasChanged();

                int daysToFetch = force ? 35 : 7;
                var fetchStart = force ? CurrentWeekStart.AddDays(-7) : CurrentWeekStart;

                await ScheduleService.EnsureDataLoadedAsync(UsosApiService, fetchStart, daysToFetch, force: force, godMode: IsGodMode);
                RecalculateWeekMetrics();
            }
        }
        catch (UnauthorizedAccessException authEx)
        {
            hasAuthError = true;
            scheduleErrorMessage = ScheduleLogic.FormatUsosErrorMessage(authEx.Message, CurrentLang);
            Console.WriteLine($"[Schedule] Błąd autoryzacji USOS: {FirebaseSecurityHelper.FormatSafeError(authEx)}");
            Layout?.ShowToast(scheduleErrorMessage, MainLayout.ToastType.Error);
            UsosAuthService.NotifySessionExpired();
        }
        catch (Exception ex)
        {
            scheduleErrorMessage = ScheduleLogic.FormatUsosErrorMessage(ex.Message, CurrentLang);
            Console.WriteLine($"[Schedule] Błąd pobierania planu: {FirebaseSecurityHelper.FormatSafeError(ex)}");
            Layout?.ShowToast(scheduleErrorMessage, MainLayout.ToastType.Warning);
        }
        finally
        {
            isLoading = false;
            RecalculateWeekMetrics();
            StateHasChanged();
        }
    }

    private async Task NextWeek()
    {
        HapticHelper.TriggerClick();
        CurrentWeekStart = CurrentWeekStart.AddDays(7);
        await LoadWeekDataAsync();
    }

    private async Task PrevWeek()
    {
        HapticHelper.TriggerClick();
        CurrentWeekStart = CurrentWeekStart.AddDays(-7);
        await LoadWeekDataAsync();
    }

    private string GetLockedChangesTooltip() => CurrentLang == "en-US"
        ? "Join a Starosta group in Profile to view group changes"
        : "Dołącz do grupy Starosty w Profilu, aby widzieć zmiany grupowe";

    private void HandleLockedChangesClick()
    {
        if (!HasGroup)
        {
            Layout?.ShowToast(GetLockedChangesTooltip(), MainLayout.ToastType.Info);
        }
    }

    private void SetShowModified(bool show)
    {
        if (show && !HasGroup)
        {
            ShowModified = false;
            Layout?.ShowToast(GetLockedChangesTooltip(), MainLayout.ToastType.Info);
            return;
        }
        if (ShowModified == show) return;
        ShowModified = show;
        RecalculateWeekMetrics();
        StateHasChanged();
    }

    private List<Lesson> GetActiveSourceLessons()
    {
        if (EffectiveShowModified)
        {
            return ScheduleService.GetAllEvents(IsGodMode);
        }
        if (!HasGroup)
        {
            return ScheduleService.GetUsosWithPersonalEvents(IsGodMode);
        }
        return ScheduleService.GetPreparedData(IsGodMode);
    }

    private void RecalculateWeekMetrics()
    {
        bool effModified = EffectiveShowModified;
        var allData = GetActiveSourceLessons();
        if (!string.IsNullOrEmpty(_selectedLessonKey))
        {
            var relinked = allData.FirstOrDefault(l => ScheduleLogic.GetLessonKey(l) == _selectedLessonKey);
            if (relinked != null)
            {
                SelectedLesson = relinked;
            }
        }
        LessonsInWeek = allData.Where(l =>
        {
            var effStart = effModified ? l.Start : (l.OriginalStart != default ? l.OriginalStart : l.Start);
            var effEnd = effModified ? l.End : (l.OriginalEnd != default ? l.OriginalEnd : l.End);
            return effEnd >= CurrentWeekStart && effStart < CurrentWeekStart.AddDays(7);
        }).ToList();

        VisibleDayIndices = ScheduleLogic.GetVisibleWeekDayIndices(LessonsInWeek, CurrentWeekStart, effModified);
        DaysToDisplay = VisibleDayIndices.Count > 0 ? VisibleDayIndices[^1] + 1 : 5;
        SelectedMobileDayIndex = ScheduleLogic.ResolveSelectedDayIndex(
            SelectedMobileDayIndex,
            VisibleDayIndices,
            LessonsInWeek,
            CurrentWeekStart,
            effModified);

        if (LessonsInWeek.Any())
        {
            var minH = LessonsInWeek.Min(l => effModified ? l.Start.Hour : (l.OriginalStart != default ? l.OriginalStart.Hour : l.Start.Hour));

            var maxH = LessonsInWeek.Max(l =>
            {
                var s = effModified ? l.Start : (l.OriginalStart != default ? l.OriginalStart : l.Start);
                var e = effModified ? l.End : (l.OriginalEnd != default ? l.OriginalEnd : l.End);
                if (e.Date > s.Date || e.Hour == 0 || e.Hour < s.Hour) return 18;
                int endH = e.Minute > 0 ? e.Hour + 1 : e.Hour;
                return Math.Max(s.Hour, endH);
            });

            StartHour = Math.Max(0, Math.Min(8, minH));
            EndHour = Math.Min(23, Math.Max(18, maxH));
        }
        else
        {
            StartHour = 8;
            EndHour = 18;
        }
    }

    private IEnumerable<Lesson> GetLessonsForDay(DateTime date)
    {
        bool effModified = EffectiveShowModified;
        var source = GetActiveSourceLessons();
        if (!effModified)
        {
            return source
                .Where(l => ((l.OriginalStart != default ? l.OriginalStart.Date : l.Start.Date) <= date.Date &&
                             (l.OriginalEnd != default ? l.OriginalEnd.Date : l.End.Date) >= date.Date))
                .OrderBy(l => l.OriginalStart != default ? l.OriginalStart : l.Start);
        }
        return source
            .Where(l => l.Start.Date <= date.Date && l.End.Date >= date.Date)
            .OrderBy(l => l.Start);
    }

    private List<ScheduleLogic.CalendarEventSlice> GetCalendarEvents(DateTime date)
    {
        bool effModified = EffectiveShowModified;
        var lessons = GetLessonsForDay(date);
        var slices = lessons
            .Select(l => ScheduleLogic.SliceLessonForDay(l, date, StartHour, EndHour, effModified))
            .Where(s => s != null)
            .Select(s => s!)
            .ToList();

        return ScheduleLogic.CalculateEventLayout(slices);
    }

    private string GetAccentClass(Lesson l) => ScheduleLogic.GetLessonAccentClass(l);

    private string GetTypePillClass(Lesson l) => ScheduleLogic.GetLessonTypePillClass(l.Type);

    private string GetCalendarEventCssClass(Lesson l, bool isHighPriority)
        => ScheduleLogic.GetCalendarEventCssClass(l.Type, isHighPriority, l.IsPersonal);

    private string GetBorderColor(Lesson l) => ScheduleLogic.GetLessonBorderColor(l);

    private string GetDayName(DayOfWeek day) => CurrentLang == "en-US" ? day switch
    {
        DayOfWeek.Monday => "Monday",
        DayOfWeek.Tuesday => "Tuesday",
        DayOfWeek.Wednesday => "Wednesday",
        DayOfWeek.Thursday => "Thursday",
        DayOfWeek.Friday => "Friday",
        DayOfWeek.Saturday => "Saturday",
        DayOfWeek.Sunday => "Sunday",
        _ => ""
    } : day switch
    {
        DayOfWeek.Monday => "Poniedziałek",
        DayOfWeek.Tuesday => "Wtorek",
        DayOfWeek.Wednesday => "Środa",
        DayOfWeek.Thursday => "Czwartek",
        DayOfWeek.Friday => "Piątek",
        DayOfWeek.Saturday => "Sobota",
        DayOfWeek.Sunday => "Niedziela",
        _ => ""
    };

    private string GetDayNameShort(DayOfWeek day) => CurrentLang == "en-US" ? day switch
    {
        DayOfWeek.Monday => "Mon",
        DayOfWeek.Tuesday => "Tue",
        DayOfWeek.Wednesday => "Wed",
        DayOfWeek.Thursday => "Thu",
        DayOfWeek.Friday => "Fri",
        DayOfWeek.Saturday => "Sat",
        DayOfWeek.Sunday => "Sun",
        _ => ""
    } : day switch
    {
        DayOfWeek.Monday => "Pon",
        DayOfWeek.Tuesday => "Wto",
        DayOfWeek.Wednesday => "Śro",
        DayOfWeek.Thursday => "Czw",
        DayOfWeek.Friday => "Pią",
        DayOfWeek.Saturday => "Sob",
        DayOfWeek.Sunday => "Nie",
        _ => ""
    };

    private void OpenLessonModal(Lesson lesson)
    {
        HapticHelper.TriggerSelection();
        SelectedLesson = lesson;
        _selectedLessonKey = ScheduleLogic.GetLessonKey(lesson);
        IsLessonModalOpen = true;
    }

    private void OpenAddEventModal() => IsAddEventModalOpen = true;
    private void OpenTaskModal() { TaskType = "Zadanie"; IsLessonModalOpen = false; IsTaskExamModalOpen = true; }
    private void OpenExamModal() { TaskType = "Kolokwium"; IsLessonModalOpen = false; IsTaskExamModalOpen = true; }

    private void OpenNotesForLesson()
    {
        if (SelectedLesson != null)
        {
            CloseModals();
            Navigation.NavigateTo("/notes");
        }
    }

    private void OpenMoveModal()
    {
        if (SelectedLesson != null && SelectedLesson.End < DateTime.Now)
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "Cannot modify classes that have already passed!" : "Nie można modyfikować zajęć, które już się odbyły!", MainLayout.ToastType.Warning);
            return;
        }
        IsLessonModalOpen = false;
        IsMoveModalOpen = true;
    }

    private void OpenRoomModal()
    {
        if (SelectedLesson != null && SelectedLesson.End < DateTime.Now)
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "Cannot modify classes that have already passed!" : "Nie można modyfikować zajęć, które już się odbyły!", MainLayout.ToastType.Warning);
            return;
        }
        IsLessonModalOpen = false;
        IsRoomModalOpen = true;
    }

    private void OpenExportModal() => IsExportModalOpen = true;

    private void CloseModals()
    {
        IsLessonModalOpen = false;
        IsAddEventModalOpen = false;
        IsTaskExamModalOpen = false;
        IsMoveModalOpen = false;
        IsRoomModalOpen = false;
        IsExportModalOpen = false;
        _selectedLessonKey = null;
        RecalculateWeekMetrics();
    }

    private async Task ExecuteCalendarExport(ScheduleExportRequest request)
    {
        var prepared = ScheduleService.GetPreparedData();
        IEnumerable<Lesson> lessonsToExport = request.Scope == "week"
            ? prepared.Where(l => l.Start >= CurrentWeekStart && l.Start < CurrentWeekStart.AddDays(7))
            : prepared;

        if (!lessonsToExport.Any())
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "No classes to export in selected range." : "Brak zajęć do wyeksportowania w wybranym zakresie.", MainLayout.ToastType.Warning);
            return;
        }

        try
        {
            await CalendarExportService.ExportToSystemCalendarAsync(lessonsToExport, request.WithAlarms);
            CloseModals();
            Layout?.ShowToast(CurrentLang == "en-US" ? "Opening Calendar..." : "Otwieranie Kalendarza...", MainLayout.ToastType.Success);
        }
        catch (Exception ex)
        {
            Layout?.ShowToast($"Błąd eksportu: {ex.Message}", MainLayout.ToastType.Error);
        }
    }

    private async Task ExecuteShareIcs(ScheduleExportRequest request)
    {
        var prepared = ScheduleService.GetPreparedData();
        IEnumerable<Lesson> lessonsToExport = request.Scope == "week"
            ? prepared.Where(l => l.Start >= CurrentWeekStart && l.Start < CurrentWeekStart.AddDays(7))
            : prepared;

        if (!lessonsToExport.Any())
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "No classes to export." : "Brak zajęć do wyeksportowania.", MainLayout.ToastType.Warning);
            return;
        }

        try
        {
            await CalendarExportService.ShareIcsFileAsync(lessonsToExport, request.WithAlarms);
            CloseModals();
        }
        catch (Exception ex)
        {
            Layout?.ShowToast($"Błąd: {ex.Message}", MainLayout.ToastType.Error);
        }
    }

    private async Task ActionSaveEvent(ScheduleAddEventRequest request)
    {
        if (isModalActionInProgress) return;
        if (string.IsNullOrWhiteSpace(request.Title))
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "Please enter event title!" : "Podaj tytuł wydarzenia!", MainLayout.ToastType.Warning);
            return;
        }

        if (request.End <= request.Start)
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "End time must be after start time!" : "Godzina zakończenia musi być późniejsza niż godzina rozpoczęcia!", MainLayout.ToastType.Warning);
            return;
        }

        isModalActionInProgress = true;
        try
        {
            bool isGlobal = request.IsGlobal && AppState.HasManagementPrivileges;
            var newEvent = new Lesson
            {
                Id = ScheduleLogic.GenerateUniqueEventId(ScheduleService.CustomEvents.Select(c => c.Id)),
                Title = request.Title,
                Desc = request.Desc,
                Start = request.Start,
                End = request.End,
                OriginalStart = request.Start,
                OriginalEnd = request.End,
                Place = string.IsNullOrWhiteSpace(request.Place) ? "Brak miejsca" : request.Place,
                OriginalPlace = string.IsNullOrWhiteSpace(request.Place) ? "Brak miejsca" : request.Place,
                Type = isGlobal ? "STAR" : "WŁASNE",
                IsPersonal = !isGlobal,
                Group = isGlobal ? "ALL" : "JA",
                Person = isGlobal ? (AppState.IsStarosta ? "Starosta" : "Admin") : "Ja",
                IsHighPriority = request.IsImportant
            };

            await ScheduleService.AddCustomEventAsync(newEvent);
            HapticHelper.TriggerSuccess();

            Layout?.ShowToast(isGlobal
                ? (CurrentLang == "en-US" ? "Cohort event published to cloud!" : "Opublikowano wydarzenie rocznika w chmurze!")
                : (CurrentLang == "en-US" ? "Personal event saved and synced across devices!" : "Zapisano własne wydarzenie (zsynchronizowano z chmurą)!"));
            CloseModals();
            RecalculateWeekMetrics();
            StateHasChanged();
            AppState.NotifyStateChanged();
        }
        finally
        {
            isModalActionInProgress = false;
        }
    }

    private async Task ActionSaveTask(ScheduleTaskExamRequest request)
    {
        if (isModalActionInProgress) return;
        if (SelectedLesson != null)
        {
            isModalActionInProgress = true;
            try
            {
                bool isExam = (TaskType == "Kolokwium");
                string details = $"{request.Title}\n{request.Desc}".Trim();
                bool publishAsGlobal = request.IsGlobal && AppState.HasManagementPrivileges;
                bool saved = await ScheduleService.AddTaskOrExamAsync(SelectedLesson, isExam, details, publishAsGlobal);
                if (!saved)
                {
                    Layout?.ShowToast(
                        CurrentLang == "en-US"
                            ? "Cannot publish to group — verify group membership and permissions."
                            : "Nie można opublikować dla grupy — sprawdź przynależność do grupy i uprawnienia.",
                        MainLayout.ToastType.Warning);
                    return;
                }

                HapticHelper.TriggerSuccess();

                string msg = publishAsGlobal
                    ? (CurrentLang == "en-US" ? $"Published for the whole group ({SelectedLesson.Title})." : "Opublikowano dla całej grupy.")
                    : (CurrentLang == "en-US" ? $"Saved privately (only for me) on {SelectedLesson.Title}." : "Zapisano prywatnie (tylko dla mnie).");
                Layout?.ShowToast(msg, MainLayout.ToastType.Success);
                RecalculateWeekMetrics();
                StateHasChanged();
                AppState.NotifyStateChanged();
                CloseModals();
            }
            finally
            {
                isModalActionInProgress = false;
            }
        }
        else
        {
            CloseModals();
        }
    }

    private async Task ActionRemoveTaskOrExam(bool isExam)
    {
        if (isModalActionInProgress || SelectedLesson == null) return;
        isModalActionInProgress = true;
        try
        {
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

            HapticHelper.TriggerWarning();
            Layout?.ShowToast(
                isExam
                    ? (CurrentLang == "en-US" ? "Exam removed." : "Kolokwium zostało usunięte.")
                    : (CurrentLang == "en-US" ? "Task removed." : "Zadanie zostało usunięte."),
                MainLayout.ToastType.Info);
            RecalculateWeekMetrics();
            StateHasChanged();
            AppState.NotifyStateChanged();
        }
        finally
        {
            isModalActionInProgress = false;
        }
    }

    private async Task ActionCancel()
    {
        if (isModalActionInProgress || !AppState.HasManagementPrivileges) return;
        if (SelectedLesson != null)
        {
            if (SelectedLesson.End < DateTime.Now)
            {
                Layout?.ShowToast(CurrentLang == "en-US" ? "Cannot modify classes that have already passed!" : "Nie można modyfikować zajęć, które już się odbyły!", MainLayout.ToastType.Warning);
                return;
            }
            isModalActionInProgress = true;
            try
            {
                if (SelectedLesson.IsCanceled)
                {
                    await ScheduleService.RestoreLessonAsync(SelectedLesson);
                    HapticHelper.TriggerSuccess();
                    Layout?.ShowToast(CurrentLang == "en-US" ? "Class restored." : "Przywrócono zajęcia.", MainLayout.ToastType.Success);
                }
                else
                {
                    await ScheduleService.CancelLessonAsync(SelectedLesson);
                    HapticHelper.TriggerWarning();
                    Layout?.ShowToast(CurrentLang == "en-US" ? "Class cancelled!" : "Odwołano zajęcia!", MainLayout.ToastType.Warning);
                }
                RecalculateWeekMetrics();
                StateHasChanged();
                AppState.NotifyStateChanged();
                CloseModals();
            }
            finally
            {
                isModalActionInProgress = false;
            }
        }
        else
        {
            CloseModals();
        }
    }

    private async Task ActionDelete()
    {
        if (isModalActionInProgress) return;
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

            isModalActionInProgress = true;
            try
            {
                await ScheduleService.DeleteCustomEventAsync(SelectedLesson);
                SelectedLesson = null;
                HapticHelper.TriggerWarning();
                Layout?.ShowToast(CurrentLang == "en-US" ? "Event deleted from calendar." : "Wydarzenie zostało usunięte z kalendarza.", MainLayout.ToastType.Warning);
                CloseModals();
                StateHasChanged();
                AppState.NotifyStateChanged();
            }
            finally
            {
                isModalActionInProgress = false;
            }
        }
        else
        {
            CloseModals();
        }
    }

    private async Task ActionMove(ScheduleMoveRequest request)
    {
        if (isModalActionInProgress || !AppState.HasManagementPrivileges) return;
        if (SelectedLesson != null)
        {
            if (request.NewEnd <= request.NewStart)
            {
                Layout?.ShowToast(CurrentLang == "en-US" ? "End time must be after start time!" : "Godzina zakończenia musi być późniejsza niż start!", MainLayout.ToastType.Warning);
                return;
            }

            isModalActionInProgress = true;
            try
            {
                await ScheduleService.RescheduleLessonAsync(SelectedLesson, request.NewStart, request.NewEnd);
                HapticHelper.TriggerSuccess();

                Layout?.ShowToast(CurrentLang == "en-US" ? "Class rescheduled." : "Termin zajęć został przesunięty.", MainLayout.ToastType.Success);
                RecalculateWeekMetrics();
                StateHasChanged();
                AppState.NotifyStateChanged();
                CloseModals();
            }
            finally
            {
                isModalActionInProgress = false;
            }
        }
        else
        {
            CloseModals();
        }
    }

    private async Task ActionRoom(ScheduleRoomRequest request)
    {
        if (isModalActionInProgress || !AppState.HasManagementPrivileges) return;
        if (SelectedLesson != null && !string.IsNullOrWhiteSpace(request.NewRoom))
        {
            isModalActionInProgress = true;
            try
            {
                bool allFuture = (request.Scope == "all");
                int affected = await ScheduleService.ChangeRoomAsync(SelectedLesson, request.NewRoom.Trim(), allFutureSemesterClasses: allFuture);
                HapticHelper.TriggerSuccess();

                if (allFuture)
                {
                    Layout?.ShowToast(CurrentLang == "en-US"
                        ? $"Classroom changed to {request.NewRoom} for {affected} classes till semester end!"
                        : $"Zmieniono salę na {request.NewRoom} dla {affected} terminów do końca semestru!");
                }
                else
                {
                    Layout?.ShowToast(CurrentLang == "en-US" ? $"Classroom changed to: {request.NewRoom}" : $"Zmieniono salę na: {request.NewRoom}");
                }
                RecalculateWeekMetrics();
                StateHasChanged();
                AppState.NotifyStateChanged();
                CloseModals();
            }
            finally
            {
                isModalActionInProgress = false;
            }
        }
        else
        {
            CloseModals();
        }
    }

    public void Dispose()
    {
        BackgroundSyncService.OnMinuteTick -= OnMinuteTick;
        AppState.OnChange -= OnAppStateChanged;
        ScheduleService.OnScheduleLoaded -= OnScheduleDataChanged;
        try
        {
            Connectivity.Current.ConnectivityChanged -= OnConnectivityChanged;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Schedule] Connectivity unsubscribe error: {ex.Message}");
        }
    }
}
