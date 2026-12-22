using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Logika generowania nagłówków i sygnatur OAuth 1.0a zgodna ze standardem RFC 5849 i API USOS.
    /// W pełni testowalna jednostkowo (brak zależności od platformy .NET MAUI).
    /// </summary>
    public static class OAuth1Helper
    {
        public static long ServerTimeOffsetSeconds { get; set; } = 0;

        public static string GenerateOAuthHeader(
            string method,
            string url,
            string consumerKey,
            string consumerSecret,
            string? token,
            string? tokenSecret,
            string? callback = null,
            string? verifier = null,
            string? scopes = null,
            string? customNonce = null,
            long? customTimestamp = null)
        {
            if (string.IsNullOrWhiteSpace(url)) throw new ArgumentException("URL cannot be empty.", nameof(url));
            if (string.IsNullOrWhiteSpace(consumerKey)) throw new ArgumentException("ConsumerKey cannot be empty.", nameof(consumerKey));

            var uri = new Uri(url);
            var baseUrl = uri.GetLeftPart(UriPartial.Path);

            var nonce = !string.IsNullOrEmpty(customNonce) ? customNonce : Guid.NewGuid().ToString("N");
            var currentUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ServerTimeOffsetSeconds;
            var timestamp = customTimestamp.HasValue ? customTimestamp.Value.ToString() : currentUnixSeconds.ToString();

            var oauthParams = new List<KeyValuePair<string, string>>
            {
                new("oauth_consumer_key", consumerKey),
                new("oauth_nonce", nonce),
                new("oauth_signature_method", "HMAC-SHA1"),
                new("oauth_timestamp", timestamp),
                new("oauth_version", "1.0")
            };

            if (!string.IsNullOrEmpty(token)) oauthParams.Add(new("oauth_token", token));
            if (!string.IsNullOrEmpty(callback)) oauthParams.Add(new("oauth_callback", callback));
            if (!string.IsNullOrEmpty(verifier)) oauthParams.Add(new("oauth_verifier", verifier));

            var signatureParams = new List<KeyValuePair<string, string>>(oauthParams);
            var reservedKeys = new HashSet<string>(oauthParams.Select(p => p.Key), StringComparer.Ordinal);

            if (!string.IsNullOrEmpty(scopes))
            {
                signatureParams.Add(new("scopes", scopes));
                reservedKeys.Add("scopes");
            }

            // RFC 5849 §3.4.1.3: zbieraj powtarzające się klucze query string jako osobne pary
            foreach (var (qKey, qValue) in ParseQueryParameters(uri.Query))
            {
                if (!string.IsNullOrEmpty(qKey)
                    && !qKey.StartsWith("oauth_", StringComparison.Ordinal)
                    && !reservedKeys.Contains(qKey))
                {
                    signatureParams.Add(new(qKey, qValue));
                }
            }

            var encodedAndSorted = signatureParams
                .Select(p => (Key: Rfc3986UriEscape(p.Key), Value: Rfc3986UriEscape(p.Value)))
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .ThenBy(p => p.Value, StringComparer.Ordinal)
                .Select(p => $"{p.Key}={p.Value}");
            var paramString = string.Join("&", encodedAndSorted);

            var baseString = $"{method.ToUpperInvariant()}&{Rfc3986UriEscape(baseUrl)}&{Rfc3986UriEscape(paramString)}";
            var keyString = $"{Rfc3986UriEscape(consumerSecret)}&{(string.IsNullOrEmpty(tokenSecret) ? "" : Rfc3986UriEscape(tokenSecret))}";

            using var hmac = new HMACSHA1(Encoding.ASCII.GetBytes(keyString));
            var hash = hmac.ComputeHash(Encoding.ASCII.GetBytes(baseString));
            var signature = Convert.ToBase64String(hash);

            var headerParams = new List<KeyValuePair<string, string>>(oauthParams)
            {
                new("oauth_signature", signature)
            };

            return "OAuth " + string.Join(", ", headerParams.Select(p => $"{Rfc3986UriEscape(p.Key)}=\"{Rfc3986UriEscape(p.Value)}\""));
        }

        private static IEnumerable<(string Key, string Value)> ParseQueryParameters(string query)
        {
            if (string.IsNullOrEmpty(query)) yield break;

            var trimmed = query.StartsWith('?') ? query[1..] : query;
            if (string.IsNullOrEmpty(trimmed)) yield break;

            foreach (var segment in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eqIdx = segment.IndexOf('=');
                string rawKey = eqIdx >= 0 ? segment[..eqIdx] : segment;
                string rawVal = eqIdx >= 0 ? segment[(eqIdx + 1)..] : string.Empty;

                string key = Uri.UnescapeDataString(rawKey.Replace('+', ' '));
                string val = Uri.UnescapeDataString(rawVal.Replace('+', ' '));
                yield return (key, val);
            }
        }

        public static string Rfc3986UriEscape(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return Uri.EscapeDataString(value);
        }
    }
}
