using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Portal_Studenta.Models;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Kategorie powiadomień lokalnych określające docelowy kanał Androida oraz domyślną trasę po tapnięciu.
    /// </summary>
    public enum NotificationCategory
    {
        ClassReminder,
        ScheduleChange,
        Announcement,
        Poll,
        Test
    }

    /// <summary>
    /// Model utrwalanego na dysku przypomnienia systemowego (używany przez <c>AlarmManager</c> na Androidzie
    /// oraz odbiornik przywracający alarmy po restarcie urządzenia).
    /// </summary>
    public sealed class PersistedScheduledAlarm
    {
        public string RequestId { get; set; } = string.Empty;
        public int NotificationId { get; set; }
        public long TriggerAtUtcMs { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public string Route { get; set; } = NotificationScheduleLogic.RouteSchedule;
        public string ChannelId { get; set; } = NotificationScheduleLogic.ChannelReminders;
    }

    /// <summary>
    /// Reprezentuje pojedyncze zaplanowane przypomnienie przed zajęciami w kolejce systemowej.
    /// </summary>
    /// <param name="RequestId">Stabilny, deterministyczny identyfikator żądania systemowego (z prefiksem źródła).</param>
    /// <param name="NotificationId">Deterministyczny dodatni identyfikator liczbowy (np. dla Androida).</param>
    /// <param name="LessonKey">Stabilny klucz lekcji wyznaczony przez <see cref="ScheduleLogic.GetLessonKey"/>.</param>
    /// <param name="Title">Tytuł powiadomienia.</param>
    /// <param name="Body">Treść powiadomienia z typem zajęć, godziną oraz salą.</param>
    /// <param name="ClassStart">Docelowa godzina rozpoczęcia zajęć.</param>
    /// <param name="TriggerAt">Docelowy czas wyzwolenia przypomnienia.</param>
    /// <param name="Place">Znormalizowana nazwa sali.</param>
    /// <param name="Type">Znormalizowany typ zajęć.</param>
    public sealed record ScheduledClassReminder(
        string RequestId,
        int NotificationId,
        string LessonKey,
        string Title,
        string Body,
        DateTime ClassStart,
        DateTime TriggerAt,
        string Place,
        string Type);

    /// <summary>
    /// Czysta, bezstanowa logika planowania, identyfikacji oraz deduplikacji lokalnych przypomnień o zajęciach.
    /// Zapewnia stabilność identyfikatorów (bez <see cref="object.GetHashCode"/> ani ulotnego <see cref="Lesson.Id"/>),
    /// twarde ograniczenie pod limity kolejek iOS/macOS oraz wykrywanie zmian kolejki przez fingerprint SHA-256.
    /// </summary>
    public static class NotificationScheduleLogic
    {
        public const string ReminderIdPrefix = "lesson_alarm_";
        public const int DefaultHorizonDays = 14;
        public const int MaxScheduledReminders = 48;
        public const int MinLeadSeconds = 5;
        private const int MinDeterministicNotificationId = 10_000;

        public const string ChannelReminders = "uniavio_reminders";
        public const string ChannelChanges = "uniavio_changes";
        public const string ChannelAnnouncements = "uniavio_announcements";

        public const string RouteHome = "/";
        public const string RouteSchedule = "/schedule";
        public const string RouteAnnouncements = "/announcements";
        public const string RouteProfile = "/profile";
        public const string RouteUserInfoKey = "route";

        private static readonly HashSet<string> AllowedRoutes = new(StringComparer.OrdinalIgnoreCase)
        {
            RouteHome,
            RouteSchedule,
            RouteAnnouncements,
            "/notes",
            RouteProfile,
            "/starosta",
            "/admin"
        };

        private static readonly JsonSerializerOptions AlarmJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        /// <summary>
        /// Zwraca rozłączny prefiks źródła wydarzenia (<c>USER_</c>, <c>STAR_</c> lub <c>USOS_</c>),
        /// zapobiegając kolizjom między wydarzeniami własnymi, grupowymi Starosty i planem USOS.
        /// </summary>
        public static string GetSourcePrefix(Lesson lesson)
        {
            ArgumentNullException.ThrowIfNull(lesson);

            if (lesson.IsPersonal || string.Equals(lesson.Type, "WŁASNE", StringComparison.OrdinalIgnoreCase))
            {
                return "USER_";
            }

            if (string.Equals(lesson.Type, "STAR", StringComparison.OrdinalIgnoreCase))
            {
                return "STAR_";
            }

            return "USOS_";
        }

        /// <summary>
        /// Buduje stabilny, deterministyczny identyfikator powiadomienia na podstawie klucza lekcji, źródła oraz slotu czasowego.
        /// Nigdy nie używa ulotnego indeksu <see cref="Lesson.Id"/> ani <see cref="object.GetHashCode"/>.
        /// </summary>
        public static string BuildReminderRequestId(Lesson lesson, DateTime? startOverride = null)
        {
            ArgumentNullException.ThrowIfNull(lesson);

            string sourcePrefix = GetSourcePrefix(lesson);
            string lessonKey = ScheduleLogic.GetLessonKey(lesson);
            DateTime effectiveStart = startOverride ?? lesson.Start;
            string startSlot = effectiveStart.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);

            string canonical = $"{sourcePrefix}{lessonKey}|{startSlot}";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
            string shortHex = Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();

            return $"{ReminderIdPrefix}{sourcePrefix}{shortHex}";
        }

        /// <summary>
        /// Wyznacza stabilny, dodatni identyfikator liczbowy (≥ 10 000) z identyfikatora tekstowego za pomocą SHA-256.
        /// </summary>
        public static int ComputeDeterministicNotificationId(string requestId)
        {
            if (string.IsNullOrWhiteSpace(requestId))
            {
                return MinDeterministicNotificationId;
            }

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(requestId));
            int raw = ((hash[0] << 24) | (hash[1] << 16) | (hash[2] << 8) | hash[3]) & 0x7FFFFFFF;
            int range = int.MaxValue - MinDeterministicNotificationId;
            return MinDeterministicNotificationId + (raw % range);
        }

        /// <summary>
        /// Buduje posortowaną, zdeduplikowaną i ograniczoną do bezpiecznego limitu listę nadchodzących przypomnień
        /// z pełnego planu zajęć (USOS + wydarzenia prywatne <c>WŁASNE</c> + wydarzenia Starosty <c>STAR</c>).
        /// </summary>
        public static IReadOnlyList<ScheduledClassReminder> BuildReminderPlan(
            IEnumerable<Lesson>? allEvents,
            DateTime now,
            int reminderMinutes,
            bool isEnabled,
            bool notifyUpcomingClasses,
            int horizonDays = DefaultHorizonDays,
            int maxReminders = MaxScheduledReminders)
        {
            if (!isEnabled || !notifyUpcomingClasses || allEvents == null || horizonDays <= 0 || maxReminders <= 0)
            {
                return Array.Empty<ScheduledClassReminder>();
            }

            int clampedMinutes = Math.Clamp(reminderMinutes, 0, 24 * 60);
            DateTime horizonEnd = now.AddDays(horizonDays);
            var candidates = new List<ScheduledClassReminder>();

            foreach (var lesson in allEvents)
            {
                if (lesson == null || lesson.IsCanceled || lesson.Start == default)
                {
                    continue;
                }

                if (lesson.Start <= now || lesson.Start > horizonEnd)
                {
                    continue;
                }

                DateTime triggerAt = lesson.Start.AddMinutes(-clampedMinutes);
                if ((triggerAt - now).TotalSeconds <= MinLeadSeconds)
                {
                    continue;
                }

                string safeTitle = string.IsNullOrWhiteSpace(lesson.Title) ? "Zajęcia" : lesson.Title.Trim();
                string safeType = string.IsNullOrWhiteSpace(lesson.Type) ? "Zajęcia" : lesson.Type.Trim();
                string safePlace = string.IsNullOrWhiteSpace(lesson.Place) ? "Brak sali" : lesson.Place.Trim();

                string requestId = BuildReminderRequestId(lesson);
                int notificationId = ComputeDeterministicNotificationId(requestId);
                string lessonKey = ScheduleLogic.GetLessonKey(lesson);

                string notifTitle = $"⏰ Zaraz zajęcia: {safeTitle}";
                string notifBody = $"Zajęcia {safeType} o godz. {lesson.Start:HH:mm} w sali: {safePlace}";

                candidates.Add(new ScheduledClassReminder(
                    RequestId: requestId,
                    NotificationId: notificationId,
                    LessonKey: lessonKey,
                    Title: notifTitle,
                    Body: notifBody,
                    ClassStart: lesson.Start,
                    TriggerAt: triggerAt,
                    Place: safePlace,
                    Type: safeType));
            }

            if (candidates.Count == 0)
            {
                return Array.Empty<ScheduledClassReminder>();
            }

            candidates.Sort(static (a, b) =>
            {
                int cmp = a.TriggerAt.CompareTo(b.TriggerAt);
                if (cmp != 0) return cmp;
                cmp = a.ClassStart.CompareTo(b.ClassStart);
                if (cmp != 0) return cmp;
                return StringComparer.Ordinal.Compare(a.RequestId, b.RequestId);
            });

            var result = new List<ScheduledClassReminder>(Math.Min(candidates.Count, maxReminders));
            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var item in candidates)
            {
                if (!seenIds.Add(item.RequestId))
                {
                    continue;
                }

                result.Add(item);
                if (result.Count >= maxReminders)
                {
                    break;
                }
            }

            return result;
        }

        /// <summary>
        /// Wyznacza deterministyczny fingerprint SHA-256 docelowej kolejki powiadomień.
        /// Pozwala pominąć przeładowanie kolejki systemowej, gdy ani ustawienia, ani zaplanowane zajęcia nie uległy zmianie.
        /// </summary>
        public static string ComputeScheduleFingerprint(
            bool isEnabled,
            bool notifyUpcomingClasses,
            int reminderMinutes,
            IReadOnlyList<ScheduledClassReminder>? plan)
        {
            int clampedMinutes = Math.Clamp(reminderMinutes, 0, 24 * 60);
            var effectivePlan = plan ?? Array.Empty<ScheduledClassReminder>();

            var sb = new StringBuilder(64 + effectivePlan.Count * 128);
            sb.Append(isEnabled ? '1' : '0').Append('|')
              .Append(notifyUpcomingClasses ? '1' : '0').Append('|')
              .Append(clampedMinutes.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(effectivePlan.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');

            foreach (var item in effectivePlan)
            {
                sb.Append(item.RequestId).Append('|')
                  .Append(item.LessonKey).Append('|')
                  .Append(item.ClassStart.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture)).Append('|')
                  .Append(item.TriggerAt.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture)).Append('|')
                  .Append(item.Title).Append('|')
                  .Append(item.Place).Append('|')
                  .Append(item.Type).Append('\n');
            }

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(hash);
        }

        /// <summary>
        /// Wyznacza identyfikatory przestarzałych przypomnień (z prefiksem <see cref="ReminderIdPrefix"/>),
        /// które nadal znajdują się w kolejce systemowej, lecz nie należą już do docelowego planu.
        /// </summary>
        public static IReadOnlyList<string> GetStaleReminderIds(
            IEnumerable<string>? existingPendingIds,
            IReadOnlyList<ScheduledClassReminder>? desiredPlan)
        {
            if (existingPendingIds == null)
            {
                return Array.Empty<string>();
            }

            var desiredIds = new HashSet<string>(StringComparer.Ordinal);
            if (desiredPlan != null)
            {
                foreach (var item in desiredPlan)
                {
                    if (!string.IsNullOrEmpty(item.RequestId))
                    {
                        desiredIds.Add(item.RequestId);
                    }
                }
            }

            var stale = new List<string>();
            var seenStale = new HashSet<string>(StringComparer.Ordinal);

            foreach (var id in existingPendingIds)
            {
                if (string.IsNullOrEmpty(id))
                {
                    continue;
                }

                if (id.StartsWith(ReminderIdPrefix, StringComparison.Ordinal)
                    && !desiredIds.Contains(id)
                    && seenStale.Add(id))
                {
                    stale.Add(id);
                }
            }

            return stale;
        }

        /// <summary>
        /// Zwraca identyfikator dedykowanego kanału powiadomień Androida dla wskazanej kategorii.
        /// </summary>
        public static string GetAndroidChannelId(NotificationCategory category) => category switch
        {
            NotificationCategory.ClassReminder => ChannelReminders,
            NotificationCategory.Announcement or NotificationCategory.Poll => ChannelAnnouncements,
            _ => ChannelChanges
        };

        /// <summary>
        /// Zwraca domyślną trasę nawigacji Blazor po kliknięciu powiadomienia z danej kategorii.
        /// </summary>
        public static string GetDefaultRoute(NotificationCategory category) => category switch
        {
            NotificationCategory.ClassReminder or NotificationCategory.ScheduleChange => RouteSchedule,
            NotificationCategory.Announcement => RouteAnnouncements,
            NotificationCategory.Poll => RouteHome,
            NotificationCategory.Test => RouteProfile,
            _ => RouteHome
        };

        /// <summary>
        /// Normalizuje i waliduje docelową trasę nawigacji wobec białej listy widoków aplikacji.
        /// </summary>
        public static string? TryNormalizeNavigationRoute(string? route)
        {
            if (string.IsNullOrWhiteSpace(route))
            {
                return null;
            }

            string trimmed = route.Trim();
            if (!trimmed.StartsWith("/", StringComparison.Ordinal))
            {
                trimmed = "/" + trimmed;
            }

            if (trimmed.Length > 1)
            {
                trimmed = trimmed.TrimEnd('/');
            }

            string lower = trimmed.ToLowerInvariant();
            return AllowedRoutes.Contains(lower) ? lower : null;
        }

        /// <summary>
        /// Konwertuje plan przypomnień na listę lekkich rekordów do utrwalenia na Androidzie (czas w UTC ms, odpornie na lukę DST).
        /// </summary>
        public static IReadOnlyList<PersistedScheduledAlarm> ToPersistedAlarms(
            IReadOnlyList<ScheduledClassReminder>? plan,
            TimeZoneInfo? localTimeZone = null)
        {
            if (plan == null || plan.Count == 0)
            {
                return Array.Empty<PersistedScheduledAlarm>();
            }

            var tz = localTimeZone ?? TimeZoneInfo.Local;
            var result = new List<PersistedScheduledAlarm>(plan.Count);

            foreach (var item in plan)
            {
                if (item == null || item.NotificationId <= 0 || item.TriggerAt == default)
                {
                    continue;
                }

                long triggerUtcMs = ConvertToUtcUnixTimeMilliseconds(item.TriggerAt, tz);
                if (triggerUtcMs <= 0)
                {
                    continue;
                }

                result.Add(new PersistedScheduledAlarm
                {
                    RequestId = item.RequestId,
                    NotificationId = item.NotificationId,
                    TriggerAtUtcMs = triggerUtcMs,
                    Title = item.Title,
                    Body = item.Body,
                    Route = RouteSchedule,
                    ChannelId = ChannelReminders
                });
            }

            return result;
        }

        private static long ConvertToUtcUnixTimeMilliseconds(DateTime dt, TimeZoneInfo tz)
        {
            DateTime utc;
            if (dt.Kind == DateTimeKind.Utc)
            {
                utc = dt;
            }
            else
            {
                var unspecified = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
                if (tz.IsInvalidTime(unspecified))
                {
                    // Przejście na czas letni: przeskakujemy z nieistniejącej godziny do przodu o 1h (bez wyjątku).
                    unspecified = unspecified.AddHours(1);
                    while (tz.IsInvalidTime(unspecified))
                    {
                        unspecified = unspecified.AddMinutes(15);
                    }
                }

                utc = TimeZoneInfo.ConvertTimeToUtc(unspecified, tz);
            }

            return new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        }

        /// <summary>
        /// Serializuje listę alarmów do kompaktowego formatu JSON.
        /// </summary>
        public static string SerializePersistedAlarms(IReadOnlyList<PersistedScheduledAlarm>? alarms)
            => JsonSerializer.Serialize(alarms ?? Array.Empty<PersistedScheduledAlarm>(), AlarmJsonOptions);

        /// <summary>
        /// Bezpiecznie deserializuje zapisaną listę alarmów, ignorując uszkodzony JSON i niepoprawne rekordy.
        /// </summary>
        public static IReadOnlyList<PersistedScheduledAlarm> DeserializePersistedAlarms(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return Array.Empty<PersistedScheduledAlarm>();
            }

            try
            {
                var raw = JsonSerializer.Deserialize<List<PersistedScheduledAlarm>>(json, AlarmJsonOptions);
                if (raw == null || raw.Count == 0)
                {
                    return Array.Empty<PersistedScheduledAlarm>();
                }

                var valid = new List<PersistedScheduledAlarm>(raw.Count);
                foreach (var entry in raw)
                {
                    if (entry == null || entry.NotificationId <= 0 || entry.TriggerAtUtcMs <= 0 || string.IsNullOrWhiteSpace(entry.Title))
                    {
                        continue;
                    }

                    entry.Route = TryNormalizeNavigationRoute(entry.Route) ?? RouteSchedule;
                    entry.ChannelId = string.IsNullOrWhiteSpace(entry.ChannelId) ? ChannelReminders : entry.ChannelId.Trim();
                    valid.Add(entry);
                }

                return valid;
            }
            catch (JsonException)
            {
                return Array.Empty<PersistedScheduledAlarm>();
            }
            catch (Exception)
            {
                return Array.Empty<PersistedScheduledAlarm>();
            }
        }

        /// <summary>
        /// Filtruje utrwalone alarmy do wyłącznie przyszłych wpisów względem <paramref name="nowUtc"/>,
        /// usuwając duplikaty po <see cref="PersistedScheduledAlarm.NotificationId"/> i sortując rosnąco.
        /// </summary>
        public static IReadOnlyList<PersistedScheduledAlarm> FilterFutureAlarms(
            IEnumerable<PersistedScheduledAlarm>? alarms,
            DateTimeOffset nowUtc,
            int minLeadSeconds = MinLeadSeconds)
        {
            if (alarms == null)
            {
                return Array.Empty<PersistedScheduledAlarm>();
            }

            long cutoffMs = nowUtc.ToUnixTimeMilliseconds() + (Math.Max(0, minLeadSeconds) * 1000L);
            var filtered = new List<PersistedScheduledAlarm>();
            var seenIds = new HashSet<int>();

            foreach (var alarm in alarms)
            {
                if (alarm == null || alarm.NotificationId <= 0 || alarm.TriggerAtUtcMs <= cutoffMs || string.IsNullOrWhiteSpace(alarm.Title))
                {
                    continue;
                }

                if (seenIds.Add(alarm.NotificationId))
                {
                    filtered.Add(alarm);
                }
            }

            filtered.Sort(static (a, b) => a.TriggerAtUtcMs.CompareTo(b.TriggerAtUtcMs));
            return filtered;
        }

        /// <summary>
        /// Zwraca komunikat o braku uprawnień do powiadomień dopasowany do docelowej platformy (PL/EN).
        /// </summary>
        public static string FormatPermissionDeniedMessage(string? platformName, bool isEnglish)
        {
            var p = platformName?.Trim() ?? string.Empty;

            if (p.Equals("iOS", StringComparison.OrdinalIgnoreCase))
            {
                return isEnglish
                    ? "Notifications permission denied in iOS system settings."
                    : "Brak uprawnień do powiadomień w Ustawieniach systemu (iOS).";
            }

            if (p.Equals("MacCatalyst", StringComparison.OrdinalIgnoreCase)
                || p.Equals("macOS", StringComparison.OrdinalIgnoreCase))
            {
                return isEnglish
                    ? "Notifications permission denied in macOS System Settings."
                    : "Brak uprawnień do powiadomień w Ustawieniach systemowych macOS.";
            }

            if (p.Equals("Android", StringComparison.OrdinalIgnoreCase))
            {
                return isEnglish
                    ? "Notifications permission denied in Android app settings."
                    : "Brak uprawnień do powiadomień w Ustawieniach aplikacji Android.";
            }

            return isEnglish
                ? "Notifications permission denied in system settings."
                : "Brak uprawnień do powiadomień w Ustawieniach systemu.";
        }

        /// <summary>
        /// Buduje stabilną sygnaturę zmiany zajęć używaną do deduplikacji powiadomień i migracji kodu pokoju.
        /// </summary>
        public static string BuildLessonNotificationSignature(string key, bool isCanceled, DateTime start, string? place)
        {
            var safePlace = (place ?? string.Empty).Replace(";", ",");
            return $"{key}|C:{isCanceled}|S:{start:yyyyMMddHHmm}|P:{safePlace}";
        }

        /// <summary>
        /// Przenosi zapisany baseline powiadomień grupy przy zmianie kodu pokoju (OLD -> NEW).
        /// </summary>
        public static string MigrateGroupBaseline(string? currentBaselineGroup, string? oldGroupCode, string? newGroupCode)
        {
            var normNew = newGroupCode?.Trim().ToUpperInvariant() ?? string.Empty;
            if (string.IsNullOrEmpty(normNew))
            {
                return currentBaselineGroup?.Trim().ToUpperInvariant() ?? string.Empty;
            }

            var normOld = oldGroupCode?.Trim().ToUpperInvariant() ?? string.Empty;
            var normBaseline = currentBaselineGroup?.Trim().ToUpperInvariant() ?? string.Empty;
            if (string.IsNullOrEmpty(normBaseline) || string.Equals(normBaseline, normOld, StringComparison.OrdinalIgnoreCase))
            {
                return normNew;
            }

            return normNew;
        }

        /// <summary>
        /// Czysta ewaluacja paczki zdarzeń grupowych dla powiadomień (plan, ogłoszenia, ankiety):
        /// przy pierwszym wejściu do grupy lub przełączeniu na inny pokój zapisuje cichy baseline bez wysypu powiadomień.
        /// </summary>
        public static (IReadOnlyList<string> ItemsToNotify, string UpdatedBaselineGroup, bool IsInitialSeed) EvaluateGroupNotificationBatch(
            string? currentGroupCode,
            string? storedBaselineGroup,
            ISet<string> knownSignatures,
            IEnumerable<string> incomingSignatures,
            bool canCommitBaseline = true)
        {
            ArgumentNullException.ThrowIfNull(knownSignatures);
            ArgumentNullException.ThrowIfNull(incomingSignatures);

            var normGroup = currentGroupCode?.Trim().ToUpperInvariant() ?? string.Empty;
            var normStored = storedBaselineGroup?.Trim().ToUpperInvariant() ?? string.Empty;
            if (string.IsNullOrEmpty(normGroup))
            {
                return (Array.Empty<string>(), normStored, false);
            }

            bool isInitialSeed = !string.Equals(normStored, normGroup, StringComparison.OrdinalIgnoreCase);
            if (!canCommitBaseline)
            {
                return (Array.Empty<string>(), normStored, isInitialSeed);
            }

            var itemsToNotify = new List<string>();
            foreach (var sig in incomingSignatures)
            {
                if (string.IsNullOrWhiteSpace(sig)) continue;
                if (knownSignatures.Add(sig) && !isInitialSeed)
                {
                    itemsToNotify.Add(sig);
                }
            }

            return (itemsToNotify, normGroup, isInitialSeed);
        }
    }
}
