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
                    l.ExamDetails = mod.HasExam ? mod.GetEffectiveExamDetails() : string.Empty;
                    l.IsExamGlobal = mod.HasExam && mod.GetEffectiveIsExamGlobal();
                    l.ExamAuthorId = mod.HasExam ? (mod.ExamAuthorId ?? string.Empty) : string.Empty;

                    l.HasTask = mod.HasTask;
                    l.TaskDetails = mod.HasTask ? (mod.TaskDetails ?? string.Empty) : string.Empty;
                    l.IsTaskGlobal = mod.HasTask && mod.GetEffectiveIsTaskGlobal();
                    l.TaskAuthorId = mod.HasTask ? (mod.TaskAuthorId ?? string.Empty) : string.Empty;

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
                    l.ExamDetails = string.Empty;
                    l.IsExamGlobal = false;
                    l.ExamAuthorId = string.Empty;
                    l.HasTask = false;
                    l.TaskDetails = string.Empty;
                    l.IsTaskGlobal = false;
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

        private static LessonModification? BuildGroupModificationPayload(LessonModification source, Lesson? lesson = null)
        {
            bool hasGlobalExam = source.HasExam && source.GetEffectiveIsExamGlobal();
            bool hasGlobalTask = source.HasTask && source.GetEffectiveIsTaskGlobal();
            bool includeGroupStructural = source.IsGroupModification;
            var payload = new LessonModification
            {
                LessonKey = source.LessonKey,
                Title = BuildSafeModificationTitle(!string.IsNullOrWhiteSpace(source.Title) ? source.Title : lesson?.Title),
                OriginalStart = source.OriginalStart != default ? source.OriginalStart : (lesson != null && lesson.OriginalStart != default ? lesson.OriginalStart : lesson?.Start ?? default),
                IsCanceled = includeGroupStructural && source.IsCanceled,
                CancelReason = includeGroupStructural ? source.CancelReason : null,
                ModifiedStart = includeGroupStructural ? source.ModifiedStart : null,
                ModifiedEnd = includeGroupStructural ? source.ModifiedEnd : null,
                ModifiedPlace = includeGroupStructural ? source.ModifiedPlace : null,
                HasExam = hasGlobalExam,
                ExamDetails = hasGlobalExam ? source.GetEffectiveExamDetails() : null,
                IsExamGlobal = hasGlobalExam ? true : null,
                ExamAuthorId = hasGlobalExam ? source.ExamAuthorId : null,
                HasTask = hasGlobalTask,
                TaskDetails = hasGlobalTask ? source.TaskDetails : null,
                IsTaskGlobal = hasGlobalTask ? true : null,
                TaskAuthorId = hasGlobalTask ? source.TaskAuthorId : null,
                IsGroupModification = true,
                GroupCode = source.GroupCode
            };
            return payload.HasActiveModifications() ? payload : null;
        }

        private static LessonModification? BuildPersonalModificationPayload(LessonModification source, Lesson? lesson = null)
        {
            bool hasPersonalExam = source.HasExam && !source.GetEffectiveIsExamGlobal();
            bool hasPersonalTask = source.HasTask && !source.GetEffectiveIsTaskGlobal();
            bool includePersonalStructural = !source.IsGroupModification;
            var payload = new LessonModification
            {
                LessonKey = source.LessonKey,
                Title = BuildSafeModificationTitle(!string.IsNullOrWhiteSpace(source.Title) ? source.Title : lesson?.Title),
                OriginalStart = source.OriginalStart != default ? source.OriginalStart : (lesson != null && lesson.OriginalStart != default ? lesson.OriginalStart : lesson?.Start ?? default),
                IsCanceled = includePersonalStructural && source.IsCanceled,
                CancelReason = includePersonalStructural ? source.CancelReason : null,
                ModifiedStart = includePersonalStructural ? source.ModifiedStart : null,
                ModifiedEnd = includePersonalStructural ? source.ModifiedEnd : null,
                ModifiedPlace = includePersonalStructural ? source.ModifiedPlace : null,
                HasExam = hasPersonalExam,
                ExamDetails = hasPersonalExam ? source.GetEffectiveExamDetails() : null,
                IsExamGlobal = hasPersonalExam ? false : null,
                ExamAuthorId = hasPersonalExam ? source.ExamAuthorId : null,
                HasTask = hasPersonalTask,
                TaskDetails = hasPersonalTask ? source.TaskDetails : null,
                IsTaskGlobal = hasPersonalTask ? false : null,
                TaskAuthorId = hasPersonalTask ? source.TaskAuthorId : null,
                IsGroupModification = false,
                GroupCode = null
            };
            return payload.HasActiveModifications() ? payload : null;
        }

        private void RecordOwnLessonNotificationSignatureLocked(string key, LessonModification mod, Lesson lesson)
        {
            var effectiveStart = mod.ModifiedStart ?? lesson.Start;
            var effectivePlace = mod.ModifiedPlace ?? lesson.Place;
            var sig = BuildLessonNotificationSignature(key, mod.IsCanceled, effectiveStart, effectivePlace);
            RecordKnownLessonNotificationSignatureLocked(sig, persist: true);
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
                ApplyModificationsLocked(_lessons);
                if (_godModeLessons.Count > 0) ApplyModificationsLocked(_godModeLessons);
                if (isGroup)
                {
                    RecordOwnLessonNotificationSignatureLocked(key, mod, lesson);
                }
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
                ApplyModificationsLocked(_lessons);
                if (_godModeLessons.Count > 0) ApplyModificationsLocked(_godModeLessons);
                if (isGroup && mod != null)
                {
                    RecordOwnLessonNotificationSignatureLocked(key, mod, lesson);
                }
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
                ApplyModificationsLocked(_lessons);
                if (_godModeLessons.Count > 0) ApplyModificationsLocked(_godModeLessons);
                if (isGroup)
                {
                    RecordOwnLessonNotificationSignatureLocked(key, mod, lesson);
                }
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
                        if (isGroup)
                        {
                            RecordOwnLessonNotificationSignatureLocked(key, mod, fl);
                        }
                        toSync.Add((mod, fl));
                    }
                    ApplyModificationsLocked(_lessons);
                    if (_godModeLessons.Count > 0) ApplyModificationsLocked(_godModeLessons);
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
                    ApplyModificationsLocked(_lessons);
                    if (_godModeLessons.Count > 0) ApplyModificationsLocked(_godModeLessons);
                    if (isGroup)
                    {
                        RecordOwnLessonNotificationSignatureLocked(key, mod, lesson);
                    }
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

                var safeDetails = details ?? string.Empty;
                if (isExam)
                {
                    lesson.HasExam = true;
                    lesson.ExamDetails = safeDetails;
                    lesson.IsExamGlobal = isGlobal;
                    lesson.ExamAuthorId = currentUserKey;
                    lesson.IsHighPriority = true;

                    mod.HasExam = true;
                    mod.ExamDetails = safeDetails;
                    mod.IsExamGlobal = isGlobal;
                    mod.ExamAuthorId = currentUserKey;
                }
                else
                {
                    lesson.HasTask = true;
                    lesson.TaskDetails = safeDetails;
                    lesson.IsTaskGlobal = isGlobal;
                    lesson.TaskAuthorId = currentUserKey;

                    mod.HasTask = true;
                    mod.TaskDetails = safeDetails;
                    mod.IsTaskGlobal = isGlobal;
                    mod.TaskAuthorId = currentUserKey;
                }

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

            bool touchGlobal = false;
            bool touchPersonal = false;
            bool deleteGroupNode = false;
            bool deletePersonalNode = false;
            LessonModification? updatedGroupPayload = null;
            LessonModification? updatedPersonalPayload = null;
            FirebaseEvent? updatedGroupEvent = null;

            lock (_collectionsLock)
            {
                _modifications.TryGetValue(key, out var mod);

                bool targetExam = isExam != false && (mod != null ? mod.HasExam : lesson.HasExam);
                bool targetTask = isExam != true && (mod != null ? mod.HasTask : lesson.HasTask);
                if (!targetExam && !targetTask)
                {
                    return false;
                }

                bool examIsGlobal = targetExam && (mod != null ? mod.GetEffectiveIsExamGlobal() : lesson.IsExamGlobal);
                bool taskIsGlobal = targetTask && (mod != null ? mod.GetEffectiveIsTaskGlobal() : lesson.IsTaskGlobal);

                if ((targetExam && !LessonModification.CanDeleteTaskOrExam(examIsGlobal, hasManagement))
                    || (targetTask && !LessonModification.CanDeleteTaskOrExam(taskIsGlobal, hasManagement)))
                {
                    return false;
                }

                touchGlobal = examIsGlobal || taskIsGlobal;
                touchPersonal = (targetExam && !examIsGlobal) || (targetTask && !taskIsGlobal);

                if (mod != null)
                {
                    mod.LessonKey = key;
                    mod.Title = BuildSafeModificationTitle(!string.IsNullOrWhiteSpace(mod.Title) ? mod.Title : lesson.Title);
                    if (mod.OriginalStart == default)
                    {
                        mod.OriginalStart = lesson.OriginalStart != default ? lesson.OriginalStart : lesson.Start;
                    }

                    mod.ClearTaskOrExam(isExam);

                    if (touchGlobal)
                    {
                        updatedGroupPayload = BuildGroupModificationPayload(mod, lesson);
                        if (updatedGroupPayload == null)
                        {
                            deleteGroupNode = true;
                        }
                        else if (mod.HasNonTaskModifications() && mod.IsGroupModification)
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
                                IsHighPriority = mod.HasExam && mod.GetEffectiveIsExamGlobal(),
                                OriginalStart = mod.OriginalStart,
                                OriginalEnd = lesson.OriginalEnd != default ? lesson.OriginalEnd : lesson.End,
                                OriginalPlace = !string.IsNullOrEmpty(lesson.OriginalPlace) ? lesson.OriginalPlace : lesson.Place
                            };
                        }
                    }

                    if (touchPersonal)
                    {
                        updatedPersonalPayload = BuildPersonalModificationPayload(mod, lesson);
                        if (updatedPersonalPayload == null)
                        {
                            deletePersonalNode = true;
                        }
                    }

                    if (!mod.HasActiveModifications())
                    {
                        _modifications.Remove(key);
                    }
                }
                else
                {
                    deleteGroupNode = touchGlobal;
                    deletePersonalNode = touchPersonal;
                }

                if (isExam != false)
                {
                    lesson.HasExam = false;
                    lesson.ExamDetails = string.Empty;
                    lesson.IsExamGlobal = false;
                    lesson.ExamAuthorId = string.Empty;
                    lesson.IsHighPriority = false;
                }
                if (isExam != true)
                {
                    lesson.HasTask = false;
                    lesson.TaskDetails = string.Empty;
                    lesson.IsTaskGlobal = false;
                    lesson.TaskAuthorId = string.Empty;
                }

                ApplyModificationsLocked(_lessons);
                if (_godModeLessons.Count > 0) ApplyModificationsLocked(_godModeLessons);
            }

            SaveModificationsToDisk();
            SaveCacheToDisk();

            if (_firebaseService != null)
            {
                if (touchGlobal && !string.IsNullOrWhiteSpace(groupCode))
                {
                    if (deleteGroupNode)
                    {
                        await _firebaseService.DeleteGroupModificationAsync(groupCode, key);
                        await _firebaseService.DeleteGroupEventAsync(groupCode, FirebaseService.SanitizeKey(key));
                    }
                    else
                    {
                        if (updatedGroupPayload != null)
                        {
                            await _firebaseService.PublishGroupModificationAsync(groupCode, key, updatedGroupPayload);
                        }
                        if (updatedGroupEvent != null)
                        {
                            await _firebaseService.PublishGroupEventAsync(groupCode, updatedGroupEvent);
                        }
                    }
                }

                if (touchPersonal && !string.IsNullOrWhiteSpace(currentUserKey))
                {
                    if (deletePersonalNode)
                    {
                        await _firebaseService.DeletePersonalModificationAsync(currentUserKey, key);
                    }
                    else if (updatedPersonalPayload != null)
                    {
                        await _firebaseService.PublishPersonalModificationAsync(currentUserKey, key, updatedPersonalPayload);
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
                        IsHighPriority = mod.HasExam && mod.GetEffectiveIsExamGlobal(),
                        OriginalStart = lesson.OriginalStart != default ? lesson.OriginalStart : lesson.Start,
                        OriginalEnd = lesson.OriginalEnd != default ? lesson.OriginalEnd : lesson.End,
                        OriginalPlace = !string.IsNullOrEmpty(lesson.OriginalPlace) ? lesson.OriginalPlace : lesson.Place
                    };
                    await _firebaseService.PublishGroupEventAsync(_appState.GroupCode, fbEvent);
                    if ((mod.HasExam && mod.GetEffectiveIsExamGlobal()) || (mod.HasTask && mod.GetEffectiveIsTaskGlobal()))
                    {
                        var groupPayload = BuildGroupModificationPayload(mod, lesson);
                        if (groupPayload != null)
                        {
                            await _firebaseService.PublishGroupModificationAsync(_appState.GroupCode, mod.LessonKey, groupPayload);
                        }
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
