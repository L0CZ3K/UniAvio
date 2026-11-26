using System.Net.Http.Headers;
using System.Text.Json;

namespace Portal_Studenta.Services
{
    public class UsosApiService
    {
        private readonly HttpClient _httpClient;
        private static readonly JsonSerializerOptions CaseInsensitiveOptions = new() { PropertyNameCaseInsensitive = true };

        public UsosApiService()
        {
            _httpClient = UsosAuthService.CreateUsosHttpClient();
        }

        public async Task<T?> GetAsync<T>(string endpoint, Dictionary<string, string>? queryParameters = null)
        {
            return await GetInternalAsync<T>(endpoint, queryParameters, isRetry: false);
        }

        private async Task<T?> GetInternalAsync<T>(string endpoint, Dictionary<string, string>? queryParameters, bool isRetry)
        {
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

            if (UsosSecrets.IsProxyConfigured)
            {
                var proxyPayload = JsonSerializer.Serialize(new
                {
                    uni = "polsl",
                    endpoint = relativeEndpoint,
                    token,
                    tokenSecret
                });

                using var proxyRequest = new HttpRequestMessage(HttpMethod.Post, $"{UsosSecrets.OAuthProxyBaseUrl}/usos/proxy")
                {
                    Content = new StringContent(proxyPayload, System.Text.Encoding.UTF8, "application/json")
                };

                using var proxyResponse = await _httpClient.SendAsync(proxyRequest);
                if (proxyResponse.IsSuccessStatusCode)
                {
                    var json = await proxyResponse.Content.ReadAsStringAsync();
                    return JsonSerializer.Deserialize<T>(json, CaseInsensitiveOptions);
                }

                if (proxyResponse.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    UsosAuthService.NotifySessionExpired();
                    throw new UnauthorizedAccessException("Sesja USOS wygasła lub token został unieważniony. Zaloguj się ponownie.");
                }

                var proxyError = await proxyResponse.Content.ReadAsStringAsync();
                throw new Exception($"USOS API Error: {proxyResponse.StatusCode} - {proxyError}");
            }

            string url = $"{UsosAuthService.BaseUrl}/{relativeEndpoint}";

            // Generowanie nagłówka OAuth dla konkretnego żądania (fallback bez proxy)
            string header = UsosAuthService.GenerateOAuthHeader("GET", url, UsosAuthService.ConsumerKey, UsosAuthService.ConsumerSecret, token, tokenSecret, null, null, null);

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Authorization", header);

            var response = await _httpClient.SendAsync(request);
            if (response.Headers.Date.HasValue)
            {
                OAuth1Helper.ServerTimeOffsetSeconds = response.Headers.Date.Value.ToUnixTimeSeconds() - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            }
            
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync();
                return JsonSerializer.Deserialize<T>(json, CaseInsensitiveOptions);
            }

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                UsosAuthService.NotifySessionExpired();
                throw new UnauthorizedAccessException("Sesja USOS wygasła lub token został unieważniony. Zaloguj się ponownie.");
            }

            var error = await response.Content.ReadAsStringAsync();
            if (!isRetry && (error.Contains("Expired timestamp", StringComparison.OrdinalIgnoreCase) || error.Contains("timestamp", StringComparison.OrdinalIgnoreCase)))
            {
                var match = System.Text.RegularExpressions.Regex.Match(error, @"now\s+(\d+)");
                if (match.Success && long.TryParse(match.Groups[1].Value, out var serverNow))
                {
                    OAuth1Helper.ServerTimeOffsetSeconds = serverNow - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                }
                return await GetInternalAsync<T>(endpoint, queryParameters, isRetry: true);
            }

            throw new Exception($"USOS API Error: {response.StatusCode} - {error}");
        }
    }
}
