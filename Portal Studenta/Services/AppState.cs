using Microsoft.Maui.Storage;

namespace Portal_Studenta.Services
{
    public class AppState
    {
        private UserRole _role = UserRole.Student;
        private WeekParityMode _weekParityMode = WeekParityMode.Auto;
        private string _academicTermName = "";
        private string _academicTermStart = "";
        private string _groupCode = "";
        private string _language = "pl-PL";
        private bool _isLightMode = false;

        public UserRole Role
        {
            get => _role;
            private set
            {
                if (_role != value)
                {
                    _role = value;
                    Preferences.Default.Set("app_user_role", (int)value);
                    NotifyStateChanged();
                }
            }
        }

        public bool IsStarosta => _role == UserRole.Starosta;
        public bool IsAdmin => _role == UserRole.Admin;
        public bool HasManagementPrivileges => IsStarosta || IsAdmin;
        public bool CanManageSchedule => HasManagementPrivileges;
        public string UserName => $"{Preferences.Default.Get("user_first_name", "")} {Preferences.Default.Get("user_last_name", "")}".Trim();

        public string Language
        {
            get => _language;
            private set
            {
                if (_language != value)
                {
                    _language = value;
                    Preferences.Default.Set("app_lang", value);
                    NotifyStateChanged();
                }
            }
        }

        public bool IsLightMode
        {
            get => _isLightMode;
            set
            {
                if (_isLightMode != value)
                {
                    _isLightMode = value;
                    Preferences.Default.Set("app_lightmode", value);
                    NotifyStateChanged();
                }
            }
        }

        /// <summary>
        /// Centralny helper tłumaczeń PL / EN.
        /// Eliminuje powtarzające się w widokach Razor konstrukcje @(AppState.Language == "en-US" ? "..." : "...").
        /// </summary>
        public string T(string pl, string en) => _language == "en-US" ? en : pl;

        /// <summary>
        /// Identyfikator notatki do automatycznego otwarcia po przejściu z Globalnej Wyszukiwarki (Cmd+K / Ctrl+K).
        /// </summary>
        public Guid? PendingOpenNoteId { get; set; }

        public string GroupCode
        {
            get => _groupCode;
            private set
            {
                if (_groupCode != value)
                {
                    _groupCode = value;
                    Preferences.Default.Set("app_groupcode", value);
                    NotifyStateChanged();
                }
            }
        }

        public WeekParityMode WeekParity
        {
            get => _weekParityMode;
            set
            {
                if (_weekParityMode != value)
                {
                    _weekParityMode = value;
                    Preferences.Default.Set("app_week_parity_mode", (int)value);
                    NotifyStateChanged();
                }
            }
        }

        public string AcademicTermName
        {
            get => _academicTermName;
            set
            {
                if (_academicTermName != value)
                {
                    _academicTermName = value;
                    Preferences.Default.Set("app_academic_term_name", value);
                    NotifyStateChanged();
                }
            }
        }

        public string AcademicTermStart
        {
            get => _academicTermStart;
            set
            {
                if (_academicTermStart != value)
                {
                    _academicTermStart = value;
                    Preferences.Default.Set("app_academic_term_start", value);
                    NotifyStateChanged();
                }
            }
        }

        public event Action? OnChange;
        public event Action<string, string>? OnGroupCodeMigrated;

        /// <summary>
        /// Przenosi aktywny kod grupy podczas zmiany ID pokoju lub przekierowania aliasu,
        /// powiadamiając subskrybentów przed zmianą <see cref="GroupCode"/>, aby zachować baseline powiadomień.
        /// </summary>
        public void MigrateGroupCode(string? oldCode, string? newCode)
        {
            var oldNorm = oldCode?.Trim().ToUpperInvariant() ?? string.Empty;
            var newNorm = newCode?.Trim().ToUpperInvariant() ?? string.Empty;
            if (!string.IsNullOrEmpty(oldNorm) && !string.IsNullOrEmpty(newNorm) && !string.Equals(oldNorm, newNorm, StringComparison.Ordinal))
            {
                OnGroupCodeMigrated?.Invoke(oldNorm, newNorm);
            }
            GroupCode = newNorm;
        }

        public AppState()
        {
            int savedRole = Preferences.Default.Get("app_user_role", -1);
            _role = (savedRole >= 0 && savedRole <= 2) ? (UserRole)savedRole : UserRole.Student;

            int savedParity = Preferences.Default.Get("app_week_parity_mode", -1);
            _weekParityMode = (savedParity >= 0 && savedParity <= 3) ? (WeekParityMode)savedParity : WeekParityMode.Auto;

            _academicTermName = Preferences.Default.Get("app_academic_term_name", "");
            _academicTermStart = Preferences.Default.Get("app_academic_term_start", "");
            _groupCode = Preferences.Default.Get("app_groupcode", "");
            _language = Preferences.Default.Get("app_lang", "pl-PL");
            _isLightMode = Preferences.Default.Get("app_lightmode", false);
        }

        public bool IsWeekEven(DateTime weekDate)
        {
            return WeekParityHelper.CalculateIsWeekEven(weekDate, WeekParity, _academicTermStart);
        }

        public void SetLanguage(string lang)
        {
            Language = lang;
            try
            {
                var culture = new System.Globalization.CultureInfo(lang);
                System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture;
                System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
                System.Threading.Thread.CurrentThread.CurrentCulture = culture;
                System.Threading.Thread.CurrentThread.CurrentUICulture = culture;
            }
            catch {}
        }

        public void SetLightMode(bool isLight) => IsLightMode = isLight;

        public void SetUserRole(UserRole role)
        {
            Role = role;
        }

        public void ToggleStarostaMode(bool isStarosta)
        {
            Role = isStarosta ? UserRole.Starosta : UserRole.Student;
        }

        public void SetGroupCode(string code)
        {
            GroupCode = code;
        }

        public void Reset()
        {
            _role = UserRole.Student;
            _groupCode = "";
            Preferences.Default.Remove("app_user_role");
            Preferences.Default.Remove("app_groupcode");
            NotifyStateChanged();
        }

        public void NotifyStateChanged() => OnChange?.Invoke();
    }
}
