using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Portal_Studenta.Services;
using Xunit;

namespace PortalStudenta.Tests
{
    public class FirebaseAuthAndSecurityStage2Tests
    {
        private sealed class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

            public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
            {
                _handler = handler;
            }

            public int CallCount => _callCount;
            private int _callCount;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _callCount);
                return Task.FromResult(_handler(request));
            }
        }

        private static string CreateFakeJwt(object payloadObj)
        {
            static string Base64Url(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
                .Replace('+', '-').Replace('/', '_').TrimEnd('=');

            return $"{Base64Url("{\"alg\":\"RS256\",\"typ\":\"JWT\"}")}.{Base64Url(JsonSerializer.Serialize(payloadObj))}.sig";
        }

        // --- 1. TESTY FirebaseAuthService ---

        [Fact]
        public async Task SignInWithCustomTokenAsync_CachesIdTokenWith60SecondBuffer_AndReadsFromMemory()
        {
            var now = new DateTime(2026, 11, 25, 18, 0, 0, DateTimeKind.Utc);
            var storage = new Dictionary<string, string?>(StringComparer.Ordinal);
            var customJwt = CreateFakeJwt(new { uid = "312345" });

            var handler = new StubHttpMessageHandler(req =>
            {
                Assert.Equal(HttpMethod.Post, req.Method);
                Assert.Contains("identitytoolkit.googleapis.com/v1/accounts:signInWithCustomToken?key=web_api_key_123", req.RequestUri!.ToString());
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                Assert.Contains(customJwt, body);
                Assert.Contains("returnSecureToken", body);

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        idToken = "fb_id_token_abc",
                        refreshToken = "fb_refresh_xyz",
                        expiresIn = "3600"
                    }), Encoding.UTF8, "application/json")
                };
            });

            using var httpClient = new HttpClient(handler);
            using var authService = new FirebaseAuthService(
                httpClient,
                usosTokenProvider: () => Task.FromResult<(string?, string?)>((null, null)),
                proxyBaseUrlProvider: () => "",
                firebaseWebApiKeyProvider: () => "web_api_key_123",
                storageGet: key => storage.TryGetValue(key, out var val) ? val : null,
                storageSet: (key, val) => storage[key] = val,
                storageRemove: key => storage.Remove(key),
                utcNowProvider: () => now);

            var idToken = await authService.SignInWithCustomTokenAsync(customJwt, "web_api_key_123");

            Assert.Equal("fb_id_token_abc", idToken);
            Assert.Equal("312345", authService.CurrentUid);
            Assert.Equal(now.AddSeconds(3540), authService.ExpiresAtUtc);
            Assert.True(authService.HasValidCachedToken);
            Assert.Equal(1, handler.CallCount);

            // Kolejne odczyty przed upływem bufora 60s zwracają token z pamięci RAM bez zapytań sieciowych
            now = now.AddMinutes(58);
            var cachedToken = await authService.GetValidIdTokenAsync();
            Assert.Equal("fb_id_token_abc", cachedToken);
            Assert.Equal(1, handler.CallCount);

            // IdToken ani RefreshToken nie mogą być zapisane otwartym tekstem w Preferences
            Assert.False(storage.ContainsKey("fb_auth_id_token"));
            Assert.False(storage.ContainsKey("fb_auth_refresh_token"));
            Assert.False(storage.ContainsKey("fb_auth_expires_at_utc"));

            // Nowa instancja serwisu przywraca jedynie uid i nie ładuje tokena z Preferences
            using var restoredService = new FirebaseAuthService(
                httpClient,
                storageGet: key => storage.TryGetValue(key, out var val) ? val : null,
                storageSet: (key, val) => storage[key] = val,
                storageRemove: key => storage.Remove(key),
                utcNowProvider: () => now);
            Assert.False(restoredService.HasValidCachedToken);
            Assert.Null(await restoredService.GetValidIdTokenAsync());
            Assert.Equal("312345", restoredService.CurrentUid);
            Assert.Equal(1, handler.CallCount);

            // Wylogowanie czyści pamięć i storage
            restoredService.SignOut();
            Assert.False(restoredService.HasValidCachedToken);
            Assert.Null(restoredService.CurrentUid);
            Assert.Empty(storage);
        }

        [Fact]
        public async Task GetValidIdTokenAsync_RefreshesViaWorkerAndCoalescesConcurrentCalls()
        {
            var now = new DateTime(2026, 11, 25, 18, 0, 0, DateTimeKind.Utc);
            var storage = new Dictionary<string, string?>(StringComparer.Ordinal);
            int workerCalls = 0;
            int identityCalls = 0;

            var handler = new StubHttpMessageHandler(req =>
            {
                var uri = req.RequestUri!.ToString();
                if (uri.StartsWith("https://uniavio-proxy.workers.dev/firebase/token", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref workerCalls);
                    var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                    Assert.Contains("usos_tok", body);
                    Assert.Contains("usos_sec", body);

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new
                        {
                            customToken = CreateFakeJwt(new { uid = "312345" }),
                            uid = "312345",
                            usosId = "9001"
                        }), Encoding.UTF8, "application/json")
                    };
                }

                if (uri.Contains("identitytoolkit.googleapis.com", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref identityCalls);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new
                        {
                            idToken = "fresh_id_token_999",
                            refreshToken = "fresh_refresh",
                            expiresIn = 3600
                        }), Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var httpClient = new HttpClient(handler);
            using var authService = new FirebaseAuthService(
                httpClient,
                usosTokenProvider: async () =>
                {
                    await Task.Delay(15);
                    return ("usos_tok", "usos_sec");
                },
                proxyBaseUrlProvider: () => "https://uniavio-proxy.workers.dev/",
                firebaseWebApiKeyProvider: () => "api_key_xyz",
                storageGet: key => storage.TryGetValue(key, out var val) ? val : null,
                storageSet: (key, val) => storage[key] = val,
                storageRemove: key => storage.Remove(key),
                utcNowProvider: () => now);

            var tasks = new Task<string?>[8];
            for (int i = 0; i < tasks.Length; i++)
            {
                tasks[i] = authService.GetValidIdTokenAsync();
            }

            var results = await Task.WhenAll(tasks);

            Assert.All(results, r => Assert.Equal("fresh_id_token_999", r));
            Assert.Equal(1, workerCalls);
            Assert.Equal(1, identityCalls);
        }

        [Fact]
        public async Task SignInWithCustomTokenAsync_HttpErrorOrNetworkFailure_ReturnsNullSafely()
        {
            var errorHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
            using (var httpClient = new HttpClient(errorHandler))
            using (var authService = new FirebaseAuthService(httpClient))
            {
                Assert.Null(await authService.SignInWithCustomTokenAsync("fake.jwt.sig", "key"));
            }

            var offlineHandler = new StubHttpMessageHandler(_ => throw new HttpRequestException("Offline"));
            using (var httpClient = new HttpClient(offlineHandler))
            using (var authService = new FirebaseAuthService(httpClient))
            {
                Assert.Null(await authService.SignInWithCustomTokenAsync("fake.jwt.sig", "key"));
                Assert.False(authService.HasValidCachedToken);
            }
        }

        // --- 2. TESTY SYNCHRONIZACJI MAP RÓL W FirebaseGroup ---

        [Fact]
        public void FirebaseGroup_NormalizeRolesFromCloud_MigratesLegacyListsToMaps()
        {
            var group = new FirebaseGroup
            {
                OwnerId = "312345",
                Admins = new List<string> { "312345", "111.222", "312345" },
                Starostas = new List<string> { "312345", "444/555" },
                AdminMap = null!,
                StarostaMap = new Dictionary<string, bool> { ["999999"] = false, ["777888"] = true }
            };

            group.NormalizeRolesFromCloud();

            Assert.True(group.AdminMap["312345"]);
            Assert.True(group.AdminMap["111_222"]);
            Assert.Equal(2, group.Admins.Count);

            Assert.True(group.StarostaMap["312345"]);
            Assert.True(group.StarostaMap["444_555"]);
            Assert.True(group.StarostaMap["777888"]);
            Assert.False(group.StarostaMap.ContainsKey("999999"));
            Assert.Contains("777888", group.Starostas);
        }

        [Fact]
        public void FirebaseGroup_RoleMutations_KeepListsAndMapsSynchronized()
        {
            var group = new FirebaseGroup
            {
                OwnerId = "owner_1",
                Admins = new List<string> { "owner_1" },
                Starostas = new List<string> { "owner_1" }
            };
            group.SyncRoleMapsFromLists();

            Assert.True(group.AddAdmin("200.300"));
            Assert.False(group.AddAdmin("200.300")); // duplikat
            Assert.True(group.HasAdmin("200.300"));
            Assert.True(group.AdminMap["200_300"]);

            Assert.True(group.AddStarosta("300/400"));
            Assert.True(group.HasStarosta("300/400"));
            Assert.True(group.StarostaMap["300_400"]);

            Assert.True(group.RemoveAdmin("200.300"));
            Assert.False(group.HasAdmin("200.300"));
            Assert.False(group.AdminMap.ContainsKey("200_300"));

            Assert.True(group.RemoveMemberFromAllRoles(new[] { "owner_1", "300/400" }));
            Assert.Empty(group.Admins);
            Assert.Empty(group.Starostas);
            Assert.Empty(group.AdminMap);
            Assert.Empty(group.StarostaMap);
        }

        // --- 3. TESTY NAPRAWY WALIDACJI CERTYFIKATÓW SSL W UsosAuthService ---

        [Fact]
        public void ValidateUsosServerCertificate_RejectsSelfSignedPolslCertOnSslErrors_AcceptsOnlyNone()
        {
            using var rsa = RSA.Create(2048);
            var certReq = new CertificateRequest("CN=usosapi.polsl.pl", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var spoofedCert = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

            Assert.False(UsosAuthService.ValidateUsosServerCertificate(new object(), spoofedCert, null, SslPolicyErrors.RemoteCertificateChainErrors));
            Assert.False(UsosAuthService.ValidateUsosServerCertificate(new object(), spoofedCert, null, SslPolicyErrors.RemoteCertificateNameMismatch));
            Assert.False(UsosAuthService.ValidateUsosServerCertificate(new object(), spoofedCert, null, SslPolicyErrors.RemoteCertificateNotAvailable));
            Assert.True(UsosAuthService.ValidateUsosServerCertificate(new object(), spoofedCert, null, SslPolicyErrors.None));

            using var handler = UsosAuthService.CreateUsosHttpHandler();
            Assert.NotNull(handler.SslOptions.RemoteCertificateValidationCallback);
            Assert.Equal(SslProtocols.Tls12 | SslProtocols.Tls13, handler.SslOptions.EnabledSslProtocols);
        }

        // --- 4. TESTY KONFIGURACJI UsosSecrets ---

        [Fact]
        public void UsosSecrets_NormalizesProxyUrlAndFirebaseWebApiKey()
        {
            string prevProxy = UsosSecrets.OAuthProxyBaseUrl;
            string prevKey = UsosSecrets.FirebaseWebApiKey;
            try
            {
                UsosSecrets.OAuthProxyBaseUrl = "  https://uniavio-auth-proxy.example.workers.dev///  ";
                UsosSecrets.FirebaseWebApiKey = "  AIzaSyTestKey123  ";

                Assert.Equal("https://uniavio-auth-proxy.example.workers.dev", UsosSecrets.OAuthProxyBaseUrl);
                Assert.True(UsosSecrets.IsProxyConfigured);
                Assert.Equal("AIzaSyTestKey123", UsosSecrets.FirebaseWebApiKey);

                UsosSecrets.OAuthProxyBaseUrl = "   ";
                Assert.Equal(string.Empty, UsosSecrets.OAuthProxyBaseUrl);
                Assert.False(UsosSecrets.IsProxyConfigured);
            }
            finally
            {
                UsosSecrets.OAuthProxyBaseUrl = prevProxy;
                UsosSecrets.FirebaseWebApiKey = prevKey;
            }
        }
    }
}
