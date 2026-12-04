using System;
using Android.Content;
using Portal_Studenta.Services;

namespace Portal_Studenta.Platforms.Android
{
    /// <summary>
    /// Odbiornik <see cref="BroadcastReceiver"/> wybudzany przez <c>AlarmManager</c>
    /// w celu wyświetlenia lokalnego przypomnienia przed rozpoczęciem zajęć.
    /// </summary>
    [BroadcastReceiver(Enabled = true, Exported = false)]
    public sealed class LessonReminderReceiver : BroadcastReceiver
    {
        public override void OnReceive(global::Android.Content.Context? context, Intent? intent)
        {
            if (context == null || intent == null)
            {
                return;
            }

            try
            {
                if (!AndroidNotificationHelper.CanPostNotifications(context))
                {
                    return;
                }

                string? title = intent.GetStringExtra(AndroidNotificationHelper.ExtraTitle);
                string? body = intent.GetStringExtra(AndroidNotificationHelper.ExtraBody);
                if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body))
                {
                    return;
                }

                int notifId = intent.GetIntExtra(AndroidNotificationHelper.ExtraNotificationId, 0);
                if (notifId <= 0)
                {
                    notifId = AndroidNotificationHelper.NextImmediateNotificationId(context);
                }

                string channelId = intent.GetStringExtra(AndroidNotificationHelper.ExtraChannelId)
                    ?? NotificationScheduleLogic.ChannelReminders;
                string route = intent.GetStringExtra(AndroidNotificationHelper.ExtraRoute)
                    ?? NotificationScheduleLogic.RouteSchedule;

                AndroidNotificationHelper.ShowNotification(
                    context,
                    notifId,
                    channelId,
                    title ?? "UniAvio",
                    body ?? string.Empty,
                    route);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[LessonReminderReceiver] OnReceive error: {ex.Message}");
            }
        }
    }
}
