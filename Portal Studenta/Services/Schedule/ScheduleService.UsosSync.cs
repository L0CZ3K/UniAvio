using System.Globalization;
using Portal_Studenta.Models;
using System.Text.Json;
using Microsoft.Maui.Storage;

namespace Portal_Studenta.Services
{
    public partial class ScheduleService
    {
        private string GetShortBuildingName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";

            var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Wydział Automatyki, Elektroniki i Informatyki", "AEiI" },
                { "Wydział Architektury", "WA" },
                { "Wydział Budownictwa", "WB" },
                { "Wydział Chemiczny", "WCh" },
                { "Wydział Elektryczny", "WE" },
                { "Wydział Górnictwa, Inżynierii Bezpieczeństwa i Automatyki Przemysłowej", "WGiBiAP" },
                { "Wydział Inżynierii Biomedycznej", "WIB" },
                { "Wydział Inżynierii Środowiska i Energetyki", "IŚiE" },
                { "Wydział Inżynierii Materiałowej", "WIM" },
                { "Wydział Matematyki Stosowanej", "MS" },
                { "Wydział Mechaniczny Technologiczny", "MT" },
                { "Wydział Organizacji i Zarządzania", "WOiZ" },
                { "Wydział Transportu i Inżynierii Lotniczej", "WTiIL" },
                { "Wydział Transportu", "WT" },
                { "Instytut Fizyki", "IF" },
                { "Studium Języków Obcych", "SJO" },
                { "Ośrodek Sportu", "OS" },
                { "Centrum Edukacyjno-Kongresowe", "CEK" },
                { "Centrum Nowych Technologii", "CNT" }
            };

            foreach (var kw in replacements)
            {
                if (name.Contains(kw.Key, StringComparison.OrdinalIgnoreCase))
                    return kw.Value;
            }

            var words = name.Split(new[] { ' ', ',', '-', '.' }, StringSplitOptions.RemoveEmptyEntries);
            string acronym = "";
            foreach (var w in words)
            {
                if (w.Length > 0 && char.IsUpper(w[0]))
                {
                    if (w.Equals("Wydział", StringComparison.OrdinalIgnoreCase)) continue;
                    if (w.Equals("Instytut", StringComparison.OrdinalIgnoreCase)) continue;
                    acronym += w[0];
                }
                else if (w.ToLower() == "i")
                {
                    acronym += "i";
                }
            }

            return acronym.Length > 1 ? acronym : name;
        }

        public async Task<string?> FetchAndSyncTermFromUsosAsync(UsosApiService apiService, CancellationToken cancellationToken = default)
        {
            try
            {
                var termsArr = await apiService.GetAsync<JsonElement>("services/terms/terms_index", cancellationToken: cancellationToken);
                if (termsArr.ValueKind == JsonValueKind.Array)
                {
                    var now = DateTime.Today;
                    JsonElement? matchingTerm = null;
                    DateTime latestStart = DateTime.MinValue;

                    foreach (var term in termsArr.EnumerateArray())
                    {
                        DateTime sDate = default, eDate = default;
                        bool hasStart = term.TryGetProperty("start_date", out var sDateProp)
                            && sDateProp.ValueKind == JsonValueKind.String
                            && DateTime.TryParse(sDateProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out sDate);
                        bool hasEnd = term.TryGetProperty("end_date", out var eDateProp)
                            && eDateProp.ValueKind == JsonValueKind.String
                            && DateTime.TryParse(eDateProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out eDate);

                        if (hasStart && hasEnd)
                        {
                            if (now >= sDate && now <= eDate)
                            {
                                matchingTerm = term;
                                break;
                            }
                            else if (sDate <= now && sDate > latestStart)
                            {
                                latestStart = sDate;
                                matchingTerm = term;
                            }
                        }
                    }

                    if (matchingTerm.HasValue)
                    {
                        var termId = matchingTerm.Value.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? "" : "";
                        var startDateStr = matchingTerm.Value.TryGetProperty("start_date", out var sProp) ? sProp.GetString() ?? "" : "";
                        string termName = termId;
                        if (matchingTerm.Value.TryGetProperty("name", out var nameProp) && nameProp.TryGetProperty("pl", out var plName))
                        {
                            termName = plName.GetString() ?? termId;
                        }

                        if (_appState != null)
                        {
                            _appState.AcademicTermName = termName;
                            _appState.AcademicTermStart = startDateStr;
                        }

                        return $"{termName} ({startDateStr})";
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ScheduleService] FetchAndSyncTermFromUsosAsync error: {ex.Message}");
            }
            return null;
        }

        public async Task LoadDataFromUsosAsync(UsosApiService apiService, DateTime start, int days, bool godMode = false, CancellationToken cancellationToken = default)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                LastUsosErrorMessage = null;
                HasUsosAuthError = false;

                // W tle synchronizujemy dane semestru i parzystości tygodni
                _ = Task.Run(async () => { try { await FetchAndSyncTermFromUsosAsync(apiService, cancellationToken); } catch {} });

                var courseToStudentUnits = CollectKnownStudentCourseUnits();
                var allEventsJson = await FetchRawScheduleChunksAsync(apiService, start, days, godMode, courseToStudentUnits, cancellationToken);
                var lecturersDict = await ResolveLecturersAsync(apiService, allEventsJson, cancellationToken);
                var newLessons = ParseLessonsFromJson(allEventsJson, lecturersDict, start, days, godMode, courseToStudentUnits);

                // Synchronizacja modyfikacji i wydarzeń z chmury (grupy oraz osobistych użytkownika)
                await SyncCloudEventsAsync(cancellationToken);

                if (godMode)
                {
                    ApplyGodModeSchedule(newLessons);
                }
                else
                {
                    MergePersonalScheduleCache(newLessons, start, days);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (UnauthorizedAccessException authEx)
            {
                HasUsosAuthError = true;
                LastUsosErrorMessage = authEx.Message;
                Console.WriteLine($"[ScheduleService] Błąd autoryzacji USOS: {FirebaseSecurityHelper.FormatSafeError(authEx)}");
                if (!HasLoadedLessons())
                {
                    LoadCacheFromDisk();
                }
                IsLoaded = true;
                OnScheduleLoaded?.Invoke();
                throw;
            }
            catch (Exception ex)
            {
                LastUsosErrorMessage = ScheduleLogic.FormatUsosErrorMessage(ex.Message, "pl");
                Console.WriteLine($"[ScheduleService] Błąd pobierania harmonogramu: {FirebaseSecurityHelper.FormatSafeError(ex)}");
                // Nie czyścimy cache! Jeśli cokolwiek mamy, trzymamy to offline
                if (!HasLoadedLessons())
                {
                    LoadCacheFromDisk();
                }
                IsLoaded = true;
                OnScheduleLoaded?.Invoke();
                throw;
            }
        }

        private Dictionary<string, HashSet<string>> CollectKnownStudentCourseUnits()
        {
            var courseToStudentUnits = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            // Zbieramy znane jednostki kursów z już załadowanego planu osobistego studenta
            lock (_collectionsLock)
            {
                foreach (var l in _lessons)
                {
                    if (!string.IsNullOrEmpty(l.CourseId) && !string.IsNullOrEmpty(l.CourseUnitId))
                    {
                        if (!courseToStudentUnits.ContainsKey(l.CourseId))
                            courseToStudentUnits[l.CourseId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        courseToStudentUnits[l.CourseId].Add(l.CourseUnitId);
                    }
                }
            }

            return courseToStudentUnits;
        }

        private async Task<List<JsonElement>> FetchRawScheduleChunksAsync(
            UsosApiService apiService,
            DateTime start,
            int days,
            bool godMode,
            Dictionary<string, HashSet<string>> courseToStudentUnits,
            CancellationToken cancellationToken)
        {
            return godMode
                ? await FetchGodModeTimetableChunksAsync(apiService, start, days, courseToStudentUnits, cancellationToken)
                : await FetchStudentTimetableChunksAsync(apiService, start, days, cancellationToken);
        }

        private async Task<List<JsonElement>> FetchStudentTimetableChunksAsync(
            UsosApiService apiService,
            DateTime start,
            int days,
            CancellationToken cancellationToken)
        {
            var allEventsJson = new List<JsonElement>();
            int remainingDays = days;
            var currentStart = start;

            while (remainingDays > 0)
            {
                int chunkDays = Math.Min(7, remainingDays);
                // unit_id to prawidłowa nazwa pola w specyfikacji Activity USOS API (course_unit_id wywołuje 500 na serwerze USOS)
                var url = $"services/tt/student?start={currentStart:yyyy-MM-dd}&days={chunkDays}&fields=type|start_time|end_time|course_id|course_name|classtype_name|room_number|lecturer_ids|building_name|group_number|unit_id";
                JsonElement jsonArr;
                try
                {
                    jsonArr = await apiService.GetAsync<JsonElement>(url, cancellationToken: cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !ex.Message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
                {
                    // Awaryjny fallback: w razie gdyby konkretna instalacja USOS danej uczelni nie obsługiwała unit_id, odpytujemy o pola kanoniczne
                    var fallbackUrl = $"services/tt/student?start={currentStart:yyyy-MM-dd}&days={chunkDays}&fields=type|start_time|end_time|course_id|course_name|classtype_name|room_number|lecturer_ids|building_name|group_number";
                    jsonArr = await apiService.GetAsync<JsonElement>(fallbackUrl, cancellationToken: cancellationToken);
                }

                if (jsonArr.ValueKind == JsonValueKind.Array)
                {
                    allEventsJson.AddRange(jsonArr.EnumerateArray());
                }
                remainingDays -= chunkDays;
                currentStart = currentStart.AddDays(chunkDays);
            }

            return allEventsJson;
        }

        private async Task<List<JsonElement>> FetchGodModeTimetableChunksAsync(
            UsosApiService apiService,
            DateTime start,
            int days,
            Dictionary<string, HashSet<string>> courseToStudentUnits,
            CancellationToken cancellationToken)
        {
            var allEventsJson = new List<JsonElement>();
            // W God Mode pobieramy edycje kursów studenta (services/courses/user nie posiada pola course_units)
            var coursesUrl = "services/courses/user?fields=course_editions[course_id|term_id]";
            var coursesObj = await apiService.GetAsync<JsonElement>(coursesUrl, cancellationToken: cancellationToken);
            if (coursesObj.ValueKind != JsonValueKind.Object) return allEventsJson;

            // Opcjonalnie próbujemy uzupełnić jednostki grup studenta z services/groups/user
            try
            {
                var groupsObj = await apiService.GetAsync<JsonElement>("services/groups/user", cancellationToken: cancellationToken);
                if (groupsObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var termProp in groupsObj.EnumerateObject())
                    {
                        if (termProp.Value.ValueKind != JsonValueKind.Array) continue;
                        foreach (var grp in termProp.Value.EnumerateArray())
                        {
                            var uId = grp.TryGetProperty("course_unit_id", out var uidProp) ? uidProp.ToString() : null;
                            var cId = grp.TryGetProperty("course_id", out var cidProp) ? cidProp.GetString() : null;
                            if (!string.IsNullOrEmpty(uId) && !string.IsNullOrEmpty(cId))
                            {
                                if (!courseToStudentUnits.ContainsKey(cId))
                                    courseToStudentUnits[cId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                courseToStudentUnits[cId].Add(uId);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // services/groups/user jest opcjonalne – ignorujemy błąd w razie braku wsparcia na danej instalacji USOS
            }

            if (!coursesObj.TryGetProperty("course_editions", out var editionsDict)) return allEventsJson;

            var courseEventUrls = new List<string>();
            var allTermNames = editionsDict.EnumerateObject().Select(p => p.Name).ToList();
            // Filtrujemy do maksymalnie 2 najnowszych semestrów (np. 2025Z, 2024L), aby nie odpytywać archiwalnych lat
            var recentTerms = allTermNames.OrderByDescending(x => x).Take(2).ToHashSet();
            var relevantEditions = editionsDict.EnumerateObject().Where(p => recentTerms.Contains(p.Name)).ToList();

            foreach (var termProp in relevantEditions)
            {
                var termId = termProp.Name;
                foreach (var course in termProp.Value.EnumerateArray())
                {
                    var courseId = course.TryGetProperty("course_id", out var cid) ? cid.GetString() : null;
                    if (string.IsNullOrEmpty(courseId)) continue;

                    int remainingDays = days;
                    var currentStart = start;
                    while (remainingDays > 0)
                    {
                        int chunkDays = Math.Min(7, remainingDays);
                        var courseEventsUrl = $"services/tt/course_edition?course_id={Uri.EscapeDataString(courseId)}&term_id={Uri.EscapeDataString(termId)}&start={currentStart:yyyy-MM-dd}&days={chunkDays}&fields=type|start_time|end_time|course_id|course_name|classtype_name|room_number|lecturer_ids|building_name|group_number|unit_id";
                        courseEventUrls.Add(courseEventsUrl);
                        remainingDays -= chunkDays;
                        currentStart = currentStart.AddDays(chunkDays);
                    }
                }
            }

            using var throttle = new SemaphoreSlim(5, 5);
            var results = await Task.WhenAll(courseEventUrls.Select(async courseEventsUrl =>
            {
                await throttle.WaitAsync(cancellationToken);
                try
                {
                    return await apiService.GetAsync<JsonElement>(courseEventsUrl, cancellationToken: cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    return default;
                }
                finally
                {
                    throttle.Release();
                }
            }));

            foreach (var evArr in results)
            {
                if (evArr.ValueKind == JsonValueKind.Array)
                {
                    allEventsJson.AddRange(evArr.EnumerateArray());
                }
            }

            return allEventsJson;
        }

        private async Task<Dictionary<string, string>> ResolveLecturersAsync(
            UsosApiService apiService,
            IReadOnlyList<JsonElement> allEventsJson,
            CancellationToken cancellationToken)
        {
            var lecturerIdsToFetch = new HashSet<string>();
            foreach (var ev in allEventsJson)
            {
                if (!ev.TryGetProperty("lecturer_ids", out var lecArray) || lecArray.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var lecId in lecArray.EnumerateArray())
                {
                    string idStr = lecId.ValueKind == JsonValueKind.Number
                        ? lecId.GetRawText().Trim()
                        : (lecId.ValueKind == JsonValueKind.String ? (lecId.GetString() ?? string.Empty).Trim() : string.Empty);

                    if (!string.IsNullOrEmpty(idStr))
                    {
                        lecturerIdsToFetch.Add(idStr);
                    }
                }
            }

            var lecturersDict = new Dictionary<string, string>();
            var unknownLecIds = lecturerIdsToFetch.Where(id => !string.IsNullOrEmpty(id) && !_lecturersCache.ContainsKey(id)).ToList();
            if (unknownLecIds.Any())
            {
                foreach (var idBatch in unknownLecIds.Chunk(50))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var joinedIds = string.Join("|", idBatch);
                    if (string.IsNullOrEmpty(joinedIds)) continue;

                    try
                    {
                        var lecUrl = $"services/users/users?user_ids={joinedIds}&fields=id|first_name|last_name|titles";
                        JsonElement lecObj;
                        try
                        {
                            lecObj = await apiService.GetAsync<JsonElement>(lecUrl, cancellationToken: cancellationToken);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException && !ex.Message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
                        {
                            var fallbackLecUrl = $"services/users/users?user_ids={joinedIds}&fields=id|first_name|last_name";
                            lecObj = await apiService.GetAsync<JsonElement>(fallbackLecUrl, cancellationToken: cancellationToken);
                        }

                        var parsedLecturers = ScheduleLogic.ParseUsosLecturersResponse(lecObj);
                        foreach (var kvp in parsedLecturers)
                        {
                            _lecturersCache[kvp.Key] = kvp.Value;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[ScheduleService] Błąd pobierania wykładowców: {ex.Message}");
                    }
                }
            }

            foreach (var lecId in lecturerIdsToFetch)
            {
                if (_lecturersCache.TryGetValue(lecId, out var name))
                {
                    lecturersDict[lecId] = name;
                }
            }

            return lecturersDict;
        }

        private List<Lesson> ParseLessonsFromJson(
            IReadOnlyList<JsonElement> allEventsJson,
            Dictionary<string, string> lecturersDict,
            DateTime start,
            int days,
            bool godMode,
            Dictionary<string, HashSet<string>> courseToStudentUnits)
        {
            var newLessons = new List<Lesson>();
            int idCounter = 1;

            foreach (var ev in allEventsJson)
            {
                var startTimeStr = ev.TryGetProperty("start_time", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
                var endTimeStr = ev.TryGetProperty("end_time", out var et) && et.ValueKind == JsonValueKind.String ? et.GetString() : null;

                if (!ScheduleLogic.TryParseUsosLessonTimeRange(startTimeStr, endTimeStr, out var dtStart, out var dtEnd))
                {
                    Console.WriteLine("[ScheduleService] Pominięto uszkodzony wpis planu USOS (nieprawidłowa data/godzina).");
                    continue;
                }

                if (godMode)
                {
                    if (dtStart < start || dtStart > start.AddDays(days))
                        continue;

                    // Weryfikacja czy zajęcia należą do kierunku studenta (np. WF ma 200 grup z czego dla danego kierunku jest tylko kilka grup powiązanych z jednostką studenta)
                    string? evCourseId = ev.TryGetProperty("course_id", out var cProp) ? cProp.GetString() : null;
                    string? evUnitId = ev.TryGetProperty("unit_id", out var uProp) ? uProp.ToString() : (ev.TryGetProperty("course_unit_id", out var legacyUProp) ? legacyUProp.ToString() : null);

                    if (!ScheduleLogic.IsUnitAllowedForCohort(evCourseId, evUnitId, courseToStudentUnits))
                    {
                        // Pomijamy grupy z innych wydziałów / jednostek
                        continue;
                    }
                }

                string title = "Zajęcia";
                if (ev.TryGetProperty("course_name", out var cn))
                {
                    title = cn.TryGetProperty("pl", out var plCn) ? plCn.GetString() ?? title :
                           (cn.TryGetProperty("en", out var enCn) ? enCn.GetString() ?? title : title);
                }

                string type = "INNE";
                if (ev.TryGetProperty("classtype_name", out var ct))
                {
                    type = ct.TryGetProperty("pl", out var plCt) ? plCt.GetString() ?? type : type;
                }
                type = ScheduleLogic.ParseClassType(type);

                string room = ev.TryGetProperty("room_number", out var rm) && rm.ValueKind == JsonValueKind.String ? (rm.GetString() ?? "Brak sali") : "Brak sali";
                if (ev.TryGetProperty("building_name", out var bn) && bn.ValueKind == JsonValueKind.Object)
                {
                    string bname = GetShortBuildingName(bn.TryGetProperty("pl", out var plBn) ? plBn.GetString() ?? "" : "");
                    if (!string.IsNullOrEmpty(bname) && !room.Contains(bname, StringComparison.OrdinalIgnoreCase))
                    {
                        room += $" ({bname})";
                    }
                }

                var lecturers = ExtractLecturersForEvent(ev, lecturersDict);
                string person = ScheduleLogic.FormatLecturersSummary(lecturers, "Brak danych");

                string group = "ALL";
                if (ev.TryGetProperty("group_number", out var grp))
                {
                    if (grp.ValueKind == JsonValueKind.Number) group = grp.GetInt32().ToString();
                    else if (grp.ValueKind == JsonValueKind.String)
                    {
                        var gStr = grp.GetString();
                        if (!string.IsNullOrEmpty(gStr)) group = gStr;
                    }
                }

                string finalCourseId = ev.TryGetProperty("course_id", out var finalCid) ? finalCid.GetString() ?? "" : "";
                string finalUnitId = ev.TryGetProperty("unit_id", out var finalUid) ? finalUid.ToString() : (ev.TryGetProperty("course_unit_id", out var legacyUid) ? legacyUid.ToString() : "");

                newLessons.Add(new Lesson
                {
                    Id = idCounter++,
                    Title = title,
                    Type = type,
                    Start = dtStart,
                    End = dtEnd,
                    Place = room,
                    Person = person,
                    Lecturers = lecturers,
                    Group = group,
                    OriginalStart = dtStart,
                    OriginalEnd = dtEnd,
                    OriginalPlace = room,
                    Desc = "",
                    CourseId = finalCourseId,
                    CourseUnitId = finalUnitId
                });
            }

            return newLessons;
        }

        private static List<string> ExtractLecturersForEvent(JsonElement ev, Dictionary<string, string> lecturersDict)
        {
            var lecturers = new List<string>();
            var seenLecturers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!ev.TryGetProperty("lecturer_ids", out var lecArray) || lecArray.ValueKind != JsonValueKind.Array)
            {
                return lecturers;
            }

            foreach (var lecId in lecArray.EnumerateArray())
            {
                var id = lecId.ValueKind == JsonValueKind.String
                    ? (lecId.GetString() ?? string.Empty).Trim()
                    : (lecId.ValueKind == JsonValueKind.Number ? lecId.GetRawText().Trim() : lecId.ToString().Trim());
                if (!string.IsNullOrEmpty(id) && lecturersDict.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name))
                {
                    var trimmedName = name.Trim();
                    if (seenLecturers.Add(trimmedName))
                    {
                        lecturers.Add(trimmedName);
                    }
                }
            }

            return lecturers;
        }

        private void ApplyGodModeSchedule(List<Lesson> newLessons)
        {
            // God Mode zapisujemy w ODDZIELNEJ liście - NIGDY nie skażamy planu osobistego ani cache dyskowego!
            lock (_collectionsLock)
            {
                ApplyModifications(newLessons);
                _godModeLessons = newLessons.OrderBy(l => l.Start).ToList();
                _lastGodModeFetchTime = DateTime.UtcNow;
                IsLoaded = true;
            }
            OnScheduleLoaded?.Invoke();
        }

        private void MergePersonalScheduleCache(List<Lesson> newLessons, DateTime start, int days)
        {
            // Scalanie z istniejącym cache dla planu osobistego:
            // Zastępujemy lekcje w pobranym przedziale dat, zachowujemy resztę tygodni
            var windowEnd = start.AddDays(days);
            bool replaceWholeCacheForTitles = _requiresTitleCacheRefresh;
            lock (_collectionsLock)
            {
                var existingOutsideWindow = replaceWholeCacheForTitles
                    ? new List<Lesson>()
                    : _lessons.Where(l => l.Start < start || l.Start >= windowEnd).ToList();
                var merged = existingOutsideWindow.Concat(newLessons).OrderBy(l => l.Start).ToList();

                int assignedId = 1;
                foreach (var l in merged) l.Id = assignedId++;

                ApplyModifications(merged);

                _lessons = merged;
                IsLoaded = true;
                LastUsosFetchTime = DateTime.UtcNow;
                _requiresTitleCacheRefresh = false;
            }
            Preferences.Default.Set("schedule_cache_version", CurrentScheduleCacheVersion);
            SaveCacheToDisk();
            TriggerReminderSyncInBackground();
            OnScheduleLoaded?.Invoke();
        }

        private bool HasLoadedLessons()
        {
            lock (_collectionsLock)
            {
                return _lessons.Count > 0;
            }
        }

        public async Task EnsureDataLoadedAsync(UsosApiService apiService, DateTime start, int days, bool force = false, bool godMode = false, CancellationToken cancellationToken = default)
        {
            if (IsDisposed) return;
            cancellationToken.ThrowIfCancellationRequested();

            if (!HasLoadedLessons())
            {
                LoadCacheFromDisk();
            }

            if (godMode)
            {
                if (!force && IsGodModeFresh(start, days))
                {
                    return;
                }
            }
            else
            {
                if (!force && IsCacheFresh)
                {
                    IsLoaded = true;
                    _ = Task.Run(async () =>
                    {
                        try { await SyncCloudEventsAsync(cancellationToken); }
                        catch (OperationCanceledException) { }
                        catch (Exception ex) { Console.WriteLine($"[ScheduleService] EnsureDataLoaded sync error: {ex.Message}"); }
                    });
                    return;
                }
            }

            // Bezpieczne oczekiwanie w kolejce blokady – wątki czekają na zwolnienie i weryfikują świeżość
            bool loadLockAcquired = false;
            try
            {
                await _loadLock.WaitAsync(cancellationToken);
                loadLockAcquired = true;
                if (IsDisposed) return;

                if (!force)
                {
                    if (godMode && IsGodModeFresh(start, days))
                    {
                        return;
                    }
                    if (!godMode && IsCacheFresh)
                    {
                        IsLoaded = true;
                        _ = Task.Run(async () =>
                        {
                            try { await SyncCloudEventsAsync(cancellationToken); }
                            catch (OperationCanceledException) { }
                            catch (Exception ex) { Console.WriteLine($"[ScheduleService] EnsureDataLoaded sync error: {ex.Message}"); }
                        });
                        return;
                    }
                }

                if (force)
                {
                    _lecturersCache.Clear();
                }

                await LoadDataFromUsosAsync(apiService, start, days, godMode, cancellationToken);
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                if (loadLockAcquired)
                {
                    try { _loadLock.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }
    }
}
