using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Portal_Studenta.Models;
using Portal_Studenta.Services;
using Xunit;

namespace PortalStudenta.Tests
{
    public class PreReleaseBugFixesTests
    {
        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "database.rules.json")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
            throw new InvalidOperationException("Nie znaleziono katalogu głównego repozytorium.");
        }

        private static Lesson CreateFutureLesson(string title = "Algorytmy", string type = "LAB", string place = "Sala 101")
        {
            var start = DateTime.Today.AddDays(3).AddHours(10);
            var end = start.AddMinutes(90);
            return new Lesson
            {
                Id = 42,
                Title = title,
                Type = type,
                Start = start,
                End = end,
                OriginalStart = start,
                OriginalEnd = end,
                Place = place,
                OriginalPlace = place,
                Group = "1"
            };
        }

        [Fact]
        public void ExamAndTask_OnSameLesson_AreStoredReadAndDeletedIndependently()
        {
            var lesson = CreateFutureLesson();
            var key = ScheduleLogic.GetLessonKey(lesson);

            // Grupowe kolokwium i prywatne zadanie na tych samych zajęciach
            var mod = new LessonModification
            {
                LessonKey = key,
                Title = lesson.Title,
                OriginalStart = lesson.OriginalStart,
                HasExam = true,
                ExamDetails = "Kolokwium nr 1 z drzew",
                IsExamGlobal = true,
                ExamAuthorId = "starosta_uid",
                HasTask = true,
                TaskDetails = "Lista zadań 3",
                IsTaskGlobal = false,
                TaskAuthorId = "student_uid",
                IsGroupModification = true,
                GroupCode = "GRP_TEST1"
            };

            var mods = new Dictionary<string, LessonModification>(StringComparer.OrdinalIgnoreCase) { [key] = mod };
            ScheduleLogic.ApplyModifications(new List<Lesson> { lesson }, mods);

            Assert.True(lesson.HasExam);
            Assert.Equal("Kolokwium nr 1 z drzew", lesson.ExamDetails);
            Assert.True(lesson.IsExamGlobal);
            Assert.Equal("starosta_uid", lesson.ExamAuthorId);

            Assert.True(lesson.HasTask);
            Assert.Equal("Lista zadań 3", lesson.TaskDetails);
            Assert.False(lesson.IsTaskGlobal);
            Assert.Equal("student_uid", lesson.TaskAuthorId);

            // Eksport ICS zawiera oba opisy
            var ics = IcsCalendarHelper.GenerateIcs(new[] { lesson }, includeAlarms: false);
            Assert.Contains("Kolokwium nr 1 z drzew", ics);
            Assert.Contains("Lista zadań 3", ics);

            // Usunięcie kolokwium NIE może ruszyć zadania
            mod.ClearTaskOrExam(clearExamOnly: true);
            ScheduleLogic.ApplyModifications(new List<Lesson> { lesson }, mods);

            Assert.False(lesson.HasExam);
            Assert.Equal(string.Empty, lesson.ExamDetails);
            Assert.False(lesson.IsExamGlobal);
            Assert.True(lesson.HasTask);
            Assert.Equal("Lista zadań 3", lesson.TaskDetails);
            Assert.False(lesson.IsTaskGlobal);
            Assert.True(mod.HasActiveModifications());

            // Usunięcie zadania czyści tylko zadanie
            mod.ClearTaskOrExam(clearExamOnly: false);
            ScheduleLogic.ApplyModifications(new List<Lesson> { lesson }, mods);

            Assert.False(lesson.HasTask);
            Assert.Equal(string.Empty, lesson.TaskDetails);
            Assert.False(mod.HasActiveModifications());
        }

        [Fact]
        public void LessonModification_LegacyExamStoredInTaskDetails_StillExposesExamDetails()
        {
            var legacyExamMod = new LessonModification
            {
                LessonKey = "ALG_WYK_202612010800_ALL",
                Title = "Algorytmy",
                HasExam = true,
                HasTask = false,
                ExamDetails = null,
                TaskDetails = "Zakres: sortowanie"
            };

            Assert.Equal("Zakres: sortowanie", legacyExamMod.GetEffectiveExamDetails());

            var lesson = CreateFutureLesson("Algorytmy", "WYK", "Aula A");
            var key = ScheduleLogic.GetLessonKey(lesson);
            legacyExamMod.LessonKey = key;
            legacyExamMod.OriginalStart = lesson.OriginalStart;

            ScheduleLogic.ApplyModifications(
                new List<Lesson> { lesson },
                new Dictionary<string, LessonModification>(StringComparer.OrdinalIgnoreCase) { [key] = legacyExamMod });

            Assert.True(lesson.HasExam);
            Assert.Equal("Zakres: sortowanie", lesson.ExamDetails);
            Assert.False(lesson.HasTask);
            Assert.Equal(string.Empty, lesson.TaskDetails);
        }

        [Fact]
        public void ScheduleLogic_MoveDateHelpers_AreCultureInvariantAndSafeNearMidnight()
        {
            var originalCulture = CultureInfo.CurrentCulture;
            try
            {
                foreach (var cultureName in new[] { "pl-PL", "en-US", "de-DE" })
                {
                    CultureInfo.CurrentCulture = new CultureInfo(cultureName);
                    var date = new DateOnly(2026, 12, 22);
                    var formatted = ScheduleLogic.FormatIsoDate(date);
                    Assert.Equal("2026-12-22", formatted);
                    Assert.True(ScheduleLogic.TryParseIsoDate(formatted, out var parsed));
                    Assert.Equal(date, parsed);
                    Assert.False(ScheduleLogic.TryParseIsoDate("", out _));
                    Assert.False(ScheduleLogic.TryParseIsoDate("0002-12-22", out _));
                    Assert.False(ScheduleLogic.TryParseIsoDate("22.12.2026", out _));
                }
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
            }

            var lateLesson = new Lesson
            {
                Start = new DateTime(2023, 1, 1, 23, 15, 0),
                End = new DateTime(2023, 1, 1, 0, 45, 0)
            };
            var (_, start, end) = ScheduleLogic.ResolveInitialMoveDateTime(lateLesson, new DateTime(2026, 12, 22, 12, 0, 0));
            Assert.Equal(new TimeOnly(23, 15), start);
            Assert.True(end > start);
        }

        [Fact]
        public void RoomIdMigrationAndNotificationBaseline_PreventFloodAndSupportNormalAnnouncements()
        {
            var root = FindRepoRoot();
            var appStateSrc = File.ReadAllText(Path.Combine(root, "Portal Studenta/Services/AppState.cs"));
            var coreSrc = File.ReadAllText(Path.Combine(root, "Portal Studenta/Services/Schedule/ScheduleService.Core.cs"));
            var cloudSrc = File.ReadAllText(Path.Combine(root, "Portal Studenta/Services/Schedule/ScheduleService.CloudSync.cs"));
            var modSrc = File.ReadAllText(Path.Combine(root, "Portal Studenta/Services/Schedule/ScheduleService.Modifications.cs"));
            var annSrc = File.ReadAllText(Path.Combine(root, "Portal Studenta/Services/AnnouncementService.cs"));
            var notifSrc = File.ReadAllText(Path.Combine(root, "Portal Studenta/Services/NotificationService.cs"));
            var starostaGroupSrc = File.ReadAllText(Path.Combine(root, "Portal Studenta/Components/Starosta/StarostaGroupTab.razor"));
            var firebaseGroupsSrc = File.ReadAllText(Path.Combine(root, "Portal Studenta/Services/Firebase/FirebaseService.Groups.cs"));

            // Migracja ID pokoju przenosi baseline i nie odpala PurgeGroupScheduleData
            Assert.Contains("OnGroupCodeMigrated", appStateSrc);
            Assert.Contains("MigrateActiveGroupCode", coreSrc);
            Assert.Contains("AppState.MigrateGroupCode(currentCode, targetCode)", starostaGroupSrc);
            Assert.Contains("appState.MigrateGroupCode(", firebaseGroupsSrc);
            Assert.Contains("notif_baseline_group_schedule", coreSrc);
            Assert.Contains("notif_baseline_group_announcements", coreSrc);
            Assert.Contains("notif_baseline_group_polls", coreSrc);

            // Cichy baseline przy pierwszym wejściu do grupy + dedup własnych modyfikacji
            Assert.Contains("isInitialGroupBaseline", cloudSrc);
            Assert.Contains("RecordOwnLessonNotificationSignatureLocked", modSrc);
            Assert.Contains("effectivePrevPlace", cloudSrc);
            Assert.Contains("effectivePrevStart", cloudSrc);

            // Zwykłe ogłoszenia Starosty nie są już wycinane przez (item.IsPriority || item.IsSystem)
            Assert.DoesNotContain("item.IsPriority || item.IsSystem", annSrc);
            Assert.Contains("AnnouncementsBaselineGroupPrefKey", annSrc);
            Assert.Contains("MarkAnnouncementAsKnown", annSrc);
            Assert.Contains("PollsBaselineGroupPrefKey", notifSrc);
            Assert.Contains("ProcessIncomingGroupPolls", notifSrc);
        }

        [Fact]
        public void GroupNotificationBaseline_InitialJoinAndRoomIdMigration_EmitZeroDuplicateNotifications()
        {
            var known = new HashSet<string>(StringComparer.Ordinal);
            var sig1 = NotificationScheduleLogic.BuildLessonNotificationSignature("ALG_WYK_1", true, new DateTime(2026, 12, 23, 8, 0, 0), "Aula A");
            var sig2 = NotificationScheduleLogic.BuildLessonNotificationSignature("FIZ_LAB_2", false, new DateTime(2026, 12, 23, 10, 0, 0), "Sala 202");

            // 1. Pierwsze dołączenie do grupy OLD123 z istniejącymi wpisami -> 0 powiadomień, baseline = OLD123
            var seedResult = NotificationScheduleLogic.EvaluateGroupNotificationBatch(
                "OLD123", "", known, new[] { sig1 }, canCommitBaseline: true);
            Assert.Empty(seedResult.ItemsToNotify);
            Assert.True(seedResult.IsInitialSeed);
            Assert.Equal("OLD123", seedResult.UpdatedBaselineGroup);

            // 2. Nowa zmiana w tej samej grupie OLD123 -> 1 powiadomienie
            var newItemResult = NotificationScheduleLogic.EvaluateGroupNotificationBatch(
                "OLD123", seedResult.UpdatedBaselineGroup, known, new[] { sig1, sig2 }, canCommitBaseline: true);
            Assert.Equal(new[] { sig2 }, newItemResult.ItemsToNotify);
            Assert.False(newItemResult.IsInitialSeed);

            // 3. Migracja ID pokoju OLD123 -> NEW456: zmigrowane wpisy dają 0 powiadomień, a nowy wpis po migracji daje 1
            var migratedBaseline = NotificationScheduleLogic.MigrateGroupBaseline(newItemResult.UpdatedBaselineGroup, "OLD123", "NEW456");
            Assert.Equal("NEW456", migratedBaseline);

            var afterMigration = NotificationScheduleLogic.EvaluateGroupNotificationBatch(
                "NEW456", migratedBaseline, known, new[] { sig1, sig2 }, canCommitBaseline: true);
            Assert.Empty(afterMigration.ItemsToNotify);

            var sig3 = NotificationScheduleLogic.BuildLessonNotificationSignature("BAZY_CW_3", false, new DateTime(2026, 12, 24, 12, 0, 0), "Sala 404");
            var newAfterMigration = NotificationScheduleLogic.EvaluateGroupNotificationBatch(
                "NEW456", migratedBaseline, known, new[] { sig1, sig2, sig3 }, canCommitBaseline: true);
            Assert.Equal(new[] { sig3 }, newAfterMigration.ItemsToNotify);

            // 4. Przełączenie na NEW456 na innym urządzeniu (które miało jeszcze baseline OLD123) -> 0 powiadomień i aktualizacja baseline
            var otherDeviceKnown = new HashSet<string>(StringComparer.Ordinal) { sig1 };
            var otherDeviceSync = NotificationScheduleLogic.EvaluateGroupNotificationBatch(
                "NEW456", "OLD123", otherDeviceKnown, new[] { sig1, sig2, sig3 }, canCommitBaseline: true);
            Assert.Empty(otherDeviceSync.ItemsToNotify);
            Assert.True(otherDeviceSync.IsInitialSeed);
            Assert.Equal("NEW456", otherDeviceSync.UpdatedBaselineGroup);
        }

        [Fact]
        public void HomePollCard_HasSpacingClassAndRenamedLabel()
        {
            var root = FindRepoRoot();
            var pollCard = File.ReadAllText(Path.Combine(root, "Portal Studenta/Components/Home/HomeActivePollCard.razor"));
            var homeCss = File.ReadAllText(Path.Combine(root, "Portal Studenta/wwwroot/css/home.css"));

            Assert.Contains("class=\"home-poll-card\"", pollCard);
            Assert.Contains("\"Poll\" : \"Ankieta\"", pollCard);
            Assert.DoesNotContain("Głosowanie grupy", pollCard);
            Assert.Contains(".home-poll-card", homeCss);
            Assert.Contains("margin-top: 26px;", homeCss);
        }

        [Fact]
        public void NoteService_BuildFolderHierarchy_LocalizesSystemFoldersToEnglish_PreservingUsosSubjectName()
        {
            var noteService = new NoteService();
            var lessons = new List<Lesson>
            {
                new()
                {
                    Title = "Analiza Matematyczna",
                    Type = "WYK",
                    Group = "ALL"
                },
                new()
                {
                    Title = "Analiza Matematyczna",
                    Type = "LAB",
                    Group = "1"
                }
            };

            var enTree = noteService.BuildFolderHierarchy(lessons, "en-US");
            Assert.Contains(enTree, f => f.Id == "system_all" && f.Name == "All notes");
            Assert.Contains(enTree, f => f.Id == "system_pinned" && f.Name == "Pinned");
            Assert.Contains(enTree, f => f.Id == "system_devices" && f.Name == "My devices");
            Assert.Contains(enTree, f => f.Id == "system_local" && f.Name == "Local only");
            Assert.Contains(enTree, f => f.Id == "system_shared" && f.Name == "Shared with group");
            Assert.Contains(enTree, f => f.Id == "system_uncategorized" && f.Name == "Personal / Loose notes");
            Assert.Contains(enTree, f => f.Id == "system_trash" && f.Name == "Trash (7 days)");

            var subjectNode = enTree.FirstOrDefault(f => f.FolderType == NoteFolderType.Subject);
            Assert.NotNull(subjectNode);
            Assert.Equal("Analiza Matematyczna", subjectNode.Name); // nazwa przedmiotu z USOS bez zmian
            Assert.Contains(subjectNode.Children, c => c.Name == "Lecture");
            Assert.Contains(subjectNode.Children, c => c.Name == "Laboratory");

            var plTree = noteService.BuildFolderHierarchy(lessons, "pl-PL");
            Assert.Contains(plTree, f => f.Id == "system_all" && f.Name == "Wszystkie notatki");
            Assert.Contains(plTree, f => f.Id == "system_trash" && f.Name == "Kosz (7 dni)");
        }
    }
}
