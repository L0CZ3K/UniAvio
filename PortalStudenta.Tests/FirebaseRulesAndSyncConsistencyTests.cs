using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Firebase.Database;
using Portal_Studenta.Models;
using Portal_Studenta.Services;
using Xunit;

namespace PortalStudenta.Tests
{
    [Collection("NoteStorage")]
    public class FirebaseRulesAndSyncConsistencyTests
    {
        private sealed class RecordingFirebaseNoteSync : IFirebaseNoteSync
        {
            public Func<string, Note, Task>? OnSyncUserNote { get; set; }
            public Func<string, Note, Task>? OnShareGroupNote { get; set; }

            public int SyncUserNoteCalls { get; private set; }
            public int ShareGroupNoteCalls { get; private set; }
            public int UploadUserAttachmentCalls { get; private set; }
            public List<(string Album, Guid NoteId)> UserDeletedCalls { get; } = new();
            public List<(string Album, Guid NoteId)> UserUnsyncedCalls { get; } = new();
            public List<(string Group, Guid NoteId)> GroupUnsharedCalls { get; } = new();
            public List<Note> GroupNotes { get; } = new();
            public List<Note> UserNotes { get; } = new();

            public Task<List<Note>> GetUserNotesFromCloudAsync(string albumNumber) => Task.FromResult(new List<Note>(UserNotes));

            public async Task SyncNoteToCloudAsync(string albumNumber, Note note)
            {
                SyncUserNoteCalls++;
                if (OnSyncUserNote != null)
                {
                    await OnSyncUserNote(albumNumber, note);
                }
            }

            public Task DeleteNoteFromCloudAsync(string albumNumber, Guid noteId)
            {
                UserDeletedCalls.Add((albumNumber, noteId));
                return Task.CompletedTask;
            }

            public Task UnsyncNoteFromCloudAsync(string albumNumber, Guid noteId)
            {
                UserUnsyncedCalls.Add((albumNumber, noteId));
                return Task.CompletedTask;
            }

            public Task<HashSet<Guid>> GetDeletedNoteIdsFromCloudAsync(string albumNumber) => Task.FromResult(new HashSet<Guid>());
            public Task<long> GetUserNotesLastModifiedTicksAsync(string albumNumber) => Task.FromResult(100L);
            public Task UploadUserNoteAttachmentAsync(string albumNumber, Guid noteId, CloudNoteAttachmentPayload payload)
            {
                UploadUserAttachmentCalls++;
                return Task.CompletedTask;
            }
            public Task<CloudNoteAttachmentPayload?> DownloadUserNoteAttachmentAsync(string albumNumber, Guid noteId, string attachmentId) => Task.FromResult<CloudNoteAttachmentPayload?>(null);

            public Task<List<Note>> GetGroupSharedNotesAsync(string groupCode) => Task.FromResult(new List<Note>(GroupNotes));

            public async Task ShareNoteToGroupLobbyAsync(string groupCode, Note note)
            {
                ShareGroupNoteCalls++;
                if (OnShareGroupNote != null)
                {
                    await OnShareGroupNote(groupCode, note);
                }
            }

            public Task UnshareNoteFromGroupLobbyAsync(string groupCode, Guid noteId)
            {
                GroupUnsharedCalls.Add((groupCode, noteId));
                return Task.CompletedTask;
            }

            public Task<HashSet<Guid>> GetGroupDeletedNoteIdsFromCloudAsync(string groupCode) => Task.FromResult(new HashSet<Guid>());
            public Task<long> GetGroupNotesLastModifiedTicksAsync(string groupCode) => Task.FromResult(100L);
            public Task UploadGroupNoteAttachmentAsync(string groupCode, Guid noteId, CloudNoteAttachmentPayload payload) => Task.CompletedTask;
            public Task<CloudNoteAttachmentPayload?> DownloadGroupNoteAttachmentAsync(string groupCode, Guid noteId, string attachmentId) => Task.FromResult<CloudNoteAttachmentPayload?>(null);
        }

        private static string FindRepoRoot()
        {
            foreach (var start in new[] { Directory.GetCurrentDirectory(), AppDomain.CurrentDomain.BaseDirectory })
            {
                var dir = new DirectoryInfo(start);
                while (dir != null)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "database.rules.json")))
                    {
                        return dir.FullName;
                    }
                    dir = dir.Parent;
                }
            }

            throw new FileNotFoundException("Nie odnaleziono pliku database.rules.json w drzewie repozytorium.");
        }

        [Fact]
        public void DatabaseRulesJson_SharedNotesAndAdminMap_EnforceMemberPermissionsReadOnlyAndSelfRemoval()
        {
            var repoRoot = FindRepoRoot();
            var json = File.ReadAllText(Path.Combine(repoRoot, "database.rules.json"));
            using var doc = JsonDocument.Parse(json);
            var groupNode = doc.RootElement.GetProperty("rules").GetProperty("groups").GetProperty("$groupCode");

            // CRIT-04: AdminMap/$uid pozwala użytkownikowi usunąć wyłącznie własny klucz (!newData.exists())
            var adminMapUidWrite = groupNode.GetProperty("AdminMap").GetProperty("$uid").GetProperty(".write").GetString();
            Assert.NotNull(adminMapUidWrite);
            Assert.Contains("auth.uid == $uid", adminMapUidWrite);
            Assert.Contains("!newData.exists()", adminMapUidWrite);

            // CRIT-03: shared_notes/$noteId pozwala na zapis członkom grupy z ochroną AuthorAlbum i IsReadOnlyForGroup oraz bezpiecznym usuwaniem (!newData.exists())
            var sharedNoteWrite = groupNode.GetProperty("shared_notes").GetProperty("$noteId").GetProperty(".write").GetString();
            Assert.NotNull(sharedNoteWrite);
            Assert.Contains("root.child('users').child(auth.uid).child('membership').child('GroupCode').val() == $groupCode", sharedNoteWrite);
            Assert.Contains("newData.child('AuthorAlbum').val() == auth.uid", sharedNoteWrite);
            Assert.Contains("newData.child('AuthorAlbum').val() == data.child('AuthorAlbum').val()", sharedNoteWrite);
            Assert.Contains("data.child('IsReadOnlyForGroup').val() != true", sharedNoteWrite);
            Assert.Contains("!newData.exists()", sharedNoteWrite);

            // CRIT-03: członkowie grupy mogą zapisywać załączniki, metadane i tombstone'y notatek grupowych
            foreach (var path in new[]
            {
                groupNode.GetProperty("shared_note_attachments").GetProperty("$noteId").GetProperty(".write").GetString(),
                groupNode.GetProperty("shared_notes_meta").GetProperty(".write").GetString(),
                groupNode.GetProperty("deleted_notes").GetProperty("$noteId").GetProperty(".write").GetString()
            })
            {
                Assert.NotNull(path);
                Assert.Contains("root.child('users').child(auth.uid).child('membership').child('GroupCode').val() == $groupCode", path);
            }

            // HIGH-03: reguły migracji pustych węzłów przy ChangeGroupCodeAsync
            foreach (var migratedCollection in new[] { "shared_notes", "shared_note_attachments", "deleted_notes" })
            {
                var collectionWrite = groupNode.GetProperty(migratedCollection).GetProperty(".write").GetString();
                Assert.NotNull(collectionWrite);
                Assert.Contains("!data.exists()", collectionWrite);
            }
        }

        [Fact]
        public async Task ChangeNoteSharingModeAsync_OnHttp403_RollsBackMode_ReturnsFalse_AndClearsPendingUploads()
        {
            using var service = new NoteService();
            await service.ClearLocalSessionDataAsync();

            var fakeSync = new RecordingFirebaseNoteSync
            {
                OnShareGroupNote = (_, _) => throw new FirebaseException(
                    "https://uniavio-default-rtdb.europe-west1.firebasedatabase.app/groups/GRP123/shared_notes/n1.json",
                    "{}",
                    "{\"error\":\"Permission denied\"}",
                    HttpStatusCode.Forbidden)
            };

            var note = new Note
            {
                Id = Guid.NewGuid(),
                Title = "Notatka testowa 403",
                Content = "<p>Treść</p>",
                Author = "Student",
                AuthorAlbum = "320606",
                SharingMode = NoteSharingMode.LocalOnly
            };
            await service.SaveNoteAsync(note);

            var changed = await service.ChangeNoteSharingModeAsync(
                note,
                NoteSharingMode.SharedWithAll,
                fakeSync,
                "320606",
                "GRP123");

            Assert.False(changed);
            Assert.Equal(NoteSharingMode.LocalOnly, note.SharingMode);
            Assert.Equal(string.Empty, note.SharedGroupCode);
            Assert.False(service.HasPendingCloudUpload(note.Id));
            Assert.NotNull(service.LastCloudSyncError);
            Assert.Contains("403", service.LastCloudSyncError);
            Assert.Equal(1, fakeSync.ShareGroupNoteCalls);

            var persisted = Assert.Single(service.GetAllNotes(), n => n.Id == note.Id);
            Assert.Equal(NoteSharingMode.LocalOnly, persisted.SharingMode);

            // Kolejny cykl synchronizacji (co 15s) NIE może ponawiać odrzuconego zapisu
            await service.SyncWithCloudAsync(fakeSync, "320606", "GRP123");
            Assert.Equal(1, fakeSync.ShareGroupNoteCalls);

            await service.ClearLocalSessionDataAsync();
        }

        [Fact]
        public async Task SyncWithCloudAsync_OnHttp403PendingUpload_ClearsPendingQueueAndStopsRetryLoop()
        {
            using var service = new NoteService();
            await service.ClearLocalSessionDataAsync();

            var fakeSync = new RecordingFirebaseNoteSync
            {
                OnShareGroupNote = (_, _) => throw new FirebaseException(
                    "https://uniavio-default-rtdb.europe-west1.firebasedatabase.app/groups/GRP123/shared_notes/n2.json",
                    "{}",
                    "{\"error\":\"Permission denied\"}",
                    HttpStatusCode.Forbidden)
            };

            var note = new Note
            {
                Id = Guid.NewGuid(),
                Title = "Pending 403",
                Content = "<p>Brak uprawnień</p>",
                AuthorAlbum = "320606",
                SharingMode = NoteSharingMode.SharedWithAll,
                SharedGroupCode = "GRP123"
            };
            await service.SaveNoteAsync(note);
            Assert.True(service.HasPendingCloudUpload(note.Id));

            // Pierwszy cykl trafia na 403, usuwa wpis z _pendingCloudUploads i przełącza nieopublikowaną notatkę na LocalOnly (ochrona przed utratą danych)
            await service.SyncWithCloudAsync(fakeSync, "320606", "GRP123", forceFullSync: true);
            Assert.Equal(1, fakeSync.ShareGroupNoteCalls);
            Assert.False(service.HasPendingCloudUpload(note.Id));
            var preservedLocal = Assert.Single(service.GetAllNotes(), n => n.Id == note.Id);
            Assert.Equal(NoteSharingMode.LocalOnly, preservedLocal.SharingMode);

            // Kolejny cykl NIE ponawia próby wysyłki ani nie kasuje lokalnej notatki
            await service.SyncWithCloudAsync(fakeSync, "320606", "GRP123", forceFullSync: true);
            Assert.Equal(1, fakeSync.ShareGroupNoteCalls);
            Assert.Contains(service.GetAllNotes(), n => n.Id == note.Id);

            await service.ClearLocalSessionDataAsync();
        }

        [Fact]
        public async Task PropagatePermanentDeleteToCloudAsync_NeverLeaksLocalOnlyTombstones_AndRestrictsGroupTombstoneToSharedWithAll()
        {
            using var service = new NoteService();
            var fakeSync = new RecordingFirebaseNoteSync();

            var localNote = new Note { Id = Guid.NewGuid(), Title = "Prywatna lokalna", SharingMode = NoteSharingMode.LocalOnly };
            var userCloudNote = new Note { Id = Guid.NewGuid(), Title = "Między urządzeniami", SharingMode = NoteSharingMode.BetweenDevices };
            var groupNote = new Note { Id = Guid.NewGuid(), Title = "Wspólna", SharingMode = NoteSharingMode.SharedWithAll, SharedGroupCode = "GRP123" };

            // 1. LocalOnly -> zero wywołań chmurowych
            await service.PropagatePermanentDeleteToCloudAsync(localNote, fakeSync, "320606", "GRP123");
            Assert.Empty(fakeSync.UserDeletedCalls);
            Assert.Empty(fakeSync.GroupUnsharedCalls);

            // 2. BetweenDevices -> tombstone wyłącznie w users/{id}/deleted_notes, brak wycieku do groups/{grp}/deleted_notes
            await service.PropagatePermanentDeleteToCloudAsync(userCloudNote, fakeSync, "320606", "GRP123");
            var userDel = Assert.Single(fakeSync.UserDeletedCalls);
            Assert.Equal("320606", userDel.Album);
            Assert.Equal(userCloudNote.Id, userDel.NoteId);
            Assert.Empty(fakeSync.GroupUnsharedCalls);

            // 3. SharedWithAll -> tombstone grupowy w groups/{grp}/deleted_notes
            await service.PropagatePermanentDeleteToCloudAsync(groupNote, fakeSync, "320606", "GRP123");
            var groupDel = Assert.Single(fakeSync.GroupUnsharedCalls);
            Assert.Equal("GRP123", groupDel.Group);
            Assert.Equal(groupNote.Id, groupDel.NoteId);
        }

        [Fact]
        public async Task EmptyTrashAsync_RespectsCanModifyNotePredicate()
        {
            using var service = new NoteService();
            await service.ClearLocalSessionDataAsync();

            var ownTrashed = new Note
            {
                Id = Guid.NewGuid(),
                Title = "Moja w koszu",
                AuthorAlbum = "320606",
                SharingMode = NoteSharingMode.LocalOnly,
                IsDeleted = true,
                DeletedAt = DateTime.UtcNow
            };
            var protectedGroupTrashed = new Note
            {
                Id = Guid.NewGuid(),
                Title = "Cudza tylko do odczytu",
                AuthorAlbum = "999999",
                SharingMode = NoteSharingMode.SharedWithAll,
                IsReadOnlyForGroup = true,
                IsDeleted = true,
                DeletedAt = DateTime.UtcNow
            };

            await service.SaveNoteAsync(ownTrashed);
            await service.SaveNoteAsync(protectedGroupTrashed);

            var deleted = await service.EmptyTrashAsync(n =>
                NoteService.CanUserModifyNote(n, currentAlbum: "320606", currentUserName: "Jan", isStarostaOrAdmin: false));

            var removed = Assert.Single(deleted);
            Assert.Equal(ownTrashed.Id, removed.Id);
            var remainingInTrash = Assert.Single(service.GetTrashedNotes());
            Assert.Equal(protectedGroupTrashed.Id, remainingInTrash.Id);

            await service.ClearLocalSessionDataAsync();
        }

        [Fact]
        public void FirebaseGroup_ApplyMemberDeparture_TransfersOwnerIdOrDeletesGroupOnlyWhenNoManagersRemain()
        {
            // 1. Właściciel odchodzi, w grupie jest drugi Starosta -> przekazanie OwnerId drugiemu Staroście
            var groupWithSecondStarosta = new FirebaseGroup
            {
                OwnerId = "100001",
                Starostas = new List<string> { "100001", "100002" },
                Admins = new List<string> { "100001", "100002", "100003" }
            };
            groupWithSecondStarosta.SyncRoleMapsFromLists();

            var plan1 = groupWithSecondStarosta.ApplyMemberDeparture("100001");
            Assert.False(plan1.ShouldDeleteEntireGroup);
            Assert.True(plan1.CanPatchGroupAsStarosta);
            Assert.Equal("100002", plan1.NewOwnerId);
            Assert.Equal("100002", groupWithSecondStarosta.OwnerId);
            Assert.False(groupWithSecondStarosta.HasStarosta("100001"));

            // 2. Właściciel odchodzi, brak innego Starosty, ale jest aktywny Admin w AdminMap -> awans Admina na OwnerId/Starosta
            var groupWithAdminSuccessor = new FirebaseGroup
            {
                OwnerId = "100001",
                Starostas = new List<string> { "100001" },
                Admins = new List<string> { "100001", "100003" }
            };
            groupWithAdminSuccessor.SyncRoleMapsFromLists();

            var plan2 = groupWithAdminSuccessor.ApplyMemberDeparture("100001");
            Assert.False(plan2.ShouldDeleteEntireGroup);
            Assert.True(plan2.CanPatchGroupAsStarosta);
            Assert.Equal("100003", plan2.NewOwnerId);
            Assert.Equal("100003", groupWithAdminSuccessor.OwnerId);
            Assert.True(groupWithAdminSuccessor.StarostaMap["100003"]);

            // 3. Były Admin wcześniej sam usunął swój wpis z AdminMap (pozostał tylko ślad w starej tablicy Admins),
            // a teraz odchodzi jedyny Starosta/Owner -> grupa musi zostać usunięta
            var groupWithDepartedAdmin = new FirebaseGroup
            {
                OwnerId = "100001",
                Starostas = new List<string> { "100001" },
                StarostaMap = new Dictionary<string, bool> { ["100001"] = true },
                Admins = new List<string> { "100001", "200999" },
                AdminMap = new Dictionary<string, bool> { ["100001"] = true }
            };

            var plan3 = groupWithDepartedAdmin.ApplyMemberDeparture("100001");
            Assert.True(plan3.ShouldDeleteEntireGroup);
            Assert.Null(plan3.NewOwnerId);

            // 4. Zwykły Admin opuszcza grupę -> brak PatchAsync na całym obiekcie group (uniknięcie 403), tylko usunięcie własnego AdminMap/$uid
            var groupWhenAdminLeaves = new FirebaseGroup
            {
                OwnerId = "100001",
                Starostas = new List<string> { "100001" },
                Admins = new List<string> { "100001", "100003" }
            };
            groupWhenAdminLeaves.SyncRoleMapsFromLists();

            var plan4 = groupWhenAdminLeaves.ApplyMemberDeparture("100003");
            Assert.False(plan4.ShouldDeleteEntireGroup);
            Assert.False(plan4.CanPatchGroupAsStarosta);
            Assert.True(plan4.ShouldDeleteOwnAdminMapEntry);
            Assert.Equal("100001", groupWhenAdminLeaves.OwnerId);
        }

        [Fact]
        public void FirebaseGroup_ResolveSessionGroupAndRole_BlocksUnverifiedRoleElevation_AndClearsNonexistentGroupOnline()
        {
            var forgedMembership = new UserMembership
            {
                GroupCode = "GRP123",
                Role = "Starosta"
            };

            var cloudGroup = new FirebaseGroup
            {
                OwnerId = "999999",
                StarostaMap = new Dictionary<string, bool> { ["999999"] = true },
                AdminMap = new Dictionary<string, bool> { ["888888"] = true }
            };

            // 1. Sfałszowane users/{uid}/membership/Role = "Starosta" zostaje zdegradowane do Student na podstawie FirebaseGroup
            var verifiedStudent = FirebaseGroup.ResolveSessionGroupAndRole(
                uid: "320606",
                membership: forgedMembership,
                resolvedGroupCode: "GRP123",
                rawGroupFromCloud: cloudGroup,
                groupFetchSucceededOnline: true);

            Assert.Equal("GRP123", verifiedStudent.EffectiveGroupCode);
            Assert.Equal(UserRole.Student, verifiedStudent.VerifiedRole);
            Assert.False(verifiedStudent.ShouldClearCloudMembership);
            Assert.True(verifiedStudent.ShouldUpdateCloudMembership);

            // 2. Błąd sieci / offline (rawGroupFromCloud == null, groupFetchSucceededOnline == false):
            // zachowaj kod grupy dla cache'u, ale NIE podnoś roli powyżej Student
            var offlineResolution = FirebaseGroup.ResolveSessionGroupAndRole(
                uid: "320606",
                membership: forgedMembership,
                resolvedGroupCode: "GRP123",
                rawGroupFromCloud: null,
                groupFetchSucceededOnline: false);

            Assert.Equal("GRP123", offlineResolution.EffectiveGroupCode);
            Assert.Equal(UserRole.Student, offlineResolution.VerifiedRole);
            Assert.False(offlineResolution.ShouldClearCloudMembership);

            // 3. Stan online bez błędu sieciowego i grupa nie istnieje (rawGroupFromCloud == null, groupFetchSucceededOnline == true):
            // wyczyść nieistniejący GroupCode (MED-04)
            var deletedGroupResolution = FirebaseGroup.ResolveSessionGroupAndRole(
                uid: "320606",
                membership: forgedMembership,
                resolvedGroupCode: "GRP123",
                rawGroupFromCloud: null,
                groupFetchSucceededOnline: true);

            Assert.Equal(string.Empty, deletedGroupResolution.EffectiveGroupCode);
            Assert.Equal(UserRole.Student, deletedGroupResolution.VerifiedRole);
            Assert.True(deletedGroupResolution.ShouldClearCloudMembership);

            // 4. Potwierdzony Admin w AdminMap otrzymuje rolę Admin
            var verifiedAdmin = FirebaseGroup.ResolveSessionGroupAndRole(
                uid: "888888",
                membership: new UserMembership { GroupCode = "GRP123", Role = "Student" },
                resolvedGroupCode: "GRP123",
                rawGroupFromCloud: cloudGroup,
                groupFetchSucceededOnline: true);

            Assert.Equal(UserRole.Admin, verifiedAdmin.VerifiedRole);
            Assert.True(verifiedAdmin.ShouldUpdateCloudMembership);
        }

        [Fact]
        public void SourceGuardrails_GroupMigration_ResolveGroupCode_And_TrashPermissionChecks()
        {
            var repoRoot = FindRepoRoot();

            var fbGroups = File.ReadAllText(Path.Combine(repoRoot, "Portal Studenta/Services/Firebase/FirebaseService.Groups.cs"));
            foreach (var migratedNode in new[] { "\"shared_notes\"", "\"shared_note_attachments\"", "\"shared_notes_meta\"", "\"deleted_notes\"" })
            {
                Assert.Contains(migratedNode, fbGroups);
            }

            var fbNotes = File.ReadAllText(Path.Combine(repoRoot, "Portal Studenta/Services/Firebase/FirebaseService.Notes.cs"));
            var resolveCountInNotes = fbNotes.Split("ResolveGroupCodeAsync", StringSplitOptions.None).Length - 1;
            Assert.Equal(7, resolveCountInNotes);

            var fbPolls = File.ReadAllText(Path.Combine(repoRoot, "Portal Studenta/Services/Firebase/FirebaseService.AnnouncementsAndPolls.cs"));
            var resolveCountInAnnouncementsAndPolls = fbPolls.Split("ResolveGroupCodeAsync", StringSplitOptions.None).Length - 1;
            Assert.Equal(8, resolveCountInAnnouncementsAndPolls); // 3 metody ogłoszeń + 5 metod ankiet

            var fbAccount = File.ReadAllText(Path.Combine(repoRoot, "Portal Studenta/Services/Firebase/FirebaseService.CameraAndAccount.cs"));
            Assert.Contains("ExecuteGroupDepartureInCloudAsync", fbAccount);

            var notesRazorCs = File.ReadAllText(Path.Combine(repoRoot, "Portal Studenta/Components/Pages/Notes.razor.cs"));
            Assert.Contains("if (activeNote == null || !CanModifyNote(activeNote)) return;", notesRazorCs);
            Assert.Contains("PropagatePermanentDeleteToCloudAsync", notesRazorCs);
            Assert.DoesNotContain("n.Content.Contains(", notesRazorCs);
            Assert.Contains("NoteHtmlSanitizer.StripHtml(n.Content).Contains(", notesRazorCs);

            var notesEditorJs = File.ReadAllText(Path.Combine(repoRoot, "Portal Studenta/wwwroot/notes-editor.js"));
            Assert.Contains("detach: function () {\n        this.stopWebcamPreview();", notesEditorJs.Replace("\r\n", "\n"));

            var usosSyncCs = File.ReadAllText(Path.Combine(repoRoot, "Portal Studenta/Services/Schedule/ScheduleService.UsosSync.cs"));
            Assert.Contains("SemaphoreSlim(5, 5)", usosSyncCs);
            Assert.Contains(".Chunk(50)", usosSyncCs);

            var attachmentsCs = File.ReadAllText(Path.Combine(repoRoot, "Portal Studenta/Services/Notes/NoteService.Attachments.cs"));
            Assert.Contains("OperatingSystem.IsMacCatalyst()", attachmentsCs);
        }

        [Fact]
        public async Task AddAttachmentAsync_AlreadyOptimized_EnforcesMagicBytes_AndResolvesSafeExtensionFromMime()
        {
            Assert.Equal(".png", NoteService.ResolveSafeExtension(null, "image/png"));
            Assert.Equal(".webp", NoteService.ResolveSafeExtension(null, "image/webp"));
            Assert.Equal(".jpg", NoteService.ResolveSafeExtension(null, "image/jpeg"));
            Assert.Null(NoteService.ResolveSafeExtension(null, "text/html"));

            using var service = new NoteService();
            await service.ClearLocalSessionDataAsync();

            var note = new Note { Id = Guid.NewGuid(), Title = "Test sygnatury obrazu", SharingMode = NoteSharingMode.LocalOnly };
            await service.SaveNoteAsync(note);

            // Fałszywy obraz (HTML/JS podany z alreadyOptimized: true) musi zostać odrzucony
            var fakeBytes = Encoding.UTF8.GetBytes("<script>alert(1)</script>");
            using var fakeStream = new MemoryStream(fakeBytes);
            var rejected = await service.AddAttachmentAsync(note.Id, fakeStream, "tablica.png", "image/png", alreadyOptimized: true);
            Assert.Null(rejected);

            // Prawidłowy nagłówek PNG z alreadyOptimized: true zostaje przyjęty
            var validPngHeader = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
            using var validStream = new MemoryStream(validPngHeader);
            var accepted = await service.AddAttachmentAsync(note.Id, validStream, "tablica.png", "image/png", alreadyOptimized: true);
            Assert.NotNull(accepted);
            Assert.EndsWith(".png", accepted!.LocalPath, StringComparison.OrdinalIgnoreCase);

            await service.ClearLocalSessionDataAsync();
        }

        [Fact]
        public async Task UploadNoteAttachmentsToCloudAsync_SkipsOversizedFilesBeforeRead_AndRemembersSkippedKey()
        {
            using var service = new NoteService();
            await service.ClearLocalSessionDataAsync();

            var logs = new List<string>();
            service.DiagnosticLogger = logs.Add;

            var note = new Note
            {
                Id = Guid.NewGuid(),
                Title = "Duży PDF",
                SharingMode = NoteSharingMode.BetweenDevices
            };
            await service.SaveNoteAsync(note);

            // Plik > 4 MB (4 MB + 128 B)
            var oversizedBytes = new byte[(int)NoteService.MaxCloudAttachmentBytes + 128];
            oversizedBytes[0] = (byte)'%';
            oversizedBytes[1] = (byte)'P';
            oversizedBytes[2] = (byte)'D';
            oversizedBytes[3] = (byte)'F';

            using var pdfStream = new MemoryStream(oversizedBytes);
            var att = await service.AddAttachmentAsync(note.Id, pdfStream, "duzy_skrypt.pdf", "application/pdf");
            Assert.NotNull(att);

            var fakeSync = new RecordingFirebaseNoteSync();
            var freshNote = Assert.Single(service.GetAllNotes(), n => n.Id == note.Id);

            await service.UploadNoteAttachmentsToCloudAsync(fakeSync, "320606", "GRP123", freshNote);
            Assert.True(service.IsAttachmentMarkedOversized(note.Id, att!.Id));
            Assert.Single(logs);
            Assert.Equal(0, fakeSync.UploadUserAttachmentCalls);

            // Kolejne wywołanie w pętli synchronizacji od razu pomija zapamiętany załącznik > 4 MB bez ponownego logowania
            await service.UploadNoteAttachmentsToCloudAsync(fakeSync, "320606", "GRP123", freshNote);
            Assert.Single(logs);
            Assert.Equal(0, fakeSync.UploadUserAttachmentCalls);

            await service.ClearLocalSessionDataAsync();
        }

        private sealed class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _handler;
            public StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) => _handler = handler;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => _handler(request);
        }

        [Fact]
        public async Task FirebaseAuthService_GetValidIdTokenAsync_UsesActiveUniversityCodeFromProvider()
        {
            string? capturedWorkerPayload = null;
            using var handler = new StubHttpMessageHandler(async req =>
            {
                var url = req.RequestUri!.ToString();
                if (url.EndsWith("/firebase/token", StringComparison.Ordinal))
                {
                    capturedWorkerPayload = await req.Content!.ReadAsStringAsync();
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"customToken\":\"header.eyJ1aWQiOiIzMjA2MDYifQ.sig\",\"uid\":\"320606\"}", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"idToken\":\"id.eyJ1aWQiOiIzMjA2MDYifQ.sig\",\"expiresIn\":\"3600\"}", Encoding.UTF8, "application/json")
                };
            });

            using var httpClient = new HttpClient(handler);
            using var authService = new FirebaseAuthService(
                httpClient,
                usosTokenProvider: () => Task.FromResult<(string?, string?)>(("tok_1", "sec_1")),
                proxyBaseUrlProvider: () => "https://proxy.uniavio.test",
                firebaseWebApiKeyProvider: () => "AIzaTestKey",
                universityCodeProvider: () => "PW");

            var idToken = await authService.GetValidIdTokenAsync();

            Assert.NotNull(idToken);
            Assert.NotNull(capturedWorkerPayload);
            using var payloadDoc = JsonDocument.Parse(capturedWorkerPayload!);
            Assert.Equal("pw", payloadDoc.RootElement.GetProperty("uni").GetString());
        }
    }
}
