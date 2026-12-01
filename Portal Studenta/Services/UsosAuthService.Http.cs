using System;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Portal_Studenta.Services
{
    public partial class UsosAuthService
    {
        public const string DefaultUniversityCode = "polsl";
        public const string DefaultUsosBaseUrl = "https://usosapi.polsl.pl";

        /// <summary>
        /// Rozwiązuje kod uczelni (małymi literami) oraz bezpieczny bazowy adres HTTPS API USOS
        /// z automatycznym fallbackiem do Politechniki Śląskiej (<c>polsl</c>).
        /// </summary>
        public static (string UniCode, string ApiBaseUrl) ResolveUniversityEndpoint(string? code, string? apiBaseUrl)
        {
            var uniCode = !string.IsNullOrWhiteSpace(code)
                ? code.Trim().ToLowerInvariant()
                : DefaultUniversityCode;

            string resolvedUrl = DefaultUsosBaseUrl;
            if (!string.IsNullOrWhiteSpace(apiBaseUrl))
            {
                var candidate = apiBaseUrl.Trim().TrimEnd('/');
                if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
                    string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrEmpty(uri.UserInfo))
                {
                    resolvedUrl = candidate;
                }
            }

            return (uniCode, resolvedUrl);
        }

        /// <summary>
        /// Ścisła walidacja certyfikatu TLS serwera USOS / proxy — akceptuje wyłącznie w pełni poprawny łańcuch bez żadnych błędów SSL.
        /// </summary>
        public static bool ValidateUsosServerCertificate(
            object sender,
            X509Certificate? cert,
            X509Chain? chain,
            SslPolicyErrors errors)
        {
            return errors == SslPolicyErrors.None;
        }

        /// <summary>
        /// Weryfikuje, czy adres URL autoryzacji OAuth korzysta z HTTPS i należy do dozwolonej domeny USOS.
        /// </summary>
        public static bool IsAllowedAuthorizeUrl(string? authUrl, string? expectedBaseUrl = "https://usosapi.polsl.pl")
        {
            if (string.IsNullOrWhiteSpace(authUrl) || string.IsNullOrWhiteSpace(expectedBaseUrl))
            {
                return false;
            }

            if (!Uri.TryCreate(authUrl.Trim(), UriKind.Absolute, out var authUri) ||
                !Uri.TryCreate(expectedBaseUrl.Trim(), UriKind.Absolute, out var expectedUri))
            {
                return false;
            }

            return string.Equals(authUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                   string.IsNullOrEmpty(authUri.UserInfo) &&
                   string.Equals(authUri.Host, expectedUri.Host, StringComparison.OrdinalIgnoreCase) &&
                   authUri.Port == expectedUri.Port;
        }

        /// <summary>
        /// Weryfikuje, czy zwrócony w callbacku parametr oauth_token (jeśli obecny) zgadza się z oczekiwanym requestToken.
        /// Chroni przed atakiem OAuth session fixation.
        /// </summary>
        public static bool ValidateCallbackToken(string? returnedOAuthToken, string expectedRequestToken)
        {
            if (string.IsNullOrWhiteSpace(returnedOAuthToken))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(expectedRequestToken))
            {
                return false;
            }

            return string.Equals(returnedOAuthToken.Trim(), expectedRequestToken.Trim(), StringComparison.Ordinal);
        }

        public static SocketsHttpHandler CreateUsosHttpHandler()
        {
            return new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(15),
                EnableMultipleHttp2Connections = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
                SslOptions = new SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    RemoteCertificateValidationCallback = ValidateUsosServerCertificate
                }
            };
        }

        public static HttpClient CreateUsosHttpClient()
        {
            var client = new HttpClient(CreateUsosHttpHandler())
            {
                Timeout = TimeSpan.FromSeconds(25)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("UniAvio/1.0");
            return client;
        }

        public const string AuthenticatedFallbackPrefix = "ENC2:";
        public const string LegacyFallbackPrefix = "ENC:";
        private const int GcmNonceSizeBytes = 12;
        private const int GcmTagSizeBytes = 16;

        public static byte[] GenerateFallbackKey() => RandomNumberGenerator.GetBytes(32);

        public static byte[] DeriveLegacyMachineFallbackKey(string? machineName = null)
        {
            return SHA256.HashData(Encoding.UTF8.GetBytes("UniAvio_OAuth_Fallback_Key_v1_" + (machineName ?? Environment.MachineName)));
        }

        /// <summary>
        /// Szyfruje token zapasowy za pomocą uwierzytelnionego AES-256-GCM z losowym 96-bitowym nonce.
        /// Format wyjściowy: <c>ENC2:&lt;Base64(nonce[12] | tag[16] | ciphertext)&gt;</c>.
        /// </summary>
        public static string ProtectTokenFallback(string plainText, byte[] key)
        {
            if (string.IsNullOrEmpty(plainText) || key == null || key.Length != 32)
            {
                return string.Empty;
            }

            try
            {
                var plainBytes = Encoding.UTF8.GetBytes(plainText);
                var nonce = RandomNumberGenerator.GetBytes(GcmNonceSizeBytes);
                var tag = new byte[GcmTagSizeBytes];
                var cipherBytes = new byte[plainBytes.Length];

                using (var aesGcm = new AesGcm(key, GcmTagSizeBytes))
                {
                    aesGcm.Encrypt(nonce, plainBytes, cipherBytes, tag);
                }

                var combined = new byte[GcmNonceSizeBytes + GcmTagSizeBytes + cipherBytes.Length];
                Buffer.BlockCopy(nonce, 0, combined, 0, GcmNonceSizeBytes);
                Buffer.BlockCopy(tag, 0, combined, GcmNonceSizeBytes, GcmTagSizeBytes);
                Buffer.BlockCopy(cipherBytes, 0, combined, GcmNonceSizeBytes + GcmTagSizeBytes, cipherBytes.Length);
                return AuthenticatedFallbackPrefix + Convert.ToBase64String(combined);
            }
            catch
            {
                return string.Empty;
            }
        }

        public static string? UnprotectTokenFallback(string? stored, byte[] key, byte[]? legacyKey = null)
        {
            return UnprotectTokenFallback(stored, key, legacyKey, out _);
        }

        /// <summary>
        /// Deszyfruje token zapasowy w formacie <c>ENC2:</c> (AES-GCM) lub starszym <c>ENC:</c> (AES-CBC),
        /// sygnalizując potrzebę transparentnej migracji do <c>ENC2:</c> przez <paramref name="needsMigration"/>.
        /// </summary>
        public static string? UnprotectTokenFallback(string? stored, byte[] key, byte[]? legacyKey, out bool needsMigration)
        {
            needsMigration = false;
            if (string.IsNullOrEmpty(stored)) return null;

            if (stored.StartsWith(AuthenticatedFallbackPrefix, StringComparison.Ordinal))
            {
                if (key == null || key.Length != 32) return null;
                try
                {
                    var raw = Convert.FromBase64String(stored.Substring(AuthenticatedFallbackPrefix.Length));
                    if (raw.Length < GcmNonceSizeBytes + GcmTagSizeBytes) return null;

                    var nonce = new byte[GcmNonceSizeBytes];
                    var tag = new byte[GcmTagSizeBytes];
                    var cipher = new byte[raw.Length - GcmNonceSizeBytes - GcmTagSizeBytes];
                    var plain = new byte[cipher.Length];

                    Buffer.BlockCopy(raw, 0, nonce, 0, GcmNonceSizeBytes);
                    Buffer.BlockCopy(raw, GcmNonceSizeBytes, tag, 0, GcmTagSizeBytes);
                    Buffer.BlockCopy(raw, GcmNonceSizeBytes + GcmTagSizeBytes, cipher, 0, cipher.Length);

                    using var aesGcm = new AesGcm(key, GcmTagSizeBytes);
                    aesGcm.Decrypt(nonce, cipher, tag, plain);
                    return Encoding.UTF8.GetString(plain);
                }
                catch
                {
                    return null;
                }
            }

            if (stored.StartsWith(LegacyFallbackPrefix, StringComparison.Ordinal))
            {
                if (legacyKey == null || legacyKey.Length != 32) return null;
                try
                {
                    var raw = Convert.FromBase64String(stored.Substring(LegacyFallbackPrefix.Length));
                    using var aes = Aes.Create();
                    aes.Key = legacyKey;
                    var ivLen = aes.BlockSize / 8;
                    if (raw.Length <= ivLen) return null;
                    var iv = new byte[ivLen];
                    var cipher = new byte[raw.Length - ivLen];
                    Buffer.BlockCopy(raw, 0, iv, 0, ivLen);
                    Buffer.BlockCopy(raw, ivLen, cipher, 0, cipher.Length);
                    using var decryptor = aes.CreateDecryptor(aes.Key, iv);
                    var plainBytes = decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
                    needsMigration = true;
                    return Encoding.UTF8.GetString(plainBytes);
                }
                catch
                {
                    return null;
                }
            }

            needsMigration = true;
            return stored;
        }
    }
}
