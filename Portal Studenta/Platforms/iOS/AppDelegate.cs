using Foundation;
using UIKit;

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

        public override bool OpenUrl(UIApplication application, NSUrl url, NSDictionary options)
        {
            if (Microsoft.Maui.ApplicationModel.Platform.OpenUrl(application, url, options))
                return true;

            return base.OpenUrl(application, url, options);
        }
    }
}
