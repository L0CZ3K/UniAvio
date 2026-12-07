#if WINDOWS
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Portal_Studenta.Services;

namespace Portal_Studenta.Platforms.Windows
{
    /// <summary>
    /// Obsługa natywnych powiadomień Windows (toast) w trybie unpackaged (<c>WindowsPackageType=None</c>)
    /// z wykorzystaniem <see cref="AppNotificationManager"/> z Windows App SDK oraz bezpiecznym fallbackiem
    /// na baner in-app w razie niedostępności usługi WpnService lub błędu COM/WinRT.
    /// </summary>
    public static class WindowsNotificationHelper
    {
        private const int SwRestore = 9;
        private static readonly object SyncLock = new();
        private static bool _eventSubscribed;
        private static bool _registered;
        private static bool _initFailed;
        private static string? _lastFailureReason;
        private static WeakReference<Microsoft.UI.Xaml.Window>? _mainWindowRef;

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        public static string? LastFailureReason
        {
            get
            {
                lock (SyncLock)
                {
                    return _lastFailureReason;
                }
            }
        }

        public static void RegisterMainWindow(Microsoft.UI.Xaml.Window window)
        {
            if (window == null) return;
            lock (SyncLock)
            {
                _mainWindowRef = new WeakReference<Microsoft.UI.Xaml.Window>(window);
            }
        }

        /// <summary>
        /// Inicjalizuje <see cref="AppNotificationManager"/> w trybie unpackaged:
        /// najpierw podpina zdarzenie <see cref="AppNotificationManager.NotificationInvoked"/>,
        /// a dopiero potem wywołuje <see cref="AppNotificationManager.Register"/>.
        /// </summary>
        public static bool Initialize(out string? failureReason)
        {
            lock (SyncLock)
            {
                if (_registered)
                {
                    return CheckSettingLocked(out failureReason);
                }

                try
                {
                    if (!AppNotificationManager.IsSupported())
                    {
                        _initFailed = true;
                        _lastFailureReason = "AppNotificationManager.IsSupported() zwróciło false.";
                        LogWarning(_lastFailureReason);
                        failureReason = _lastFailureReason;
                        return false;
                    }

                    var manager = AppNotificationManager.Default;

                    // Zawsze subskrybujemy NotificationInvoked PRZED wywołaniem Register().
                    if (!_eventSubscribed)
                    {
                        manager.NotificationInvoked += OnNotificationInvoked;
                        _eventSubscribed = true;
                    }

                    manager.Register();
                    _registered = true;
                    _initFailed = false;
                    _lastFailureReason = null;

                    return CheckSettingLocked(out failureReason);
                }
                catch (Exception ex)
                {
                    _initFailed = true;
                    _lastFailureReason = $"Rejestracja AppNotificationManager nie powiodła się ({ex.GetType().Name}, 0x{ex.HResult:X8}): {ex.Message}";
                    LogWarning(_lastFailureReason);
                    failureReason = _lastFailureReason;
                    return false;
                }
            }
        }

        public static bool IsNativeToastAvailable()
        {
            return IsNativeToastAvailable(out _);
        }

        public static bool IsNativeToastAvailable(out string? failureReason)
        {
            lock (SyncLock)
            {
                if (!_registered && !_initFailed)
                {
                    return Initialize(out failureReason);
                }

                if (!_registered)
                {
                    failureReason = _lastFailureReason ?? "Natywne powiadomienia Windows nie zostały zarejestrowane.";
                    return false;
                }

                return CheckSettingLocked(out failureReason);
            }
        }

        public static bool TryShowNativeToast(string title, string body, string? route, out string? failureReason)
        {
            if (!Initialize(out failureReason))
            {
                return false;
            }

            try
            {
                var safeTitle = string.IsNullOrWhiteSpace(title) ? "UniAvio" : title.Trim();
                var safeBody = body?.Trim() ?? string.Empty;
                var normalizedRoute = NotificationScheduleLogic.TryNormalizeNavigationRoute(route)
                    ?? NotificationScheduleLogic.RouteSchedule;

                var builder = new AppNotificationBuilder()
                    .AddArgument(NotificationScheduleLogic.RouteUserInfoKey, normalizedRoute)
                    .AddText(safeTitle);

                if (!string.IsNullOrEmpty(safeBody))
                {
                    builder.AddText(safeBody);
                }

                var notification = builder.BuildNotification();
                AppNotificationManager.Default.Show(notification);

                lock (SyncLock)
                {
                    _lastFailureReason = null;
                }

                failureReason = null;
                return true;
            }
            catch (Exception ex)
            {
                failureReason = $"Błąd wyświetlania powiadomienia Windows ({ex.GetType().Name}, 0x{ex.HResult:X8}): {ex.Message}";
                lock (SyncLock)
                {
                    _lastFailureReason = failureReason;
                }
                LogWarning(failureReason);
                return false;
            }
        }

        private static bool CheckSettingLocked(out string? failureReason)
        {
            try
            {
                var setting = AppNotificationManager.Default.Setting;
                if (setting != AppNotificationSetting.Enabled)
                {
                    _lastFailureReason = $"Powiadomienia Windows są wyłączone w ustawieniach systemu lub usłudze WpnService (Setting={setting}).";
                    LogWarning(_lastFailureReason);
                    failureReason = _lastFailureReason;
                    return false;
                }

                _lastFailureReason = null;
                failureReason = null;
                return true;
            }
            catch (Exception ex)
            {
                _lastFailureReason = $"Nie udało się odczytać stanu AppNotificationManager.Setting ({ex.GetType().Name}, 0x{ex.HResult:X8}): {ex.Message}";
                LogWarning(_lastFailureReason);
                failureReason = _lastFailureReason;
                return false;
            }
        }

        private static void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
        {
            try
            {
                string? rawRoute = null;
                if (args?.Arguments != null
                    && args.Arguments.TryGetValue(NotificationScheduleLogic.RouteUserInfoKey, out var value))
                {
                    rawRoute = value;
                }

                BringMainWindowToFront();
                NotificationService.DispatchNotificationRoute(rawRoute);
            }
            catch (Exception ex)
            {
                LogWarning($"Błąd obsługi kliknięcia powiadomienia Windows: {ex.Message}");
            }
        }

        private static void BringMainWindowToFront()
        {
            try
            {
                Microsoft.UI.Xaml.Window? window = null;
                lock (SyncLock)
                {
                    _mainWindowRef?.TryGetTarget(out window);
                }

                if (window == null)
                {
                    return;
                }

                MainThread.BeginInvokeOnMainThread(() =>
                {
                    try
                    {
                        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
                        if (hwnd != IntPtr.Zero)
                        {
                            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
                            var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
                            if (appWindow?.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter
                                && presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized)
                            {
                                presenter.Restore();
                            }

                            if (IsIconic(hwnd))
                            {
                                ShowWindow(hwnd, SwRestore);
                            }

                            SetForegroundWindow(hwnd);
                        }

                        window.Activate();
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[WindowsNotificationHelper] Activate window error: {ex.Message}");
                    }
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowsNotificationHelper] BringMainWindowToFront error: {ex.Message}");
            }
        }

        private static void LogWarning(string message)
        {
            Debug.WriteLine($"[WindowsNotificationHelper] {message}");
            Console.WriteLine($"[WindowsNotificationHelper] {message}");
        }
    }
}
#endif
