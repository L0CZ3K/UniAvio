using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Portal_Studenta.Models;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Czysta logika biznesowa i algorytmy dla harmonogramu zajęć.
    /// Zapewnia brak wyjątków, odporność na błędne dane i pełną testowalność jednostkową.
    /// </summary>
    public static class ScheduleLogic
    {
        public const int DefaultCacheValidityMinutes = 60;

        private static readonly Regex GroupPrefixRegex = new(
            @"^(?:grupa|group|gr)(?:[\s\._]+|(?=\d))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Normalizuje identyfikator grupy zajęciowej do porównań (usuwa prefiksy typu "Gr.", "Grupa", pusty lub "ALL" mapuje na "ALL").
        /// </summary>
        public static string NormalizeGroupIdentifier(string? group)
        {
            if (string.IsNullOrWhiteSpace(group)) return "ALL";

            var trimmed = group.Trim();
            if (trimmed.Equals("ALL", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("CAŁY ROK", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("CALY ROK", StringComparison.OrdinalIgnoreCase))
            {
                return "ALL";
            }

            var cleaned = GroupPrefixRegex.Replace(trimmed, string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Equals("ALL", StringComparison.OrdinalIgnoreCase))
            {
                return "ALL";
            }

            return cleaned.ToUpperInvariant();
        }

        /// <summary>
        /// Generuje stabilny, bezpieczny klucz wydarzenia grupowego / modyfikacji zajęć spójny z GetLessonKey.
        /// </summary>
        public static string GetGroupEventLessonKey(string? title, string? type, DateTime baseStart, string? targetGroup)
        {
            var safeTitle = string.IsNullOrWhiteSpace(title) ? "UNTITLED" : title.Trim();
            var safeType = string.IsNullOrWhiteSpace(type) ? "EVENT" : type.Trim();
            var safeGroup = string.IsNullOrWhiteSpace(targetGroup) ? "ALL" : targetGroup.Trim();

            var rawKey = $"{safeTitle}_{safeType}_{baseStart:yyyyMMddHHmm}_{safeGroup}".ToUpperInvariant();
            return FirebaseSecurityHelper.SanitizeKey(rawKey);
        }

        /// <summary>
        /// Generuje stabilny, bezpieczny klucz lekcji (odporny na znaki specjalne Firebase i wartości null).
        /// </summary>
        public static string GetLessonKey(Lesson? l)
        {
            if (l == null) return "EMPTY_LESSON";

            var baseStart = l.OriginalStart != default ? l.OriginalStart : l.Start;
            return GetGroupEventLessonKey(l.Title, l.Type, baseStart, l.Group);
        }

        /// <summary>
        /// Sprawdza, czy modyfikacja (odwołanie, zmiana sali, przełożenie) dotyczy wskazanej lekcji studenta.
        /// Wymaga zgodności przedmiotu, typu, minuty rozpoczęcia oraz grupy (z obsługą zakresu ogólnego "ALL").
        /// </summary>
        public static bool DoesModificationMatchLesson(
            Lesson? lesson,
            string? title,
            string? type,
            DateTime originalStart,
            string? targetGroup)
        {
            if (lesson == null || string.IsNullOrWhiteSpace(title) || originalStart == default)
                return false;

            if (!string.Equals((lesson.Title ?? string.Empty).Trim(), title.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrWhiteSpace(type))
            {
                if (string.IsNullOrWhiteSpace(lesson.Type))
                    return false;

                bool exactTypeMatch = string.Equals(lesson.Type.Trim(), type.Trim(), StringComparison.OrdinalIgnoreCase);
                bool parsedTypeMatch = string.Equals(ParseClassType(lesson.Type), ParseClassType(type), StringComparison.OrdinalIgnoreCase);
                if (!exactTypeMatch && !parsedTypeMatch)
                    return false;
            }

            var lessonBaseStart = lesson.OriginalStart != default ? lesson.OriginalStart : lesson.Start;
            if (lessonBaseStart == default
                || !string.Equals(lessonBaseStart.ToString("yyyyMMddHHmm"), originalStart.ToString("yyyyMMddHHmm"), StringComparison.Ordinal))
            {
                return false;
            }

            var normTarget = NormalizeGroupIdentifier(targetGroup);
            var normLesson = NormalizeGroupIdentifier(lesson.Group);
            if (normTarget == "ALL" || normLesson == "ALL")
                return true;

            return string.Equals(normTarget, normLesson, StringComparison.Ordinal);
        }

        /// <summary>
        /// Wyszukuje w osobistym planie studenta lekcję odpowiadającą modyfikacji z chmury (bez rzucania wyjątków dla null/pustej listy).
        /// </summary>
        public static Lesson? FindMatchingStudentLesson(
            IEnumerable<Lesson>? studentLessons,
            string? title,
            string? type,
            DateTime originalStart,
            string? targetGroup)
        {
            if (studentLessons == null || string.IsNullOrWhiteSpace(title) || originalStart == default)
                return null;

            var expectedKey = GetGroupEventLessonKey(title, type, originalStart, targetGroup);
            foreach (var lesson in studentLessons)
            {
                if (lesson == null) continue;
                if (string.Equals(GetLessonKey(lesson), expectedKey, StringComparison.OrdinalIgnoreCase))
                    return lesson;
            }

            foreach (var lesson in studentLessons)
            {
                if (lesson == null) continue;
                if (DoesModificationMatchLesson(lesson, title, type, originalStart, targetGroup))
                    return lesson;
            }

            return null;
        }

        /// <summary>
        /// Wyszukuje modyfikację pasującą do lekcji (dokładny klucz, klucz "ALL", znormalizowana grupa oraz bezpieczny fallback po kluczu).
        /// </summary>
        public static LessonModification? FindMatchingModification(Lesson? lesson, IDictionary<string, LessonModification>? modifications)
        {
            if (lesson == null || modifications == null || modifications.Count == 0)
                return null;

            var exactKey = GetLessonKey(lesson);
            if (modifications.TryGetValue(exactKey, out var exactMod) && exactMod != null)
                return exactMod;

            var baseStart = lesson.OriginalStart != default ? lesson.OriginalStart : lesson.Start;
            var allKey = GetGroupEventLessonKey(lesson.Title, lesson.Type, baseStart, "ALL");
            if (!string.Equals(allKey, exactKey, StringComparison.OrdinalIgnoreCase)
                && modifications.TryGetValue(allKey, out var allMod)
                && allMod != null)
            {
                return allMod;
            }

            var normGrp = NormalizeGroupIdentifier(lesson.Group);
            var normKey = GetGroupEventLessonKey(lesson.Title, lesson.Type, baseStart, normGrp);
            if (!string.Equals(normKey, exactKey, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(normKey, allKey, StringComparison.OrdinalIgnoreCase)
                && modifications.TryGetValue(normKey, out var normMod)
                && normMod != null)
            {
                return normMod;
            }

            var safeLessonTitle = string.IsNullOrWhiteSpace(lesson.Title) ? "UNTITLED" : lesson.Title.Trim();
            var safeLessonType = string.IsNullOrWhiteSpace(lesson.Type) ? "EVENT" : lesson.Type.Trim();
            var expectedPrefix = FirebaseSecurityHelper.SanitizeKey($"{safeLessonTitle}_{safeLessonType}".ToUpperInvariant());

            foreach (var kvp in modifications)
            {
                var m = kvp.Value;
                if (m == null || m.OriginalStart == default) continue;

                var keyStr = !string.IsNullOrWhiteSpace(m.LessonKey) ? m.LessonKey : kvp.Key;
                var marker = $"_{m.OriginalStart:yyyyMMddHHmm}_";
                int markerIdx = !string.IsNullOrEmpty(keyStr) ? keyStr.IndexOf(marker, StringComparison.OrdinalIgnoreCase) : -1;
                if (markerIdx <= 0) continue;

                var modPrefix = keyStr.Substring(0, markerIdx);
                var modGroup = keyStr.Substring(markerIdx + marker.Length);

                if (string.Equals(modPrefix, expectedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var effectiveTitle = !string.IsNullOrWhiteSpace(m.Title) ? m.Title : lesson.Title;
                    if (DoesModificationMatchLesson(lesson, effectiveTitle, null, m.OriginalStart, modGroup))
                        return m;
                }
                else
                {
                    int lastUnderscore = modPrefix.LastIndexOf('_');
                    var modType = lastUnderscore >= 0 && lastUnderscore + 1 < modPrefix.Length
                        ? modPrefix.Substring(lastUnderscore + 1)
                        : null;
                    if (DoesModificationMatchLesson(lesson, m.Title, modType, m.OriginalStart, modGroup))
                        return m;
                }
            }

            return null;
        }

        /// <summary>
        /// Sprawdza, czy pamięć podręczna harmonogramu USOS jest nadal świeża (polityka 60 minut).
        /// </summary>
        public static bool IsCacheFresh(
            int lessonCount, 
            DateTime? lastFetchTimeUtc, 
            DateTime nowUtc, 
            int validityMinutes = DefaultCacheValidityMinutes)
        {
            if (lessonCount <= 0) return false;
            if (!lastFetchTimeUtc.HasValue) return false;

            var diff = nowUtc - lastFetchTimeUtc.Value;
            // Ochrona przed zegarem cofniętym w przeszłość lub ponad validityMinutes
            return diff.TotalMinutes >= 0 && diff.TotalMinutes < validityMinutes;
        }

        /// <summary>
        /// Sprawdza, czy znacznik usunięcia konta (tombstone) pochodzi ze starej sesji i powinien zostać zignorowany.
        /// </summary>
        public static bool IsTombstoneObsolete(DateTime? tombstoneDeletedAt, DateTime? sessionStartedAt)
        {
            if (!tombstoneDeletedAt.HasValue || !sessionStartedAt.HasValue) return false;
            return tombstoneDeletedAt.Value <= sessionStartedAt.Value;
        }

        /// <summary>
        /// Sprawdza poprawność przedziału czasowego zajęć: początek musi być ściśle przed końcem.
        /// </summary>
        public static bool IsValidLessonInterval(DateTime start, DateTime end)
        {
            if (start == default || end == default) return false;
            return start < end;
        }

        /// <summary>
        /// Sprawdza, czy zajęcia już się zakończyły w odniesieniu do podanego czasu bieżącego.
        /// </summary>
        public static bool IsPastLesson(DateTime end, DateTime now)
        {
            if (end == default) return false;
            return end <= now;
        }

        /// <summary>
        /// Formatuje datę w formacie ISO (yyyy-MM-dd) niezależnie od kultury systemu (bezpieczne dla &lt;input type="date"&gt;).
        /// </summary>
        public static string FormatIsoDate(DateOnly date)
            => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        /// <summary>
        /// Bezpiecznie parsuje wartość ISO (yyyy-MM-dd) z elementu &lt;input type="date"&gt; niezależnie od kultury.
        /// Ignoruje puste/częściowe napisy oraz lata spoza zakresu 2020–2100.
        /// </summary>
        public static bool TryParseIsoDate(object? rawValue, out DateOnly date)
        {
            date = default;
            var str = rawValue?.ToString()?.Trim();
            if (string.IsNullOrEmpty(str)) return false;

            if (!DateOnly.TryParseExact(str, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                return false;

            if (parsed.Year is < 2020 or > 2100)
                return false;

            date = parsed;
            return true;
        }

        /// <summary>
        /// Wylicza bezpieczny początkowy termin dla modalu przesuwania zajęć (bez zawijania końca po północy).
        /// </summary>
        public static (DateOnly Date, TimeOnly Start, TimeOnly End) ResolveInitialMoveDateTime(Lesson? lesson, DateTime fallbackNow)
        {
            if (lesson == null)
            {
                var safeNow = fallbackNow.Year < 2024 ? DateTime.Today.AddHours(10) : fallbackNow;
                var defaultStart = new TimeOnly(Math.Clamp(safeNow.Hour, 0, 23), Math.Clamp(safeNow.Minute, 0, 59));
                var defaultEnd = defaultStart.Hour < 22 || (defaultStart.Hour == 22 && defaultStart.Minute <= 29)
                    ? defaultStart.AddMinutes(90)
                    : new TimeOnly(23, 59);
                if (defaultEnd <= defaultStart) defaultEnd = new TimeOnly(23, 59);
                return (DateOnly.FromDateTime(safeNow), defaultStart, defaultEnd);
            }

            var fallbackDate = fallbackNow.Year < 2024 ? DateTime.Today : fallbackNow.Date;
            var start = lesson.Start.Year < 2024
                ? fallbackDate.AddHours(Math.Clamp(lesson.Start.Hour, 0, 23)).AddMinutes(Math.Clamp(lesson.Start.Minute, 0, 59))
                : lesson.Start;

            var startDate = DateOnly.FromDateTime(start);
            var startTime = TimeOnly.FromDateTime(start);

            DateTime endCandidate = lesson.End.Year < 2024
                ? start.AddMinutes(90)
                : lesson.End;

            TimeOnly endTime;
            if (endCandidate.Date > start.Date || endCandidate <= start)
            {
                endTime = startTime.Hour < 22 || (startTime.Hour == 22 && startTime.Minute <= 29)
                    ? startTime.AddMinutes(90)
                    : new TimeOnly(23, 59);
                if (endTime <= startTime)
                {
                    endTime = new TimeOnly(23, 59);
                }
            }
            else
            {
                endTime = TimeOnly.FromDateTime(endCandidate);
            }

            return (startDate, startTime, endTime);
        }

        /// <summary>
        /// Aplikuje modyfikacje starosty/użytkownika do listy zajęć (odwołania, sale, godziny, zadania/egzaminy).
        /// </summary>
        public static void ApplyModifications(List<Lesson> lessons, IDictionary<string, LessonModification>? modifications)
        {
            if (lessons == null || modifications == null || modifications.Count == 0) return;

            foreach (var l in lessons)
            {
                if (l == null) continue;
                var mod = FindMatchingModification(l, modifications);
                if (mod != null)
                {
                    l.IsCanceled = mod.IsCanceled;
                    if (!string.IsNullOrEmpty(mod.CancelReason))
                        l.Desc = mod.CancelReason;
                    if (mod.ModifiedStart.HasValue)
                        l.Start = mod.ModifiedStart.Value;
                    if (mod.ModifiedEnd.HasValue)
                        l.End = mod.ModifiedEnd.Value;
                    if (!string.IsNullOrEmpty(mod.ModifiedPlace))
                        l.Place = mod.ModifiedPlace;

                    l.HasExam = mod.HasExam;
                    l.ExamDetails = mod.HasExam ? mod.GetEffectiveExamDetails() : string.Empty;
                    l.IsExamGlobal = mod.HasExam && mod.GetEffectiveIsExamGlobal();
                    l.ExamAuthorId = mod.HasExam ? (mod.ExamAuthorId ?? string.Empty) : string.Empty;

                    l.HasTask = mod.HasTask;
                    l.TaskDetails = mod.HasTask ? (mod.TaskDetails ?? string.Empty) : string.Empty;
                    l.IsTaskGlobal = mod.HasTask && mod.GetEffectiveIsTaskGlobal();
                    l.TaskAuthorId = mod.HasTask ? (mod.TaskAuthorId ?? string.Empty) : string.Empty;
                }
            }
        }

        private static int _globalEventSequence = (int)((DateTime.UtcNow.Ticks / 10_000) % 900_000_000) + 100_000_000;

        /// <summary>
        /// Generuje unikalny, dodatni identyfikator wydarzenia z puli ~1.9 miliarda liczb,
        /// z gwarancją braku kolizji wielowątkowych (Interlocked) i pamięciowych (existingIds).
        /// </summary>
        public static int GenerateUniqueEventId(IEnumerable<int>? existingIds = null)
        {
            var existing = existingIds != null ? new HashSet<int>(existingIds) : null;
            for (int i = 0; i < 500; i++)
            {
                int nextVal = Interlocked.Increment(ref _globalEventSequence);
                // Utrzymujemy liczbę w bezpiecznym zakresie dodatnim [100_000_000, 2_000_000_000]
                int candidate = 100_000_000 + (Math.Abs(nextVal) % 1_900_000_000);
                if (existing == null || !existing.Contains(candidate))
                {
                    return candidate;
                }
            }
            // Fallback oparty na tickach zegara
            int tickId = (int)(DateTime.UtcNow.Ticks & 0x7FFFFFFF);
            return tickId > 0 ? tickId : 100_000_001;
        }

        /// <summary>
        /// Wyszukuje wszystkie przyszłe zajęcia tego samego przedmiotu i typu w semestrze (np. do globalnej zmiany sali).
        /// </summary>
        public static List<Lesson> FindMatchingSemesterLessons(IEnumerable<Lesson>? allLessons, Lesson? referenceLesson)
        {
            if (allLessons == null || referenceLesson == null) return new List<Lesson>();

            var refTitle = referenceLesson.Title?.Trim() ?? string.Empty;
            var refType = referenceLesson.Type?.Trim() ?? string.Empty;
            var refGroup = referenceLesson.Group?.Trim() ?? string.Empty;

            var matches = allLessons.Where(l =>
                l != null &&
                l.Title.Trim().Equals(refTitle, StringComparison.OrdinalIgnoreCase) &&
                l.Type.Trim().Equals(refType, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(refGroup) || string.IsNullOrWhiteSpace(l.Group) || l.Group.Trim().Equals(refGroup, StringComparison.OrdinalIgnoreCase)) &&
                l.Start >= referenceLesson.Start).ToList();

            if (!matches.Any(l => l == referenceLesson))
            {
                matches.Add(referenceLesson);
            }

            return matches.OrderBy(l => l.Start).ToList();
        }

        /// <summary>
        /// Określa, czy tryb "Zmiany" (współdzielone zmiany grupy Starosty) jest dostępny dla bieżącego użytkownika.
        /// Wymaga przypisania do grupy (niepusty kod grupy).
        /// </summary>
        public static bool IsChangesModeAvailable(string? groupCode)
            => !string.IsNullOrWhiteSpace(groupCode);

        /// <summary>
        /// Wylicza efektywny stan przełącznika "Zmiany" — gdy student nie należy do żadnej grupy, wymusza tryb USOS (<c>false</c>).
        /// </summary>
        public static bool ResolveEffectiveShowModified(bool requestedShowModified, string? groupCode)
            => IsChangesModeAvailable(groupCode) && requestedShowModified;

        /// <summary>
        /// Wybiera właściwy zestaw zajęć i wydarzeń dla widoku Planu/Panelu w zależności od trybu oraz członkostwa w grupie:
        /// z grupą i trybem Zmiany zwraca plan + wszystkie wydarzenia własne i grupowe;
        /// bez grupy wymusza tryb USOS z zachowaniem prywatnych wydarzeń studenta (<see cref="Lesson.IsPersonal"/>), wykluczając grupowe <c>STAR</c>;
        /// z grupą w trybie USOS zwraca czysty plan z USOS bez wydarzeń grupowych/własnych.
        /// </summary>
        public static List<Lesson> SelectScheduleEvents(
            IEnumerable<Lesson>? usosLessons,
            IEnumerable<Lesson>? customEvents,
            bool showModified,
            bool hasGroup)
        {
            var baseList = usosLessons != null
                ? usosLessons.Where(l => l != null)
                : Enumerable.Empty<Lesson>();

            if (hasGroup && showModified)
            {
                var custom = customEvents != null ? customEvents.Where(c => c != null) : Enumerable.Empty<Lesson>();
                return baseList.Concat(custom).OrderBy(l => l.Start).ToList();
            }

            if (!hasGroup)
            {
                var personalOnly = customEvents != null
                    ? customEvents.Where(c => c != null && c.IsPersonal && !string.Equals(c.Type, "STAR", StringComparison.OrdinalIgnoreCase))
                    : Enumerable.Empty<Lesson>();
                return baseList.Concat(personalOnly).OrderBy(l => l.Start).ToList();
            }

            return baseList.ToList();
        }

        /// <summary>
        /// Tłumaczy pełną nazwę typu zajęć z USOS na standaryzowany skrót
        /// (<c>WYK</c>, <c>CW</c>, <c>LAB</c>, <c>PROJ</c>, <c>SEM</c>, <c>KONW</c>, <c>WF</c>, <c>LEKT</c>, <c>EGZ</c>, <c>KOL</c>).
        /// </summary>
        public static string ParseClassType(string? classtypeName)
        {
            if (string.IsNullOrWhiteSpace(classtypeName)) return "INNE";

            var raw = classtypeName.Trim();
            if (raw.Equals("STAR", StringComparison.OrdinalIgnoreCase)) return "STAR";
            if (raw.Equals("WŁASNE", StringComparison.OrdinalIgnoreCase) || raw.Equals("WLASNE", StringComparison.OrdinalIgnoreCase)) return "WŁASNE";

            if (raw.Contains("Wykład", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Wyklad", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Lecture", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("WYK", StringComparison.OrdinalIgnoreCase))
            {
                return "WYK";
            }

            if (raw.Contains("Ćwiczenia", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Cwiczenia", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Exercise", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Tutorial", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Practical", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("CW", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("ĆW", StringComparison.OrdinalIgnoreCase))
            {
                return "CW";
            }

            if (raw.Contains("Laboratorium", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Laboratory", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Lab", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("LAB", StringComparison.OrdinalIgnoreCase))
            {
                return "LAB";
            }

            if (raw.Contains("Projekt", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Project", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("PROJ", StringComparison.OrdinalIgnoreCase))
            {
                return "PROJ";
            }

            if (raw.Contains("Seminarium", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Proseminarium", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Seminar", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Proseminar", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("SEM", StringComparison.OrdinalIgnoreCase))
            {
                return "SEM";
            }

            if (raw.Contains("Konwersatorium", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Conversatory", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Discussion", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("KONW", StringComparison.OrdinalIgnoreCase))
            {
                return "KONW";
            }

            if (raw.Contains("Wychowanie fizyczne", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Physical education", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Zajęcia sportowe", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Zajecia sportowe", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(raw, @"\b(?:WF|PE|Sport|Sports)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                return "WF";
            }

            if (raw.Contains("Lektorat", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Foreign language", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Language course", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Język obcy", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("LEKT", StringComparison.OrdinalIgnoreCase))
            {
                return "LEKT";
            }

            if (raw.Contains("Egzamin", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Exam", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("EGZ", StringComparison.OrdinalIgnoreCase))
            {
                return "EGZ";
            }

            if (raw.Contains("Kolokwium", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Colloquium", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("KOL", StringComparison.OrdinalIgnoreCase))
            {
                return "KOL";
            }

            return raw;
        }

        /// <summary>
        /// Zwraca spójny identyfikator klasy CSS dla typu zajęć
        /// (<c>wyklad</c>, <c>cw</c>, <c>lab</c>, <c>proj</c>, <c>sem</c>, <c>konw</c>, <c>wf</c>, <c>lekt</c>, <c>egz</c>, <c>star</c>, <c>personal</c>, <c>other</c>).
        /// </summary>
        public static string GetLessonTypeSlug(string? type)
        {
            var code = ParseClassType(type).ToUpperInvariant();
            return code switch
            {
                "WYK" => "wyklad",
                "CW" => "cw",
                "LAB" => "lab",
                "PROJ" => "proj",
                "SEM" => "sem",
                "KONW" => "konw",
                "WF" => "wf",
                "LEKT" => "lekt",
                "EGZ" or "KOL" => "egz",
                "STAR" => "star",
                "WŁASNE" or "WLASNE" => "personal",
                _ => "other"
            };
        }

        /// <summary>
        /// Zwraca klasę CSS paska akcentu dla karty zajęć (<c>.event-widget.accent-*</c>).
        /// </summary>
        public static string GetLessonAccentClass(Lesson? lesson)
        {
            if (lesson == null) return string.Empty;
            if (lesson.IsHighPriority || lesson.HasExam) return "accent-danger";

            var slug = GetLessonTypeSlug(lesson.Type);
            if (slug == "other")
            {
                return lesson.IsPersonal ? "accent-personal" : string.Empty;
            }
            return $"accent-{slug}";
        }

        /// <summary>
        /// Zwraca klasy CSS dla pigułki typu zajęć (<c>type-pill *</c>).
        /// </summary>
        public static string GetLessonTypePillClass(string? type)
        {
            var slug = GetLessonTypeSlug(type);
            return slug == "other" ? "type-pill" : $"type-pill {slug}";
        }

        /// <summary>
        /// Zwraca zmienną CSS koloru obramowania/akcentu przypisaną do typu zajęć.
        /// </summary>
        public static string GetLessonBorderColor(Lesson? lesson)
        {
            if (lesson == null) return "var(--border-color, #334155)";
            if (lesson.IsHighPriority || lesson.HasExam) return "var(--danger-color)";

            var slug = GetLessonTypeSlug(lesson.Type);
            return slug switch
            {
                "wyklad" => "var(--color-wyklad, #0A84FF)",
                "cw" => "var(--color-cwiczenia, #FF9F0A)",
                "lab" => "var(--color-lab, #30D158)",
                "proj" => "var(--color-proj, #6366f1)",
                "sem" => "var(--color-sem, #06b6d4)",
                "konw" => "var(--color-konw, #ec4899)",
                "wf" => "var(--color-wf, #84cc16)",
                "lekt" => "var(--color-lekt, #FF375F)",
                "egz" => "var(--color-egz, #ef4444)",
                "star" => "var(--color-starosta, #f97316)",
                "personal" => "var(--primary-color)",
                _ => lesson.IsPersonal ? "var(--primary-color)" : "var(--border-color, #334155)"
            };
        }

        /// <summary>
        /// Zwraca klasę CSS kafelka w siatce tygodniowej kalendarza (<c>cal-*</c>) dla trybów Dark i Light.
        /// </summary>
        public static string GetCalendarEventCssClass(string? type, bool isHighPriority, bool isPersonal)
        {
            if (isHighPriority) return "cal-danger";

            var slug = GetLessonTypeSlug(type);
            if (slug == "other" && isPersonal)
            {
                return "cal-personal";
            }
            return $"cal-{slug}";
        }

        /// <summary>
        /// Sprawdza, czy dana jednostka zajęć (course_unit_id) należy do kierunku studenta (ochrona przed 200 grupami WF z innych wydziałów w God Mode).
        /// </summary>
        public static bool IsUnitAllowedForCohort(string? courseId, string? courseUnitId, IDictionary<string, HashSet<string>>? courseToStudentUnits)
        {
            if (courseToStudentUnits == null || courseToStudentUnits.Count == 0) return true;
            if (string.IsNullOrEmpty(courseId) || string.IsNullOrEmpty(courseUnitId)) return true;

            if (courseToStudentUnits.TryGetValue(courseId, out var validUnits) && validUnits.Count > 0)
            {
                return validUnits.Contains(courseUnitId);
            }

            return true;
        }

        /// <summary>
        /// Wycinek wydarzenia dla pojedynczego dnia widoku kalendarza z informacją o kolumnach i kontynuacji.
        /// </summary>
        public class CalendarEventSlice
        {
            public Lesson Lesson { get; set; } = new();
            public int Column { get; set; }
            public int TotalColumns { get; set; } = 1;
            public DateTime EffectiveStart { get; set; }
            public DateTime EffectiveEnd { get; set; }
            public bool IsContinuationFromPreviousDay { get; set; }
            public bool ContinuesToNextDay { get; set; }
        }

        /// <summary>
        /// Odcina zajęcia do granic danego dnia kalendarzowego (zapobiega błędom typu "dzień trwa 30 godzin" przy wydarzeniach wielodniowych).
        /// </summary>
        public static CalendarEventSlice? SliceLessonForDay(Lesson? lesson, DateTime date, int startHour = 7, int endHour = 21, bool showModified = true)
        {
            if (lesson == null) return null;

            var actStart = showModified ? lesson.Start : (lesson.OriginalStart != default ? lesson.OriginalStart : lesson.Start);
            var actEnd = showModified ? lesson.End : (lesson.OriginalEnd != default ? lesson.OriginalEnd : lesson.End);

            if (actEnd <= actStart) return null;
            if (actStart.Date > date.Date || actEnd.Date < date.Date) return null;

            var dayStart = date.Date.AddHours(startHour);
            var dayEnd = date.Date.AddHours(endHour + 1);

            var effStart = actStart < dayStart ? dayStart : actStart;
            var effEnd = actEnd > dayEnd ? dayEnd : actEnd;

            if (effEnd <= effStart) return null;

            return new CalendarEventSlice
            {
                Lesson = lesson,
                EffectiveStart = effStart,
                EffectiveEnd = effEnd,
                IsContinuationFromPreviousDay = actStart.Date < date.Date,
                ContinuesToNextDay = actEnd.Date > date.Date
            };
        }

        /// <summary>
        /// Wylicza bezkolizyjne kolumny dla nakładających się wydarzeń w obrębie danego dnia.
        /// </summary>
        public static List<CalendarEventSlice> CalculateEventLayout(IEnumerable<CalendarEventSlice>? slices)
        {
            var result = new List<CalendarEventSlice>();
            if (slices == null) return result;

            var ordered = slices
                .Where(s => s != null && s.EffectiveEnd > s.EffectiveStart)
                .OrderBy(s => s.EffectiveStart)
                .ThenByDescending(s => s.EffectiveEnd)
                .ToList();

            if (ordered.Count == 0) return result;

            var clusters = new List<List<CalendarEventSlice>>();
            var currentCluster = new List<CalendarEventSlice>();
            DateTime currentClusterEnd = DateTime.MinValue;

            foreach (var d in ordered)
            {
                if (currentCluster.Count == 0 || d.EffectiveStart < currentClusterEnd)
                {
                    currentCluster.Add(d);
                    if (d.EffectiveEnd > currentClusterEnd) currentClusterEnd = d.EffectiveEnd;
                }
                else
                {
                    clusters.Add(currentCluster);
                    currentCluster = new List<CalendarEventSlice> { d };
                    currentClusterEnd = d.EffectiveEnd;
                }
            }
            if (currentCluster.Count > 0) clusters.Add(currentCluster);

            foreach (var cluster in clusters)
            {
                var columnLastEnds = new List<DateTime>();
                foreach (var ev in cluster)
                {
                    bool placed = false;
                    for (int i = 0; i < columnLastEnds.Count; i++)
                    {
                        // Chronologicznie posortowany klaster: wystarczy sprawdzić koniec ostatniego zdarzenia w kolumnie (O(1) zamiast O(N))
                        if (ev.EffectiveStart >= columnLastEnds[i])
                        {
                            ev.Column = i;
                            columnLastEnds[i] = ev.EffectiveEnd;
                            placed = true;
                            break;
                        }
                    }
                    if (!placed)
                    {
                        ev.Column = columnLastEnds.Count;
                        columnLastEnds.Add(ev.EffectiveEnd);
                    }
                }
                int totalCols = columnLastEnds.Count;
                foreach (var ev in cluster)
                {
                    ev.TotalColumns = totalCols;
                    result.Add(ev);
                }
            }

            return result;
        }

        /// <summary>
        /// Formatuje błędy API USOS i sieci na czytelne dla użytkownika komunikaty z zachowaniem dwujęzyczności.
        /// </summary>
        public static string FormatUsosErrorMessage(string? rawError, string lang)
        {
            if (string.IsNullOrWhiteSpace(rawError))
                return lang == "en-US" ? "Unknown USOS connection error." : "Nieznany błąd połączenia z USOS.";

            if (rawError.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase) || 
                rawError.Contains("401") || 
                rawError.Contains("Sesja USOS wygasła", StringComparison.OrdinalIgnoreCase) ||
                rawError.Contains("user_missing", StringComparison.OrdinalIgnoreCase))
            {
                return lang == "en-US" ? "USOS session expired. Please sign in again." : "Sesja USOS wygasła. Zaloguj się ponownie.";
            }

            if (rawError.Contains("InternalServerError", StringComparison.OrdinalIgnoreCase) || 
                rawError.Contains("Internal USOS API error", StringComparison.OrdinalIgnoreCase) || 
                rawError.Contains(" 500 ", StringComparison.OrdinalIgnoreCase) ||
                rawError.Contains(": 500", StringComparison.OrdinalIgnoreCase))
            {
                return lang == "en-US" 
                    ? "Temporary USOS server error (500). University server reported an internal issue. Please try again shortly."
                    : "Tymczasowy błąd serwera uczelnianego USOS (500). Spróbuj ponownie za chwilę.";
            }

            if (rawError.Contains("timed out", StringComparison.OrdinalIgnoreCase) || 
                rawError.Contains("Timeout", StringComparison.OrdinalIgnoreCase) ||
                rawError.Contains("TaskCanceledException", StringComparison.OrdinalIgnoreCase))
            {
                return lang == "en-US" 
                    ? "USOS server connection timed out. Check your internet connection."
                    : "Przekroczono czas oczekiwania na odpowiedź serwera USOS. Sprawdź połączenie z siecią.";
            }

            var match = System.Text.RegularExpressions.Regex.Match(rawError, @"""message""\s*:\s*""([^""]+)""");
            if (match.Success)
            {
                return match.Groups[1].Value;
            }

            return rawError;
        }

        /// <summary>
        /// Zwraca zwięzłą nazwę sali (np. "aula e", "825", "621a") do mikro-etykiety w kafelku siatki USOS.
        /// </summary>
        public static string GetCompactRoom(string? place)
        {
            if (string.IsNullOrWhiteSpace(place) || place.Equals("Brak sali", StringComparison.OrdinalIgnoreCase))
                return "";

            var trimmed = place.Trim();
            if (trimmed.StartsWith("Sala ", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(5).Trim();

            var bracketIdx = trimmed.IndexOf('(');
            if (bracketIdx > 0)
            {
                var roomOnly = trimmed.Substring(0, bracketIdx).Trim();
                if (!string.IsNullOrEmpty(roomOnly))
                    return roomOnly;
            }

            return trimmed;
        }

        /// <summary>
        /// Zwraca zestaw kolorów (tło, obramowanie, tło plakietki sali) zgodny ze stylem siatki USOS.
        /// </summary>
        public static (string Background, string Border, string RoomBadgeBg) GetCalendarEventColor(string? type, bool isHighPriority, bool isPersonal)
        {
            if (isHighPriority)
            {
                return ("#7f1d1d", "#ef4444", "rgba(239, 68, 68, 0.45)");
            }

            var t = ParseClassType(type).ToUpperInvariant();
            if (t == "INNE" && isPersonal)
            {
                t = "WŁASNE";
            }

            return t switch
            {
                "WYK" => ("#1c3d73", "#3b82f6", "rgba(59, 130, 246, 0.35)"),
                "LAB" => ("#1b4d24", "#22c55e", "rgba(34, 197, 94, 0.35)"),
                "CW" => ("#24522a", "#4ade80", "rgba(74, 222, 128, 0.35)"),
                "LEKT" => ("#854d0e", "#f59e0b", "rgba(245, 158, 11, 0.35)"),
                "PROJ" => ("#312e81", "#6366f1", "rgba(99, 102, 241, 0.38)"),
                "SEM" => ("#164e63", "#06b6d4", "rgba(6, 182, 212, 0.35)"),
                "KONW" => ("#831843", "#ec4899", "rgba(236, 72, 153, 0.35)"),
                "WF" => ("#365314", "#84cc16", "rgba(132, 204, 22, 0.35)"),
                "EGZ" or "KOL" => ("#7f1d1d", "#ef4444", "rgba(239, 68, 68, 0.40)"),
                "STAR" => ("#581c87", "#c084fc", "rgba(192, 132, 252, 0.35)"),
                "WŁASNE" => ("#1e3a8a", "#60a5fa", "rgba(96, 165, 250, 0.35)"),
                _ => ("#1f2937", "#4b5563", "rgba(75, 85, 99, 0.35)")
            };
        }

        /// <summary>
        /// Zwraca nazwę dnia tygodnia w formacie mobilnej siatki USOS (np. pon., wtorek, środa, czw., piątek, S, N).
        /// </summary>
        public static string GetUsosDayName(DayOfWeek day, bool isCompactWeekend, string lang)
        {
            if (lang == "en-US")
            {
                return day switch
                {
                    DayOfWeek.Monday => "Mon",
                    DayOfWeek.Tuesday => "Tue",
                    DayOfWeek.Wednesday => "Wed",
                    DayOfWeek.Thursday => "Thu",
                    DayOfWeek.Friday => "Fri",
                    DayOfWeek.Saturday => isCompactWeekend ? "S" : "Sat",
                    DayOfWeek.Sunday => isCompactWeekend ? "S" : "Sun",
                    _ => ""
                };
            }

            return day switch
            {
                DayOfWeek.Monday => "pon.",
                DayOfWeek.Tuesday => "wtorek",
                DayOfWeek.Wednesday => "środa",
                DayOfWeek.Thursday => "czw.",
                DayOfWeek.Friday => "piątek",
                DayOfWeek.Saturday => isCompactWeekend ? "S" : "sob.",
                DayOfWeek.Sunday => isCompactWeekend ? "N" : "niedz.",
                _ => ""
            };
        }

        /// <summary>
        /// Zwraca datę poniedziałku (początek tygodnia o godzinie 00:00:00) dla wskazanej daty.
        /// </summary>
        public static DateTime GetMondayOfWeek(DateTime date)
        {
            int diff = (7 + (date.DayOfWeek - DayOfWeek.Monday)) % 7;
            return date.Date.AddDays(-diff);
        }

        /// <summary>
        /// Zwraca przyjazny tytuł tygodnia (np. "bieżący tydzień", "następny tydzień", "poprzedni tydzień" lub zakres dat).
        /// </summary>
        public static string GetWeekDisplayName(DateTime currentWeekStart, DateTime today, string lang)
        {
            var thisMonday = GetMondayOfWeek(today);

            if (currentWeekStart.Date == thisMonday)
            {
                return lang == "en-US" ? "Current week" : "bieżący tydzień";
            }
            if (currentWeekStart.Date == thisMonday.AddDays(7))
            {
                return lang == "en-US" ? "Next week" : "następny tydzień";
            }
            if (currentWeekStart.Date == thisMonday.AddDays(-7))
            {
                return lang == "en-US" ? "Previous week" : "poprzedni tydzień";
            }

            return $"{currentWeekStart:dd.MM} – {currentWeekStart.AddDays(6):dd.MM}";
        }

        /// <summary>
        /// Formatuje imię i nazwisko pojedynczego wykładowcy z opcjonalnymi tytułami naukowymi (before/after).
        /// </summary>
        public static string FormatLecturerName(
            string? firstName,
            string? lastName,
            string? titleBefore = null,
            string? titleAfter = null)
        {
            var first = string.IsNullOrWhiteSpace(firstName) ? string.Empty : firstName.Trim();
            var last = string.IsNullOrWhiteSpace(lastName) ? string.Empty : lastName.Trim();

            string fullName;
            if (!string.IsNullOrEmpty(first) && !string.IsNullOrEmpty(last))
                fullName = $"{first} {last}";
            else if (!string.IsNullOrEmpty(first))
                fullName = first;
            else if (!string.IsNullOrEmpty(last))
                fullName = last;
            else
                return string.Empty;

            var before = string.IsNullOrWhiteSpace(titleBefore) ? string.Empty : titleBefore.Trim();
            var after = string.IsNullOrWhiteSpace(titleAfter) ? string.Empty : titleAfter.Trim().TrimStart(',').Trim();

            if (!string.IsNullOrEmpty(before))
            {
                fullName = $"{before} {fullName}";
            }

            if (!string.IsNullOrEmpty(after))
            {
                fullName = $"{fullName}, {after}";
            }

            return fullName;
        }

        /// <summary>
        /// Formatuje obiekt DTO wykładowcy z USOS z uwzględnieniem jego tytułów naukowych.
        /// </summary>
        public static string FormatLecturerName(UsosLecturerDto? lecturer)
        {
            if (lecturer == null) return string.Empty;
            return FormatLecturerName(
                lecturer.FirstName,
                lecturer.LastName,
                lecturer.Titles?.Before,
                lecturer.Titles?.After);
        }

        /// <summary>
        /// Zwraca listę unikalnych, sformatowanych nazwisk wykładowców z zachowaniem kolejności.
        /// </summary>
        public static List<string> FormatLecturers(IEnumerable<UsosLecturerDto?>? lecturers)
        {
            var result = new List<string>();
            if (lecturers == null) return result;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var lecturer in lecturers)
            {
                var formatted = FormatLecturerName(lecturer);
                if (!string.IsNullOrEmpty(formatted) && seen.Add(formatted))
                {
                    result.Add(formatted);
                }
            }

            return result;
        }

        /// <summary>
        /// Parsuje odpowiedź USOS API z endpointu services/users/users (obiekt słownikowy lub tablicę) na mapę id -> sformatowane nazwisko.
        /// </summary>
        public static Dictionary<string, string> ParseUsosLecturersResponse(JsonElement responseElement)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);

            static void TryAddLecturer(JsonElement itemElement, string? fallbackKey, Dictionary<string, string> target)
            {
                if (itemElement.ValueKind != JsonValueKind.Object) return;

                try
                {
                    var dto = JsonSerializer.Deserialize<UsosLecturerDto>(itemElement.GetRawText());
                    if (dto == null) return;

                    var id = dto.GetIdString();
                    if (string.IsNullOrEmpty(id))
                    {
                        id = fallbackKey?.Trim() ?? string.Empty;
                    }

                    var formatted = FormatLecturerName(dto);
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(formatted))
                    {
                        target[id] = formatted;
                    }
                }
                catch
                {
                    // Ignorujemy pojedynczy uszkodzony rekord użytkownika z API
                }
            }

            if (responseElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in responseElement.EnumerateObject())
                {
                    TryAddLecturer(prop.Value, prop.Name, result);
                }
            }
            else if (responseElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in responseElement.EnumerateArray())
                {
                    TryAddLecturer(item, null, result);
                }
            }

            return result;
        }

        /// <summary>
        /// Łączy listę sformatowanych nazwisk wykładowców w pojedynczy ciąg podsumowujący bez kolizji z przecinkiem przed tytułem końcowym (np. ", prof. PŚ").
        /// </summary>
        public static string FormatLecturersSummary(IEnumerable<string?>? lecturers, string fallback = "Brak danych")
        {
            if (lecturers == null) return fallback;

            var items = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in lecturers)
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                var trimmed = entry.Trim();
                if (seen.Add(trimmed))
                {
                    items.Add(trimmed);
                }
            }

            if (items.Count == 0) return fallback;
            if (items.Count == 1) return items[0];
            return string.Join("; ", items);
        }

        /// <summary>
        /// Zwraca listę wykładowców zajęć jako osobne wpisy (preferuje Lesson.Lecturers, z bezpiecznym fallbackiem na Lesson.Person bez rozdzielania po przecinku).
        /// </summary>
        public static List<string> GetLessonLecturers(Lesson? lesson)
        {
            var result = new List<string>();
            if (lesson == null) return result;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (lesson.Lecturers != null && lesson.Lecturers.Count > 0)
            {
                foreach (var entry in lesson.Lecturers)
                {
                    if (string.IsNullOrWhiteSpace(entry)) continue;
                    var trimmed = entry.Trim();
                    if (trimmed.Equals("Brak danych", StringComparison.OrdinalIgnoreCase)
                        || trimmed.Equals("No data", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (seen.Add(trimmed))
                    {
                        result.Add(trimmed);
                    }
                }

                if (result.Count > 0) return result;
            }

            if (string.IsNullOrWhiteSpace(lesson.Person)) return result;

            var rawPerson = lesson.Person.Trim();
            if (rawPerson.Equals("Brak danych", StringComparison.OrdinalIgnoreCase)
                || rawPerson.Equals("No data", StringComparison.OrdinalIgnoreCase))
            {
                return result;
            }

            var parts = rawPerson.Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                var trimmed = part.Trim();
                if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                {
                    result.Add(trimmed);
                }
            }

            return result;
        }

        /// <summary>
        /// Zwraca priorytet sortowania zajęć na Panelu głównym (0 = kolokwium, 1 = zadanie, 2 = zwykłe zajęcia).
        /// </summary>
        public static int GetDashboardLessonPriority(Lesson? lesson)
        {
            if (lesson == null) return 2;
            if (lesson.HasExam) return 0;
            if (lesson.HasTask) return 1;
            return 2;
        }

        /// <summary>
        /// Filtruje i sortuje zajęcia do sekcji „Wkrótce” na Panelu głównym według dni kalendarzowych:
        /// dzisiaj (niezakończone), jutro (cały dzień), pojutrze (wyłącznie z kolokwium lub zadaniem),
        /// z priorytetem Kolokwium → Zadanie → zwykłe oraz chronologicznie rosnąco po dacie rozpoczęcia.
        /// </summary>
        public static List<Lesson> GetDashboardUpcomingLessons(
            IEnumerable<Lesson>? allLessons,
            DateTime now,
            IEnumerable<Lesson>? excludedLessons = null)
        {
            if (allLessons == null) return new List<Lesson>();

            var excluded = excludedLessons != null
                ? new HashSet<Lesson>(excludedLessons.Where(l => l != null)!)
                : null;

            var today = now.Date;
            var tomorrow = today.AddDays(1);
            var dayAfterTomorrow = today.AddDays(2);

            bool IsIncluded(Lesson? l)
            {
                if (l == null || l.IsCanceled) return false;
                if (excluded != null && excluded.Contains(l)) return false;

                var lessonDate = l.Start.Date;
                if (lessonDate == today)
                {
                    return l.End > now || l.Start > now;
                }

                if (lessonDate == tomorrow)
                {
                    return true;
                }

                if (lessonDate == dayAfterTomorrow)
                {
                    return l.HasExam || l.HasTask;
                }

                return false;
            }

            return allLessons
                .Where(IsIncluded)
                .OrderBy(GetDashboardLessonPriority)
                .ThenBy(l => l.Start)
                .ThenBy(l => l.End)
                .ToList();
        }

        /// <summary>
        /// Formatuje listę prowadzących do pojedynczej linii na karcie zajęć
        /// (0 prowadzących → pusty ciąg, 1 → pełne nazwisko, &gt;1 → pierwszy prowadzący z „...”).
        /// </summary>
        /// <param name="lecturers">Lista sformatowanych nazwisk prowadzących.</param>
        /// <returns>Pojedynczy ciąg do wyświetlenia na karcie lub pusty ciąg znaków.</returns>
        public static string FormatPrimaryLecturerForCard(IReadOnlyList<string>? lecturers)
        {
            if (lecturers == null || lecturers.Count == 0) return string.Empty;

            var valid = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in lecturers)
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                var trimmed = entry.Trim();
                if (trimmed.Equals("Brak danych", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Equals("No data", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (seen.Add(trimmed))
                {
                    valid.Add(trimmed);
                }
            }

            if (valid.Count == 0) return string.Empty;
            if (valid.Count == 1) return valid[0];

            return valid[0].EndsWith("...", StringComparison.Ordinal)
                ? valid[0]
                : $"{valid[0]}...";
        }

        /// <summary>
        /// Formatuje prowadzących przypisanych do zajęć do pojedynczej linii na karcie zajęć.
        /// </summary>
        /// <param name="lesson">Obiekt zajęć.</param>
        /// <returns>Pojedynczy ciąg z pierwszym prowadzącym (i „...” przy większej liczbie) lub pusty ciąg.</returns>
        public static string FormatPrimaryLecturerForCard(Lesson? lesson)
        {
            return FormatPrimaryLecturerForCard(GetLessonLecturers(lesson));
        }

        /// <summary>
        /// Sprawdza, czy we wskazanym dniu kalendarzowym istnieje co najmniej jedno aktualnie widoczne zajęcie lub wydarzenie.
        /// </summary>
        /// <param name="lessons">Kolekcja zajęć i wydarzeń w tygodniu.</param>
        /// <param name="date">Docelowy dzień kalendarzowy.</param>
        /// <param name="showModified">Czy uwzględniać zmodyfikowane terminy (Zmiany vs pierwotny USOS).</param>
        /// <returns><c>true</c>, jeśli w danym dniu widnieje co najmniej jedno zajęcie; w przeciwnym razie <c>false</c>.</returns>
        public static bool HasVisibleLessonOnDate(IEnumerable<Lesson>? lessons, DateTime date, bool showModified = true)
        {
            if (lessons == null) return false;

            var targetDate = date.Date;
            foreach (var lesson in lessons)
            {
                if (lesson == null) continue;

                var effStart = showModified
                    ? lesson.Start
                    : (lesson.OriginalStart != default ? lesson.OriginalStart : lesson.Start);
                var effEnd = showModified
                    ? lesson.End
                    : (lesson.OriginalEnd != default ? lesson.OriginalEnd : lesson.End);

                if (effStart == default || effEnd <= effStart) continue;
                if (effStart.Date <= targetDate && effEnd.Date >= targetDate)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Określa, czy wskazany dzień weekendowy (sobota/niedziela) ma być widoczny jako aktywny (posiada widoczne zajęcia).
        /// </summary>
        /// <param name="lessons">Kolekcja zajęć i wydarzeń.</param>
        /// <param name="date">Data sprawdzanego dnia.</param>
        /// <param name="showModified">Czy uwzględniać zmodyfikowane terminy.</param>
        /// <returns><c>true</c> wyłącznie dla soboty lub niedzieli posiadającej co najmniej jedno widoczne zajęcie.</returns>
        public static bool IsWeekendDayActive(IEnumerable<Lesson>? lessons, DateTime date, bool showModified = true)
        {
            if (date.DayOfWeek != DayOfWeek.Saturday && date.DayOfWeek != DayOfWeek.Sunday)
            {
                return false;
            }

            return HasVisibleLessonOnDate(lessons, date, showModified);
        }

        /// <summary>
        /// Określa, czy kolumna dnia w widoku kalendarza powinna być zwinięta do wąskiego paska weekendowego (pusta sobota lub niedziela).
        /// </summary>
        /// <param name="lessons">Kolekcja zajęć i wydarzeń.</param>
        /// <param name="date">Data sprawdzanej kolumny kalendarza.</param>
        /// <param name="showModified">Czy uwzględniać zmodyfikowane terminy.</param>
        /// <returns><c>true</c> wyłącznie dla pustej soboty lub pustej niedzieli.</returns>
        public static bool ShouldCollapseCalendarDay(IEnumerable<Lesson>? lessons, DateTime date, bool showModified = true)
        {
            if (date.DayOfWeek != DayOfWeek.Saturday && date.DayOfWeek != DayOfWeek.Sunday)
            {
                return false;
            }

            return !IsWeekendDayActive(lessons, date, showModified);
        }

        /// <summary>
        /// Zwraca listę indeksów dni tygodnia (0 = Pon .. 6 = Nie) widocznych w pasku wyboru dni oraz w widokach Lista i Siatka.
        /// Dni robocze (0–4) są zawsze widoczne, natomiast sobota (5) i niedziela (6) pojawiają się wyłącznie, gdy mają widoczne zajęcia.
        /// </summary>
        /// <param name="lessons">Kolekcja zajęć i wydarzeń w tygodniu.</param>
        /// <param name="weekStart">Poniedziałek analizowanego tygodnia.</param>
        /// <param name="showModified">Czy uwzględniać zmodyfikowane terminy.</param>
        /// <returns>Posortowana lista widocznych indeksów dni tygodnia.</returns>
        public static List<int> GetVisibleWeekDayIndices(IEnumerable<Lesson>? lessons, DateTime weekStart, bool showModified = true)
        {
            var indices = new List<int>(7) { 0, 1, 2, 3, 4 };
            var monday = weekStart.Date;

            if (HasVisibleLessonOnDate(lessons, monday.AddDays(5), showModified))
            {
                indices.Add(5);
            }

            if (HasVisibleLessonOnDate(lessons, monday.AddDays(6), showModified))
            {
                indices.Add(6);
            }

            return indices;
        }

        /// <summary>
        /// Weryfikuje aktywnie wybrany dzień po przeliczeniu tygodnia (np. po usunięciu wydarzenia w weekend).
        /// Jeśli wybranego dnia nie ma już wśród widocznych dni, przełącza na najbliższy dzień z zajęciami lub <c>null</c> („Wsz”).
        /// </summary>
        /// <param name="currentSelectedDayIndex">Aktualnie wybrany indeks dnia (0–6) lub <c>null</c>.</param>
        /// <param name="visibleDayIndices">Aktualnie widoczne indeksy dni tygodnia.</param>
        /// <param name="lessons">Kolekcja zajęć i wydarzeń w tygodniu.</param>
        /// <param name="weekStart">Poniedziałek analizowanego tygodnia.</param>
        /// <param name="showModified">Czy uwzględniać zmodyfikowane terminy.</param>
        /// <returns>Poprawny indeks dnia lub <c>null</c> dla widoku całego tygodnia.</returns>
        public static int? ResolveSelectedDayIndex(
            int? currentSelectedDayIndex,
            IReadOnlyList<int>? visibleDayIndices,
            IEnumerable<Lesson>? lessons,
            DateTime weekStart,
            bool showModified = true)
        {
            if (!currentSelectedDayIndex.HasValue || visibleDayIndices == null || visibleDayIndices.Count == 0)
            {
                return null;
            }

            if (visibleDayIndices.Contains(currentSelectedDayIndex.Value))
            {
                return currentSelectedDayIndex.Value;
            }

            var monday = weekStart.Date;
            var daysWithLessons = visibleDayIndices
                .Where(idx => HasVisibleLessonOnDate(lessons, monday.AddDays(idx), showModified))
                .ToList();

            if (daysWithLessons.Count == 0)
            {
                return null;
            }

            return daysWithLessons
                .OrderBy(idx => Math.Abs(idx - currentSelectedDayIndex.Value))
                .ThenByDescending(idx => idx)
                .First();
        }

        /// <summary>
        /// Konwertuje dowolny 32-bitowy skrót ze znakiem na dodatni identyfikator [1..int.MaxValue]
        /// bez ryzyka <see cref="OverflowException"/> dla <see cref="int.MinValue"/>.
        /// </summary>
        public static int ToPositiveEventId(int rawSignedHash)
        {
            int positive = rawSignedHash & 0x7FFFFFFF;
            return positive == 0 ? 1 : positive;
        }

        /// <summary>
        /// Wylicza stabilny, deterministyczny dodatni identyfikator zdarzenia na podstawie UID.
        /// Jeśli UID zawiera poprawną dodatnią liczbę po podanym prefiksie (np. "STAR_123" / "USER_45"),
        /// zwraca tę liczbę; w przeciwnym razie wylicza deterministyczny skrót SHA-256 (niezależny od procesu).
        /// </summary>
        public static int ComputeDeterministicEventId(string? uid, string? prefix = null)
        {
            if (string.IsNullOrWhiteSpace(uid)) return 1;

            var trimmed = uid.Trim();
            if (!string.IsNullOrEmpty(prefix)
                && trimmed.StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(trimmed.Substring(prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                && parsed > 0)
            {
                return parsed;
            }

            var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
            int raw = (hashBytes[0] << 24) | (hashBytes[1] << 16) | (hashBytes[2] << 8) | hashBytes[3];
            return ToPositiveEventId(raw);
        }

        /// <summary>
        /// Bezpiecznie uzgadnia lokalną listę grupowych wydarzeń własnych (<c>STAR</c>) z migawką z Firebase RTDB.
        /// Gdy <paramref name="cloudGroupEvents"/> ma wartość <c>null</c> (błąd sieci), zwraca <c>false</c>
        /// bez naruszania lokalnych wydarzeń.
        /// </summary>
        public static bool ReconcileGroupCustomEvents(List<Lesson>? customEvents, IReadOnlyList<FirebaseEvent>? cloudGroupEvents)
        {
            if (customEvents == null || cloudGroupEvents == null) return false;

            bool changed = false;
            var validEvents = cloudGroupEvents.Where(g => g != null).ToList();
            var activeGroupUids = new HashSet<string>(
                validEvents.Where(g => !string.IsNullOrEmpty(g.Uid)).Select(g => g.Uid),
                StringComparer.OrdinalIgnoreCase);

            int removedGroupCount = customEvents.RemoveAll(c =>
                (!c.IsPersonal || c.Type == "STAR") &&
                !activeGroupUids.Contains("STAR_" + c.Id) &&
                !activeGroupUids.Contains(c.Id.ToString()) &&
                !validEvents.Any(ge =>
                    (ge.Type == "STAR" || (!string.IsNullOrEmpty(ge.Uid) && ge.Uid.StartsWith("STAR_", StringComparison.Ordinal))) &&
                    ge.Title == c.Title &&
                    ge.Start == c.Start));
            if (removedGroupCount > 0) changed = true;

            foreach (var ge in validEvents)
            {
                bool isStarCustomEvent = ge.Type == "STAR" || (!string.IsNullOrEmpty(ge.Uid) && ge.Uid.StartsWith("STAR_", StringComparison.Ordinal));
                if (!isStarCustomEvent) continue;

                int parsedId = ComputeDeterministicEventId(ge.Uid, "STAR_");
                string normalizedPlace = string.IsNullOrWhiteSpace(ge.Place) ? "Brak miejsca" : ge.Place;

                var existing = customEvents.FirstOrDefault(c =>
                    (!c.IsPersonal || c.Type == "STAR") &&
                    (c.Id == parsedId || (c.Title == ge.Title && c.Start == ge.Start)));

                if (existing == null)
                {
                    customEvents.Add(new Lesson
                    {
                        Id = parsedId,
                        Title = ge.Title,
                        Type = "STAR",
                        Start = ge.Start,
                        End = ge.End,
                        Place = normalizedPlace,
                        Desc = ge.Desc,
                        Group = "ALL",
                        Person = "Starosta",
                        IsHighPriority = ge.IsHighPriority,
                        IsPersonal = false,
                        OriginalStart = ge.OriginalStart != default ? ge.OriginalStart : ge.Start,
                        OriginalEnd = ge.OriginalEnd != default ? ge.OriginalEnd : ge.End,
                        OriginalPlace = ge.Place
                    });
                    changed = true;
                }
                else if (existing.Start != ge.Start ||
                         existing.End != ge.End ||
                         existing.Place != normalizedPlace ||
                         existing.Desc != ge.Desc ||
                         existing.IsHighPriority != ge.IsHighPriority)
                {
                    existing.Start = ge.Start;
                    existing.End = ge.End;
                    existing.Place = normalizedPlace;
                    existing.Desc = ge.Desc;
                    existing.IsHighPriority = ge.IsHighPriority;
                    changed = true;
                }
            }

            return changed;
        }

        /// <summary>
        /// Bezpiecznie uzgadnia lokalną listę osobistych wydarzeń (<c>WŁASNE</c>) z migawką z Firebase RTDB.
        /// Gdy <paramref name="cloudPersonalEvents"/> ma wartość <c>null</c> (błąd sieci), zwraca <c>false</c>
        /// bez naruszania lokalnych wydarzeń.
        /// </summary>
        public static bool ReconcilePersonalCustomEvents(List<Lesson>? customEvents, IReadOnlyList<FirebaseEvent>? cloudPersonalEvents)
        {
            if (customEvents == null || cloudPersonalEvents == null) return false;

            bool changed = false;
            var validEvents = cloudPersonalEvents.Where(p => p != null).ToList();
            var activePersonalUids = new HashSet<string>(
                validEvents.Where(p => !string.IsNullOrEmpty(p.Uid)).Select(p => p.Uid),
                StringComparer.OrdinalIgnoreCase);

            int removedPersonalCount = customEvents.RemoveAll(c =>
                c.IsPersonal &&
                !activePersonalUids.Contains("USER_" + c.Id) &&
                !activePersonalUids.Contains(c.Id.ToString()) &&
                !validEvents.Any(pe => pe.Title == c.Title && pe.Start == c.Start));
            if (removedPersonalCount > 0) changed = true;

            foreach (var pe in validEvents)
            {
                int parsedId = ComputeDeterministicEventId(pe.Uid, "USER_");
                string normalizedPlace = string.IsNullOrWhiteSpace(pe.Place) ? "Brak miejsca" : pe.Place;

                var existing = customEvents.FirstOrDefault(c =>
                    c.IsPersonal &&
                    (c.Id == parsedId || (c.Title == pe.Title && c.Start == pe.Start)));

                if (existing == null)
                {
                    customEvents.Add(new Lesson
                    {
                        Id = parsedId,
                        Title = pe.Title,
                        Type = "WŁASNE",
                        Start = pe.Start,
                        End = pe.End,
                        Place = normalizedPlace,
                        Desc = pe.Desc,
                        Group = "JA",
                        Person = "Ja",
                        IsHighPriority = pe.IsHighPriority,
                        IsPersonal = true,
                        OriginalStart = pe.OriginalStart != default ? pe.OriginalStart : pe.Start,
                        OriginalEnd = pe.OriginalEnd != default ? pe.OriginalEnd : pe.End,
                        OriginalPlace = pe.Place
                    });
                    changed = true;
                }
                else if (existing.Start != pe.Start ||
                         existing.End != pe.End ||
                         existing.Place != normalizedPlace ||
                         existing.Desc != pe.Desc ||
                         existing.IsHighPriority != pe.IsHighPriority)
                {
                    existing.Start = pe.Start;
                    existing.End = pe.End;
                    existing.Place = normalizedPlace;
                    existing.Desc = pe.Desc;
                    existing.IsHighPriority = pe.IsHighPriority;
                    changed = true;
                }
            }

            return changed;
        }

        /// <summary>
        /// Bezpiecznie parsuje znaczniki czasu zajęć z USOS API (<c>start_time</c>, <c>end_time</c>)
        /// w kulturze niezmienniczej (<see cref="CultureInfo.InvariantCulture"/>).
        /// Zwraca <c>false</c> dla brakujących lub uszkodzonych dat, aby pominąć wadliwy rekord bez przerywania importu.
        /// </summary>
        public static bool TryParseUsosLessonTimeRange(
            string? startTimeStr,
            string? endTimeStr,
            out DateTime start,
            out DateTime end)
        {
            start = default;
            end = default;

            if (string.IsNullOrWhiteSpace(startTimeStr))
            {
                return false;
            }

            if (!DateTime.TryParse(startTimeStr.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out start))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(endTimeStr))
            {
                end = start.AddMinutes(90);
                return true;
            }

            if (!DateTime.TryParse(endTimeStr.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out end))
            {
                return false;
            }

            return end > start;
        }
    }
}
