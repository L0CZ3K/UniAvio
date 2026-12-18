using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Zarządza sesją Firebase Authentication (wymiana Custom Tokena z Workera na idToken oraz jego bezpieczne odświeżanie).
    /// </summary>
    public sealed class FirebaseAuthService : IDisposable
    {
        private const string IdTokenPrefKey = "fb_auth_id_token";
        private const string RefreshTokenPrefKey = "fb_auth_refresh_token";
        private const string ExpiresAtPrefKey = "fb_auth_expires_at_utc";
        private const string UidPrefKey = "fb_auth_uid";
        private const int ExpiryBufferSeconds = 60;
        private const int DefaultExpiresInSeconds = 3600;

        private readonly HttpClient _httpClient;
        private readonly bool _ownsHttpClient;
        private readonly Func<Task<(string? accessToken, string? accessTokenSecret)>> _usosTokenProvider;
        private readonly Func<string> _proxyBaseUrlProvider;
        private readonly Func<string> _firebaseWebApiKeyProvider;
        private readonly Func<string, string?> _storageGet;
        private readonly Action<string, string?> _storageSet;
        private readonly Action<string> _storageRemove;
        private readonly Func<DateTime> _utcNowProvider;
        private readonly Func<string> _universityCodeProvider;

        private readonly object _stateLock = new();
        private readonly SemaphoreSlim _refreshLock = new(1, 1);

        private string? _idToken;
        private DateTime _expiresAtUtc = DateTime.MinValue;
        private string? _uid;
        private bool _disposed;

        public string? CurrentUid
        {
            get
            {
                lock (_stateLock)
                {
                    return _uid;
                }
            }
        }

        public DateTime ExpiresAtUtc
        {
            get
            {
                lock (_stateLock)
                {
                    return _expiresAtUtc;
                }
            }
        }

        public bool HasValidCachedToken
        {
            get
            {
                lock (_stateLock)
                {
                    return !string.IsNullOrEmpty(_idToken) && _utcNowProvider() < _expiresAtUtc;
                }
            }
        }

        public FirebaseAuthService()
            : this(
                CreateDefaultHttpClient(),
                CreateDefaultUsosTokenProvider(),
                () => UsosSecrets.OAuthProxyBaseUrl,
                () => UsosSecrets.FirebaseWebApiKey,
                CreateDefaultStorageGet(),
                CreateDefaultStorageSet(),
                CreateDefaultStorageRemove(),
                () => DateTime.UtcNow,
                CreateDefaultUniversityCodeProvider(),
                ownsHttpClient: true)
        {
        }

#if !TEST_PROJECT
        public FirebaseAuthService(UniversityService universityService)
            : this(
                CreateDefaultHttpClient(),
                CreateDefaultUsosTokenProvider(),
                () => UsosSecrets.OAuthProxyBaseUrl,
                () => UsosSecrets.FirebaseWebApiKey,
                CreateDefaultStorageGet(),
                CreateDefaultStorageSet(),
                CreateDefaultStorageRemove(),
                () => DateTime.UtcNow,
                CreateDefaultUniversityCodeProvider(universityService),
                ownsHttpClient: true)
        {
        }
#endif

        public FirebaseAuthService(
            HttpClient httpClient,
            Func<Task<(string? accessToken, string? accessTokenSecret)>>? usosTokenProvider = null,
            Func<string>? proxyBaseUrlProvider = null,
            Func<string>? firebaseWebApiKeyProvider = null,
            Func<string, string?>? storageGet = null,
            Action<string, string?>? storageSet = null,
            Action<string>? storageRemove = null,
            Func<DateTime>? utcNowProvider = null,
            Func<string>? universityCodeProvider = null)
            : this(
                httpClient ?? throw new ArgumentNullException(nameof(httpClient)),
                usosTokenProvider ?? CreateDefaultUsosTokenProvider(),
                proxyBaseUrlProvider ?? (() => UsosSecrets.OAuthProxyBaseUrl),
                firebaseWebApiKeyProvider ?? (() => UsosSecrets.FirebaseWebApiKey),
                storageGet ?? CreateDefaultStorageGet(),
                storageSet ?? CreateDefaultStorageSet(),
                storageRemove ?? CreateDefaultStorageRemove(),
                utcNowProvider ?? (() => DateTime.UtcNow),
                universityCodeProvider ?? CreateDefaultUniversityCodeProvider(),
                ownsHttpClient: false)
        {
        }

        private FirebaseAuthService(
            HttpClient httpClient,
            Func<Task<(string? accessToken, string? accessTokenSecret)>> usosTokenProvider,
            Func<string> proxyBaseUrlProvider,
            Func<string> firebaseWebApiKeyProvider,
            Func<string, string?> storageGet,
            Action<string, string?> storageSet,
            Action<string> storageRemove,
            Func<DateTime> utcNowProvider,
            Func<string> universityCodeProvider,
            bool ownsHttpClient)
        {
            _httpClient = httpClient;
            _ownsHttpClient = ownsHttpClient;
            _usosTokenProvider = usosTokenProvider;
            _proxyBaseUrlProvider = proxyBaseUrlProvider;
            _firebaseWebApiKeyProvider = firebaseWebApiKeyProvider;
            _storageGet = storageGet;
            _storageSet = storageSet;
            _storageRemove = storageRemove;
            _utcNowProvider = utcNowProvider;
            _universityCodeProvider = universityCodeProvider;

            LoadCachedSession();
        }

        private static HttpClient CreateDefaultHttpClient()
        {
#if !TEST_PROJECT
            return UsosAuthService.CreateUsosHttpClient();
#else
            return new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
#endif
        }

        private static Func<Task<(string? accessToken, string? accessTokenSecret)>> CreateDefaultUsosTokenProvider()
        {
#if !TEST_PROJECT
            return async () =>
            {
                var token = await UsosAuthService.GetTokenAsync("usos_access_token");
                var secret = await UsosAuthService.GetTokenAsync("usos_access_token_secret");
                return (token, secret);
            };
#else
            return () => Task.FromResult<(string?, string?)>((null, null));
#endif
        }

        private static Func<string, string?> CreateDefaultStorageGet()
        {
#if !TEST_PROJECT
            return key =>
            {
                try
                {
                    return Microsoft.Maui.Storage.Preferences.Default.Get<string?>(key, null);
                }
                catch
                {
                    return null;
                }
            };
#else
            var mem = new Dictionary<string, string?>(StringComparer.Ordinal);
            return key => mem.TryGetValue(key, out var val) ? val : null;
#endif
        }

        private static Action<string, string?> CreateDefaultStorageSet()
        {
#if !TEST_PROJECT
            return (key, value) =>
            {
                try
                {
                    if (value == null)
                    {
                        Microsoft.Maui.Storage.Preferences.Default.Remove(key);
                    }
                    else
                    {
                        Microsoft.Maui.Storage.Preferences.Default.Set(key, value);
                    }
                }
                catch { }
            };
#else
            return (_, _) => { };
#endif
        }

        private static Action<string> CreateDefaultStorageRemove()
        {
#if !TEST_PROJECT
            return key =>
            {
                try
                {
                    Microsoft.Maui.Storage.Preferences.Default.Remove(key);
                }
                catch { }
            };
#else
            return _ => { };
#endif
        }

        private static Func<string> CreateDefaultUniversityCodeProvider(
#if !TEST_PROJECT
            UniversityService? universityService = null
#endif
        )
        {
#if !TEST_PROJECT
            return () =>
            {
                try
                {
                    var code = universityService != null
                        ? universityService.GetSelectedUniversity().Code
                        : Microsoft.Maui.Storage.Preferences.Default.Get("selected_university_code", UniversityHealthLogic.AvailableUniversities[0].Code);
                    return string.IsNullOrWhiteSpace(code)
                        ? UniversityHealthLogic.AvailableUniversities[0].Code.ToLowerInvariant()
                        : code.Trim().ToLowerInvariant();
                }
                catch
                {
                    return UniversityHealthLogic.AvailableUniversities[0].Code.ToLowerInvariant();
                }
            };
#else
            return () => UniversityHealthLogic.AvailableUniversities[0].Code.ToLowerInvariant();
#endif
        }

        private void LoadCachedSession()
        {
            try
            {
                // Usuń ewentualne historyczne tokeny zapisane wcześniej jawnym tekstem w Preferences
                SafeStorageRemove(IdTokenPrefKey);
                SafeStorageRemove(RefreshTokenPrefKey);
                SafeStorageRemove(ExpiresAtPrefKey);

                var cachedUid = _storageGet(UidPrefKey);
                if (!string.IsNullOrWhiteSpace(cachedUid))
                {
                    lock (_stateLock)
                    {
                        _uid = cachedUid.Trim();
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Wymienia Firebase Custom Token na idToken sesji przez Identity Toolkit API.
        /// </summary>
        public Task<string?> SignInWithCustomTokenAsync(string customToken, string firebaseWebApiKey)
        {
            return SignInWithCustomTokenAsync(customToken, firebaseWebApiKey, explicitUid: null);
        }

        /// <summary>
        /// Wymienia Firebase Custom Token na idToken sesji z opcjonalnym jawnym identyfikatorem uid.
        /// </summary>
        public async Task<string?> SignInWithCustomTokenAsync(string customToken, string firebaseWebApiKey, string? explicitUid)
        {
            if (string.IsNullOrWhiteSpace(customToken) || string.IsNullOrWhiteSpace(firebaseWebApiKey))
            {
                return null;
            }

            try
            {
                var requestUrl = $"https://identitytoolkit.googleapis.com/v1/accounts:signInWithCustomToken?key={Uri.EscapeDataString(firebaseWebApiKey.Trim())}";
                var payloadJson = JsonSerializer.Serialize(new
                {
                    token = customToken.Trim(),
                    returnSecureToken = true
                });

                using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl)
                {
                    Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
                };

                using var response = await _httpClient.SendAsync(request).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    Console.WriteLine($"[FirebaseAuthService] Wymiana Custom Token nie powiodła się (HTTP {(int)response.StatusCode}).");
                    return null;
                }

                var responseJson = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(responseJson))
                {
                    return null;
                }

                using var doc = JsonDocument.Parse(responseJson);
                var root = doc.RootElement;

                string? idToken = root.TryGetProperty("idToken", out var idTokenEl) && idTokenEl.ValueKind == JsonValueKind.String
                    ? idTokenEl.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(idToken))
                {
                    return null;
                }

                int expiresInSeconds = ParseExpiresInSeconds(root);
                var expiresAtUtc = _utcNowProvider().AddSeconds(Math.Max(0, expiresInSeconds - ExpiryBufferSeconds));

                string? resolvedUid = !string.IsNullOrWhiteSpace(explicitUid)
                    ? explicitUid.Trim()
                    : (ExtractUidFromJwt(customToken) ?? ExtractUidFromJwt(idToken));

                var trimmedIdToken = idToken.Trim();

                lock (_stateLock)
                {
                    _idToken = trimmedIdToken;
                    _expiresAtUtc = expiresAtUtc;
                    _uid = resolvedUid;
                }

                // Trzymaj fb_auth_id_token wyłącznie w pamięci RAM i wyczyść legacy wpisy w Preferences
                SafeStorageRemove(IdTokenPrefKey);
                SafeStorageRemove(RefreshTokenPrefKey);
                SafeStorageRemove(ExpiresAtPrefKey);

                if (resolvedUid != null) SafeStorageSet(UidPrefKey, resolvedUid);
                else SafeStorageRemove(UidPrefKey);

                return trimmedIdToken;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseAuthService] Błąd wymiany Custom Token: {ex.GetType().Name}");
                return null;
            }
        }

        /// <summary>
        /// Wywołuje endpoint Workera POST /firebase/token z tokenami USOS, a następnie loguje użytkownika do Firebase Auth.
        /// </summary>
        public async Task<string?> ExchangeUsosTokensAsync(
            string usosAccessToken,
            string usosAccessTokenSecret,
            string universityCode = "polsl")
        {
            if (string.IsNullOrWhiteSpace(usosAccessToken) || string.IsNullOrWhiteSpace(usosAccessTokenSecret))
            {
                return null;
            }

            var proxyBaseUrl = (_proxyBaseUrlProvider() ?? string.Empty).Trim().TrimEnd('/');
            var webApiKey = (_firebaseWebApiKeyProvider() ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(proxyBaseUrl) || string.IsNullOrEmpty(webApiKey))
            {
                return null;
            }

            try
            {
                var normalizedUni = string.IsNullOrWhiteSpace(universityCode)
                    ? "polsl"
                    : universityCode.Trim().ToLowerInvariant();

                var payloadJson = JsonSerializer.Serialize(new
                {
                    uni = normalizedUni,
                    token = usosAccessToken.Trim(),
                    tokenSecret = usosAccessTokenSecret.Trim()
                });

                using var request = new HttpRequestMessage(HttpMethod.Post, $"{proxyBaseUrl}/firebase/token")
                {
                    Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
                };

                using var response = await _httpClient.SendAsync(request).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    Console.WriteLine($"[FirebaseAuthService] Worker /firebase/token zwrócił HTTP {(int)response.StatusCode}.");
                    return null;
                }

                var responseJson = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(responseJson))
                {
                    return null;
                }

                using var doc = JsonDocument.Parse(responseJson);
                var root = doc.RootElement;

                string? customToken = root.TryGetProperty("customToken", out var ctEl) && ctEl.ValueKind == JsonValueKind.String
                    ? ctEl.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(customToken))
                {
                    return null;
                }

                string? uid = root.TryGetProperty("uid", out var uidEl) && uidEl.ValueKind == JsonValueKind.String
                    ? uidEl.GetString()
                    : null;

                return await SignInWithCustomTokenAsync(customToken, webApiKey, uid).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseAuthService] Błąd pobierania Custom Token z Workera: {ex.GetType().Name}");
                return null;
            }
        }

        /// <summary>
        /// Zwraca ważny idToken Firebase z pamięci albo automatycznie odświeża go przez Workera i tokeny USOS.
        /// W trybie offline zwraca null bez rzucania wyjątku.
        /// </summary>
        public async Task<string?> GetValidIdTokenAsync()
        {
            if (_disposed) return null;

            lock (_stateLock)
            {
                if (!string.IsNullOrEmpty(_idToken) && _utcNowProvider() < _expiresAtUtc)
                {
                    return _idToken;
                }
            }

            await _refreshLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) return null;

                lock (_stateLock)
                {
                    if (!string.IsNullOrEmpty(_idToken) && _utcNowProvider() < _expiresAtUtc)
                    {
                        return _idToken;
                    }
                }

                var proxyBaseUrl = (_proxyBaseUrlProvider() ?? string.Empty).Trim().TrimEnd('/');
                var webApiKey = (_firebaseWebApiKeyProvider() ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(proxyBaseUrl) || string.IsNullOrEmpty(webApiKey))
                {
                    return null;
                }

                var (usosToken, usosSecret) = await _usosTokenProvider().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(usosToken) || string.IsNullOrWhiteSpace(usosSecret))
                {
                    return null;
                }

                var activeUniversityCode = (_universityCodeProvider() ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(activeUniversityCode))
                {
                    activeUniversityCode = UniversityHealthLogic.AvailableUniversities[0].Code.ToLowerInvariant();
                }

                return await ExchangeUsosTokensAsync(usosToken, usosSecret, activeUniversityCode).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseAuthService] Błąd odświeżania idToken: {ex.GetType().Name}");
                return null;
            }
            finally
            {
                if (!_disposed)
                {
                    _refreshLock.Release();
                }
            }
        }

        public void SignOut()
        {
            lock (_stateLock)
            {
                _idToken = null;
                _expiresAtUtc = DateTime.MinValue;
                _uid = null;
            }

            SafeStorageRemove(IdTokenPrefKey);
            SafeStorageRemove(RefreshTokenPrefKey);
            SafeStorageRemove(ExpiresAtPrefKey);
            SafeStorageRemove(UidPrefKey);
        }

        private void SafeStorageSet(string key, string value)
        {
            try
            {
                _storageSet(key, value);
            }
            catch { }
        }

        private void SafeStorageRemove(string key)
        {
            try
            {
                _storageRemove(key);
            }
            catch { }
        }

        private static int ParseExpiresInSeconds(JsonElement root)
        {
            if (root.TryGetProperty("expiresIn", out var expEl))
            {
                if (expEl.ValueKind == JsonValueKind.Number && expEl.TryGetInt32(out int numVal) && numVal > 0)
                {
                    return numVal;
                }
                if (expEl.ValueKind == JsonValueKind.String
                    && int.TryParse(expEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int strVal)
                    && strVal > 0)
                {
                    return strVal;
                }
            }
            return DefaultExpiresInSeconds;
        }

        private static string? ExtractUidFromJwt(string? jwt)
        {
            if (string.IsNullOrWhiteSpace(jwt)) return null;
            try
            {
                var parts = jwt.Split('.');
                if (parts.Length < 2) return null;

                var payloadB64 = parts[1].Replace('-', '+').Replace('_', '/');
                int padLen = (4 - (payloadB64.Length % 4)) % 4;
                if (padLen > 0) payloadB64 = payloadB64 + new string('=', padLen);

                var payloadBytes = Convert.FromBase64String(payloadB64);
                using var doc = JsonDocument.Parse(payloadBytes);
                var root = doc.RootElement;

                foreach (var propName in new[] { "uid", "user_id", "sub" })
                {
                    if (root.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String)
                    {
                        var val = el.GetString();
                        if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
                    }
                }
            }
            catch { }
            return null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _refreshLock.Dispose();
            if (_ownsHttpClient)
            {
                _httpClient.Dispose();
            }
        }
    }
}
