using System;
using System.Collections.Generic;
using Portal_Studenta.Services;
using Xunit;

namespace PortalStudenta.Tests
{
    public class AnnouncementFilterAndSortTests
    {
        [Fact]
        public void FilterAndSort_RemovesExpiredAnnouncements()
        {
            var now = new DateTime(2026, 10, 10, 12, 0, 0);
            var items = new List<AnnouncementItem>
            {
                new AnnouncementItem { Title = "Wygasłe", ExpireDate = now.AddMinutes(-5), CreatedAt = now.AddDays(-1) },
                new AnnouncementItem { Title = "Aktywne", ExpireDate = now.AddHours(2), CreatedAt = now.AddHours(-1) },
                new AnnouncementItem { Title = "Stałe (brak daty wygaśnięcia)", ExpireDate = default, CreatedAt = now.AddDays(-2) }
            };

            var result = AnnouncementLogic.FilterAndSort(items, now);

            Assert.Equal(2, result.Count);
            Assert.Contains(result, a => a.Title == "Aktywne");
            Assert.Contains(result, a => a.Title == "Stałe (brak daty wygaśnięcia)");
            Assert.DoesNotContain(result, a => a.Title == "Wygasłe");
        }

        [Fact]
        public void FilterAndSort_SortsPriorityAnnouncementsFirst()
        {
            var now = new DateTime(2026, 10, 10, 12, 0, 0);
            var normalNewer = new AnnouncementItem { Title = "Normalne Nowsze", IsPriority = false, CreatedAt = now.AddMinutes(-5) };
            var normalOlder = new AnnouncementItem { Title = "Normalne Starsze", IsPriority = false, CreatedAt = now.AddMinutes(-30) };
            var priorityOlder = new AnnouncementItem { Title = "Pilne Starsze", IsPriority = true, CreatedAt = now.AddMinutes(-60) };

            var result = AnnouncementLogic.FilterAndSort(new[] { normalNewer, priorityOlder, normalOlder }, now);

            Assert.Equal("Pilne Starsze", result[0].Title);
            Assert.Equal("Normalne Nowsze", result[1].Title);
            Assert.Equal("Normalne Starsze", result[2].Title);
        }

        [Fact]
        public void FilterAndSort_WithinSamePriority_SortsNewestFirst()
        {
            var now = new DateTime(2026, 10, 10, 12, 0, 0);
            var a1 = new AnnouncementItem { Title = "A", CreatedAt = now.AddHours(-3) };
            var a2 = new AnnouncementItem { Title = "B", CreatedAt = now.AddHours(-1) };
            var a3 = new AnnouncementItem { Title = "C", CreatedAt = now.AddHours(-2) };

            var result = AnnouncementLogic.FilterAndSort(new[] { a1, a2, a3 }, now);

            Assert.Equal(new[] { "B", "C", "A" }, new[] { result[0].Title, result[1].Title, result[2].Title });
        }

        [Fact]
        public void FilterAndSort_HandlesNullOrEmptyCollections()
        {
            Assert.Empty(AnnouncementLogic.FilterAndSort(null, DateTime.Now));
            Assert.Empty(AnnouncementLogic.FilterAndSort(new List<AnnouncementItem>(), DateTime.Now));
        }

        [Fact]
        public void FormatDisplayTime_Today_ReturnsDzisiajFormat()
        {
            var today = new DateTime(2026, 10, 10);
            var time = new DateTime(2026, 10, 10, 15, 30, 0);

            var formatted = AnnouncementLogic.FormatDisplayTime(time, today);

            Assert.Equal("Dzisiaj 15:30", formatted);
        }

        [Fact]
        public void FormatDisplayTime_OtherDate_ReturnsDayMonthFormat()
        {
            var today = new DateTime(2026, 10, 10);
            var time = new DateTime(2026, 10, 5, 9, 15, 0);

            var formatted = AnnouncementLogic.FormatDisplayTime(time, today);

            Assert.Equal("05.10 09:15", formatted);
        }

        [Fact]
        public void FormatDisplayTime_Default_ReturnsEmptyString()
        {
            var today = new DateTime(2026, 10, 10);
            Assert.Equal(string.Empty, AnnouncementLogic.FormatDisplayTime(default, today));
        }

        [Fact]
        public void GetDashboardAnnouncements_OlderImportantAnnouncementRanksAboveNormalTodayAndExcludesSystem()
        {
            var now = new DateTime(2026, 11, 27, 14, 0, 0);
            var systemNews = new AnnouncementItem
            {
                Title = "Alert systemowy",
                IsSystem = true,
                IsPriority = true,
                CreatedAt = now
            };
            var normalToday = new AnnouncementItem
            {
                Title = "Zwykłe z dzisiaj",
                IsPriority = false,
                CreatedAt = now.AddMinutes(-10)
            };
            var normalYesterday = new AnnouncementItem
            {
                Title = "Zwykłe z wczoraj",
                IsPriority = false,
                CreatedAt = now.AddDays(-1)
            };
            var olderImportant = new AnnouncementItem
            {
                Title = "Ważne sprzed 5 dni",
                IsPriority = true,
                CreatedAt = now.AddDays(-5)
            };
            var newerImportant = new AnnouncementItem
            {
                Title = "Ważne z wczoraj",
                IsPriority = true,
                CreatedAt = now.AddDays(-1)
            };

            var result = AnnouncementLogic.GetDashboardAnnouncements(
                new[] { normalToday, olderImportant, systemNews, normalYesterday, newerImportant },
                now,
                maxCount: 3);

            Assert.Equal(
                new[] { "Ważne z wczoraj", "Ważne sprzed 5 dni", "Zwykłe z dzisiaj" },
                result.Select(a => a.Title).ToArray());
            Assert.DoesNotContain(result, a => a.IsSystem);
        }

        [Fact]
        public void FilterAndSort_SupportsUtcAndLegacyLocalExpireDatesConsistently()
        {
            var nowUtc = new DateTime(2026, 10, 10, 12, 0, 0, DateTimeKind.Utc);
            var activeUtc = new AnnouncementItem { Title = "Aktywne UTC", CreatedAt = nowUtc.AddMinutes(-10), ExpireDate = nowUtc.AddMinutes(30) };
            var expiredUtc = new AnnouncementItem { Title = "Wygasłe UTC", CreatedAt = nowUtc.AddMinutes(-20), ExpireDate = nowUtc.AddMinutes(-1) };
            var legacyExpiredLocal = new AnnouncementItem
            {
                Title = "Legacy lokalne wygasłe",
                CreatedAt = nowUtc.ToLocalTime().AddHours(-2),
                ExpireDate = nowUtc.ToLocalTime().AddMinutes(-5)
            };
            var legacyActiveLocal = new AnnouncementItem
            {
                Title = "Legacy lokalne aktywne",
                CreatedAt = nowUtc.ToLocalTime().AddHours(-1),
                ExpireDate = nowUtc.ToLocalTime().AddHours(1)
            };

            var result = AnnouncementLogic.FilterAndSort(
                new[] { activeUtc, expiredUtc, legacyExpiredLocal, legacyActiveLocal },
                nowUtc);

            Assert.Equal(new[] { "Aktywne UTC", "Legacy lokalne aktywne" }, result.Select(a => a.Title).ToArray());
        }

        [Fact]
        public void FormatDisplayTime_ConvertsUtcCreatedAtToLocalTimeForDisplay()
        {
            var utcTime = new DateTime(2026, 10, 10, 12, 0, 0, DateTimeKind.Utc);
            var expectedLocal = utcTime.ToLocalTime();

            var formattedSameDay = AnnouncementLogic.FormatDisplayTime(utcTime, expectedLocal.Date);
            Assert.Equal($"Dzisiaj {expectedLocal:HH:mm}", formattedSameDay);

            var formattedOtherDay = AnnouncementLogic.FormatDisplayTime(utcTime, expectedLocal.Date.AddDays(1));
            Assert.Equal($"{expectedLocal:dd.MM} {expectedLocal:HH:mm}", formattedOtherDay);
        }
    }
}
