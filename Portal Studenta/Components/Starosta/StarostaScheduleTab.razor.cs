using Microsoft.AspNetCore.Components;
using Portal_Studenta.Components.Layout;
using Portal_Studenta.Models;
using Portal_Studenta.Services;

namespace Portal_Studenta.Components.Starosta;

public partial class StarostaScheduleTab : ComponentBase
{
    [Inject] public ScheduleService ScheduleService { get; set; } = default!;
    [Inject] public AppState AppState { get; set; } = default!;

    [CascadingParameter] public MainLayout? Layout { get; set; }

    [Parameter] public List<Lesson> AvailableLessons { get; set; } = new();
    [Parameter] public string CurrentLang { get; set; } = "pl-PL";
    [Parameter] public EventCallback OnDataChanged { get; set; }

    private string scheduleAction = "cancel"; // "cancel", "move", "room", "custom"

    // Wyszukiwarka i filtry zajęć
    private string lessonSearchQuery = "";
    private string lessonFilterDay = "all"; // "all", "today", "tomorrow", "this_week"
    private bool isLessonListOpen = false;
    private Lesson? selectedLesson = null;

    // Formularz odwołania
    private string cancelReason = "";

    // Formularz przesunięcia
    private DateOnly moveDate = DateOnly.FromDateTime(DateTime.Today);
    private TimeOnly moveStartTime = new(15, 15);
    private TimeOnly moveEndTime = new(16, 45);

    // Formularz zmiany sali
    private string roomNewPlace = "";
    private string roomChangeScope = "one"; // "one" | "all"
    private bool isSubmittingAction = false;

    // Formularz wydarzenia
    private string evTitle = "";
    private string evPlace = "";
    private string evDesc = "";
    private bool evPriority = false;
    private DateOnly evDate = DateOnly.FromDateTime(DateTime.Today);
    private TimeOnly evStartTime = new(12, 0);
    private TimeOnly evEndTime = new(13, 0);

    protected override void OnParametersSet()
    {
        if (AvailableLessons.Count == 0)
        {
            selectedLesson = null;
            return;
        }

        if (selectedLesson != null)
        {
            var selectedKey = ScheduleService.GetLessonKey(selectedLesson);
            var match = AvailableLessons.FirstOrDefault(l => ScheduleService.GetLessonKey(l) == selectedKey);
            if (match != null)
            {
                // Zachowuje stan formularza przy cyklicznym odświeżaniu rodzica (np. timer ankiet)
                selectedLesson = match;
                return;
            }
        }

        SelectLesson(AvailableLessons.First());
    }

    private void SetScheduleAction(string action)
    {
        scheduleAction = action;
        isLessonListOpen = false;
    }

    private void SetLessonDayFilter(string filter)
    {
        lessonFilterDay = filter;
        isLessonListOpen = true;
    }

    private void ToggleLessonList()
    {
        isLessonListOpen = !isLessonListOpen;
    }

    private void ClearSearch()
    {
        lessonSearchQuery = "";
    }

    private IEnumerable<Lesson> FilteredLessons
    {
        get
        {
            var now = DateTime.Now;
            var list = AvailableLessons.Where(l => l.End >= now).AsEnumerable();

            if (!string.IsNullOrWhiteSpace(lessonSearchQuery))
            {
                var q = lessonSearchQuery.Trim().ToLowerInvariant();
                list = list.Where(l =>
                    (l.Title != null && l.Title.ToLowerInvariant().Contains(q)) ||
                    (l.Place != null && l.Place.ToLowerInvariant().Contains(q)) ||
                    (l.Person != null && l.Person.ToLowerInvariant().Contains(q)) ||
                    (l.Group != null && l.Group.ToLowerInvariant().Contains(q)) ||
                    l.Start.ToString("dd.MM.yyyy HH:mm").Contains(q) ||
                    l.Start.ToString("dddd", new System.Globalization.CultureInfo(CurrentLang)).ToLowerInvariant().Contains(q)
                );
            }

            var today = DateTime.Today;
            if (lessonFilterDay == "today")
            {
                list = list.Where(l => l.Start.Date == today);
            }
            else if (lessonFilterDay == "tomorrow")
            {
                list = list.Where(l => l.Start.Date == today.AddDays(1));
            }
            else if (lessonFilterDay == "this_week")
            {
                var mon = ScheduleLogic.GetMondayOfWeek(today);
                var sun = mon.AddDays(7);
                list = list.Where(l => l.Start.Date >= mon && l.Start.Date < sun);
            }

            return list;
        }
    }

    private void SelectLesson(Lesson lesson)
    {
        selectedLesson = lesson;
        isLessonListOpen = false;

        var initial = ScheduleLogic.ResolveInitialMoveDateTime(lesson, DateTime.Now);

        // Synchronizacja pól przesunięcia
        moveDate = initial.Date;
        moveStartTime = initial.Start;
        moveEndTime = initial.End;

        // Pre-fill pokoju
        roomNewPlace = "";
    }

    private void OnMoveDateChanged(ChangeEventArgs e)
    {
        if (ScheduleLogic.TryParseIsoDate(e.Value, out var parsed))
            moveDate = parsed;
    }

    private void OnEvDateChanged(ChangeEventArgs e)
    {
        if (ScheduleLogic.TryParseIsoDate(e.Value, out var parsed))
            evDate = parsed;
    }

    private void OnMoveStartHourChanged(ChangeEventArgs e)
    {
        if (int.TryParse(e.Value?.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int h))
            moveStartTime = new TimeOnly(Math.Clamp(h, 0, 23), moveStartTime.Minute);
    }

    private void OnMoveStartMinuteChanged(ChangeEventArgs e)
    {
        if (int.TryParse(e.Value?.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int m))
            moveStartTime = new TimeOnly(moveStartTime.Hour, Math.Clamp(m, 0, 59));
    }

    private void OnMoveEndHourChanged(ChangeEventArgs e)
    {
        if (int.TryParse(e.Value?.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int h))
            moveEndTime = new TimeOnly(Math.Clamp(h, 0, 23), moveEndTime.Minute);
    }

    private void OnMoveEndMinuteChanged(ChangeEventArgs e)
    {
        if (int.TryParse(e.Value?.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int m))
            moveEndTime = new TimeOnly(moveEndTime.Hour, Math.Clamp(m, 0, 59));
    }

    private void OnEvStartHourChanged(ChangeEventArgs e)
    {
        if (int.TryParse(e.Value?.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int h))
            evStartTime = new TimeOnly(Math.Clamp(h, 0, 23), evStartTime.Minute);
    }

    private void OnEvStartMinuteChanged(ChangeEventArgs e)
    {
        if (int.TryParse(e.Value?.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int m))
            evStartTime = new TimeOnly(evStartTime.Hour, Math.Clamp(m, 0, 59));
    }

    private void OnEvEndHourChanged(ChangeEventArgs e)
    {
        if (int.TryParse(e.Value?.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int h))
            evEndTime = new TimeOnly(Math.Clamp(h, 0, 23), evEndTime.Minute);
    }

    private void OnEvEndMinuteChanged(ChangeEventArgs e)
    {
        if (int.TryParse(e.Value?.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int m))
            evEndTime = new TimeOnly(evEndTime.Hour, Math.Clamp(m, 0, 59));
    }

    private async Task CancelClass()
    {
        if (!AppState.HasManagementPrivileges || selectedLesson == null || isSubmittingAction) return;
        if (selectedLesson.End < DateTime.Now)
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "Cannot modify classes that have already passed!" : "Nie można modyfikować zajęć, które już się odbyły!", MainLayout.ToastType.Warning);
            return;
        }

        var lesson = ScheduleService.GetPreparedData().Concat(ScheduleService.CustomEvents)
            .FirstOrDefault(l => ScheduleService.GetLessonKey(l) == ScheduleService.GetLessonKey(selectedLesson));

        if (lesson != null)
        {
            isSubmittingAction = true;
            try
            {
                await ScheduleService.CancelLessonAsync(lesson, cancelReason);
                HapticHelper.TriggerWarning();
                Layout?.ShowToast(CurrentLang == "en-US" ? $"Class '{lesson.Title}' has been cancelled!" : $"Zajęcia '{lesson.Title}' zostały odwołane!", MainLayout.ToastType.Warning);
                await OnDataChanged.InvokeAsync();
                AppState.NotifyStateChanged();
            }
            finally
            {
                isSubmittingAction = false;
                StateHasChanged();
            }
        }
    }

    private async Task RestoreClass()
    {
        if (!AppState.HasManagementPrivileges || selectedLesson == null || isSubmittingAction) return;
        if (selectedLesson.End < DateTime.Now)
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "Cannot modify classes that have already passed!" : "Nie można modyfikować zajęć, które już się odbyły!", MainLayout.ToastType.Warning);
            return;
        }

        var lesson = ScheduleService.GetPreparedData().Concat(ScheduleService.CustomEvents)
            .FirstOrDefault(l => ScheduleService.GetLessonKey(l) == ScheduleService.GetLessonKey(selectedLesson));

        if (lesson != null)
        {
            isSubmittingAction = true;
            try
            {
                await ScheduleService.RestoreLessonAsync(lesson);
                HapticHelper.TriggerSuccess();
                Layout?.ShowToast(CurrentLang == "en-US" ? $"Class '{lesson.Title}' restored successfully!" : $"Zajęcia '{lesson.Title}' zostały przywrócone!", MainLayout.ToastType.Success);
                await OnDataChanged.InvokeAsync();
                AppState.NotifyStateChanged();
            }
            finally
            {
                isSubmittingAction = false;
                StateHasChanged();
            }
        }
    }

    private async Task MoveClass()
    {
        if (!AppState.HasManagementPrivileges || selectedLesson == null || isSubmittingAction) return;
        if (selectedLesson.End < DateTime.Now)
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "Cannot modify classes that have already passed!" : "Nie można modyfikować zajęć, które już się odbyły!", MainLayout.ToastType.Warning);
            return;
        }

        var lesson = ScheduleService.GetPreparedData().Concat(ScheduleService.CustomEvents)
            .FirstOrDefault(l => ScheduleService.GetLessonKey(l) == ScheduleService.GetLessonKey(selectedLesson));

        if (lesson != null)
        {
            var newStart = moveDate.ToDateTime(moveStartTime);
            var newEnd = moveDate.ToDateTime(moveEndTime);

            if (newEnd <= newStart)
            {
                Layout?.ShowToast(CurrentLang == "en-US" ? "End time must be after start time!" : "Godzina zakończenia musi być późniejsza niż start!", MainLayout.ToastType.Warning);
                return;
            }

            isSubmittingAction = true;
            try
            {
                await ScheduleService.RescheduleLessonAsync(lesson, newStart, newEnd);
                HapticHelper.TriggerSuccess();
                Layout?.ShowToast(CurrentLang == "en-US" ? "Successfully rescheduled class in group." : "Pomyślnie zmieniono termin zajęć w grupie.", MainLayout.ToastType.Success);
                await OnDataChanged.InvokeAsync();
                AppState.NotifyStateChanged();
            }
            finally
            {
                isSubmittingAction = false;
                StateHasChanged();
            }
        }
    }

    private async Task ChangeRoomClass()
    {
        if (!AppState.HasManagementPrivileges || selectedLesson == null || isSubmittingAction) return;
        if (selectedLesson.End < DateTime.Now)
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "Cannot modify classes that have already passed!" : "Nie można modyfikować zajęć, które już się odbyły!", MainLayout.ToastType.Warning);
            return;
        }

        if (string.IsNullOrWhiteSpace(roomNewPlace))
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "Please provide new room or platform!" : "Wpisz nową salę lub platformę!", MainLayout.ToastType.Warning);
            return;
        }

        var lesson = ScheduleService.GetPreparedData().Concat(ScheduleService.CustomEvents)
            .FirstOrDefault(l => ScheduleService.GetLessonKey(l) == ScheduleService.GetLessonKey(selectedLesson));

        if (lesson != null)
        {
            isSubmittingAction = true;
            try
            {
                bool allFuture = (roomChangeScope == "all");
                int affected = await ScheduleService.ChangeRoomAsync(lesson, roomNewPlace.Trim(), allFutureSemesterClasses: allFuture);
                HapticHelper.TriggerSuccess();
                string newPlc = roomNewPlace.Trim();
                roomNewPlace = "";
                await OnDataChanged.InvokeAsync();
                AppState.NotifyStateChanged();

                if (allFuture)
                {
                    Layout?.ShowToast(CurrentLang == "en-US"
                        ? $"Room updated to {newPlc} for {affected} occurrences till semester end!"
                        : $"Zaktualizowano salę na {newPlc} dla {affected} terminów do końca semestru!", MainLayout.ToastType.Success);
                }
                else
                {
                    Layout?.ShowToast(CurrentLang == "en-US" ? $"Moved class to room: {newPlc}" : $"Przeniesiono zajęcia do sali: {newPlc}", MainLayout.ToastType.Success);
                }
            }
            finally
            {
                isSubmittingAction = false;
                StateHasChanged();
            }
        }
    }

    private async Task CreateGlobalEvent()
    {
        if (!AppState.HasManagementPrivileges || isSubmittingAction) return;
        if (string.IsNullOrWhiteSpace(evTitle))
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "Please enter event title!" : "Podaj tytuł wydarzenia!", MainLayout.ToastType.Error);
            return;
        }

        var start = evDate.ToDateTime(evStartTime);
        var end = evDate.ToDateTime(evEndTime);
        if (end <= start)
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "End time must be after start time!" : "Godzina zakończenia musi być późniejsza niż start!", MainLayout.ToastType.Warning);
            return;
        }

        var newEvent = new Lesson
        {
            Id = ScheduleLogic.GenerateUniqueEventId(ScheduleService.CustomEvents.Select(c => c.Id)),
            Title = evTitle.Trim(),
            Desc = evDesc.Trim(),
            Start = start,
            End = end,
            Place = string.IsNullOrWhiteSpace(evPlace) ? (CurrentLang == "en-US" ? "No location" : "Brak miejsca") : evPlace.Trim(),
            Type = "STAR",
            Person = AppState.IsStarosta ? "Starosta" : "Admin",
            Group = "ALL",
            IsHighPriority = evPriority,
            IsPersonal = false
        };

        isSubmittingAction = true;
        try
        {
            await ScheduleService.AddCustomEventAsync(newEvent);
            HapticHelper.TriggerSuccess();

            Layout?.ShowToast(CurrentLang == "en-US" ? "Event published to cohort calendars in cloud!" : "Wydarzenie opublikowane w chmurze dla wszystkich na roku!", MainLayout.ToastType.Success);
            evTitle = "";
            evPlace = "";
            evDesc = "";
            evPriority = false;
            await OnDataChanged.InvokeAsync();
        }
        finally
        {
            isSubmittingAction = false;
            StateHasChanged();
        }
    }
}
