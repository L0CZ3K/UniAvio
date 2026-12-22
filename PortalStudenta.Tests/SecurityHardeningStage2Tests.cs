using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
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

        [Fact]
        public void UsosAuthService_FallbackEncryption_UsesAuthenticatedAesGcmWithRandomNonceAndDetectsTampering()
        {
            var key = UsosAuthService.GenerateFallbackKey();
            var wrongKey = UsosAuthService.GenerateFallbackKey();
            const string secret = "oauth_token_secret_abc123_żółć";

            string enc1 = UsosAuthService.ProtectTokenFallback(secret, key);
            string enc2 = UsosAuthService.ProtectTokenFallback(secret, key);

            Assert.StartsWith(UsosAuthService.AuthenticatedFallbackPrefix, enc1);
            Assert.StartsWith(UsosAuthService.AuthenticatedFallbackPrefix, enc2);
            // Losowy nonce gwarantuje różne szyfrogramy dla tej samej wartości
            Assert.NotEqual(enc1, enc2);

            string? plain1 = UsosAuthService.UnprotectTokenFallback(enc1, key, null, out bool needsMigration);
            Assert.Equal(secret, plain1);
            Assert.False(needsMigration);

            // Zły klucz -> odrzucenie
            Assert.Null(UsosAuthService.UnprotectTokenFallback(enc1, wrongKey));

            // Naruszenie tagu / szyfrogramu -> odrzucenie przez uwierzytelniony AES-GCM
            var raw = Convert.FromBase64String(enc1.Substring(UsosAuthService.AuthenticatedFallbackPrefix.Length));
            var tamperedCipher = (byte[])raw.Clone();
            tamperedCipher[^1] ^= 0xFF;
            Assert.Null(UsosAuthService.UnprotectTokenFallback(
                UsosAuthService.AuthenticatedFallbackPrefix + Convert.ToBase64String(tamperedCipher),
                key));

            var tamperedTag = (byte[])raw.Clone();
            tamperedTag[12] ^= 0x01;
            Assert.Null(UsosAuthService.UnprotectTokenFallback(
                UsosAuthService.AuthenticatedFallbackPrefix + Convert.ToBase64String(tamperedTag),
                key));
        }

        [Fact]
        public void UsosAuthService_FallbackEncryption_MigratesLegacyAesCbcPayloadSeamlessly()
        {
            const string secret = "legacy_oauth_access_token_xyz";
            var legacyKey = UsosAuthService.DeriveLegacyMachineFallbackKey("LEGACY_WORKSTATION_01");
            var newKey = UsosAuthService.GenerateFallbackKey();

            // Zbuduj autentyczny stary szyfrogram AES-CBC z prefiksem ENC:
            string legacyEncrypted;
            using (var aes = Aes.Create())
            {
                aes.Key = legacyKey;
                aes.GenerateIV();
                using var encryptor = aes.CreateEncryptor(aes.Key, aes.IV);
                var plainBytes = Encoding.UTF8.GetBytes(secret);
                var cipherBytes = encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);
                var combined = new byte[aes.IV.Length + cipherBytes.Length];
                Buffer.BlockCopy(aes.IV, 0, combined, 0, aes.IV.Length);
                Buffer.BlockCopy(cipherBytes, 0, combined, aes.IV.Length, cipherBytes.Length);
                legacyEncrypted = UsosAuthService.LegacyFallbackPrefix + Convert.ToBase64String(combined);
            }

            string? decrypted = UsosAuthService.UnprotectTokenFallback(legacyEncrypted, newKey, legacyKey, out bool needsMigration);
            Assert.Equal(secret, decrypted);
            Assert.True(needsMigration);

            // Migracja do nowego ENC2: i weryfikacja bez klucza legacy
            string upgraded = UsosAuthService.ProtectTokenFallback(decrypted!, newKey);
            Assert.StartsWith(UsosAuthService.AuthenticatedFallbackPrefix, upgraded);

            string? decryptedUpgraded = UsosAuthService.UnprotectTokenFallback(upgraded, newKey, null, out bool stillNeedsMigration);
            Assert.Equal(secret, decryptedUpgraded);
            Assert.False(stillNeedsMigration);
        }

        [Fact]
        public async Task LocalNetworkCameraServer_StopAndDisposeAsync_DoNotDeadlockOrThrow()
        {
            var server = new LocalNetworkCameraServer();
            server.Stop();
            await server.StopAsync();
            await server.DisposeAsync();
            server.Dispose(); // idempotentne po DisposeAsync
        }

        [Fact]
        public void Stage4Hardening_SourceGuardrails_DisposableHttpAndCancellationWiring()
        {
            string? repoRoot = FindRepositoryRoot();
            Assert.NotNull(repoRoot);

            var apiCs = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Services/UsosApiService.cs"));
            Assert.Contains(": IDisposable", apiCs);
            Assert.Contains("using var request", apiCs);
            Assert.Contains("using (var response", apiCs);
            Assert.Contains("CancellationToken cancellationToken = default", apiCs);

            var authCs = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Services/UsosAuthService.cs"));
            Assert.Contains(": IDisposable", authCs);
            Assert.Contains("OnSessionExpired -=", authCs);
            Assert.Contains("ProtectTokenFallback", authCs);
            Assert.Contains("UnprotectTokenFallback", authCs);

            var schedCore = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Services/Schedule/ScheduleService.Core.cs"));
            Assert.Contains("_diskIoLock.Dispose()", schedCore);
            Assert.Contains("_loadLock.Dispose()", schedCore);

            var fbCore = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Services/Firebase/FirebaseService.Core.cs"));
            Assert.Contains("_subscriptionsPollLock.Dispose()", fbCore);

            var bgSync = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Services/BackgroundSyncService.cs"));
            Assert.Contains("_pollsLock.Dispose()", bgSync);
            Assert.Contains("_usosRefreshLock.Dispose()", bgSync);

            var layout = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Components/Layout/MainLayout.razor"));
            Assert.Contains("GitHubReleaseService.GetLatestReleaseAsync()", layout);
            Assert.DoesNotContain("using var client = new HttpClient", layout);
            var ghRelease = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Services/GitHubReleaseService.cs"));
            Assert.Contains("using var res", ghRelease);
            Assert.Contains("_lock.Dispose()", ghRelease);

            var camServer = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Services/LocalNetworkCameraServer.cs"));
            Assert.DoesNotContain("_lock.Wait()", camServer);

            var cloudSync = File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Services/Schedule/ScheduleService.CloudSync.cs"));
            Assert.Contains("CoalescingAsyncRunner", File.ReadAllText(Path.Combine(repoRoot!, "Portal Studenta/Services/Schedule/ScheduleService.Core.cs")));
            Assert.Contains("SyncCloudEventsAsync(CancellationToken cancellationToken = default)", cloudSync);
        }

        [Fact]
        public void LocalNetworkCameraServer_TryParseHttpRequestHead_ParsesMethodPathAndHeaders()
        {
            Assert.False(LocalNetworkCameraServer.TryParseHttpRequestHead("", out _));

            const string postHeaders =
                "POST /api/upload_whiteboard?v=1 HTTP/1.1\r\n" +
                "Host: 192.168.1.10:5273\r\n" +
                "Content-Length: 1024\r\n" +
                "X-Auth-Token: secret-token-123\r\n" +
                "Content-Type: application/json; charset=utf-8";

            Assert.True(LocalNetworkCameraServer.TryParseHttpRequestHead(postHeaders, out var parsedPost));
            Assert.Equal("POST", parsedPost.Method);
            Assert.Equal("/api/upload_whiteboard", parsedPost.Path);
            Assert.Equal(1024, parsedPost.ContentLength);
            Assert.Equal("secret-token-123", parsedPost.AuthToken);
            Assert.Equal("application/json", parsedPost.ContentType);

            const string getHeaders = "get /api/ping?check=1 HTTP/1.1\r\nHost: localhost";
            Assert.True(LocalNetworkCameraServer.TryParseHttpRequestHead(getHeaders, out var parsedGet));
            Assert.Equal("GET", parsedGet.Method);
            Assert.Equal("/api/ping", parsedGet.Path);
            Assert.Equal(0, parsedGet.ContentLength);
            Assert.Null(parsedGet.AuthToken);
            Assert.Equal("image/jpeg", parsedGet.ContentType);
        }

        [Fact]
        public void LocalNetworkCameraServer_TryExtractPhotoPayload_HandlesJsonBase64RawAndMalformedPayloads()
        {
            var rawSample = new byte[] { 1, 2, 3, 4 };
            var jsonPayload = System.Text.Encoding.UTF8.GetBytes(
                $"{{\"base64\":\"{Convert.ToBase64String(rawSample)}\",\"contentType\":\"image/webp\"}}");

            Assert.True(LocalNetworkCameraServer.TryExtractPhotoPayload(jsonPayload, "application/json", out var decodedBytes, out var decodedType));
            Assert.Equal(rawSample, decodedBytes);
            Assert.Equal("image/webp", decodedType);

            var badJson = System.Text.Encoding.UTF8.GetBytes("{not valid json");
            Assert.False(LocalNetworkCameraServer.TryExtractPhotoPayload(badJson, "application/json", out _, out _));

            var badBase64Json = System.Text.Encoding.UTF8.GetBytes("{\"base64\":\"%%%invalid%%%\"}");
            Assert.False(LocalNetworkCameraServer.TryExtractPhotoPayload(badBase64Json, "application/json", out _, out _));

            Assert.True(LocalNetworkCameraServer.TryExtractPhotoPayload(rawSample, "image/png", out var rawOut, out var rawType));
            Assert.Equal(rawSample, rawOut);
            Assert.Equal("image/png", rawType);
        }

        [Theory]
        [InlineData("https://0.0.0.0/", true)]
        [InlineData("https://0.0.0.0/notes", true)]
        [InlineData("app://0.0.0.0/", true)]
        [InlineData("app://0.0.0.0/index.html", true)]
        [InlineData("HTTPS://0.0.0.0/", true)]
        [InlineData("http://0.0.0.0/", false)]
        [InlineData("https://127.0.0.1/", false)]
        [InlineData("https://example.com/", false)]
        [InlineData("https://0.0.0.0.evil.com/", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void WebViewPermissionHelper_IsTrustedBlazorOrigin_AllowsOnlyLocalBlazorOrigin(string? url, bool expected)
        {
            Assert.Equal(expected, WebViewPermissionHelper.IsTrustedBlazorOrigin(url));
        }

        [Fact]
        public void WebViewPermissionHelper_IsTrustedBlazorOrigin_SchemeAndHostOverload()
        {
            Assert.True(WebViewPermissionHelper.IsTrustedBlazorOrigin("https", "0.0.0.0"));
            Assert.True(WebViewPermissionHelper.IsTrustedBlazorOrigin("app", "0.0.0.0"));
            Assert.False(WebViewPermissionHelper.IsTrustedBlazorOrigin("http", "0.0.0.0"));
            Assert.False(WebViewPermissionHelper.IsTrustedBlazorOrigin("https", "localhost"));
            Assert.False(WebViewPermissionHelper.IsTrustedBlazorOrigin(null, "0.0.0.0"));
        }

        private static string? FindRepositoryRoot()
        {
            var candidates = new[]
            {
                Directory.GetCurrentDirectory(),
                AppDomain.CurrentDomain.BaseDirectory
            };

            foreach (var start in candidates)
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

            return null;
        }
    }
}
