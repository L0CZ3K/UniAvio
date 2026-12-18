using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Firebase.Database.Query;
using Microsoft.Maui.Storage;

namespace Portal_Studenta.Services
{
    public partial class FirebaseService
    {
        // --- OGŁOSZENIA (ANNOUNCEMENTS) ---

        public async Task PublishAnnouncementAsync(string groupCode, AnnouncementItem item)
        {
            if (string.IsNullOrWhiteSpace(groupCode) || item == null) return;
            try
            {
                groupCode = await ResolveGroupCodeAsync(groupCode);
                var key = SanitizeKey(string.IsNullOrEmpty(item.Uid) ? Guid.NewGuid().ToString() : item.Uid);
                item.Uid = key;
                // Ogłoszenia grupowe nigdy nie mogą podszywać się pod systemowe
                item.IsSystem = false;
                await _firebase.Child("groups").Child(groupCode).Child("announcements").Child(key).PutAsync(item);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd publikacji ogłoszenia: {FormatFirebaseError(ex)}");
            }
        }

        public async Task DeleteAnnouncementAsync(string groupCode, string key)
        {
            if (string.IsNullOrWhiteSpace(groupCode) || string.IsNullOrWhiteSpace(key)) return;
            try
            {
                groupCode = await ResolveGroupCodeAsync(groupCode);
                var sKey = SanitizeKey(key);
                await _firebase.Child("groups").Child(groupCode).Child("announcements").Child(sKey).DeleteAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania ogłoszenia: {FormatFirebaseError(ex)}");
            }
        }

        public async Task<List<AnnouncementItem>> GetAnnouncementsAsync(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return new List<AnnouncementItem>();
            try
            {
                groupCode = await ResolveGroupCodeAsync(groupCode);
                var events = await _firebase.Child("groups").Child(groupCode).Child("announcements").OnceAsync<AnnouncementItem>();
                return events.Select(x =>
                {
                    var obj = x.Object;
                    if (obj != null)
                    {
                        if (string.IsNullOrEmpty(obj.Uid)) obj.Uid = x.Key;
                        // Zapobiegaj podszywaniu się ogłoszeń grupowych pod komunikaty systemowe
                        obj.IsSystem = false;
                    }
                    return obj;
                }).Where(x => x != null).Cast<AnnouncementItem>().ToList();
            }
            catch
            {
                return new List<AnnouncementItem>();
            }
        }

        public async Task<List<AnnouncementItem>> GetSystemAnnouncementsAsync()
        {
            try
            {
                var events = await _firebase.Child("system_announcements").OnceAsync<AnnouncementItem>();
                var items = events.Select(x =>
                {
                    var obj = x.Object;
                    if (obj != null)
                    {
                        if (string.IsNullOrEmpty(obj.Uid)) obj.Uid = x.Key;
                        obj.IsSystem = true;
                        if (string.IsNullOrEmpty(obj.Author)) obj.Author = "System";
                    }
                    return obj;
                }).Where(x => x != null).Cast<AnnouncementItem>().ToList();

                if (items.Any())
                {
                    try
                    {
                        var json = JsonSerializer.Serialize(items);
                        Preferences.Default.Set("cached_system_announcements", json);
                    }
                    catch { }
                    return items;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania ogłoszeń systemowych: {FormatFirebaseError(ex)}");
            }

            // Fallback: pobierz z pamięci podręcznej (offline-first)
            try
            {
                var cachedJson = Preferences.Default.Get("cached_system_announcements", string.Empty);
                if (!string.IsNullOrEmpty(cachedJson))
                {
                    var cached = JsonSerializer.Deserialize<List<AnnouncementItem>>(cachedJson);
                    if (cached != null && cached.Any()) return cached.Where(x => x != null).Cast<AnnouncementItem>().ToList();
                }
            }
            catch { }

            return new List<AnnouncementItem>();
        }

        // --- OBSŁUGA ANKIET GRUPOWYCH (GROUP POLLS) ---

        public async Task<bool> CreateGroupPollAsync(string groupCode, GroupPoll poll)
        {
            if (string.IsNullOrWhiteSpace(groupCode) || poll == null) return false;
            try
            {
                var resolvedGroup = await ResolveGroupCodeAsync(groupCode);
                var sGroup = SanitizeKey(resolvedGroup).ToUpperInvariant();
                if (string.IsNullOrEmpty(poll.Id)) poll.Id = Guid.NewGuid().ToString("N");
                var sPollId = SanitizeKey(poll.Id);
                poll.GroupCode = sGroup;

                await _firebase.Child("groups").Child(sGroup).Child("polls").Child(sPollId).PutAsync(poll);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd tworzenia ankiety: {FormatFirebaseError(ex)}");
                return false;
            }
        }

        public async Task<bool> VoteGroupPollAsync(string groupCode, string pollId, string albumNumber, int optionIndex)
        {
            if (string.IsNullOrWhiteSpace(groupCode) || string.IsNullOrWhiteSpace(pollId) || optionIndex < 0) return false;
            try
            {
                var resolvedGroup = await ResolveGroupCodeAsync(groupCode);
                var sGroup = SanitizeKey(resolvedGroup).ToUpperInvariant();
                await SyncMembershipIfGroupRedirectedAsync(groupCode, sGroup);
                var sPollId = SanitizeKey(pollId);
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return false;

                var poll = await _firebase.Child("groups").Child(sGroup).Child("polls").Child(sPollId).OnceSingleAsync<GroupPoll>();
                if (poll == null || poll.IsClosed) return false;
                if (poll.Options != null && optionIndex >= poll.Options.Count) return false;

                await _firebase.Child("groups").Child(sGroup).Child("polls").Child(sPollId).Child("Votes").Child(sAlbum).PutAsync(optionIndex);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd oddawania głosu w ankiecie: {FormatFirebaseError(ex)}");
                return false;
            }
        }

        public async Task<bool> CloseGroupPollAsync(string groupCode, string pollId)
        {
            if (string.IsNullOrWhiteSpace(groupCode) || string.IsNullOrWhiteSpace(pollId)) return false;
            try
            {
                var resolvedGroup = await ResolveGroupCodeAsync(groupCode);
                var sGroup = SanitizeKey(resolvedGroup).ToUpperInvariant();
                var sPollId = SanitizeKey(pollId);

                await _firebase.Child("groups").Child(sGroup).Child("polls").Child(sPollId).Child("IsClosed").PutAsync(true);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd zamykania ankiety: {FormatFirebaseError(ex)}");
                return false;
            }
        }

        public async Task<bool> DeleteGroupPollAsync(string groupCode, string pollId)
        {
            if (string.IsNullOrWhiteSpace(groupCode) || string.IsNullOrWhiteSpace(pollId)) return false;
            try
            {
                var resolvedGroup = await ResolveGroupCodeAsync(groupCode);
                var sGroup = SanitizeKey(resolvedGroup).ToUpperInvariant();
                var sPollId = SanitizeKey(pollId);

                await _firebase.Child("groups").Child(sGroup).Child("polls").Child(sPollId).DeleteAsync();
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania ankiety: {FormatFirebaseError(ex)}");
                return false;
            }
        }

        public async Task<List<GroupPoll>> GetGroupPollsAsync(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return new List<GroupPoll>();
            try
            {
                var resolvedGroup = await ResolveGroupCodeAsync(groupCode);
                var sGroup = SanitizeKey(resolvedGroup).ToUpperInvariant();
                var list = await _firebase.Child("groups").Child(sGroup).Child("polls").OnceAsync<GroupPoll>();
                return list
                    .Where(x => x?.Object != null)
                    .Select(x =>
                    {
                        var p = x.Object;
                        if (string.IsNullOrEmpty(p.Id)) p.Id = x.Key;
                        if (p.Options == null) p.Options = new List<string>();
                        if (p.Votes == null) p.Votes = new Dictionary<string, int>();
                        return p;
                    })
                    .OrderByDescending(p => p.CreatedAt)
                    .ToList();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania ankiet: {FormatFirebaseError(ex)}");
                return new List<GroupPoll>();
            }
        }
    }
}
