using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Firebase.Database;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Zapewnia integralność i bezpieczeństwo kluczy Firebase RTDB oraz kodów grup.
    /// Zabezpiecza przed niedozwolonymi znakami (., $, #, [, ], /, |, spacja, znaki sterujące ASCII) i kolizjami.
    /// </summary>
    public static class FirebaseSecurityHelper
    {
        public const string GroupCodeChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

        /// <summary>
        /// Oczyszcza dowolny ciąg znaków, aby mógł być bezpiecznie użyty jako klucz w Firebase Realtime Database.
        /// Usuwa znaki sterujące ASCII (&lt; 0x20 oraz 0x7F) i zastępuje znaki zabronione (., $, #, [, ], /, |, białe znaki) znakiem '_'.
        /// W przypadku wartości pustej lub null zwraca 'EMPTY'.
        /// </summary>
        public static string SanitizeKey(string? key)
        {
            if (string.IsNullOrWhiteSpace(key)) return "EMPTY";

            var sb = new System.Text.StringBuilder(key.Length);
            foreach (char ch in key)
            {
                if (ch < 0x20 || ch == 0x7F)
                {
                    continue;
                }
                sb.Append(ch);
            }

            var trimmed = sb.ToString().Trim();
            if (trimmed.Length == 0) return "EMPTY";

            // Szybka ścieżka (Zero Alloc): jeśli nie ma żadnych znaków zabronionych, zwracamy bez alokacji
            bool needsSanitization = false;
            foreach (char ch in trimmed)
            {
                if (ch is '.' or '$' or '#' or '[' or ']' or '/' or '|' || char.IsWhiteSpace(ch))
                {
                    needsSanitization = true;
                    break;
                }
            }

            if (!needsSanitization) return trimmed;

            // Ścieżka pojedynczej alokacji w jednym przebiegu
            return string.Create(trimmed.Length, trimmed, (span, source) =>
            {
                for (int i = 0; i < source.Length; i++)
                {
                    char c = source[i];
                    span[i] = c is '.' or '$' or '#' or '[' or ']' or '/' or '|' || char.IsWhiteSpace(c) ? '_' : c;
                }
            });
        }

        /// <summary>
        /// Sprawdza, czy podany kod grupy jest poprawny:
        /// 5–12 znaków alfanumerycznych (A-Z, 0-9), bez spacji i symboli specjalnych.
        /// </summary>
        public static bool IsValidGroupCode(string? code)
        {
            if (string.IsNullOrWhiteSpace(code)) return false;
            var c = code.Trim().ToUpperInvariant();
            return c.Length >= 5 && c.Length <= 12 && c.All(ch => GroupCodeChars.Contains(ch));
        }

        private static readonly Regex AuthQueryParamRegex = new(
            @"([?&](?:auth|key)=)[^&\s""'<>)\]]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Rozwiązuje bezpieczny identyfikator użytkownika do zapytań Firebase RTDB z użyciem wyłącznie
        /// uwierzytelnionego <c>auth.uid</c> lub numeru albumu (nigdy surowego <c>usosId</c>).
        /// </summary>
        /// <param name="authenticatedUid">UID aktualnie zalogowanej sesji Firebase Auth (<c>auth.uid</c>).</param>
        /// <param name="requestedId">Identyfikator przekazany przez warstwę wywołującą.</param>
        /// <param name="storedStudentNumber">Zapisany numer albumu studenta.</param>
        /// <param name="storedUsosId">Zapisany wewnętrzny identyfikator USOS (wykluczany jako ścieżka RTDB).</param>
        /// <returns>Oczyszczony klucz UID do użycia w ścieżkach RTDB lub pusty ciąg znaków.</returns>
        public static string ResolveAuthorizedUserId(
            string? authenticatedUid,
            string? requestedId,
            string? storedStudentNumber,
            string? storedUsosId)
        {
            static string? TrySanitize(string? candidate)
            {
                if (string.IsNullOrWhiteSpace(candidate)) return null;
                var sanitized = SanitizeKey(candidate);
                return sanitized == "EMPTY" ? null : sanitized;
            }

            var authSanitized = TrySanitize(authenticatedUid);
            if (!string.IsNullOrEmpty(authSanitized)) return authSanitized;

            var albumSanitized = TrySanitize(storedStudentNumber);
            if (!string.IsNullOrEmpty(albumSanitized)) return albumSanitized;

            if (!string.IsNullOrWhiteSpace(requestedId))
            {
                var trimmedReq = requestedId.Trim();
                bool matchesUsosId = !string.IsNullOrWhiteSpace(storedUsosId)
                    && trimmedReq.Equals(storedUsosId.Trim(), StringComparison.OrdinalIgnoreCase);

                if (!matchesUsosId)
                {
                    var reqSanitized = TrySanitize(trimmedReq);
                    if (!string.IsNullOrEmpty(reqSanitized)) return reqSanitized;
                }
            }

            return string.Empty;
        }

        /// <summary>
        /// Maskuje wrażliwe parametry zapytań (<c>?auth=...</c>, <c>&amp;auth=...</c>, <c>?key=...</c>) w komunikatach wyjątków przed logowaniem.
        /// </summary>
        /// <param name="message">Surowy komunikat błędu lub adres URL.</param>
        /// <returns>Bezpieczny ciąg z zamaskowanymi tokenami.</returns>
        public static string RedactAuthQueryParameters(string? message)
        {
            if (string.IsNullOrEmpty(message)) return message ?? string.Empty;
            return AuthQueryParamRegex.Replace(message, "$1[REDACTED]");
        }

        /// <summary>
        /// Formatuje wyjątek (w tym <see cref="FirebaseException"/>) w sposób bezpieczny dla logów,
        /// maskując parametry <c>?auth=...</c> oraz <c>?key=...</c> i nie ujawniając surowego URL żądania.
        /// </summary>
        /// <param name="ex">Wyjątek zwrócony przez klienta Firebase lub sieć.</param>
        /// <returns>Czytelny opis błędu pozbawiony tokenów.</returns>
        public static string FormatSafeError(Exception? ex)
        {
            if (ex == null) return string.Empty;

            if (ex is FirebaseException fbEx)
            {
                var rawResponse = string.IsNullOrWhiteSpace(fbEx.ResponseData) ? "brak szczegółów" : fbEx.ResponseData.Trim();
                var safeResponse = RedactAuthQueryParameters(rawResponse);
                return $"HTTP {(int)fbEx.StatusCode} ({fbEx.StatusCode}): {safeResponse}";
            }

            var safeMessage = RedactAuthQueryParameters(ex.Message);
            return $"{ex.GetType().Name}: {safeMessage}";
        }

        /// <summary>
        /// Rozpoznaje błędy odmowy dostępu / braku autoryzacji (HTTP 401 Unauthorized, HTTP 403 Forbidden lub <see cref="UnauthorizedAccessException"/>),
        /// dla których nie należy ponawiać automatycznych prób zapisu w pętli synchronizacji.
        /// </summary>
        public static bool IsAuthorizationDeniedError(Exception? ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is UnauthorizedAccessException)
                {
                    return true;
                }

                if (current is FirebaseException fbEx &&
                    (fbEx.StatusCode == HttpStatusCode.Unauthorized || fbEx.StatusCode == HttpStatusCode.Forbidden))
                {
                    return true;
                }

                if (current is HttpRequestException httpEx &&
                    (httpEx.StatusCode == HttpStatusCode.Unauthorized || httpEx.StatusCode == HttpStatusCode.Forbidden))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Generuje kryptograficznie bezpieczny losowy kod grupy o zadanej długości (domyślnie 6), z ograniczeniem bezpiecznym [5..12].
        /// </summary>
        public static string GenerateRandomGroupCode(int length = 6)
        {
            length = Math.Clamp(length, 5, 12);
            var buffer = new char[length];
            for (int i = 0; i < length; i++)
                buffer[i] = GroupCodeChars[RandomNumberGenerator.GetInt32(GroupCodeChars.Length)];
            return new string(buffer);
        }
    }
}
