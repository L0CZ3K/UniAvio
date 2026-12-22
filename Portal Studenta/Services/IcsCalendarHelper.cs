using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Portal_Studenta.Models;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Czysta logika biznesowa generowania plików kalendarza iCalendar (RFC 5545).
    /// Nie zależy od API platformowego (.NET MAUI), co umożliwia pełne testowanie jednostkowe.
    /// </summary>
    public static class IcsCalendarHelper
    {
        private static readonly TimeZoneInfo WarsawTimeZone = ResolveWarsawTimeZone();

        private static TimeZoneInfo ResolveWarsawTimeZone()
        {
            foreach (var id in new[] { "Europe/Warsaw", "Central European Standard Time" })
            {
                try
                {
                    return TimeZoneInfo.FindSystemTimeZoneById(id);
                }
                catch
                {
                }
            }

            return TimeZoneInfo.Utc;
        }

        public static string GenerateDeterministicUid(Lesson lesson)
        {
            var lessonKey = ScheduleLogic.GetLessonKey(lesson);
            var hashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lessonKey)))[..32].ToLowerInvariant();
            return $"uniavio_{hashHex}@uniavio.app";
        }

        public static DateTime ConvertLessonTimeToUtc(DateTime dateTime)
        {
            if (dateTime.Kind == DateTimeKind.Utc)
            {
                return dateTime;
            }

            var unspecified = DateTime.SpecifyKind(dateTime, DateTimeKind.Unspecified);
            if (WarsawTimeZone.IsInvalidTime(unspecified))
            {
                unspecified = unspecified.AddHours(1);
            }

            return TimeZoneInfo.ConvertTimeToUtc(unspecified, WarsawTimeZone);
        }

        private static void AppendCrLf(StringBuilder sb, string line) => sb.Append(line).Append("\r\n");

        public static string GenerateIcs(
            IEnumerable<Lesson>? lessons,
            string calendarName = "UniAvio - Plan Zajęć",
            bool includeAlarms = true,
            bool includeCanceled = false)
        {
            var sb = new StringBuilder();
            AppendCrLf(sb, "BEGIN:VCALENDAR");
            AppendCrLf(sb, "VERSION:2.0");
            AppendCrLf(sb, "PRODID:-//UniAvio//Portal Studenta//PL");
            AppendCrLf(sb, "CALSCALE:GREGORIAN");
            AppendCrLf(sb, "METHOD:PUBLISH");
            AppendCrLf(sb, $"X-WR-CALNAME:{EscapeIcs(calendarName)}");
            AppendCrLf(sb, "X-WR-TIMEZONE:Europe/Warsaw");

            if (lessons == null)
            {
                AppendCrLf(sb, "END:VCALENDAR");
                return sb.ToString();
            }

            var nowUtc = DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ");

            foreach (var lesson in lessons)
            {
                if (lesson == null) continue;
                if (lesson.IsCanceled && !includeCanceled)
                    continue;

                var startUtc = ConvertLessonTimeToUtc(lesson.Start).ToString("yyyyMMddTHHmmssZ");
                var endUtc = ConvertLessonTimeToUtc(lesson.End).ToString("yyyyMMddTHHmmssZ");
                var uid = GenerateDeterministicUid(lesson);

                var summary = $"{lesson.Title} ({lesson.Type})";
                if (lesson.IsCanceled) summary = $"[ODWOŁANE] {summary}";

                var descLines = new List<string>();
                if (!string.IsNullOrWhiteSpace(lesson.Person)) descLines.Add($"Prowadzący: {lesson.Person}");
                if (!string.IsNullOrWhiteSpace(lesson.Group)) descLines.Add($"Grupa: Gr. {lesson.Group}");
                if (!string.IsNullOrWhiteSpace(lesson.Place)) descLines.Add($"Sala: {lesson.Place}");
                if (!string.IsNullOrWhiteSpace(lesson.Desc)) descLines.Add($"Uwagi: {lesson.Desc}");
                if (lesson.HasExam)
                {
                    descLines.Add(string.IsNullOrWhiteSpace(lesson.ExamDetails)
                        ? "⚠️ EGZAMIN / KOLOKWIUM"
                        : $"⚠️ EGZAMIN / KOLOKWIUM: {lesson.ExamDetails}");
                }
                if (lesson.HasTask) descLines.Add($"Zadanie: {lesson.TaskDetails}");

                AppendCrLf(sb, "BEGIN:VEVENT");
                AppendCrLf(sb, $"UID:{uid}");
                AppendCrLf(sb, $"DTSTAMP:{nowUtc}");
                AppendCrLf(sb, $"DTSTART:{startUtc}");
                AppendCrLf(sb, $"DTEND:{endUtc}");
                AppendCrLf(sb, $"SUMMARY:{EscapeIcs(summary)}");
                if (!string.IsNullOrWhiteSpace(lesson.Place))
                {
                    AppendCrLf(sb, $"LOCATION:{EscapeIcs(lesson.Place)}");
                }
                AppendCrLf(sb, $"DESCRIPTION:{EscapeIcs(string.Join("\n", descLines))}");
                AppendCrLf(sb, lesson.IsCanceled ? "STATUS:CANCELLED" : "STATUS:CONFIRMED");

                if (includeAlarms && !lesson.IsCanceled)
                {
                    AppendCrLf(sb, "BEGIN:VALARM");
                    AppendCrLf(sb, "TRIGGER:-PT15M");
                    AppendCrLf(sb, "ACTION:DISPLAY");
                    AppendCrLf(sb, $"DESCRIPTION:Zajęcia {EscapeIcs(lesson.Title)} za 15 minut");
                    AppendCrLf(sb, "END:VALARM");
                }

                AppendCrLf(sb, "END:VEVENT");
            }

            AppendCrLf(sb, "END:VCALENDAR");
            return sb.ToString();
        }

        public static string EscapeIcs(string? text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;

            bool needsEscape = false;
            foreach (char c in text)
            {
                if (c is '\\' or ';' or ',' or '\r' or '\n')
                {
                    needsEscape = true;
                    break;
                }
            }

            if (!needsEscape) return text;

            var sb = new StringBuilder(text.Length + 16);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case ';': sb.Append("\\;"); break;
                    case ',': sb.Append("\\,"); break;
                    case '\r':
                        if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                        sb.Append("\\n");
                        break;
                    case '\n': sb.Append("\\n"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }
    }
}
