using Microsoft.Extensions.Logging;
using Portal_Studenta.Services;
using System.Globalization;

namespace Portal_Studenta
{
    public static class MauiProgram
    {
        public static MauiApp CreateMauiApp()
        {
            var builder = MauiApp.CreateBuilder();
            builder
                .UseMauiApp<App>()
                .ConfigureFonts(fonts =>
                {
                    fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                });

            builder.Services.AddMauiBlazorWebView();
            builder.Services.AddLocalization();

#if ANDROID
            Microsoft.AspNetCore.Components.WebView.Maui.BlazorWebViewHandler.BlazorWebViewMapper.AppendToMapping("UniAvioAndroidWebViewCustomizer", (handler, view) =>
            {
                try
                {
                    if (handler.PlatformView is Android.Webkit.WebView webView)
                    {
                        webView.Settings.JavaScriptEnabled = true;
                        webView.Settings.DomStorageEnabled = true;
                        webView.Settings.AllowFileAccess = false;
                        webView.Settings.AllowContentAccess = false;
                        webView.Settings.MixedContentMode = Android.Webkit.MixedContentHandling.NeverAllow;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[BlazorWebViewHandler] config error: {ex.Message}");
                }
            });
#endif

            // Singleton services
            builder.Services.AddSingleton<FirebaseAuthService>(_ => new FirebaseAuthService());
            builder.Services.AddSingleton<ScheduleService>();
            builder.Services.AddSingleton<AnnouncementService>();
            builder.Services.AddSingleton<Portal_Studenta.Services.NoteService>();
            builder.Services.AddSingleton<Portal_Studenta.Services.AppState>();
            builder.Services.AddSingleton<UsosAuthService>();
            builder.Services.AddSingleton<UsosApiService>();
            builder.Services.AddSingleton<ProfileService>();
            builder.Services.AddSingleton<FirebaseService>();
            builder.Services.AddSingleton<UniversityService>();
            builder.Services.AddSingleton<NotificationService>();
            builder.Services.AddSingleton<CalendarExportService>();
            builder.Services.AddSingleton<BackgroundSyncService>();
#if MACCATALYST
            builder.Services.AddSingleton<Portal_Studenta.Platforms.MacCatalyst.MacMenuBarService>();
#endif

#if DEBUG
            builder.Services.AddBlazorWebViewDeveloperTools();
            builder.Logging.AddDebug();
#endif

            return builder.Build();
        }
    }
}
