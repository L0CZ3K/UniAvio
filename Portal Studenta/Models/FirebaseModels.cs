using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Portal_Studenta.Services
{
    public class FirebaseEvent
    {
        public string Uid { get; set; } = Guid.NewGuid().ToString();
        public string Title { get; set; } = "";
        public string Type { get; set; } = "";
        public DateTime Start { get; set; }
        public DateTime End { get; set; }
        public string Place { get; set; } = "";
        public string Desc { get; set; } = "";
        public string TargetGroup { get; set; } = "ALL";
        public bool IsCanceled { get; set; }
        public bool IsPersonal { get; set; }
        public bool IsHighPriority { get; set; }
        public DateTime OriginalStart { get; set; }
        public DateTime OriginalEnd { get; set; }
        public string OriginalPlace { get; set; } = "";
    }

    /// <summary>
    /// Model grupy w Firebase Realtime Database utrzymujący zarówno listy ról (kompatybilność wsteczna),
    /// jak i mapy kluczy (StarostaMap / AdminMap) pod reguły bezpieczeństwa RTDB.
    /// </summary>
    public class FirebaseGroup
    {
        public string OwnerId { get; set; } = "";
        public List<string> Admins { get; set; } = new();
        public List<string> Starostas { get; set; } = new();
        public Dictionary<string, bool> AdminMap { get; set; } = new();
        public Dictionary<string, bool> StarostaMap { get; set; } = new();
        public DateTime CreatedAt { get; set; }
        public string? RedirectTo { get; set; }

        /// <summary>
        /// Normalizuje role po odczycie z Firebase (łączy listy z wpisami true z map, usuwa duplikaty i uzupełnia mapy dla starszych rekordów).
        /// </summary>
        public void NormalizeRolesFromCloud()
        {
            (Admins, AdminMap) = MergeAndRebuildRolePair(Admins, AdminMap);
            (Starostas, StarostaMap) = MergeAndRebuildRolePair(Starostas, StarostaMap);
        }

        /// <summary>
        /// Odbudowuje AdminMap i StarostaMap ściśle na podstawie bieżących list Admins oraz Starostas.
        /// </summary>
        public void SyncRoleMapsFromLists()
        {
            (Admins, AdminMap) = RebuildRolePairFromList(Admins);
            (Starostas, StarostaMap) = RebuildRolePairFromList(Starostas);
        }

        public bool HasAdmin(string? memberId) => ContainsMember(Admins, AdminMap, memberId);

        public bool HasStarosta(string? memberId) => ContainsMember(Starostas, StarostaMap, memberId);

        /// <summary>
        /// Potwierdza rzeczywistą rolę użytkownika wyłącznie na podstawie autorytatywnych pól grupy
        /// (<see cref="OwnerId"/>, <see cref="StarostaMap"/>, <see cref="AdminMap"/>), nie ufając wpisowi z profilu użytkownika.
        /// </summary>
        public UserRole GetVerifiedRole(string? memberId)
        {
            if (string.IsNullOrWhiteSpace(memberId)) return UserRole.Student;
            var targets = BuildMatchSet(memberId);

            if (!string.IsNullOrWhiteSpace(OwnerId) && IsMemberMatch(OwnerId, targets))
            {
                return UserRole.Starosta;
            }

            bool hasAnyRoleMapEntries =
                (StarostaMap != null && StarostaMap.Values.Any(v => v)) ||
                (AdminMap != null && AdminMap.Values.Any(v => v));

            if (hasAnyRoleMapEntries)
            {
                if (StarostaMap != null && StarostaMap.Any(kvp => kvp.Value && IsMemberMatch(kvp.Key, targets)))
                {
                    return UserRole.Starosta;
                }

                if (AdminMap != null && AdminMap.Any(kvp => kvp.Value && IsMemberMatch(kvp.Key, targets)))
                {
                    return UserRole.Admin;
                }

                return UserRole.Student;
            }

            // Fallback wyłącznie dla archiwalnych grup sprzed wprowadzenia StarostaMap/AdminMap
            if (HasStarosta(memberId)) return UserRole.Starosta;
            if (HasAdmin(memberId)) return UserRole.Admin;
            return UserRole.Student;
        }

        /// <summary>
        /// Wyznacza plan opuszczenia grupy lub usunięcia konta członka grupy wraz z sukcesją <see cref="OwnerId"/>.
        /// Cała grupa jest przeznaczona do usunięcia wyłącznie wtedy, gdy odchodzi jej właściciel i nie ma w niej innych aktywnych Starostów ani Adminów.
        /// </summary>
        public GroupDeparturePlan ApplyMemberDeparture(string uid, string? secondaryId = null)
        {
            if (string.IsNullOrWhiteSpace(uid))
            {
                return new GroupDeparturePlan(false, false, false, OwnerId);
            }

            var roleIds = new List<string> { uid.Trim() };
            if (!string.IsNullOrWhiteSpace(secondaryId))
            {
                roleIds.Add(secondaryId.Trim());
                roleIds.Add(FirebaseSecurityHelper.SanitizeKey(secondaryId));
            }

            var matchTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in roleIds)
            {
                matchTargets.Add(r);
                matchTargets.Add(FirebaseSecurityHelper.SanitizeKey(r));
            }

            bool wasOwner = !string.IsNullOrWhiteSpace(OwnerId) && IsMemberMatch(OwnerId, matchTargets);
            bool wasStarosta = wasOwner ||
                               GetVerifiedRole(uid) == UserRole.Starosta ||
                               (!string.IsNullOrWhiteSpace(secondaryId) && GetVerifiedRole(secondaryId) == UserRole.Starosta);

            bool hasAnyRoleMapEntries =
                (StarostaMap != null && StarostaMap.Values.Any(v => v)) ||
                (AdminMap != null && AdminMap.Values.Any(v => v));

            if (hasAnyRoleMapEntries)
            {
                var activeStarostas = StarostaMap?
                    .Where(kvp => kvp.Value && !string.IsNullOrWhiteSpace(kvp.Key))
                    .Select(kvp => kvp.Key.Trim())
                    .ToList() ?? new List<string>();
                var activeAdmins = AdminMap?
                    .Where(kvp => kvp.Value && !string.IsNullOrWhiteSpace(kvp.Key))
                    .Select(kvp => kvp.Key.Trim())
                    .ToList() ?? new List<string>();

                (Starostas, StarostaMap) = RebuildRolePairFromList(activeStarostas);
                (Admins, AdminMap) = RebuildRolePairFromList(activeAdmins);
            }
            else
            {
                NormalizeRolesFromCloud();
            }

            RemoveMemberFromAllRoles(roleIds);

            if (!wasStarosta)
            {
                return new GroupDeparturePlan(
                    ShouldDeleteEntireGroup: false,
                    CanPatchGroupAsStarosta: false,
                    ShouldDeleteOwnAdminMapEntry: true,
                    NewOwnerId: OwnerId);
            }

            if (wasOwner)
            {
                if (Starostas != null && Starostas.Count > 0)
                {
                    OwnerId = Starostas[0];
                    AddStarosta(OwnerId);
                    AddAdmin(OwnerId);
                    return new GroupDeparturePlan(
                        ShouldDeleteEntireGroup: false,
                        CanPatchGroupAsStarosta: true,
                        ShouldDeleteOwnAdminMapEntry: true,
                        NewOwnerId: OwnerId);
                }

                if (Admins != null && Admins.Count > 0)
                {
                    OwnerId = Admins[0];
                    AddStarosta(OwnerId);
                    AddAdmin(OwnerId);
                    return new GroupDeparturePlan(
                        ShouldDeleteEntireGroup: false,
                        CanPatchGroupAsStarosta: true,
                        ShouldDeleteOwnAdminMapEntry: true,
                        NewOwnerId: OwnerId);
                }

                return new GroupDeparturePlan(
                    ShouldDeleteEntireGroup: true,
                    CanPatchGroupAsStarosta: false,
                    ShouldDeleteOwnAdminMapEntry: false,
                    NewOwnerId: null);
            }

            return new GroupDeparturePlan(
                ShouldDeleteEntireGroup: false,
                CanPatchGroupAsStarosta: true,
                ShouldDeleteOwnAdminMapEntry: true,
                NewOwnerId: OwnerId);
        }

        /// <summary>
        /// Uzgadnia kod grupy oraz zweryfikowaną rolę sesji na podstawie odpowiedzi z węzła grupy w Firebase.
        /// Nigdy nie podnosi roli powyżej <see cref="UserRole.Student"/> wyłącznie na podstawie <see cref="UserMembership.Role"/>,
        /// a gdy grupa nie istnieje w stanie online (bez błędu sieciowego), czyści nieistniejący <c>GroupCode</c>.
        /// </summary>
        public static GroupSessionResolution ResolveSessionGroupAndRole(
            string uid,
            UserMembership? membership,
            string? resolvedGroupCode,
            FirebaseGroup? rawGroupFromCloud,
            bool groupFetchSucceededOnline)
        {
            if (membership == null || string.IsNullOrWhiteSpace(membership.GroupCode))
            {
                return new GroupSessionResolution(string.Empty, UserRole.Student, false, false);
            }

            var activeCode = string.IsNullOrWhiteSpace(resolvedGroupCode)
                ? membership.GroupCode.Trim().ToUpperInvariant()
                : resolvedGroupCode.Trim().ToUpperInvariant();

            if (rawGroupFromCloud != null)
            {
                var verifiedRole = rawGroupFromCloud.GetVerifiedRole(uid);
                bool needsMembershipSync =
                    !string.Equals(membership.GroupCode, activeCode, StringComparison.Ordinal) ||
                    !string.Equals(membership.Role, verifiedRole.ToString(), StringComparison.Ordinal);

                return new GroupSessionResolution(activeCode, verifiedRole, false, needsMembershipSync);
            }

            if (groupFetchSucceededOnline)
            {
                // Odpowiedź online potwierdziła brak grupy w bazie — wyczyść martwy GroupCode
                return new GroupSessionResolution(string.Empty, UserRole.Student, true, false);
            }

            // Tryb offline lub przejściowy błąd sieci — zachowaj GroupCode dla lokalnego cache'u, lecz nie ufaj niezweryfikowanej roli > Student
            return new GroupSessionResolution(activeCode, UserRole.Student, false, false);
        }

        public bool AddAdmin(string? memberId)
        {
            if (string.IsNullOrWhiteSpace(memberId)) return false;
            Admins ??= new List<string>();
            var trimmed = memberId.Trim();
            if (ContainsMemberInList(Admins, trimmed))
            {
                SyncRoleMapsFromLists();
                return false;
            }

            Admins.Add(trimmed);
            SyncRoleMapsFromLists();
            return true;
        }

        public bool RemoveAdmin(string? memberId)
        {
            if (string.IsNullOrWhiteSpace(memberId) || Admins == null)
            {
                SyncRoleMapsFromLists();
                return false;
            }

            var targets = BuildMatchSet(memberId);
            int removed = Admins.RemoveAll(a => IsMemberMatch(a, targets));
            SyncRoleMapsFromLists();
            return removed > 0;
        }

        public bool AddStarosta(string? memberId)
        {
            if (string.IsNullOrWhiteSpace(memberId)) return false;
            Starostas ??= new List<string>();
            var trimmed = memberId.Trim();
            if (ContainsMemberInList(Starostas, trimmed))
            {
                SyncRoleMapsFromLists();
                return false;
            }

            Starostas.Add(trimmed);
            SyncRoleMapsFromLists();
            return true;
        }

        public bool RemoveStarosta(string? memberId)
        {
            if (string.IsNullOrWhiteSpace(memberId) || Starostas == null)
            {
                SyncRoleMapsFromLists();
                return false;
            }

            var targets = BuildMatchSet(memberId);
            int removed = Starostas.RemoveAll(s => IsMemberMatch(s, targets));
            SyncRoleMapsFromLists();
            return removed > 0;
        }

        public bool RemoveMemberFromAllRoles(IEnumerable<string>? memberIds)
        {
            if (memberIds == null) return false;
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in memberIds)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                var trimmed = id.Trim();
                targets.Add(trimmed);
                targets.Add(FirebaseSecurityHelper.SanitizeKey(trimmed));
            }
            if (targets.Count == 0) return false;

            int removedStarostas = Starostas?.RemoveAll(s => IsMemberMatch(s, targets)) ?? 0;
            int removedAdmins = Admins?.RemoveAll(a => IsMemberMatch(a, targets)) ?? 0;
            SyncRoleMapsFromLists();
            return removedStarostas > 0 || removedAdmins > 0;
        }

        private static (List<string> list, Dictionary<string, bool> map) MergeAndRebuildRolePair(
            List<string>? existingList,
            Dictionary<string, bool>? existingMap)
        {
            var merged = new List<string>();
            var seenRaw = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenSanitized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (existingList != null)
            {
                foreach (var entry in existingList)
                {
                    if (string.IsNullOrWhiteSpace(entry)) continue;
                    var trimmed = entry.Trim();
                    var sanitized = FirebaseSecurityHelper.SanitizeKey(trimmed);
                    if (sanitized == "EMPTY") continue;
                    if (seenRaw.Add(trimmed) && seenSanitized.Add(sanitized))
                    {
                        merged.Add(trimmed);
                    }
                }
            }

            if (existingMap != null)
            {
                foreach (var kvp in existingMap)
                {
                    if (!kvp.Value || string.IsNullOrWhiteSpace(kvp.Key)) continue;
                    var trimmed = kvp.Key.Trim();
                    var sanitized = FirebaseSecurityHelper.SanitizeKey(trimmed);
                    if (sanitized == "EMPTY") continue;
                    if (seenRaw.Add(trimmed) && seenSanitized.Add(sanitized))
                    {
                        merged.Add(trimmed);
                    }
                }
            }

            return RebuildRolePairFromList(merged);
        }

        private static (List<string> list, Dictionary<string, bool> map) RebuildRolePairFromList(List<string>? sourceList)
        {
            var cleanList = new List<string>();
            var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (sourceList != null)
            {
                foreach (var entry in sourceList)
                {
                    if (string.IsNullOrWhiteSpace(entry)) continue;
                    var trimmed = entry.Trim();
                    var sanitized = FirebaseSecurityHelper.SanitizeKey(trimmed);
                    if (sanitized == "EMPTY") continue;

                    if (seen.Add(trimmed))
                    {
                        cleanList.Add(trimmed);
                    }
                    map[sanitized] = true;
                }
            }

            return (cleanList, map);
        }

        private static bool ContainsMember(List<string>? list, Dictionary<string, bool>? map, string? memberId)
        {
            if (string.IsNullOrWhiteSpace(memberId)) return false;
            var targets = BuildMatchSet(memberId);

            if (list != null && list.Any(item => IsMemberMatch(item, targets)))
                return true;

            if (map != null)
            {
                foreach (var kvp in map)
                {
                    if (kvp.Value && IsMemberMatch(kvp.Key, targets))
                        return true;
                }
            }

            return false;
        }

        private static bool ContainsMemberInList(List<string> list, string memberId)
        {
            var targets = BuildMatchSet(memberId);
            return list.Any(item => IsMemberMatch(item, targets));
        }

        private static HashSet<string> BuildMatchSet(string memberId)
        {
            var trimmed = memberId.Trim();
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                trimmed,
                FirebaseSecurityHelper.SanitizeKey(trimmed)
            };
        }

        private static bool IsMemberMatch(string? candidate, HashSet<string> targets)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return false;
            var trimmed = candidate.Trim();
            return targets.Contains(trimmed) || targets.Contains(FirebaseSecurityHelper.SanitizeKey(trimmed));
        }
    }

    public readonly record struct GroupDeparturePlan(
        bool ShouldDeleteEntireGroup,
        bool CanPatchGroupAsStarosta,
        bool ShouldDeleteOwnAdminMapEntry,
        string? NewOwnerId);

    public readonly record struct GroupSessionResolution(
        string EffectiveGroupCode,
        UserRole VerifiedRole,
        bool ShouldClearCloudMembership,
        bool ShouldUpdateCloudMembership);

    public class UserMembership
    {
        public string GroupCode { get; set; } = "";
        public string Role { get; set; } = "Student";
        public DateTime LastUpdated { get; set; } = DateTime.UtcNow;

        [JsonIgnore]
        [Newtonsoft.Json.JsonIgnore]
        internal bool IsRoleVerifiedAgainstGroup { get; set; }
    }

    public class DeletedAccountTombstone
    {
        public string Album { get; set; } = "";
        public DateTime? DeletedAt { get; set; }
    }

    public class FirebaseNoteTombstone
    {
        public string DeletedAt { get; set; } = DateTime.UtcNow.ToString("O");
    }

    public class UsosRemoteConfig
    {
        public string ConsumerKey { get; set; } = string.Empty;
        public string ConsumerSecret { get; set; } = string.Empty;
        public string OAuthProxyBaseUrl { get; set; } = string.Empty;
        public string FirebaseWebApiKey { get; set; } = string.Empty;
    }

    public class RemoteCameraSession
    {
        public string SessionId { get; set; } = "default";
        public string NoteId { get; set; } = "";
        public string NoteTitle { get; set; } = "";
        public string Status { get; set; } = "idle"; // idle, ready, uploaded, completed, cancelled, offline
        public bool IsListening { get; set; } = false;
        public string? LocalEndpoint { get; set; } // http://192.168.1.124:5273
        public string? AuthToken { get; set; }
        public string? PhotoDataBase64 { get; set; }
        public string? ContentType { get; set; } = "image/jpeg";
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }
}
