using Portal_Studenta.Models;

namespace Portal_Studenta.Services
{
    public partial class ScheduleService
    {
        public void ApplyModifications(List<Lesson> lessons)
        {
            lock (_collectionsLock)
            {
                ApplyModificationsLocked(lessons);
            }
        }

        private void ApplyModificationsLocked(List<Lesson> lessons)
        {
            if (lessons == null) return;

            foreach (var l in lessons)
            {
                if (l == null) continue;
                bool isCustomEvent = l.IsPersonal
                    || string.Equals(l.Type, "STAR", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(l.Type, "WŁASNE", StringComparison.OrdinalIgnoreCase);

                var mod = ScheduleLogic.FindMatchingModification(l, _modifications);
                if (mod != null)
                {
                    l.IsCanceled = mod.IsCanceled;
                    if (!string.IsNullOrEmpty(mod.CancelReason))
                    {
                        l.Desc = mod.CancelReason;
                    }
                    else if (!isCustomEvent)
                    {
                        l.Desc = string.Empty;
                    }

                    if (mod.ModifiedStart.HasValue)
                    {
                        if (l.OriginalStart == default) l.OriginalStart = l.Start;
                        l.Start = mod.ModifiedStart.Value;
                    }
                    else if (l.OriginalStart != default)
                    {
                        l.Start = l.OriginalStart;
                    }

                    if (mod.ModifiedEnd.HasValue)
                    {
                        if (l.OriginalEnd == default) l.OriginalEnd = l.End;
                        l.End = mod.ModifiedEnd.Value;
                    }
                    else if (l.OriginalEnd != default)
                    {
                        l.End = l.OriginalEnd;
                    }

                    if (!string.IsNullOrEmpty(mod.ModifiedPlace))
                    {
                        if (string.IsNullOrEmpty(l.OriginalPlace)) l.OriginalPlace = l.Place;
                        l.Place = mod.ModifiedPlace;
                    }
                    else if (!string.IsNullOrEmpty(l.OriginalPlace))
                    {
                        l.Place = l.OriginalPlace;
                    }

                    l.HasExam = mod.HasExam;
                    l.HasTask = mod.HasTask;
                    l.TaskDetails = (mod.HasExam || mod.HasTask) ? (mod.TaskDetails ?? string.Empty) : string.Empty;
                    l.IsTaskOrExamGlobal = (mod.HasExam || mod.HasTask) && mod.GetEffectiveIsTaskOrExamGlobal();
                    l.TaskAuthorId = (mod.HasExam || mod.HasTask) ? (mod.TaskAuthorId ?? string.Empty) : string.Empty;
                    if (!isCustomEvent)
                    {
                        l.IsHighPriority = mod.HasExam;
                    }
                }
                else if (!isCustomEvent)
                {
                    l.IsCanceled = false;
                    l.Desc = string.Empty;
                    if (l.OriginalStart != default) l.Start = l.OriginalStart;
                    if (l.OriginalEnd != default) l.End = l.OriginalEnd;
                    if (!string.IsNullOrEmpty(l.OriginalPlace)) l.Place = l.OriginalPlace;
                    l.HasExam = false;
                    l.HasTask = false;
                    l.TaskDetails = string.Empty;
                    l.IsTaskOrExamGlobal = false;
                    l.TaskAuthorId = string.Empty;
                    l.IsHighPriority = false;
                }
            }
        }

        private static string BuildSafeModificationTitle(string? title)
        {
            var safe = string.IsNullOrWhiteSpace(title) ? "Zajęcia" : title.Trim();
            return safe.Length > 250 ? safe.Substring(0, 250) : safe;
        }

        private static LessonModification BuildGroupModificationPayload(LessonModification source, Lesson? lesson = null)
        {
            bool hasGlobalTask = source.GetEffectiveIsTaskOrExamGlobal() && (source.HasExam || source.HasTask);
            return new LessonModification
            {
                LessonKey = source.LessonKey,
                Title = BuildSafeModificationTitle(!string.IsNullOrWhiteSpace(source.Title) ? source.Title : lesson?.Title),
                OriginalStart = source.OriginalStart != default ? source.OriginalStart : (lesson != null && lesson.OriginalStart != default ? lesson.OriginalStart : lesson?.Start ?? default),
                IsCanceled = source.IsCanceled,
                CancelReason = source.CancelReason,
                ModifiedStart = source.ModifiedStart,
                ModifiedEnd = source.ModifiedEnd,
                ModifiedPlace = source.ModifiedPlace,
                HasExam = hasGlobalTask && source.HasExam,
                HasTask = hasGlobalTask && source.HasTask,
                TaskDetails = hasGlobalTask ? source.TaskDetails : null,
                IsTaskOrExamGlobal = hasGlobalTask ? true : null,
                TaskAuthorId = hasGlobalTask ? source.TaskAuthorId : null,
                IsGroupModification = true,
                GroupCode = source.GroupCode
            };
        }

        private static LessonModification BuildPersonalModificationPayload(LessonModification source, Lesson? lesson = null)
        {
            bool hasPersonalTask = !source.GetEffectiveIsTaskOrExamGlobal() && (source.HasExam || source.HasTask);
            bool includePersonalStructural = !source.IsGroupModification;
            return new LessonModification
            {
                LessonKey = source.LessonKey,
                Title = BuildSafeModificationTitle(!string.IsNullOrWhiteSpace(source.Title) ? source.Title : lesson?.Title),
                OriginalStart = source.OriginalStart != default ? source.OriginalStart : (lesson != null && lesson.OriginalStart != default ? lesson.OriginalStart : lesson?.Start ?? default),
                IsCanceled = includePersonalStructural && source.IsCanceled,
                CancelReason = includePersonalStructural ? source.CancelReason : null,
                ModifiedStart = includePersonalStructural ? source.ModifiedStart : null,
                ModifiedEnd = includePersonalStructural ? source.ModifiedEnd : null,
                ModifiedPlace = includePersonalStructural ? source.ModifiedPlace : null,
                HasExam = hasPersonalTask && source.HasExam,
                HasTask = hasPersonalTask && source.HasTask,
                TaskDetails = hasPersonalTask ? source.TaskDetails : null,
                IsTaskOrExamGlobal = hasPersonalTask ? false : null,
                TaskAuthorId = hasPersonalTask ? source.TaskAuthorId : null,
                IsGroupModification = false,
                GroupCode = null
            };
        }

        public async Task CancelLessonAsync(Lesson lesson, string? reason = null)
        {
            var key = GetLessonKey(lesson);
            bool isGroup = _appState != null && !string.IsNullOrEmpty(_appState.GroupCode) && _appState.HasManagementPrivileges;
            LessonModification mod;
            lock (_collectionsLock)
            {
                if (!_modifications.TryGetValue(key, out mod!))
                {
                    mod = new LessonModification
                    {
                        LessonKey = key,
                        Title = lesson.Title,
                        OriginalStart = lesson.OriginalStart != default ? lesson.OriginalStart : lesson.Start,
                        IsGroupModification = isGroup,
                        GroupCode = _appState?.GroupCode
                    };
                    _modifications[key] = mod;
                }
                mod.IsCanceled = true;
                mod.CancelReason = reason;
                mod.IsGroupModification = isGroup;
                mod.GroupCode = _appState?.GroupCode;

                lesson.IsCanceled = true;
                if (!string.IsNullOrWhiteSpace(reason)) lesson.Desc = reason;
            }

            SaveModificationsToDisk();
            SaveCacheToDisk();
            await SyncModificationToFirebaseAsync(mod, lesson);
            TriggerReminderSyncInBackground();
            OnScheduleLoaded?.Invoke();
        }

        public async Task RestoreLessonAsync(Lesson lesson)
        {
            var key = GetLessonKey(lesson);
            bool isGroup = _appState != null && !string.IsNullOrEmpty(_appState.GroupCode) && _appState.HasManagementPrivileges;
            LessonModification? mod;
            lock (_collectionsLock)
            {
                if (_modifications.TryGetValue(key, out mod))
                {
                    mod.IsCanceled = false;
                    mod.CancelReason = null;
                    mod.IsGroupModification = isGroup;
                    mod.GroupCode = _appState?.GroupCode;
                }
                lesson.IsCanceled = false;
            }

            SaveModificationsToDisk();
            SaveCacheToDisk();
            if (mod != null) await SyncModificationToFirebaseAsync(mod, lesson);
            TriggerReminderSyncInBackground();
            OnScheduleLoaded?.Invoke();
        }

        public async Task RescheduleLessonAsync(Lesson lesson, DateTime newStart, DateTime newEnd)
        {
            var key = GetLessonKey(lesson);
            bool isGroup = _appState != null && !string.IsNullOrEmpty(_appState.GroupCode) && _appState.HasManagementPrivileges;
            LessonModification mod;
            lock (_collectionsLock)
            {
                if (!_modifications.TryGetValue(key, out mod!))
                {
                    mod = new LessonModification
                    {
                        LessonKey = key,
                        Title = lesson.Title,
                        OriginalStart = lesson.OriginalStart != default ? lesson.OriginalStart : lesson.Start,
                        IsGroupModification = isGroup,
                        GroupCode = _appState?.GroupCode
                    };
                    _modifications[key] = mod;
                }
                if (lesson.OriginalStart == default) lesson.OriginalStart = lesson.Start;
                if (lesson.OriginalEnd == default) lesson.OriginalEnd = lesson.End;

                lesson.Start = newStart;
                lesson.End = newEnd;
                mod.ModifiedStart = newStart;
                mod.ModifiedEnd = newEnd;
                mod.IsGroupModification = isGroup;
                mod.GroupCode = _appState?.GroupCode;
            }

            SaveModificationsToDisk();
            SaveCacheToDisk();
            await SyncModificationToFirebaseAsync(mod, lesson);
            TriggerReminderSyncInBackground();
            OnScheduleLoaded?.Invoke();
        }

        public async Task<int> ChangeRoomAsync(Lesson lesson, string newPlace, bool allFutureSemesterClasses = false)
        {
            int count = 1;
            bool isGroup = _appState != null && !string.IsNullOrEmpty(_appState.GroupCode) && _appState.HasManagementPrivileges;
            string? grpCode = _appState?.GroupCode;

            if (allFutureSemesterClasses)
            {
                List<(LessonModification mod, Lesson fl)> toSync = new();
                lock (_collectionsLock)
                {
                    var futureLessons = ScheduleLogic.FindMatchingSemesterLessons(_lessons, lesson);
                    count = futureLessons.Count;

                    foreach (var fl in futureLessons)
                    {
                        var key = GetLessonKey(fl);
                        if (!_modifications.TryGetValue(key, out var mod))
                        {
                            mod = new LessonModification
                            {
                                LessonKey = key,
                                Title = fl.Title,
                                OriginalStart = fl.OriginalStart != default ? fl.OriginalStart : fl.Start,
                                IsGroupModification = isGroup,
                                GroupCode = grpCode
                            };
                            _modifications[key] = mod;
                        }
                        if (string.IsNullOrEmpty(fl.OriginalPlace)) fl.OriginalPlace = fl.Place;
                        fl.Place = newPlace;
                        mod.ModifiedPlace = newPlace;
                        mod.IsGroupModification = isGroup;
                        mod.GroupCode = grpCode;
                        toSync.Add((mod, fl));
                    }
                }

                foreach (var item in toSync)
                {
                    await SyncModificationToFirebaseAsync(item.mod, item.fl);
                }
            }
            else
            {
                LessonModification mod;
                lock (_collectionsLock)
                {
                    var key = GetLessonKey(lesson);
                    if (!_modifications.TryGetValue(key, out mod!))
                    {
                        mod = new LessonModification
                        {
                            LessonKey = key,
                            Title = lesson.Title,
                            OriginalStart = lesson.OriginalStart != default ? lesson.OriginalStart : lesson.Start,
                            IsGroupModification = isGroup,
                            GroupCode = grpCode
                        };
                        _modifications[key] = mod;
                    }
                    if (string.IsNullOrEmpty(lesson.OriginalPlace)) lesson.OriginalPlace = lesson.Place;

                    lesson.Place = newPlace;
                    mod.ModifiedPlace = newPlace;
                    mod.IsGroupModification = isGroup;
                    mod.GroupCode = grpCode;
                }

                await SyncModificationToFirebaseAsync(mod, lesson);
            }

            SaveModificationsToDisk();
            SaveCacheToDisk();
            TriggerReminderSyncInBackground();
            OnScheduleLoaded?.Invoke();
            return count;
        }

        public async Task<bool> AddTaskOrExamAsync(Lesson lesson, bool isExam, string details, bool isGlobal = false)
        {
            if (lesson == null) return false;

            bool canPublishGroup = LessonModification.CanPublishGlobalTaskOrExam(_appState?.HasManagementPrivileges == true, _appState?.GroupCode);
            if (isGlobal && !canPublishGroup)
            {
                return false;
            }

            string currentUserKey = GetCurrentUserKey();
            var key = GetLessonKey(lesson);
            LessonModification? firebasePayload = null;
            string? groupCode = _appState?.GroupCode;

            lock (_collectionsLock)
            {
                if (!_modifications.TryGetValue(key, out var mod) || mod == null)
                {
                    mod = new LessonModification
                    {
                        LessonKey = key,
                        Title = BuildSafeModificationTitle(lesson.Title),
                        OriginalStart = lesson.OriginalStart != default ? lesson.OriginalStart : lesson.Start
                    };
                    _modifications[key] = mod;
                }
                else
                {
                    mod.LessonKey = key;
                    mod.Title = BuildSafeModificationTitle(!string.IsNullOrWhiteSpace(mod.Title) ? mod.Title : lesson.Title);
                    if (mod.OriginalStart == default)
                    {
                        mod.OriginalStart = lesson.OriginalStart != default ? lesson.OriginalStart : lesson.Start;
                    }
                }

                if (isExam)
                {
                    lesson.HasExam = true;
                    lesson.IsHighPriority = true;
                    mod.HasExam = true;
                }
                else
                {
                    lesson.HasTask = true;
                    mod.HasTask = true;
                }

                var safeDetails = details ?? string.Empty;
                lesson.TaskDetails = safeDetails;
                lesson.IsTaskOrExamGlobal = isGlobal;
                lesson.TaskAuthorId = currentUserKey;

                mod.TaskDetails = safeDetails;
                mod.IsTaskOrExamGlobal = isGlobal;
                mod.TaskAuthorId = currentUserKey;

                if (isGlobal)
                {
                    mod.IsGroupModification = true;
                    mod.GroupCode = groupCode;
                    firebasePayload = BuildGroupModificationPayload(mod, lesson);
                }
                else
                {
                    firebasePayload = BuildPersonalModificationPayload(mod, lesson);
                }

                ApplyModificationsLocked(_lessons);
                if (_godModeLessons.Count > 0) ApplyModificationsLocked(_godModeLessons);
            }

            SaveModificationsToDisk();
            SaveCacheToDisk();

            if (_firebaseService != null && firebasePayload != null)
            {
                if (isGlobal && !string.IsNullOrWhiteSpace(groupCode))
                {
                    await _firebaseService.PublishGroupModificationAsync(groupCode, key, firebasePayload);
                }
                else if (!isGlobal && !string.IsNullOrWhiteSpace(currentUserKey))
                {
                    await _firebaseService.PublishPersonalModificationAsync(currentUserKey, key, firebasePayload);
                }
            }

            OnScheduleLoaded?.Invoke();
            return true;
        }

        public async Task<bool> RemoveTaskOrExamAsync(Lesson lesson, bool? isExam = null)
        {
            if (lesson == null) return false;

            var key = GetLessonKey(lesson);
            string currentUserKey = GetCurrentUserKey();
            string? groupCode = _appState?.GroupCode;
            bool hasManagement = _appState?.HasManagementPrivileges == true;

            bool wasGlobalEntry;
            bool shouldDeleteCloudNode = false;
            LessonModification? updatedPayload = null;
            FirebaseEvent? updatedGroupEvent = null;

            lock (_collectionsLock)
            {
                _modifications.TryGetValue(key, out var mod);
                wasGlobalEntry = mod != null ? mod.GetEffectiveIsTaskOrExamGlobal() : lesson.IsTaskOrExamGlobal;

                if (!LessonModification.CanDeleteTaskOrExam(wasGlobalEntry, hasManagement))
                {
                    return false;
                }

                if (mod != null)
                {
                    mod.LessonKey = key;
                    mod.Title = BuildSafeModificationTitle(!string.IsNullOrWhiteSpace(mod.Title) ? mod.Title : lesson.Title);
                    if (mod.OriginalStart == default)
                    {
                        mod.OriginalStart = lesson.OriginalStart != default ? lesson.OriginalStart : lesson.Start;
                    }

                    mod.ClearTaskOrExam(isExam);

                    if (wasGlobalEntry)
                    {
                        if (mod.HasActiveModifications())
                        {
                            updatedPayload = BuildGroupModificationPayload(mod, lesson);
                            if (mod.HasNonTaskModifications())
                            {
                                updatedGroupEvent = new FirebaseEvent
                                {
                                    Uid = FirebaseService.SanitizeKey(mod.LessonKey),
                                    Title = lesson.Title,
                                    Type = lesson.Type,
                                    Start = mod.ModifiedStart ?? lesson.Start,
                                    End = mod.ModifiedEnd ?? lesson.End,
                                    Place = mod.ModifiedPlace ?? lesson.Place,
                                    Desc = mod.CancelReason ?? lesson.Desc,
                                    TargetGroup = lesson.Group,
                                    IsCanceled = mod.IsCanceled,
                                    IsPersonal = false,
                                    IsHighPriority = mod.HasExam,
                                    OriginalStart = mod.OriginalStart,
                                    OriginalEnd = lesson.OriginalEnd != default ? lesson.OriginalEnd : lesson.End,
                                    OriginalPlace = !string.IsNullOrEmpty(lesson.OriginalPlace) ? lesson.OriginalPlace : lesson.Place
                                };
                            }
                        }
                        else
                        {
                            _modifications.Remove(key);
                            shouldDeleteCloudNode = true;
                        }
                    }
                    else
                    {
                        if (mod.IsGroupModification && mod.HasNonTaskModifications())
                        {
                            // Zachowujemy modyfikację grupową starosty (np. zmiana sali), kasujemy tylko prywatny węzeł studenta
                            shouldDeleteCloudNode = true;
                        }
                        else if (mod.HasActiveModifications())
                        {
                            updatedPayload = BuildPersonalModificationPayload(mod, lesson);
                        }
                        else
                        {
                            _modifications.Remove(key);
                            shouldDeleteCloudNode = true;
                        }
                    }
                }
                else
                {
                    shouldDeleteCloudNode = true;
                }

                if (isExam == true)
                {
                    lesson.HasExam = false;
                    lesson.IsHighPriority = false;
                }
                else if (isExam == false)
                {
                    lesson.HasTask = false;
                }
                else
                {
                    lesson.HasExam = false;
                    lesson.HasTask = false;
                    lesson.IsHighPriority = false;
                }

                if (!lesson.HasExam && !lesson.HasTask)
                {
                    lesson.TaskDetails = string.Empty;
                    lesson.IsTaskOrExamGlobal = false;
                    lesson.TaskAuthorId = string.Empty;
                }

                ApplyModificationsLocked(_lessons);
                if (_godModeLessons.Count > 0) ApplyModificationsLocked(_godModeLessons);
            }

            SaveModificationsToDisk();
            SaveCacheToDisk();

            if (_firebaseService != null)
            {
                if (wasGlobalEntry && !string.IsNullOrWhiteSpace(groupCode))
                {
                    if (shouldDeleteCloudNode)
                    {
                        await _firebaseService.DeleteGroupModificationAsync(groupCode, key);
                        await _firebaseService.DeleteGroupEventAsync(groupCode, FirebaseService.SanitizeKey(key));
                    }
                    else
                    {
                        if (updatedPayload != null)
                        {
                            await _firebaseService.PublishGroupModificationAsync(groupCode, key, updatedPayload);
                        }
                        if (updatedGroupEvent != null)
                        {
                            await _firebaseService.PublishGroupEventAsync(groupCode, updatedGroupEvent);
                        }
                    }
                }
                else if (!wasGlobalEntry && !string.IsNullOrWhiteSpace(currentUserKey))
                {
                    if (shouldDeleteCloudNode)
                    {
                        await _firebaseService.DeletePersonalModificationAsync(currentUserKey, key);
                    }
                    else if (updatedPayload != null)
                    {
                        await _firebaseService.PublishPersonalModificationAsync(currentUserKey, key, updatedPayload);
                    }
                }
            }

            OnScheduleLoaded?.Invoke();
            return true;
        }

        public async Task AddCustomEventAsync(Lesson ev)
        {
            // Security check: Only users with management privileges can publish group/STAR events
            bool canPublishGroup = _appState != null && !string.IsNullOrEmpty(_appState.GroupCode) && _appState.HasManagementPrivileges;
            if ((!ev.IsPersonal || ev.Type == "STAR") && !canPublishGroup)
            {
                ev.IsPersonal = true;
                ev.Type = "WŁASNE";
                ev.Group = "JA";
                ev.Person = "Ja";
            }

            lock (_collectionsLock)
            {
                if (ev.Id <= 0) ev.Id = ScheduleLogic.GenerateUniqueEventId(CustomEvents.Select(c => c.Id));
                CustomEvents.RemoveAll(c => c.Id == ev.Id || (c.Title == ev.Title && c.Start == ev.Start && c.IsPersonal == ev.IsPersonal));
                CustomEvents.Add(ev);
            }
            SaveCustomEventsToDisk();

            if (_firebaseService != null)
            {
                if (!ev.IsPersonal || ev.Type == "STAR")
                {
                    if (canPublishGroup)
                    {
                        var fbEvent = new FirebaseEvent
                        {
                            Uid = "STAR_" + ev.Id,
                            Title = ev.Title,
                            Type = "STAR",
                            Start = ev.Start,
                            End = ev.End,
                            Place = ev.Place ?? "",
                            Desc = ev.Desc ?? "",
                            TargetGroup = "ALL",
                            IsCanceled = false,
                            IsPersonal = false,
                            IsHighPriority = ev.IsHighPriority,
                            OriginalStart = ev.OriginalStart != default ? ev.OriginalStart : ev.Start,
                            OriginalEnd = ev.OriginalEnd != default ? ev.OriginalEnd : ev.End,
                            OriginalPlace = ev.Place ?? ""
                        };
                        await _firebaseService.PublishGroupEventAsync(_appState!.GroupCode, fbEvent);
                    }
                }
                else
                {
                    string userKey = GetCurrentUserKey();
                    if (!string.IsNullOrEmpty(userKey))
                    {
                        var fbEvent = new FirebaseEvent
                        {
                            Uid = "USER_" + ev.Id,
                            Title = ev.Title,
                            Type = "WŁASNE",
                            Start = ev.Start,
                            End = ev.End,
                            Place = ev.Place ?? "",
                            Desc = ev.Desc ?? "",
                            TargetGroup = "JA",
                            IsCanceled = false,
                            IsPersonal = true,
                            IsHighPriority = ev.IsHighPriority,
                            OriginalStart = ev.OriginalStart != default ? ev.OriginalStart : ev.Start,
                            OriginalEnd = ev.OriginalEnd != default ? ev.OriginalEnd : ev.End,
                            OriginalPlace = ev.Place ?? ""
                        };
                        await _firebaseService.PublishPersonalEventAsync(userKey, fbEvent);
                    }
                }
            }

            TriggerReminderSyncInBackground();
            OnScheduleLoaded?.Invoke();
        }

        public async Task DeleteCustomEventAsync(Lesson ev)
        {
            if (ev == null) return;
            bool isGroupEvent = !ev.IsPersonal || ev.Type == "STAR";
            bool canManageGroup = _appState != null && !string.IsNullOrEmpty(_appState.GroupCode) && _appState.HasManagementPrivileges;
            if (isGroupEvent && !canManageGroup)
            {
                return;
            }

            lock (_collectionsLock)
            {
                CustomEvents.RemoveAll(c => c.Id == ev.Id || (c.Title == ev.Title && c.Start == ev.Start && c.IsPersonal == ev.IsPersonal));
            }
            SaveCustomEventsToDisk();

            if (_firebaseService != null)
            {
                if (isGroupEvent)
                {
                    if (canManageGroup && _appState != null && !string.IsNullOrEmpty(_appState.GroupCode))
                    {
                        string uid = "STAR_" + ev.Id;
                        await _firebaseService.DeleteGroupEventAsync(_appState.GroupCode, uid);
                    }
                }
                else
                {
                    string userKey = GetCurrentUserKey();
                    if (!string.IsNullOrEmpty(userKey))
                    {
                        string uid = "USER_" + ev.Id;
                        await _firebaseService.DeletePersonalEventAsync(userKey, uid);
                    }
                }
            }

            TriggerReminderSyncInBackground();
            OnScheduleLoaded?.Invoke();
        }

        private async Task SyncModificationToFirebaseAsync(LessonModification mod, Lesson lesson)
        {
            if (_firebaseService == null) return;

            // 1. Jeśli to modyfikacja starosty/admina dla grupy
            if (_appState != null && !string.IsNullOrEmpty(_appState.GroupCode) && _appState.HasManagementPrivileges)
            {
                mod.IsGroupModification = true;
                mod.GroupCode = _appState.GroupCode;
                try
                {
                    var fbEvent = new FirebaseEvent
                    {
                        Uid = FirebaseService.SanitizeKey(mod.LessonKey),
                        Title = lesson.Title,
                        Type = lesson.Type,
                        Start = lesson.Start,
                        End = lesson.End,
                        Place = lesson.Place,
                        Desc = lesson.Desc,
                        TargetGroup = lesson.Group,
                        IsCanceled = mod.IsCanceled,
                        IsPersonal = false,
                        IsHighPriority = mod.HasExam && mod.GetEffectiveIsTaskOrExamGlobal(),
                        OriginalStart = lesson.OriginalStart != default ? lesson.OriginalStart : lesson.Start,
                        OriginalEnd = lesson.OriginalEnd != default ? lesson.OriginalEnd : lesson.End,
                        OriginalPlace = !string.IsNullOrEmpty(lesson.OriginalPlace) ? lesson.OriginalPlace : lesson.Place
                    };
                    await _firebaseService.PublishGroupEventAsync(_appState.GroupCode, fbEvent);
                    if (mod.GetEffectiveIsTaskOrExamGlobal() && (mod.HasExam || mod.HasTask))
                    {
                        await _firebaseService.PublishGroupModificationAsync(_appState.GroupCode, mod.LessonKey, BuildGroupModificationPayload(mod, lesson));
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ScheduleService] Błąd synchronizacji modyfikacji grupy z Firebase: {ex.Message}");
                }
            }
            else
            {
                // 2. Synchronizacja osobista dla użytkownika (między urządzeniami) — TYLKO dla modyfikacji czysto osobistych
                mod.IsGroupModification = false;
                string userKey = GetCurrentUserKey();
                if (!string.IsNullOrEmpty(userKey))
                {
                    try
                    {
                        await _firebaseService.PublishPersonalModificationAsync(userKey, mod.LessonKey, mod);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[ScheduleService] Błąd synchronizacji modyfikacji osobistej z Firebase: {ex.Message}");
                    }
                }
            }
        }
    }
}
