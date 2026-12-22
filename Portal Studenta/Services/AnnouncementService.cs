using System.Collections.Generic;
using System.Linq;
using Microsoft.Maui.Storage;

namespace Portal_Studenta.Services
{
    public class AnnouncementService
    {
        internal const string KnownAnnouncementsPrefKey = "known_announcements";
        internal const string DevBaselineSeededPrefKey = "notif_baseline_dev_announcements";
        internal const string AnnouncementsBaselineGroupPrefKey = "notif_baseline_group_announcements";

        private readonly FirebaseService _firebaseService;
        private readonly AppState _appState;
        private readonly NotificationService? _notificationService;

        public AnnouncementService(FirebaseService firebaseService, AppState appState, NotificationService? notificationService = null)
        {
            _firebaseService = firebaseService;
            _appState = appState;
            _notificationService = notificationService;
        }

        public static void MarkAnnouncementAsKnown(string? uid)
        {
            if (string.IsNullOrWhiteSpace(uid)) return;
            try
            {
                var knownRaw = Preferences.Default.Get(KnownAnnouncementsPrefKey, "");
                var knownIds = (knownRaw ?? "")
                    .Split(';', StringSplitOptions.RemoveEmptyEntries)
                    .ToHashSet(StringComparer.Ordinal);
                if (knownIds.Add(uid))
                {
                    Preferences.Default.Set(KnownAnnouncementsPrefKey, string.Join(";", knownIds.TakeLast(100)));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AnnouncementService] MarkAnnouncementAsKnown error: {ex.Message}");
            }
        }

        public async Task<List<AnnouncementItem>> GetAnnouncementsAsync()
        {
            var allNews = new List<AnnouncementItem>();

            // 1. Zawsze pobieraj ogłoszenia systemowe (Dev)
            var systemNews = await _firebaseService.GetSystemAnnouncementsAsync();
            allNews.AddRange(systemNews);

            var nowUtc = DateTime.UtcNow;

            // 2. Jeśli student jest w grupie, pobierz ogłoszenia Starosty
            string normalizedGroup = string.IsNullOrWhiteSpace(_appState.GroupCode)
                ? string.Empty
                : FirebaseService.SanitizeKey(_appState.GroupCode).ToUpperInvariant();
            if (!string.IsNullOrEmpty(normalizedGroup))
            {
                var groupNews = await _firebaseService.GetAnnouncementsAsync(_appState.GroupCode);

                foreach (var item in groupNews)
                {
                    if (item.ExpireDate != default && AnnouncementLogic.NormalizeToUtc(item.ExpireDate) < nowUtc)
                    {
                        // Autousuwanie wygasłych ogłoszeń wyłącznie z uprawnieniami zarządzania
                        if (_appState.HasManagementPrivileges)
                        {
                            _ = _firebaseService.DeleteAnnouncementAsync(_appState.GroupCode, item.Uid);
                        }
                    }
                    else
                    {
                        allNews.Add(item);
                    }
                }
            }

            // Powiadomienia o nowych ogłoszeniach (oddzielny baseline dla Dev i dla każdej grupy)
            ProcessIncomingAnnouncements(normalizedGroup, allNews);

            return AnnouncementLogic.FilterAndSort(allNews, DateTime.UtcNow);
        }

        internal void ProcessIncomingAnnouncements(string? normalizedGroupCode, IEnumerable<AnnouncementItem> items)
        {
            try
            {
                var knownRaw = Preferences.Default.Get(KnownAnnouncementsPrefKey, "");
                var knownIds = (knownRaw ?? "")
                    .Split(';', StringSplitOptions.RemoveEmptyEntries)
                    .ToHashSet(StringComparer.Ordinal);

                bool devBaselineSeeded = Preferences.Default.Get(DevBaselineSeededPrefKey, false);
                string groupBaseline = Preferences.Default.Get(AnnouncementsBaselineGroupPrefKey, string.Empty);
                var currentGroup = normalizedGroupCode?.Trim().ToUpperInvariant() ?? string.Empty;

                var itemList = items.Where(i => i != null && !string.IsNullOrEmpty(i.Uid)).ToList();
                var systemItems = itemList.Where(i => i.IsSystem).ToList();
                foreach (var item in systemItems)
                {
                    if (knownIds.Add(item.Uid) && devBaselineSeeded)
                    {
                        _notificationService?.NotifyUrgentAnnouncement(item);
                    }
                }
                if (!devBaselineSeeded && systemItems.Count > 0)
                {
                    Preferences.Default.Set(DevBaselineSeededPrefKey, true);
                }

                if (!string.IsNullOrEmpty(currentGroup))
                {
                    var groupByUid = itemList
                        .Where(i => !i.IsSystem)
                        .GroupBy(i => i.Uid, StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

                    var (toNotify, updatedBaseline, _) = NotificationScheduleLogic.EvaluateGroupNotificationBatch(
                        currentGroup,
                        groupBaseline,
                        knownIds,
                        groupByUid.Keys,
                        canCommitBaseline: true);

                    foreach (var uid in toNotify)
                    {
                        if (groupByUid.TryGetValue(uid, out var item))
                        {
                            _notificationService?.NotifyUrgentAnnouncement(item);
                        }
                    }

                    if (!string.Equals(groupBaseline, updatedBaseline, StringComparison.OrdinalIgnoreCase))
                    {
                        Preferences.Default.Set(AnnouncementsBaselineGroupPrefKey, updatedBaseline);
                    }
                }

                Preferences.Default.Set(KnownAnnouncementsPrefKey, string.Join(";", knownIds.TakeLast(200)));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AnnouncementService] Notification check error: {ex.Message}");
            }
        }

        public async Task AddAnnouncementAsync(AnnouncementItem item)
        {
            if (item == null) throw new ArgumentNullException(nameof(item));
            if (string.IsNullOrEmpty(_appState.GroupCode)) return;

            if (!_appState.HasManagementPrivileges)
            {
                throw new UnauthorizedAccessException("Brak uprawnień do dodawania ogłoszeń grupy.");
            }

            item.IsSystem = false;
            item.CreatedAt = DateTime.UtcNow;
            if (item.ExpireDate != default)
            {
                item.ExpireDate = AnnouncementLogic.NormalizeToUtc(item.ExpireDate);
            }
            MarkAnnouncementAsKnown(item.Uid);
            await _firebaseService.PublishAnnouncementAsync(_appState.GroupCode, item);
        }

        public async Task DeleteAnnouncementAsync(AnnouncementItem item)
        {
            if (item != null && !string.IsNullOrEmpty(_appState.GroupCode))
            {
                if (item.IsSystem)
                {
                    throw new UnauthorizedAccessException("Nie można usuwać ogłoszeń systemowych.");
                }
                if (!_appState.HasManagementPrivileges)
                {
                    throw new UnauthorizedAccessException("Brak uprawnień do usuwania ogłoszeń grupy.");
                }
                await _firebaseService.DeleteAnnouncementAsync(_appState.GroupCode, item.Uid);
            }
        }
    }
}
