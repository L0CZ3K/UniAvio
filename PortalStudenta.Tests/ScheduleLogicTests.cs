using System;
using System.Collections.Generic;
using System.Text.Json;
using Portal_Studenta.Models;
using Portal_Studenta.Services;
using Xunit;

namespace PortalStudenta.Tests
{
    public class ScheduleLogicTests
    {
        // --- TESTY GENEROWANIA KLUCZY ZAJĘĆ (GetLessonKey) ---

        [Fact]
        public void GetLessonKey_NullLesson_ReturnsEMPTY_LESSON()
        {
            var key = ScheduleLogic.GetLessonKey(null);
            Assert.Equal("EMPTY_LESSON", key);
        }

        [Fact]
        public void GetLessonKey_StandardLesson_ReturnsFormattedUpperInvariantKey()
        {
            var lesson = new Lesson
            {
                Title = "Matematyka Dyskretna",
                Type = "WYK",
                Start = new DateTime(2026, 10, 15, 8, 30, 0),
                Group = "1"
            };

            var key = ScheduleLogic.GetLessonKey(lesson);

            Assert.Equal("MATEMATYKA DYSKRETNA_WYK_202610150830_1".Replace(" ", "_"), key);
        }

        [Fact]
        public void GetLessonKey_UsesOriginalStartIfAvailable()
        {
            var lesson = new Lesson
            {
                Title = "Programowanie C#",
                Type = "LAB",
                OriginalStart = new DateTime(2026, 10, 15, 10, 15, 0),
                Start = new DateTime(2026, 10, 15, 12, 0, 0), // Przełożone na późniejszą godzinę
                Group = "ALL"
            };

            var key = ScheduleLogic.GetLessonKey(lesson);

            // Klucz powinien bazować na pierwotnej dacie (OriginalStart), aby utrzymać identyfikator USOS
            Assert.Contains("202610151015", key);
            Assert.DoesNotContain("202610151200", key);
        }

        [Fact]
        public void GetLessonKey_NullOrEmptyGroup_DefaultsToALL()
        {
            var lesson = new Lesson
            {
                Title = "Fizyka",
                Type = "WYK",
                Start = new DateTime(2026, 11, 2, 9, 0, 0),
                Group = ""
            };

            var key = ScheduleLogic.GetLessonKey(lesson);
            Assert.EndsWith("_ALL", key);
        }

        [Fact]
        public void GetLessonKey_SpecialCharactersInTitleAndType_SanitizesSafely()
        {
            var lesson = new Lesson
            {
                Title = "C# .NET / Zaawansowane [sem. 3]",
                Type = "ĆW.",
                Start = new DateTime(2026, 10, 20, 14, 0, 0),
                Group = "G/1"
            };

            var key = ScheduleLogic.GetLessonKey(lesson);

            // Żadne niedozwolone znaki Firebase nie mogą przejść do klucza
            Assert.DoesNotContain(".", key);
            Assert.DoesNotContain("/", key);
            Assert.DoesNotContain("[", key);
            Assert.DoesNotContain("]", key);
            Assert.DoesNotContain(" ", key);
            Assert.DoesNotContain("#", key);
        }

        // --- TESTY ŚWIEŻOŚCI PAMIĘCI PODRĘCZNEJ USOS (IsCacheFresh - Polityka 60 min) ---

        [Fact]
        public void IsCacheFresh_ZeroLessons_ReturnsFalse()
        {
            var now = DateTime.UtcNow;
            var fetchTime = now.AddMinutes(-5);

            var isFresh = ScheduleLogic.IsCacheFresh(0, fetchTime, now);
            Assert.False(isFresh);
        }

        [Fact]
        public void IsCacheFresh_NullFetchTime_ReturnsFalse()
        {
            var now = DateTime.UtcNow;

            var isFresh = ScheduleLogic.IsCacheFresh(10, null, now);
            Assert.False(isFresh);
        }

        [Fact]
        public void IsCacheFresh_ClockSkew_FutureFetchTime_ReturnsFalse()
        {
            var now = DateTime.UtcNow;
            var futureFetchTime = now.AddMinutes(5); // Zegar w przyszłości

            var isFresh = ScheduleLogic.IsCacheFresh(10, futureFetchTime, now);
            Assert.False(isFresh);
        }

        [Theory]
        [InlineData(0, true)]    // Pobrane przed chwilą -> świeże
        [InlineData(15, true)]   // Pobrane 15 min temu -> świeże
        [InlineData(45, true)]   // Pobrane 45 min temu -> świeże
        [InlineData(59, true)]   // Pobrane 59 min temu -> świeże (w oknie 60 min)
        [InlineData(60, false)]  // Dokładnie 60 min temu -> nieświeże (wymaga odświeżenia)
        [InlineData(61, false)]  // 61 min temu -> nieświeże
        [InlineData(1440, false)] // 24h temu -> nieświeże
        public void IsCacheFresh_Respects60MinutePolicyWindow(int minutesAgo, bool expectedFreshness)
        {
            var now = DateTime.UtcNow;
            var fetchTime = now.AddMinutes(-minutesAgo);

            var isFresh = ScheduleLogic.IsCacheFresh(25, fetchTime, now, 60);

            Assert.Equal(expectedFreshness, isFresh);
        }

        // --- TESTY POPRAWNOŚCI PRZEDZIAŁÓW CZASOWYCH I ZAJĘĆ PRZESZŁYCH ---

        [Fact]
        public void IsValidLessonInterval_ValidatesStartBeforeEnd()
        {
            var start = new DateTime(2026, 10, 10, 10, 0, 0);
            var end = new DateTime(2026, 10, 10, 11, 30, 0);

            Assert.True(ScheduleLogic.IsValidLessonInterval(start, end));
            Assert.False(ScheduleLogic.IsValidLessonInterval(end, start)); // Odwrócone
            Assert.False(ScheduleLogic.IsValidLessonInterval(start, start)); // Ta sama godzina
            Assert.False(ScheduleLogic.IsValidLessonInterval(default, end));
        }

        [Fact]
        public void IsPastLesson_ChecksIfLessonHasConcluded()
        {
            var now = new DateTime(2026, 10, 10, 12, 0, 0);

            var pastLessonEnd = new DateTime(2026, 10, 10, 11, 30, 0);
            var ongoingLessonEnd = new DateTime(2026, 10, 10, 13, 0, 0);

            Assert.True(ScheduleLogic.IsPastLesson(pastLessonEnd, now));
            Assert.False(ScheduleLogic.IsPastLesson(ongoingLessonEnd, now));
            Assert.False(ScheduleLogic.IsPastLesson(default, now));
        }

        // --- TESTY APLIKOWANIA MODYFIKACJI HARMONOGRAMU (ApplyModifications) ---

        [Fact]
        public void ApplyModifications_AppliesCancellationsAndRoomChangesCorrectly()
        {
            var l1 = new Lesson
            {
                Title = "Bazy Danych",
                Type = "WYK",
                Start = new DateTime(2026, 10, 12, 8, 0, 0),
                End = new DateTime(2026, 10, 12, 9, 30, 0),
                Place = "Sala 101"
            };

            var l2 = new Lesson
            {
                Title = "Sieci Komputerowe",
                Type = "LAB",
                Start = new DateTime(2026, 10, 12, 10, 0, 0),
                End = new DateTime(2026, 10, 12, 11, 30, 0),
                Place = "Lab 5"
            };

            var lessons = new List<Lesson> { l1, l2 };
            var key1 = ScheduleLogic.GetLessonKey(l1);

            var modifications = new Dictionary<string, LessonModification>(StringComparer.OrdinalIgnoreCase)
            {
                {
                    key1,
                    new LessonModification
                    {
                        LessonKey = key1,
                        IsCanceled = true,
                        CancelReason = "Choroba prowadzącego",
                        ModifiedPlace = "Sala 205",
                        HasExam = true,
                        HasTask = true,
                        TaskDetails = "Projekt końcowy"
                    }
                }
            };

            ScheduleLogic.ApplyModifications(lessons, modifications);

            // l1 powinno przyjąć modyfikacje
            Assert.True(l1.IsCanceled);
            Assert.Equal("Choroba prowadzącego", l1.Desc);
            Assert.Equal("Sala 205", l1.Place);
            Assert.True(l1.HasExam);
            Assert.True(l1.HasTask);
            Assert.Equal("Projekt końcowy", l1.TaskDetails);

            // l2 powinno pozostać nienaruszone
            Assert.False(l2.IsCanceled);
            Assert.Equal("Lab 5", l2.Place);
            Assert.False(l2.HasExam);
        }

        // --- TESTY GENERATORA UNIKALNYCH IDENTYFIKATORÓW WYDARZEŃ (GenerateUniqueEventId) ---

        [Fact]
        public void GenerateUniqueEventId_ReturnsPositiveNumberInSafeRange()
        {
            var id = ScheduleLogic.GenerateUniqueEventId();

            Assert.True(id > 0);
            Assert.True(id <= int.MaxValue);
        }

        [Fact]
        public void GenerateUniqueEventId_AvoidsCollisionsWithExistingIds()
        {
            var existingIds = new List<int> { 12345, 99999, 100_000_001 };

            for (int i = 0; i < 50; i++)
            {
                var newId = ScheduleLogic.GenerateUniqueEventId(existingIds);
                Assert.DoesNotContain(newId, existingIds);
                existingIds.Add(newId);
            }
        }

        [Fact]
        public void GenerateUniqueEventId_GeneratesDistinctNumbersAcrossManyCalls()
        {
            var generatedIds = new HashSet<int>();
            for (int i = 0; i < 100; i++)
            {
                var id = ScheduleLogic.GenerateUniqueEventId(generatedIds);
                generatedIds.Add(id);
            }

            Assert.Equal(100, generatedIds.Count);
        }

        // --- TESTY FILTROWANIA POWIADOMIEŃ I DOPASOWANIA MODYFIKACJI DO PLANU STUDENTA ---

        [Theory]
        [InlineData(null, "ALL")]
        [InlineData("", "ALL")]
        [InlineData("   ", "ALL")]
        [InlineData("ALL", "ALL")]
        [InlineData("all", "ALL")]
        [InlineData("Cały rok", "ALL")]
        [InlineData("caly rok", "ALL")]
        [InlineData("1", "1")]
        [InlineData("Gr. 1", "1")]
        [InlineData("gr 1", "1")]
        [InlineData("Gr.1", "1")]
        [InlineData("Gr1", "1")]
        [InlineData("Grupa 2", "2")]
        [InlineData("GR__1", "1")]
        [InlineData("G/1", "G/1")]
        public void NormalizeGroupIdentifier_CleansPrefixesAndMapsEmptyOrAllToAll(string? input, string expected)
        {
            Assert.Equal(expected, ScheduleLogic.NormalizeGroupIdentifier(input));
        }

        [Fact]
        public void FindMatchingStudentLesson_DifferentGroupAndDifferentDay_ReturnsNull()
        {
            // Student ma zajęcia z Grupy 2 w środę o 12:00
            var studentLessons = new List<Lesson>
            {
                new Lesson
                {
                    Id = 101,
                    Title = "Algorytmy i Struktury Danych",
                    Type = "LAB",
                    Start = new DateTime(2026, 11, 18, 12, 0, 0),
                    End = new DateTime(2026, 11, 18, 13, 30, 0),
                    Group = "2"
                }
            };

            // Odwołanie dotyczy Grupy 1 we wtorek o 10:00 tego samego przedmiotu
            var match = ScheduleLogic.FindMatchingStudentLesson(
                studentLessons,
                "Algorytmy i Struktury Danych",
                "LAB",
                new DateTime(2026, 11, 17, 10, 0, 0),
                "1");

            Assert.Null(match);
        }

        [Fact]
        public void FindMatchingStudentLesson_SameTimeDifferentLabGroup_ReturnsNull()
        {
            // Student ma laboratorium Grupy 2 we wtorek o 10:00
            var studentLessons = new List<Lesson>
            {
                new Lesson
                {
                    Id = 102,
                    Title = "Programowanie Obiektowe",
                    Type = "LAB",
                    Start = new DateTime(2026, 11, 17, 10, 0, 0),
                    End = new DateTime(2026, 11, 17, 11, 30, 0),
                    Group = "2"
                }
            };

            // Odwołanie dotyczy Grupy 1 o dokładnie tej samej godzinie (wtorek 10:00)
            var match = ScheduleLogic.FindMatchingStudentLesson(
                studentLessons,
                "Programowanie Obiektowe",
                "LAB",
                new DateTime(2026, 11, 17, 10, 0, 0),
                "1");

            Assert.Null(match);
        }

        [Theory]
        [InlineData("1", "1")]
        [InlineData("1", "Gr. 1")]
        [InlineData("Gr. 1", "gr 1")]
        [InlineData("Grupa 1", "1")]
        [InlineData("Gr1", "Gr. 1")]
        public void FindMatchingStudentLesson_SameGroupAndTime_MatchesAcrossGroupFormats(string studentGroup, string eventTargetGroup)
        {
            var slotStart = new DateTime(2026, 11, 17, 10, 0, 0);
            var expectedLesson = new Lesson
            {
                Id = 103,
                Title = "Systemy Operacyjne",
                Type = "LAB",
                Start = slotStart,
                End = slotStart.AddMinutes(90),
                Group = studentGroup
            };
            var studentLessons = new List<Lesson> { expectedLesson };

            var match = ScheduleLogic.FindMatchingStudentLesson(
                studentLessons,
                "Systemy Operacyjne",
                "LAB",
                slotStart,
                eventTargetGroup);

            Assert.Same(expectedLesson, match);
        }

        [Fact]
        public void FindMatchingStudentLesson_AllTargetGroup_MatchesSameTimeOnly()
        {
            var tuesday10 = new DateTime(2026, 11, 17, 10, 0, 0);
            var tuesday14 = new DateTime(2026, 11, 17, 14, 0, 0);

            var lessonAt10 = new Lesson
            {
                Id = 201,
                Title = "Matematyka Dyskretna",
                Type = "WYK",
                Start = tuesday10,
                End = tuesday10.AddMinutes(90),
                Group = "1"
            };
            var lessonAt14 = new Lesson
            {
                Id = 202,
                Title = "Matematyka Dyskretna",
                Type = "WYK",
                Start = tuesday14,
                End = tuesday14.AddMinutes(90),
                Group = "1"
            };

            // Student z wykładem o 10:00 pasuje do odwołania TargetGroup="ALL" o 10:00
            var matchForStudentAt10 = ScheduleLogic.FindMatchingStudentLesson(
                new[] { lessonAt10 },
                "Matematyka Dyskretna",
                "WYK",
                tuesday10,
                "ALL");
            Assert.Same(lessonAt10, matchForStudentAt10);

            // Student z wykładem o 14:00 NIE pasuje do odwołania TargetGroup="ALL" o 10:00
            var matchForStudentAt14 = ScheduleLogic.FindMatchingStudentLesson(
                new[] { lessonAt14 },
                "Matematyka Dyskretna",
                "WYK",
                tuesday10,
                "ALL");
            Assert.Null(matchForStudentAt14);
        }

        [Fact]
        public void ApplyModifications_AllTargetGroupModification_AppliesOnlyToMatchingSlot()
        {
            var tuesday10 = new DateTime(2026, 11, 17, 10, 0, 0);
            var tuesday14 = new DateTime(2026, 11, 17, 14, 0, 0);

            var lecture10 = new Lesson
            {
                Title = "Matematyka Dyskretna",
                Type = "WYK",
                Start = tuesday10,
                End = tuesday10.AddMinutes(90),
                Group = "1"
            };
            var lecture14 = new Lesson
            {
                Title = "Matematyka Dyskretna",
                Type = "WYK",
                Start = tuesday14,
                End = tuesday14.AddMinutes(90),
                Group = "1"
            };

            var modKeyAll = ScheduleLogic.GetGroupEventLessonKey("Matematyka Dyskretna", "WYK", tuesday10, "ALL");
            var modifications = new Dictionary<string, LessonModification>(StringComparer.OrdinalIgnoreCase)
            {
                [modKeyAll] = new LessonModification
                {
                    LessonKey = modKeyAll,
                    Title = "Matematyka Dyskretna",
                    OriginalStart = tuesday10,
                    IsCanceled = true,
                    CancelReason = "Konferencja naukowa"
                }
            };

            ScheduleLogic.ApplyModifications(new List<Lesson> { lecture10, lecture14 }, modifications);

            Assert.True(lecture10.IsCanceled);
            Assert.Equal("Konferencja naukowa", lecture10.Desc);
            Assert.False(lecture14.IsCanceled);
        }

        [Fact]
        public void FindMatchingStudentLesson_NullOrEmptyLessons_ReturnsNullSafely()
        {
            var slotStart = new DateTime(2026, 11, 17, 10, 0, 0);

            Assert.Null(ScheduleLogic.FindMatchingStudentLesson(null, "Fizyka", "WYK", slotStart, "1"));
            Assert.Null(ScheduleLogic.FindMatchingStudentLesson(Array.Empty<Lesson>(), "Fizyka", "WYK", slotStart, "1"));
            Assert.Null(ScheduleLogic.FindMatchingStudentLesson(new Lesson?[] { null! }!, "Fizyka", "WYK", slotStart, "1"));
        }

        [Theory]
        [InlineData("Język angielski B2.1", "LEKT", "Gr. 1")]
        [InlineData("Analiza 1/2", "WYK", "ALL")]
        [InlineData("C# .NET / Zaawansowane [sem. 3]", "ĆW.", "G/1")]
        public void GetGroupEventLessonKey_SpecialCharactersInTitle_MatchesGetLessonKey(string title, string type, string group)
        {
            var baseStart = new DateTime(2026, 11, 19, 10, 15, 0);
            var lesson = new Lesson
            {
                Title = title,
                Type = type,
                Start = baseStart,
                Group = group
            };

            var lessonKey = ScheduleLogic.GetLessonKey(lesson);
            var groupEventKey = ScheduleLogic.GetGroupEventLessonKey(title, type, baseStart, group);

            Assert.Equal(lessonKey, groupEventKey);
            Assert.DoesNotContain(".", lessonKey);
            Assert.DoesNotContain("/", lessonKey);
            Assert.DoesNotContain(" ", lessonKey);
        }

        // --- TESTY FORMATOWANIA TYTUŁÓW NAUKOWYCH WYKŁADOWCÓW ---

        [Theory]
        [InlineData("Jan", "Kowalski", null, null, "Jan Kowalski")]
        [InlineData("Jan", "Kowalski", "", "", "Jan Kowalski")]
        [InlineData("Jan", "Kowalski", "   ", "   ", "Jan Kowalski")]
        public void FormatLecturerName_WithoutTitles_ReturnsCleanFullName(
            string first,
            string last,
            string? before,
            string? after,
            string expected)
        {
            var formatted = ScheduleLogic.FormatLecturerName(first, last, before, after);
            Assert.Equal(expected, formatted);
        }

        [Fact]
        public void FormatLecturerName_WithTitleBeforeOnly_PrependsBeforeWithSpace()
        {
            var formatted = ScheduleLogic.FormatLecturerName("Jan", "Kowalski", "dr inż.", null);
            Assert.Equal("dr inż. Jan Kowalski", formatted);
        }

        [Fact]
        public void FormatLecturerName_WithTitleBeforeAndAfter_FormatsBeforeAndCommaAfter()
        {
            var formatted = ScheduleLogic.FormatLecturerName("Jan", "Kowalski", "dr hab. inż.", "prof. PŚ");
            Assert.Equal("dr hab. inż. Jan Kowalski, prof. PŚ", formatted);
        }

        [Fact]
        public void FormatLecturerName_WithTitleAfterOnlyAndWhitespace_FormatsCleanly()
        {
            var formatted = ScheduleLogic.FormatLecturerName("  Jan ", " Kowalski ", "  ", ", prof. PŚ ");
            Assert.Equal("Jan Kowalski, prof. PŚ", formatted);
            Assert.Equal(string.Empty, ScheduleLogic.FormatLecturerName(null, null, "dr", "prof. PŚ"));
        }

        [Fact]
        public void FormatLecturers_MultipleLecturers_ReturnsSeparateFormattedEntries()
        {
            var dtos = new List<UsosLecturerDto>
            {
                new()
                {
                    FirstName = "Jan",
                    LastName = "Kowalski",
                    Titles = new UsosUserTitlesDto { Before = "dr hab. inż.", After = "prof. PŚ" }
                },
                new()
                {
                    FirstName = "Anna",
                    LastName = "Nowak",
                    Titles = new UsosUserTitlesDto { Before = "mgr inż.", After = null }
                },
                new()
                {
                    FirstName = "Piotr",
                    LastName = "Zieliński",
                    Titles = null
                }
            };

            var list = ScheduleLogic.FormatLecturers(dtos);

            Assert.Equal(3, list.Count);
            Assert.Equal("dr hab. inż. Jan Kowalski, prof. PŚ", list[0]);
            Assert.Equal("mgr inż. Anna Nowak", list[1]);
            Assert.Equal("Piotr Zieliński", list[2]);

            var lesson = new Lesson
            {
                Lecturers = list,
                Person = ScheduleLogic.FormatLecturersSummary(list)
            };

            var lessonLecturers = ScheduleLogic.GetLessonLecturers(lesson);
            Assert.Equal(3, lessonLecturers.Count);
            Assert.Equal("dr hab. inż. Jan Kowalski, prof. PŚ", lessonLecturers[0]);
            Assert.Equal("mgr inż. Anna Nowak", lessonLecturers[1]);
            Assert.Equal("Piotr Zieliński", lessonLecturers[2]);

            // Sprawdzenie fallbacku z Person rozdzielanego średnikiem (bez rozcinania na przecinku przed prof. PŚ)
            var fallbackLesson = new Lesson
            {
                Person = "dr hab. inż. Jan Kowalski, prof. PŚ; dr Anna Nowak"
            };
            var fallbackLecturers = ScheduleLogic.GetLessonLecturers(fallbackLesson);
            Assert.Equal(new[] { "dr hab. inż. Jan Kowalski, prof. PŚ", "dr Anna Nowak" }, fallbackLecturers);
        }

        [Fact]
        public void ParseUsosLecturersResponse_ParsesObjectAndNullEntriesWithTitles()
        {
            const string json = """
            {
              "101": {
                "id": 101,
                "first_name": "Jan",
                "last_name": "Kowalski",
                "titles": { "before": "dr hab. inż.", "after": "prof. PŚ" }
              },
              "102": {
                "id": "102",
                "first_name": "Anna",
                "last_name": "Nowak",
                "titles": { "before": "dr", "after": null }
              },
              "999": null
            }
            """;

            using var doc = JsonDocument.Parse(json);
            var parsed = ScheduleLogic.ParseUsosLecturersResponse(doc.RootElement);

            Assert.Equal(2, parsed.Count);
            Assert.Equal("dr hab. inż. Jan Kowalski, prof. PŚ", parsed["101"]);
            Assert.Equal("dr Anna Nowak", parsed["102"]);
        }

        // --- TESTY OKNA CZASOWEGO I SORTOWANIA NA PANELU GŁÓWNYM (GetDashboardUpcomingLessons) ---

        [Fact]
        public void GetDashboardUpcomingLessons_IncludesTodayOngoingAndFutureAndEntireTomorrow()
        {
            var now = new DateTime(2026, 11, 27, 10, 0, 0);
            var today = now.Date;
            var tomorrow = today.AddDays(1);

            var pastToday = new Lesson
            {
                Title = "Zakończone dziś",
                Start = today.AddHours(8),
                End = today.AddHours(9)
            };
            var ongoingToday = new Lesson
            {
                Title = "Trwające dziś",
                Start = today.AddHours(9).AddMinutes(30),
                End = today.AddHours(11)
            };
            var laterToday = new Lesson
            {
                Title = "Później dziś",
                Start = today.AddHours(14),
                End = today.AddHours(15).AddMinutes(30)
            };
            var tomorrowMorning = new Lesson
            {
                Title = "Jutro rano",
                Start = tomorrow.AddHours(8),
                End = tomorrow.AddHours(9).AddMinutes(30)
            };
            var tomorrowLateNight = new Lesson
            {
                Title = "Jutro wieczór",
                Start = tomorrow.AddHours(23),
                End = tomorrow.AddHours(23).AddMinutes(55)
            };

            var result = ScheduleLogic.GetDashboardUpcomingLessons(
                new[] { pastToday, ongoingToday, laterToday, tomorrowMorning, tomorrowLateNight },
                now);

            Assert.Equal(
                new[] { "Trwające dziś", "Później dziś", "Jutro rano", "Jutro wieczór" },
                result.Select(l => l.Title).ToArray());
        }

        [Fact]
        public void GetDashboardUpcomingLessons_DayAfterTomorrow_ShowsOnlyExamOrTaskLessonsEvenBeyond48h()
        {
            // now = 10:00 -> pojutrze o 18:00 jest 56h później (powyżej dawnego limitu 48h)
            var now = new DateTime(2026, 11, 27, 10, 0, 0);
            var dayAfterTomorrow = now.Date.AddDays(2);
            var dayThree = now.Date.AddDays(3);

            var regularDayAfter = new Lesson
            {
                Title = "Zwykły wykład pojutrze",
                Start = dayAfterTomorrow.AddHours(10),
                End = dayAfterTomorrow.AddHours(11).AddMinutes(30)
            };
            var examDayAfterLate = new Lesson
            {
                Title = "Kolokwium pojutrze wieczorem",
                Start = dayAfterTomorrow.AddHours(18),
                End = dayAfterTomorrow.AddHours(19).AddMinutes(30),
                HasExam = true
            };
            var taskDayAfter = new Lesson
            {
                Title = "Zadanie pojutrze",
                Start = dayAfterTomorrow.AddHours(12),
                End = dayAfterTomorrow.AddHours(13).AddMinutes(30),
                HasTask = true
            };
            var examDayThree = new Lesson
            {
                Title = "Kolokwium za 3 dni",
                Start = dayThree.AddHours(10),
                End = dayThree.AddHours(11).AddMinutes(30),
                HasExam = true
            };
            var canceledExamDayAfter = new Lesson
            {
                Title = "Odwołane kolokwium pojutrze",
                Start = dayAfterTomorrow.AddHours(8),
                End = dayAfterTomorrow.AddHours(9).AddMinutes(30),
                HasExam = true,
                IsCanceled = true
            };

            var result = ScheduleLogic.GetDashboardUpcomingLessons(
                new[] { regularDayAfter, examDayAfterLate, taskDayAfter, examDayThree, canceledExamDayAfter },
                now);

            Assert.Equal(2, result.Count);
            Assert.Contains(result, l => l.Title == "Kolokwium pojutrze wieczorem");
            Assert.Contains(result, l => l.Title == "Zadanie pojutrze");
            Assert.DoesNotContain(result, l => l.Title == "Zwykły wykład pojutrze");
            Assert.DoesNotContain(result, l => l.Title == "Kolokwium za 3 dni");
            Assert.DoesNotContain(result, l => l.Title == "Odwołane kolokwium pojutrze");
        }

        [Fact]
        public void GetDashboardUpcomingLessons_SortsExamsThenTasksBeforeRegularLessonsChronologically()
        {
            var now = new DateTime(2026, 11, 27, 10, 0, 0);
            var today = now.Date;
            var tomorrow = today.AddDays(1);
            var dayAfterTomorrow = today.AddDays(2);

            var regularToday = new Lesson
            {
                Title = "Zwykły wykład dziś",
                Start = today.AddHours(12),
                End = today.AddHours(13).AddMinutes(30)
            };
            var regularTomorrow = new Lesson
            {
                Title = "Zwykłe ćwiczenia jutro",
                Start = tomorrow.AddHours(9),
                End = tomorrow.AddHours(10).AddMinutes(30)
            };
            var taskTomorrow = new Lesson
            {
                Title = "Zadanie jutro",
                Start = tomorrow.AddHours(14),
                End = tomorrow.AddHours(15).AddMinutes(30),
                HasTask = true
            };
            var examDayAfter = new Lesson
            {
                Title = "Kolokwium pojutrze",
                Start = dayAfterTomorrow.AddHours(16),
                End = dayAfterTomorrow.AddHours(17).AddMinutes(30),
                HasExam = true
            };
            var examTomorrow = new Lesson
            {
                Title = "Kolokwium jutro",
                Start = tomorrow.AddHours(10),
                End = tomorrow.AddHours(11).AddMinutes(30),
                HasExam = true
            };

            var result = ScheduleLogic.GetDashboardUpcomingLessons(
                new[] { regularToday, examDayAfter, regularTomorrow, taskTomorrow, examTomorrow },
                now);

            Assert.Equal(
                new[]
                {
                    "Kolokwium jutro",
                    "Kolokwium pojutrze",
                    "Zadanie jutro",
                    "Zwykły wykład dziś",
                    "Zwykłe ćwiczenia jutro"
                },
                result.Select(l => l.Title).ToArray());
        }

        // --- TESTY SKRÓCONEGO WYŚWIETLANIA PROWADZĄCYCH NA KARTACH (FormatPrimaryLecturerForCard) ---

        [Fact]
        public void FormatPrimaryLecturerForCard_NullOrEmptyLecturers_ReturnsEmptyString()
        {
            Assert.Equal(string.Empty, ScheduleLogic.FormatPrimaryLecturerForCard((IReadOnlyList<string>?)null));
            Assert.Equal(string.Empty, ScheduleLogic.FormatPrimaryLecturerForCard(Array.Empty<string>()));
            Assert.Equal(string.Empty, ScheduleLogic.FormatPrimaryLecturerForCard(new[] { "", "  ", "Brak danych" }));
            Assert.Equal(string.Empty, ScheduleLogic.FormatPrimaryLecturerForCard((Lesson?)null));
        }

        [Fact]
        public void FormatPrimaryLecturerForCard_SingleLecturer_ReturnsFullNameWithTitle()
        {
            var lecturers = new[] { "Dr inż. Jan Machniewski" };

            var result = ScheduleLogic.FormatPrimaryLecturerForCard(lecturers);

            Assert.Equal("Dr inż. Jan Machniewski", result);
        }

        [Fact]
        public void FormatPrimaryLecturerForCard_MultipleLecturers_ReturnsFirstWithEllipsis()
        {
            var lecturers = new[]
            {
                "Dr hab. inż. Wojciech Sułek",
                "Dr inż. Anna Nowak",
                "Mgr Piotr Zieliński"
            };

            var result = ScheduleLogic.FormatPrimaryLecturerForCard(lecturers);

            Assert.Equal("Dr hab. inż. Wojciech Sułek...", result);

            var lesson = new Lesson
            {
                Lecturers = new List<string>(lecturers)
            };
            Assert.Equal("Dr hab. inż. Wojciech Sułek...", ScheduleLogic.FormatPrimaryLecturerForCard(lesson));
        }

        // --- TESTY WIDOCZNOŚCI PUSTYCH DNI WEEKENDOWYCH (Lista, Siatka, Kalendarz, pasek dni) ---

        [Fact]
        public void EmptyWeekend_RemainsHiddenAndCollapsedEvenWhenTodayIsSunday()
        {
            // Arrange: Poniedziałek 2026-11-23 .. Niedziela 2026-11-29; zajęcia wyłącznie w dni robocze
            var monday = new DateTime(2026, 11, 23);
            var lessons = new List<Lesson>
            {
                new()
                {
                    Title = "Matematyka",
                    Type = "WYK",
                    Start = monday.AddHours(10),
                    End = monday.AddHours(11).AddMinutes(30)
                },
                new()
                {
                    Title = "Algorytmy",
                    Type = "LAB",
                    Start = monday.AddDays(4).AddHours(12), // Piątek
                    End = monday.AddDays(4).AddHours(13).AddMinutes(30)
                }
            };
            var saturday = monday.AddDays(5);
            var sunday = monday.AddDays(6);

            // Act
            var visibleDays = ScheduleLogic.GetVisibleWeekDayIndices(lessons, monday);
            var satActive = ScheduleLogic.IsWeekendDayActive(lessons, saturday);
            var sunActive = ScheduleLogic.IsWeekendDayActive(lessons, sunday);
            var satCollapsed = ScheduleLogic.ShouldCollapseCalendarDay(lessons, saturday);
            var sunCollapsed = ScheduleLogic.ShouldCollapseCalendarDay(lessons, sunday);
            var friCollapsed = ScheduleLogic.ShouldCollapseCalendarDay(lessons, monday.AddDays(4));
            var resolvedSelectionWhenSundayWasTargeted = ScheduleLogic.ResolveSelectedDayIndex(6, visibleDays, lessons, monday);

            // Assert: Pon–Pią widoczne, Sobota i Niedziela całkowicie ukryte / zwinięte niezależnie od DateTime.Today
            Assert.Equal(new List<int> { 0, 1, 2, 3, 4 }, visibleDays);
            Assert.False(satActive);
            Assert.False(sunActive);
            Assert.True(satCollapsed);
            Assert.True(sunCollapsed);
            Assert.False(friCollapsed);
            Assert.Equal(4, resolvedSelectionWhenSundayWasTargeted);
        }

        [Fact]
        public void WeekendEventAddAndDelete_ExpandsOnlyActiveDayAndCollapsesImmediatelyAfterDelete()
        {
            // Arrange
            var monday = new DateTime(2026, 11, 23);
            var saturday = monday.AddDays(5);
            var sunday = monday.AddDays(6);

            var fridayLesson = new Lesson
            {
                Title = "Bazy Danych",
                Type = "WYK",
                Start = monday.AddDays(4).AddHours(9),
                End = monday.AddDays(4).AddHours(10).AddMinutes(30)
            };
            var sundayEvent = new Lesson
            {
                Title = "Konsultacje",
                Type = "WŁASNE",
                IsPersonal = true,
                Start = sunday.AddHours(14),
                End = sunday.AddHours(15)
            };

            var lessons = new List<Lesson> { fridayLesson, sundayEvent };

            // Act 1: Niedziela ma wydarzenie, Sobota nadal pusta
            var visibleWithSundayEvent = ScheduleLogic.GetVisibleWeekDayIndices(lessons, monday);
            Assert.Equal(new List<int> { 0, 1, 2, 3, 4, 6 }, visibleWithSundayEvent);
            Assert.True(ScheduleLogic.ShouldCollapseCalendarDay(lessons, saturday));
            Assert.False(ScheduleLogic.ShouldCollapseCalendarDay(lessons, sunday));
            Assert.Equal(6, ScheduleLogic.ResolveSelectedDayIndex(6, visibleWithSundayEvent, lessons, monday));

            // Act 2: Usunięcie jedynego wydarzenia w niedzielę
            lessons.Remove(sundayEvent);
            var visibleAfterDelete = ScheduleLogic.GetVisibleWeekDayIndices(lessons, monday);
            var nextSelectedAfterDelete = ScheduleLogic.ResolveSelectedDayIndex(6, visibleAfterDelete, lessons, monday);

            // Assert 2: Niedziela natychmiast wraca do stanu ukrytego/zwiniętego, a wybór przeskakuje na Piątek (4)
            Assert.Equal(new List<int> { 0, 1, 2, 3, 4 }, visibleAfterDelete);
            Assert.True(ScheduleLogic.ShouldCollapseCalendarDay(lessons, sunday));
            Assert.False(ScheduleLogic.IsWeekendDayActive(lessons, sunday));
            Assert.Equal(4, nextSelectedAfterDelete);

            // Gdy tydzień jest całkowicie pusty -> wybór wraca do "Wsz" (null)
            Assert.Null(ScheduleLogic.ResolveSelectedDayIndex(6, new List<int> { 0, 1, 2, 3, 4 }, Array.Empty<Lesson>(), monday));
        }

        [Fact]
        public void WeekendVisibility_RespectsShowModifiedFlagAndHandlesNullSafely()
        {
            var monday = new DateTime(2026, 11, 23);
            var saturday = monday.AddDays(5);

            // Zajęcia pierwotnie były w sobotę, ale starosta przełożył je na poniedziałek
            var rescheduledFromSatToMon = new Lesson
            {
                Title = "Fizyka",
                OriginalStart = saturday.AddHours(10),
                OriginalEnd = saturday.AddHours(11).AddMinutes(30),
                Start = monday.AddHours(10),
                End = monday.AddHours(11).AddMinutes(30)
            };

            Assert.False(ScheduleLogic.IsWeekendDayActive(new[] { rescheduledFromSatToMon }, saturday, showModified: true));
            Assert.True(ScheduleLogic.ShouldCollapseCalendarDay(new[] { rescheduledFromSatToMon }, saturday, showModified: true));
            Assert.True(ScheduleLogic.IsWeekendDayActive(new[] { rescheduledFromSatToMon }, saturday, showModified: false));
            Assert.Equal(new List<int> { 0, 1, 2, 3, 4 }, ScheduleLogic.GetVisibleWeekDayIndices(null, monday));
        }

        [Fact]
        public void ReconcileGroupCustomEvents_NullCloudEvents_PreservesLocalCustomEvents()
        {
            var groupEvent = new Lesson
            {
                Id = 101,
                Title = "Wydarzenie Starosty",
                Type = "STAR",
                Start = new DateTime(2026, 12, 5, 10, 0, 0),
                End = new DateTime(2026, 12, 5, 12, 0, 0),
                IsPersonal = false
            };
            var personalEvent = new Lesson
            {
                Id = 202,
                Title = "Moje wydarzenie",
                Type = "WŁASNE",
                Start = new DateTime(2026, 12, 6, 14, 0, 0),
                End = new DateTime(2026, 12, 6, 15, 0, 0),
                IsPersonal = true
            };
            var customEvents = new List<Lesson> { groupEvent, personalEvent };

            // Gdy Firebase zwraca null (błąd sieci), lokalne wydarzenia nie mogą zostać usunięte
            bool changedOnError = ScheduleLogic.ReconcileGroupCustomEvents(customEvents, null);

            Assert.False(changedOnError);
            Assert.Equal(2, customEvents.Count);
            Assert.Contains(customEvents, e => e.Id == 101 && e.Type == "STAR");
            Assert.Contains(customEvents, e => e.Id == 202 && e.IsPersonal);

            // Gdy chmura faktycznie zwraca pustą listę (brak wydarzeń grupy), usuwane jest tylko grupowe
            bool changedOnEmpty = ScheduleLogic.ReconcileGroupCustomEvents(customEvents, Array.Empty<FirebaseEvent>());
            Assert.True(changedOnEmpty);
            Assert.Single(customEvents);
            Assert.Equal(202, customEvents[0].Id);

            // Dodanie wydarzenia grupowego z nienumerycznym UID -> deterministyczne ID i idempotentność
            var incoming = new[]
            {
                new FirebaseEvent
                {
                    Uid = "STAR_exam_alpha",
                    Title = "Kolokwium grupowe",
                    Type = "STAR",
                    Start = new DateTime(2026, 12, 10, 9, 0, 0),
                    End = new DateTime(2026, 12, 10, 10, 30, 0),
                    Place = "Aula A"
                }
            };

            Assert.True(ScheduleLogic.ReconcileGroupCustomEvents(customEvents, incoming));
            var added = Assert.Single(customEvents, e => !e.IsPersonal && e.Type == "STAR");
            Assert.Equal(ScheduleLogic.ComputeDeterministicEventId("STAR_exam_alpha", "STAR_"), added.Id);
            Assert.False(ScheduleLogic.ReconcileGroupCustomEvents(customEvents, incoming));
        }

        [Fact]
        public void ReconcilePersonalCustomEvents_NullCloudEvents_PreservesLocalCustomEvents()
        {
            var personalEvent = new Lesson
            {
                Id = 303,
                Title = "Konsultacje prywatne",
                Type = "WŁASNE",
                Start = new DateTime(2026, 12, 7, 11, 0, 0),
                End = new DateTime(2026, 12, 7, 12, 0, 0),
                IsPersonal = true
            };
            var groupEvent = new Lesson
            {
                Id = 404,
                Title = "Ogłoszone zaliczenie",
                Type = "STAR",
                Start = new DateTime(2026, 12, 8, 12, 0, 0),
                End = new DateTime(2026, 12, 8, 13, 30, 0),
                IsPersonal = false
            };
            var customEvents = new List<Lesson> { personalEvent, groupEvent };

            // Gdy Firebase zwraca null (błąd sieci), lokalne wydarzenia nie mogą zostać usunięte
            bool changedOnError = ScheduleLogic.ReconcilePersonalCustomEvents(customEvents, null);

            Assert.False(changedOnError);
            Assert.Equal(2, customEvents.Count);
            Assert.Contains(customEvents, e => e.Id == 303 && e.IsPersonal);
            Assert.Contains(customEvents, e => e.Id == 404 && !e.IsPersonal);

            // Gdy chmura zwraca pustą listę, usuwane są wyłącznie osobiste wydarzenia
            bool changedOnEmpty = ScheduleLogic.ReconcilePersonalCustomEvents(customEvents, Array.Empty<FirebaseEvent>());
            Assert.True(changedOnEmpty);
            Assert.Single(customEvents);
            Assert.Equal(404, customEvents[0].Id);

            // Dodanie wydarzenia osobistego z nienumerycznym UID -> deterministyczne ID i idempotentność
            var incoming = new[]
            {
                new FirebaseEvent
                {
                    Uid = "USER_custom_guid_1",
                    Title = "Nauka własna",
                    Type = "WŁASNE",
                    Start = new DateTime(2026, 12, 11, 16, 0, 0),
                    End = new DateTime(2026, 12, 11, 18, 0, 0),
                    Place = ""
                }
            };

            Assert.True(ScheduleLogic.ReconcilePersonalCustomEvents(customEvents, incoming));
            var added = Assert.Single(customEvents, e => e.IsPersonal);
            Assert.Equal(ScheduleLogic.ComputeDeterministicEventId("USER_custom_guid_1", "USER_"), added.Id);
            Assert.Equal("Brak miejsca", added.Place);
            Assert.False(ScheduleLogic.ReconcilePersonalCustomEvents(customEvents, incoming));
        }

        [Fact]
        public void ComputeDeterministicEventId_IsStablePositiveAndHandlesIntMinValueWithoutOverflow()
        {
            // Powtarzalność w wielokrotnych wywołaniach i rozróżnialność różnych UID
            int idA1 = ScheduleLogic.ComputeDeterministicEventId("event-guid-abc", "USER_");
            int idA2 = ScheduleLogic.ComputeDeterministicEventId("event-guid-abc", "USER_");
            int idB = ScheduleLogic.ComputeDeterministicEventId("event-guid-xyz", "USER_");

            Assert.Equal(idA1, idA2);
            Assert.True(idA1 > 0);
            Assert.True(idB > 0);
            Assert.NotEqual(idA1, idB);

            // Prefiksy numeryczne zachowują oryginalne ID
            Assert.Equal(42, ScheduleLogic.ComputeDeterministicEventId("STAR_42", "STAR_"));
            Assert.Equal(99, ScheduleLogic.ComputeDeterministicEventId("USER_99", "USER_"));

            // Brak OverflowException dla int.MinValue oraz poprawna maska bitowa dla wartości granicznych
            Assert.Equal(1, ScheduleLogic.ToPositiveEventId(int.MinValue));
            Assert.Equal(1, ScheduleLogic.ToPositiveEventId(0));
            Assert.Equal(int.MaxValue, ScheduleLogic.ToPositiveEventId(-1));
            Assert.Equal(12345, ScheduleLogic.ToPositiveEventId(12345));

            // Wartości puste/błędne zwracają dodatnie ID >= 1 bez wyjątków
            Assert.True(ScheduleLogic.ComputeDeterministicEventId(null, "STAR_") >= 1);
            Assert.True(ScheduleLogic.ComputeDeterministicEventId("", "STAR_") >= 1);
            Assert.True(ScheduleLogic.ComputeDeterministicEventId("   ", "STAR_") >= 1);
            Assert.True(ScheduleLogic.ComputeDeterministicEventId("STAR_0", "STAR_") >= 1);
            Assert.True(ScheduleLogic.ComputeDeterministicEventId("STAR_-5", "STAR_") >= 1);
        }

        [Theory]
        [InlineData("2026-11-30T14:25:30", "2026-11-30")] // Poniedziałek
        [InlineData("2026-12-01T08:00:00", "2026-11-30")] // Wtorek
        [InlineData("2026-12-02T23:59:59", "2026-11-30")] // Środa
        [InlineData("2026-12-03T12:00:00", "2026-11-30")] // Czwartek
        [InlineData("2026-12-04T18:45:00", "2026-11-30")] // Piątek
        [InlineData("2026-12-05T10:15:00", "2026-11-30")] // Sobota
        [InlineData("2026-12-06T22:10:00", "2026-11-30")] // Niedziela (-6 dni)
        [InlineData("2024-03-01T09:00:00", "2024-02-26")] // Rok przestępny (29 lutego)
        [InlineData("2025-01-01T15:30:00", "2024-12-30")] // Przełom roku
        public void GetMondayOfWeek_ReturnsMidnightMondayWithPreservedKind(string inputIso, string expectedMondayIso)
        {
            var input = DateTime.SpecifyKind(DateTime.Parse(inputIso, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Local);
            var expected = DateTime.SpecifyKind(DateTime.Parse(expectedMondayIso, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Local);

            var monday = ScheduleLogic.GetMondayOfWeek(input);

            Assert.Equal(DayOfWeek.Monday, monday.DayOfWeek);
            Assert.Equal(expected, monday);
            Assert.Equal(TimeSpan.Zero, monday.TimeOfDay);
            Assert.Equal(input.Kind, monday.Kind);
        }

        [Fact]
        public void Stage2Hardening_SourceGuardrails_SafeEventsFetchLockingAndDiskSerialization()
        {
            string? repoRoot = FindRepositoryRoot();
            Assert.NotNull(repoRoot);

            var fbEvents = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/Firebase/FirebaseService.Events.cs"));
            Assert.Contains("TryGetGroupEventsAsync", fbEvents);
            Assert.Contains("TryGetPersonalEventsAsync", fbEvents);
            Assert.Contains("x.Object != null", fbEvents);

            var cloudSync = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/Schedule/ScheduleService.CloudSync.cs"));
            Assert.Contains("TryGetGroupEventsAsync", cloudSync);
            Assert.Contains("TryGetPersonalEventsAsync", cloudSync);
            Assert.DoesNotContain(".GetHashCode()", cloudSync);

            var usosSync = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/Schedule/ScheduleService.UsosSync.cs"));
            Assert.DoesNotContain("DateTime.Parse(", usosSync);
            Assert.DoesNotContain("!_lessons.Any()", usosSync);

            var core = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/Schedule/ScheduleService.Core.cs"));
            Assert.Contains("_diskIoLock.Wait()", core);
        }

        private static string? FindRepositoryRoot()
        {
            var candidates = new[]
            {
                System.IO.Directory.GetCurrentDirectory(),
                System.AppDomain.CurrentDomain.BaseDirectory
            };

            foreach (var start in candidates)
            {
                var dir = new System.IO.DirectoryInfo(start);
                while (dir != null)
                {
                    if (System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "database.rules.json")))
                    {
                        return dir.FullName;
                    }
                    dir = dir.Parent;
                }
            }

            return null;
        }
    }
}
