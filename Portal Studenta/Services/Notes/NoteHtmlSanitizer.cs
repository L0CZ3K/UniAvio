using System;
using System.Net;
using System.Text.RegularExpressions;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Wspólny sanitizator HTML dla treści notatek oraz eksportu PDF/HTML.
    /// Usuwa niebezpieczne tagi (script, style, svg, math, template, iframe itp.),
    /// handlery zdarzeń on* (również bez spacji przed nazwą atrybutu, np. &lt;img/onerror=...&gt;)
    /// oraz pseudoprotokoły javascript:/vbscript:/data:text/html po dekodowaniu encji HTML.
    /// </summary>
    public static partial class NoteHtmlSanitizer
    {
        private const string DangerousTagNames = "script|style|svg|math|template|iframe|object|embed|form|meta|base|link|noscript|applet";

        [GeneratedRegex(@"<\s*(" + DangerousTagNames + @")\b[^>]*>[\s\S]*?<\s*/\s*\1\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex PairedDangerousTagsRegex();

        [GeneratedRegex(@"<\s*/?\s*(" + DangerousTagNames + @")\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex SingleDangerousTagsRegex();

        [GeneratedRegex(@"<([a-zA-Z][a-zA-Z0-9:-]*)((?:[\s/""';]+[^>]*)?)>", RegexOptions.CultureInvariant)]
        private static partial Regex HtmlTagRegex();

        [GeneratedRegex(@"(?<sep>[\s/""';]+)(?<name>[a-zA-Z_:][a-zA-Z0-9_.:-]*)(?<eq>\s*=\s*(?:""(?<dq>[^""]*)""|'(?<sq>[^']*)'|`(?<bq>[^`]*)`|(?<uq>[^\s>""'/]+)))?", RegexOptions.CultureInvariant)]
        private static partial Regex TagAttributeRegex();

        [GeneratedRegex(@"&#x([0-9a-fA-F]+);?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex HexEntityRegex();

        [GeneratedRegex(@"&#([0-9]+);?", RegexOptions.CultureInvariant)]
        private static partial Regex DecEntityRegex();

        [GeneratedRegex(@"[\x00-\x20\x7F]+", RegexOptions.CultureInvariant)]
        private static partial Regex ControlAndWhitespaceRegex();

        [GeneratedRegex(@"<img\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
        private static partial Regex ImgTagRegex();

        [GeneratedRegex(@"<[^>]+>", RegexOptions.Singleline | RegexOptions.CultureInvariant, 1000)]
        private static partial Regex AnyHtmlTagRegex();

        [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, 1000)]
        private static partial Regex MultiWhitespaceRegex();

        /// <summary>
        /// Usuwa znaczniki HTML z tekstu notatki, opcjonalnie zamieniając tagi <c>&lt;img&gt;</c> na wskazany symbol zastępczy.
        /// </summary>
        public static string StripHtml(string? html, string imagePlaceholder = " ")
        {
            if (string.IsNullOrWhiteSpace(html)) return string.Empty;

            var noImg = ImgTagRegex().Replace(html, imagePlaceholder ?? " ");
            var plain = AnyHtmlTagRegex().Replace(noImg, " ");
            var decoded = WebUtility.HtmlDecode(plain);
            return MultiWhitespaceRegex().Replace(decoded, " ").Trim();
        }

        /// <summary>
        /// Tworzy krótki podgląd tekstowy z treści HTML (bez znaczników), z bezpiecznym obcinaniem długich danych obrazów.
        /// </summary>
        public static string CreatePlainTextSnippet(
            string? html,
            int maxLength = 80,
            string emptyHtmlFallback = "",
            string emptyTextFallback = "",
            string imagePlaceholder = " ")
        {
            if (string.IsNullOrWhiteSpace(html)) return emptyHtmlFallback;

            // Najpierw podmień <img>, aby duże obrazy base64 nie zajmowały bufora przed właściwym tekstem
            var stripped = ImgTagRegex().Replace(html, imagePlaceholder ?? " ");
            int windowLength = maxLength > 0 ? Math.Max(500, maxLength * 6) : 500;
            if (stripped.Length > windowLength)
            {
                stripped = stripped.Substring(0, windowLength);
                int lastLt = stripped.LastIndexOf('<');
                int lastGt = stripped.LastIndexOf('>');
                if (lastLt > lastGt)
                {
                    stripped = stripped.Substring(0, lastLt);
                }
            }

            var noTags = AnyHtmlTagRegex().Replace(stripped, " ");
            var decoded = WebUtility.HtmlDecode(noTags);
            var plain = MultiWhitespaceRegex().Replace(decoded, " ").Trim();

            if (string.IsNullOrWhiteSpace(plain)) return emptyTextFallback;
            if (maxLength > 0 && plain.Length > maxLength)
            {
                return plain.Substring(0, maxLength) + "…";
            }

            return plain;
        }

        /// <summary>
        /// Usuwa niebezpieczny HTML/JS z treści notatki, chroniąc przed atakami Stored XSS.
        /// </summary>
        public static string Sanitize(string? html)
        {
            if (string.IsNullOrWhiteSpace(html)) return string.Empty;

            var result = html;
            for (int pass = 0; pass < 5; pass++)
            {
                var before = result;

                for (int pairPass = 0; pairPass < 5; pairPass++)
                {
                    var next = PairedDangerousTagsRegex().Replace(result, string.Empty);
                    if (string.Equals(next, result, StringComparison.Ordinal)) break;
                    result = next;
                }

                result = SingleDangerousTagsRegex().Replace(result, string.Empty);

                result = HtmlTagRegex().Replace(result, tagMatch =>
                {
                    var tagName = tagMatch.Groups[1].Value;
                    var rawAttrs = tagMatch.Groups[2].Value;
                    if (string.IsNullOrEmpty(rawAttrs))
                    {
                        return tagMatch.Value;
                    }

                    // Tokenizuj atrybuty, aby wartości w cudzysłowach (np. title="Kliknij onclick") nie były mylone z nazwami atrybutów
                    var cleanAttrs = TagAttributeRegex().Replace(rawAttrs, attrMatch =>
                    {
                        var sep = attrMatch.Groups["sep"].Value;
                        var name = attrMatch.Groups["name"].Value;

                        if (name.StartsWith("on", StringComparison.OrdinalIgnoreCase))
                        {
                            return string.Empty;
                        }

                        if (attrMatch.Groups["eq"].Success &&
                            (name.Equals("src", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("href", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("xlink:href", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("action", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("formaction", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("data", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("poster", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("background", StringComparison.OrdinalIgnoreCase)))
                        {
                            var rawValue = attrMatch.Groups["dq"].Success ? attrMatch.Groups["dq"].Value
                                         : attrMatch.Groups["sq"].Success ? attrMatch.Groups["sq"].Value
                                         : attrMatch.Groups["bq"].Success ? attrMatch.Groups["bq"].Value
                                         : attrMatch.Groups["uq"].Value;

                            if (IsDangerousUri(rawValue))
                            {
                                return $"{sep}{name}=\"\"";
                            }
                        }

                        return attrMatch.Value;
                    });

                    // Zapewnij co najmniej jedną spację między nazwą tagu a atrybutami, jeśli po usunięciu on* pozostały atrybuty
                    if (!string.IsNullOrWhiteSpace(cleanAttrs) && !char.IsWhiteSpace(cleanAttrs[0]) && cleanAttrs[0] != '/')
                    {
                        cleanAttrs = " " + cleanAttrs;
                    }

                    return $"<{tagName}{cleanAttrs}>";
                });

                if (string.Equals(result, before, StringComparison.Ordinal))
                {
                    break;
                }
            }

            return result;
        }

        internal static bool IsDangerousUri(string? rawValue)
        {
            if (string.IsNullOrWhiteSpace(rawValue)) return false;

            // Najpierw rozkoduj numeryczne encje (w tym bez średnika, np. &#x6a lub &#106)
            var decoded = HexEntityRegex().Replace(rawValue, m =>
            {
                if (int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out int code) &&
                    code > 0 && code <= 0x10FFFF && !(code >= 0xD800 && code <= 0xDFFF))
                {
                    return char.ConvertFromUtf32(code);
                }
                return string.Empty;
            });

            decoded = DecEntityRegex().Replace(decoded, m =>
            {
                if (int.TryParse(m.Groups[1].Value, out int code) &&
                    code > 0 && code <= 0x10FFFF && !(code >= 0xD800 && code <= 0xDFFF))
                {
                    return char.ConvertFromUtf32(code);
                }
                return string.Empty;
            });

            decoded = WebUtility.HtmlDecode(decoded);
            var normalized = ControlAndWhitespaceRegex().Replace(decoded, string.Empty);

            return normalized.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                   normalized.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase) ||
                   normalized.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase) ||
                   normalized.StartsWith("data:image/svg+xml", StringComparison.OrdinalIgnoreCase) ||
                   normalized.StartsWith("data:application/xhtml+xml", StringComparison.OrdinalIgnoreCase) ||
                   normalized.StartsWith("data:text/javascript", StringComparison.OrdinalIgnoreCase);
        }
    }
}
