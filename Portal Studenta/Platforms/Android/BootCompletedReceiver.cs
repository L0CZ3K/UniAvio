using System;
using Android.App;
using Android.Content;
using Portal_Studenta.Services;

namespace Portal_Studenta.Platforms.Android
{
    /// <summary>
    /// Lekki odbiornik <see cref="BroadcastReceiver"/> odtwarzający zaplanowane przypomnienia
    /// w <see cref="AlarmManager"/> po restarcie urządzenia, aktualizacji paczki lub zmianie czasu/strefy,
    /// bez uruchamiania pełnego interfejsu MAUI.
    /// </summary>
    [BroadcastReceiver(Enabled = true, Exported = false, DirectBootAware = false)]
    [IntentFilter(new[]
    {
        Intent.ActionBootCompleted,
        Intent.ActionMyPackageReplaced,
        Intent.ActionTimezoneChanged,
        Intent.ActionTimeChanged
    })]
    public sealed class BootCompletedReceiver : BroadcastReceiver
    {
        public override void OnReceive(global::Android.Content.Context? context, Intent? intent)
        {
            if (context == null || intent == null)
            {
                return;
            }

            string? action = intent.Action;
            if (!string.Equals(action, Intent.ActionBootCompleted, StringComparison.Ordinal)
                && !string.Equals(action, Intent.ActionMyPackageReplaced, StringComparison.Ordinal)
                && !string.Equals(action, Intent.ActionTimezoneChanged, StringComparison.Ordinal)
                && !string.Equals(action, Intent.ActionTimeChanged, StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                AndroidNotificationHelper.EnsureNotificationChannels(context);

                var persisted = AndroidNotificationHelper.LoadPersistedAlarms(context);
                var futureAlarms = NotificationScheduleLogic.FilterFutureAlarms(persisted, DateTimeOffset.UtcNow);
                AndroidNotificationHelper.SavePersistedAlarms(context, futureAlarms);

                foreach (var alarm in futureAlarms)
                {
                    AndroidNotificationHelper.ScheduleAlarm(context, alarm);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BootCompletedReceiver] OnReceive error: {ex.Message}");
            }
        }
    }
}
