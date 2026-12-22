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

        private static string BuildLessonNotificationSignature(string key, bool isCanceled, DateTime start, string? place)
            => NotificationScheduleLogic.BuildLessonNotificationSignature(key, isCanceled, start, place);

        private bool RecordKnownLessonNotificationSignatureLocked(string signature, bool persist = true)
        {
            EnsureKnownLessonNotificationsLoadedLocked();
            if (!_knownLessonNotificationSet.Add(signature)) return false;

            _knownLessonNotificationOrder.Add(signature);
            while (_knownLessonNotificationOrder.Count > MaxKnownLessonNotifications)
            {
                var oldest = _knownLessonNotificationOrder[0];
                _knownLessonNotificationOrder.RemoveAt(0);
                _knownLessonNotificationSet.Remove(oldest);
            }

            if (persist)
            {
                SaveKnownLessonNotificationsLocked();
            }

            return true;
        }

        private void SaveKnownLessonNotificationsLocked()
        {
            try
            {
                Preferences.Default.Set(KnownLessonNotificationsPrefKey, string.Join(";", _knownLessonNotificationOrder));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ScheduleService] Błąd zapisu znanych powiadomień o zajęciach: {ex.Message}");
            }
        }

        private bool TryClaimLessonNotificationLocked(string key, FirebaseEvent ge, Lesson? matchedLesson)
        {
            if (_lessons.Count == 0 || matchedLesson == null) return false;

            var effectiveEnd = ge.End != default ? ge.End : matchedLesson.End;
            if (effectiveEnd <= DateTime.Now) return false;

            var signature = BuildLessonNotificationSignature(key, ge.IsCanceled, ge.Start, ge.Place);
            return RecordKnownLessonNotificationSignatureLocked(signature, persist: true);
        }

        private bool ProcessGroupEvent(FirebaseEvent ge, bool suppressNotifications)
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
                ApplyNewGroupModificationLocked(key, ge, baseDate, matchedLesson, suppressNotifications);
                return true;
            }

            return UpdateExistingGroupModificationLocked(key, existing, ge, matchedLesson, suppressNotifications);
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

        private void ApplyNewGroupModificationLocked(string key, FirebaseEvent ge, DateTime baseDate, Lesson? matchedLesson, bool suppressNotifications)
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
                IsExamGlobal = ge.IsHighPriority ? true : null,
                IsGroupModification = true,
                GroupCode = _appState?.GroupCode
            };
            _modifications[key] = newMod;

            if (suppressNotifications)
            {
                if (_lessons.Count == 0)
                {
                    _deferredColdStartEventKeys.Add(key);
                }
            }
            else
            {
                var prevPlace = !string.IsNullOrEmpty(ge.OriginalPlace) ? ge.OriginalPlace : matchedLesson?.OriginalPlace ?? matchedLesson?.Place;
                var prevStart = ge.OriginalStart != default ? ge.OriginalStart : (matchedLesson != null && matchedLesson.OriginalStart != default ? matchedLesson.OriginalStart : matchedLesson?.Start ?? default);
                bool isRoomChanged = !string.IsNullOrEmpty(ge.Place) && !string.IsNullOrEmpty(prevPlace) && !string.Equals(prevPlace, ge.Place, StringComparison.Ordinal);
                bool isRescheduled = prevStart != default && ge.Start != default && ge.Start != prevStart;
                NotifyGroupEventChangeLocked(key, ge, matchedLesson, ge.IsCanceled, isRoomChanged, isRescheduled);
            }
        }

        private bool UpdateExistingGroupModificationLocked(string key, LessonModification m, FirebaseEvent ge, Lesson? matchedLesson, bool suppressNotifications)
        {
            m.IsGroupModification = true;
            m.GroupCode = _appState?.GroupCode;
            bool wasCanceled = m.IsCanceled;
            string? oldPlace = m.ModifiedPlace;
            DateTime? oldStart = m.ModifiedStart;

            bool priorityPromoted = ge.IsHighPriority && !m.HasExam;
            bool stateChanged = m.IsCanceled != ge.IsCanceled || m.CancelReason != ge.Desc || m.ModifiedStart != ge.Start ||
                m.ModifiedEnd != ge.End || m.ModifiedPlace != ge.Place || priorityPromoted;

            if (stateChanged)
            {
                m.IsCanceled = ge.IsCanceled;
                if (!string.IsNullOrEmpty(ge.Desc)) m.CancelReason = ge.Desc;
                m.ModifiedStart = ge.Start;
                m.ModifiedEnd = ge.End;
                m.ModifiedPlace = ge.Place;
                if (priorityPromoted)
                {
                    m.HasExam = true;
                    m.IsExamGlobal = true;
                }
            }

            if (suppressNotifications)
            {
                if (stateChanged && _lessons.Count == 0)
                {
                    _deferredColdStartEventKeys.Add(key);
                }
            }
            else if (stateChanged)
            {
                _deferredColdStartEventKeys.Remove(key);
                string? effectivePrevPlace = !string.IsNullOrEmpty(oldPlace)
                    ? oldPlace
                    : (!string.IsNullOrEmpty(ge.OriginalPlace)
                        ? ge.OriginalPlace
                        : (matchedLesson != null && !string.IsNullOrEmpty(matchedLesson.OriginalPlace)
                            ? matchedLesson.OriginalPlace
                            : matchedLesson?.Place));
                DateTime effectivePrevStart = oldStart.HasValue && oldStart.Value != default
                    ? oldStart.Value
                    : (ge.OriginalStart != default
                        ? ge.OriginalStart
                        : (matchedLesson != null && matchedLesson.OriginalStart != default
                            ? matchedLesson.OriginalStart
                            : matchedLesson?.Start ?? default));

                bool isCancelTransition = !wasCanceled && ge.IsCanceled;
                bool isRoomChanged = !string.IsNullOrEmpty(ge.Place) && !string.IsNullOrEmpty(effectivePrevPlace) && !string.Equals(effectivePrevPlace, ge.Place, StringComparison.Ordinal);
                bool isRescheduled = ge.Start != default && effectivePrevStart != default && effectivePrevStart != ge.Start;

                NotifyGroupEventChangeLocked(key, ge, matchedLesson, isCancelTransition, isRoomChanged, isRescheduled);
            }
            else if (_lessons.Count > 0 && _deferredColdStartEventKeys.Remove(key) && matchedLesson != null)
            {
                // Gdy modyfikacja przyszła na starcie przed załadowaniem _lessons, oceniamy ją dokładnie raz po ich wczytaniu.
                var basePlace = !string.IsNullOrEmpty(ge.OriginalPlace) ? ge.OriginalPlace : matchedLesson.OriginalPlace ?? matchedLesson.Place;
                var baseStart = ge.OriginalStart != default ? ge.OriginalStart : (matchedLesson.OriginalStart != default ? matchedLesson.OriginalStart : matchedLesson.Start);
                bool roomDiffFromBase = !string.IsNullOrEmpty(ge.Place) && !string.IsNullOrEmpty(basePlace) && !string.Equals(basePlace, ge.Place, StringComparison.Ordinal);
                bool startDiffFromBase = ge.Start != default && baseStart != default && baseStart != ge.Start;
                NotifyGroupEventChangeLocked(key, ge, matchedLesson, ge.IsCanceled, roomDiffFromBase, startDiffFromBase);
            }

            return stateChanged;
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
                        changed |= ReconcileGroupEventsLocked(groupCode, groupEvents);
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

        private bool ReconcileGroupEventsLocked(string groupCode, List<FirebaseEvent> groupEvents)
        {
            var normalizedGroup = FirebaseService.SanitizeKey(groupCode).ToUpperInvariant();
            string baselineGroup = Preferences.Default.Get(ScheduleBaselineGroupPrefKey, string.Empty);
            bool isInitialGroupBaseline = !string.Equals(baselineGroup, normalizedGroup, StringComparison.OrdinalIgnoreCase);
            bool hasLessonsLoaded = _lessons.Count > 0;
            bool suppressNotifications = isInitialGroupBaseline || !hasLessonsLoaded;

            // A + B. Bezpieczne uzgodnienie wydarzeń własnych grupy (STAR) oraz modyfikacji z events
            bool changed = ScheduleLogic.ReconcileGroupCustomEvents(CustomEvents, groupEvents);

            foreach (var ge in groupEvents)
            {
                if (ge == null) continue;
                if (!IsStarCustomGroupEvent(ge) && ProcessGroupEvent(ge, suppressNotifications))
                {
                    changed = true;
                }
            }

            if (isInitialGroupBaseline && hasLessonsLoaded)
            {
                _deferredColdStartEventKeys.Clear();
                EnsureKnownLessonNotificationsLoadedLocked();
                bool knownChanged = false;
                foreach (var ge in groupEvents)
                {
                    if (ge == null || IsStarCustomGroupEvent(ge)) continue;
                    var baseDate = ge.OriginalStart != default ? ge.OriginalStart : ge.Start;
                    var targetGrp = string.IsNullOrWhiteSpace(ge.TargetGroup) ? "ALL" : ge.TargetGroup.Trim();
                    var key = ScheduleLogic.GetGroupEventLessonKey(ge.Title, ge.Type, baseDate, targetGrp);
                    var sig = BuildLessonNotificationSignature(key, ge.IsCanceled, ge.Start, ge.Place);
                    if (RecordKnownLessonNotificationSignatureLocked(sig, persist: false))
                    {
                        knownChanged = true;
                    }
                }
                if (knownChanged)
                {
                    SaveKnownLessonNotificationsLocked();
                }

                try
                {
                    Preferences.Default.Set(ScheduleBaselineGroupPrefKey, normalizedGroup);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ScheduleService] Błąd zapisu baseline grupy: {ex.Message}");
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

                activeGroupModsByKey.TryGetValue(kvp.Key, out var cloudMod);
                bool hasLegacyPriority = legacyHighPriorityKeys.Contains(kvp.Key);

                if (m.HasExam && m.GetEffectiveIsExamGlobal())
                {
                    bool hasActiveCloudExam = (cloudMod != null && cloudMod.HasExam) || hasLegacyPriority;
                    if (!hasActiveCloudExam)
                    {
                        m.ClearTaskOrExam(clearExamOnly: true);
                        changed = true;
                    }
                }

                if (m.HasTask && m.GetEffectiveIsTaskGlobal())
                {
                    bool hasActiveCloudTask = cloudMod != null && cloudMod.HasTask;
                    if (!hasActiveCloudTask)
                    {
                        m.ClearTaskOrExam(clearExamOnly: false);
                        changed = true;
                    }
                }

                if (!m.HasActiveModifications())
                {
                    ghostGlobalKeys.Add(kvp.Key);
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
                if (gm.HasExam && !gm.IsExamGlobal.HasValue)
                {
                    gm.IsExamGlobal = true;
                }
                if (gm.HasTask && !gm.IsTaskGlobal.HasValue)
                {
                    gm.IsTaskGlobal = true;
                }

                if (!_modifications.TryGetValue(key, out var existingMod))
                {
                    if (gm.HasActiveModifications())
                    {
                        if (gm.HasExam && string.IsNullOrEmpty(gm.ExamDetails))
                        {
                            gm.ExamDetails = gm.GetEffectiveExamDetails();
                        }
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

                if (gm.HasExam)
                {
                    var cloudExamDetails = gm.GetEffectiveExamDetails();
                    if (!existingMod.HasExam
                        || existingMod.ExamDetails != cloudExamDetails
                        || !existingMod.GetEffectiveIsExamGlobal()
                        || existingMod.ExamAuthorId != gm.ExamAuthorId)
                    {
                        existingMod.HasExam = true;
                        existingMod.ExamDetails = cloudExamDetails;
                        existingMod.IsExamGlobal = true;
                        existingMod.ExamAuthorId = gm.ExamAuthorId;
                        changed = true;
                    }
                }

                if (gm.HasTask)
                {
                    if (!existingMod.HasTask
                        || existingMod.TaskDetails != gm.TaskDetails
                        || !existingMod.GetEffectiveIsTaskGlobal()
                        || existingMod.TaskAuthorId != gm.TaskAuthorId)
                    {
                        existingMod.HasTask = true;
                        existingMod.TaskDetails = gm.TaskDetails;
                        existingMod.IsTaskGlobal = true;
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

                activePersonalModsByKey.TryGetValue(kvp.Key, out var cloudPersonal);

                if (m.HasExam && !m.GetEffectiveIsExamGlobal())
                {
                    bool hasActiveCloudExam = cloudPersonal != null && cloudPersonal.HasExam;
                    if (!hasActiveCloudExam)
                    {
                        m.ClearTaskOrExam(clearExamOnly: true);
                        changed = true;
                    }
                }

                if (m.HasTask && !m.GetEffectiveIsTaskGlobal())
                {
                    bool hasActiveCloudTask = cloudPersonal != null && cloudPersonal.HasTask;
                    if (!hasActiveCloudTask)
                    {
                        m.ClearTaskOrExam(clearExamOnly: false);
                        changed = true;
                    }
                }

                if (!m.HasActiveModifications())
                {
                    ghostPersonalKeys.Add(kvp.Key);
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
                if (pmod.HasExam && !pmod.IsExamGlobal.HasValue)
                {
                    pmod.IsExamGlobal = false;
                }
                if (pmod.HasTask && !pmod.IsTaskGlobal.HasValue)
                {
                    pmod.IsTaskGlobal = false;
                }

                bool hasPersonalExam = pmod.HasExam && !pmod.GetEffectiveIsExamGlobal();
                bool hasPersonalTask = pmod.HasTask && !pmod.GetEffectiveIsTaskGlobal();

                if (!_modifications.TryGetValue(key, out var existingMod))
                {
                    pmod.LessonKey = key;
                    pmod.IsGroupModification = false;
                    pmod.GroupCode = null;
                    if (pmod.HasActiveModifications() && (hasPersonalExam || hasPersonalTask || pmod.HasNonTaskModifications()))
                    {
                        if (hasPersonalExam && string.IsNullOrEmpty(pmod.ExamDetails))
                        {
                            pmod.ExamDetails = pmod.GetEffectiveExamDetails();
                        }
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

                if (hasPersonalExam && (!existingMod.HasExam || !existingMod.GetEffectiveIsExamGlobal()))
                {
                    var cloudExamDetails = pmod.GetEffectiveExamDetails();
                    if (!existingMod.HasExam || existingMod.ExamDetails != cloudExamDetails ||
                        existingMod.IsExamGlobal != false || existingMod.ExamAuthorId != pmod.ExamAuthorId)
                    {
                        existingMod.HasExam = true;
                        existingMod.ExamDetails = cloudExamDetails;
                        existingMod.IsExamGlobal = false;
                        existingMod.ExamAuthorId = pmod.ExamAuthorId;
                        changed = true;
                    }
                }

                if (hasPersonalTask && (!existingMod.HasTask || !existingMod.GetEffectiveIsTaskGlobal()))
                {
                    if (!existingMod.HasTask || existingMod.TaskDetails != pmod.TaskDetails ||
                        existingMod.IsTaskGlobal != false || existingMod.TaskAuthorId != pmod.TaskAuthorId)
                    {
                        existingMod.HasTask = true;
                        existingMod.TaskDetails = pmod.TaskDetails;
                        existingMod.IsTaskGlobal = false;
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
