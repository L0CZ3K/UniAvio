using System.Net;
using Firebase.Database;
using Portal_Studenta.Services;
using Xunit;

namespace PortalStudenta.Tests
{
    public class FirebaseSecurityTests
    {
        [Theory]
        [InlineData(null, "EMPTY")]
        [InlineData("", "EMPTY")]
        [InlineData("   ", "EMPTY")]
        [InlineData("\t\n", "EMPTY")]
        public void SanitizeKey_NullOrEmptyOrWhitespace_ReturnsEMPTY(string? input, string expected)
        {
            var result = FirebaseSecurityHelper.SanitizeKey(input);
            Assert.Equal(expected, result);
        }

        [Theory]
        [InlineData("12345", "12345")]
        [InlineData("album_studenta", "album_studenta")]
        [InlineData("GROUP123", "GROUP123")]
        public void SanitizeKey_ValidKeyWithoutSpecialChars_RemainsIntact(string input, string expected)
        {
            var result = FirebaseSecurityHelper.SanitizeKey(input);
            Assert.Equal(expected, result);
        }

        [Fact]
        public void SanitizeKey_ReplacesAllFirebaseForbiddenCharacters()
        {
            // Firebase zabrania znaków: '.', '$', '#', '[', ']', '/', '|' oraz spacji
            string dangerousKey = "user.1$2#3[A]B/C|D E";
            string expectedKey = "user_1_2_3_A_B_C_D_E";

            var result = FirebaseSecurityHelper.SanitizeKey(dangerousKey);

            Assert.Equal(expectedKey, result);
            Assert.DoesNotContain(".", result);
            Assert.DoesNotContain("$", result);
            Assert.DoesNotContain("#", result);
            Assert.DoesNotContain("[", result);
            Assert.DoesNotContain("]", result);
            Assert.DoesNotContain("/", result);
            Assert.DoesNotContain("|", result);
            Assert.DoesNotContain(" ", result);
        }

        [Fact]
        public void SanitizeKey_UsosCourseCodesWithDotsAndSlashes_SanitizesSafely()
        {
            string usosCourse = "1000-213B-ANG.1/WZ";
            var result = FirebaseSecurityHelper.SanitizeKey(usosCourse);

            Assert.Equal("1000-213B-ANG_1_WZ", result);
        }

        [Fact]
        public void SanitizeKey_PreservesPolishCharacters()
        {
            string polishSubject = "Inżynieria_Oprogramowania_Ćwiczenia";
            var result = FirebaseSecurityHelper.SanitizeKey(polishSubject);

            Assert.Equal("Inżynieria_Oprogramowania_Ćwiczenia", result);
        }

        [Fact]
        public void SanitizeKey_TrimsSurroundingWhitespace()
        {
            string input = "   123456   ";
            var result = FirebaseSecurityHelper.SanitizeKey(input);

            Assert.Equal("123456", result);
        }

        // --- TESTY WALIDACJI KODU GRUPY (IsValidGroupCode) ---

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("1234")]          // Za krótki (< 5 znaków)
        [InlineData("ABCD")]          // Za krótki (< 5 znaków)
        [InlineData("ABCDEFGHIJKLM")] // Za długi (> 12 znaków)
        [InlineData("GROUP-1")]       // Myślnik jest zabroniony
        [InlineData("GROUP 1")]       // Spacja jest zabroniona
        [InlineData("GROUP_1")]       // Podkreślnik jest zabroniony w kodzie grupy
        [InlineData("GROUP.1")]       // Kropka jest zabroniona
        [InlineData("GRP#99")]        // Hasztag zabroniony
        [InlineData("GRP$99")]        // Dolar zabroniony
        public void IsValidGroupCode_InvalidInputs_ReturnsFalse(string? code)
        {
            var isValid = FirebaseSecurityHelper.IsValidGroupCode(code);
            Assert.False(isValid);
        }

        [Theory]
        [InlineData("ABCDE")]        // Minimalna długość (5)
        [InlineData("12345")]        // Cyfry (5)
        [InlineData("GRUPA1")]       // 6 znaków
        [InlineData("grupa1")]       // Małe litery są akceptowane (case-insensitive)
        [InlineData("TESTGROUP12")]  // 11 znaków
        [InlineData("1234567890AB")] // Maksymalna długość (12)
        public void IsValidGroupCode_ValidAlphanumericCodes_ReturnsTrue(string code)
        {
            var isValid = FirebaseSecurityHelper.IsValidGroupCode(code);
            Assert.True(isValid);
        }

        // --- TESTY GENEROWANIA LOSOWEGO KODU GRUPY (GenerateRandomGroupCode) ---

        [Theory]
        [InlineData(5)]
        [InlineData(6)]
        [InlineData(8)]
        [InlineData(12)]
        public void GenerateRandomGroupCode_SpecifiedValidLengths_GeneratesValidCodes(int length)
        {
            var code = FirebaseSecurityHelper.GenerateRandomGroupCode(length);

            Assert.Equal(length, code.Length);
            Assert.True(FirebaseSecurityHelper.IsValidGroupCode(code));
        }

        [Theory]
        [InlineData(0, 5)]    // 0 ograniczane do minimum 5
        [InlineData(-10, 5)]  // ujemne ograniczane do 5
        [InlineData(3, 5)]    // < 5 ograniczane do 5
        [InlineData(20, 12)]  // > 12 ograniczane do 12
        [InlineData(100, 12)] // > 12 ograniczane do 12
        public void GenerateRandomGroupCode_OutOfBoundsLength_ClampsSafely(int requestedLength, int expectedLength)
        {
            var code = FirebaseSecurityHelper.GenerateRandomGroupCode(requestedLength);

            Assert.Equal(expectedLength, code.Length);
            Assert.True(FirebaseSecurityHelper.IsValidGroupCode(code));
        }

        [Fact]
        public void GenerateRandomGroupCode_MultipleGenerations_ProducesDistinctCodes()
        {
            var codes = new HashSet<string>();
            for (int i = 0; i < 50; i++)
            {
                codes.Add(FirebaseSecurityHelper.GenerateRandomGroupCode(8));
            }

            // Prawdopodobieństwo kolizji przy 8-znakowych kodach z 36-znakowego alfabetu jest astronomicznie małe
            Assert.True(codes.Count >= 49, "Generowane kody grup powinny mieć wysoką entropię i brak kolizji.");
        }

        [Fact]
        public void DatabaseRulesJson_ExistsAndHasValidJsonSyntax()
        {
            // Find database.rules.json relative to tests directory or repository root
            string path = System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "../../../../database.rules.json");
            if (!System.IO.File.Exists(path))
            {
                path = System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "../../../database.rules.json");
            }
            if (!System.IO.File.Exists(path))
            {
                path = "database.rules.json";
            }

            Assert.True(System.IO.File.Exists(path), $"Plik reguł bazy danych powinien istnieć pod ścieżką: {path}");

            string content = System.IO.File.ReadAllText(path);
            using var doc = System.Text.Json.JsonDocument.Parse(content);
            Assert.True(doc.RootElement.TryGetProperty("rules", out var rulesEl));
            Assert.True(rulesEl.TryGetProperty("users", out _));
            Assert.True(rulesEl.TryGetProperty("groups", out _));
            Assert.True(rulesEl.TryGetProperty("deleted_accounts", out _));
            Assert.True(rulesEl.TryGetProperty("system_announcements", out var sysEl));

            // System announcements must not be writable by regular clients
            Assert.False(sysEl.GetProperty(".write").GetBoolean());
        }

        [Fact]
        public void DatabaseRulesJson_PollsRule_EnforcesClosedPollWriteProtection()
        {
            string path = System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "../../../../database.rules.json");
            if (!System.IO.File.Exists(path))
            {
                path = "database.rules.json";
            }
            if (!System.IO.File.Exists(path)) return;

            string content = System.IO.File.ReadAllText(path);
            using var doc = System.Text.Json.JsonDocument.Parse(content);
            var pollVoteWrite = doc.RootElement
                .GetProperty("rules")
                .GetProperty("groups")
                .GetProperty("$groupCode")
                .GetProperty("polls")
                .GetProperty("$pollId")
                .GetProperty("Votes")
                .GetProperty("$albumNumber")
                .GetProperty(".write")
                .GetString();

            Assert.NotNull(pollVoteWrite);
            Assert.Contains("IsClosed", pollVoteWrite);
            Assert.Contains("root.child('groups')", pollVoteWrite);
        }

        [Fact]
        public void DatabaseRulesJson_EnforcesAuthUidIsolationAndRoleBasedGroupAccess()
        {
            string path = System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "../../../../database.rules.json");
            if (!System.IO.File.Exists(path))
            {
                path = System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "../../../database.rules.json");
            }
            if (!System.IO.File.Exists(path))
            {
                path = "database.rules.json";
            }

            Assert.True(System.IO.File.Exists(path));
            string content = System.IO.File.ReadAllText(path);
            using var doc = System.Text.Json.JsonDocument.Parse(content);
            var rules = doc.RootElement.GetProperty("rules");

            // 1. Prywatne dane studenta chronione przez auth.uid == $albumNumber
            var userNode = rules.GetProperty("users").GetProperty("$albumNumber");
            Assert.Equal("auth != null && auth.uid == $albumNumber", userNode.GetProperty(".read").GetString());
            Assert.Equal("auth != null && auth.uid == $albumNumber", userNode.GetProperty(".write").GetString());
            Assert.True(userNode.TryGetProperty("membership", out _));
            Assert.True(userNode.TryGetProperty("personal_events", out _));
            Assert.True(userNode.TryGetProperty("modifications", out _));
            Assert.True(userNode.TryGetProperty("attendances", out _));
            Assert.True(userNode.TryGetProperty("notes", out _));
            Assert.True(userNode.TryGetProperty("note_attachments", out _));
            Assert.True(userNode.TryGetProperty("deleted_notes", out _));
            Assert.True(userNode.TryGetProperty("notes_meta", out _));
            Assert.True(userNode.TryGetProperty("camera_sessions", out _));

            // 2. Grupy: brak odczytu root /groups, indeksowanie OwnerId, brak publicznego zapisu, uprawnienia po mapach ról
            var groupsNode = rules.GetProperty("groups");
            Assert.False(groupsNode.TryGetProperty(".read", out _));
            Assert.Equal("OwnerId", groupsNode.GetProperty(".indexOn")[0].GetString());

            var groupCodeNode = groupsNode.GetProperty("$groupCode");
            Assert.Equal("auth != null", groupCodeNode.GetProperty(".read").GetString());
            var groupWriteExpr = groupCodeNode.GetProperty(".write").GetString();
            Assert.NotNull(groupWriteExpr);
            Assert.DoesNotContain("AdminMap", groupWriteExpr);
            Assert.Contains("StarostaMap", groupWriteExpr);

            foreach (var mgmtField in new[] { "OwnerId", "CreatedAt", "Starostas", "Admins", "StarostaMap", "AdminMap", "RedirectTo" })
            {
                var fieldWrite = groupCodeNode.GetProperty(mgmtField).GetProperty(".write").GetString();
                Assert.NotNull(fieldWrite);
                Assert.Contains("OwnerId", fieldWrite);
                Assert.Contains("StarostaMap", fieldWrite);
                Assert.DoesNotContain("AdminMap", fieldWrite);
            }

            var announcementValidate = groupCodeNode.GetProperty("announcements").GetProperty("$announcementId").GetProperty(".validate").GetString();
            Assert.NotNull(announcementValidate);
            Assert.Contains("IsSystem", announcementValidate);
            Assert.Contains("== false", announcementValidate);

            foreach (var subNodeName in new[] { "events/$eventId", "announcements/$announcementId", "modifications/$lessonKey", "shared_notes/$noteId", "deleted_notes/$noteId" })
            {
                var parts = subNodeName.Split('/');
                var childNode = groupCodeNode.GetProperty(parts[0]).GetProperty(parts[1]);
                var writeExpr = childNode.GetProperty(".write").GetString();
                Assert.NotNull(writeExpr);
                Assert.Contains("auth != null", writeExpr);
                Assert.Contains("OwnerId", writeExpr);
                Assert.Contains("StarostaMap", writeExpr);
                Assert.Contains("AdminMap", writeExpr);
            }

            // 3. Ankiety: brak ogólnego .write na Votes, głosowanie tylko dla własnego auth.uid i członka grupy przy otwartej ankiecie
            var votesNode = groupCodeNode.GetProperty("polls").GetProperty("$pollId").GetProperty("Votes");
            Assert.False(votesNode.TryGetProperty(".write", out _));
            var voterWrite = votesNode.GetProperty("$albumNumber").GetProperty(".write").GetString();
            Assert.NotNull(voterWrite);
            Assert.Contains("auth.uid == $albumNumber", voterWrite);
            Assert.Contains("membership", voterWrite);
            Assert.Contains("GroupCode", voterWrite);
            Assert.Contains("IsClosed", voterWrite);

            // 4. deleted_accounts chronione per użytkownik
            var deletedNode = rules.GetProperty("deleted_accounts").GetProperty("$albumNumber");
            Assert.Equal("auth != null && auth.uid == $albumNumber", deletedNode.GetProperty(".read").GetString());
            Assert.Equal("auth != null && auth.uid == $albumNumber", deletedNode.GetProperty(".write").GetString());

            // 5. system_announcements oraz app_config tylko do odczytu
            Assert.True(rules.GetProperty("system_announcements").GetProperty(".read").GetBoolean());
            Assert.False(rules.GetProperty("system_announcements").GetProperty(".write").GetBoolean());
            Assert.True(rules.GetProperty("app_config").GetProperty(".read").GetBoolean());
            Assert.False(rules.GetProperty("app_config").GetProperty(".write").GetBoolean());
        }

        [Fact]
        public void ResolveAuthorizedUserId_AlwaysPrefersAuthenticatedUidAndRejectsRawUsosId()
        {
            // Arrange & Act & Assert: AuthenticatedUid ma absolutny priorytet nawet jeśli przekazano usosId
            Assert.Equal("320606", FirebaseSecurityHelper.ResolveAuthorizedUserId(
                authenticatedUid: "320606",
                requestedId: "1179243",
                storedStudentNumber: "320606",
                storedUsosId: "1179243"));

            // AuthenticatedUid z prefiksem usos_ dla studentów bez numeru albumu pozostaje nienaruszony
            Assert.Equal("usos_1179243", FirebaseSecurityHelper.ResolveAuthorizedUserId(
                authenticatedUid: "usos_1179243",
                requestedId: "1179243",
                storedStudentNumber: "",
                storedUsosId: "1179243"));

            // Brak AuthenticatedUid -> używa numeru albumu, nigdy usosId
            Assert.Equal("320606", FirebaseSecurityHelper.ResolveAuthorizedUserId(
                authenticatedUid: null,
                requestedId: "1179243",
                storedStudentNumber: "320606",
                storedUsosId: "1179243"));

            // Brak AuthenticatedUid i numeru albumu, przekazano wyłącznie usosId -> pusty ciąg (brak kolizji z auth.uid)
            Assert.Equal(string.Empty, FirebaseSecurityHelper.ResolveAuthorizedUserId(
                authenticatedUid: null,
                requestedId: "1179243",
                storedStudentNumber: null,
                storedUsosId: "1179243"));

            // Wartości puste/kontrolne nie mogą mapować się na "EMPTY"
            Assert.Equal(string.Empty, FirebaseSecurityHelper.ResolveAuthorizedUserId(
                authenticatedUid: "\x00\x0a",
                requestedId: "   ",
                storedStudentNumber: null,
                storedUsosId: null));
        }

        [Fact]
        public void RedactAuthQueryParameters_MasksAuthAndKeyTokensInUrlsAndLogs()
        {
            // Arrange
            const string rawError = "Response status code does not indicate success: 401 (Unauthorized) at https://uniavio-default-rtdb.europe-west1.firebasedatabase.app/deleted_accounts/1179243.json?auth=eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.payload.sig&print=silent";
            const string rawKeyUrl = "Request failed for https://identitytoolkit.googleapis.com/v1/accounts:signInWithCustomToken?key=AIzaSyDummyApiKey123";

            // Act
            var safeError = FirebaseSecurityHelper.RedactAuthQueryParameters(rawError);
            var safeKeyUrl = FirebaseSecurityHelper.RedactAuthQueryParameters(rawKeyUrl);

            // Assert
            Assert.DoesNotContain("eyJhbGci", safeError);
            Assert.Contains("?auth=[REDACTED]&print=silent", safeError);
            Assert.DoesNotContain("AIzaSyDummyApiKey123", safeKeyUrl);
            Assert.Contains("?key=[REDACTED]", safeKeyUrl);
            Assert.Equal(string.Empty, FirebaseSecurityHelper.RedactAuthQueryParameters(null));
        }

        [Fact]
        public void FormatSafeError_RedactsFirebaseExceptionAndGenericExceptionTokens()
        {
            // Arrange
            var fbEx = new FirebaseException(
                "https://uniavio-default-rtdb.europe-west1.firebasedatabase.app/users/320606/notes.json?auth=eyJhbGciOiJSUzI1NiJ9.secret.sig",
                string.Empty,
                "{\"error\":\"Permission denied\"}",
                HttpStatusCode.Unauthorized);
            var genericEx = new InvalidOperationException(
                "Request failed at https://uniavio-default-rtdb.europe-west1.firebasedatabase.app/test.json?auth=secretJwt&key=AIzaSecret");

            // Act
            var safeFb = FirebaseSecurityHelper.FormatSafeError(fbEx);
            var safeGeneric = FirebaseSecurityHelper.FormatSafeError(genericEx);
            var safeNull = FirebaseSecurityHelper.FormatSafeError(null);

            // Assert
            Assert.Contains("HTTP 401 (Unauthorized)", safeFb);
            Assert.Contains("Permission denied", safeFb);
            Assert.DoesNotContain("eyJhbGciOiJSUzI1NiJ9", safeFb);
            Assert.DoesNotContain(".secret.sig", safeFb);

            Assert.Contains("?auth=[REDACTED]&key=[REDACTED]", safeGeneric);
            Assert.DoesNotContain("secretJwt", safeGeneric);
            Assert.DoesNotContain("AIzaSecret", safeGeneric);

            Assert.Equal(string.Empty, safeNull);
        }

        [Fact]
        public void ResolveAuthorizedUserId_UsesStudentNumberFallbackAndRejectsEmptyOrUsosId()
        {
            // Gdy AuthenticatedUid jest puste, przekazany numer studenta z ProfileService.StudentNumber jest używany
            Assert.Equal("320606", FirebaseSecurityHelper.ResolveAuthorizedUserId(
                authenticatedUid: null,
                requestedId: "320606",
                storedStudentNumber: "",
                storedUsosId: "1179243"));

            // Gdy warstwa wywołująca przekazała pusty string (wcześniejszy martwy klucz "user_album"), działa fallback z storedStudentNumber
            Assert.Equal("320606", FirebaseSecurityHelper.ResolveAuthorizedUserId(
                authenticatedUid: "",
                requestedId: "",
                storedStudentNumber: "320606",
                storedUsosId: "1179243"));

            // Gdy dostępne jest wyłącznie usosId, zwracany jest pusty string
            Assert.Equal(string.Empty, FirebaseSecurityHelper.ResolveAuthorizedUserId(
                authenticatedUid: null,
                requestedId: "1179243",
                storedStudentNumber: null,
                storedUsosId: "1179243"));

            // Białe znaki i niedozwolone znaki klucza RTDB są bezpiecznie obsługiwane, a usosId z spacjami też jest odrzucane
            Assert.Equal("320606_1", FirebaseSecurityHelper.ResolveAuthorizedUserId(
                authenticatedUid: null,
                requestedId: " 320606.1 ",
                storedStudentNumber: "",
                storedUsosId: " 1179243 "));
            Assert.Equal(string.Empty, FirebaseSecurityHelper.ResolveAuthorizedUserId(
                authenticatedUid: null,
                requestedId: " 1179243 ",
                storedStudentNumber: "",
                storedUsosId: "1179243"));
        }

        [Fact]
        public void Stage5CleanupAndConsolidation_SourceGuardrails_NoDeadCodeAndUnifiedHelpersUsed()
        {
            string? repoRoot = FindRepositoryRoot();
            Assert.NotNull(repoRoot);

            var fbCore = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/Firebase/FirebaseService.Core.cs"));
            Assert.Contains("ResolveAuthorizedUserUid", fbCore);
            Assert.DoesNotContain("_reactivePollCallbacks", fbCore);

            var fbEvents = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/Firebase/FirebaseService.Events.cs"));
            Assert.DoesNotContain("SubscribeToGroupEvents", fbEvents);
            Assert.DoesNotContain("SaveAttendanceAsync", fbEvents);

            var fbAnnouncements = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/Firebase/FirebaseService.AnnouncementsAndPolls.cs"));
            Assert.DoesNotContain("SubscribeToGroupPolls", fbAnnouncements);

            var fbGroups = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/Firebase/FirebaseService.Groups.cs"));
            Assert.DoesNotContain("DeleteUserMembershipAsync", fbGroups);
            Assert.DoesNotContain("FindUserGroupAsync", fbGroups);
            Assert.DoesNotContain("UnsubscribeUserMembership", fbGroups);
            Assert.DoesNotContain("AddGroupStarostaAsync", fbGroups);
            Assert.DoesNotContain("RemoveGroupStarostaAsync", fbGroups);
            Assert.DoesNotContain("GroupExistsAsync", fbGroups);

            var fbCamera = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/Firebase/FirebaseService.CameraAndAccount.cs"));
            Assert.DoesNotContain("CreateRemoteCameraSessionAsync", fbCamera);
            Assert.DoesNotContain("DeleteRemoteCameraSessionAsync", fbCamera);
            Assert.DoesNotContain("UnsubscribeUserAccountDeletion", fbCamera);

            var appState = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/AppState.cs"));
            foreach (var removed in new[] { "IsStarostaMode", "IsAdminMode", "CycleWeekParity", "Unsubscribe(", "ToggleInvertWeeks", "ToggleAdminMode", "SetStarostaMode", "app_starosta", "app_admin", "app_invertweeks" })
            {
                Assert.DoesNotContain(removed, appState);
            }

            var profileCs = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Components/Pages/Profile.razor.cs"));
            Assert.DoesNotContain("IsStarostaMode", profileCs);
            Assert.DoesNotContain("GetCurrentFirebaseUid", profileCs);

            var homeCs = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Components/Pages/Home.razor.cs"));
            Assert.DoesNotContain("GetUserAlbum", homeCs);
            Assert.Contains("ScheduleLogic.GetMondayOfWeek", homeCs);

            var notesCs = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Components/Pages/Notes.razor.cs"));
            Assert.DoesNotContain("GetCurrentStudentAlbum", notesCs);
            Assert.Contains("NoteHtmlSanitizer.CreatePlainTextSnippet", notesCs);

            var searchModal = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Components/Layout/GlobalSearchModal.razor"));
            Assert.Contains("NoteHtmlSanitizer.StripHtml", searchModal);
            Assert.Contains("NoteHtmlSanitizer.CreatePlainTextSnippet", searchModal);

            var scheduleCloud = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/Schedule/ScheduleService.CloudSync.cs"));
            Assert.Contains("NetworkStatusHelper.IsInternetAvailable()", scheduleCloud);

            var bgSync = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/BackgroundSyncService.cs"));
            Assert.Contains("NetworkStatusHelper.IsInternetAvailable()", bgSync);
            Assert.Contains("ScheduleLogic.GetMondayOfWeek", bgSync);

            var usosApi = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/UsosApiService.cs"));
            Assert.Contains("GetSelectedUniversity()", usosApi);
            Assert.DoesNotContain("\"polsl\"", usosApi);

            var usosAuth = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/UsosAuthService.cs"));
            Assert.Contains("GetSelectedUniversity()", usosAuth);
            Assert.DoesNotContain("\"polsl\"", usosAuth);
        }

        [Fact]
        public void Stage1Hardening_SourceGuardrails_NoDeadUserAlbumKeyNoRawPiiOrFullExceptionLogs()
        {
            string? repoRoot = FindRepositoryRoot();
            Assert.NotNull(repoRoot);

            var notesCs = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Components/Pages/Notes.razor.cs"));
            Assert.DoesNotContain("\"user_album\"", notesCs);
            Assert.Contains("ProfileService.StudentNumber", notesCs);

            var fbCore = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/Firebase/FirebaseService.Core.cs"));
            Assert.DoesNotContain("{entry.AlbumNumber}", fbCore);

            var fbAccount = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/Firebase/FirebaseService.CameraAndAccount.cs"));
            Assert.DoesNotContain("({uid})", fbAccount);

            var usosSync = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/Schedule/ScheduleService.UsosSync.cs"));
            Assert.DoesNotContain("+ ex)", usosSync);
            Assert.DoesNotContain("+ authEx)", usosSync);

            var scheduleCs = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Components/Pages/Schedule.razor.cs"));
            Assert.DoesNotContain("+ ex)", scheduleCs);
            Assert.DoesNotContain("+ authEx)", scheduleCs);
        }

        private static string? FindRepositoryRoot()
        {
            var candidates = new[]
            {
                System.IO.Directory.GetCurrentDirectory(),
                System.AppDomain.CurrentDomain.BaseDirectory
            };

            foreach (var start in candidates)
            {
                var dir = new System.IO.DirectoryInfo(start);
                while (dir != null)
                {
                    if (System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "database.rules.json")))
                    {
                        return dir.FullName;
                    }
                    dir = dir.Parent;
                }
            }

            return null;
        }
    }
}
