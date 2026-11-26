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

        public static SocketsHttpHandler CreateUsosHttpHandler()
        {
            return new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(15),
                EnableMultipleHttp2Connections = false,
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
