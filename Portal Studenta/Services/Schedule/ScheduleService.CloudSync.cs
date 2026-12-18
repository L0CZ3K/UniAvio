using Portal_Studenta.Models;
using Microsoft.Maui.Storage;

namespace Portal_Studenta.Services
{
    public partial class ScheduleService
    {
        private long _cloudChangeVersion;

        /// <summary>
        /// Wersja zmian pobranych z chmury (inkrementowana przy każdej faktycznej mutacji podczas synchronizacji).
        /// </summary>
        public long CloudChangeVersion => Volatile.Read(ref _cloudChangeVersion);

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

            if (IsStarCustomGroupEvent(ge))
            {
                return UpsertStarCustomEventLocked(ge);
            }

            var baseDate = ge.OriginalStart != default ? ge.OriginalStart : ge.Start;
            var targetGrp = string.IsNullOrWhiteSpace(ge.TargetGroup) ? "ALL" : ge.TargetGroup.Trim();
            var key = ScheduleLogic.GetGroupEventLessonKey(ge.Title, ge.Type, baseDate, targetGrp);

            // Dopasowanie powiadomień WYŁĄCZNIE do osobistego planu studenta (_lessons), nigdy do _godModeLessons
            var matchedLesson = _lessons.Count > 0
                ? ScheduleLogic.FindMatchingStudentLesson(_lessons, ge.Title, ge.Type, baseDate, targetGrp)
                : null;

            if (!_modifications.TryGetValue(key, out var existing))
            {
                ApplyNewGroupModificationLocked(key, ge, baseDate, matchedLesson);
                return true;
            }

            return UpdateExistingGroupModificationLocked(key, existing, ge, matchedLesson);
        }

        private static bool IsStarCustomGroupEvent(FirebaseEvent ge)
            => ge.Type == "STAR" || (!string.IsNullOrEmpty(ge.Uid) && ge.Uid.StartsWith("STAR_", StringComparison.Ordinal));

        private bool UpsertStarCustomEventLocked(FirebaseEvent ge)
        {
            int parsedId = ScheduleLogic.ComputeDeterministicEventId(ge.Uid, "STAR_");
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
                return true;
            }

            if (existing.Start != ge.Start || existing.End != ge.End || existing.Place != ge.Place || existing.Desc != ge.Desc || existing.IsHighPriority != ge.IsHighPriority)
            {
                existing.Start = ge.Start;
                existing.End = ge.End;
                existing.Place = string.IsNullOrWhiteSpace(ge.Place) ? "Brak miejsca" : ge.Place;
                existing.Desc = ge.Desc;
                existing.IsHighPriority = ge.IsHighPriority;
                return true;
            }

            return false;
        }

        private void ApplyNewGroupModificationLocked(string key, FirebaseEvent ge, DateTime baseDate, Lesson? matchedLesson)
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

            bool isRoomChanged = !string.IsNullOrEmpty(ge.Place) && !string.IsNullOrEmpty(ge.OriginalPlace) && ge.OriginalPlace != ge.Place;
            bool isRescheduled = ge.OriginalStart != default && ge.Start != default && ge.Start != ge.OriginalStart;
            NotifyGroupEventChangeLocked(key, ge, matchedLesson, ge.IsCanceled, isRoomChanged, isRescheduled);
        }

        private bool UpdateExistingGroupModificationLocked(string key, LessonModification m, FirebaseEvent ge, Lesson? matchedLesson)
        {
            m.IsGroupModification = true;
            m.GroupCode = _appState?.GroupCode;
            bool wasCanceled = m.IsCanceled;
            string? oldPlace = m.ModifiedPlace;
            DateTime? oldStart = m.ModifiedStart;

            bool priorityPromoted = ge.IsHighPriority && !m.HasExam;
            if (m.IsCanceled == ge.IsCanceled && m.CancelReason == ge.Desc && m.ModifiedStart == ge.Start &&
                m.ModifiedEnd == ge.End && m.ModifiedPlace == ge.Place && !priorityPromoted)
            {
                return false;
            }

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

            bool isCancelTransition = !wasCanceled && ge.IsCanceled;
            bool isRoomChanged = !string.IsNullOrEmpty(ge.Place) && oldPlace != null && oldPlace != ge.Place;
            bool isRescheduled = ge.Start != default && oldStart.HasValue && oldStart.Value != ge.Start;
            NotifyGroupEventChangeLocked(key, ge, matchedLesson, isCancelTransition, isRoomChanged, isRescheduled);
            return true;
        }

        private void NotifyGroupEventChangeLocked(
            string key,
            FirebaseEvent ge,
            Lesson? matchedLesson,
            bool isCancelTransition,
            bool isRoomChanged,
            bool isRescheduled)
        {
            if (isCancelTransition)
            {
                if (TryClaimLessonNotificationLocked(key, ge, matchedLesson))
                {
                    _notificationService?.NotifyLessonCanceled(matchedLesson!, ge.Desc);
                }
            }
            else if (isRoomChanged)
            {
                if (TryClaimLessonNotificationLocked(key, ge, matchedLesson))
                {
                    _notificationService?.NotifyLessonRoomChanged(matchedLesson!, ge.Place);
                }
            }
            else if (isRescheduled)
            {
                if (TryClaimLessonNotificationLocked(key, ge, matchedLesson))
                {
                    _notificationService?.NotifyLessonRescheduled(matchedLesson!, ge.Start, ge.End != default ? ge.End : matchedLesson!.End);
                }
            }
        }

        public async Task SyncCloudEventsAsync(CancellationToken cancellationToken = default)
        {
            if (_firebaseService == null || IsDisposed || !NetworkStatusHelper.IsInternetAvailable()) return;
            cancellationToken.ThrowIfCancellationRequested();
            await _cloudSyncRunner.RunAsync(SyncCloudEventsCoreAsync, cancellationToken).ConfigureAwait(false);
        }

        private async Task SyncCloudEventsCoreAsync(CancellationToken cancellationToken)
        {
            if (_firebaseService == null || IsDisposed || !NetworkStatusHelper.IsInternetAvailable()) return;
            cancellationToken.ThrowIfCancellationRequested();

            bool hasChanges = false;

            string userKey = GetCurrentUserKey();

            // 1. Synchronizacja wydarzeń i modyfikacji grupy (Starosta/Admin -> widzą wszyscy w grupie) oraz okresowe potwierdzenie roli
            if (_appState != null && !string.IsNullOrEmpty(_appState.GroupCode))
            {
                if (!string.IsNullOrEmpty(userKey))
                {
                    await _firebaseService.RefreshVerifiedGroupRoleAsync(userKey, _appState);
                }

                if (!string.IsNullOrEmpty(_appState.GroupCode))
                {
                    hasChanges |= await SyncGroupEventsAndModsAsync(_appState.GroupCode, cancellationToken);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            // 2. Synchronizacja osobistych wydarzeń i modyfikacji (Cross-Device Sync użytkownika)
            if (!string.IsNullOrEmpty(userKey))
            {
                hasChanges |= await SyncPersonalEventsAndModsAsync(userKey, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (hasChanges)
            {
                CommitCloudSyncChanges();
            }
        }

        private async Task<bool> SyncGroupEventsAndModsAsync(string groupCode, CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var groupEvents = await _firebaseService!.TryGetGroupEventsAsync(groupCode);
                cancellationToken.ThrowIfCancellationRequested();
                var groupMods = await _firebaseService.TryGetGroupModificationsAsync<LessonModification>(groupCode);

                lock (_collectionsLock)
                {
                    bool changed = false;

                    if (groupEvents != null)
                    {
                        changed |= ReconcileGroupEventsLocked(groupEvents);
                    }

                    if (groupMods != null)
                    {
                        changed |= ReconcileGroupModificationsLocked(groupCode, groupMods, groupEvents);
                    }

                    return changed;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ScheduleService] Błąd pobierania zdarzeń grupy: {FirebaseSecurityHelper.FormatSafeError(ex)}");
                return false;
            }
        }

        private bool ReconcileGroupEventsLocked(List<FirebaseEvent> groupEvents)
        {
            // A + B. Bezpieczne uzgodnienie wydarzeń własnych grupy (STAR) oraz modyfikacji z events
            bool changed = ScheduleLogic.ReconcileGroupCustomEvents(CustomEvents, groupEvents);

            foreach (var ge in groupEvents)
            {
                if (ge == null) continue;
                if (!IsStarCustomGroupEvent(ge) && ProcessGroupEvent(ge))
                {
                    changed = true;
                }
            }

            return changed;
        }

        private bool ReconcileGroupModificationsLocked(string groupCode, List<LessonModification> groupMods, List<FirebaseEvent>? groupEvents)
        {
            bool changed = false;
            var activeGroupModsByKey = IndexModificationsBySafeKey(groupMods);

            if (groupEvents != null)
            {
                changed |= PruneDeletedGlobalTasksLocked(activeGroupModsByKey, groupEvents);
            }

            changed |= MergeActiveGroupModificationsLocked(groupCode, activeGroupModsByKey);
            return changed;
        }

        private bool PruneDeletedGlobalTasksLocked(Dictionary<string, LessonModification> activeGroupModsByKey, List<FirebaseEvent> groupEvents)
        {
            var legacyHighPriorityKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ge in groupEvents)
            {
                if (ge == null) continue;
                if (!IsStarCustomGroupEvent(ge) && ge.IsHighPriority)
                {
                    var bDate = ge.OriginalStart != default ? ge.OriginalStart : ge.Start;
                    var tGrp = string.IsNullOrWhiteSpace(ge.TargetGroup) ? "ALL" : ge.TargetGroup.Trim();
                    legacyHighPriorityKeys.Add(ScheduleLogic.GetGroupEventLessonKey(ge.Title, ge.Type, bDate, tGrp));
                }
            }

            bool changed = false;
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
                        changed = true;
                    }
                }
            }

            foreach (var gk in ghostGlobalKeys)
            {
                _modifications.Remove(gk);
            }

            return changed;
        }

        private bool MergeActiveGroupModificationsLocked(string groupCode, Dictionary<string, LessonModification> activeGroupModsByKey)
        {
            bool changed = false;

            foreach (var kvp in activeGroupModsByKey)
            {
                var key = kvp.Key;
                var gm = kvp.Value;
                gm.LessonKey = key;
                gm.IsGroupModification = true;
                gm.GroupCode = groupCode;
                if (!gm.IsTaskOrExamGlobal.HasValue && (gm.HasExam || gm.HasTask))
                {
                    gm.IsTaskOrExamGlobal = true;
                }

                if (!_modifications.TryGetValue(key, out var existingMod))
                {
                    if (gm.HasActiveModifications())
                    {
                        _modifications[key] = gm;
                        changed = true;
                    }
                    continue;
                }

                existingMod.IsGroupModification = true;
                existingMod.GroupCode = groupCode;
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
                        changed = true;
                    }
                    if (gm.ModifiedStart.HasValue && existingMod.ModifiedStart != gm.ModifiedStart)
                    {
                        existingMod.ModifiedStart = gm.ModifiedStart;
                        changed = true;
                    }
                    if (gm.ModifiedEnd.HasValue && existingMod.ModifiedEnd != gm.ModifiedEnd)
                    {
                        existingMod.ModifiedEnd = gm.ModifiedEnd;
                        changed = true;
                    }
                    if (!string.IsNullOrEmpty(gm.ModifiedPlace) && existingMod.ModifiedPlace != gm.ModifiedPlace)
                    {
                        existingMod.ModifiedPlace = gm.ModifiedPlace;
                        changed = true;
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
                        changed = true;
                    }
                }
            }

            return changed;
        }

        private async Task<bool> SyncPersonalEventsAndModsAsync(string userKey, CancellationToken cancellationToken)
        {
            try
            {
                var personalEvents = await _firebaseService!.TryGetPersonalEventsAsync(userKey);
                cancellationToken.ThrowIfCancellationRequested();
                var personalMods = await _firebaseService.TryGetPersonalModificationsAsync<LessonModification>(userKey);

                lock (_collectionsLock)
                {
                    // A + B. Bezpieczne uzgodnienie wydarzeń osobistych (nie kasuje lokalnych przy null)
                    bool changed = ScheduleLogic.ReconcilePersonalCustomEvents(CustomEvents, personalEvents);

                    // C. Modyfikacje osobiste planu (z bezpiecznym usuwaniem znikających wpisów prywatnych)
                    if (personalMods != null)
                    {
                        changed |= ReconcilePersonalModificationsLocked(personalMods);
                    }

                    return changed;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ScheduleService] Błąd pobierania danych osobistych użytkownika: {FirebaseSecurityHelper.FormatSafeError(ex)}");
                return false;
            }
        }

        private bool ReconcilePersonalModificationsLocked(List<LessonModification> personalMods)
        {
            var activePersonalModsByKey = IndexModificationsBySafeKey(personalMods);
            bool changed = PruneDeletedPersonalTasksLocked(activePersonalModsByKey);
            changed |= MergeActivePersonalModificationsLocked(activePersonalModsByKey);
            return changed;
        }

        private bool PruneDeletedPersonalTasksLocked(Dictionary<string, LessonModification> activePersonalModsByKey)
        {
            bool changed = false;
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
                        changed = true;
                    }
                }
            }

            foreach (var gk in ghostPersonalKeys)
            {
                _modifications.Remove(gk);
            }

            return changed;
        }

        private bool MergeActivePersonalModificationsLocked(Dictionary<string, LessonModification> activePersonalModsByKey)
        {
            bool changed = false;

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
                        changed = true;
                    }
                    continue;
                }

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
                        changed = true;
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
                        changed = true;
                    }
                }
            }

            return changed;
        }

        private static Dictionary<string, LessonModification> IndexModificationsBySafeKey(IEnumerable<LessonModification> mods)
        {
            var result = new Dictionary<string, LessonModification>(StringComparer.OrdinalIgnoreCase);
            foreach (var mod in mods)
            {
                if (mod == null || string.IsNullOrWhiteSpace(mod.LessonKey)) continue;
                var safeKey = FirebaseSecurityHelper.SanitizeKey(mod.LessonKey);
                mod.LessonKey = safeKey;
                result[safeKey] = mod;
            }
            return result;
        }

        private void CommitCloudSyncChanges()
        {
            Interlocked.Increment(ref _cloudChangeVersion);
            lock (_collectionsLock)
            {
                ApplyModificationsLocked(_lessons);
                if (_godModeLessons.Count > 0) ApplyModificationsLocked(_godModeLessons);
            }
            SaveModificationsToDisk();
            SaveCustomEventsToDisk();
            SaveCacheToDisk();
            TriggerReminderSyncInBackground();
            OnScheduleLoaded?.Invoke();
        }
    }
}
