using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Android.App;
using Android.Content;
using Android.Content.PM;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using Portal_Studenta.Services;

namespace Portal_Studenta.Platforms.Android
{
    /// <summary>
    /// Pomocnik natywnych powiadomień oraz alarmów <see cref="AlarmManager"/> na Androidzie.
    /// Zapewnia 3 dedykowane kanały, monochromatyczną ikonę statusbara, flagi <see cref="PendingIntentFlags.Immutable"/>,
    /// bezpieczne ustawianie dokładnych alarmów na API 31–36 oraz trwałą listę alarmów na potrzeby restartu urządzenia.
    /// </summary>
    internal static class AndroidNotificationHelper
    {
        public const string ActionLessonReminder = "L0CZ3K.UniAvio.ACTION_LESSON_REMINDER";
        public const string ExtraNotificationId = "uniavio_notif_id";
        public const string ExtraTitle = "uniavio_notif_title";
        public const string ExtraBody = "uniavio_notif_body";
        public const string ExtraRoute = "uniavio_notif_route";
        public const string ExtraChannelId = "uniavio_notif_channel";
        public const string ExtraRequestId = "uniavio_notif_req_id";

        private const string AlarmsFileName = "scheduled_class_alarms.json";
        private const string ImmediateCounterPrefsName = "uniavio_notif_state";
        private const string ImmediateCounterKey = "next_immediate_id";
        private const int ImmediateIdMin = 1000;
        private const int ImmediateIdMax = 9999;

        private static readonly object FileLock = new();
        private static readonly object CounterLock = new();

        public static void EnsureNotificationChannels(global::Android.Content.Context context)
        {
            if (context == null || !OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                return;
            }

            var manager = (NotificationManager?)context.GetSystemService(global::Android.Content.Context.NotificationService);
            if (manager == null)
            {
                return;
            }

            EnsureSingleChannel(
                manager,
                NotificationScheduleLogic.ChannelReminders,
                "Przypomnienia o zajęciach",
                "Alerty przed rozpoczęciem zaplanowanych zajęć i wydarzeń.",
                NotificationImportance.High,
                enableVibration: true);

            EnsureSingleChannel(
                manager,
                NotificationScheduleLogic.ChannelChanges,
                "Zmiany w planie",
                "Powiadomienia o odwołaniach zajęć, zmianach sal oraz przesunięciach godzin.",
                NotificationImportance.High,
                enableVibration: true);

            EnsureSingleChannel(
                manager,
                NotificationScheduleLogic.ChannelAnnouncements,
                "Ogłoszenia i ankiety",
                "Komunikaty Starosty, informacje od twórców oraz nowe ankiety grupowe.",
                NotificationImportance.Default,
                enableVibration: false);
        }

        private static void EnsureSingleChannel(
            NotificationManager manager,
            string id,
            string name,
            string description,
            NotificationImportance importance,
            bool enableVibration)
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                return;
            }

            if (manager.GetNotificationChannel(id) != null)
            {
                return;
            }

            using var channel = new NotificationChannel(id, name, importance)
            {
                Description = description
            };
            channel.EnableLights(true);
            channel.EnableVibration(enableVibration);
            manager.CreateNotificationChannel(channel);
        }

        public static bool CanPostNotifications(global::Android.Content.Context context)
        {
            if (context == null)
            {
                return false;
            }

            var compatManager = NotificationManagerCompat.From(context);
            if (compatManager == null || !compatManager.AreNotificationsEnabled())
            {
                return false;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                var status = ContextCompat.CheckSelfPermission(
                    context,
                    global::Android.Manifest.Permission.PostNotifications);
                if (status != Permission.Granted)
                {
                    return false;
                }
            }

            return true;
        }

        public static int NextImmediateNotificationId(global::Android.Content.Context context)
        {
            lock (CounterLock)
            {
                try
                {
                    using var prefs = context.GetSharedPreferences(ImmediateCounterPrefsName, FileCreationMode.Private);
                    if (prefs != null)
                    {
                        int current = prefs.GetInt(ImmediateCounterKey, ImmediateIdMin);
                        int next = current >= ImmediateIdMax || current < ImmediateIdMin
                            ? ImmediateIdMin
                            : current + 1;
                        prefs.Edit()?.PutInt(ImmediateCounterKey, next)?.Apply();
                        return next;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[AndroidNotificationHelper] Counter prefs error: {ex.Message}");
                }

                return ImmediateIdMin;
            }
        }

        public static bool ShowNotification(
            global::Android.Content.Context context,
            int notificationId,
            string channelId,
            string title,
            string body,
            string? route)
        {
            if (!CanPostNotifications(context))
            {
                return false;
            }

            EnsureNotificationChannels(context);

            var manager = (NotificationManager?)context.GetSystemService(global::Android.Content.Context.NotificationService);
            if (manager == null)
            {
                return false;
            }

            string normalizedChannel = string.IsNullOrWhiteSpace(channelId)
                ? NotificationScheduleLogic.ChannelChanges
                : channelId.Trim();
            string normalizedRoute = NotificationScheduleLogic.TryNormalizeNavigationRoute(route)
                ?? NotificationScheduleLogic.RouteHome;

            using var tapIntent = new Intent(context, typeof(MainActivity));
            tapIntent.AddFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
            tapIntent.PutExtra(ExtraRoute, normalizedRoute);

            using var pendingIntent = PendingIntent.GetActivity(
                context,
                notificationId,
                tapIntent,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

            using var builder = new NotificationCompat.Builder(context, normalizedChannel);
            builder.SetContentTitle(title);
            builder.SetContentText(body);
            using (var bigText = new NotificationCompat.BigTextStyle())
            {
                bigText.BigText(body);
                builder.SetStyle(bigText);
            }

            builder.SetSmallIcon(Portal_Studenta.Resource.Drawable.ic_stat_uniavio);
            builder.SetColor(global::Android.Graphics.Color.Rgb(0x38, 0xBD, 0xF8).ToArgb());
            builder.SetAutoCancel(true);

            if (pendingIntent != null)
            {
                builder.SetContentIntent(pendingIntent);
            }

            bool isAnnouncements = string.Equals(normalizedChannel, NotificationScheduleLogic.ChannelAnnouncements, StringComparison.Ordinal);
            builder.SetPriority(isAnnouncements ? NotificationCompat.PriorityDefault : NotificationCompat.PriorityHigh);
            builder.SetDefaults((int)(NotificationDefaults.Sound | NotificationDefaults.Vibrate));

            using var notification = builder.Build();
            if (notification == null)
            {
                return false;
            }

            manager.Notify(notificationId, notification);
            return true;
        }

        public static void ScheduleAlarm(global::Android.Content.Context context, PersistedScheduledAlarm alarm)
        {
            if (context == null || alarm == null || alarm.NotificationId <= 0 || alarm.TriggerAtUtcMs <= 0)
            {
                return;
            }

            var alarmManager = (AlarmManager?)context.GetSystemService(global::Android.Content.Context.AlarmService);
            if (alarmManager == null)
            {
                return;
            }

            using var intent = CreateAlarmBroadcastIntent(context, alarm);
            using var pendingIntent = PendingIntent.GetBroadcast(
                context,
                alarm.NotificationId,
                intent,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

            if (pendingIntent == null)
            {
                return;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                if (alarmManager.CanScheduleExactAlarms())
                {
                    try
                    {
                        alarmManager.SetExactAndAllowWhileIdle(AlarmType.RtcWakeup, alarm.TriggerAtUtcMs, pendingIntent);
                        return;
                    }
                    catch (Java.Lang.SecurityException)
                    {
                        alarmManager.SetAndAllowWhileIdle(AlarmType.RtcWakeup, alarm.TriggerAtUtcMs, pendingIntent);
                        return;
                    }
                }

                alarmManager.SetAndAllowWhileIdle(AlarmType.RtcWakeup, alarm.TriggerAtUtcMs, pendingIntent);
                return;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(23))
            {
                alarmManager.SetExactAndAllowWhileIdle(AlarmType.RtcWakeup, alarm.TriggerAtUtcMs, pendingIntent);
                return;
            }

            alarmManager.Set(AlarmType.RtcWakeup, alarm.TriggerAtUtcMs, pendingIntent);
        }

        public static void CancelAlarm(global::Android.Content.Context context, int notificationId)
        {
            if (context == null || notificationId <= 0)
            {
                return;
            }

            var alarmManager = (AlarmManager?)context.GetSystemService(global::Android.Content.Context.AlarmService);
            if (alarmManager == null)
            {
                return;
            }

            using var intent = new Intent(context, typeof(LessonReminderReceiver));
            intent.SetAction(ActionLessonReminder);

            using var existing = PendingIntent.GetBroadcast(
                context,
                notificationId,
                intent,
                PendingIntentFlags.NoCreate | PendingIntentFlags.Immutable);

            if (existing != null)
            {
                alarmManager.Cancel(existing);
                existing.Cancel();
            }
        }

        public static void SyncAlarms(global::Android.Content.Context context, IReadOnlyList<ScheduledClassReminder> plan)
        {
            if (context == null)
            {
                return;
            }

            EnsureNotificationChannels(context);

            var nextAlarms = NotificationScheduleLogic.ToPersistedAlarms(plan);
            var nextIds = new HashSet<int>(nextAlarms.Select(a => a.NotificationId));

            var previousAlarms = LoadPersistedAlarms(context);
            foreach (var old in previousAlarms)
            {
                if (!nextIds.Contains(old.NotificationId))
                {
                    CancelAlarm(context, old.NotificationId);
                }
            }

            SavePersistedAlarms(context, nextAlarms);

            foreach (var alarm in nextAlarms)
            {
                ScheduleAlarm(context, alarm);
            }
        }

        public static void UpsertSingleAlarm(global::Android.Content.Context context, PersistedScheduledAlarm alarm)
        {
            if (context == null || alarm == null || alarm.NotificationId <= 0)
            {
                return;
            }

            EnsureNotificationChannels(context);

            var existing = LoadPersistedAlarms(context).ToList();
            existing.RemoveAll(a => a.NotificationId == alarm.NotificationId);
            existing.Add(alarm);

            SavePersistedAlarms(context, existing);
            ScheduleAlarm(context, alarm);
        }

        public static void RemoveAlarmsByIds(global::Android.Content.Context context, IReadOnlyCollection<int> notificationIds)
        {
            if (context == null || notificationIds == null || notificationIds.Count == 0)
            {
                return;
            }

            foreach (int id in notificationIds)
            {
                CancelAlarm(context, id);
            }

            var remaining = LoadPersistedAlarms(context)
                .Where(a => !notificationIds.Contains(a.NotificationId))
                .ToList();
            SavePersistedAlarms(context, remaining);
        }

        public static void CancelAllAlarms(global::Android.Content.Context context)
        {
            if (context == null)
            {
                return;
            }

            var existing = LoadPersistedAlarms(context);
            foreach (var alarm in existing)
            {
                CancelAlarm(context, alarm.NotificationId);
            }

            DeletePersistedAlarms(context);
        }

        public static IReadOnlyList<PersistedScheduledAlarm> LoadPersistedAlarms(global::Android.Content.Context context)
        {
            string? path = GetAlarmsFilePath(context);
            if (string.IsNullOrEmpty(path))
            {
                return Array.Empty<PersistedScheduledAlarm>();
            }

            lock (FileLock)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        return Array.Empty<PersistedScheduledAlarm>();
                    }

                    var json = File.ReadAllText(path);
                    return NotificationScheduleLogic.DeserializePersistedAlarms(json);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[AndroidNotificationHelper] Load alarms error: {ex.Message}");
                    return Array.Empty<PersistedScheduledAlarm>();
                }
            }
        }

        public static void SavePersistedAlarms(global::Android.Content.Context context, IReadOnlyList<PersistedScheduledAlarm> alarms)
        {
            string? path = GetAlarmsFilePath(context);
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            lock (FileLock)
            {
                try
                {
                    if (alarms == null || alarms.Count == 0)
                    {
                        if (File.Exists(path))
                        {
                            File.Delete(path);
                        }
                        return;
                    }

                    string? dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    string json = NotificationScheduleLogic.SerializePersistedAlarms(alarms);
                    string tmp = path + ".tmp";
                    File.WriteAllText(tmp, json);
                    File.Move(tmp, path, overwrite: true);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[AndroidNotificationHelper] Save alarms error: {ex.Message}");
                }
            }
        }

        public static void DeletePersistedAlarms(global::Android.Content.Context context)
        {
            string? path = GetAlarmsFilePath(context);
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            lock (FileLock)
            {
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                    if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[AndroidNotificationHelper] Delete alarms error: {ex.Message}");
                }
            }
        }

        private static string? GetAlarmsFilePath(global::Android.Content.Context context)
        {
            string? baseDir = context?.FilesDir?.AbsolutePath;
            return string.IsNullOrEmpty(baseDir) ? null : Path.Combine(baseDir, AlarmsFileName);
        }

        private static Intent CreateAlarmBroadcastIntent(global::Android.Content.Context context, PersistedScheduledAlarm alarm)
        {
            var intent = new Intent(context, typeof(LessonReminderReceiver));
            intent.SetAction(ActionLessonReminder);
            intent.PutExtra(ExtraNotificationId, alarm.NotificationId);
            intent.PutExtra(ExtraTitle, alarm.Title);
            intent.PutExtra(ExtraBody, alarm.Body);
            intent.PutExtra(ExtraRoute, alarm.Route);
            intent.PutExtra(ExtraChannelId, alarm.ChannelId);
            intent.PutExtra(ExtraRequestId, alarm.RequestId);
            return intent;
        }
    }
}
