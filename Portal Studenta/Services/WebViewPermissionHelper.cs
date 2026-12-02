using System;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Wspólna walidacja pochodzenia (origin) dla delegacji uprawnień multimedialnych WebView
    /// na platformach iOS, MacCatalyst, Android i Windows.
    /// Zezwala wyłącznie na lokalny kontekst BlazorWebView (<c>https://0.0.0.0</c> lub <c>app://0.0.0.0</c>).
    /// </summary>
    public static class WebViewPermissionHelper
    {
        private const string TrustedBlazorHost = "0.0.0.0";

        /// <summary>
        /// Sprawdza, czy schemat i host należą do zaufanego lokalnego originu BlazorWebView.
        /// </summary>
        /// <param name="scheme">Schemat URI (np. <c>https</c> lub <c>app</c>).</param>
        /// <param name="host">Nazwa hosta.</param>
        /// <returns><c>true</c> wyłącznie dla <c>https://0.0.0.0</c> oraz <c>app://0.0.0.0</c>.</returns>
        public static bool IsTrustedBlazorOrigin(string? scheme, string? host)
        {
            if (string.IsNullOrWhiteSpace(scheme) || string.IsNullOrWhiteSpace(host))
            {
                return false;
            }

            var cleanScheme = scheme.Trim();
            var cleanHost = host.Trim();

            return string.Equals(cleanHost, TrustedBlazorHost, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(cleanScheme, "https", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(cleanScheme, "app", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Sprawdza, czy pełny adres URI należy do zaufanego lokalnego originu BlazorWebView.
        /// </summary>
        /// <param name="absoluteUri">Absolutny adres URI żądania WebView.</param>
        /// <returns><c>true</c> dla <c>https://0.0.0.0/...</c> i <c>app://0.0.0.0/...</c>; w przeciwnym razie <c>false</c>.</returns>
        public static bool IsTrustedBlazorOrigin(string? absoluteUri)
        {
            if (string.IsNullOrWhiteSpace(absoluteUri))
            {
                return false;
            }

            if (!Uri.TryCreate(absoluteUri.Trim(), UriKind.Absolute, out var uri))
            {
                return false;
            }

            return IsTrustedBlazorOrigin(uri.Scheme, uri.Host);
        }
    }
}
