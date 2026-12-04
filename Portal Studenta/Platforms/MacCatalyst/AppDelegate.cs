using Foundation;
using UIKit;
using UserNotifications;

namespace Portal_Studenta
{
    [Register("AppDelegate")]
    public class AppDelegate : MauiUIApplicationDelegate
    {
        protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

        public override bool FinishedLaunching(UIApplication application, NSDictionary? launchOptions)
        {
            try
            {
                UserNotifications.UNUserNotificationCenter.Current.Delegate = Portal_Studenta.Services.NotificationService.NotificationDelegate;
#pragma warning disable CA1422
                UIApplication.SharedApplication.SetMinimumBackgroundFetchInterval(UIApplication.BackgroundFetchIntervalMinimum);
#pragma warning restore CA1422
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AppDelegate] Błąd rejestracji delegata powiadomień / fetch: {ex.Message}");
            }

            // MacMenuBarService uses raw AppKit objc_msgSend which causes native SIGSEGV on ARM64 macOS
            // Disable until properly implemented via Mac Catalyst plugin bundle
            /*
            try
            {
                var menuBarService = IPlatformApplication.Current?.Services.GetService<Portal_Studenta.Platforms.MacCatalyst.MacMenuBarService>();
                menuBarService?.Initialize();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AppDelegate] Błąd inicjalizacji paska menu macOS: {ex.Message}");
            }
            */

            return base.FinishedLaunching(application, launchOptions);
        }

        public override void PerformFetch(UIApplication application, Action<UIBackgroundFetchResult> completionHandler)
        {
            _ = Task.Run(async () =>
            {
                var fetchResult = UIBackgroundFetchResult.NoData;
                try
                {
                    var services = IPlatformApplication.Current?.Services;
                    if (services != null)
                    {
                        var scheduleService = services.GetService<Portal_Studenta.Services.ScheduleService>();
                        var notifService = services.GetService<Portal_Studenta.Services.NotificationService>();
                        if (scheduleService != null && notifService != null)
                        {
                            long versionBefore = scheduleService.CloudChangeVersion;
                            await scheduleService.SyncCloudEventsAsync();
                            bool cloudChanged = scheduleService.CloudChangeVersion != versionBefore;

                            var allEvents = scheduleService.GetAllEvents();
                            bool remindersChanged = await notifService.SyncUpcomingClassRemindersAsync(allEvents);

                            if (cloudChanged || remindersChanged)
                            {
                                fetchResult = UIBackgroundFetchResult.NewData;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[AppDelegate] PerformFetch error: {ex.Message}");
                    fetchResult = UIBackgroundFetchResult.Failed;
                }
                finally
                {
                    Microsoft.Maui.ApplicationModel.MainThread.BeginInvokeOnMainThread(() =>
                    {
                        try
                        {
                            completionHandler(fetchResult);
                        }
                        catch (Exception cbEx)
                        {
                            Console.WriteLine($"[AppDelegate] PerformFetch completionHandler error: {cbEx.Message}");
                        }
                    });
                }
            });
        }
    }
}
