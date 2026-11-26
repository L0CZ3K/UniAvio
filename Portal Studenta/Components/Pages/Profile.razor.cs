using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Portal_Studenta.Components.Layout;
using Portal_Studenta.Services;

namespace Portal_Studenta.Components.Pages;

public partial class Profile : ComponentBase, IDisposable
{
    [Inject] public UsosAuthService UsosAuthService { get; set; } = default!;
    [Inject] public ProfileService ProfileService { get; set; } = default!;
    [Inject] public ScheduleService ScheduleService { get; set; } = default!;
    [Inject] public NavigationManager Nav { get; set; } = default!;
    [Inject] public IJSRuntime JS { get; set; } = default!;
    [Inject] public AppState AppState { get; set; } = default!;
    [Inject] public FirebaseService FirebaseService { get; set; } = default!;
    [Inject] public UniversityService UniversityService { get; set; } = default!;
    [Inject] public NotificationService NotificationService { get; set; } = default!;
    [Inject] public CalendarExportService CalendarExportService { get; set; } = default!;
    [Inject] public UsosApiService UsosApiService { get; set; } = default!;
    [Inject] public NoteService NoteService { get; set; } = default!;

    [CascadingParameter] public MainLayout? Layout { get; set; }

    private bool IsLightMode = false;
    private string CurrentTheme = "Default";
    private string inputGroupCode = "";
    private string CurrentLang = "pl-PL";

    private string AppVersionInfo
    {
        get
        {
            try
            {
                var ver = AppInfo.Current.VersionString;
                var build = AppInfo.Current.BuildString;
                return $"{ver} (Build {build})";
            }
            catch
            {
                return "1.0.0-preview.1 (Build 1)";
            }
        }
    }

    // Uczelnie
    private UniversityInfo SelectedUni = new();
    private List<UniversityInfo> AvailableUnis = new();
    private bool IsUniModalOpen = false;

    // Zmienne do modali
    private bool IsLeaveModalOpen = false;
    private bool IsResignStarostaModalOpen = false;

    protected override async Task OnInitializedAsync()
    {
        CurrentLang = AppState.Language;
        AppState.OnChange += OnAppStateChanged;

        SelectedUni = UniversityService.GetSelectedUniversity();
        AvailableUnis = UniversityService.AvailableUniversities.ToList();

        if (!ProfileService.IsLoaded)
        {
            await ProfileService.LoadProfileAsync();
        }

        await CheckGroupOwnershipAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            var savedMode = await JS.InvokeAsync<string>("localStorage.getItem", "app_lightmode");
            IsLightMode = savedMode == "true";

            var savedTheme = await JS.InvokeAsync<string>("localStorage.getItem", "app_theme_name");
            if (!string.IsNullOrEmpty(savedTheme)) CurrentTheme = savedTheme;

            CurrentLang = AppState.Language;
            StateHasChanged();
        }
    }

    private void OnAppStateChanged()
    {
        CurrentLang = AppState.Language;
        InvokeAsync(StateHasChanged);
    }

    private void ChangeLanguage(ChangeEventArgs e)
    {
        string lang = e.Value?.ToString() ?? "pl-PL";
        CurrentLang = lang;
        AppState.SetLanguage(lang);
        Layout?.ShowToast(lang == "en-US" ? "Language changed to English." : "Zmieniono język na polski.", MainLayout.ToastType.Info);
        StateHasChanged();
    }

    // --- ZARZĄDZANIE UCZELNIAMI ---
    private void OpenUniModal() => IsUniModalOpen = true;
    private void CloseUniModal() => IsUniModalOpen = false;

    private void SwitchUniversity(UniversityInfo uni)
    {
        UniversityService.SetSelectedUniversity(uni.Code);
        SelectedUni = uni;
        CloseUniModal();
        Layout?.ShowToast(CurrentLang == "en-US" ? $"Switched to {uni.ShortName}!" : $"Przełączono na {uni.ShortName}!", MainLayout.ToastType.Success);
    }

    private async Task CheckGroupOwnershipAsync()
    {
        string myId = ProfileService.StudentNumber;
        if (string.IsNullOrEmpty(myId)) myId = ProfileService.Id;
        if (string.IsNullOrEmpty(myId)) myId = Preferences.Default.Get("user_student_number", "");
        if (string.IsNullOrEmpty(myId)) myId = Preferences.Default.Get("user_usos_id", "");

        if (!string.IsNullOrEmpty(myId))
        {
            await FirebaseService.SyncUserSessionAsync(myId, AppState, ScheduleService);
        }
    }

    // --- GRUPA I STAROSTA ---
    private async Task JoinGroup()
    {
        if (string.IsNullOrWhiteSpace(inputGroupCode) || inputGroupCode.Length < 5)
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "Please enter a valid group code!" : "Podaj poprawny kod grupy!", MainLayout.ToastType.Warning);
            return;
        }

        var code = inputGroupCode.ToUpper().Trim();
        var group = await FirebaseService.GetGroupAsync(code);
        if (group != null)
        {
            AppState.SetGroupCode(code);

            string myId = ProfileService.StudentNumber;
            if (string.IsNullOrEmpty(myId)) myId = ProfileService.Id;
            if (string.IsNullOrEmpty(myId)) myId = Preferences.Default.Get("user_student_number", "");
            if (string.IsNullOrEmpty(myId)) myId = Preferences.Default.Get("user_usos_id", "");

            bool isMeOwner = !string.IsNullOrEmpty(group.OwnerId) &&
                             !string.IsNullOrEmpty(myId) &&
                             group.OwnerId.Trim().Equals(myId.Trim(), StringComparison.OrdinalIgnoreCase);

            bool isMeStarosta = isMeOwner || (group.Starostas != null && !string.IsNullOrEmpty(myId) && group.Starostas.Any(s => s.Trim().Equals(myId.Trim(), StringComparison.OrdinalIgnoreCase)));
            bool isMeAdmin = !isMeStarosta && (group.Admins != null && !string.IsNullOrEmpty(myId) && group.Admins.Any(a => a.Trim().Equals(myId.Trim(), StringComparison.OrdinalIgnoreCase)));

            UserRole myRole = UserRole.Student;
            if (isMeStarosta)
                myRole = UserRole.Starosta;
            else if (isMeAdmin)
                myRole = UserRole.Admin;

            AppState.SetUserRole(myRole);

            if (!string.IsNullOrEmpty(myId))
            {
                await FirebaseService.SaveUserMembershipAsync(myId, code, myRole.ToString());
            }

            inputGroupCode = "";

            if (isMeStarosta)
            {
                Layout?.ShowToast(CurrentLang == "en-US" ? $"Joined group {code} as Starosta!" : $"Dołączono do grupy {code} jako Starosta!", MainLayout.ToastType.Success);
            }
            else if (isMeAdmin)
            {
                Layout?.ShowToast(CurrentLang == "en-US" ? $"Joined group {code} as Admin!" : $"Dołączono do grupy {code} jako Administrator!", MainLayout.ToastType.Success);
            }
            else
            {
                Layout?.ShowToast(CurrentLang == "en-US" ? $"Joined group {code}!" : $"Dołączono do grupy {code}!", MainLayout.ToastType.Info);
            }

            await ScheduleService.SyncCloudEventsAsync();
        }
        else
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "This group does not exist!" : "Taka grupa nie istnieje!", MainLayout.ToastType.Warning);
        }
    }

    private async Task CreateGroup()
    {
        try
        {
            if (!ProfileService.IsLoaded)
            {
                await ProfileService.LoadProfileAsync();
            }

            string ownerId = ProfileService.StudentNumber;
            if (string.IsNullOrEmpty(ownerId))
            {
                ownerId = ProfileService.Id;
            }
            if (string.IsNullOrEmpty(ownerId))
            {
                ownerId = "STUDENT_" + new Random().Next(100000, 999999);
            }

            string newCode = "";
            bool isCloudSynced = false;

            try
            {
                newCode = await FirebaseService.CreateGroupAsync(ownerId);
                isCloudSynced = true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Profile] Firebase RTDB sync failed ({ex.Message}), creating local Starosta group.");
                var random = new Random();
                const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
                newCode = new string(Enumerable.Repeat(chars, 6).Select(s => s[random.Next(s.Length)]).ToArray());
            }

            // Always activate Starosta role for the creator!
            AppState.SetGroupCode(newCode);
            AppState.SetUserRole(UserRole.Starosta);
            if (!string.IsNullOrEmpty(ownerId))
            {
                await FirebaseService.SaveUserMembershipAsync(ownerId, newCode, "Starosta");
            }

            if (isCloudSynced)
            {
                Layout?.ShowToast(CurrentLang == "en-US"
                    ? $"Group created! Your code: {newCode}"
                    : $"Utworzono grupę! Twój kod: {newCode}",
                    MainLayout.ToastType.Success);
            }
            else
            {
                Layout?.ShowToast(CurrentLang == "en-US"
                    ? $"Starosta mode enabled ({newCode})! (Cloud sync: Firebase rules need .read/.write: true)"
                    : $"Zostałeś Starostą grupy: {newCode}! (Uwaga: Baza Firebase wymaga reguł .read i .write: true w konsoli)",
                    MainLayout.ToastType.Warning);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Profile] Błąd tworzenia grupy: {ex.Message}");
            Layout?.ShowToast(CurrentLang == "en-US" ? $"Error: {ex.Message}" : $"Błąd: {ex.Message}", MainLayout.ToastType.Error);
        }
    }

    // Oddanie starostwa
    private void RequestResignStarosta() => IsResignStarostaModalOpen = true;
    private void CancelResignStarosta() => IsResignStarostaModalOpen = false;

    private async Task ConfirmResignStarosta(string targetStarostaAlbum)
    {
        if (string.IsNullOrWhiteSpace(targetStarostaAlbum))
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "Please provide the student album number!" : "Podaj numer albumu nowego Starosty!", MainLayout.ToastType.Warning);
            return;
        }

        string newOwner = targetStarostaAlbum.Trim();
        string myId = ProfileService.StudentNumber;
        if (string.IsNullOrEmpty(myId)) myId = ProfileService.Id;

        if (!string.IsNullOrEmpty(myId) && newOwner.Equals(myId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "You cannot transfer the role to yourself!" : "Nie możesz przekazać roli samemu sobie!", MainLayout.ToastType.Warning);
            return;
        }

        bool success = await FirebaseService.TransferGroupOwnershipAsync(AppState.GroupCode, newOwner);

        // Opublikuj ogłoszenie informujące o zmianie Starosty
        try
        {
            await FirebaseService.PublishAnnouncementAsync(AppState.GroupCode, new AnnouncementItem
            {
                Title = CurrentLang == "en-US" ? "👑 Starosta Role Transfer" : "👑 Przekazanie roli Starosty",
                Content = CurrentLang == "en-US"
                    ? $"Starosta role has been transferred to student with album number: {newOwner}."
                    : $"Rola Starosty została oficjalnie przekazana studentowi o numerze albumu: {newOwner}.",
                ShortContent = CurrentLang == "en-US" ? $"New Starosta: {newOwner}" : $"Nowy Starosta: {newOwner}",
                Author = CurrentLang == "en-US" ? "System / Starosta" : "System / Starosta",
                CreatedAt = DateTime.Now,
                ExpireDate = DateTime.Now.AddDays(14),
                IsPriority = true
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Profile] Announcement on Starosta transfer error: {ex.Message}");
        }

        AppState.SetUserRole(UserRole.Student);
        if (!string.IsNullOrEmpty(myId))
        {
            await FirebaseService.SaveUserMembershipAsync(myId, AppState.GroupCode, "Student");
        }
        IsResignStarostaModalOpen = false;

        if (success)
        {
            Layout?.ShowToast(CurrentLang == "en-US"
                ? $"Starosta role transferred to student {newOwner}!"
                : $"Pomyślnie przekazano rolę Starosty studentowi {newOwner}!",
                MainLayout.ToastType.Success);
        }
        else
        {
            Layout?.ShowToast(CurrentLang == "en-US"
                ? $"Role transferred locally to student {newOwner}."
                : $"Przekazano rolę studentowi {newOwner} (lokalnie).",
                MainLayout.ToastType.Info);
        }
    }

    // Opuszczenie grupy
    private void RequestLeaveGroup() => IsLeaveModalOpen = true;
    private void CancelLeave() => IsLeaveModalOpen = false;

    private async Task ConfirmLeave()
    {
        string myId = ProfileService.StudentNumber;
        if (string.IsNullOrEmpty(myId)) myId = Preferences.Default.Get("user_student_number", "");
        string secondaryId = ProfileService.Id;
        if (string.IsNullOrEmpty(secondaryId)) secondaryId = Preferences.Default.Get("user_usos_id", "");
        string currentGroup = AppState.GroupCode;

        // Natychmiastowa aktualizacja interfejsu (0ms opóźnienia)
        AppState.SetGroupCode("");
        AppState.SetUserRole(UserRole.Student);
        IsLeaveModalOpen = false;
        ScheduleService.PurgeGroupScheduleData();
        _ = NoteService.PurgeGroupNotesAsync(myId);
        Layout?.ShowToast(CurrentLang == "en-US" ? "Left group." : "Opuszczono grupę.", MainLayout.ToastType.Info);
        StateHasChanged();

        // Asynchroniczne usunięcie z bazy Firebase w tle
        await FirebaseService.LeaveGroupAsync(myId, secondaryId, currentGroup);
    }

    private async Task ToggleThemeMode(ChangeEventArgs e)
    {
        IsLightMode = (bool)e.Value!;
        await JS.InvokeVoidAsync("settingsManager.applyLightMode", IsLightMode ? "true" : "false");
        await JS.InvokeVoidAsync("localStorage.setItem", "app_lightmode", IsLightMode.ToString().ToLower());
        Layout?.ShowToast(IsLightMode
            ? (CurrentLang == "en-US" ? "Switched to light mode." : "Zmieniono interfejs na tryb jasny.")
            : (CurrentLang == "en-US" ? "Switched to dark mode." : "Zmieniono interfejs na tryb ciemny."));
    }

    private async Task ChangeTheme(string name, string hex)
    {
        CurrentTheme = name;
        await JS.InvokeVoidAsync("localStorage.setItem", "app_theme_name", name);
        await JS.InvokeVoidAsync("localStorage.setItem", "app_hex", hex);
        await JS.InvokeVoidAsync("document.documentElement.style.setProperty", "--primary-color", hex);
        Layout?.ShowToast(CurrentLang == "en-US" ? $"Accent color set to {name}!" : $"Zmieniono akcent aplikacji na {name}!");
    }

    private async Task ToggleNotifications(ChangeEventArgs e)
    {
        bool val = (bool)e.Value!;
        if (val)
        {
            NotificationService.IsEnabled = true;
            bool granted = await NotificationService.RequestPermissionAsync();
            if (!granted)
            {
                NotificationService.IsEnabled = false;
                Layout?.ShowToast(CurrentLang == "en-US"
                    ? "Notifications permission denied in iOS Settings."
                    : "Brak uprawnień do powiadomień w Ustawieniach iOS.", MainLayout.ToastType.Warning);
            }
            else
            {
                Layout?.ShowToast(CurrentLang == "en-US"
                    ? "Notifications enabled."
                    : "Powiadomienia o zmianach włączone.", MainLayout.ToastType.Success);
            }
        }
        else
        {
            NotificationService.IsEnabled = false;
            Layout?.ShowToast(CurrentLang == "en-US" ? "Notifications disabled." : "Powiadomienia wyłączone.");
        }
        StateHasChanged();
    }

    private async Task SendTestNotification()
    {
        bool success = await NotificationService.SendNotificationAsync(
            "UniAvio: Test alert 🔔",
            CurrentLang == "en-US" ? "Schedule notifications are working properly!" : "Powiadomienia o zmianach w planie działają poprawnie!");

        if (success)
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "Test notification sent!" : "Wysłano testowe powiadomienie!", MainLayout.ToastType.Success);
        }
        else
        {
            Layout?.ShowToast(CurrentLang == "en-US"
                ? "Notification not delivered. Check System Settings > Notifications > UniAvio."
                : "Nie wyświetlono powiadomienia. Sprawdź Ustawienia systemowe > Powiadomienia > UniAvio.", MainLayout.ToastType.Warning);
        }
    }

    private async Task ExportAllToCalendar()
    {
        var prepared = ScheduleService.GetPreparedData();
        if (!prepared.Any())
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "No classes to export." : "Brak zajęć do wyeksportowania.", MainLayout.ToastType.Warning);
            return;
        }

        try
        {
            await CalendarExportService.ExportToSystemCalendarAsync(prepared, includeAlarms: true);
            Layout?.ShowToast(CurrentLang == "en-US" ? "Opening Calendar..." : "Otwieranie Kalendarza...", MainLayout.ToastType.Success);
        }
        catch (Exception ex)
        {
            Layout?.ShowToast($"Błąd: {ex.Message}", MainLayout.ToastType.Error);
        }
    }

    private async Task ShareCalendarIcs()
    {
        var prepared = ScheduleService.GetPreparedData();
        if (!prepared.Any())
        {
            Layout?.ShowToast(CurrentLang == "en-US" ? "No classes to export." : "Brak zajęć do wyeksportowania.", MainLayout.ToastType.Warning);
            return;
        }

        try
        {
            await CalendarExportService.ShareIcsFileAsync(prepared, includeAlarms: true);
        }
        catch (Exception ex)
        {
            Layout?.ShowToast($"Błąd: {ex.Message}", MainLayout.ToastType.Error);
        }
    }

    private bool isSyncingTerm = false;

    private void OnWeekParityChanged(ChangeEventArgs e)
    {
        if (int.TryParse(e.Value?.ToString(), out int modeInt))
        {
            AppState.WeekParity = (WeekParityMode)modeInt;
            Layout?.ShowToast(CurrentLang == "en-US" ? "Week parity setting saved" : "Zapisano ustawienie parzystości tygodnia", MainLayout.ToastType.Success);
        }
    }

    private async Task SyncWeekInfoFromUsos()
    {
        isSyncingTerm = true;
        StateHasChanged();
        try
        {
            var result = await ScheduleService.FetchAndSyncTermFromUsosAsync(UsosApiService);
            if (!string.IsNullOrEmpty(result))
            {
                Layout?.ShowToast(CurrentLang == "en-US" ? $"Synced term: {result}" : $"Pobrano dane semestru: {result}", MainLayout.ToastType.Success);
            }
            else
            {
                Layout?.ShowToast(CurrentLang == "en-US" ? "Could not fetch semester from USOS (using local calendar)" : "Nie udało się pobrać semestru z USOS (użyto kalendarza lokalnego)", MainLayout.ToastType.Warning);
            }
        }
        catch (Exception ex)
        {
            Layout?.ShowToast($"Błąd: {ex.Message}", MainLayout.ToastType.Error);
        }
        finally
        {
            isSyncingTerm = false;
            StateHasChanged();
        }
    }

    private async Task Logout()
    {
        FirebaseService.UnsubscribeAllSubscriptions();
        await UsosAuthService.LogoutAsync();
        ProfileService.Clear();
        ScheduleService.Clear();
        AppState.Reset();
        Nav.NavigateTo("/login", true);
    }

    private async Task DeleteAccount()
    {
        string prompt = CurrentLang == "en-US"
            ? "Are you sure you want to delete your account? All data, announcements and group memberships will be lost."
            : "Czy na pewno chcesz usunąć swoje konto z bazy aplikacji? Utracisz wszystkie zapisane dane, ogłoszenia oraz przynależność do grup.";
        bool confirmed = await JS.InvokeAsync<bool>("confirm", prompt);
        if (confirmed)
        {
            string myId = ProfileService.StudentNumber;
            if (string.IsNullOrEmpty(myId)) myId = Preferences.Default.Get("user_student_number", "");
            string secondaryId = ProfileService.Id;
            if (string.IsNullOrEmpty(secondaryId)) secondaryId = Preferences.Default.Get("user_usos_id", "");

            if (!string.IsNullOrEmpty(myId) || !string.IsNullOrEmpty(secondaryId))
            {
                await FirebaseService.DeleteUserAccountAsync(myId, secondaryId);
            }
            else if (AppState.IsStarostaMode && !string.IsNullOrEmpty(AppState.GroupCode))
            {
                await FirebaseService.DeleteGroupAsync(AppState.GroupCode);
            }

            AppState.Reset();
            await Logout();
        }
    }

    public void Dispose()
    {
        AppState.OnChange -= OnAppStateChanged;
    }
}
