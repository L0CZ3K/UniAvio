using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Microsoft.Maui.Authentication;

namespace Portal_Studenta.Services
{
    public partial class UsosAuthService
    {
        public static string ConsumerKey => UsosSecrets.ConsumerKey;
        public static string ConsumerSecret => UsosSecrets.ConsumerSecret;
        public static readonly string BaseUrl = "https://usosapi.polsl.pl";
        public static readonly string CallbackUrl = "uniavio://callback";

        private readonly HttpClient _httpClient;
        private readonly FirebaseAuthService? _firebaseAuthService;

        public UsosAuthService(FirebaseAuthService? firebaseAuthService = null)
        {
            _firebaseAuthService = firebaseAuthService;
            _httpClient = CreateUsosHttpClient();
            if (_firebaseAuthService != null)
            {
                OnSessionExpired += _firebaseAuthService.SignOut;
            }
        }

        private static readonly byte[] FallbackEntropy = SHA256.HashData(Encoding.UTF8.GetBytes("UniAvio_OAuth_Fallback_Key_v1_" + Environment.MachineName));

        private static string ProtectForFallback(string plainText)
        {
            try
            {
                using var aes = Aes.Create();
                aes.Key = FallbackEntropy;
                aes.GenerateIV();
                using var encryptor = aes.CreateEncryptor(aes.Key, aes.IV);
                var plainBytes = Encoding.UTF8.GetBytes(plainText);
                var cipherBytes = encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);
                var combined = new byte[aes.IV.Length + cipherBytes.Length];
                Buffer.BlockCopy(aes.IV, 0, combined, 0, aes.IV.Length);
                Buffer.BlockCopy(cipherBytes, 0, combined, aes.IV.Length, cipherBytes.Length);
                return "ENC:" + Convert.ToBase64String(combined);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string? UnprotectFromFallback(string? stored)
        {
            if (string.IsNullOrEmpty(stored)) return null;
            if (!stored.StartsWith("ENC:", StringComparison.Ordinal)) return stored;
            try
            {
                var raw = Convert.FromBase64String(stored.Substring(4));
                using var aes = Aes.Create();
                aes.Key = FallbackEntropy;
                var ivLen = aes.BlockSize / 8;
                if (raw.Length <= ivLen) return null;
                var iv = new byte[ivLen];
                var cipher = new byte[raw.Length - ivLen];
                Buffer.BlockCopy(raw, 0, iv, 0, ivLen);
                Buffer.BlockCopy(raw, ivLen, cipher, 0, cipher.Length);
                using var decryptor = aes.CreateDecryptor(aes.Key, iv);
                var plainBytes = decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch
            {
                return null;
            }
        }

        public static async Task SetTokenAsync(string key, string value)
        {
            try
            {
                var setTask = SecureStorage.SetAsync(key, value);
                if (await Task.WhenAny(setTask, Task.Delay(2000)) != setTask)
                {
                    System.Diagnostics.Debug.WriteLine($"[UsosAuthService] SecureStorage write timed out for {key}, falling back to Preferences.");
                    throw new TimeoutException("SecureStorage write timed out.");
                }
                await setTask;
                Preferences.Default.Remove(key);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[UsosAuthService] SecureStorage unavailable for {key}, using encrypted fallback ({ex.GetType().Name}).");
                var encrypted = ProtectForFallback(value);
                if (!string.IsNullOrEmpty(encrypted))
                {
                    Preferences.Default.Set(key, encrypted);
                }
            }
        }

        public static async Task<string?> GetTokenAsync(string key)
        {
            try
            {
                var getTask = SecureStorage.GetAsync(key);
                if (await Task.WhenAny(getTask, Task.Delay(1500)) == getTask)
                {
                    var val = await getTask;
                    if (!string.IsNullOrEmpty(val)) return val;
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine($"[UsosAuthService] SecureStorage read timed out for {key}, falling back to Preferences.");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[UsosAuthService] SecureStorage read fallback for {key}: {ex.GetType().Name}");
            }
            var rawPref = Preferences.Default.Get<string?>(key, null);
            return UnprotectFromFallback(rawPref);
        }

        public static event Action? OnSessionExpired;

        public static void RemoveToken(string key)
        {
            try { SecureStorage.Remove(key); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[UsosAuthService] RemoveToken {key}: {ex.GetType().Name}"); }
            Preferences.Default.Remove(key);
        }

        public static void NotifySessionExpired()
        {
            RemoveToken("usos_access_token");
            RemoveToken("usos_access_token_secret");
            try
            {
                OnSessionExpired?.Invoke();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[UsosAuthService] OnSessionExpired error: {ex.Message}");
            }
        }

        public async Task<bool> IsAuthenticatedAsync()
        {
            var token = await GetTokenAsync("usos_access_token");
            return !string.IsNullOrEmpty(token);
        }

        /// <summary>
        /// Weryfikuje czy token USOS jest rzeczywiście aktywny na serwerze USOS API.
        /// Jeśli serwer zwróci 401 Unauthorized, token zostaje automatycznie usunięty i wywołane jest powiadomienie o wygaśnięciu sesji.
        /// W trybie offline lub w przypadku awarii serwera (5xx) zachowuje stan lokalny dla działania offline.
        /// </summary>
        public async Task<bool> ValidateTokenAsync()
        {
            var token = await GetTokenAsync("usos_access_token");
            var secret = await GetTokenAsync("usos_access_token_secret");
            if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(secret))
            {
                return false;
            }

            // Jeśli urządzenie jest w trybie offline, zachowujemy sesję offline dla lokalnej pamięci podręcznej
            try
            {
                if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet)
                {
                    return true;
                }
            }
            catch { }

            try
            {
                HttpResponseMessage resp;
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));

                if (UsosSecrets.IsProxyConfigured)
                {
                    var payload = JsonSerializer.Serialize(new
                    {
                        uni = "polsl",
                        endpoint = "services/users/user?fields=id",
                        token,
                        tokenSecret = secret
                    });
                    using var req = new HttpRequestMessage(HttpMethod.Post, $"{UsosSecrets.OAuthProxyBaseUrl}/usos/proxy")
                    {
                        Content = new StringContent(payload, Encoding.UTF8, "application/json")
                    };
                    resp = await _httpClient.SendAsync(req, cts.Token);
                }
                else
                {
                    string url = $"{BaseUrl}/services/users/user?fields=id";
                    string header = GenerateOAuthHeader("GET", url, ConsumerKey, ConsumerSecret, token, secret, null, null, null);

                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Add("Authorization", header);
                    resp = await _httpClient.SendAsync(req, cts.Token);
                }

                using (resp)
                {
                    if (resp.IsSuccessStatusCode)
                    {
                        return true;
                    }

                    if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    {
                        Console.WriteLine("[UsosAuthService] Wykryto unieważniony lub wygasły token USOS (401 Unauthorized). Reset sesji.");
                        await LogoutAsync();
                        NotifySessionExpired();
                        return false;
                    }

                    // Inne kody (500, 502, 503) oznaczają chwilową niedostępność serwera USOS — nie wylogowujemy użytkownika
                    return true;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[UsosAuthService] Błąd sieciowy podczas weryfikacji tokenu: {ex.Message}");
                // Błąd połączenia / timeout / brak DNS — pozwalamy na działanie offline
                return true;
            }
        }

        public Task LogoutAsync()
        {
            RemoveToken("usos_access_token");
            RemoveToken("usos_access_token_secret");
            _firebaseAuthService?.SignOut();
            return Task.CompletedTask;
        }

        public async Task<(bool success, string error)> AuthenticateAsync()
        {
            try
            {
                // 1. Zdobądź Request Token
                var (requestToken, requestTokenSecret, proxyAuthorizeUrl) = await GetRequestTokenAsync();

                // 2. Zweryfikuj adres URL i otwórz przeglądarkę dla użytkownika
                string authUrl = !string.IsNullOrWhiteSpace(proxyAuthorizeUrl)
                    ? proxyAuthorizeUrl
                    : $"{BaseUrl}/services/oauth/authorize?oauth_token={requestToken}";

                if (!IsAllowedAuthorizeUrl(authUrl, BaseUrl))
                {
                    throw new InvalidOperationException("Nieprawidłowy lub niezaufany adres URL autoryzacji USOS.");
                }
                
                string verifier = "";

#if WINDOWS
                verifier = await AuthenticateViaWebViewAsync(authUrl, CallbackUrl, requestToken);
#else
                try
                {
                    var authResult = await WebAuthenticator.AuthenticateAsync(
                        new WebAuthenticatorOptions
                        {
                            Url = new Uri(authUrl),
                            CallbackUrl = new Uri(CallbackUrl),
                            PrefersEphemeralWebBrowserSession = true
                        });

                    string? returnedToken = null;
                    if (authResult.Properties.TryGetValue("oauth_token", out var tokProp) && !string.IsNullOrWhiteSpace(tokProp))
                    {
                        returnedToken = tokProp;
                    }
                    else if (authResult.CallbackUri != null)
                    {
                        var cbQuery = HttpUtility.ParseQueryString(authResult.CallbackUri.Query);
                        returnedToken = cbQuery["oauth_token"];
                    }

                    if (!ValidateCallbackToken(returnedToken, requestToken))
                    {
                        throw new InvalidOperationException("Odrzucono odpowiedź OAuth: niezgodny oauth_token.");
                    }

                    if (authResult.Properties.TryGetValue("oauth_verifier", out var v) && !string.IsNullOrWhiteSpace(v))
                    {
                        verifier = v;
                    }
                    else if (authResult.CallbackUri != null)
                    {
                        var query = HttpUtility.ParseQueryString(authResult.CallbackUri.Query);
                        verifier = query["oauth_verifier"] ?? "";
                    }
                }
                catch (Exception authEx) when (authEx is not TaskCanceledException && authEx is not InvalidOperationException)
                {
                    Console.WriteLine($"[UsosAuthService] WebAuthenticator błąd ({authEx.Message}), próba przez wbudowany WebView...");
                    verifier = await AuthenticateViaWebViewAsync(authUrl, CallbackUrl, requestToken);
                }
#endif

                if (string.IsNullOrWhiteSpace(verifier))
                {
                    throw new Exception("Nie znaleziono parametru 'oauth_verifier' w odpowiedzi serwera USOS.");
                }

                // 3. Wymień Request Token na Access Token
                var (accessToken, accessTokenSecret) = await GetAccessTokenAsync(requestToken, requestTokenSecret, verifier);

                // 4. Zapisz Access Token
                await SetTokenAsync("usos_access_token", accessToken);
                await SetTokenAsync("usos_access_token_secret", accessTokenSecret);

                // 5. Jeśli skonfigurowano Cloudflare Worker + Firebase Web API Key, wymień sesję USOS na Firebase idToken
                if (_firebaseAuthService != null && UsosSecrets.IsProxyConfigured && !string.IsNullOrWhiteSpace(UsosSecrets.FirebaseWebApiKey))
                {
                    try
                    {
                        await _firebaseAuthService.ExchangeUsosTokensAsync(accessToken, accessTokenSecret, "polsl");
                    }
                    catch (Exception fbEx)
                    {
                        Console.WriteLine($"[UsosAuthService] Wymiana tokena Firebase przy logowaniu nie powiodła się: {fbEx.GetType().Name}");
                    }
                }

                return (true, "");
            }
            catch (TaskCanceledException)
            {
                return (false, "Logowanie zostało anulowane.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[UsosAuthService] Błąd uwierzytelniania: {ex.Message}");
                return (false, ex.Message);
            }
        }

        private Task<string> AuthenticateViaWebViewAsync(string authUrl, string callbackUrl, string expectedRequestToken)
        {
            var tcs = new TaskCompletionSource<string>();

            MainThread.BeginInvokeOnMainThread(async () =>
            {
                try
                {
                    var webView = new Microsoft.Maui.Controls.WebView
                    {
                        Source = authUrl,
                        VerticalOptions = Microsoft.Maui.Controls.LayoutOptions.Fill,
                        HorizontalOptions = Microsoft.Maui.Controls.LayoutOptions.Fill
                    };

                    var grid = new Microsoft.Maui.Controls.Grid
                    {
                        RowDefinitions = 
                        { 
                            new Microsoft.Maui.Controls.RowDefinition { Height = Microsoft.Maui.GridLength.Auto }, 
                            new Microsoft.Maui.Controls.RowDefinition { Height = Microsoft.Maui.GridLength.Star } 
                        },
                        BackgroundColor = Microsoft.Maui.Graphics.Colors.White
                    };

                    var cancelButton = new Microsoft.Maui.Controls.Button 
                    { 
                        Text = "Anuluj logowanie", 
                        Margin = new Microsoft.Maui.Thickness(10), 
                        HorizontalOptions = Microsoft.Maui.Controls.LayoutOptions.Start,
                        BackgroundColor = Microsoft.Maui.Graphics.Color.FromArgb("#e74c3c"),
                        TextColor = Microsoft.Maui.Graphics.Colors.White
                    };
                    
                    int isDismissed = 0;
                    async Task SafePopModalAsync()
                    {
                        if (Interlocked.Exchange(ref isDismissed, 1) == 0)
                        {
                            try
                            {
                                var nav = Application.Current?.Windows.FirstOrDefault()?.Page?.Navigation;
                                if (nav != null && nav.ModalStack.Count > 0)
                                {
                                    await nav.PopModalAsync();
                                }
                            }
                            catch (Exception ex)
                            {
                                Console.WriteLine($"[UsosAuthService] Błąd zamykania modala: {ex.Message}");
                            }
                        }
                    }

                    cancelButton.Clicked += async (s, e) => 
                    {
                        try
                        {
                            await SafePopModalAsync();
                            tcs.TrySetException(new Exception("Logowanie anulowane przez użytkownika."));
                        }
                        catch (Exception ex)
                        {
                            tcs.TrySetException(ex);
                        }
                    };

                    grid.Children.Add(cancelButton);
                    Microsoft.Maui.Controls.Grid.SetRow(cancelButton, 0);

                    grid.Children.Add(webView);
                    Microsoft.Maui.Controls.Grid.SetRow(webView, 1);

                    var page = new Microsoft.Maui.Controls.ContentPage
                    {
                        Content = grid
                    };

                    webView.Navigating += async (s, e) =>
                    {
                        try
                        {
                            if (e.Url.StartsWith(callbackUrl, StringComparison.OrdinalIgnoreCase))
                            {
                                e.Cancel = true;
                                await SafePopModalAsync();

                                try
                                {
                                    var uri = new Uri(e.Url);
                                    var query = HttpUtility.ParseQueryString(uri.Query);
                                    var returnedToken = query["oauth_token"];
                                    if (!ValidateCallbackToken(returnedToken, expectedRequestToken))
                                    {
                                        tcs.TrySetException(new InvalidOperationException("Odrzucono odpowiedź OAuth: niezgodny oauth_token."));
                                        return;
                                    }
                                    var oauthVerifier = query["oauth_verifier"];
                                    tcs.TrySetResult(oauthVerifier!);
                                }
                                catch (Exception ex)
                                {
                                    tcs.TrySetException(ex);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            tcs.TrySetException(ex);
                        }
                    };

                    var nav = Application.Current?.Windows.FirstOrDefault()?.Page?.Navigation;
                    if (nav != null)
                    {
                        await nav.PushModalAsync(page);
                    }
                    else
                    {
                        tcs.TrySetException(new InvalidOperationException("Brak aktywnego okna nawigacji dla autoryzacji USOS."));
                    }
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            return tcs.Task;
        }

        private static void TrySyncServerTime(HttpResponseMessage response, string? responseBody = null)
        {
            try
            {
                if (response.Headers.Date.HasValue)
                {
                    var serverUtc = response.Headers.Date.Value.ToUnixTimeSeconds();
                    var localUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    OAuth1Helper.ServerTimeOffsetSeconds = serverUtc - localUtc;
                }
                
                if (!string.IsNullOrEmpty(responseBody))
                {
                    var match = System.Text.RegularExpressions.Regex.Match(responseBody, @"now\s+(\d+)");
                    if (match.Success && long.TryParse(match.Groups[1].Value, out var serverNow))
                    {
                        var localUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        OAuth1Helper.ServerTimeOffsetSeconds = serverNow - localUtc;
                    }
                }
            }
            catch { }
        }

        private async Task<(string token, string secret, string? authorizeUrl)> GetRequestTokenAsync(bool isRetry = false)
        {
            string scopes = "offline_access|studies|grades|cards";

            if (UsosSecrets.IsProxyConfigured)
            {
                var payloadJson = JsonSerializer.Serialize(new
                {
                    uni = "polsl",
                    callbackUrl = CallbackUrl,
                    scopes
                });

                using var proxyRequest = new HttpRequestMessage(HttpMethod.Post, $"{UsosSecrets.OAuthProxyBaseUrl}/oauth/request-token")
                {
                    Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
                };

                using var proxyResponse = await _httpClient.SendAsync(proxyRequest);
                var proxyBody = await proxyResponse.Content.ReadAsStringAsync();
                if (!proxyResponse.IsSuccessStatusCode)
                {
                    throw new Exception(proxyBody);
                }

                using var doc = JsonDocument.Parse(proxyBody);
                var root = doc.RootElement;
                var oauthToken = root.GetProperty("oauth_token").GetString()!;
                var oauthTokenSecret = root.GetProperty("oauth_token_secret").GetString()!;
                var authorizeUrl = root.TryGetProperty("authorize_url", out var authUrlEl) && authUrlEl.ValueKind == JsonValueKind.String
                    ? authUrlEl.GetString()
                    : null;

                return (oauthToken, oauthTokenSecret, authorizeUrl);
            }

            string url = $"{BaseUrl}/services/oauth/request_token";
            string header = GenerateOAuthHeader("POST", url, ConsumerKey, ConsumerSecret, null, null, CallbackUrl, null, scopes);
            
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{url}?scopes={Uri.EscapeDataString(scopes)}")
            {
                Content = new ByteArrayContent(Array.Empty<byte>())
                {
                    Headers = { ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded") }
                }
            };
            request.Headers.Add("Authorization", header);

            var response = await _httpClient.SendAsync(request);
            TrySyncServerTime(response);

            if (!response.IsSuccessStatusCode) {
                var err = await response.Content.ReadAsStringAsync();
                TrySyncServerTime(response, err);

                if (!isRetry && (err.Contains("Expired timestamp", StringComparison.OrdinalIgnoreCase) || err.Contains("timestamp", StringComparison.OrdinalIgnoreCase)))
                {
                    Console.WriteLine($"[UsosAuthService] Wykryto przesunięcie czasu urządzenia ({OAuth1Helper.ServerTimeOffsetSeconds}s). Ponawiam próbę z synchronizacją.");
                    return await GetRequestTokenAsync(isRetry: true);
                }

                throw new Exception(err);
            }
            
            var content = await response.Content.ReadAsStringAsync();
            var parsed = HttpUtility.ParseQueryString(content);
            
            return (parsed["oauth_token"]!, parsed["oauth_token_secret"]!, null);
        }

        private async Task<(string token, string secret)> GetAccessTokenAsync(string requestToken, string requestTokenSecret, string verifier, bool isRetry = false)
        {
            if (UsosSecrets.IsProxyConfigured)
            {
                var payloadJson = JsonSerializer.Serialize(new
                {
                    uni = "polsl",
                    oauthToken = requestToken,
                    oauthTokenSecret = requestTokenSecret,
                    oauthVerifier = verifier
                });

                using var proxyRequest = new HttpRequestMessage(HttpMethod.Post, $"{UsosSecrets.OAuthProxyBaseUrl}/oauth/access-token")
                {
                    Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
                };

                using var proxyResponse = await _httpClient.SendAsync(proxyRequest);
                var proxyBody = await proxyResponse.Content.ReadAsStringAsync();
                if (!proxyResponse.IsSuccessStatusCode)
                {
                    throw new Exception(proxyBody);
                }

                using var doc = JsonDocument.Parse(proxyBody);
                var root = doc.RootElement;
                return (root.GetProperty("oauth_token").GetString()!, root.GetProperty("oauth_token_secret").GetString()!);
            }

            string url = $"{BaseUrl}/services/oauth/access_token";
            string header = GenerateOAuthHeader("POST", url, ConsumerKey, ConsumerSecret, requestToken, requestTokenSecret, null, verifier, null);
            
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new ByteArrayContent(Array.Empty<byte>())
                {
                    Headers = { ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded") }
                }
            };
            request.Headers.Add("Authorization", header);

            var response = await _httpClient.SendAsync(request);
            TrySyncServerTime(response);

            if (!response.IsSuccessStatusCode) {
                var err = await response.Content.ReadAsStringAsync();
                TrySyncServerTime(response, err);

                if (!isRetry && (err.Contains("Expired timestamp", StringComparison.OrdinalIgnoreCase) || err.Contains("timestamp", StringComparison.OrdinalIgnoreCase)))
                {
                    Console.WriteLine($"[UsosAuthService] Wykryto przesunięcie czasu urządzenia ({OAuth1Helper.ServerTimeOffsetSeconds}s). Ponawiam próbę wymiany tokenu.");
                    return await GetAccessTokenAsync(requestToken, requestTokenSecret, verifier, isRetry: true);
                }

                throw new Exception(err);
            }
            
            var content = await response.Content.ReadAsStringAsync();
            var parsed = HttpUtility.ParseQueryString(content);
            
            return (parsed["oauth_token"]!, parsed["oauth_token_secret"]!);
        }

        public static string GenerateOAuthHeader(string method, string url, string consumerKey, string consumerSecret, string? token, string? tokenSecret, string? callback, string? verifier, string? scopes)
        {
            return OAuth1Helper.GenerateOAuthHeader(method, url, consumerKey, consumerSecret, token, tokenSecret, callback, verifier, scopes);
        }
    }
}
