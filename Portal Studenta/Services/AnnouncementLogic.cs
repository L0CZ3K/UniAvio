using System;
using System.Collections.Generic;
using System.Linq;

namespace Portal_Studenta.Services
{
    public class AnnouncementItem
    {
        public string Uid { get; set; } = Guid.NewGuid().ToString();
        public string Title { get; set; } = string.Empty;
        public string ShortContent { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
        public string Author { get; set; } = string.Empty;
        public bool IsSystem { get; set; }
        public bool IsPriority { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime ExpireDate { get; set; }

        public string DisplayTime => AnnouncementLogic.FormatDisplayTime(
            AnnouncementLogic.ToDisplayLocalTime(CreatedAt),
            DateTime.Today);
    }

    /// <summary>
    /// Czysta logika biznesowa filtrowania, sortowania i formatowania ogłoszeń.
    /// Zapewnia brak zależności od .NET MAUI i 100% testowalność.
    /// </summary>
    public static class AnnouncementLogic
    {
        public static DateTime NormalizeToUtc(DateTime dt)
        {
            if (dt == default) return default;
            return dt.Kind switch
            {
                DateTimeKind.Utc => dt,
                DateTimeKind.Local => dt.ToUniversalTime(),
                _ => DateTime.SpecifyKind(dt, DateTimeKind.Local).ToUniversalTime()
            };
        }

        public static DateTime ToDisplayLocalTime(DateTime dt)
        {
            if (dt == default) return default;
            return dt.Kind == DateTimeKind.Utc ? dt.ToLocalTime() : dt;
        }

        public static List<AnnouncementItem> FilterAndSort(IEnumerable<AnnouncementItem>? items, DateTime now)
        {
            if (items == null) return new List<AnnouncementItem>();

            bool compareInUtc = now.Kind == DateTimeKind.Utc;

            return items
                .Where(n => n != null && (n.ExpireDate == default || ToComparable(n.ExpireDate, compareInUtc) > now))
                .OrderByDescending(n => n.IsPriority)
                .ThenByDescending(n => ToComparable(n.CreatedAt, compareInUtc))
                .ToList();
        }

        private static DateTime ToComparable(DateTime dt, bool inUtc)
        {
            if (dt == default) return default;
            return inUtc ? NormalizeToUtc(dt) : ToDisplayLocalTime(dt);
        }

        /// <summary>
        /// Zwraca posortowane ogłoszenia do sekcji „Tablica ogłoszeń” na Panelu głównym
        /// (bez ogłoszeń systemowych, najważniejsze u góry, następnie chronologicznie malejąco).
        /// </summary>
        public static List<AnnouncementItem> GetDashboardAnnouncements(
            IEnumerable<AnnouncementItem>? items,
            DateTime now,
            int maxCount = 3)
        {
            var sorted = FilterAndSort(items, now)
                .Where(n => !n.IsSystem);

            return maxCount > 0
                ? sorted.Take(maxCount).ToList()
                : sorted.ToList();
        }

        public static string FormatDisplayTime(DateTime createdAt, DateTime today)
        {
            if (createdAt == default) return string.Empty;

            var localCreated = ToDisplayLocalTime(createdAt);
            return localCreated.Date == today.Date
                ? $"Dzisiaj {localCreated:HH:mm}"
                : $"{localCreated:dd.MM} {localCreated:HH:mm}";
        }
    }
}
