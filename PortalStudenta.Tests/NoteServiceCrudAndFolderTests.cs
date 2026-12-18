using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Firebase.Database;
using Portal_Studenta.Models;
using Portal_Studenta.Services;
using Xunit;

namespace PortalStudenta.Tests
{
    [Collection("NoteStorage")]
    public class NoteServiceCrudAndFolderTests
    {
        [Fact]
        public void AddNote_AddsNoteSuccessfully()
        {
            var service = new NoteService();
            var note = new Note
            {
                Subject = "Informatyka",
                LessonType = "Wykład",
                Title = "Wprowadzenie",
                Content = "Pierwszy wykład z algorytmów.",
                LessonDate = new DateTime(2025, 10, 1)
            };

            service.AddNote(note);

            var all = service.GetAllNotes();
            Assert.Single(all);
            Assert.Equal("Informatyka", all[0].Subject);
            Assert.Equal("Pierwszy wykład z algorytmów.", all[0].Content);
        }

        [Fact]
        public void AddNote_Throws_WhenNoteIsNull()
        {
            var service = new NoteService();
            Assert.Throws<ArgumentNullException>(() => service.AddNote(null!));
        }

        [Fact]
        public void GetNotesForLesson_Throws_WhenSubjectOrTypeIsInvalid()
        {
            var service = new NoteService();
            Assert.Throws<ArgumentException>(() => service.GetNotesForLesson("", "Wykład", DateTime.Today));
            Assert.Throws<ArgumentException>(() => service.GetNotesForLesson("   ", "Wykład", DateTime.Today));
            Assert.Throws<ArgumentException>(() => service.GetNotesForLesson("Matematyka", "", DateTime.Today));
            Assert.Throws<ArgumentException>(() => service.GetNotesForLesson("Matematyka", "   ", DateTime.Today));
        }

        [Fact]
        public void GetNotesForLesson_FiltersCorrectly_BySubjectTypeAndDate()
        {
            var service = new NoteService();
            var targetDate = new DateTime(2025, 10, 15, 10, 0, 0);

            // Pasująca notatka 1
            service.AddNote(new Note
            {
                Subject = "Fizyka",
                LessonType = "Laboratorium",
                Title = "Lab 1",
                LessonDate = new DateTime(2025, 10, 15, 8, 15, 0), // Ta sama data, inna godzina
                CreatedAt = DateTime.UtcNow.AddMinutes(-10)
            });

            // Pasująca notatka 2 (nowsza)
            service.AddNote(new Note
            {
                Subject = "Fizyka",
                LessonType = "Laboratorium",
                Title = "Lab 1 Notatki końcowe",
                LessonDate = new DateTime(2025, 10, 15, 14, 30, 0),
                CreatedAt = DateTime.UtcNow
            });

            // Inny przedmiot
            service.AddNote(new Note
            {
                Subject = "Matematyka",
                LessonType = "Laboratorium",
                LessonDate = new DateTime(2025, 10, 15, 10, 0, 0)
            });

            // Inny typ
            service.AddNote(new Note
            {
                Subject = "Fizyka",
                LessonType = "Wykład",
                LessonDate = new DateTime(2025, 10, 15, 10, 0, 0)
            });

            // Inny dzień
            service.AddNote(new Note
            {
                Subject = "Fizyka",
                LessonType = "Laboratorium",
                LessonDate = new DateTime(2025, 10, 16, 10, 0, 0)
            });

            var result = service.GetNotesForLesson("Fizyka", "Laboratorium", targetDate);

            Assert.Equal(2, result.Count);
            // Sprawdzenie sortowania malejąco po CreatedAt
            Assert.Equal("Lab 1 Notatki końcowe", result[0].Title);
            Assert.Equal("Lab 1", result[1].Title);
        }

        [Fact]
        public void DeleteNote_RemovesExistingNote_AndIgnoresNonExistent()
        {
            var service = new NoteService();
            var id1 = Guid.NewGuid();
            var id2 = Guid.NewGuid();

            service.AddNote(new Note { Id = id1, Subject = "S1", LessonType = "T1" });
            service.AddNote(new Note { Id = id2, Subject = "S2", LessonType = "T2" });

            Assert.Equal(2, service.GetAllNotes().Count);

            // Usunięcie istniejącej
            service.DeleteNote(id1);
            Assert.Single(service.GetAllNotes());
            Assert.Equal(id2, service.GetAllNotes()[0].Id);

            // Usunięcie nieistniejącej (brak błędu)
            service.DeleteNote(Guid.NewGuid());
            Assert.Single(service.GetAllNotes());
        }

        [Fact]
        public void GetAllNotes_ReturnsCopy_DoesNotMutateInternalListDirectly()
        {
            var service = new NoteService();
            service.AddNote(new Note { Subject = "S1", LessonType = "T1" });

            var list = service.GetAllNotes();
            list.Clear(); // czyszczenie zwróconej listy

            // Wewnętrzna lista w serwisie nadal ma 1 notatkę
            Assert.Single(service.GetAllNotes());
        }

        [Fact]
        public void FolderGrouping_CalculatesAccurateCounts()
        {
            var service = new NoteService();
            service.AddNote(new Note { Subject = "Programowanie", LessonType = "Lab" });
            service.AddNote(new Note { Subject = "Programowanie", LessonType = "Lab" });
            service.AddNote(new Note { Subject = "Programowanie", LessonType = "Wykład" });
            service.AddNote(new Note { Subject = "Bazy Danych", LessonType = "Projekt" });

            var all = service.GetAllNotes();
            var progLabCount = all.Count(n => n.Subject == "Programowanie" && n.LessonType == "Lab");
            var progWykCount = all.Count(n => n.Subject == "Programowanie" && n.LessonType == "Wykład");
            var bdCount = all.Count(n => n.Subject == "Bazy Danych");

            Assert.Equal(2, progLabCount);
            Assert.Equal(1, progWykCount);
            Assert.Equal(1, bdCount);
        }

        [Fact]
        public async Task UploadImageToCloudAsync_Throws_OnNullOrWhitespace()
        {
            var service = new NoteService();
            await Assert.ThrowsAsync<ArgumentException>(() => service.UploadImageToCloudAsync(""));
            await Assert.ThrowsAsync<ArgumentException>(() => service.UploadImageToCloudAsync("   "));
            await Assert.ThrowsAsync<ArgumentException>(() => service.UploadImageToCloudAsync(null!));
        }

        [Fact]
        public async Task UploadImageToCloudAsync_ReturnsBase64String()
        {
            var service = new NoteService();
            string mockBase64 = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

            var result = await service.UploadImageToCloudAsync(mockBase64);
            Assert.Equal(mockBase64, result);
        }

        [Fact]
        public void BuildFolderHierarchy_SingleGroup_DoesNotCreateGroupSubfolders()
        {
            var service = new NoteService();
            var lessons = new List<Lesson>
            {
                new Lesson { Title = "Analiza Matematyczna", Type = "WYK", Group = "ALL" },
                new Lesson { Title = "Analiza Matematyczna", Type = "WYK", Group = "" },
                new Lesson { Title = "Analiza Matematyczna", Type = "CW", Group = "Gr. 1" }
            };

            var hierarchy = service.BuildFolderHierarchy(lessons);
            var subjNode = hierarchy.FirstOrDefault(f => f.Subject == "Analiza Matematyczna");

            Assert.NotNull(subjNode);
            // Wykład i Ćwiczenia mają po 1 grupie -> żadna nie powinna tworzyć podfolderów grup
            var wykNode = subjNode.Children.FirstOrDefault(c => c.LessonType == "WYK");
            Assert.NotNull(wykNode);
            Assert.Empty(wykNode.Children);

            var cwNode = subjNode.Children.FirstOrDefault(c => c.LessonType == "CW");
            Assert.NotNull(cwNode);
            Assert.Empty(cwNode.Children);
        }

        [Fact]
        public void BuildFolderHierarchy_MultipleGroups_CreatesGroupSubfolders()
        {
            var service = new NoteService();
            var lessons = new List<Lesson>
            {
                new Lesson { Title = "Programowanie Obiektowe", Type = "LAB", Group = "Gr. 1" },
                new Lesson { Title = "Programowanie Obiektowe", Type = "LAB", Group = "Gr. 2" },
                new Lesson { Title = "Programowanie Obiektowe", Type = "WYK", Group = "ALL" }
            };

            var hierarchy = service.BuildFolderHierarchy(lessons);
            var subjNode = hierarchy.FirstOrDefault(f => f.Subject == "Programowanie Obiektowe");

            Assert.NotNull(subjNode);
            var labNode = subjNode.Children.FirstOrDefault(c => c.LessonType == "LAB");
            Assert.NotNull(labNode);
            // Dla laboratorium są 2 grupy -> muszą powstać podfoldery grup!
            Assert.Equal(2, labNode.Children.Count);
            Assert.Contains(labNode.Children, c => c.GroupName == "Gr. 1");
            Assert.Contains(labNode.Children, c => c.GroupName == "Gr. 2");

            // Wykład ma tylko 1 grupę -> brak podfolderów
            var wykNode = subjNode.Children.FirstOrDefault(c => c.LessonType == "WYK");
            Assert.NotNull(wykNode);
            Assert.Empty(wykNode.Children);
        }

        [Fact]
        public void BuildFolderHierarchy_CalculatesAccurateNoteCounts()
        {
            var service = new NoteService();
            var noteId = Guid.NewGuid();
            service.AddNote(new Note
            {
                Id = noteId,
                Subject = "Fizyka",
                LessonType = "LAB",
                GroupName = "Gr. 1",
                IsPinned = true,
                Title = "Sprawozdanie"
            });
            service.AddNote(new Note
            {
                Title = "Luźna notatka bez przedmiotu"
            });

            var lessons = new List<Lesson>
            {
                new Lesson { Title = "Fizyka", Type = "LAB", Group = "Gr. 1" },
                new Lesson { Title = "Fizyka", Type = "LAB", Group = "Gr. 2" }
            };

            var hierarchy = service.BuildFolderHierarchy(lessons);

            var allNode = hierarchy.First(f => f.FolderType == NoteFolderType.All);
            Assert.Equal(2, allNode.NoteCount);

            var pinnedNode = hierarchy.First(f => f.FolderType == NoteFolderType.Pinned);
            Assert.Equal(1, pinnedNode.NoteCount);

            var uncategorizedNode = hierarchy.First(f => f.FolderType == NoteFolderType.Uncategorized);
            Assert.Equal(1, uncategorizedNode.NoteCount);

            var fizykaNode = hierarchy.First(f => f.Subject == "Fizyka");
            Assert.Equal(1, fizykaNode.NoteCount);

            var labNode = fizykaNode.Children.First(c => c.LessonType == "LAB");
            Assert.Equal(1, labNode.NoteCount);

            var gr1Node = labNode.Children.First(c => c.GroupName == "Gr. 1");
            Assert.Equal(1, gr1Node.NoteCount);

            var gr2Node = labNode.Children.First(c => c.GroupName == "Gr. 2");
            Assert.Equal(0, gr2Node.NoteCount);
        }

        [Fact]
        public async Task TogglePinAsync_TogglesPinStateCorrectly()
        {
            var service = new NoteService();
            var id = Guid.NewGuid();
            service.AddNote(new Note { Id = id, Title = "Test", IsPinned = false });

            await service.TogglePinAsync(id);
            var n = service.GetAllNotes().First(x => x.Id == id);
            Assert.True(n.IsPinned);

            await service.TogglePinAsync(id);
            n = service.GetAllNotes().First(x => x.Id == id);
            Assert.False(n.IsPinned);
        }

        [Fact]
        public void Attachments_SerializesAndDeserializesJsonCorrectly()
        {
            var note = new Note();
            note.Attachments = new List<NoteAttachment>
            {
                new NoteAttachment { FileName = "tablica.jpg", ContentType = "image/jpeg", SizeBytes = 1024 }
            };

            Assert.Contains("tablica.jpg", note.AttachmentsJson);

            // Symulacja odczytu z bazy z JSON-a
            var noteFromDb = new Note
            {
                AttachmentsJson = note.AttachmentsJson
            };

            Assert.Single(noteFromDb.Attachments);
            Assert.Equal("tablica.jpg", noteFromDb.Attachments[0].FileName);
            Assert.Equal("image/jpeg", noteFromDb.Attachments[0].ContentType);
        }

        [Fact]
        public void WhiteboardImageOptimizer_FormatsBytesAccurately()
        {
            Assert.Equal("500 B", WhiteboardImageOptimizer.FormatBytes(500));
            Assert.Equal("850,0 KB", WhiteboardImageOptimizer.FormatBytes(850 * 1024).Replace(".", ","));
            Assert.Equal("1,50 MB", WhiteboardImageOptimizer.FormatBytes((long)(1.5 * 1024 * 1024)).Replace(".", ","));
        }

        [Fact]
        public async Task NoteService_AddAndDeleteAttachment_UpdatesNoteState()
        {
            var service = new NoteService();
            var note = new Note { Title = "Notatka z tablicą", Subject = "Matematyka", LessonType = "Wykład" };
            service.AddNote(note);

            var validJpegHeader = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46 };
            using var stream = new MemoryStream(validJpegHeader);

            var attachment = await service.AddAttachmentAsync(note.Id, stream, "wzory_calkowe.jpg", "image/jpeg");
            Assert.NotNull(attachment);
            Assert.Equal("wzory_calkowe.jpg", attachment.FileName);
            Assert.True(File.Exists(attachment.LocalPath));

            // Notatka powinna mieć teraz 1 załącznik
            var updatedNote = service.GetAllNotes().First(n => n.Id == note.Id);
            Assert.Single(updatedNote.Attachments);

            // Usunięcie załącznika
            var deleteResult = await service.DeleteAttachmentAsync(note.Id, attachment.Id);
            Assert.True(deleteResult);
            Assert.False(File.Exists(attachment.LocalPath));

            var finalNote = service.GetAllNotes().First(n => n.Id == note.Id);
            Assert.Empty(finalNote.Attachments);
        }

        [Fact]
        public void StripHeavyDataUris_StripsBase64FromAttachmentImage()
        {
            var rawHtml = @"<p>Tekst przed</p><p><img data-attachment-id=""att_123"" src=""data:image/jpeg;base64,AAAA1234567890"" class=""note-inline-image"" alt=""Zdjęcie"" /></p><p>Tekst po</p>";
            var result = NoteService.StripHeavyDataUris(rawHtml);

            Assert.DoesNotContain("data:image/jpeg;base64", result);
            Assert.Contains(@"data-attachment-id=""att_123""", result);
            Assert.Contains(@"class=""note-inline-image""", result);
        }

        [Fact]
        public void StripHeavyDataUris_StripsBase64WhenSrcPrecedesAttachmentId()
        {
            var rawHtml = @"<p><img src=""data:image/png;base64,BBBB987654321"" data-attachment-id=""att_456"" class=""note-inline-image"" /></p>";
            var result = NoteService.StripHeavyDataUris(rawHtml);

            Assert.DoesNotContain("data:image/png;base64", result);
            Assert.Contains(@"data-attachment-id=""att_456""", result);
        }

        [Fact]
        public void StripHeavyDataUris_PreservesNormalHtmlAndRegularImages()
        {
            var normalHtml = @"<p>Zwykły tekst <img src=""https://example.com/photo.jpg"" /> oraz <b>pogrubienie</b></p>";
            var result = NoteService.StripHeavyDataUris(normalHtml);

            Assert.Equal(normalHtml, result);
        }

        [Fact]
        public async Task SaveNoteAsync_StripsHeavyDataUris_WhenPersistingNote()
        {
            var service = new NoteService();
            var note = new Note
            {
                Title = "Test ciężkiej grafiki",
                Content = @"<p>Treść</p><img data-attachment-id=""xyz999"" src=""data:image/jpeg;base64,VERY_HEAVY_BASE64_DATA"" class=""note-inline-image"" />"
            };

            await service.SaveNoteAsync(note);

            var saved = service.GetAllNotes().First(n => n.Id == note.Id);
            Assert.DoesNotContain("VERY_HEAVY_BASE64_DATA", saved.Content);
            Assert.Contains(@"data-attachment-id=""xyz999""", saved.Content);
        }

        [Fact]
        public void SharingMode_DefaultsToBetweenDevices_AndMapsToIsSharedWithGroup()
        {
            var note = new Note();
            Assert.Equal(NoteSharingMode.BetweenDevices, note.SharingMode);
            Assert.False(note.IsSharedWithGroup);

            note.SharingMode = NoteSharingMode.SharedWithAll;
            Assert.True(note.IsSharedWithGroup);

            note.IsSharedWithGroup = false;
            Assert.Equal(NoteSharingMode.BetweenDevices, note.SharingMode);

            note.SharingMode = NoteSharingMode.LocalOnly;
            Assert.False(note.IsSharedWithGroup);

            note.IsSharedWithGroup = true;
            Assert.Equal(NoteSharingMode.SharedWithAll, note.SharingMode);
        }

        [Fact]
        public void BuildFolderHierarchy_IncludesLocalOnlyAndBetweenDevicesCounts()
        {
            var service = new NoteService();
            service.AddNote(new Note { Title = "N1", SharingMode = NoteSharingMode.LocalOnly });
            service.AddNote(new Note { Title = "N2", SharingMode = NoteSharingMode.BetweenDevices });
            service.AddNote(new Note { Title = "N3", SharingMode = NoteSharingMode.BetweenDevices });
            service.AddNote(new Note { Title = "N4", SharingMode = NoteSharingMode.SharedWithAll });

            var hierarchy = service.BuildFolderHierarchy(null);

            var localNode = hierarchy.FirstOrDefault(f => f.FolderType == NoteFolderType.LocalOnly);
            Assert.NotNull(localNode);
            Assert.Equal(1, localNode.NoteCount);

            var devicesNode = hierarchy.FirstOrDefault(f => f.FolderType == NoteFolderType.BetweenDevices);
            Assert.NotNull(devicesNode);
            Assert.Equal(2, devicesNode.NoteCount);

            var sharedNode = hierarchy.FirstOrDefault(f => f.FolderType == NoteFolderType.Shared);
            Assert.NotNull(sharedNode);
            Assert.Equal(1, sharedNode.NoteCount);
        }

        [Fact]
        public async Task SyncWithCloudAsync_MergesUserAndGroupCloudNotes_Correctly()
        {
            var service = new NoteService();
            var cloudNoteId = Guid.NewGuid();
            var groupNoteId = Guid.NewGuid();

            var mockSync = new MockFirebaseNoteSync();
            mockSync.UserNotes.Add(new Note
            {
                Id = cloudNoteId,
                Title = "Z drugiego urządzenia",
                Content = "Treść z telefonu",
                SharingMode = NoteSharingMode.BetweenDevices,
                UpdatedAt = DateTime.Now
            });

            mockSync.GroupNotes.Add(new Note
            {
                Id = groupNoteId,
                Title = "Wspólna notatka grupy",
                Content = "Wykład 1",
                SharingMode = NoteSharingMode.SharedWithAll,
                UpdatedAt = DateTime.Now
            });

            await service.SyncWithCloudAsync(mockSync, "12345", "GR_1");

            var all = service.GetAllNotes();
            Assert.Contains(all, n => n.Id == cloudNoteId && n.Title == "Z drugiego urządzenia");
            Assert.Contains(all, n => n.Id == groupNoteId && n.Title == "Wspólna notatka grupy");
        }

        [Fact]
        public async Task SyncWithCloudAsync_DoesNotResurrectDeletedNotes_AndRemovesThemLocally()
        {
            var service = new NoteService();
            var deletedNoteId = Guid.NewGuid();
            var localNote = new Note
            {
                Id = deletedNoteId,
                Title = "Notatka usunięta na telefonie",
                Content = "Powinna zniknąć z PC",
                SharingMode = NoteSharingMode.BetweenDevices,
                UpdatedAt = DateTime.Now.AddMinutes(-5)
            };
            service.AddNote(localNote);

            var mockSync = new MockFirebaseNoteSync();
            // Telefon skasował notatkę i zapisał tombstone w chmurze
            mockSync.CloudDeletedNotes.Add(deletedNoteId);

            await service.SyncWithCloudAsync(mockSync, "12345", "GR_1");

            var all = service.GetAllNotes();
            // Notatka powinna zostać usunięta lokalnie na PC
            Assert.DoesNotContain(all, n => n.Id == deletedNoteId);
            // PC NIE może ponownie wysłać skasowanej notatki do chmury (brak zmartwychwstania)
            Assert.DoesNotContain(mockSync.SyncedNotes, n => n.Id == deletedNoteId);
        }

        [Fact]
        public async Task SyncWithCloudAsync_WhenDeletedLocally_DoesNotReAddFromCloud_AndDeletesFromCloud()
        {
            var service = new NoteService();
            var noteId = Guid.NewGuid();
            var note = new Note
            {
                Id = noteId,
                Title = "Notatka do skasowania lokalnie",
                SharingMode = NoteSharingMode.BetweenDevices
            };
            service.AddNote(note);
            service.DeleteNote(noteId);

            var mockSync = new MockFirebaseNoteSync();
            // Chmura jeszcze ma starą wersję notatki
            mockSync.UserNotes.Add(note);

            await service.SyncWithCloudAsync(mockSync, "12345", "GR_1");

            var all = service.GetAllNotes();
            Assert.DoesNotContain(all, n => n.Id == noteId);
            // Powinno wywołać DeleteNoteFromCloudAsync dla wiszącej notatki
            Assert.Contains(mockSync.DeletedNotes, id => id == noteId);
        }

        [Fact]
        public async Task SyncWithCloudAsync_DoesNotOverwriteCloudNoteUpdatedAtWithLocalTime()
        {
            using var service = new NoteService();
            var updatedNoteId = Guid.NewGuid();
            var newCloudNoteId = Guid.NewGuid();
            var groupNoteId = Guid.NewGuid();

            try
            {
                var olderLocalTime = new DateTime(2026, 5, 10, 10, 0, 0, DateTimeKind.Utc);
                var expectedUserCloudTime = new DateTime(2026, 5, 10, 12, 30, 0, DateTimeKind.Utc);
                var expectedNewCloudTime = new DateTime(2026, 5, 10, 12, 32, 0, DateTimeKind.Utc);
                var expectedGroupCloudTime = new DateTime(2026, 5, 10, 12, 35, 0, DateTimeKind.Utc);

                service.AddNote(new Note
                {
                    Id = updatedNoteId,
                    Title = "Starsza lokalna",
                    Content = "Stara treść",
                    SharingMode = NoteSharingMode.BetweenDevices,
                    UpdatedAt = olderLocalTime
                });

                var mockSync = new MockFirebaseNoteSync();
                mockSync.UserNotes.Add(new Note
                {
                    Id = updatedNoteId,
                    Title = "Nowsza z chmury",
                    Content = "Treść z chmury",
                    SharingMode = NoteSharingMode.BetweenDevices,
                    UpdatedAt = expectedUserCloudTime
                });
                mockSync.UserNotes.Add(new Note
                {
                    Id = newCloudNoteId,
                    Title = "Nowa z drugiego urządzenia",
                    Content = "Treść z telefonu",
                    SharingMode = NoteSharingMode.BetweenDevices,
                    UpdatedAt = expectedNewCloudTime
                });
                mockSync.GroupNotes.Add(new Note
                {
                    Id = groupNoteId,
                    Title = "Nowa z grupy",
                    Content = "Wspólna treść",
                    SharingMode = NoteSharingMode.SharedWithAll,
                    UpdatedAt = expectedGroupCloudTime
                });

                await service.SyncWithCloudAsync(mockSync, "12345", "GR_1", forceFullSync: true);

                var all = service.GetAllNotes();
                var mergedUpdated = all.First(n => n.Id == updatedNoteId);
                var mergedNewUser = all.First(n => n.Id == newCloudNoteId);
                var mergedGroup = all.First(n => n.Id == groupNoteId);

                Assert.Equal(expectedUserCloudTime, mergedUpdated.UpdatedAt);
                Assert.Equal(expectedNewCloudTime, mergedNewUser.UpdatedAt);
                Assert.Equal(expectedGroupCloudTime, mergedGroup.UpdatedAt);

                // Druga synchronizacja nie może ponownie wysyłać świeżo pobranych notatek użytkownika z powrotem do chmury
                mockSync.SyncedNotes.Clear();
                await service.SyncWithCloudAsync(mockSync, "12345", "GR_1", forceFullSync: true);

                Assert.DoesNotContain(mockSync.SyncedNotes, n => n.Id == updatedNoteId);
                Assert.DoesNotContain(mockSync.SyncedNotes, n => n.Id == newCloudNoteId);
            }
            finally
            {
                await service.DeleteNoteAsync(updatedNoteId);
                await service.DeleteNoteAsync(newCloudNoteId);
                await service.DeleteNoteAsync(groupNoteId);
            }
        }

        [Fact]
        public async Task SyncWithCloudAsync_ComparesLocalAndUtcTimestampsCorrectly_DoesNotRevertNewerLocalEdit()
        {
            using var service = new NoteService();
            var utcLocalVsLocalCloudId = Guid.NewGuid();
            var localNewerVsUtcCloudId = Guid.NewGuid();
            var groupLocalNewerId = Guid.NewGuid();

            try
            {
                var baseUtc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
                var olderLocalKind = baseUtc.AddMinutes(-5).ToLocalTime();
                var newerLocalKind = baseUtc.ToLocalTime();
                var olderUtcKind = baseUtc.AddMinutes(-5);

                service.AddNote(new Note
                {
                    Id = utcLocalVsLocalCloudId,
                    Title = "Świeży tytuł lokalny (UTC)",
                    Content = "Świeża treść lokalna (UTC)",
                    SharingMode = NoteSharingMode.BetweenDevices,
                    UpdatedAt = baseUtc
                });

                service.AddNote(new Note
                {
                    Id = localNewerVsUtcCloudId,
                    Title = "Świeży tytuł lokalny (Local)",
                    Content = "Świeża treść lokalna (Local)",
                    SharingMode = NoteSharingMode.BetweenDevices,
                    UpdatedAt = newerLocalKind
                });

                service.AddNote(new Note
                {
                    Id = groupLocalNewerId,
                    Title = "Świeża notatka grupowa (UTC)",
                    Content = "Nie cofaj grupy",
                    SharingMode = NoteSharingMode.SharedWithAll,
                    UpdatedAt = baseUtc
                });

                var mockSync = new MockFirebaseNoteSync();
                mockSync.UserNotes.Add(new Note
                {
                    Id = utcLocalVsLocalCloudId,
                    Title = "Stary tytuł z chmury",
                    Content = "Stara treść z chmury",
                    SharingMode = NoteSharingMode.BetweenDevices,
                    UpdatedAt = olderLocalKind
                });
                mockSync.UserNotes.Add(new Note
                {
                    Id = localNewerVsUtcCloudId,
                    Title = "Stary tytuł z chmury UTC",
                    Content = "Stara treść z chmury UTC",
                    SharingMode = NoteSharingMode.BetweenDevices,
                    UpdatedAt = olderUtcKind
                });
                mockSync.GroupNotes.Add(new Note
                {
                    Id = groupLocalNewerId,
                    Title = "Stara wersja grupowa",
                    Content = "Stara treść grupowa",
                    SharingMode = NoteSharingMode.SharedWithAll,
                    UpdatedAt = olderLocalKind
                });

                await service.SyncWithCloudAsync(mockSync, "12345", "GR_1", forceFullSync: true);

                var all = service.GetAllNotes();
                var firstNote = all.First(n => n.Id == utcLocalVsLocalCloudId);
                var secondNote = all.First(n => n.Id == localNewerVsUtcCloudId);
                var groupNote = all.First(n => n.Id == groupLocalNewerId);

                Assert.Equal("Świeży tytuł lokalny (UTC)", firstNote.Title);
                Assert.Equal("Świeża treść lokalna (UTC)", firstNote.Content);

                Assert.Equal("Świeży tytuł lokalny (Local)", secondNote.Title);
                Assert.Equal("Świeża treść lokalna (Local)", secondNote.Content);

                Assert.Equal("Świeża notatka grupowa (UTC)", groupNote.Title);
                Assert.Equal("Nie cofaj grupy", groupNote.Content);

                Assert.Contains(mockSync.SyncedNotes, n => n.Id == utcLocalVsLocalCloudId && n.Title == "Świeży tytuł lokalny (UTC)");
                Assert.Contains(mockSync.SyncedNotes, n => n.Id == localNewerVsUtcCloudId && n.Title == "Świeży tytuł lokalny (Local)");
            }
            finally
            {
                await service.DeleteNoteAsync(utcLocalVsLocalCloudId);
                await service.DeleteNoteAsync(localNewerVsUtcCloudId);
                await service.DeleteNoteAsync(groupLocalNewerId);
            }
        }

        [Fact]
        public async Task ChangeNoteSharingModeAsync_TransitionsAcrossAllScopes_UpdatesUtcAndCleansOldCloudPath()
        {
            using var service = new NoteService();
            await service.ClearLocalSessionDataAsync();
            try
            {
                var sync = new MockFirebaseNoteSync();
                var note = new Note
                {
                    Title = "Notatka testowa",
                    Content = "<p>Treść</p>",
                    SharingMode = NoteSharingMode.LocalOnly,
                    UpdatedAt = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Local)
                };
                service.AddNote(note);

                // 1. LocalOnly -> BetweenDevices
                await service.ChangeNoteSharingModeAsync(note, NoteSharingMode.BetweenDevices, sync, "12345", "GR_1");
                Assert.Equal(NoteSharingMode.BetweenDevices, note.SharingMode);
                Assert.Equal(DateTimeKind.Utc, note.UpdatedAt.Kind);
                Assert.Single(sync.UserNotes, n => n.Id == note.Id);
                Assert.Empty(sync.GroupNotes);

                // 2. BetweenDevices -> SharedWithAll
                await service.ChangeNoteSharingModeAsync(note, NoteSharingMode.SharedWithAll, sync, "12345", "GR_1");
                Assert.Equal(NoteSharingMode.SharedWithAll, note.SharingMode);
                Assert.Equal("GR_1", note.SharedGroupCode);
                Assert.DoesNotContain(sync.UserNotes, n => n.Id == note.Id);
                Assert.Contains(sync.UnsyncedUserNotes, id => id == note.Id);
                Assert.Single(sync.GroupNotes, n => n.Id == note.Id);

                // 3. SharedWithAll -> BetweenDevices
                await service.ChangeNoteSharingModeAsync(note, NoteSharingMode.BetweenDevices, sync, "12345", "GR_1");
                Assert.Equal(NoteSharingMode.BetweenDevices, note.SharingMode);
                Assert.Equal(string.Empty, note.SharedGroupCode);
                Assert.DoesNotContain(sync.GroupNotes, n => n.Id == note.Id);
                Assert.Contains(sync.UnsharedGroupNotes, id => id == note.Id);
                Assert.Single(sync.UserNotes, n => n.Id == note.Id);

                // 4. BetweenDevices -> LocalOnly
                await service.ChangeNoteSharingModeAsync(note, NoteSharingMode.LocalOnly, sync, "12345", "GR_1");
                Assert.Equal(NoteSharingMode.LocalOnly, note.SharingMode);
                Assert.DoesNotContain(sync.UserNotes, n => n.Id == note.Id);
                Assert.DoesNotContain(sync.GroupNotes, n => n.Id == note.Id);

                // 5. LocalOnly -> SharedWithAll -> LocalOnly
                await service.ChangeNoteSharingModeAsync(note, NoteSharingMode.SharedWithAll, sync, "12345", "GR_1");
                Assert.Single(sync.GroupNotes, n => n.Id == note.Id);
                await service.ChangeNoteSharingModeAsync(note, NoteSharingMode.LocalOnly, sync, "12345", "GR_1");
                Assert.DoesNotContain(sync.GroupNotes, n => n.Id == note.Id);
                Assert.DoesNotContain(sync.UserNotes, n => n.Id == note.Id);
            }
            finally
            {
                await service.ClearLocalSessionDataAsync();
            }
        }

        [Fact]
        public async Task ChangeNoteSharingModeAsync_WhenTargetUploadFails_DoesNotDeleteOldCloudPath()
        {
            using var service = new NoteService();
            await service.ClearLocalSessionDataAsync();
            try
            {
                var sync = new MockFirebaseNoteSync();
                var note = new Note
                {
                    Title = "Bezpieczne przełączenie",
                    SharingMode = NoteSharingMode.LocalOnly
                };
                service.AddNote(note);

                await service.ChangeNoteSharingModeAsync(note, NoteSharingMode.BetweenDevices, sync, "12345", "GR_1");
                Assert.Single(sync.UserNotes, n => n.Id == note.Id);

                sync.ThrowOnShareGroup = true;
                await service.ChangeNoteSharingModeAsync(note, NoteSharingMode.SharedWithAll, sync, "12345", "GR_1");

                // Gdy zapis do grupy nie powiódł się, stara kopia prywatna nie może zostać skasowana
                Assert.Single(sync.UserNotes, n => n.Id == note.Id);
                Assert.DoesNotContain(sync.UnsyncedUserNotes, id => id == note.Id);
            }
            finally
            {
                await service.ClearLocalSessionDataAsync();
            }
        }

        [Fact]
        public async Task SyncWithCloudAsync_ReconcilesRemovedNotesAndScopeTransitionsAcrossDevices()
        {
            using var deviceB = new NoteService();
            await deviceB.ClearLocalSessionDataAsync();
            try
            {
                var sharedBackend = new MockFirebaseNoteSync();
                var noteId = Guid.NewGuid();
                var baseTime = new DateTime(2026, 7, 1, 10, 0, 0, DateTimeKind.Utc);

                // Urządzenie A zapisało notatkę w chmurze użytkownika (BetweenDevices)
                sharedBackend.UserNotes.Add(new Note
                {
                    Id = noteId,
                    Title = "Współdzielona między moimi urządzeniami",
                    Content = "<p>Treść</p>",
                    SharingMode = NoteSharingMode.BetweenDevices,
                    UpdatedAt = baseTime
                });
                sharedBackend.UserTicks = 1;

                // Urządzenie B synchronizuje i pobiera notatkę
                await deviceB.SyncWithCloudAsync(sharedBackend, "12345", "GR_1", forceFullSync: true);
                Assert.Contains(deviceB.GetAllNotes(), n => n.Id == noteId && n.SharingMode == NoteSharingMode.BetweenDevices);

                // Urządzenie A przełącza notatkę na SharedWithAll -> przeniesienie do lobby grupy
                sharedBackend.UserNotes.Clear();
                sharedBackend.GroupNotes.Add(new Note
                {
                    Id = noteId,
                    Title = "Współdzielona z grupą",
                    Content = "<p>Treść</p>",
                    SharingMode = NoteSharingMode.SharedWithAll,
                    SharedGroupCode = "GR_1",
                    UpdatedAt = baseTime.AddSeconds(5)
                });
                sharedBackend.UserTicks = 2;
                sharedBackend.GroupTicks = 2;

                await deviceB.SyncWithCloudAsync(sharedBackend, "12345", "GR_1", forceFullSync: true);
                var movedToGroup = deviceB.GetAllNotes().FirstOrDefault(n => n.Id == noteId);
                Assert.NotNull(movedToGroup);
                Assert.Equal(NoteSharingMode.SharedWithAll, movedToGroup!.SharingMode);

                // Urządzenie A przełącza z powrotem na BetweenDevices (usuwając z grupy + tombstone w grupie)
                sharedBackend.GroupNotes.Clear();
                sharedBackend.GroupDeletedNotes.Add(noteId);
                sharedBackend.UserNotes.Add(new Note
                {
                    Id = noteId,
                    Title = "Z powrotem prywatna w chmurze",
                    Content = "<p>Treść</p>",
                    SharingMode = NoteSharingMode.BetweenDevices,
                    UpdatedAt = baseTime.AddSeconds(10)
                });
                sharedBackend.UserTicks = 3;
                sharedBackend.GroupTicks = 3;

                await deviceB.SyncWithCloudAsync(sharedBackend, "12345", "GR_1", forceFullSync: true);
                var movedBackPrivate = deviceB.GetAllNotes().FirstOrDefault(n => n.Id == noteId);
                Assert.NotNull(movedBackPrivate);
                Assert.Equal(NoteSharingMode.BetweenDevices, movedBackPrivate!.SharingMode);

                // Urządzenie A wycofuje notatkę do LocalOnly (znika z chmury bez tombstona)
                sharedBackend.UserNotes.Clear();
                sharedBackend.UserTicks = 4;

                await deviceB.SyncWithCloudAsync(sharedBackend, "12345", "GR_1", forceFullSync: true);
                Assert.DoesNotContain(deviceB.GetAllNotes(), n => n.Id == noteId);

                // Urządzenie A ponownie włącza BetweenDevices -> Urządzenie B musi móc ją odzyskać (brak blokującego tombstona)
                sharedBackend.UserNotes.Add(new Note
                {
                    Id = noteId,
                    Title = "Przywrócona do chmury",
                    Content = "<p>Treść</p>",
                    SharingMode = NoteSharingMode.BetweenDevices,
                    UpdatedAt = baseTime.AddSeconds(20)
                });
                sharedBackend.UserTicks = 5;

                await deviceB.SyncWithCloudAsync(sharedBackend, "12345", "GR_1", forceFullSync: true);
                var restored = deviceB.GetAllNotes().FirstOrDefault(n => n.Id == noteId);
                Assert.NotNull(restored);
                Assert.Equal("Przywrócona do chmury", restored!.Title);
            }
            finally
            {
                await deviceB.ClearLocalSessionDataAsync();
            }
        }

        [Fact]
        public async Task SyncWithCloudAsync_WhenCloudFetchThrows_DoesNotPruneCachedNotes_AndPreservesOfflineCreatedNote()
        {
            using var service = new NoteService();
            await service.ClearLocalSessionDataAsync();
            try
            {
                var sync = new MockFirebaseNoteSync();
                var cachedId = Guid.NewGuid();
                sync.UserNotes.Add(new Note
                {
                    Id = cachedId,
                    Title = "Zsynchronizowana z chmury",
                    SharingMode = NoteSharingMode.BetweenDevices,
                    UpdatedAt = DateTime.UtcNow
                });
                sync.UserTicks = 1;

                await service.SyncWithCloudAsync(sync, "12345", "GR_1", forceFullSync: true);
                Assert.Single(service.GetAllNotes(), n => n.Id == cachedId);

                // Błąd sieci podczas pobierania z chmury nie może skasować lokalnego cache'u
                sync.ThrowOnFetchUser = true;
                sync.UserTicks = 2;
                await service.SyncWithCloudAsync(sync, "12345", "GR_1", forceFullSync: true);
                Assert.Single(service.GetAllNotes(), n => n.Id == cachedId);

                // Notatka utworzona offline (oczekująca na wysłanie) musi zostać wysłana przy kolejnym sync zamiast usunięta
                sync.ThrowOnFetchUser = false;
                var offlineNote = new Note
                {
                    Id = Guid.NewGuid(),
                    Title = "Nowa offline",
                    SharingMode = NoteSharingMode.BetweenDevices,
                    UpdatedAt = DateTime.UtcNow
                };
                service.AddNote(offlineNote);
                await service.SaveNoteAsync(offlineNote);

                await service.SyncWithCloudAsync(sync, "12345", "GR_1", forceFullSync: true);
                Assert.Contains(service.GetAllNotes(), n => n.Id == offlineNote.Id);
                Assert.Contains(sync.UserNotes, n => n.Id == offlineNote.Id);
            }
            finally
            {
                await service.ClearLocalSessionDataAsync();
            }
        }

        [Fact]
        public async Task ChangeNoteSharingModeAsync_SharedWithAllWithoutGroup_BlocksChangeAndDoesNotWriteToLobby()
        {
            using var service = new NoteService();
            await service.ClearLocalSessionDataAsync();
            try
            {
                var sync = new MockFirebaseNoteSync();
                var initialUpdatedAt = new DateTime(2026, 8, 1, 9, 0, 0, DateTimeKind.Utc);
                var note = new Note
                {
                    Title = "Prywatna notatka bez grupy",
                    Content = "<p>Treść</p>",
                    SharingMode = NoteSharingMode.BetweenDevices,
                    SharedGroupCode = "STALE_GR",
                    UpdatedAt = initialUpdatedAt
                };
                service.AddNote(note);
                await sync.SyncNoteToCloudAsync("12345", note);

                bool changedEmpty = await service.ChangeNoteSharingModeAsync(note, NoteSharingMode.SharedWithAll, sync, "12345", "");
                bool changedNull = await service.ChangeNoteSharingModeAsync(note, NoteSharingMode.SharedWithAll, sync, "12345", null);

                Assert.False(changedEmpty);
                Assert.False(changedNull);
                Assert.Equal(NoteSharingMode.BetweenDevices, note.SharingMode);
                Assert.Equal(initialUpdatedAt, note.UpdatedAt);
                Assert.Empty(sync.GroupNotes);
                Assert.Empty(sync.SharedGroupNotes);
                Assert.Empty(sync.UnsyncedUserNotes);
                Assert.Single(sync.UserNotes, n => n.Id == note.Id);
            }
            finally
            {
                await service.ClearLocalSessionDataAsync();
            }
        }

        [Fact]
        public async Task SyncSingleNoteToCloudAsync_SharedWithAllWithoutActiveGroup_DoesNotWriteToStaleLobby()
        {
            using var service = new NoteService();
            await service.ClearLocalSessionDataAsync();
            try
            {
                var sync = new MockFirebaseNoteSync();
                var note = new Note
                {
                    Title = "Stara notatka grupowa po wyjściu z grupy",
                    Content = "<p>Edytowana lokalnie</p>",
                    SharingMode = NoteSharingMode.SharedWithAll,
                    SharedGroupCode = "OLD_GROUP"
                };
                service.AddNote(note);

                await service.SyncSingleNoteToCloudAsync(note, sync, "12345", "");
                await service.SyncSingleNoteToCloudAsync(note, sync, "12345", null);

                Assert.Empty(sync.GroupNotes);
                Assert.Empty(sync.SharedGroupNotes);
                Assert.Empty(sync.UserNotes);
            }
            finally
            {
                await service.ClearLocalSessionDataAsync();
            }
        }

        [Fact]
        public async Task CloudSyncErrors_RedactFirebaseAuthTokensInDiagnosticLogs()
        {
            using var service = new NoteService();
            await service.ClearLocalSessionDataAsync();
            var capturedLogs = new List<string>();
            service.DiagnosticLogger = capturedLogs.Add;

            try
            {
                var sync = new MockFirebaseNoteSync
                {
                    ThrowOnSyncUser = true,
                    ThrowOnShareGroup = true,
                    ThrowOnFetchUser = true,
                    ThrowOnFetchGroup = true,
                    ExceptionToThrow = new FirebaseException(
                        "https://uniavio-default-rtdb.europe-west1.firebasedatabase.app/users/320606/notes.json?auth=eyJhbGciOiJSUzI1NiJ9.payload.sig",
                        string.Empty,
                        "{\"error\":\"Permission denied\"}",
                        HttpStatusCode.Unauthorized)
                };

                var note = new Note
                {
                    Title = "Notatka testowa logów",
                    Content = "<p>Treść</p>",
                    SharingMode = NoteSharingMode.BetweenDevices
                };
                service.AddNote(note);

                var shareChanged = await service.ChangeNoteSharingModeAsync(note, NoteSharingMode.SharedWithAll, sync, "320606", "GRP01");
                Assert.False(shareChanged);
                Assert.Equal(NoteSharingMode.BetweenDevices, note.SharingMode);
                await service.SyncSingleNoteToCloudAsync(note, sync, "320606", "GRP01");
                await service.SyncWithCloudAsync(sync, "320606", "GRP01", forceFullSync: true);

                Assert.NotEmpty(capturedLogs);
                Assert.True(capturedLogs.Count >= 4);
                Assert.All(capturedLogs, entry =>
                {
                    Assert.Contains("HTTP 401 (Unauthorized)", entry);
                    Assert.DoesNotContain("eyJhbGciOiJSUzI1NiJ9", entry);
                    Assert.DoesNotContain("payload.sig", entry);
                });

                capturedLogs.Clear();
                sync.ExceptionToThrow = new InvalidOperationException(
                    "Failed GET https://example.firebaseio.com/notes.json?auth=RawSecretToken999");

                await service.SyncSingleNoteToCloudAsync(note, sync, "320606", "GRP01");

                Assert.Single(capturedLogs);
                Assert.Contains("?auth=[REDACTED]", capturedLogs[0]);
                Assert.DoesNotContain("RawSecretToken999", capturedLogs[0]);
            }
            finally
            {
                await service.ClearLocalSessionDataAsync();
            }
        }

        [Fact]
        public async Task AddNote_FollowedImmediatelyByDeleteNote_PreservesOrderInSqliteAndNeverResurrects()
        {
            var service = new NoteService();
            await service.ClearLocalSessionDataAsync();
            var deletedIds = new List<Guid>();
            var survivorId = Guid.NewGuid();

            try
            {
                for (int i = 0; i < 25; i++)
                {
                    var deletedNote = new Note
                    {
                        Id = Guid.NewGuid(),
                        Subject = "Matematyka",
                        LessonType = "Wykład",
                        Title = $"Szybko usuwana {i}",
                        Content = $"<p>Treść {i}</p>",
                        SharingMode = NoteSharingMode.BetweenDevices
                    };
                    deletedIds.Add(deletedNote.Id);
                    service.AddNote(deletedNote);
                    service.DeleteNote(deletedNote.Id);
                }

                service.AddNote(new Note
                {
                    Id = survivorId,
                    Subject = "Matematyka",
                    LessonType = "Wykład",
                    Title = "Ocalała notatka",
                    Content = "<p>Musi przetrwać</p>",
                    SharingMode = NoteSharingMode.LocalOnly
                });

                await service.FlushPendingPersistenceAsync();
                await service.DisposeAsync();

                using var reloaded = new NoteService();
                try
                {
                    await reloaded.EnsureInitializedAsync();

                    var active = reloaded.GetAllNotes();
                    var trashed = reloaded.GetTrashedNotes();

                    Assert.Single(active, n => n.Id == survivorId);
                    Assert.Empty(trashed);
                    foreach (var deletedId in deletedIds)
                    {
                        Assert.DoesNotContain(active, n => n.Id == deletedId);
                        Assert.DoesNotContain(trashed, n => n.Id == deletedId);
                    }
                }
                finally
                {
                    await reloaded.ClearLocalSessionDataAsync();
                }
            }
            finally
            {
                await service.DisposeAsync();
            }
        }

        [Fact]
        public async Task SyncWithCloudAsync_ConcurrentUiEditDuringUpload_UsesIsolatedSnapshotAndPreservesNewerEdit()
        {
            using var service = new NoteService();
            await service.ClearLocalSessionDataAsync();

            try
            {
                var uploadStarted = new TaskCompletionSource<Note>(TaskCreationOptions.RunContinuationsAsynchronously);
                var uploadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var firstUploadIntercepted = 0;

                var sync = new MockFirebaseNoteSync
                {
                    OnSyncNoteToCloudAsync = async uploaded =>
                    {
                        if (Interlocked.Exchange(ref firstUploadIntercepted, 1) == 0)
                        {
                            uploadStarted.TrySetResult(uploaded);
                            await uploadGate.Task;
                        }
                    }
                };

                var note = new Note
                {
                    Subject = "Fizyka",
                    LessonType = "Lab",
                    Title = "Wersja 1",
                    Content = "<p>Treść 1</p>",
                    SharingMode = NoteSharingMode.BetweenDevices
                };
                await service.SaveNoteAsync(note);

                var syncTask = service.SyncWithCloudAsync(sync, "320606", "", forceFullSync: true);
                var firstUploaded = await uploadStarted.Task;

                // Równoległa edycja notatki w UI podczas trwającego uploadu pierwszej migawki
                await Task.Delay(20);
                note.Title = "Wersja 2 z UI";
                note.Content = "<p>Edytowane w trakcie syncu</p>";
                await service.SaveNoteAsync(note);

                uploadGate.TrySetResult();
                await syncTask;

                // Wysłana pierwsza migawka musi być izolowaną kopią z pierwotną treścią
                Assert.NotSame(note, firstUploaded);
                Assert.Equal("Wersja 1", firstUploaded.Title);
                Assert.Equal("<p>Treść 1</p>", firstUploaded.Content);

                // Bieżąca notatka w pamięci zachowuje nową treść
                var live = Assert.Single(service.GetAllNotes(), n => n.Id == note.Id);
                Assert.Equal("Wersja 2 z UI", live.Title);

                // Kolejna synchronizacja wypycha nowszą edycję (pending upload nie został zgubiony)
                await service.SyncWithCloudAsync(sync, "320606", "", forceFullSync: true);
                var latestCloud = Assert.Single(sync.UserNotes, n => n.Id == note.Id);
                Assert.Equal("Wersja 2 z UI", latestCloud.Title);
                Assert.Equal("<p>Edytowane w trakcie syncu</p>", latestCloud.Content);
            }
            finally
            {
                await service.ClearLocalSessionDataAsync();
            }
        }

        [Fact]
        public async Task DisposeAsync_ClosesDatabaseCleanlyAndSubsequentCallsDoNotThrowObjectDisposedException()
        {
            var service = new NoteService();
            await service.ClearLocalSessionDataAsync();
            await service.SaveNoteAsync(new Note { Title = "Przed zamknięciem", Content = "<p>OK</p>" });

            await service.DisposeAsync();
            service.Dispose(); // idempotentne wywołanie po DisposeAsync

            var dummy = new Note { Title = "Po zamknięciu" };
            service.AddNote(dummy);
            service.DeleteNote(dummy.Id);
            await service.SaveNoteAsync(dummy);
            await service.DeleteNoteAsync(dummy.Id);
            await service.MoveToTrashAsync(dummy.Id);
            await service.RestoreFromTrashAsync(dummy.Id);
            await service.TogglePinAsync(dummy.Id);
            await service.SyncWithCloudAsync(new MockFirebaseNoteSync(), "320606", "");
            await service.ClearLocalSessionDataAsync();
        }

        [Fact]
        public void Stage3Hardening_SourceGuardrails_QueueDisposalAndNoSilentCatchInNoteService()
        {
            string? repoRoot = FindRepositoryRoot();
            Assert.NotNull(repoRoot);

            var core = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/Notes/NoteService.Core.cs"));
            Assert.Contains("IAsyncDisposable", core);
            Assert.Contains("CloseAsync()", core);
            Assert.DoesNotContain("catch { }", core);
            Assert.DoesNotContain("catch{", core);

            var crud = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot!, "Portal Studenta/Services/Notes/NoteService.Crud.cs"));
            Assert.DoesNotContain("_ = RemoveLocalTombstoneAsync", crud);
            Assert.DoesNotContain("_ = Task.Run(", crud);
        }

        [Fact]
        public async Task SyncWithCloudAsync_RespectsCancellationToken_AbortsCleanlyAndReleasesSyncLock()
        {
            using var service = new NoteService();
            await service.ClearLocalSessionDataAsync();
            var capturedLogs = new List<string>();
            service.DiagnosticLogger = capturedLogs.Add;

            try
            {
                var sync = new MockFirebaseNoteSync();
                var note = new Note
                {
                    Subject = "Systemy Operacyjne",
                    LessonType = "Lab",
                    Title = "Notatka anulowana",
                    Content = "<p>Test CT</p>",
                    SharingMode = NoteSharingMode.BetweenDevices
                };
                await service.SaveNoteAsync(note);

                // 1. Pre-cancelled token przerywa przed wykonaniem zapytań do Firebase
                using (var preCancelled = new CancellationTokenSource())
                {
                    preCancelled.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        service.SyncWithCloudAsync(sync, "320606", "", forceFullSync: true, cancellationToken: preCancelled.Token));
                    Assert.Empty(sync.SyncedNotes);
                    Assert.Empty(capturedLogs);
                }

                // 2. Anulowanie w trakcie uploadu przerywa natychmiast i poprawnie zwalnia _syncLock
                var uploadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using (var midCts = new CancellationTokenSource())
                {
                    sync.OnSyncNoteToCloudAsync = _ =>
                    {
                        uploadEntered.TrySetResult();
                        return Task.Delay(Timeout.Infinite, midCts.Token);
                    };

                    var syncTask = service.SyncWithCloudAsync(sync, "320606", "", forceFullSync: true, cancellationToken: midCts.Token);
                    await uploadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    midCts.Cancel();

                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => syncTask);
                    Assert.Empty(capturedLogs);
                    Assert.Empty(sync.SyncedNotes);
                }

                // Kolejna synchronizacja bez anulowania powinna bez problemu przejąć _syncLock i zakończyć się sukcesem
                sync.OnSyncNoteToCloudAsync = null;
                sync.SyncedNotes.Clear();
                await service.SyncWithCloudAsync(sync, "320606", "", forceFullSync: true);
                Assert.Single(sync.SyncedNotes, n => n.Id == note.Id);
            }
            finally
            {
                await service.ClearLocalSessionDataAsync();
            }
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

        private class MockFirebaseNoteSync : IFirebaseNoteSync
        {
            public List<Note> UserNotes { get; } = new();
            public List<Note> GroupNotes { get; } = new();
            public List<Note> SyncedNotes { get; } = new();
            public List<Guid> DeletedNotes { get; } = new();
            public List<Guid> UnsyncedUserNotes { get; } = new();
            public List<Note> SharedGroupNotes { get; } = new();
            public List<Guid> UnsharedGroupNotes { get; } = new();
            public HashSet<Guid> CloudDeletedNotes { get; } = new();
            public HashSet<Guid> GroupDeletedNotes { get; } = new();
            public long UserTicks { get; set; }
            public long GroupTicks { get; set; }
            public bool ThrowOnShareGroup { get; set; }
            public bool ThrowOnSyncUser { get; set; }
            public bool ThrowOnFetchUser { get; set; }
            public bool ThrowOnFetchGroup { get; set; }
            public Exception? ExceptionToThrow { get; set; }
            public Func<Note, Task>? OnSyncNoteToCloudAsync { get; set; }
            public Func<Note, Task>? OnShareNoteToGroupLobbyAsync { get; set; }

            public Task<List<Note>> GetUserNotesFromCloudAsync(string albumNumber)
            {
                if (ThrowOnFetchUser) throw ExceptionToThrow ?? new InvalidOperationException("Simulated user cloud fetch failure");
                return Task.FromResult(UserNotes.ToList());
            }

            public async Task SyncNoteToCloudAsync(string albumNumber, Note note)
            {
                if (ThrowOnSyncUser) throw ExceptionToThrow ?? new InvalidOperationException("Simulated user cloud write failure");
                if (OnSyncNoteToCloudAsync != null)
                {
                    await OnSyncNoteToCloudAsync(note);
                }
                SyncedNotes.Add(note);
                UserNotes.RemoveAll(n => n.Id == note.Id);
                UserNotes.Add(new Note
                {
                    Id = note.Id,
                    Subject = note.Subject,
                    LessonType = note.LessonType,
                    GroupName = note.GroupName,
                    LessonDate = note.LessonDate,
                    Title = note.Title,
                    Content = note.Content,
                    CreatedAt = note.CreatedAt,
                    UpdatedAt = note.UpdatedAt,
                    Author = note.Author,
                    AuthorAlbum = note.AuthorAlbum,
                    IsPinned = note.IsPinned,
                    IsReadOnlyForGroup = note.IsReadOnlyForGroup,
                    IsDeleted = note.IsDeleted,
                    DeletedAt = note.DeletedAt,
                    SharingMode = note.SharingMode,
                    SharedGroupCode = note.SharedGroupCode,
                    CourseId = note.CourseId,
                    AttachmentsJson = note.AttachmentsJson
                });
                CloudDeletedNotes.Remove(note.Id);
            }

            public Task DeleteNoteFromCloudAsync(string albumNumber, Guid noteId)
            {
                DeletedNotes.Add(noteId);
                UserNotes.RemoveAll(n => n.Id == noteId);
                CloudDeletedNotes.Add(noteId);
                return Task.CompletedTask;
            }

            public Task UnsyncNoteFromCloudAsync(string albumNumber, Guid noteId)
            {
                UnsyncedUserNotes.Add(noteId);
                UserNotes.RemoveAll(n => n.Id == noteId);
                CloudDeletedNotes.Remove(noteId);
                return Task.CompletedTask;
            }

            public Task<HashSet<Guid>> GetDeletedNoteIdsFromCloudAsync(string albumNumber) => Task.FromResult(new HashSet<Guid>(CloudDeletedNotes));

            public Task<List<Note>> GetGroupSharedNotesAsync(string groupCode)
            {
                if (ThrowOnFetchGroup) throw ExceptionToThrow ?? new InvalidOperationException("Simulated group cloud fetch failure");
                return Task.FromResult(GroupNotes.ToList());
            }

            public async Task ShareNoteToGroupLobbyAsync(string groupCode, Note note)
            {
                if (ThrowOnShareGroup) throw ExceptionToThrow ?? new InvalidOperationException("Simulated group cloud write failure");
                if (OnShareNoteToGroupLobbyAsync != null)
                {
                    await OnShareNoteToGroupLobbyAsync(note);
                }
                SharedGroupNotes.Add(note);
                GroupNotes.RemoveAll(n => n.Id == note.Id);
                GroupNotes.Add(new Note
                {
                    Id = note.Id,
                    Subject = note.Subject,
                    LessonType = note.LessonType,
                    GroupName = note.GroupName,
                    LessonDate = note.LessonDate,
                    Title = note.Title,
                    Content = note.Content,
                    CreatedAt = note.CreatedAt,
                    UpdatedAt = note.UpdatedAt,
                    Author = note.Author,
                    AuthorAlbum = note.AuthorAlbum,
                    IsPinned = note.IsPinned,
                    IsReadOnlyForGroup = note.IsReadOnlyForGroup,
                    IsDeleted = note.IsDeleted,
                    DeletedAt = note.DeletedAt,
                    SharingMode = note.SharingMode,
                    SharedGroupCode = note.SharedGroupCode,
                    CourseId = note.CourseId,
                    AttachmentsJson = note.AttachmentsJson
                });
                GroupDeletedNotes.Remove(note.Id);
            }

            public Task UnshareNoteFromGroupLobbyAsync(string groupCode, Guid noteId)
            {
                UnsharedGroupNotes.Add(noteId);
                GroupNotes.RemoveAll(n => n.Id == noteId);
                GroupDeletedNotes.Add(noteId);
                return Task.CompletedTask;
            }

            public Task<HashSet<Guid>> GetGroupDeletedNoteIdsFromCloudAsync(string groupCode) => Task.FromResult(new HashSet<Guid>(GroupDeletedNotes));
            public Task<long> GetUserNotesLastModifiedTicksAsync(string albumNumber) => Task.FromResult(UserTicks);
            public Task UploadUserNoteAttachmentAsync(string albumNumber, Guid noteId, CloudNoteAttachmentPayload payload) => Task.CompletedTask;
            public Task<CloudNoteAttachmentPayload?> DownloadUserNoteAttachmentAsync(string albumNumber, Guid noteId, string attachmentId) => Task.FromResult<CloudNoteAttachmentPayload?>(null);
            public Task<long> GetGroupNotesLastModifiedTicksAsync(string groupCode) => Task.FromResult(GroupTicks);
            public Task UploadGroupNoteAttachmentAsync(string groupCode, Guid noteId, CloudNoteAttachmentPayload payload) => Task.CompletedTask;
            public Task<CloudNoteAttachmentPayload?> DownloadGroupNoteAttachmentAsync(string groupCode, Guid noteId, string attachmentId) => Task.FromResult<CloudNoteAttachmentPayload?>(null);
        }

        [Fact]
        public void StripHtml_RemovesTagsDecodesEntitiesAndNormalizesWhitespace()
        {
            Assert.Equal(string.Empty, NoteHtmlSanitizer.StripHtml(null));
            Assert.Equal(string.Empty, NoteHtmlSanitizer.StripHtml("   \n\t "));

            var html = "<div><h2>Wykład &amp; Laboratorium</h2><p>Temat:&nbsp;<b>Całki</b>   i <i>macierze</i></p><img src=\"data:image/png;base64,AAAA\" alt=\"tablica\" /><span>koniec</span></div>";

            var stripped = NoteHtmlSanitizer.StripHtml(html);
            Assert.Equal("Wykład & Laboratorium Temat: Całki i macierze koniec", stripped);

            var strippedWithEmoji = NoteHtmlSanitizer.StripHtml(html, " 🖼️ ");
            Assert.Contains("🖼️", strippedWithEmoji);
            Assert.DoesNotContain("<img", strippedWithEmoji);
            Assert.DoesNotContain("<div>", strippedWithEmoji);
        }

        [Fact]
        public void CreatePlainTextSnippet_HandlesEmptyLargeImagesTruncationAndUnclosedTags()
        {
            Assert.Equal("Brak dodatkowego tekstu", NoteHtmlSanitizer.CreatePlainTextSnippet(null, 70, "Brak dodatkowego tekstu", "Brak tekstu", " 🖼️ "));
            Assert.Equal("—", NoteHtmlSanitizer.CreatePlainTextSnippet("   ", 80, "—", "—"));
            Assert.Equal("Brak tekstu", NoteHtmlSanitizer.CreatePlainTextSnippet("<div><br/><p> </p></div>", 70, "Brak dodatkowego tekstu", "Brak tekstu"));

            // Duży obraz przed tekstem zostaje wcześniej podmieniony, dzięki czemu tekst po nim nie ginie
            var hugeBase64 = new string('A', 2000);
            var htmlWithHugeImg = $"<p><img src=\"data:image/jpeg;base64,{hugeBase64}\" />Notatka z wykładu</p>";
            var snippet = NoteHtmlSanitizer.CreatePlainTextSnippet(htmlWithHugeImg, 70, "Brak dodatkowego tekstu", "Brak tekstu", " 🖼️ ");
            Assert.Contains("🖼️", snippet);
            Assert.Contains("Notatka z wykładu", snippet);

            // Długi tekst jest bezpiecznie ucinany z wielokropkiem, bez przeciętych tagów
            var longText = string.Concat(Enumerable.Repeat("Słowo ", 30));
            var longSnippet = NoteHtmlSanitizer.CreatePlainTextSnippet($"<p>{longText}</p><span>ukryte</span>", 40);
            Assert.True(longSnippet.Length <= 41);
            Assert.EndsWith("…", longSnippet);
        }

        [Fact]
        public void Sanitize_PreservesCodeSyntaxTokenSpans_AndStripsUnsafeTags()
        {
            var html =
                "<div class=\"notes-code-card code-block-wrapper\" contenteditable=\"false\" data-lang=\"C#\">" +
                "<div class=\"notes-code-header code-block-header\" contenteditable=\"false\">" +
                "<div class=\"code-header-left\"><select class=\"code-lang-select\"><option value=\"C#\" selected>C#</option></select></div>" +
                "<div class=\"code-header-actions\"><button type=\"button\" class=\"code-format-btn\" title=\"Koloruj\" aria-label=\"Koloruj\"></button></div>" +
                "</div>" +
                "<pre contenteditable=\"false\"><code contenteditable=\"true\" spellcheck=\"false\">" +
                "<span class=\"tok-preproc\">#region Demo</span>\n" +
                "<span class=\"tok-com\">// komentarz</span>\n" +
                "<span class=\"tok-kw\">public</span> <span class=\"tok-type\">Task</span> <span class=\"tok-fn\">Run</span>() { <span class=\"tok-kw\">var</span> s = <span class=\"tok-str\">\"ok\"</span>; <span class=\"tok-kw\">return</span> <span class=\"tok-num\">42</span>; }" +
                "</code></pre></div>" +
                "<svg onload=\"alert(1)\"><script>evil()</script></svg>";

            var sanitized = NoteHtmlSanitizer.Sanitize(html);

            Assert.Contains("tok-kw", sanitized);
            Assert.Contains("tok-type", sanitized);
            Assert.Contains("tok-str", sanitized);
            Assert.Contains("tok-com", sanitized);
            Assert.Contains("tok-num", sanitized);
            Assert.Contains("tok-fn", sanitized);
            Assert.Contains("tok-preproc", sanitized);
            Assert.Contains("aria-label=\"Koloruj\"", sanitized);
            Assert.DoesNotContain("<svg", sanitized, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<script", sanitized, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("onload=", sanitized, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void CreatePlainTextSnippet_AndStripHtml_ExcludeCodeBlockHeadersAndLanguageOptions()
        {
            var noteHtml =
                "<div class=\"notes-code-card code-block-wrapper\" contenteditable=\"false\" data-lang=\"C#\">" +
                "<div class=\"notes-code-header code-block-header\" contenteditable=\"false\">" +
                "<div class=\"code-header-left\" contenteditable=\"false\">" +
                "<select class=\"code-lang-select\" contenteditable=\"false\">" +
                "<option value=\"C#\" selected>C#</option>" +
                "<option value=\"C++\">C / C++</option>" +
                "<option value=\"Python\">Python</option>" +
                "<option value=\"JavaScript\">JS / TS</option>" +
                "<option value=\"SQL\">SQL</option>" +
                "<option value=\"HTML\">HTML / CSS</option>" +
                "<option value=\"JSON\">JSON</option>" +
                "<option value=\"Bash\">Bash</option>" +
                "</select></div>" +
                "<div class=\"code-header-actions\" contenteditable=\"false\">" +
                "<button type=\"button\" class=\"code-format-btn\" title=\"Koloruj\">Gotowe</button>" +
                "<button type=\"button\" class=\"code-copy-btn\" title=\"Kopiuj\">Kopiuj</button>" +
                "</div></div>" +
                "<pre><code>Console.WriteLine(123);</code></pre>" +
                "</div><p>Podsumowanie algorytmu BFS</p>";

            var snippet = NoteHtmlSanitizer.CreatePlainTextSnippet(noteHtml, 120);
            var stripped = NoteHtmlSanitizer.StripHtml(noteHtml);

            Assert.DoesNotContain("Python", snippet);
            Assert.DoesNotContain("SQL", snippet);
            Assert.DoesNotContain("Bash", snippet);
            Assert.DoesNotContain("Gotowe", snippet);
            Assert.DoesNotContain("Kopiuj", snippet);
            Assert.Contains("Console.WriteLine(123);", snippet);
            Assert.Contains("Podsumowanie algorytmu BFS", snippet);

            Assert.DoesNotContain("Python", stripped);
            Assert.DoesNotContain("Kopiuj", stripped);
            Assert.Contains("Podsumowanie algorytmu BFS", stripped);
        }
    }
}
