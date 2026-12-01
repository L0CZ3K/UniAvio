using System.Net.Http.Headers;
using System.Text.Json;

namespace Portal_Studenta.Services
{
    public class UsosApiService : IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly UniversityService? _universityService;
        private int _disposed;
        private static readonly JsonSerializerOptions CaseInsensitiveOptions = new() { PropertyNameCaseInsensitive = true };

        public UsosApiService(UniversityService? universityService = null)
        {
            _universityService = universityService;
            _httpClient = UsosAuthService.CreateUsosHttpClient();
        }

        private (string UniCode, string ApiBaseUrl) GetActiveUniversityEndpoint()
        {
            try
            {
                var selected = _universityService?.GetSelectedUniversity();
                return UsosAuthService.ResolveUniversityEndpoint(selected?.Code, selected?.ApiBaseUrl);
            }
            catch
            {
                return (UsosAuthService.DefaultUniversityCode, UsosAuthService.DefaultUsosBaseUrl);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _httpClient.Dispose();
            GC.SuppressFinalize(this);
        }

        public async Task<T?> GetAsync<T>(string endpoint, Dictionary<string, string>? queryParameters = null, CancellationToken cancellationToken = default)
        {
            return await GetInternalAsync<T>(endpoint, queryParameters, isRetry: false, cancellationToken);
        }

        private async Task<T?> GetInternalAsync<T>(string endpoint, Dictionary<string, string>? queryParameters, bool isRetry, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var token = await UsosAuthService.GetTokenAsync("usos_access_token");
            var tokenSecret = await UsosAuthService.GetTokenAsync("usos_access_token_secret");

            if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(tokenSecret))
            {
                throw new UnauthorizedAccessException("Brak tokenu dostępu USOS.");
            }

            string relativeEndpoint = endpoint.TrimStart('/');
            if (queryParameters != null && queryParameters.Count > 0)
            {
                var query = string.Join("&", queryParameters.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
                relativeEndpoint = relativeEndpoint.Contains('?') ? $"{relativeEndpoint}&{query}" : $"{relativeEndpoint}?{query}";
            }

            var (uniCode, apiBaseUrl) = GetActiveUniversityEndpoint();

            if (UsosSecrets.IsProxyConfigured)
            {
                var proxyPayload = JsonSerializer.Serialize(new
                {
                    uni = uniCode,
                    endpoint = relativeEndpoint,
                    token,
                    tokenSecret
                });

                using var proxyRequest = new HttpRequestMessage(HttpMethod.Post, $"{UsosSecrets.OAuthProxyBaseUrl}/usos/proxy")
                {
                    Content = new StringContent(proxyPayload, System.Text.Encoding.UTF8, "application/json")
                };

                using var proxyResponse = await _httpClient.SendAsync(proxyRequest, cancellationToken);
                if (proxyResponse.IsSuccessStatusCode)
                {
                    var json = await proxyResponse.Content.ReadAsStringAsync(cancellationToken);
                    return JsonSerializer.Deserialize<T>(json, CaseInsensitiveOptions);
                }

                if (proxyResponse.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    UsosAuthService.NotifySessionExpired();
                    throw new UnauthorizedAccessException("Sesja USOS wygasła lub token został unieważniony. Zaloguj się ponownie.");
                }

                var proxyError = await proxyResponse.Content.ReadAsStringAsync(cancellationToken);
                throw new Exception($"USOS API Error: {proxyResponse.StatusCode} - {proxyError}");
            }

            string url = $"{apiBaseUrl}/{relativeEndpoint}";

            // Generowanie nagłówka OAuth dla konkretnego żądania (fallback bez proxy)
            string header = UsosAuthService.GenerateOAuthHeader("GET", url, UsosAuthService.ConsumerKey, UsosAuthService.ConsumerSecret, token, tokenSecret, null, null, null);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Authorization", header);

            bool shouldRetryTimestamp = false;
            string error;
            System.Net.HttpStatusCode statusCode;

            using (var response = await _httpClient.SendAsync(request, cancellationToken))
            {
                if (response.Headers.Date.HasValue)
                {
                    OAuth1Helper.ServerTimeOffsetSeconds = response.Headers.Date.Value.ToUnixTimeSeconds() - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                }

                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync(cancellationToken);
                    return JsonSerializer.Deserialize<T>(json, CaseInsensitiveOptions);
                }

                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    UsosAuthService.NotifySessionExpired();
                    throw new UnauthorizedAccessException("Sesja USOS wygasła lub token został unieważniony. Zaloguj się ponownie.");
                }

                statusCode = response.StatusCode;
                error = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!isRetry && (error.Contains("Expired timestamp", StringComparison.OrdinalIgnoreCase) || error.Contains("timestamp", StringComparison.OrdinalIgnoreCase)))
                {
                    var match = System.Text.RegularExpressions.Regex.Match(error, @"now\s+(\d+)");
                    if (match.Success && long.TryParse(match.Groups[1].Value, out var serverNow))
                    {
                        OAuth1Helper.ServerTimeOffsetSeconds = serverNow - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    }
                    shouldRetryTimestamp = true;
                }
            }

            if (shouldRetryTimestamp)
            {
                return await GetInternalAsync<T>(endpoint, queryParameters, isRetry: true, cancellationToken);
            }

            throw new Exception($"USOS API Error: {statusCode} - {error}");
        }
    }
}
