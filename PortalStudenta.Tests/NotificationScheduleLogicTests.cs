using System;
using System.Collections.Generic;
using System.Linq;
using Portal_Studenta.Models;
using Portal_Studenta.Services;
using Xunit;

namespace PortalStudenta.Tests
{
    public class NotificationScheduleLogicTests
    {
        [Fact]
        public void BuildReminderRequestId_IsStableAcrossLessonIdChanges()
        {
            var start = new DateTime(2026, 3, 10, 10, 15, 0);
            var lessonBeforeMerge = new Lesson
            {
                Id = 3,
                Title = "Algorytmy i Struktury Danych",
                Type = "Wykład",
                Start = start,
                End = start.AddMinutes(90),
                Place = "A1",
                Group = "ALL"
            };
            var lessonAfterMerge = new Lesson
            {
                Id = 87,
                Title = "Algorytmy i Struktury Danych",
                Type = "Wykład",
                Start = start,
                End = start.AddMinutes(90),
                Place = "A1",
                Group = "ALL"
            };

            string id1 = NotificationScheduleLogic.BuildReminderRequestId(lessonBeforeMerge);
            string id2 = NotificationScheduleLogic.BuildReminderRequestId(lessonAfterMerge);

            Assert.Equal(id1, id2);
            Assert.StartsWith($"{NotificationScheduleLogic.ReminderIdPrefix}USOS_", id1, StringComparison.Ordinal);

            int numId1 = NotificationScheduleLogic.ComputeDeterministicNotificationId(id1);
            int numId2 = NotificationScheduleLogic.ComputeDeterministicNotificationId(id2);
            Assert.Equal(numId1, numId2);
            Assert.True(numId1 >= 10_000);
        }

        [Fact]
        public void BuildReminderRequestId_DisjointPrefixesForUsosStarAndPersonalEvents()
        {
            var start = new DateTime(2026, 3, 12, 12, 0, 0);

            var usos = new Lesson
            {
                Id = 1,
                Title = "Kolokwium",
                Type = "Wykład",
                Start = start,
                End = start.AddHours(1),
                Group = "ALL",
                IsPersonal = false
            };

            var star = new Lesson
            {
                Id = 1,
                Title = "Kolokwium",
                Type = "STAR",
                Start = start,
                End = start.AddHours(1),
                Group = "ALL",
                IsPersonal = false
            };

            var personal = new Lesson
            {
                Id = 1,
                Title = "Kolokwium",
                Type = "WŁASNE",
                Start = start,
                End = start.AddHours(1),
                Group = "JA",
                IsPersonal = true
            };

            string usosId = NotificationScheduleLogic.BuildReminderRequestId(usos);
            string starId = NotificationScheduleLogic.BuildReminderRequestId(star);
            string userId = NotificationScheduleLogic.BuildReminderRequestId(personal);

            Assert.StartsWith($"{NotificationScheduleLogic.ReminderIdPrefix}USOS_", usosId, StringComparison.Ordinal);
            Assert.StartsWith($"{NotificationScheduleLogic.ReminderIdPrefix}STAR_", starId, StringComparison.Ordinal);
            Assert.StartsWith($"{NotificationScheduleLogic.ReminderIdPrefix}USER_", userId, StringComparison.Ordinal);

            var distinctIds = new HashSet<string>(StringComparer.Ordinal) { usosId, starId, userId };
            Assert.Equal(3, distinctIds.Count);

            var distinctNumIds = new HashSet<int>
            {
                NotificationScheduleLogic.ComputeDeterministicNotificationId(usosId),
                NotificationScheduleLogic.ComputeDeterministicNotificationId(starId),
                NotificationScheduleLogic.ComputeDeterministicNotificationId(userId)
            };
            Assert.Equal(3, distinctNumIds.Count);
        }

        [Fact]
        public void BuildReminderPlan_IncludesCustomEventsAndExcludesCanceledAndPast()
        {
            var now = new DateTime(2026, 3, 10, 10, 0, 0);

            var events = new[]
            {
                new Lesson
                {
                    Id = 1,
                    Title = "Odwołane zajęcia",
                    Type = "Laboratorium",
                    Start = now.AddHours(3),
                    End = now.AddHours(4),
                    IsCanceled = true
                },
                new Lesson
                {
                    Id = 2,
                    Title = "Zajęcia z przeszłości",
                    Type = "Wykład",
                    Start = now.AddMinutes(-30),
                    End = now.AddMinutes(30)
                },
                new Lesson
                {
                    Id = 3,
                    Title = "Zbyt blisko progu",
                    Type = "Ćwiczenia",
                    Start = now.AddMinutes(15).AddSeconds(3),
                    End = now.AddMinutes(105)
                },
                new Lesson
                {
                    Id = 4,
                    Title = "Matematyka",
                    Type = "Wykład",
                    Start = now.AddHours(2),
                    End = now.AddHours(3),
                    Place = "Aula A"
                },
                new Lesson
                {
                    Id = 5,
                    Title = "Zbiórka na grupę",
                    Type = "STAR",
                    Start = now.AddDays(1),
                    End = now.AddDays(1).AddHours(1),
                    Place = "MS 101"
                },
                new Lesson
                {
                    Id = 6,
                    Title = "Konsultacje",
                    Type = "WŁASNE",
                    IsPersonal = true,
                    Start = now.AddDays(2),
                    End = now.AddDays(2).AddHours(1),
                    Place = "Pokój 214"
                }
            };

            var plan = NotificationScheduleLogic.BuildReminderPlan(
                events,
                now,
                reminderMinutes: 15,
                isEnabled: true,
                notifyUpcomingClasses: true);

            Assert.Equal(3, plan.Count);
            Assert.Contains(plan, p => p.Title.Contains("Matematyka", StringComparison.Ordinal));
            Assert.Contains(plan, p => p.Title.Contains("Zbiórka na grupę", StringComparison.Ordinal));
            Assert.Contains(plan, p => p.Title.Contains("Konsultacje", StringComparison.Ordinal));
            Assert.Equal(plan.OrderBy(p => p.TriggerAt).Select(p => p.RequestId), plan.Select(p => p.RequestId));
        }

        [Fact]
        public void BuildReminderPlan_Enforces14DayHorizonAnd48ItemCap()
        {
            var now = new DateTime(2026, 3, 1, 8, 0, 0);
            var events = new List<Lesson>();

            // 70 zajęć w ciągu 20 dni (55 w pierwszych 14 dniach, 15 poza oknem 14 dni)
            for (int i = 0; i < 70; i++)
            {
                var start = now.AddHours(6 * (i + 1));
                events.Add(new Lesson
                {
                    Id = i + 1,
                    Title = $"Przedmiot {i}",
                    Type = "Laboratorium",
                    Start = start,
                    End = start.AddMinutes(90),
                    Place = $"Sala {i}",
                    Group = "1"
                });
            }

            var plan = NotificationScheduleLogic.BuildReminderPlan(
                events,
                now,
                reminderMinutes: 15,
                isEnabled: true,
                notifyUpcomingClasses: true);

            Assert.Equal(NotificationScheduleLogic.MaxScheduledReminders, plan.Count);
            Assert.All(plan, item => Assert.True(item.ClassStart <= now.AddDays(NotificationScheduleLogic.DefaultHorizonDays)));

            for (int i = 1; i < plan.Count; i++)
            {
                Assert.True(plan[i - 1].TriggerAt <= plan[i].TriggerAt);
            }
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(false, false)]
        public void BuildReminderPlan_ReturnsEmptyWhenDisabledOrUpcomingDisabled(bool isEnabled, bool notifyUpcoming)
        {
            var now = new DateTime(2026, 3, 1, 8, 0, 0);
            var events = new[]
            {
                new Lesson
                {
                    Id = 1,
                    Title = "Fizyka",
                    Type = "Wykład",
                    Start = now.AddHours(3),
                    End = now.AddHours(4),
                    Place = "A2"
                }
            };

            var plan = NotificationScheduleLogic.BuildReminderPlan(
                events,
                now,
                reminderMinutes: 15,
                isEnabled: isEnabled,
                notifyUpcomingClasses: notifyUpcoming);

            Assert.Empty(plan);
        }

        [Fact]
        public void ComputeScheduleFingerprint_UnchangedWhenOnlyLessonIdChanges_ChangesOnRoomOrReminderMinutesEdit()
        {
            var now = new DateTime(2026, 3, 1, 8, 0, 0);
            var start = now.AddHours(4);

            var lessonA = new Lesson
            {
                Id = 5,
                Title = "Bazy Danych",
                Type = "Laboratorium",
                Start = start,
                End = start.AddMinutes(90),
                Place = "412",
                Group = "2"
            };
            var lessonB = new Lesson
            {
                Id = 99,
                Title = "Bazy Danych",
                Type = "Laboratorium",
                Start = start,
                End = start.AddMinutes(90),
                Place = "412",
                Group = "2"
            };
            var lessonRoomChanged = new Lesson
            {
                Id = 99,
                Title = "Bazy Danych",
                Type = "Laboratorium",
                Start = start,
                End = start.AddMinutes(90),
                Place = "515",
                Group = "2"
            };

            var planA = NotificationScheduleLogic.BuildReminderPlan(new[] { lessonA }, now, 15, true, true);
            var planB = NotificationScheduleLogic.BuildReminderPlan(new[] { lessonB }, now, 15, true, true);
            var planRoomChanged = NotificationScheduleLogic.BuildReminderPlan(new[] { lessonRoomChanged }, now, 15, true, true);
            var plan30Min = NotificationScheduleLogic.BuildReminderPlan(new[] { lessonB }, now, 30, true, true);

            string fpA = NotificationScheduleLogic.ComputeScheduleFingerprint(true, true, 15, planA);
            string fpB = NotificationScheduleLogic.ComputeScheduleFingerprint(true, true, 15, planB);
            string fpRoom = NotificationScheduleLogic.ComputeScheduleFingerprint(true, true, 15, planRoomChanged);
            string fp30Min = NotificationScheduleLogic.ComputeScheduleFingerprint(true, true, 30, plan30Min);
            string fpDisabled = NotificationScheduleLogic.ComputeScheduleFingerprint(false, true, 15, Array.Empty<ScheduledClassReminder>());

            Assert.Equal(fpA, fpB);
            Assert.NotEqual(fpA, fpRoom);
            Assert.NotEqual(fpA, fp30Min);
            Assert.NotEqual(fpA, fpDisabled);
        }

        [Fact]
        public void GetStaleReminderIds_ReturnsOnlyObsoleteReminderPrefixIds()
        {
            var now = new DateTime(2026, 3, 1, 8, 0, 0);
            var activeLesson = new Lesson
            {
                Id = 10,
                Title = "Sieci Komputerowe",
                Type = "Wykład",
                Start = now.AddHours(3),
                End = now.AddHours(4),
                Place = "Aula"
            };

            var desiredPlan = NotificationScheduleLogic.BuildReminderPlan(new[] { activeLesson }, now, 15, true, true);
            string activeId = desiredPlan[0].RequestId;

            var existingPending = new[]
            {
                activeId,
                "lesson_alarm_99_202603011000",
                "lesson_alarm_USOS_deadbeef00112233",
                "d2719b2e-9b14-4d88-90b3-1c4f3e091111"
            };

            var stale = NotificationScheduleLogic.GetStaleReminderIds(existingPending, desiredPlan);

            Assert.Equal(2, stale.Count);
            Assert.Contains("lesson_alarm_99_202603011000", stale);
            Assert.Contains("lesson_alarm_USOS_deadbeef00112233", stale);
            Assert.DoesNotContain(activeId, stale);
            Assert.DoesNotContain("d2719b2e-9b14-4d88-90b3-1c4f3e091111", stale);
        }

        [Fact]
        public void PersistedAlarms_SerializeDeserializeAndFilterFutureAlarms_WorksAndHandlesCorruptedJson()
        {
            var tz = TimeZoneInfo.Utc;
            var now = new DateTime(2026, 3, 29, 9, 0, 0, DateTimeKind.Utc);

            var lessons = new[]
            {
                new Lesson
                {
                    Id = 1,
                    Title = "Analiza Matematyczna",
                    Type = "Wykład",
                    Start = now.AddHours(3),
                    End = now.AddHours(4),
                    Place = "A1"
                },
                new Lesson
                {
                    Id = 2,
                    Title = "Fizyka",
                    Type = "Laboratorium",
                    Start = now.AddMinutes(30),
                    End = now.AddMinutes(90),
                    Place = "L2"
                }
            };

            var plan = NotificationScheduleLogic.BuildReminderPlan(lessons, now, 15, true, true);
            var persisted = NotificationScheduleLogic.ToPersistedAlarms(plan, tz);
            Assert.Equal(2, persisted.Count);
            Assert.All(persisted, a =>
            {
                Assert.True(a.NotificationId >= 10_000);
                Assert.True(a.TriggerAtUtcMs > 0);
                Assert.Equal(NotificationScheduleLogic.ChannelReminders, a.ChannelId);
                Assert.Equal(NotificationScheduleLogic.RouteSchedule, a.Route);
            });

            string json = NotificationScheduleLogic.SerializePersistedAlarms(persisted);
            var restored = NotificationScheduleLogic.DeserializePersistedAlarms(json);
            Assert.Equal(2, restored.Count);

            // Po upływie czasu pierwsze przypomnienie (now + 15 min) trafia do przeszłości i powinno zostać odfiltrowane
            var futureOnly = NotificationScheduleLogic.FilterFutureAlarms(
                restored,
                new DateTimeOffset(now.AddMinutes(20), TimeSpan.Zero));
            Assert.Single(futureOnly);
            Assert.Contains("Analiza Matematyczna", futureOnly[0].Title, StringComparison.Ordinal);

            // Uszkodzony lub pusty JSON zwraca bezpiecznie pustą listę
            Assert.Empty(NotificationScheduleLogic.DeserializePersistedAlarms("not-valid-json{"));
            Assert.Empty(NotificationScheduleLogic.DeserializePersistedAlarms(""));
        }

        [Theory]
        [InlineData(NotificationCategory.ClassReminder, NotificationScheduleLogic.ChannelReminders)]
        [InlineData(NotificationCategory.ScheduleChange, NotificationScheduleLogic.ChannelChanges)]
        [InlineData(NotificationCategory.Test, NotificationScheduleLogic.ChannelChanges)]
        [InlineData(NotificationCategory.Announcement, NotificationScheduleLogic.ChannelAnnouncements)]
        [InlineData(NotificationCategory.Poll, NotificationScheduleLogic.ChannelAnnouncements)]
        public void GetAndroidChannelId_MapsCategoriesToDedicatedChannels(NotificationCategory category, string expectedChannel)
        {
            Assert.Equal(expectedChannel, NotificationScheduleLogic.GetAndroidChannelId(category));
        }

        [Fact]
        public void GetDefaultRoute_AndTryNormalizeNavigationRoute_AllowListsValidRoutesOnly()
        {
            Assert.Equal("/schedule", NotificationScheduleLogic.GetDefaultRoute(NotificationCategory.ClassReminder));
            Assert.Equal("/schedule", NotificationScheduleLogic.GetDefaultRoute(NotificationCategory.ScheduleChange));
            Assert.Equal("/announcements", NotificationScheduleLogic.GetDefaultRoute(NotificationCategory.Announcement));
            Assert.Equal("/", NotificationScheduleLogic.GetDefaultRoute(NotificationCategory.Poll));
            Assert.Equal("/profile", NotificationScheduleLogic.GetDefaultRoute(NotificationCategory.Test));

            Assert.Equal("/schedule", NotificationScheduleLogic.TryNormalizeNavigationRoute("Schedule/"));
            Assert.Equal("/announcements", NotificationScheduleLogic.TryNormalizeNavigationRoute("  /ANNOUNCEMENTS  "));
            Assert.Equal("/", NotificationScheduleLogic.TryNormalizeNavigationRoute("/"));

            Assert.Null(NotificationScheduleLogic.TryNormalizeNavigationRoute(null));
            Assert.Null(NotificationScheduleLogic.TryNormalizeNavigationRoute(""));
            Assert.Null(NotificationScheduleLogic.TryNormalizeNavigationRoute("https://evil.example"));
            Assert.Null(NotificationScheduleLogic.TryNormalizeNavigationRoute("/unknown-route"));
        }

        [Fact]
        public void FormatPermissionDeniedMessage_ReturnsPlatformSpecificMessageWithoutHardcodedIosOnOtherPlatforms()
        {
            var androidPl = NotificationScheduleLogic.FormatPermissionDeniedMessage("Android", isEnglish: false);
            var macPl = NotificationScheduleLogic.FormatPermissionDeniedMessage("MacCatalyst", isEnglish: false);
            var winEn = NotificationScheduleLogic.FormatPermissionDeniedMessage("WinUI", isEnglish: true);
            var iosPl = NotificationScheduleLogic.FormatPermissionDeniedMessage("iOS", isEnglish: false);

            Assert.Contains("Android", androidPl, StringComparison.Ordinal);
            Assert.DoesNotContain("iOS", androidPl, StringComparison.Ordinal);
            Assert.Contains("macOS", macPl, StringComparison.Ordinal);
            Assert.DoesNotContain("iOS", macPl, StringComparison.Ordinal);
            Assert.DoesNotContain("iOS", winEn, StringComparison.Ordinal);
            Assert.Contains("iOS", iosPl, StringComparison.Ordinal);
        }

        [Fact]
        public void NotificationStage2_SourceGuardrails_VerifyAndroidAppleAndWindowsSafety()
        {
            string? repoRoot = FindRepositoryRoot();
            Assert.NotNull(repoRoot);

            var notifService = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Services/NotificationService.cs"));
            var androidHelper = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Platforms/Android/AndroidNotificationHelper.cs"));
            var reminderReceiver = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Platforms/Android/LessonReminderReceiver.cs"));
            var bootReceiver = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Platforms/Android/BootCompletedReceiver.cs"));
            var manifest = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Platforms/Android/AndroidManifest.xml"));
            var proguard = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Platforms/Android/proguard.cfg"));
            var linker = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Platforms/Android/Linker.xml"));
            var iosDelegate = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Platforms/iOS/AppDelegate.cs"));
            var macDelegate = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Platforms/MacCatalyst/AppDelegate.cs"));
            var profileCs = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Components/Pages/Profile.razor.cs"));

            // Android AlarmManager, PendingIntentFlags.Immutable, ikona monochromatyczna, boot receiver i proguard/linker
            Assert.Contains("PendingIntentFlags.Immutable", androidHelper);
            Assert.Contains("ic_stat_uniavio", androidHelper);
            Assert.Contains("CanScheduleExactAlarms", androidHelper);
            Assert.Contains("SetAndAllowWhileIdle", androidHelper);
            Assert.Contains("Exported = false", reminderReceiver);
            Assert.Contains("ActionBootCompleted", bootReceiver);
            Assert.Contains("ActionMyPackageReplaced", bootReceiver);
            Assert.Contains("ActionTimezoneChanged", bootReceiver);
            Assert.Contains("ActionTimeChanged", bootReceiver);
            Assert.Contains("Exported = false", bootReceiver);
            Assert.Contains("android.permission.RECEIVE_BOOT_COMPLETED", manifest);
            Assert.Contains("LessonReminderReceiver", proguard);
            Assert.Contains("BootCompletedReceiver", proguard);
            Assert.Contains("PersistedScheduledAlarm", proguard);
            Assert.Contains("LessonReminderReceiver", linker);
            Assert.Contains("BootCompletedReceiver", linker);
            Assert.Contains("PersistedScheduledAlarm", linker);
            Assert.True(File.Exists(Path.Combine(repoRoot!, "Portal Studenta/Platforms/Android/Resources/drawable/ic_stat_uniavio.xml")));

            // Apple DST trigger, badge clear, routing i brak RequestPermissionAsync wewnątrz SendNotificationAsync
            Assert.Contains("UNCalendarNotificationTrigger", notifService);
            Assert.DoesNotContain("UNTimeIntervalNotificationTrigger", notifService);
            Assert.Contains("ClearBadgeAsync", notifService);
            Assert.Contains("SupportsNativeSystemNotifications", notifService);
            Assert.Contains("OnNotificationNavigateRequested", notifService);
            int sendIdx = notifService.IndexOf("SendNotificationAsync(", StringComparison.Ordinal);
            int cancelIdx = notifService.IndexOf("NotifyLessonCanceled(", StringComparison.Ordinal);
            Assert.True(sendIdx > 0 && cancelIdx > sendIdx);
            string sendBody = notifService.Substring(sendIdx, cancelIdx - sendIdx);
            Assert.DoesNotContain("RequestPermissionAsync", sendBody);

            // AppDelegate PerformFetch
            Assert.Contains("MainThread.BeginInvokeOnMainThread", iosDelegate);
            Assert.Contains("UIBackgroundFetchResult.NoData", iosDelegate);
            Assert.Contains("MainThread.BeginInvokeOnMainThread", macDelegate);
            Assert.Contains("UIBackgroundFetchResult.NoData", macDelegate);

            // Brak twardego tekstu iOS w Profile.razor.cs
            Assert.DoesNotContain("Ustawieniach iOS", profileCs);
            Assert.DoesNotContain("iOS Settings", profileCs);
        }

        [Fact]
        public async Task InProcessReminderScheduler_ProcessDueReminders_FiresDueAndDropsStale()
        {
            var now = new DateTime(2026, 12, 7, 10, 0, 0);
            var fired = new List<ScheduledClassReminder>();

            using var scheduler = new InProcessReminderScheduler(
                reminder =>
                {
                    fired.Add(reminder);
                    return Task.CompletedTask;
                },
                () => now);

            var stale = new ScheduledClassReminder(
                "lesson_rem_stale",
                1001,
                "k1",
                "Stale",
                "Old",
                now.AddMinutes(5),
                now.AddMinutes(-10),
                "A1",
                "W");
            var due = new ScheduledClassReminder(
                "lesson_rem_due",
                1002,
                "k2",
                "Due",
                "Now",
                now.AddMinutes(14),
                now.AddMinutes(-1),
                "B2",
                "C");
            var future = new ScheduledClassReminder(
                "lesson_rem_future",
                1003,
                "k3",
                "Future",
                "Later",
                now.AddMinutes(25),
                now.AddMinutes(10),
                "C3",
                "L");

            scheduler.ReplacePlan(new[] { future, due, stale });
            Assert.Equal(3, scheduler.Count);

            await scheduler.ProcessDueRemindersAsync();

            Assert.Single(fired);
            Assert.Equal(1002, fired[0].NotificationId);
            Assert.Equal(1, scheduler.Count);
        }

        [Fact]
        public async Task InProcessReminderScheduler_UpsertRemoveClear_UpdatesQueueAndFiresLatest()
        {
            var now = new DateTime(2026, 12, 7, 10, 0, 0);
            var fired = new List<ScheduledClassReminder>();

            using var scheduler = new InProcessReminderScheduler(
                reminder =>
                {
                    fired.Add(reminder);
                    return Task.CompletedTask;
                },
                () => now);

            var r1 = new ScheduledClassReminder("req_1", 2001, "k1", "Pierwsza wersja", "Body1", now.AddMinutes(15), now.AddSeconds(-10), "101", "W");
            var r2 = new ScheduledClassReminder("req_2", 2002, "k2", "Do usunięcia", "Body2", now.AddMinutes(20), now.AddSeconds(-5), "102", "C");

            scheduler.UpsertReminder(r1);
            scheduler.UpsertReminder(r2);
            scheduler.UpsertReminder(r1 with { Title = "Zaktualizowana wersja" });
            scheduler.RemoveRemindersByIds(new[] { 2002 });

            Assert.Equal(1, scheduler.Count);

            await scheduler.ProcessDueRemindersAsync();

            Assert.Single(fired);
            Assert.Equal("Zaktualizowana wersja", fired[0].Title);
            Assert.Equal(0, scheduler.Count);

            scheduler.UpsertReminder(r2);
            Assert.Equal(1, scheduler.Count);
            scheduler.Clear();
            Assert.Equal(0, scheduler.Count);
        }

        [Fact]
        public void WindowsNotifications_UnpackagedSetup_PreservesRequirementsAndLifecycle()
        {
            string? repoRoot = FindRepositoryRoot();
            Assert.NotNull(repoRoot);

            string csproj = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Portal Studenta.csproj"));
            string launchSettings = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Properties/launchSettings.json"));
            string mauiProgram = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/MauiProgram.cs"));
            string helper = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Platforms/Windows/WindowsNotificationHelper.cs"));
            string notifService = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Services/NotificationService.cs"));
            string profileRazor = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Components/Pages/Profile.razor"));
            string profileCs = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Components/Pages/Profile.razor.cs"));

            // Tryb unpackaged pozostaje nienaruszony
            Assert.Contains("<WindowsPackageType>None</WindowsPackageType>", csproj);
            Assert.Contains("\"commandName\": \"Project\"", launchSettings);

            // Kolejność zdarzeń w WindowsNotificationHelper: NotificationInvoked PRZED Register(), brak Unregister()
            Assert.Contains("AppNotificationManager.IsSupported()", helper);
            Assert.Contains("AppNotificationSetting.Enabled", helper);
            Assert.Contains("AppNotificationBuilder", helper);
            int invokedIdx = helper.IndexOf("NotificationInvoked +=", StringComparison.Ordinal);
            int registerIdx = helper.IndexOf("manager.Register()", StringComparison.Ordinal);
            Assert.True(invokedIdx > 0 && registerIdx > invokedIdx, "NotificationInvoked must be subscribed before Register().");
            Assert.DoesNotContain(".Unregister(", helper);
            Assert.DoesNotContain(".UnregisterAll(", helper);

            // Podpięcie cyklu życia okna i uruchomienia w MauiProgram
            Assert.Contains("WindowsNotificationHelper.Initialize", mauiProgram);
            Assert.Contains("WindowsNotificationHelper.RegisterMainWindow", mauiProgram);

            // Integracja NotificationService z fallbackiem in-app oraz harmonogramem
            Assert.Contains("#elif WINDOWS", notifService);
            Assert.Contains("InProcessReminderScheduler", notifService);
            Assert.Contains("WindowsNotificationHelper.TryShowNativeToast", notifService);
            Assert.Contains("InvokeInAppNotificationSafely", notifService);

            // Rozróżnienie statusu i alertu testowego w Profile UI
            Assert.Contains("IsWindowsPlatform", profileRazor);
            Assert.Contains("IsWindowsPlatform", profileCs);
        }

        private static string? FindRepositoryRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "Portal Studenta")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
            return null;
        }
    }
}
