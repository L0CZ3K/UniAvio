using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Portal_Studenta.Models;
using Portal_Studenta.Services;
using Xunit;

namespace PortalStudenta.Tests
{
    [Collection("NoteStorage")]
    public class SecurityHardeningStage1Tests
    {
        private sealed class FakeGroupSync : IFirebaseNoteSync
        {
            public List<Note> GroupNotes { get; set; } = new();
            public List<Note> UserNotes { get; set; } = new();
            public HashSet<Guid> GroupDeleted { get; set; } = new();

            public Task<List<Note>> GetUserNotesFromCloudAsync(string albumNumber) => Task.FromResult(UserNotes);
            public Task SyncNoteToCloudAsync(string albumNumber, Note note) => Task.CompletedTask;
            public Task DeleteNoteFromCloudAsync(string albumNumber, Guid noteId) => Task.CompletedTask;
            public Task UnsyncNoteFromCloudAsync(string albumNumber, Guid noteId) => Task.CompletedTask;
            public Task<HashSet<Guid>> GetDeletedNoteIdsFromCloudAsync(string albumNumber) => Task.FromResult(new HashSet<Guid>());
            public Task<long> GetUserNotesLastModifiedTicksAsync(string albumNumber) => Task.FromResult(0L);
            public Task UploadUserNoteAttachmentAsync(string albumNumber, Guid noteId, CloudNoteAttachmentPayload payload) => Task.CompletedTask;
            public Task<CloudNoteAttachmentPayload?> DownloadUserNoteAttachmentAsync(string albumNumber, Guid noteId, string attachmentId) => Task.FromResult<CloudNoteAttachmentPayload?>(null);
            public Task<List<Note>> GetGroupSharedNotesAsync(string groupCode) => Task.FromResult(GroupNotes);
            public Task ShareNoteToGroupLobbyAsync(string groupCode, Note note) => Task.CompletedTask;
            public Task UnshareNoteFromGroupLobbyAsync(string groupCode, Guid noteId) => Task.CompletedTask;
            public Task<HashSet<Guid>> GetGroupDeletedNoteIdsFromCloudAsync(string groupCode) => Task.FromResult(GroupDeleted);
            public Task<long> GetGroupNotesLastModifiedTicksAsync(string groupCode) => Task.FromResult(1L);
            public Task UploadGroupNoteAttachmentAsync(string groupCode, Guid noteId, CloudNoteAttachmentPayload payload) => Task.CompletedTask;
            public Task<CloudNoteAttachmentPayload?> DownloadGroupNoteAttachmentAsync(string groupCode, Guid noteId, string attachmentId) => Task.FromResult<CloudNoteAttachmentPayload?>(null);
        }

        // --- 1. Walidacja ścieżek i rozszerzeń załączników ---

        [Fact]
        public void IsPathInsideAttachmentsDirectory_AllowsInside_BlocksTraversalAndOutside()
        {
            var root = NoteService.GetAttachmentsDirectory();
            var inside = Path.Combine(root, "note_123.jpg");
            var traversal = Path.Combine(root, "..", "student_notes.db3");
            var siblingPrefix = root.TrimEnd(Path.DirectorySeparatorChar) + "2" + Path.DirectorySeparatorChar + "evil.jpg";

            Assert.True(NoteService.IsPathInsideAttachmentsDirectory(inside));
            Assert.False(NoteService.IsPathInsideAttachmentsDirectory(root));
            Assert.False(NoteService.IsPathInsideAttachmentsDirectory(traversal));
            Assert.False(NoteService.IsPathInsideAttachmentsDirectory(siblingPrefix));
            Assert.False(NoteService.IsPathInsideAttachmentsDirectory("/etc/passwd"));
            Assert.False(NoteService.IsPathInsideAttachmentsDirectory(""));
            Assert.False(NoteService.IsPathInsideAttachmentsDirectory(null));
        }

        [Fact]
        public async Task AddAttachmentAsync_RejectsDisallowedExtensions_AllowsWhitelist()
        {
            using var service = new NoteService();
            var note = new Note { Title = "Test załączników" };
            service.AddNote(note);

            using (var exeStream = new MemoryStream(Encoding.UTF8.GetBytes("#!/bin/sh\necho hi")))
            {
                var blocked = await service.AddAttachmentAsync(note.Id, exeStream, "payload.sh", "application/x-sh");
                Assert.Null(blocked);
            }

            using (var svgStream = new MemoryStream(Encoding.UTF8.GetBytes("<svg onload=alert(1)/>")))
            {
                var blockedSvg = await service.AddAttachmentAsync(note.Id, svgStream, "vector.svg", "image/svg+xml");
                Assert.Null(blockedSvg);
            }

            using (var pdfStream = new MemoryStream(Encoding.UTF8.GetBytes("%PDF-1.4\n")))
            {
                var allowedPdf = await service.AddAttachmentAsync(note.Id, pdfStream, "wyklad.pdf", "application/pdf");
                Assert.NotNull(allowedPdf);
                Assert.True(NoteService.IsPathInsideAttachmentsDirectory(allowedPdf!.LocalPath));
                await service.DeleteAttachmentAsync(note.Id, allowedPdf.Id);
            }

            service.DeleteNote(note.Id);
        }

        [Fact]
        public async Task GetAttachmentDataUriAsync_RejectsPathOutsideAttachmentsDirectory()
        {
            var tempOutside = Path.Combine(Path.GetTempPath(), $"leak_{Guid.NewGuid():N}.txt");
            await File.WriteAllTextAsync(tempOutside, "SECRET");
            try
            {
                var uri = await NoteService.GetAttachmentDataUriAsync(tempOutside, "text/plain");
                Assert.Equal("", uri);
            }
            finally
            {
                if (File.Exists(tempOutside)) File.Delete(tempOutside);
            }
        }

        [Fact]
        public void StripAttachmentLocalPaths_ClearsDiskPaths()
        {
            var note = new Note
            {
                Attachments = new List<NoteAttachment>
                {
                    new NoteAttachment
                    {
                        Id = "att1234567890123456",
                        FileName = "board.jpg",
                        ContentType = "image/jpeg",
                        LocalPath = "/Users/victim/.ssh/id_rsa",
                        ThumbnailPath = "/etc/passwd"
                    }
                }
            };

            NoteService.StripAttachmentLocalPaths(note);

            Assert.Single(note.Attachments);
            Assert.Equal("", note.Attachments[0].LocalPath);
            Assert.Equal("", note.Attachments[0].ThumbnailPath);
        }

        [Fact]
        public async Task SyncWithCloudAsync_BlocksGroupOverwriteOfPrivateNote_AndStripsCloudPaths()
        {
            using var service = new NoteService();
            await service.ClearLocalSessionDataAsync();

            var privateId = Guid.NewGuid();
            var localNote = new Note
            {
                Id = privateId,
                Title = "Prywatna tajna notatka",
                Content = "<p>Mój sekret</p>",
                SharingMode = NoteSharingMode.BetweenDevices,
                UpdatedAt = DateTime.UtcNow.AddMinutes(-5)
            };
            service.AddNote(localNote);

            var sharedNewId = Guid.NewGuid();
            var sync = new FakeGroupSync
            {
                GroupNotes = new List<Note>
                {
                    // Próba nadpisania prywatnej notatki użytkownika z lobby grupy
                    new Note
                    {
                        Id = privateId,
                        Title = "NADPISANA PRZEZ ATAKUJĄCEGO",
                        Content = "<p>Złośliwa treść</p>",
                        SharingMode = NoteSharingMode.SharedWithAll,
                        UpdatedAt = DateTime.UtcNow
                    },
                    // Duplikat oraz spreparowana ścieżka lokalna
                    new Note
                    {
                        Id = sharedNewId,
                        Title = "Grupowa 1",
                        UpdatedAt = DateTime.UtcNow,
                        Attachments = new List<NoteAttachment>
                        {
                            new NoteAttachment
                            {
                                Id = "att_1234567890abcdef",
                                FileName = "pic.jpg",
                                LocalPath = "/etc/passwd",
                                ThumbnailPath = "/etc/shadow"
                            }
                        }
                    },
                    new Note
                    {
                        Id = sharedNewId,
                        Title = "Grupowa 2",
                        UpdatedAt = DateTime.UtcNow.AddSeconds(1)
                    }
                }
            };

            await service.SyncWithCloudAsync(sync, null, "GRUPA1", forceFullSync: true);

            var notes = service.GetAllNotes();
            var preservedPrivate = notes.Find(n => n.Id == privateId);
            Assert.NotNull(preservedPrivate);
            Assert.Equal("Prywatna tajna notatka", preservedPrivate!.Title);
            Assert.Equal(NoteSharingMode.BetweenDevices, preservedPrivate.SharingMode);

            var sharedDownloaded = notes.Find(n => n.Id == sharedNewId);
            Assert.NotNull(sharedDownloaded);
            Assert.All(sharedDownloaded!.Attachments, a =>
            {
                Assert.True(string.IsNullOrEmpty(a.LocalPath));
                Assert.True(string.IsNullOrEmpty(a.ThumbnailPath));
            });

            await service.ClearLocalSessionDataAsync();
        }

        // --- 2. Sanitizacja HTML i CSP eksportu PDF ---

        [Theory]
        [InlineData("<style>body{display:none}</style><p>OK</p>", "<p>OK</p>")]
        [InlineData("<svg onload=alert(1)><circle/></svg><p>OK</p>", "<p>OK</p>")]
        [InlineData("<math><mtext>X</mtext></math><p>OK</p>", "<p>OK</p>")]
        [InlineData("<template><img src=x onerror=alert(1)></template><p>OK</p>", "<p>OK</p>")]
        [InlineData("<scr<script></script>ipt>alert(1)</scr<script></script>ipt><p>OK</p>", "ipt&gt;alert(1)ipt&gt;<p>OK</p>")]
        public void NoteHtmlSanitizer_RemovesDangerousBlockTags(string dirty, string expected)
        {
            var clean = NoteHtmlSanitizer.Sanitize(dirty);
            Assert.Equal(expected, clean);
            Assert.DoesNotContain("<script", clean, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("</script", clean, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData("<img/onerror=alert(1) src=\"data:image/jpeg;base64,AA==\">", "onerror")]
        [InlineData("<img\tonload='alert(1)' src=\"data:image/jpeg;base64,AA==\">", "onload")]
        [InlineData("<img src=\"&#x6a;&#x61;vascript:alert(1)\">", "javascript:")]
        [InlineData("<img src=\"&#106avascript:alert(1)\">", "javascript:")]
        [InlineData("<a href=\"data:text/html,<script>alert(1)</script>\">klik</a>", "data:text/html")]
        [InlineData("<a href=\"vbscript:msgbox(1)\">klik</a>", "vbscript:")]
        public void NoteHtmlSanitizer_StripsEventHandlersAndEncodedProtocols(string dirty, string forbiddenFragment)
        {
            var clean = NoteHtmlSanitizer.Sanitize(dirty);
            Assert.DoesNotContain(forbiddenFragment, clean, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<script", clean, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void NoteHtmlSanitizer_PreservesSafeTitleContainingWordsStartingWithOn()
        {
            var html = "<div class=\"notes-code-card\"><button type=\"button\" title=\"Click onerror demo\">OK</button></div>";
            var clean = NoteHtmlSanitizer.Sanitize(html);
            Assert.Equal(html, clean);
        }

        [Fact]
        public void NoteHtmlSanitizer_EncodesAngleBracketsInQuotedAttributes_AndStripsEventHandlersAfterThem()
        {
            const string payload = "<a title=\">\" onclick=\"alert(1)\">klik</a>";
            var clean = NoteHtmlSanitizer.Sanitize(payload);

            Assert.Equal("<a title=\"&gt;\">klik</a>", clean);
            Assert.DoesNotContain("onclick", clean, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("alert(1)", clean, StringComparison.OrdinalIgnoreCase);

            const string singleQuotePayload = "<img alt='a > b < c' onerror='alert(1)' src='https://example.com/img.png' />";
            var cleanImg = NoteHtmlSanitizer.Sanitize(singleQuotePayload);

            Assert.Equal("<img alt=\"a &gt; b &lt; c\" src=\"https://example.com/img.png\" />", cleanImg);
            Assert.DoesNotContain("onerror", cleanImg, StringComparison.OrdinalIgnoreCase);

            const string dangerousScriptWithGtInAttr = "<script data-x=\">\">alert(1)</script><p>OK</p>";
            Assert.Equal("<p>OK</p>", NoteHtmlSanitizer.Sanitize(dangerousScriptWithGtInAttr));
        }

        [Fact]
        public void NoteHtmlSanitizer_HandlesNestedQuotesUnquotedQuoteDesync_AndUnclosedQuotes()
        {
            const string singleOuterWithDoubleInner = "<a title='Cytat \"A > B\"' onmouseover='alert(\"xss\")' href=\"https://polsl.pl\">Link</a>";
            var cleanNested1 = NoteHtmlSanitizer.Sanitize(singleOuterWithDoubleInner);
            Assert.Equal("<a title=\"Cytat &quot;A &gt; B&quot;\" href=\"https://polsl.pl\">Link</a>", cleanNested1);
            Assert.DoesNotContain("onmouseover", cleanNested1, StringComparison.OrdinalIgnoreCase);

            const string doubleOuterWithSingleInner = "<span title=\"Tekst 'x < y > z'\" onclick=\"alert('xss')\">OK</span>";
            var cleanNested2 = NoteHtmlSanitizer.Sanitize(doubleOuterWithSingleInner);
            Assert.Equal("<span title=\"Tekst 'x &lt; y &gt; z'\">OK</span>", cleanNested2);
            Assert.DoesNotContain("onclick", cleanNested2, StringComparison.OrdinalIgnoreCase);

            // HTML5 §13.2.5.40: cudzysłów wewnątrz nieujętej w cudzysłowy wartości nie otwiera trybu cytowanego
            const string unquotedDesyncPayload = "<a title=foo\" onclick=\"alert(1)\" data-lang=\"C#>JS\">klik</a>";
            var cleanDesync = NoteHtmlSanitizer.Sanitize(unquotedDesyncPayload);
            Assert.Equal("<a title=\"foo&quot;\" data-lang=\"C#&gt;JS\">klik</a>", cleanDesync);
            Assert.DoesNotContain("onclick", cleanDesync, StringComparison.OrdinalIgnoreCase);

            // Niedomknięty cudzysłów pochłaniający '>' zostaje odrzucony przez parser HTML5 zgodnie ze specyfikacją (eof-in-tag)
            const string unclosedQuotePayload = "<a title=\"unclosed onclick=alert(1)>klik</a>";
            var cleanUnclosed = NoteHtmlSanitizer.Sanitize(unclosedQuotePayload);
            Assert.Equal(string.Empty, cleanUnclosed);
            Assert.DoesNotContain("<a ", cleanUnclosed, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData("<a href=\"javascript:alert(1)\">klik</a>")]
        [InlineData("<a href=\"   &#x6A;avascript:alert(1)\">klik</a>")]
        [InlineData("<a href=\"java\t\nscript:alert(1)\">klik</a>")]
        [InlineData("<a href='javascript:confirm(document.domain)'>klik</a>")]
        [InlineData("<img src=\"javascript:alert(1)\" alt=\"x\" />")]
        [InlineData("<a href=\"data:image/jpeg;base64,AA==\">klik</a>")]
        [InlineData("<img src=\"file:///etc/passwd\" />")]
        public void NoteHtmlSanitizer_BlocksJavascriptAndDisallowedSchemesInAttributes(string payload)
        {
            var clean = NoteHtmlSanitizer.Sanitize(payload);
            Assert.DoesNotContain("javascript:", clean, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("file:", clean, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("href=", clean, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("src=", clean, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void NoteHtmlSanitizer_EnforcesStrictTagAndAttributeWhitelist()
        {
            const string payload =
                "<custom-widget onclick=\"alert(1)\" data-secret=\"123\">Bezpieczny tekst</custom-widget>" +
                "<p style=\"position:fixed;inset:0\" hx-get=\"https://evil.example\" srcdoc=\"<script>alert(1)</script>\">Akapit</p>" +
                "<input type=\"password\" value=\"secret\" />" +
                "<input type=\"checkbox\" checked />";

            var clean = NoteHtmlSanitizer.Sanitize(payload);

            Assert.Equal("Bezpieczny tekst<p>Akapit</p><input type=\"checkbox\" checked />", clean);
            Assert.DoesNotContain("custom-widget", clean, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("style=", clean, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("hx-get", clean, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("srcdoc", clean, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("password", clean, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task PdfExportService_IncludesCspMetaTagInBothExports()
        {
            var note = new Note { Title = "CSP Test", Content = "<p>Treść</p>" };
            var singleHtml = await PdfExportService.GeneratePrintableHtmlAsync(note);
            var compilationHtml = await PdfExportService.GenerateSubjectCompilationHtmlAsync("Przedmiot", new List<Note> { note });

            var expectedHash = Convert.ToBase64String(
                SHA256.HashData(Encoding.UTF8.GetBytes(PdfExportService.AutoPrintScriptBody)));
            var expectedScriptSrc = $"script-src 'sha256-{expectedHash}';";

            Assert.Contains("http-equiv=\"Content-Security-Policy\"", singleHtml);
            Assert.Contains("default-src 'none'; img-src data:; style-src 'unsafe-inline';", singleHtml);
            Assert.Contains(expectedScriptSrc, singleHtml);
            Assert.DoesNotContain("script-src 'unsafe-inline'", singleHtml, StringComparison.OrdinalIgnoreCase);

            Assert.Contains("http-equiv=\"Content-Security-Policy\"", compilationHtml);
            Assert.Contains("default-src 'none'; img-src data:; style-src 'unsafe-inline';", compilationHtml);
            Assert.Contains(expectedScriptSrc, compilationHtml);
            Assert.DoesNotContain("script-src 'unsafe-inline'", compilationHtml, StringComparison.OrdinalIgnoreCase);

            var exportedPath = await PdfExportService.ExportAndOpenPdfAsync(note);
            Assert.NotNull(exportedPath);
            try
            {
                var exportedHtml = await File.ReadAllTextAsync(exportedPath!);
                Assert.Contains(expectedScriptSrc, exportedHtml);
                Assert.DoesNotContain("script-src 'unsafe-inline'", exportedHtml, StringComparison.OrdinalIgnoreCase);
                Assert.Contains($"<script>{PdfExportService.AutoPrintScriptBody}</script>", exportedHtml);
            }
            finally
            {
                if (!string.IsNullOrEmpty(exportedPath) && File.Exists(exportedPath))
                {
                    File.Delete(exportedPath);
                }
            }
        }

        // --- 3. LocalNetworkCameraServer: token CSPRNG, RFC 1918, anty-SSRF ---

        [Fact]
        public void LocalNetworkCameraServer_AuthToken_Has256BitHexEntropy()
        {
            using var server = new LocalNetworkCameraServer();
            Assert.Equal(64, server.AuthToken.Length);
            Assert.Matches("^[a-f0-9]{64}$", server.AuthToken);
        }

        [Theory]
        [InlineData("10.0.0.1", true)]
        [InlineData("172.16.0.1", true)]
        [InlineData("172.31.255.254", true)]
        [InlineData("192.168.1.42", true)]
        [InlineData("172.0.0.1", false)]
        [InlineData("172.15.255.255", false)]
        [InlineData("172.32.0.1", false)]
        [InlineData("127.0.0.1", false)]
        [InlineData("169.254.169.254", false)]
        [InlineData("8.8.8.8", false)]
        public void LocalNetworkCameraServer_IsPrivateIpv4_StrictlyEnforcesRfc1918(string ipStr, bool expected)
        {
            Assert.True(IPAddress.TryParse(ipStr, out var ip));
            Assert.Equal(expected, LocalNetworkCameraServer.IsPrivateIpv4(ip));
        }

        [Theory]
        [InlineData("http://192.168.1.20:5273", true)]
        [InlineData("http://10.12.34.56:5273", true)]
        [InlineData("http://172.20.10.2:5273", true)]
        [InlineData("https://192.168.1.20:5273", false)]
        [InlineData("http://evil.com:5273", false)]
        [InlineData("http://127.0.0.1:5273", false)]
        [InlineData("http://169.254.169.254:80", false)]
        [InlineData("http://172.32.0.1:5273", false)]
        [InlineData("http://user:pass@192.168.1.20:5273", false)]
        [InlineData(null, false)]
        public void LocalNetworkCameraServer_IsValidPrivateEndpointUrl_BlocksSsrfAndNonLan(string? url, bool expected)
        {
            Assert.Equal(expected, LocalNetworkCameraServer.IsValidPrivateEndpointUrl(url));
        }

        // --- 4. Izolacja sesji notatek + wymuszenie HTTPS w UsosSecrets ---

        [Fact]
        public async Task NoteService_ClearLocalSessionDataAsync_RemovesNotesAndAttachments()
        {
            using var service = new NoteService();
            await service.EnsureInitializedAsync();
            await service.ClearLocalSessionDataAsync();

            var note = new Note { Title = "Poufna notatka" };
            service.AddNote(note);

            NoteAttachment? savedAtt;
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("%PDF-1.4\n")))
            {
                savedAtt = await service.AddAttachmentAsync(note.Id, ms, "sekret.pdf", "application/pdf");
            }

            Assert.NotNull(savedAtt);
            Assert.True(File.Exists(savedAtt!.LocalPath));
            Assert.Single(service.GetAllNotes());

            await service.ClearLocalSessionDataAsync();

            Assert.Empty(service.GetAllNotes());
            Assert.False(File.Exists(savedAtt.LocalPath));
            var attDir = NoteService.GetAttachmentsDirectory();
            Assert.Empty(Directory.GetFiles(attDir));
        }

        [Fact]
        public void UsosSecrets_OAuthProxyBaseUrl_RejectsHttpAndAllowsHttps()
        {
            string prevProxy = UsosSecrets.OAuthProxyBaseUrl;
            try
            {
                UsosSecrets.OAuthProxyBaseUrl = "http://insecure.example.com";
                Assert.Equal(string.Empty, UsosSecrets.OAuthProxyBaseUrl);
                Assert.False(UsosSecrets.IsProxyConfigured);

                UsosSecrets.OAuthProxyBaseUrl = "javascript:alert(1)";
                Assert.Equal(string.Empty, UsosSecrets.OAuthProxyBaseUrl);

                UsosSecrets.OAuthProxyBaseUrl = "https://secure.example.workers.dev/";
                Assert.Equal("https://secure.example.workers.dev", UsosSecrets.OAuthProxyBaseUrl);
                Assert.True(UsosSecrets.IsProxyConfigured);
            }
            finally
            {
                UsosSecrets.OAuthProxyBaseUrl = prevProxy;
            }
        }
    }
}
