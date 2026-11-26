using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Firebase.Database.Query;
using Microsoft.Maui.Storage;

namespace Portal_Studenta.Services
{
    public partial class FirebaseService
    {
        // --- OBSŁUGA CZŁONKOSTWA I SYNCHRONIZACJA MIĘDZY URZĄDZENIAMI ---

        public async Task SaveUserMembershipAsync(string albumNumber, string groupCode, string role)
        {
            if (string.IsNullOrWhiteSpace(albumNumber)) return;
            try
            {
                albumNumber = SanitizeKey(albumNumber);
                groupCode = !string.IsNullOrWhiteSpace(groupCode) ? SanitizeKey(groupCode).ToUpperInvariant() : "";
                var membership = new UserMembership
                {
                    GroupCode = groupCode,
                    Role = role,
                    LastUpdated = DateTime.UtcNow
                };
                await _firebase.Child("users").Child(albumNumber).Child("membership").PutAsync(membership);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd zapisu członkostwa użytkownika: {ex.Message}");
            }
        }

        public async Task<UserMembership?> GetUserMembershipAsync(string albumNumber)
        {
            if (string.IsNullOrWhiteSpace(albumNumber)) return null;
            try
            {
                albumNumber = SanitizeKey(albumNumber);
                var mem = await _firebase.Child("users").Child(albumNumber).Child("membership").OnceSingleAsync<UserMembership>();
                return mem;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania członkostwa użytkownika: {ex.Message}");
                return null;
            }
        }

        public async Task DeleteUserMembershipAsync(string albumNumber)
        {
            if (string.IsNullOrWhiteSpace(albumNumber)) return;
            try
            {
                albumNumber = SanitizeKey(albumNumber);
                await _firebase.Child("users").Child(albumNumber).Child("membership").DeleteAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania członkostwa użytkownika: {ex.Message}");
            }
        }

        public async Task LeaveGroupAsync(string? albumNumber, string? secondaryId = null, string? currentGroupCode = null)
        {
            var ids = CollectSanitizedIds(albumNumber, secondaryId);
            if (!ids.Any()) return;

            try
            {
                // 1. Jeśli nie podano groupCode, spróbuj pobrać z chmury dla któregoś z ID
                if (string.IsNullOrWhiteSpace(currentGroupCode))
                {
                    foreach (var id in ids)
                    {
                        var mem = await GetUserMembershipAsync(id);
                        if (mem != null && !string.IsNullOrWhiteSpace(mem.GroupCode))
                        {
                            currentGroupCode = mem.GroupCode;
                            break;
                        }
                    }
                }

                // 2. Jeśli mamy kod grupy, zaktualizuj grupę (usuń ze Starostas, Admins, przekaż OwnerId jeśli potrzebne)
                if (!string.IsNullOrWhiteSpace(currentGroupCode))
                {
                    currentGroupCode = currentGroupCode.Trim().ToUpperInvariant();
                    var group = await GetGroupAsync(currentGroupCode);
                    if (group != null)
                    {
                        group.NormalizeRolesFromCloud();
                        bool modified = group.RemoveMemberFromAllRoles(ids);

                        bool wasOwner = !string.IsNullOrEmpty(group.OwnerId) && ids.Contains(group.OwnerId.Trim());
                        if (wasOwner)
                        {
                            if (group.Starostas != null && group.Starostas.Any())
                            {
                                group.OwnerId = group.Starostas.First();
                                modified = true;
                            }
                            else if (group.Admins != null && group.Admins.Any())
                            {
                                group.OwnerId = group.Admins.First();
                                modified = true;
                            }
                            else
                            {
                                // Brak innych zarządców w grupie – grupa zostaje usunięta
                                await DeleteGroupAsync(currentGroupCode);
                                group = null;
                            }
                        }

                        if (group != null && modified)
                        {
                            await _firebase.Child("groups").Child(currentGroupCode).PatchAsync(group);
                            await DeleteEmptyRoleMapNodesAsync(currentGroupCode, group);
                        }
                    }
                }

                // 3. Usuń członkostwo dla wszystkich identyfikatorów użytkownika
                foreach (var id in ids)
                {
                    await _firebase.Child("users").Child(id).Child("membership").DeleteAsync();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd opuszczania grupy: {ex.Message}");
            }
        }

        public async Task<UserMembership?> FindUserGroupAsync(string albumNumber)
        {
            if (string.IsNullOrWhiteSpace(albumNumber)) return null;
            try
            {
                albumNumber = albumNumber.Trim();

                // Szybki odczyt O(1) z bezpośredniego indeksu członkostwa użytkownika
                var directMembership = await GetUserMembershipAsync(albumNumber);
                if (directMembership != null && !string.IsNullOrWhiteSpace(directMembership.GroupCode))
                {
                    return directMembership;
                }

                var groups = await _firebase.Child("groups").OnceAsync<FirebaseGroup>();
                foreach (var g in groups)
                {
                    var grp = g.Object;
                    if (grp == null) continue;

                    grp.NormalizeRolesFromCloud();
                    bool isOwner = !string.IsNullOrEmpty(grp.OwnerId) && grp.OwnerId.Trim().Equals(albumNumber, StringComparison.OrdinalIgnoreCase);
                    bool isStarosta = isOwner || grp.HasStarosta(albumNumber);
                    bool isAdmin = !isStarosta && grp.HasAdmin(albumNumber);

                    if (isStarosta || isAdmin)
                    {
                        var roleStr = isStarosta ? "Starosta" : "Admin";
                        var mem = new UserMembership
                        {
                            GroupCode = g.Key,
                            Role = roleStr,
                            LastUpdated = DateTime.UtcNow
                        };
                        await SaveUserMembershipAsync(albumNumber, g.Key, roleStr);
                        return mem;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd wyszukiwania grupy: {ex.Message}");
            }
            return null;
        }

        public void SubscribeToUserMembership(string albumNumber, Action<UserMembership?> onUpdated)
        {
            if (string.IsNullOrWhiteSpace(albumNumber)) return;
            albumNumber = albumNumber.Trim();

            lock (_membershipSubscriptions)
            {
                if (_membershipSubscriptions.ContainsKey(albumNumber)) return;
                _membershipSubscriptions[albumNumber] = new MembershipSubscription(albumNumber, onUpdated);
            }
        }

        public void UnsubscribeUserMembership(string albumNumber)
        {
            if (string.IsNullOrWhiteSpace(albumNumber)) return;
            albumNumber = albumNumber.Trim();
            lock (_membershipSubscriptions)
            {
                _membershipSubscriptions.Remove(albumNumber);
            }
        }

        public async Task SyncUserSessionAsync(string albumNumber, AppState appState, ScheduleService? scheduleService = null)
        {
            if (string.IsNullOrWhiteSpace(albumNumber))
            {
                albumNumber = Preferences.Default.Get("user_student_number", "");
                if (string.IsNullOrWhiteSpace(albumNumber))
                    albumNumber = Preferences.Default.Get("user_usos_id", "");
            }

            var secondaryId = Preferences.Default.Get("user_usos_id", "");
            if (string.Equals(albumNumber, secondaryId, StringComparison.OrdinalIgnoreCase))
            {
                var studentNum = Preferences.Default.Get("user_student_number", "");
                if (!string.IsNullOrWhiteSpace(studentNum) && !string.Equals(albumNumber, studentNum, StringComparison.OrdinalIgnoreCase))
                    secondaryId = studentNum;
                else
                    secondaryId = null;
            }

            if (string.IsNullOrWhiteSpace(albumNumber)) return;
            albumNumber = albumNumber.Trim();

            try
            {
                // 0. Sprawdź, czy konto nie zostało usunięte na innym urządzeniu
                DateTime? sessionStart = null;
                var sessionLoginStr = Preferences.Default.Get("session_login_at", "");
                if (!string.IsNullOrEmpty(sessionLoginStr) && DateTime.TryParse(sessionLoginStr, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt))
                {
                    sessionStart = dt;
                }

                bool isDeleted = await IsUserAccountDeletedAsync(albumNumber, secondaryId, sessionStart);
                if (isDeleted)
                {
                    Console.WriteLine("[FirebaseService] Wykryto usunięcie konta – czyszczenie lokalnej sesji.");
                    appState.Reset();
                    scheduleService?.Clear();
                    return;
                }

                // 1. Sprawdź, czy w chmurze istnieje już membership
                var membership = await GetUserMembershipAsync(albumNumber);
                if (membership == null && !string.IsNullOrWhiteSpace(secondaryId))
                {
                    membership = await GetUserMembershipAsync(secondaryId);
                }

                // 2. Jeśli brak membership w chmurze:
                // Chmura jest źródłem prawdy! Jeśli użytkownik opuścił grupę lub nie ma grupy,
                // czyścimy lokalny kod grupy i rolę. Nigdy nie wskrzeszamy starej grupy do chmury!
                if (membership == null || string.IsNullOrWhiteSpace(membership.GroupCode))
                {
                    if (!string.IsNullOrEmpty(appState.GroupCode))
                    {
                        appState.SetGroupCode("");
                        appState.SetUserRole(UserRole.Student);
                    }
                }
                else
                {
                    var activeGroupCode = await ResolveGroupCodeAsync(membership.GroupCode);
                    if (activeGroupCode != membership.GroupCode)
                    {
                        membership.GroupCode = activeGroupCode;
                        await SaveUserMembershipAsync(albumNumber, activeGroupCode, membership.Role);
                    }

                    var group = await GetGroupAsync(activeGroupCode);
                    UserRole targetRole = UserRole.Student;
                    if (group != null)
                    {
                        bool isOwner = (!string.IsNullOrEmpty(group.OwnerId) &&
                            (group.OwnerId.Trim().Equals(albumNumber, StringComparison.OrdinalIgnoreCase) ||
                             (!string.IsNullOrEmpty(secondaryId) && group.OwnerId.Trim().Equals(secondaryId, StringComparison.OrdinalIgnoreCase))));

                        bool isStarosta = isOwner || group.HasStarosta(albumNumber) || (!string.IsNullOrEmpty(secondaryId) && group.HasStarosta(secondaryId));

                        bool isAdmin = !isStarosta && (group.HasAdmin(albumNumber) || (!string.IsNullOrEmpty(secondaryId) && group.HasAdmin(secondaryId)));

                        if (isStarosta) targetRole = UserRole.Starosta;
                        else if (isAdmin) targetRole = UserRole.Admin;
                        else targetRole = UserRole.Student;

                        if (membership.Role != targetRole.ToString())
                        {
                            membership.Role = targetRole.ToString();
                            await SaveUserMembershipAsync(albumNumber, activeGroupCode, membership.Role);
                        }
                    }
                    else if (Enum.TryParse<UserRole>(membership.Role, out var parsedRole))
                    {
                        targetRole = parsedRole;
                    }

                    appState.SetGroupCode(activeGroupCode);
                    appState.SetUserRole(targetRole);
                }

                // 4. ZAWSZE wykonaj synchronizację zdarzeń planu w chmurze (modyfikacje grupowe i osobiste)
                if (scheduleService != null)
                {
                    await scheduleService.SyncCloudEventsAsync();
                }

                // 5. Uruchom reaktywne nasłuchiwanie w czasie rzeczywistym
                SubscribeToUserMembership(albumNumber, (updatedMem) =>
                {
                    try
                    {
                        if (updatedMem != null && !string.IsNullOrWhiteSpace(updatedMem.GroupCode))
                        {
                            bool groupChanged = appState.GroupCode != updatedMem.GroupCode;
                            if (groupChanged)
                            {
                                appState.SetGroupCode(updatedMem.GroupCode);
                            }

                            if (Enum.TryParse<UserRole>(updatedMem.Role, out var newRole) && appState.Role != newRole)
                            {
                                appState.SetUserRole(newRole);
                            }

                            if (groupChanged && scheduleService != null)
                            {
                                _ = Task.Run(async () =>
                                {
                                    try { await scheduleService.SyncCloudEventsAsync(); }
                                    catch (Exception ex) { Console.WriteLine($"[FirebaseService] SyncCloudEvents error: {ex.Message}"); }
                                });
                            }
                        }
                        else
                        {
                            // Użytkownik nie ma już grupy w chmurze
                            if (!string.IsNullOrEmpty(appState.GroupCode))
                            {
                                appState.SetGroupCode("");
                                appState.SetUserRole(UserRole.Student);
                                if (scheduleService != null)
                                {
                                    _ = Task.Run(async () =>
                                    {
                                        try { await scheduleService.SyncCloudEventsAsync(); }
                                        catch (Exception ex) { Console.WriteLine($"[FirebaseService] SyncCloudEvents error: {ex.Message}"); }
                                    });
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[FirebaseService] Błąd w obsłudze aktualizacji członkostwa: {ex.Message}");
                    }
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] SyncUserSessionAsync błąd: {ex.Message}");
            }
        }

        // --- OBSŁUGA GRUP STAROSTY & ADMINÓW ---

        private async Task DeleteEmptyRoleMapNodesAsync(string groupCode, FirebaseGroup group)
        {
            if (group.AdminMap == null || group.AdminMap.Count == 0)
            {
                try { await _firebase.Child("groups").Child(groupCode).Child("AdminMap").DeleteAsync(); }
                catch { }
            }
            if (group.StarostaMap == null || group.StarostaMap.Count == 0)
            {
                try { await _firebase.Child("groups").Child(groupCode).Child("StarostaMap").DeleteAsync(); }
                catch { }
            }
        }

        public async Task<string> CreateGroupAsync(string ownerAlbumNumber)
        {
            try
            {
                var group = new FirebaseGroup
                {
                    OwnerId = ownerAlbumNumber,
                    Admins = new List<string> { ownerAlbumNumber },
                    Starostas = new List<string> { ownerAlbumNumber },
                    CreatedAt = DateTime.UtcNow
                };
                group.SyncRoleMapsFromLists();

                // Atomowe zajęcie wolnego kodu – brak kolizji nawet przy równoczesnym tworzeniu grup
                string? groupCode = null;
                for (int attempt = 0; attempt < 10 && groupCode == null; attempt++)
                {
                    string candidate = GenerateRandomGroupCode(attempt < 5 ? 6 : 8);
                    if (await TryCreateNodeIfAbsentAsync($"groups/{candidate}", group))
                    {
                        groupCode = candidate;
                    }
                }

                if (groupCode == null)
                    throw new InvalidOperationException("Nie udało się wygenerować unikalnego kodu grupy.");

                await SaveUserMembershipAsync(ownerAlbumNumber, groupCode, "Starosta");
                return groupCode;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd tworzenia grupy: {ex.Message}");
                throw;
            }
        }

        public async Task DeleteGroupAsync(string groupCode)
        {
            try
            {
                await _firebase.Child("groups").Child(groupCode).DeleteAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania grupy {groupCode}: {ex.Message}");
            }
        }

        public async Task<string> ResolveGroupCodeAsync(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return groupCode;
            // Ochrona przed zapętlonymi aliasami (A -> B -> A) oraz zbyt długimi łańcuchami
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string current = SanitizeKey(groupCode).ToUpperInvariant();
            try
            {
                for (int depth = 0; depth < 10 && visited.Add(current); depth++)
                {
                    var group = await _firebase.Child("groups").Child(current).OnceSingleAsync<FirebaseGroup>();
                    if (group == null || string.IsNullOrEmpty(group.RedirectTo) || group.RedirectTo.Equals(current, StringComparison.OrdinalIgnoreCase))
                        return current;
                    current = group.RedirectTo;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd rozwiązywania aliasu grupy: {ex.Message}");
            }
            return current;
        }

        public enum ChangeGroupResult
        {
            Success,
            AlreadyExists,
            NotFound,
            InvalidInput,
            Error
        }

        public async Task<ChangeGroupResult> ChangeGroupCodeAsync(string oldCode, string newCode)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(oldCode) || !IsValidGroupCode(newCode)) return ChangeGroupResult.InvalidInput;
                oldCode = oldCode.Trim().ToUpperInvariant();
                newCode = newCode.Trim().ToUpperInvariant();
                if (oldCode == newCode) return ChangeGroupResult.Success;

                // 1. Pobierz dane starej grupy
                var oldGroup = await _firebase.Child("groups").Child(oldCode).OnceSingleAsync<FirebaseGroup>();
                if (oldGroup == null) return ChangeGroupResult.NotFound;
                oldGroup.NormalizeRolesFromCloud();

                // 2. ATOMOWE zajęcie nowego kodu – jeśli węzeł istnieje lub ktoś zajął go w tej samej chwili, przerywamy
                var newGroup = new FirebaseGroup
                {
                    OwnerId = oldGroup.OwnerId,
                    Admins = new List<string>(oldGroup.Admins),
                    Starostas = new List<string>(oldGroup.Starostas),
                    CreatedAt = oldGroup.CreatedAt == default ? DateTime.UtcNow : oldGroup.CreatedAt
                };
                newGroup.SyncRoleMapsFromLists();
                if (!await TryCreateNodeIfAbsentAsync($"groups/{newCode}", newGroup))
                {
                    Console.WriteLine($"[FirebaseService] Zmiana kodu odrzucona: kod '{newCode}' jest już zajęty.");
                    return ChangeGroupResult.AlreadyExists;
                }

                // 3. Skopiuj dane podrzędne (wydarzenia, ogłoszenia, modyfikacje planu, ankiety)
                foreach (var child in new[] { "events", "announcements", "modifications", "polls" })
                {
                    try
                    {
                        var data = await _firebase.Child("groups").Child(oldCode).Child(child).OnceAsJsonAsync();
                        if (!string.IsNullOrWhiteSpace(data) && data.Trim() != "null")
                        {
                            await _firebase.Child("groups").Child(newCode).Child(child).PutAsync(data);
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[FirebaseService] Błąd kopiowania '{child}' przy zmianie kodu: {ex.Message}");
                    }
                }

                // 4. Zapisz alias w starej grupie (RedirectTo) – lobby nie rozłącza studentów!
                await _firebase.Child("groups").Child(oldCode).Child("RedirectTo").PutAsync($"\"{newCode}\"");

                return ChangeGroupResult.Success;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd zmiany kodu grupy: {ex.Message}");
                return ChangeGroupResult.Error;
            }
        }

        public async Task<FirebaseGroup?> GetGroupAsync(string groupCode)
        {
            try
            {
                var group = await _firebase.Child("groups").Child(groupCode).OnceSingleAsync<FirebaseGroup>();
                if (group != null)
                {
                    if (!string.IsNullOrEmpty(group.RedirectTo) && !group.RedirectTo.Equals(groupCode, StringComparison.OrdinalIgnoreCase))
                    {
                        return await GetGroupAsync(group.RedirectTo);
                    }
                    group.NormalizeRolesFromCloud();
                }
                return group;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania grupy {groupCode}: {ex.Message}");
                return null;
            }
        }

        public async Task<bool> AddGroupAdminAsync(string groupCode, string albumNumber)
        {
            try
            {
                groupCode = await ResolveGroupCodeAsync(groupCode);
                var group = await GetGroupAsync(groupCode);
                if (group == null) return false;

                if (group.AddAdmin(albumNumber))
                {
                    await _firebase.Child("groups").Child(groupCode).PatchAsync(group);
                }

                // Sprawdź czy to nie Starosta, by nie nadpisać wyższej roli
                bool isStarosta = (group.OwnerId != null && group.OwnerId.Trim().Equals(albumNumber, StringComparison.OrdinalIgnoreCase)) ||
                                  group.HasStarosta(albumNumber);
                await SaveUserMembershipAsync(albumNumber, groupCode, isStarosta ? "Starosta" : "Admin");

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd dodawania admina: {ex.Message}");
                return false;
            }
        }

        public async Task<bool> RemoveGroupAdminAsync(string groupCode, string albumNumber)
        {
            try
            {
                groupCode = await ResolveGroupCodeAsync(groupCode);
                var group = await GetGroupAsync(groupCode);
                if (group == null) return false;

                if (group.RemoveAdmin(albumNumber))
                {
                    await _firebase.Child("groups").Child(groupCode).PatchAsync(group);
                    await DeleteEmptyRoleMapNodesAsync(groupCode, group);
                }

                bool isStarosta = (group.OwnerId != null && group.OwnerId.Trim().Equals(albumNumber, StringComparison.OrdinalIgnoreCase)) ||
                                  group.HasStarosta(albumNumber);
                await SaveUserMembershipAsync(albumNumber, groupCode, isStarosta ? "Starosta" : "Student");

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania admina: {ex.Message}");
                return false;
            }
        }

        public async Task<bool> AddGroupStarostaAsync(string groupCode, string albumNumber)
        {
            try
            {
                var group = await GetGroupAsync(groupCode);
                if (group == null) return false;

                if (group.AddStarosta(albumNumber))
                {
                    await _firebase.Child("groups").Child(groupCode).PatchAsync(group);
                }
                await SaveUserMembershipAsync(albumNumber, groupCode, "Starosta");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd dodawania starosty: {ex.Message}");
                return false;
            }
        }

        public async Task<bool> RemoveGroupStarostaAsync(string groupCode, string albumNumber)
        {
            try
            {
                var group = await GetGroupAsync(groupCode);
                if (group == null) return false;

                if (group.RemoveStarosta(albumNumber))
                {
                    await _firebase.Child("groups").Child(groupCode).PatchAsync(group);
                    await DeleteEmptyRoleMapNodesAsync(groupCode, group);
                }

                string newRole = group.HasAdmin(albumNumber) ? "Admin" : "Student";
                await SaveUserMembershipAsync(albumNumber, groupCode, newRole);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania starosty: {ex.Message}");
                return false;
            }
        }

        public async Task<bool> TransferGroupOwnershipAsync(string groupCode, string newOwnerAlbum)
        {
            try
            {
                var group = await GetGroupAsync(groupCode) ?? new FirebaseGroup { CreatedAt = DateTime.UtcNow };
                string oldOwner = group.OwnerId;
                group.OwnerId = newOwnerAlbum;
                group.AddAdmin(newOwnerAlbum);
                group.AddStarosta(newOwnerAlbum);

                await _firebase.Child("groups").Child(groupCode).PatchAsync(group);

                await SaveUserMembershipAsync(newOwnerAlbum, groupCode, "Starosta");
                if (!string.IsNullOrEmpty(oldOwner) && !oldOwner.Equals(newOwnerAlbum, StringComparison.OrdinalIgnoreCase))
                {
                    await SaveUserMembershipAsync(oldOwner, groupCode, "Student");
                }

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd przekazywania grupy {groupCode}: {ex.Message}");
                return false;
            }
        }

        public async Task<bool> GroupExistsAsync(string groupCode)
        {
            try
            {
                var group = await GetGroupAsync(groupCode);
                return group != null && !string.IsNullOrEmpty(group.OwnerId);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd sprawdzania grupy {groupCode}: {ex.Message}");
                return false;
            }
        }
    }
}
