using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Portal_Studenta.Services;

namespace Portal_Studenta
{
    public partial class App : Application
    {
        public App()
        {
            var savedLang = Preferences.Default.Get("app_lang", "pl-PL");
            var culture = new CultureInfo(savedLang);
            CultureInfo.DefaultThreadCurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;

            InitializeComponent();

            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                System.Diagnostics.Debug.WriteLine($"[CRITICAL UNHANDLED EXCEPTION] {e.ExceptionObject}");
            };
            TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                System.Diagnostics.Debug.WriteLine($"[CRITICAL UNOBSERVED TASK EXCEPTION] {e.Exception}");
                e.SetObserved();
            };
        }

        protected override Window CreateWindow(IActivationState? activationState)
        {
            var window = new Window(new MainPage()) { Title = "UniAvio" };
#if WINDOWS || MACCATALYST
            window.MinimumWidth = 900;
            window.MinimumHeight = 600;
#endif
            window.Stopped += OnWindowStopped;
            window.Resumed += OnWindowResumed;
#if IOS || ANDROID
            window.Deactivated += OnWindowDeactivated;
            window.Activated += OnWindowActivated;
#endif
#if MACCATALYST
            window.Activated += OnMacWindowActivated;
#endif
            window.Destroying += OnWindowDestroying;

            return window;
        }

        private static BackgroundSyncService? ResolveBackgroundSyncService()
            => IPlatformApplication.Current?.Services.GetService<BackgroundSyncService>();

        private static void ClearBadgeInBackground()
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await NotificationService.ClearBadgeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            });
        }

        private static void OnWindowStopped(object? sender, EventArgs e)
            => ResolveBackgroundSyncService()?.Pause();

        private static void OnWindowResumed(object? sender, EventArgs e)
        {
            ResolveBackgroundSyncService()?.Resume(triggerImmediateRefresh: true);
            ClearBadgeInBackground();
        }

#if IOS || ANDROID
        private static void OnWindowDeactivated(object? sender, EventArgs e)
            => ResolveBackgroundSyncService()?.Pause();

        private static void OnWindowActivated(object? sender, EventArgs e)
        {
            ResolveBackgroundSyncService()?.Resume(triggerImmediateRefresh: true);
            ClearBadgeInBackground();
        }
#endif

#if MACCATALYST
        private static void OnMacWindowActivated(object? sender, EventArgs e)
            => ClearBadgeInBackground();
#endif

        private static void OnWindowDestroying(object? sender, EventArgs e)
        {
            if (sender is Window window)
            {
                window.Stopped -= OnWindowStopped;
                window.Resumed -= OnWindowResumed;
#if IOS || ANDROID
                window.Deactivated -= OnWindowDeactivated;
                window.Activated -= OnWindowActivated;
#endif
#if MACCATALYST
                window.Activated -= OnMacWindowActivated;
#endif
                window.Destroying -= OnWindowDestroying;
            }

            ResolveBackgroundSyncService()?.Pause();
        }
    }
}
