using System;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Portal_Studenta.Services
{
    public partial class UsosAuthService
    {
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
    }
}
