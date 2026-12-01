using Portal_Studenta.Models;
using System.Text.Json;
using Microsoft.Maui.Storage;

namespace Portal_Studenta.Services
{
    public partial class ScheduleService
    {
        private void WriteFileAsyncInBackground(string path, string content)
        {
            _ = Task.Run(async () =>
            {
                await _diskIoLock.WaitAsync();
                try
                {
                    await File.WriteAllTextAsync(path, content);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ScheduleService] Błąd asynchronicznego zapisu na dysk ({Path.GetFileName(path)}): {ex.Message}");
                }
                finally
                {
                    _diskIoLock.Release();
                }
            });
        }

        private void LoadModificationsFromDisk()
        {
            try
            {
                if (File.Exists(ModificationsFilePath))
                {
                    var json = File.ReadAllText(ModificationsFilePath);
                    var list = JsonSerializer.Deserialize<List<LessonModification>>(json);
                    if (list != null)
                    {
                        lock (_collectionsLock)
                        {
                            var normalized = new Dictionary<string, LessonModification>(StringComparer.OrdinalIgnoreCase);
                            foreach (var mod in list)
                            {
                                if (mod == null || string.IsNullOrWhiteSpace(mod.LessonKey)) continue;
                                var safeKey = FirebaseSecurityHelper.SanitizeKey(mod.LessonKey);
                                mod.LessonKey = safeKey;
                                normalized[safeKey] = mod;
                            }
                            _modifications = normalized;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ScheduleService] Błąd odczytu modyfikacji: {ex.Message}");
            }
        }

        private void SaveModificationsToDisk()
        {
            try
            {
                List<LessonModification> snapshot;
                lock (_collectionsLock)
                {
                    snapshot = _modifications.Values.ToList();
                }
                var json = JsonSerializer.Serialize(snapshot, IndentedJsonOptions);
                WriteFileAsyncInBackground(ModificationsFilePath, json);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ScheduleService] Błąd zapisu modyfikacji: {ex.Message}");
            }
        }

        private void LoadCustomEventsFromDisk()
        {
            try
            {
                if (File.Exists(CustomEventsFilePath))
                {
                    var json = File.ReadAllText(CustomEventsFilePath);
                    var cached = JsonSerializer.Deserialize<List<Lesson>>(json);
                    if (cached != null)
                    {
                        lock (_collectionsLock)
                        {
                            CustomEvents = cached;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ScheduleService] Błąd odczytu wydarzeń własnych/grupy: {ex.Message}");
            }
        }

        public void SaveCustomEventsToDisk()
        {
            try
            {
                List<Lesson> snapshot;
                lock (_collectionsLock)
                {
                    snapshot = CustomEvents.ToList();
                }
                var json = JsonSerializer.Serialize(snapshot, IndentedJsonOptions);
                WriteFileAsyncInBackground(CustomEventsFilePath, json);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ScheduleService] Błąd zapisu wydarzeń własnych/grupy: {ex.Message}");
            }
        }

        private const int CurrentScheduleCacheVersion = 3;

        private void LoadCacheFromDisk()
        {
            try
            {
                int cacheVer = Preferences.Default.Get("schedule_cache_version", 1);
                if (cacheVer < 2)
                {
                    if (File.Exists(CacheFilePath))
                    {
                        File.Delete(CacheFilePath);
                    }
                    Preferences.Default.Set("schedule_cache_version", CurrentScheduleCacheVersion);
                    _lecturersCache.Clear();
                    _requiresTitleCacheRefresh = false;
                    LastUsosFetchTime = null;
                    lock (_collectionsLock)
                    {
                        _lessons.Clear();
                    }
                    return;
                }

                if (cacheVer < CurrentScheduleCacheVersion)
                {
                    _lecturersCache.Clear();
                    if (File.Exists(CacheFilePath))
                    {
                        LastUsosFetchTime = null;
                        _requiresTitleCacheRefresh = true;
                    }
                    else
                    {
                        Preferences.Default.Set("schedule_cache_version", CurrentScheduleCacheVersion);
                    }
                }

                if (File.Exists(CacheFilePath))
                {
                    var json = File.ReadAllText(CacheFilePath);
                    var cached = JsonSerializer.Deserialize<List<Lesson>>(json);
                    if (cached != null && cached.Any())
                    {
                        List<Lesson> reminderSnapshot;
                        lock (_collectionsLock)
                        {
                            _lessons = cached;
                            ApplyModifications(_lessons);
                            IsLoaded = true;
                            reminderSnapshot = _lessons.ToList();
                        }
                        _ = _notificationService?.ScheduleUpcomingClassRemindersAsync(reminderSnapshot);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ScheduleService] Błąd odczytu cache harmonogramu: {ex.Message}");
            }
        }

        private void SaveCacheToDisk()
        {
            try
            {
                List<Lesson> snapshot;
                lock (_collectionsLock)
                {
                    snapshot = _lessons.ToList();
                }
                var json = JsonSerializer.Serialize(snapshot, IndentedJsonOptions);
                WriteFileAsyncInBackground(CacheFilePath, json);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ScheduleService] Błąd zapisu cache harmonogramu: {ex.Message}");
            }
        }
    }
}
