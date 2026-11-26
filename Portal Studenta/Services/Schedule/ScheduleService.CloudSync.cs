using Portal_Studenta.Models;
using Microsoft.Maui.Storage;

namespace Portal_Studenta.Services
{
    public partial class ScheduleService
    {
        private void EnsureKnownLessonNotificationsLoadedLocked()
        {
            if (_knownLessonNotificationsLoaded) return;
            _knownLessonNotificationsLoaded = true;

            try
            {
                var raw = Preferences.Default.Get(KnownLessonNotificationsPrefKey, string.Empty);
                if (string.IsNullOrWhiteSpace(raw)) return;

                foreach (var entry in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (_knownLessonNotificationSet.Add(entry))
                    {
                        _knownLessonNotificationOrder.Add(entry);
                    }
                }

                while (_knownLessonNotificationOrder.Count > MaxKnownLessonNotifications)
                {
                    var oldest = _knownLessonNotificationOrder[0];
                    _knownLessonNotificationOrder.RemoveAt(0);
                    _knownLessonNotificationSet.Remove(oldest);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ScheduleService] Błąd odczytu znanych powiadomień o zajęciach: {ex.Message}");
            }
        }

        private bool TryClaimLessonNotificationLocked(string key, FirebaseEvent ge, Lesson? matchedLesson)
        {
            if (_lessons.Count == 0 || matchedLesson == null) return false;

            var effectiveEnd = ge.End != default ? ge.End : matchedLesson.End;
            if (effectiveEnd <= DateTime.Now) return false;

            var safePlace = (ge.Place ?? string.Empty).Replace(";", ",");
            var signature = $"{key}|C:{ge.IsCanceled}|S:{ge.Start:yyyyMMddHHmm}|P:{safePlace}";

            EnsureKnownLessonNotificationsLoadedLocked();
            if (!_knownLessonNotificationSet.Add(signature)) return false;

            _knownLessonNotificationOrder.Add(signature);
            while (_knownLessonNotificationOrder.Count > MaxKnownLessonNotifications)
            {
                var oldest = _knownLessonNotificationOrder[0];
                _knownLessonNotificationOrder.RemoveAt(0);
                _knownLessonNotificationSet.Remove(oldest);
            }

            try
            {
                Preferences.Default.Set(KnownLessonNotificationsPrefKey, string.Join(";", _knownLessonNotificationOrder));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ScheduleService] Błąd zapisu znanych powiadomień o zajęciach: {ex.Message}");
            }

            return true;
        }

        private bool ProcessGroupEvent(FirebaseEvent ge)
        {
            if (ge == null) return false;
            bool changed = false;

            bool isStarCustomEvent = ge.Type == "STAR" || (!string.IsNullOrEmpty(ge.Uid) && ge.Uid.StartsWith("STAR_"));
            if (isStarCustomEvent)
            {
                int parsedId = 0;
                if (!string.IsNullOrEmpty(ge.Uid) && ge.Uid.StartsWith("STAR_") && int.TryParse(ge.Uid.Substring(5), out int pid))
                    parsedId = pid;
                if (parsedId == 0) parsedId = Math.Abs(ge.Uid.GetHashCode());

                var existing = CustomEvents.FirstOrDefault(c => (!c.IsPersonal || c.Type == "STAR") && (c.Id == parsedId || (c.Title == ge.Title && c.Start == ge.Start)));
                if (existing == null)
                {
                    CustomEvents.Add(new Lesson
                    {
                        Id = parsedId,
                        Title = ge.Title,
                        Type = "STAR",
                        Start = ge.Start,
                        End = ge.End,
                        Place = string.IsNullOrWhiteSpace(ge.Place) ? "Brak miejsca" : ge.Place,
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
                else
                {
                    if (existing.Start != ge.Start || existing.End != ge.End || existing.Place != ge.Place || existing.Desc != ge.Desc || existing.IsHighPriority != ge.IsHighPriority)
                    {
                        existing.Start = ge.Start;
                        existing.End = ge.End;
                        existing.Place = string.IsNullOrWhiteSpace(ge.Place) ? "Brak miejsca" : ge.Place;
                        existing.Desc = ge.Desc;
                        existing.IsHighPriority = ge.IsHighPriority;
                        changed = true;
                    }
                }
                return changed;
            }

            var baseDate = ge.OriginalStart != default ? ge.OriginalStart : ge.Start;
            var targetGrp = string.IsNullOrWhiteSpace(ge.TargetGroup) ? "ALL" : ge.TargetGroup.Trim();
            var key = ScheduleLogic.GetGroupEventLessonKey(ge.Title, ge.Type, baseDate, targetGrp);

            // Dopasowanie powiadomień WYŁĄCZNIE do osobistego planu studenta (_lessons), nigdy do _godModeLessons
            var matchedLesson = _lessons.Count > 0
                ? ScheduleLogic.FindMatchingStudentLesson(_lessons, ge.Title, ge.Type, baseDate, targetGrp)
                : null;

            if (ge.IsCanceled && matchedLesson != null)
            {
                _notificationService?.CancelClassReminder(matchedLesson);
            }

            if (!_modifications.ContainsKey(key))
            {
                var newMod = new LessonModification
                {
                    LessonKey = key,
                    Title = BuildSafeModificationTitle(ge.Title),
                    OriginalStart = baseDate,
                    IsCanceled = ge.IsCanceled,
                    CancelReason = ge.Desc,
                    ModifiedStart = ge.Start,
                    ModifiedEnd = ge.End,
                    ModifiedPlace = ge.Place,
                    HasExam = ge.IsHighPriority,
                    IsTaskOrExamGlobal = ge.IsHighPriority ? true : null,
                    IsGroupModification = true,
                    GroupCode = _appState?.GroupCode
                };
                _modifications[key] = newMod;
                changed = true;

                if (ge.IsCanceled)
                {
                    if (TryClaimLessonNotificationLocked(key, ge, matchedLesson))
                    {
                        _notificationService?.NotifyLessonCanceled(matchedLesson!, ge.Desc);
                    }
                }
                else if (!string.IsNullOrEmpty(ge.Place) && !string.IsNullOrEmpty(ge.OriginalPlace) && ge.OriginalPlace != ge.Place)
                {
                    if (TryClaimLessonNotificationLocked(key, ge, matchedLesson))
                    {
                        _notificationService?.NotifyLessonRoomChanged(matchedLesson!, ge.Place);
                    }
                }
                else if (ge.OriginalStart != default && ge.Start != default && ge.Start != ge.OriginalStart)
                {
                    if (TryClaimLessonNotificationLocked(key, ge, matchedLesson))
                    {
                        _notificationService?.NotifyLessonRescheduled(matchedLesson!, ge.Start, ge.End != default ? ge.End : matchedLesson!.End);
                    }
                }
            }
            else
            {
                var m = _modifications[key];
                m.IsGroupModification = true;
                m.GroupCode = _appState?.GroupCode;
                bool wasCanceled = m.IsCanceled;
                string? oldPlace = m.ModifiedPlace;
                DateTime? oldStart = m.ModifiedStart;

                bool priorityPromoted = ge.IsHighPriority && !m.HasExam;
                if (m.IsCanceled != ge.IsCanceled || m.CancelReason != ge.Desc || m.ModifiedStart != ge.Start || m.ModifiedEnd != ge.End || m.ModifiedPlace != ge.Place || priorityPromoted)
                {
                    m.IsCanceled = ge.IsCanceled;
                    if (!string.IsNullOrEmpty(ge.Desc)) m.CancelReason = ge.Desc;
                    m.ModifiedStart = ge.Start;
                    m.ModifiedEnd = ge.End;
                    m.ModifiedPlace = ge.Place;
                    if (priorityPromoted)
                    {
                        m.HasExam = true;
                        m.IsTaskOrExamGlobal = true;
                    }
                    changed = true;

                    if (!wasCanceled && ge.IsCanceled)
                    {
                        if (TryClaimLessonNotificationLocked(key, ge, matchedLesson))
                        {
                            _notificationService?.NotifyLessonCanceled(matchedLesson!, ge.Desc);
                        }
                    }
                    else if (!string.IsNullOrEmpty(ge.Place) && oldPlace != null && oldPlace != ge.Place)
                    {
                        if (TryClaimLessonNotificationLocked(key, ge, matchedLesson))
                        {
                            _notificationService?.NotifyLessonRoomChanged(matchedLesson!, ge.Place);
                        }
                    }
                    else if (ge.Start != default && oldStart.HasValue && oldStart.Value != ge.Start)
                    {
                        if (TryClaimLessonNotificationLocked(key, ge, matchedLesson))
                        {
                            _notificationService?.NotifyLessonRescheduled(matchedLesson!, ge.Start, ge.End != default ? ge.End : matchedLesson!.End);
                        }
                    }
                }
            }

            return changed;
        }

        public async Task SyncCloudEventsAsync()
        {
            if (_firebaseService == null) return;
            if (!IsNetworkAvailable()) return;
            if (Interlocked.CompareExchange(ref _isCloudSyncing, 1, 0) != 0) return;

            try
            {
                bool hasChanges = false;

                // 1. Synchronizacja wydarzeń i modyfikacji grupy (Starosta/Admin -> widzą wszyscy w grupie)
                if (_appState != null && !string.IsNullOrEmpty(_appState.GroupCode))
                {
                    try
                    {
                        var groupEvents = await _firebaseService.GetGroupEventsAsync(_appState.GroupCode);
                        var groupMods = await _firebaseService.TryGetGroupModificationsAsync<LessonModification>(_appState.GroupCode);

                        lock (_collectionsLock)
                        {
                            // A. Usuwanie zdarzeń grupy, które zostały usunięte w chmurze
                            var activeGroupUids = new HashSet<string>(groupEvents.Select(g => g.Uid), StringComparer.OrdinalIgnoreCase);
                            int removedGroupCount = CustomEvents.RemoveAll(c =>
                                (!c.IsPersonal || c.Type == "STAR") &&
                                !activeGroupUids.Contains("STAR_" + c.Id) &&
                                !activeGroupUids.Contains(c.Id.ToString()) &&
                                !groupEvents.Any(ge => (ge.Type == "STAR" || (ge.Uid != null && ge.Uid.StartsWith("STAR_"))) && ge.Title == c.Title && ge.Start == c.Start));
                            if (removedGroupCount > 0) hasChanges = true;

                            // B. Dodawanie / aktualizacja zdarzeń grupy
                            foreach (var ge in groupEvents)
                            {
                                if (ProcessGroupEvent(ge))
                                {
                                    hasChanges = true;
                                }
                            }

                            // C. Synchronizacja modyfikacji/kolokwiów grupy z węzła groups/{groupCode}/modifications
                            if (groupMods != null)
                            {
                                var activeGroupModsByKey = new Dictionary<string, LessonModification>(StringComparer.OrdinalIgnoreCase);
                                foreach (var gm in groupMods)
                                {
                                    if (gm == null || string.IsNullOrWhiteSpace(gm.LessonKey)) continue;
                                    var safeKey = FirebaseSecurityHelper.SanitizeKey(gm.LessonKey);
                                    gm.LessonKey = safeKey;
                                    activeGroupModsByKey[safeKey] = gm;
                                }

                                var legacyHighPriorityKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                foreach (var ge in groupEvents)
                                {
                                    if (ge == null) continue;
                                    bool isStarCustom = ge.Type == "STAR" || (!string.IsNullOrEmpty(ge.Uid) && ge.Uid.StartsWith("STAR_"));
                                    if (!isStarCustom && ge.IsHighPriority)
                                    {
                                        var bDate = ge.OriginalStart != default ? ge.OriginalStart : ge.Start;
                                        var tGrp = string.IsNullOrWhiteSpace(ge.TargetGroup) ? "ALL" : ge.TargetGroup.Trim();
                                        var legacyKey = ScheduleLogic.GetGroupEventLessonKey(ge.Title, ge.Type, bDate, tGrp);
                                        legacyHighPriorityKeys.Add(legacyKey);
                                    }
                                }

                                // Usunięcie z pamięci lokalnej grupowych kolokwiów/zadań wykasowanych w chmurze grupy
                                var ghostGlobalKeys = new List<string>();
                                foreach (var kvp in _modifications)
                                {
                                    var m = kvp.Value;
                                    if (m == null) continue;
                                    if (m.GetEffectiveIsTaskOrExamGlobal() && (m.HasExam || m.HasTask))
                                    {
                                        bool hasActiveCloudTask = activeGroupModsByKey.TryGetValue(kvp.Key, out var cloudMod)
                                                                  && (cloudMod.HasExam || cloudMod.HasTask);
                                        bool hasLegacyPriority = legacyHighPriorityKeys.Contains(kvp.Key);
                                        if (!hasActiveCloudTask && !hasLegacyPriority)
                                        {
                                            m.ClearTaskOrExam(null);
                                            if (!m.HasActiveModifications())
                                            {
                                                ghostGlobalKeys.Add(kvp.Key);
                                            }
                                            hasChanges = true;
                                        }
                                    }
                                }
                                foreach (var gk in ghostGlobalKeys)
                                {
                                    _modifications.Remove(gk);
                                }

                                // Dodanie lub scalenie aktywnych modyfikacji grupowych
                                foreach (var kvp in activeGroupModsByKey)
                                {
                                    var key = kvp.Key;
                                    var gm = kvp.Value;
                                    gm.LessonKey = key;
                                    gm.IsGroupModification = true;
                                    gm.GroupCode = _appState.GroupCode;
                                    if (!gm.IsTaskOrExamGlobal.HasValue && (gm.HasExam || gm.HasTask))
                                    {
                                        gm.IsTaskOrExamGlobal = true;
                                    }

                                    if (!_modifications.TryGetValue(key, out var existingMod))
                                    {
                                        if (gm.HasActiveModifications())
                                        {
                                            _modifications[key] = gm;
                                            hasChanges = true;
                                        }
                                    }
                                    else
                                    {
                                        existingMod.IsGroupModification = true;
                                        existingMod.GroupCode = _appState.GroupCode;
                                        if (!string.IsNullOrWhiteSpace(gm.Title))
                                        {
                                            existingMod.Title = gm.Title;
                                        }

                                        if (gm.HasNonTaskModifications())
                                        {
                                            if (gm.IsCanceled && !existingMod.IsCanceled)
                                            {
                                                existingMod.IsCanceled = true;
                                                existingMod.CancelReason = gm.CancelReason;
                                                hasChanges = true;
                                            }
                                            if (gm.ModifiedStart.HasValue && existingMod.ModifiedStart != gm.ModifiedStart)
                                            {
                                                existingMod.ModifiedStart = gm.ModifiedStart;
                                                hasChanges = true;
                                            }
                                            if (gm.ModifiedEnd.HasValue && existingMod.ModifiedEnd != gm.ModifiedEnd)
                                            {
                                                existingMod.ModifiedEnd = gm.ModifiedEnd;
                                                hasChanges = true;
                                            }
                                            if (!string.IsNullOrEmpty(gm.ModifiedPlace) && existingMod.ModifiedPlace != gm.ModifiedPlace)
                                            {
                                                existingMod.ModifiedPlace = gm.ModifiedPlace;
                                                hasChanges = true;
                                            }
                                        }

                                        if (gm.HasExam || gm.HasTask)
                                        {
                                            if (existingMod.HasExam != gm.HasExam
                                                || existingMod.HasTask != gm.HasTask
                                                || existingMod.TaskDetails != gm.TaskDetails
                                                || !existingMod.GetEffectiveIsTaskOrExamGlobal()
                                                || existingMod.TaskAuthorId != gm.TaskAuthorId)
                                            {
                                                existingMod.HasExam = gm.HasExam;
                                                existingMod.HasTask = gm.HasTask;
                                                existingMod.TaskDetails = gm.TaskDetails;
                                                existingMod.IsTaskOrExamGlobal = true;
                                                existingMod.TaskAuthorId = gm.TaskAuthorId;
                                                hasChanges = true;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[ScheduleService] Błąd pobierania zdarzeń grupy: {ex.Message}");
                    }
                }

                // 2. Synchronizacja osobistych wydarzeń i modyfikacji (Cross-Device Sync użytkownika)
                string userKey = GetCurrentUserKey();
                if (!string.IsNullOrEmpty(userKey))
                {
                    try
                    {
                        var personalEvents = await _firebaseService.GetPersonalEventsAsync(userKey);
                        var personalMods = await _firebaseService.TryGetPersonalModificationsAsync<LessonModification>(userKey);

                        lock (_collectionsLock)
                        {
                            // A. Usuwanie zdarzeń osobistych usuniętych na innym urządzeniu
                            var activePersonalUids = new HashSet<string>(personalEvents.Select(p => p.Uid), StringComparer.OrdinalIgnoreCase);
                            int removedPersonalCount = CustomEvents.RemoveAll(c =>
                                c.IsPersonal &&
                                !activePersonalUids.Contains("USER_" + c.Id) &&
                                !activePersonalUids.Contains(c.Id.ToString()) &&
                                !personalEvents.Any(pe => pe.Title == c.Title && pe.Start == c.Start));
                            if (removedPersonalCount > 0) hasChanges = true;

                            // B. Dodawanie / aktualizacja zdarzeń osobistych
                            foreach (var pe in personalEvents)
                            {
                                int parsedId = 0;
                                if (!string.IsNullOrEmpty(pe.Uid) && pe.Uid.StartsWith("USER_") && int.TryParse(pe.Uid.Substring(5), out int pid))
                                    parsedId = pid;
                                if (parsedId == 0) parsedId = Math.Abs(pe.Uid.GetHashCode());

                                var existing = CustomEvents.FirstOrDefault(c => c.IsPersonal && (c.Id == parsedId || (c.Title == pe.Title && c.Start == pe.Start)));
                                if (existing == null)
                                {
                                    CustomEvents.Add(new Lesson
                                    {
                                        Id = parsedId,
                                        Title = pe.Title,
                                        Type = "WŁASNE",
                                        Start = pe.Start,
                                        End = pe.End,
                                        Place = string.IsNullOrWhiteSpace(pe.Place) ? "Brak miejsca" : pe.Place,
                                        Desc = pe.Desc,
                                        Group = "JA",
                                        Person = "Ja",
                                        IsHighPriority = pe.IsHighPriority,
                                        IsPersonal = true,
                                        OriginalStart = pe.OriginalStart != default ? pe.OriginalStart : pe.Start,
                                        OriginalEnd = pe.OriginalEnd != default ? pe.OriginalEnd : pe.End,
                                        OriginalPlace = pe.Place
                                    });
                                    hasChanges = true;
                                }
                                else
                                {
                                    if (existing.Start != pe.Start || existing.End != pe.End || existing.Place != pe.Place || existing.Desc != pe.Desc || existing.IsHighPriority != pe.IsHighPriority)
                                    {
                                        existing.Start = pe.Start;
                                        existing.End = pe.End;
                                        existing.Place = string.IsNullOrWhiteSpace(pe.Place) ? "Brak miejsca" : pe.Place;
                                        existing.Desc = pe.Desc;
                                        existing.IsHighPriority = pe.IsHighPriority;
                                        hasChanges = true;
                                    }
                                }
                            }

                            // C. Modyfikacje osobiste planu (z bezpiecznym usuwaniem znikających wpisów prywatnych)
                            if (personalMods != null)
                            {
                                var activePersonalModsByKey = new Dictionary<string, LessonModification>(StringComparer.OrdinalIgnoreCase);
                                foreach (var pm in personalMods)
                                {
                                    if (pm == null || string.IsNullOrWhiteSpace(pm.LessonKey)) continue;
                                    var safeKey = FirebaseSecurityHelper.SanitizeKey(pm.LessonKey);
                                    pm.LessonKey = safeKey;
                                    activePersonalModsByKey[safeKey] = pm;
                                }

                                var ghostPersonalKeys = new List<string>();
                                foreach (var kvp in _modifications)
                                {
                                    var m = kvp.Value;
                                    if (m == null) continue;
                                    if (!m.GetEffectiveIsTaskOrExamGlobal() && (m.HasExam || m.HasTask))
                                    {
                                        bool hasActiveCloudPersonal = activePersonalModsByKey.TryGetValue(kvp.Key, out var cloudPersonal)
                                                                      && (cloudPersonal.HasExam || cloudPersonal.HasTask);
                                        if (!hasActiveCloudPersonal)
                                        {
                                            m.ClearTaskOrExam(null);
                                            if (!m.HasActiveModifications())
                                            {
                                                ghostPersonalKeys.Add(kvp.Key);
                                            }
                                            hasChanges = true;
                                        }
                                    }
                                }
                                foreach (var gk in ghostPersonalKeys)
                                {
                                    _modifications.Remove(gk);
                                }

                                foreach (var kvp in activePersonalModsByKey)
                                {
                                    var key = kvp.Key;
                                    var pmod = kvp.Value;
                                    if (!pmod.IsTaskOrExamGlobal.HasValue)
                                    {
                                        pmod.IsTaskOrExamGlobal = false;
                                    }
                                    if (pmod.GetEffectiveIsTaskOrExamGlobal())
                                    {
                                        continue;
                                    }

                                    if (!_modifications.TryGetValue(key, out var existingMod))
                                    {
                                        pmod.LessonKey = key;
                                        pmod.IsGroupModification = false;
                                        pmod.GroupCode = null;
                                        if (pmod.HasActiveModifications())
                                        {
                                            _modifications[key] = pmod;
                                            hasChanges = true;
                                        }
                                    }
                                    else
                                    {
                                        if (!existingMod.IsGroupModification)
                                        {
                                            if (existingMod.IsCanceled != pmod.IsCanceled || existingMod.CancelReason != pmod.CancelReason ||
                                                existingMod.ModifiedStart != pmod.ModifiedStart || existingMod.ModifiedEnd != pmod.ModifiedEnd ||
                                                existingMod.ModifiedPlace != pmod.ModifiedPlace)
                                            {
                                                existingMod.IsCanceled = pmod.IsCanceled;
                                                existingMod.CancelReason = pmod.CancelReason;
                                                existingMod.ModifiedStart = pmod.ModifiedStart;
                                                existingMod.ModifiedEnd = pmod.ModifiedEnd;
                                                existingMod.ModifiedPlace = pmod.ModifiedPlace;
                                                hasChanges = true;
                                            }
                                        }

                                        if ((pmod.HasExam || pmod.HasTask) && (!existingMod.GetEffectiveIsTaskOrExamGlobal() || (!existingMod.HasExam && !existingMod.HasTask)))
                                        {
                                            if (existingMod.HasExam != pmod.HasExam || existingMod.HasTask != pmod.HasTask ||
                                                existingMod.TaskDetails != pmod.TaskDetails || existingMod.IsTaskOrExamGlobal != false ||
                                                existingMod.TaskAuthorId != pmod.TaskAuthorId)
                                            {
                                                existingMod.HasExam = pmod.HasExam;
                                                existingMod.HasTask = pmod.HasTask;
                                                existingMod.TaskDetails = pmod.TaskDetails;
                                                existingMod.IsTaskOrExamGlobal = false;
                                                existingMod.TaskAuthorId = pmod.TaskAuthorId;
                                                hasChanges = true;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[ScheduleService] Błąd pobierania danych osobistych użytkownika: {ex.Message}");
                    }
                }

                if (hasChanges)
                {
                    List<Lesson> reminderSnapshot;
                    lock (_collectionsLock)
                    {
                        ApplyModificationsLocked(_lessons);
                        if (_godModeLessons.Count > 0) ApplyModificationsLocked(_godModeLessons);
                        reminderSnapshot = _lessons.ToList();
                    }
                    SaveModificationsToDisk();
                    SaveCustomEventsToDisk();
                    SaveCacheToDisk();
                    _ = _notificationService?.ScheduleUpcomingClassRemindersAsync(reminderSnapshot);
                    OnScheduleLoaded?.Invoke();
                }
            }
            finally
            {
                Interlocked.Exchange(ref _isCloudSyncing, 0);
            }
        }
    }
}
