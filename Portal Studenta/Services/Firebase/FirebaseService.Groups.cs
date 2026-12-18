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
            try
            {
                var uid = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(uid)) return;
                groupCode = !string.IsNullOrWhiteSpace(groupCode) ? SanitizeKey(groupCode).ToUpperInvariant() : "";
                var membership = new UserMembership
                {
                    GroupCode = groupCode,
                    Role = role,
                    LastUpdated = DateTime.UtcNow
                };
                await _firebase.Child("users").Child(uid).Child("membership").PutAsync(membership);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd zapisu członkostwa użytkownika: {FormatFirebaseError(ex)}");
            }
        }

        public async Task<UserMembership?> GetUserMembershipAsync(string albumNumber)
        {
            try
            {
                var uid = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(uid)) return null;
                var mem = await _firebase.Child("users").Child(uid).Child("membership").OnceSingleAsync<UserMembership>();
                return mem;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania członkostwa użytkownika: {FormatFirebaseError(ex)}");
                return null;
            }
        }

        internal static readonly string[] MigratedGroupChildNodes =
        {
            "events",
            "announcements",
            "modifications",
            "polls",
            "shared_notes",
            "shared_note_attachments",
            "shared_notes_meta",
            "deleted_notes"
        };

        private readonly record struct GroupFetchStatus(
            FirebaseGroup? RawGroup,
            string ResolvedCode,
            bool SucceededOnline);

        private async Task<string> ResolveGroupCodeStrictOnlineAsync(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return string.Empty;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string current = SanitizeKey(groupCode).ToUpperInvariant();
            if (!IsValidGroupCode(current)) return current;

            for (int depth = 0; depth < 10 && visited.Add(current); depth++)
            {
                var group = await _firebase.Child("groups").Child(current).OnceSingleAsync<FirebaseGroup>();
                if (group == null ||
                    string.IsNullOrEmpty(group.RedirectTo) ||
                    group.RedirectTo.Equals(current, StringComparison.OrdinalIgnoreCase) ||
                    !IsValidGroupCode(group.RedirectTo))
                {
                    return current;
                }
                current = SanitizeKey(group.RedirectTo).ToUpperInvariant();
            }

            return current;
        }

        private async Task<GroupFetchStatus> FetchGroupStatusAsync(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode))
            {
                return new GroupFetchStatus(null, string.Empty, NetworkStatusHelper.IsInternetAvailable());
            }

            var normalized = SanitizeKey(groupCode).ToUpperInvariant();
            if (!NetworkStatusHelper.IsInternetAvailable())
            {
                return new GroupFetchStatus(null, normalized, SucceededOnline: false);
            }

            try
            {
                var resolvedCode = await ResolveGroupCodeStrictOnlineAsync(normalized);
                if (!IsValidGroupCode(resolvedCode))
                {
                    return new GroupFetchStatus(null, resolvedCode, SucceededOnline: true);
                }

                var rawGroup = await _firebase.Child("groups").Child(resolvedCode).OnceSingleAsync<FirebaseGroup>();
                return new GroupFetchStatus(rawGroup, resolvedCode, SucceededOnline: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd weryfikacji grupy w chmurze: {FormatFirebaseError(ex)}");
                return new GroupFetchStatus(null, normalized, SucceededOnline: false);
            }
        }

        internal async Task<UserMembership?> GetVerifiedUserMembershipAsync(string albumNumber)
        {
            var uid = await ResolveCurrentUserUidAsync(albumNumber);
            if (string.IsNullOrEmpty(uid)) return null;

            var mem = await GetUserMembershipAsync(uid);
            if (mem == null || string.IsNullOrWhiteSpace(mem.GroupCode))
            {
                return mem;
            }

            var fetchStatus = await FetchGroupStatusAsync(mem.GroupCode);
            var resolution = FirebaseGroup.ResolveSessionGroupAndRole(
                uid,
                mem,
                fetchStatus.ResolvedCode,
                fetchStatus.RawGroup,
                fetchStatus.SucceededOnline);

            if (resolution.ShouldClearCloudMembership)
            {
                try
                {
                    await _firebase.Child("users").Child(uid).Child("membership").DeleteAsync();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[FirebaseService] Błąd czyszczenia nieaktualnego członkostwa: {FormatFirebaseError(ex)}");
                }
                return null;
            }

            if (resolution.ShouldUpdateCloudMembership)
            {
                await SaveUserMembershipAsync(uid, resolution.EffectiveGroupCode, resolution.VerifiedRole.ToString());
            }

            mem.GroupCode = resolution.EffectiveGroupCode;
            mem.Role = resolution.VerifiedRole.ToString();
            mem.IsRoleVerifiedAgainstGroup = fetchStatus.RawGroup != null;
            return mem;
        }

        public async Task RefreshVerifiedGroupRoleAsync(string? albumNumber, AppState appState)
        {
            if (appState == null || string.IsNullOrWhiteSpace(appState.GroupCode) || !NetworkStatusHelper.IsInternetAvailable())
            {
                return;
            }

            var uid = await ResolveCurrentUserUidAsync(albumNumber);
            if (string.IsNullOrEmpty(uid)) return;

            var fetchStatus = await FetchGroupStatusAsync(appState.GroupCode);
            if (fetchStatus.RawGroup != null)
            {
                var verifiedRole = fetchStatus.RawGroup.GetVerifiedRole(uid);
                if (!string.Equals(appState.GroupCode, fetchStatus.ResolvedCode, StringComparison.Ordinal))
                {
                    appState.SetGroupCode(fetchStatus.ResolvedCode);
                }
                if (appState.Role != verifiedRole)
                {
                    appState.SetUserRole(verifiedRole);
                }
            }
            else if (fetchStatus.SucceededOnline)
            {
                appState.SetGroupCode("");
                appState.SetUserRole(UserRole.Student);
                try
                {
                    await _firebase.Child("users").Child(uid).Child("membership").DeleteAsync();
                }
                catch
                {
                }
            }
        }

        private async Task SyncMembershipIfGroupRedirectedAsync(string originalGroupCode, string resolvedGroupCode)
        {
            if (string.IsNullOrWhiteSpace(originalGroupCode) || string.IsNullOrWhiteSpace(resolvedGroupCode)) return;
            var normalizedInput = SanitizeKey(originalGroupCode).ToUpperInvariant();
            if (string.Equals(resolvedGroupCode, normalizedInput, StringComparison.OrdinalIgnoreCase) || !IsValidGroupCode(resolvedGroupCode))
            {
                return;
            }

            try
            {
                var uid = await ResolveCurrentUserUidAsync();
                if (!string.IsNullOrEmpty(uid))
                {
                    var mem = await GetUserMembershipAsync(uid);
                    if (mem != null && string.Equals(mem.GroupCode, normalizedInput, StringComparison.OrdinalIgnoreCase))
                    {
                        var rawGroup = await _firebase.Child("groups").Child(resolvedGroupCode).OnceSingleAsync<FirebaseGroup>();
                        var roleStr = rawGroup != null ? rawGroup.GetVerifiedRole(uid).ToString() : "Student";
                        await SaveUserMembershipAsync(uid, resolvedGroupCode, roleStr);
                    }
                }
            }
            catch
            {
            }
        }

        private async Task ExecuteGroupDepartureInCloudAsync(string uid, string? secondaryId, string? rawGroupCode)
        {
            if (string.IsNullOrWhiteSpace(rawGroupCode)) return;

            string resolvedCode = SanitizeKey(rawGroupCode).ToUpperInvariant();
            try
            {
                resolvedCode = await ResolveGroupCodeAsync(resolvedCode);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd rozwiązywania kodu grupy przy jej opuszczaniu: {FormatFirebaseError(ex)}");
            }

            if (!IsValidGroupCode(resolvedCode)) return;

            GroupDeparturePlan? plan = null;
            FirebaseGroup? group = null;
            try
            {
                group = await _firebase.Child("groups").Child(resolvedCode).OnceSingleAsync<FirebaseGroup>();
                if (group != null)
                {
                    plan = group.ApplyMemberDeparture(uid, secondaryId);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd odczytu grupy przy opuszczaniu: {FormatFirebaseError(ex)}");
            }

            if (plan.HasValue && plan.Value.ShouldDeleteEntireGroup)
            {
                try
                {
                    await DeleteGroupAsync(resolvedCode);
                    return;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[FirebaseService] Błąd usuwania opuszczonej grupy: {FormatFirebaseError(ex)}");
                }
            }

            if (plan.HasValue && plan.Value.CanPatchGroupAsStarosta && group != null)
            {
                try
                {
                    await _firebase.Child("groups").Child(resolvedCode).PatchAsync(group);
                    await DeleteEmptyRoleMapNodesAsync(resolvedCode, group);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[FirebaseService] Błąd aktualizacji ról grupy przy odejściu Starosty: {FormatFirebaseError(ex)}");
                }
            }

            // Bezpośrednie usunięcie własnego wpisu z AdminMap/{uid} w osobnym try-catch
            // (działa dla Admina bez prawa zapisu do tablicy Admins i nie blokuje czyszczenia profilu użytkownika)
            if (!plan.HasValue || plan.Value.ShouldDeleteOwnAdminMapEntry)
            {
                try
                {
                    await _firebase.Child("groups").Child(resolvedCode).Child("AdminMap").Child(uid).DeleteAsync();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[FirebaseService] Błąd bezpośredniego usuwania wpisu AdminMap: {FormatFirebaseError(ex)}");
                }
            }
        }

        public async Task LeaveGroupAsync(string? albumNumber, string? secondaryId = null, string? currentGroupCode = null)
        {
            var uid = await ResolveCurrentUserUidAsync(albumNumber);
            if (string.IsNullOrEmpty(uid)) return;

            try
            {
                // 1. Jeśli nie podano groupCode, spróbuj pobrać z chmury dla bieżącego auth.uid
                if (string.IsNullOrWhiteSpace(currentGroupCode))
                {
                    var mem = await GetUserMembershipAsync(uid);
                    if (mem != null && !string.IsNullOrWhiteSpace(mem.GroupCode))
                    {
                        currentGroupCode = mem.GroupCode;
                    }
                }

                // 2. Zaktualizuj grupę w odizolowanych blokach try-catch (bez blokowania usunięcia membership)
                if (!string.IsNullOrWhiteSpace(currentGroupCode))
                {
                    await ExecuteGroupDepartureInCloudAsync(uid, secondaryId, currentGroupCode);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd aktualizacji grupy podczas opuszczania: {FormatFirebaseError(ex)}");
            }

            // 3. Zawsze usuń członkostwo pod węzłem users/{auth.uid}/membership
            try
            {
                await _firebase.Child("users").Child(uid).Child("membership").DeleteAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd opuszczania grupy: {FormatFirebaseError(ex)}");
            }
        }

        public void SubscribeToUserMembership(string albumNumber, Action<UserMembership?> onUpdated)
        {
            var uid = ResolveCurrentUserUid(albumNumber);
            if (string.IsNullOrEmpty(uid)) return;

            lock (_membershipSubscriptions)
            {
                if (_membershipSubscriptions.ContainsKey(uid)) return;
                _membershipSubscriptions[uid] = new MembershipSubscription(uid, onUpdated);
            }
        }

        public async Task SyncUserSessionAsync(string albumNumber, AppState appState, ScheduleService? scheduleService = null)
        {
            var uid = await ResolveCurrentUserUidAsync(albumNumber);
            if (string.IsNullOrEmpty(uid)) return;

            try
            {
                // 0. Sprawdź, czy konto nie zostało usunięte na innym urządzeniu (wyłącznie po auth.uid)
                DateTime? sessionStart = null;
                var sessionLoginStr = Preferences.Default.Get("session_login_at", "");
                if (!string.IsNullOrEmpty(sessionLoginStr) && DateTime.TryParse(sessionLoginStr, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt))
                {
                    sessionStart = dt;
                }

                bool isDeleted = await IsUserAccountDeletedAsync(uid, sessionStart);
                if (isDeleted)
                {
                    Console.WriteLine("[FirebaseService] Wykryto usunięcie konta – czyszczenie lokalnej sesji.");
                    appState.Reset();
                    scheduleService?.Clear();
                    return;
                }

                // 1. Sprawdź, czy w chmurze istnieje już membership pod users/{auth.uid}/membership
                var membership = await GetUserMembershipAsync(uid);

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
                    var fetchStatus = await FetchGroupStatusAsync(membership.GroupCode);
                    var resolution = FirebaseGroup.ResolveSessionGroupAndRole(
                        uid,
                        membership,
                        fetchStatus.ResolvedCode,
                        fetchStatus.RawGroup,
                        fetchStatus.SucceededOnline);

                    if (resolution.ShouldClearCloudMembership)
                    {
                        appState.SetGroupCode("");
                        appState.SetUserRole(UserRole.Student);
                        try
                        {
                            await _firebase.Child("users").Child(uid).Child("membership").DeleteAsync();
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[FirebaseService] Błąd czyszczenia nieistniejącej grupy: {FormatFirebaseError(ex)}");
                        }
                    }
                    else
                    {
                        if (resolution.ShouldUpdateCloudMembership)
                        {
                            membership.GroupCode = resolution.EffectiveGroupCode;
                            membership.Role = resolution.VerifiedRole.ToString();
                            await SaveUserMembershipAsync(uid, resolution.EffectiveGroupCode, membership.Role);
                        }

                        appState.SetGroupCode(resolution.EffectiveGroupCode);
                        appState.SetUserRole(resolution.VerifiedRole);
                    }
                }

                // 4. ZAWSZE wykonaj synchronizację zdarzeń planu w chmurze (modyfikacje grupowe i osobiste)
                if (scheduleService != null)
                {
                    await scheduleService.SyncCloudEventsAsync();
                }

                // 5. Uruchom reaktywne nasłuchiwanie w czasie rzeczywistym (rola zawsze potwierdzana względem FirebaseGroup)
                SubscribeToUserMembership(uid, (updatedMem) =>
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

                            if (updatedMem.IsRoleVerifiedAgainstGroup)
                            {
                                var verifiedRole = Enum.TryParse<UserRole>(updatedMem.Role, out var parsed)
                                    ? parsed
                                    : UserRole.Student;
                                if (appState.Role != verifiedRole)
                                {
                                    appState.SetUserRole(verifiedRole);
                                }
                            }
                            else
                            {
                                // Nigdy nie podnoś roli powyżej Student wyłącznie na podstawie niezweryfikowanego membership/Role
                                if (appState.Role != UserRole.Student)
                                {
                                    appState.SetUserRole(UserRole.Student);
                                }
                                _ = Task.Run(async () =>
                                {
                                    try
                                    {
                                        await RefreshVerifiedGroupRoleAsync(uid, appState);
                                    }
                                    catch (Exception ex)
                                    {
                                        Console.WriteLine($"[FirebaseService] RefreshVerifiedGroupRole error: {FormatFirebaseError(ex)}");
                                    }
                                });
                            }

                            if (groupChanged && scheduleService != null)
                            {
                                _ = Task.Run(async () =>
                                {
                                    try { await scheduleService.SyncCloudEventsAsync(); }
                                    catch (Exception ex) { Console.WriteLine($"[FirebaseService] SyncCloudEvents error: {FormatFirebaseError(ex)}"); }
                                });
                            }
                        }
                        else
                        {
                            // Użytkownik nie ma już grupy w chmurze
                            if (!string.IsNullOrEmpty(appState.GroupCode) || appState.Role != UserRole.Student)
                            {
                                appState.SetGroupCode("");
                                appState.SetUserRole(UserRole.Student);
                                if (scheduleService != null)
                                {
                                    _ = Task.Run(async () =>
                                    {
                                        try { await scheduleService.SyncCloudEventsAsync(); }
                                        catch (Exception ex) { Console.WriteLine($"[FirebaseService] SyncCloudEvents error: {FormatFirebaseError(ex)}"); }
                                    });
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[FirebaseService] Błąd w obsłudze aktualizacji członkostwa: {FormatFirebaseError(ex)}");
                    }
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] SyncUserSessionAsync błąd: {FormatFirebaseError(ex)}");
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
                var ownerUid = await ResolveCurrentUserUidAsync(ownerAlbumNumber);
                if (string.IsNullOrEmpty(ownerUid))
                    throw new InvalidOperationException("Brak uwierzytelnionego identyfikatora użytkownika do utworzenia grupy.");

                var group = new FirebaseGroup
                {
                    OwnerId = ownerUid,
                    Admins = new List<string> { ownerUid },
                    Starostas = new List<string> { ownerUid },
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

                await SaveUserMembershipAsync(ownerUid, groupCode, "Starosta");
                return groupCode;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd tworzenia grupy: {FormatFirebaseError(ex)}");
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
                Console.WriteLine($"[FirebaseService] Błąd usuwania grupy {groupCode}: {FormatFirebaseError(ex)}");
            }
        }

        public async Task<string> ResolveGroupCodeAsync(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return groupCode;
            // Ochrona przed zapętlonymi aliasami (A -> B -> A), wstrzykniętymi kodami i zbyt długimi łańcuchami
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string current = SanitizeKey(groupCode).ToUpperInvariant();
            if (!IsValidGroupCode(current)) return current;

            try
            {
                for (int depth = 0; depth < 10 && visited.Add(current); depth++)
                {
                    var group = await _firebase.Child("groups").Child(current).OnceSingleAsync<FirebaseGroup>();
                    if (group == null ||
                        string.IsNullOrEmpty(group.RedirectTo) ||
                        group.RedirectTo.Equals(current, StringComparison.OrdinalIgnoreCase) ||
                        !IsValidGroupCode(group.RedirectTo))
                    {
                        return current;
                    }
                    current = SanitizeKey(group.RedirectTo).ToUpperInvariant();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd rozwiązywania aliasu grupy: {FormatFirebaseError(ex)}");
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
                oldCode = await ResolveGroupCodeAsync(oldCode);
                if (!IsValidGroupCode(oldCode)) return ChangeGroupResult.InvalidInput;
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

                // 3. Skopiuj dane podrzędne (wydarzenia, ogłoszenia, modyfikacje planu, ankiety oraz wszystkie węzły notatek grupowych)
                foreach (var child in MigratedGroupChildNodes)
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
                        Console.WriteLine($"[FirebaseService] Błąd kopiowania '{child}' przy zmianie kodu: {FormatFirebaseError(ex)}");
                    }
                }

                // 4. Zapisz alias w starej grupie (RedirectTo) – lobby nie rozłącza studentów!
                await _firebase.Child("groups").Child(oldCode).Child("RedirectTo").PutAsync($"\"{newCode}\"");

                return ChangeGroupResult.Success;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd zmiany kodu grupy: {FormatFirebaseError(ex)}");
                return ChangeGroupResult.Error;
            }
        }

        public async Task<FirebaseGroup?> GetGroupAsync(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return null;
            try
            {
                var resolvedCode = await ResolveGroupCodeAsync(groupCode);
                if (!IsValidGroupCode(resolvedCode)) return null;

                var group = await _firebase.Child("groups").Child(resolvedCode).OnceSingleAsync<FirebaseGroup>();
                group?.NormalizeRolesFromCloud();
                return group;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania grupy {groupCode}: {FormatFirebaseError(ex)}");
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

                // Zapis do users/{uid}/membership jest dozwolony wyłącznie dla własnego auth.uid;
                // pozostali członkowie zsynchronizują rolę przy następnym SyncUserSessionAsync.
                if (IsCurrentUserUid(albumNumber))
                {
                    bool isStarosta = (group.OwnerId != null && group.OwnerId.Trim().Equals(albumNumber, StringComparison.OrdinalIgnoreCase)) ||
                                      group.HasStarosta(albumNumber);
                    await SaveUserMembershipAsync(albumNumber, groupCode, isStarosta ? "Starosta" : "Admin");
                }

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd dodawania admina: {FormatFirebaseError(ex)}");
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

                if (IsCurrentUserUid(albumNumber))
                {
                    bool isStarosta = (group.OwnerId != null && group.OwnerId.Trim().Equals(albumNumber, StringComparison.OrdinalIgnoreCase)) ||
                                      group.HasStarosta(albumNumber);
                    await SaveUserMembershipAsync(albumNumber, groupCode, isStarosta ? "Starosta" : "Student");
                }

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania admina: {FormatFirebaseError(ex)}");
                return false;
            }
        }

        public async Task<bool> TransferGroupOwnershipAsync(string groupCode, string newOwnerAlbum)
        {
            if (string.IsNullOrWhiteSpace(groupCode) || string.IsNullOrWhiteSpace(newOwnerAlbum)) return false;
            try
            {
                groupCode = await ResolveGroupCodeAsync(groupCode);
                if (!IsValidGroupCode(groupCode)) return false;

                var group = await GetGroupAsync(groupCode);
                if (group == null) return false;

                group.NormalizeRolesFromCloud();
                newOwnerAlbum = newOwnerAlbum.Trim();
                string oldOwner = group.OwnerId;

                if (!string.IsNullOrWhiteSpace(oldOwner) && !oldOwner.Trim().Equals(newOwnerAlbum, StringComparison.OrdinalIgnoreCase))
                {
                    group.RemoveMemberFromAllRoles(new[] { oldOwner });
                }

                group.OwnerId = newOwnerAlbum;
                group.AddAdmin(newOwnerAlbum);
                group.AddStarosta(newOwnerAlbum);

                await _firebase.Child("groups").Child(groupCode).PatchAsync(group);
                await DeleteEmptyRoleMapNodesAsync(groupCode, group);

                if (IsCurrentUserUid(newOwnerAlbum))
                {
                    await SaveUserMembershipAsync(newOwnerAlbum, groupCode, "Starosta");
                }
                if (!string.IsNullOrWhiteSpace(oldOwner)
                    && !oldOwner.Trim().Equals(newOwnerAlbum, StringComparison.OrdinalIgnoreCase)
                    && IsCurrentUserUid(oldOwner))
                {
                    await SaveUserMembershipAsync(oldOwner, groupCode, "Student");
                }

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd przekazywania grupy {groupCode}: {FormatFirebaseError(ex)}");
                return false;
            }
        }
    }
}
