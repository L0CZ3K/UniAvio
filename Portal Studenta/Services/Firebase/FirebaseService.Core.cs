using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Firebase.Database;
using Firebase.Database.Query;
using Microsoft.Maui.Storage;

namespace Portal_Studenta.Services
{
    public partial class FirebaseService : IDisposable, IFirebaseNoteSync
    {
        private const string DatabaseUrl = "https://uniavio-default-rtdb.europe-west1.firebasedatabase.app/";
        private static readonly HttpClient _restClient = new() { Timeout = TimeSpan.FromSeconds(20) };

        private sealed record MembershipSubscription(string AlbumNumber, Action<UserMembership?> OnUpdated);
        private sealed record DeletionSubscription(string Key, string AlbumNumber, DateTime? SessionStartedAt, Action OnDeleted);

        private readonly FirebaseClient _firebase;
        private readonly FirebaseAuthService? _authService;
        private readonly Dictionary<string, MembershipSubscription> _membershipSubscriptions = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DeletionSubscription> _deletionSubscriptions = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<Func<CancellationToken, Task>> _reactivePollCallbacks = new();
        private readonly SemaphoreSlim _subscriptionsPollLock = new(1, 1);
        private int _disposed;

        public string? AuthenticatedUid => _authService?.CurrentUid;

        public FirebaseService(FirebaseAuthService? authService = null)
        {
            _authService = authService;
            _firebase = new FirebaseClient(
                DatabaseUrl,
                new FirebaseOptions
                {
                    AuthTokenAsyncFactory = async () =>
                    {
                        if (_authService == null) return string.Empty;
                        return await _authService.GetValidIdTokenAsync() ?? string.Empty;
                    },
                    HttpClientFactory = new StripEmptyAuthHttpClientFactory()
                });
        }

        /// <summary>
        /// Usuwa pusty parametr ?auth= z URI przed wysłaniem zapytania do RTDB (FirebaseDatabase.net dokleja ?auth= nawet gdy fabryka zwraca null/empty).
        /// </summary>
        public static Uri StripEmptyAuthFromUri(Uri uri)
        {
            var query = uri.Query;
            if (string.IsNullOrEmpty(query) || !query.Contains("auth=", StringComparison.Ordinal))
            {
                return uri;
            }

            var rawParams = query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            var kept = new List<string>(rawParams.Length);
            bool modified = false;

            foreach (var param in rawParams)
            {
                if (param.Equals("auth=", StringComparison.Ordinal))
                {
                    modified = true;
                    continue;
                }
                kept.Add(param);
            }

            if (!modified)
            {
                return uri;
            }

            var builder = new UriBuilder(uri)
            {
                Query = kept.Count > 0 ? string.Join("&", kept) : string.Empty
            };
            return builder.Uri;
        }

        private sealed class StripEmptyAuthHttpClientFactory : Firebase.IHttpClientFactory
        {
            private static readonly SocketsHttpHandler SharedHandler = new()
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                AutomaticDecompression = System.Net.DecompressionMethods.All
            };

            public Firebase.IHttpClientProxy GetHttpClient(TimeSpan? timeout)
            {
                var client = new HttpClient(new StripEmptyAuthHandler(), disposeHandler: true);
                if (timeout.HasValue)
                {
                    client.Timeout = timeout.Value;
                }
                return new SimpleHttpClientProxy(client);
            }

            private sealed class StripEmptyAuthHandler : DelegatingHandler
            {
                public StripEmptyAuthHandler() : base(SharedHandler) { }

                protected override void Dispose(bool disposing)
                {
                    // Współdzielony SocketsHttpHandler nie jest zwalniany po pojedynczym żądaniu
                }

                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                {
                    if (request.RequestUri != null)
                    {
                        request.RequestUri = StripEmptyAuthFromUri(request.RequestUri);
                    }
                    return base.SendAsync(request, cancellationToken);
                }
            }

            private sealed class SimpleHttpClientProxy : Firebase.IHttpClientProxy
            {
                private readonly HttpClient _client;
                public SimpleHttpClientProxy(HttpClient client) => _client = client;
                public HttpClient GetHttpClient() => _client;
                public void Dispose() => _client.Dispose();
            }
        }

        // --- ZDALNA KONFIGURACJA USOS Z FIREBASE ---

        /// <summary>
        /// Pobiera zdalną konfigurację kluczy USOS API z węzła app_config/usos/{kod_uczelni} (np. polsl, pw) w Firebase Realtime Database.
        /// Jeśli klucze są dostępne, aktualizuje UsosSecrets w pamięci oraz zapisuje je do lokalnej pamięci podręcznej (Preferences).
        /// </summary>
        public async Task<bool> SyncUsosConfigAsync(string? universityCode = null)
        {
            var code = !string.IsNullOrWhiteSpace(universityCode)
                ? SanitizeKey(universityCode).ToLowerInvariant()
                : "polsl";

            // 1. Sprawdź lokalną pamięć podręczną Preferences na wypadek braku sieci (bez przechowywania ConsumerSecret)
            try
            {
                Preferences.Default.Remove($"cached_usos_secret_{code}");
                var cachedKey = Preferences.Default.Get($"cached_usos_key_{code}", string.Empty);
                var cachedProxy = Preferences.Default.Get($"cached_usos_proxy_{code}", string.Empty);
                var cachedFirebaseApiKey = Preferences.Default.Get("cached_firebase_web_api_key", string.Empty);

                if (!string.IsNullOrWhiteSpace(cachedKey) && (UsosSecrets.ConsumerKey == "DUMMY_CONSUMER_KEY" || string.IsNullOrWhiteSpace(UsosSecrets.ConsumerKey)))
                {
                    UsosSecrets.ConsumerKey = cachedKey;
                }

                if (string.IsNullOrWhiteSpace(UsosSecrets.OAuthProxyBaseUrl) && !string.IsNullOrWhiteSpace(cachedProxy))
                {
                    UsosSecrets.OAuthProxyBaseUrl = cachedProxy;
                    if (string.IsNullOrWhiteSpace(UsosSecrets.OAuthProxyBaseUrl))
                    {
                        Preferences.Default.Remove($"cached_usos_proxy_{code}");
                    }
                }

                if (string.IsNullOrWhiteSpace(UsosSecrets.FirebaseWebApiKey) && !string.IsNullOrWhiteSpace(cachedFirebaseApiKey))
                {
                    UsosSecrets.FirebaseWebApiKey = cachedFirebaseApiKey;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[FirebaseService] Błąd odczytu lokalnej pamięci podręcznej USOS ({code}): {FormatFirebaseError(ex)}");
            }

            // 2. Pobierz najnowszą konfigurację online z Firebase
            try
            {
                // Najpierw spróbuj z podfolderu uczelni (np. app_config/usos/polsl)
                var config = await _firebase
                    .Child("app_config")
                    .Child("usos")
                    .Child(code)
                    .OnceSingleAsync<UsosRemoteConfig>();

                // Fallback: sprawdź bezpośrednio app_config/usos
                if (config == null || (string.IsNullOrWhiteSpace(config.ConsumerKey) && string.IsNullOrWhiteSpace(config.OAuthProxyBaseUrl) && string.IsNullOrWhiteSpace(config.FirebaseWebApiKey)))
                {
                    config = await _firebase
                        .Child("app_config")
                        .Child("usos")
                        .OnceSingleAsync<UsosRemoteConfig>();
                }

                if (config != null && (!string.IsNullOrWhiteSpace(config.ConsumerKey) || !string.IsNullOrWhiteSpace(config.OAuthProxyBaseUrl) || !string.IsNullOrWhiteSpace(config.FirebaseWebApiKey)))
                {
                    if (!string.IsNullOrWhiteSpace(config.ConsumerKey))
                    {
                        UsosSecrets.ConsumerKey = config.ConsumerKey;
                        Preferences.Default.Set($"cached_usos_key_{code}", config.ConsumerKey);
                    }
                    if (!string.IsNullOrWhiteSpace(config.ConsumerSecret))
                    {
                        UsosSecrets.ConsumerSecret = config.ConsumerSecret;
                    }
                    Preferences.Default.Remove($"cached_usos_secret_{code}");
                    if (!string.IsNullOrWhiteSpace(config.OAuthProxyBaseUrl))
                    {
                        UsosSecrets.OAuthProxyBaseUrl = config.OAuthProxyBaseUrl;
                        if (!string.IsNullOrWhiteSpace(UsosSecrets.OAuthProxyBaseUrl))
                        {
                            Preferences.Default.Set($"cached_usos_proxy_{code}", UsosSecrets.OAuthProxyBaseUrl);
                        }
                        else
                        {
                            Preferences.Default.Remove($"cached_usos_proxy_{code}");
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(config.FirebaseWebApiKey))
                    {
                        UsosSecrets.FirebaseWebApiKey = config.FirebaseWebApiKey;
                        Preferences.Default.Set("cached_firebase_web_api_key", UsosSecrets.FirebaseWebApiKey);
                    }

                    return true;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[FirebaseService] Nie udało się pobrać konfiguracji USOS ({code}) z Firebase: {FormatFirebaseError(ex)}");
            }

            return false;
        }

        // --- OGÓLNE METODY POMOCNICZE & CYKL ŻYCIA ---

        public static string SanitizeKey(string key) => FirebaseSecurityHelper.SanitizeKey(key);

        /// <summary>
        /// Formatuje wyjątek z Firebase RTDB w sposób bezpieczny dla logów (maskuje parametry <c>?auth=...</c> i <c>?key=...</c>).
        /// </summary>
        /// <param name="ex">Wyjątek zwrócony przez klienta Firebase lub sieć.</param>
        /// <returns>Czytelny opis błędu pozbawiony tokenów.</returns>
        public static string FormatFirebaseError(Exception ex) => FirebaseSecurityHelper.FormatSafeError(ex);

        /// <summary>
        /// Rozwiązuje identyfikator użytkownika zgodny z <c>auth.uid</c> w regułach RTDB (priorytet: <see cref="AuthenticatedUid"/>, następnie numer albumu, nigdy <c>usosId</c>).
        /// </summary>
        /// <param name="fallbackAlbumNumber">Opcjonalny numer albumu przekazany przez warstwę wywołującą.</param>
        /// <returns>Oczyszczony identyfikator UID użytkownika lub pusty ciąg znaków.</returns>
        public string ResolveCurrentUserUid(string? fallbackAlbumNumber = null)
        {
            string? storedStudentNumber = null;
            string? storedUsosId = null;

            try
            {
                storedStudentNumber = Preferences.Default.Get("user_student_number", string.Empty);
                storedUsosId = Preferences.Default.Get("user_usos_id", string.Empty);
            }
            catch
            {
                // Ignoruj w kontekście testów bez zainicjalizowanego MAUI Preferences
            }

            return FirebaseSecurityHelper.ResolveAuthorizedUserId(
                AuthenticatedUid,
                fallbackAlbumNumber,
                storedStudentNumber,
                storedUsosId);
        }

        private async Task<string> ResolveCurrentUserUidAsync(string? fallbackAlbumNumber = null)
        {
            if (!string.IsNullOrWhiteSpace(AuthenticatedUid))
            {
                var direct = FirebaseSecurityHelper.ResolveAuthorizedUserId(AuthenticatedUid, null, null, null);
                if (!string.IsNullOrEmpty(direct)) return direct;
            }

            if (_authService != null)
            {
                try
                {
                    await _authService.GetValidIdTokenAsync();
                    if (!string.IsNullOrWhiteSpace(AuthenticatedUid))
                    {
                        var refreshed = FirebaseSecurityHelper.ResolveAuthorizedUserId(AuthenticatedUid, null, null, null);
                        if (!string.IsNullOrEmpty(refreshed)) return refreshed;
                    }
                }
                catch
                {
                    // W trybie offline przejdź bezpiecznie do lokalnego numeru albumu
                }
            }

            return ResolveCurrentUserUid(fallbackAlbumNumber);
        }

        private bool IsCurrentUserUid(string? targetId)
        {
            if (string.IsNullOrWhiteSpace(targetId)) return false;
            var currentUid = ResolveCurrentUserUid();
            if (string.IsNullOrEmpty(currentUid)) return false;

            var sanitizedTarget = SanitizeKey(targetId);
            return sanitizedTarget.Equals(currentUid, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Kod grupy: 5–12 znaków, wyłącznie A–Z i 0–9 (bez znaków niedozwolonych w kluczach Firebase).
        /// </summary>
        public static bool IsValidGroupCode(string? code) => FirebaseSecurityHelper.IsValidGroupCode(code);

        public static string GenerateRandomGroupCode(int length = 6) => FirebaseSecurityHelper.GenerateRandomGroupCode(length);

        /// <summary>
        /// Atomowo tworzy węzeł tylko wtedy, gdy jeszcze nie istnieje (REST: X-Firebase-ETag + if-match).
        /// Zwraca false, jeśli węzeł istnieje lub ktoś zajął go w międzyczasie (HTTP 412).
        /// </summary>
        private async Task<bool> TryCreateNodeIfAbsentAsync(string path, object value)
        {
            var idToken = _authService != null ? await _authService.GetValidIdTokenAsync() : null;
            var url = !string.IsNullOrWhiteSpace(idToken)
                ? $"{DatabaseUrl}{path}.json?auth={Uri.EscapeDataString(idToken)}"
                : $"{DatabaseUrl}{path}.json";

            using var getReq = new HttpRequestMessage(HttpMethod.Get, url);
            getReq.Headers.TryAddWithoutValidation("X-Firebase-ETag", "true");
            using var getResp = await _restClient.SendAsync(getReq);
            getResp.EnsureSuccessStatusCode();

            var body = (await getResp.Content.ReadAsStringAsync()).Trim();
            if (body != "null") return false;

            string? etag = getResp.Headers.NonValidated.TryGetValues("ETag", out var etagValues)
                ? etagValues.FirstOrDefault()
                : null;
            if (string.IsNullOrEmpty(etag))
                throw new InvalidOperationException("Firebase nie zwrócił nagłówka ETag – zapis warunkowy niemożliwy.");

            using var putReq = new HttpRequestMessage(HttpMethod.Put, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
            };
            putReq.Headers.TryAddWithoutValidation("if-match", etag);
            using var putResp = await _restClient.SendAsync(putReq);

            if (putResp.StatusCode == System.Net.HttpStatusCode.PreconditionFailed) return false;
            putResp.EnsureSuccessStatusCode();
            return true;
        }

        public async Task PollActiveSubscriptionsAsync(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) != 0) return;

            bool lockAcquired = false;
            try
            {
                lockAcquired = await _subscriptionsPollLock.WaitAsync(0, cancellationToken);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (!lockAcquired) return;

            try
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                List<MembershipSubscription> membershipSnapshot;
                lock (_membershipSubscriptions)
                {
                    membershipSnapshot = _membershipSubscriptions.Values.ToList();
                }

                foreach (var entry in membershipSnapshot)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var mem = await GetUserMembershipAsync(entry.AlbumNumber);
                        entry.OnUpdated?.Invoke(mem);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[FirebaseService] Błąd synchronizacji członkostwa: {FormatFirebaseError(ex)}");
                    }
                }

                List<DeletionSubscription> deletionSnapshot;
                lock (_deletionSubscriptions)
                {
                    deletionSnapshot = _deletionSubscriptions.Values.ToList();
                }

                foreach (var entry in deletionSnapshot)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        bool isDeleted = await IsUserAccountDeletedAsync(entry.AlbumNumber, null, entry.SessionStartedAt);
                        if (isDeleted)
                        {
                            lock (_deletionSubscriptions)
                            {
                                _deletionSubscriptions.Remove(entry.Key);
                            }
                            entry.OnDeleted?.Invoke();
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[FirebaseService] Błąd sprawdzania usunięcia konta w tle: {FormatFirebaseError(ex)}");
                    }
                }

                List<Func<CancellationToken, Task>> callbacksSnapshot;
                lock (_reactivePollCallbacks)
                {
                    callbacksSnapshot = _reactivePollCallbacks.ToList();
                }

                foreach (var callback in callbacksSnapshot)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        await callback(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[FirebaseService] Błąd reaktywnego odpytywania subskrypcji: {FormatFirebaseError(ex)}");
                    }
                }
            }
            finally
            {
                try
                {
                    _subscriptionsPollLock.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public void UnsubscribeAllSubscriptions()
        {
            lock (_membershipSubscriptions)
            {
                _membershipSubscriptions.Clear();
            }

            lock (_deletionSubscriptions)
            {
                _deletionSubscriptions.Clear();
            }

            lock (_reactivePollCallbacks)
            {
                _reactivePollCallbacks.Clear();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            UnsubscribeAllSubscriptions();
            _subscriptionsPollLock.Dispose();
        }
    }
}
