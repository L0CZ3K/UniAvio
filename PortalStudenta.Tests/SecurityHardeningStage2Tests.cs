using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Portal_Studenta.Services;
using Xunit;

namespace PortalStudenta.Tests
{
    public class SecurityHardeningStage2Tests
    {
        private sealed class StaticJsonHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _fn;
            public StaticJsonHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) => _fn = fn;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(_fn(request));
        }

        private static string CreateJwt(string uid)
        {
            static string B64Url(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s))
                .Replace('+', '-').Replace('/', '_').TrimEnd('=');
            return $"{B64Url("{\"alg\":\"RS256\"}")}.{B64Url(JsonSerializer.Serialize(new { uid }))}.sig";
        }

        [Fact]
        public async Task FirebaseAuthService_DoesNotPersistTokensInPreferences_AndPurgesLegacyEntries()
        {
            var storage = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["fb_auth_id_token"] = "legacy_leaked_token",
                ["fb_auth_refresh_token"] = "legacy_leaked_refresh",
                ["fb_auth_expires_at_utc"] = DateTime.UtcNow.AddHours(1).ToString("O")
            };

            using var httpClient = new HttpClient(new StaticJsonHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    idToken = "ram_only_id_token",
                    refreshToken = "unused_refresh_token",
                    expiresIn = "3600"
                }), Encoding.UTF8, "application/json")
            }));

            using var svc = new FirebaseAuthService(
                httpClient,
                storageGet: k => storage.TryGetValue(k, out var v) ? v : null,
                storageSet: (k, v) => storage[k] = v,
                storageRemove: k => storage.Remove(k));

            // Stary jawny token powinien zostać wyczyszczony już podczas startu
            Assert.False(svc.HasValidCachedToken);
            Assert.False(storage.ContainsKey("fb_auth_id_token"));
            Assert.False(storage.ContainsKey("fb_auth_refresh_token"));

            var token = await svc.SignInWithCustomTokenAsync(CreateJwt("312345"), "web_api_key");
            Assert.Equal("ram_only_id_token", token);
            Assert.True(svc.HasValidCachedToken);

            // Nadal brak zapisu idToken i refreshToken do Preferences
            Assert.False(storage.ContainsKey("fb_auth_id_token"));
            Assert.False(storage.ContainsKey("fb_auth_refresh_token"));
            Assert.False(storage.ContainsKey("fb_auth_expires_at_utc"));
            Assert.Equal("312345", storage["fb_auth_uid"]);
        }

        [Fact]
        public void UsosAuthService_CreateUsosHttpHandler_DisablesAutoRedirect()
        {
            using var handler = UsosAuthService.CreateUsosHttpHandler();
            Assert.False(handler.AllowAutoRedirect);
        }

        [Theory]
        [InlineData("https://usosapi.polsl.pl/services/oauth/authorize?oauth_token=abc", true)]
        [InlineData("http://usosapi.polsl.pl/services/oauth/authorize?oauth_token=abc", false)]
        [InlineData("https://evil.com/services/oauth/authorize?oauth_token=abc", false)]
        [InlineData("https://usosapi.polsl.pl.evil.com/authorize", false)]
        [InlineData("https://attacker@usosapi.polsl.pl/authorize", false)]
        [InlineData("javascript:alert(1)", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void UsosAuthService_IsAllowedAuthorizeUrl_EnforcesHttpsAndTrustedHost(string? url, bool expected)
        {
            Assert.Equal(expected, UsosAuthService.IsAllowedAuthorizeUrl(url));
        }

        [Theory]
        [InlineData("req_tok_123", "req_tok_123", true)]
        [InlineData(null, "req_tok_123", true)]
        [InlineData("", "req_tok_123", true)]
        [InlineData("attacker_tok_999", "req_tok_123", false)]
        [InlineData("REQ_TOK_123", "req_tok_123", false)]
        [InlineData("req_tok_123", "", false)]
        public void UsosAuthService_ValidateCallbackToken_PreventsSessionFixation(string? returned, string expectedReq, bool expected)
        {
            Assert.Equal(expected, UsosAuthService.ValidateCallbackToken(returned, expectedReq));
        }

        [Theory]
        [InlineData("System", false, false)]
        [InlineData("Dev", false, false)]
        [InlineData("Starosta", false, false)]
        [InlineData("Starosta", true, true)]
        [InlineData("", true, true)]
        public void NotificationMessageLogic_FormatAnnouncement_OnlyTreatsIsSystemTrueAsDev(string author, bool isSystem, bool expectDevHeader)
        {
            var (title, _) = NotificationMessageLogic.FormatAnnouncement(new AnnouncementItem
            {
                Title = "Komunikat testowy",
                Content = "Treść",
                Author = author,
                IsSystem = isSystem
            });

            if (expectDevHeader)
                Assert.Equal("🛠️ Nowy komunikat od Devów", title);
            else
                Assert.StartsWith("📢 Ogłoszenie od:", title);
        }

        [Fact]
        public void FirebaseSecurityHelper_SanitizeKey_StripsAsciiControlCharsAndWhitespace()
        {
            Assert.Equal("312_345", FirebaseSecurityHelper.SanitizeKey("312\x00\x01\r\n 345\x7f"));
            Assert.Equal("EMPTY", FirebaseSecurityHelper.SanitizeKey("\x00\x0a\x1f\x7f"));
        }

        [Fact]
        public async Task WhiteboardImageOptimizer_RejectsNonImagesAndOversizedStreams()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"wio_sec_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var target = Path.Combine(tempDir, "out.jpg");
            var thumb = Path.Combine(tempDir, "out_thumb.jpg");

            try
            {
                using (var scriptStream = new MemoryStream(Encoding.UTF8.GetBytes("<script>alert(1)</script>")))
                {
                    await Assert.ThrowsAsync<InvalidDataException>(() =>
                        WhiteboardImageOptimizer.OptimizeAndSaveAsync(scriptStream, target, thumb));
                }
                Assert.False(File.Exists(target));

                // Przekroczenie limitu 20 MB (CanSeek)
                using (var oversizedStream = new MemoryStream(new byte[WhiteboardImageOptimizer.MaxInputImageBytes + 1]))
                {
                    await Assert.ThrowsAsync<InvalidDataException>(() =>
                        WhiteboardImageOptimizer.OptimizeAndSaveAsync(oversizedStream, target, thumb));
                }

                // Prawidłowy nagłówek JPEG zostaje zaakceptowany
                using (var jpegStream = new MemoryStream(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 }))
                {
                    var (size, thumbSize) = await WhiteboardImageOptimizer.OptimizeAndSaveAsync(jpegStream, target, thumb);
                    Assert.True(size > 0);
                    Assert.True(thumbSize > 0);
                    Assert.True(File.Exists(target));
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
