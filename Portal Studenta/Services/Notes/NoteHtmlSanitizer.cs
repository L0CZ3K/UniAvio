using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Wspólny sanitizator HTML dla treści notatek oraz eksportu PDF/HTML.
    /// Wykorzystuje znakowy automat stanowy zgodny z tokenizacją HTML5 (uwzględniający cudzysłowy "..." i '...'),
    /// ścisłą białą listę dozwolonych tagów i atrybutów, kodowanie znaków &lt;, &gt; i &quot; w wartościach atrybutów
    /// oraz walidację schematów URI po dekodowaniu encji HTML.
    /// </summary>
    public static partial class NoteHtmlSanitizer
    {
        private static readonly HashSet<string> DropEntirelyContainerTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "script", "style", "svg", "math", "template", "iframe", "object",
            "applet", "form", "noscript", "title", "textarea", "audio", "video", "canvas"
        };

        private static readonly HashSet<string> DropEntirelyStandaloneTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "embed", "meta", "base", "link", "source"
        };

        private static readonly HashSet<string> AllowedTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "p", "br", "hr",
            "h1", "h2", "h3", "h4", "h5", "h6",
            "b", "strong", "i", "em", "u", "s", "strike", "del", "sub", "sup",
            "ul", "ol", "li", "blockquote",
            "div", "span", "mark", "pre", "code",
            "input", "select", "option", "button",
            "img", "a",
            "table", "thead", "tbody", "tfoot", "tr", "th", "td", "caption",
            "figure", "figcaption"
        };

        private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "br", "hr", "img", "input"
        };

        private static readonly HashSet<string> GlobalAllowedAttributes = new(StringComparer.OrdinalIgnoreCase)
        {
            "class",
            "title",
            "aria-label",
            "contenteditable",
            "spellcheck",
            "data-lang",
            "data-placeholder",
            "data-eol"
        };

        private static readonly HashSet<string> BooleanAttributes = new(StringComparer.OrdinalIgnoreCase)
        {
            "checked", "selected", "disabled"
        };

        [GeneratedRegex(@"^[a-zA-Z0-9_-]{1,80}$", RegexOptions.CultureInvariant)]
        private static partial Regex SafeAttachmentIdRegex();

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

        [GeneratedRegex(@"<\s*select\b[^>]*>[\s\S]*?<\s*/\s*select\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
        private static partial Regex SelectTagRegex();

        [GeneratedRegex(@"<\s*div\b[^>]*\bclass\s*=\s*(?:""[^""]*\b(?:notes-code-header|code-block-header)\b[^""]*""|'[^']*\b(?:notes-code-header|code-block-header)\b[^']*'|[^\s>]*\b(?:notes-code-header|code-block-header)\b[^\s>]*)[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
        private static partial Regex CodeHeaderOpenTagRegex();

        [GeneratedRegex(@"<\s*(?<close>/?)\s*div\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
        private static partial Regex AnyDivTagRegex();

        private readonly struct ParsedAttribute
        {
            public ParsedAttribute(string name, string value, bool hasValue)
            {
                Name = name;
                Value = value;
                HasValue = hasValue;
            }

            public string Name { get; }
            public string Value { get; }
            public bool HasValue { get; }
        }

        private readonly struct ParsedTag
        {
            public ParsedTag(
                string name,
                bool isClosing,
                bool isSelfClosing,
                bool hasSpaceBeforeSelfClosingSlash,
                int endIndex,
                List<ParsedAttribute>? attributes)
            {
                Name = name;
                IsClosing = isClosing;
                IsSelfClosing = isSelfClosing;
                HasSpaceBeforeSelfClosingSlash = hasSpaceBeforeSelfClosingSlash;
                EndIndex = endIndex;
                Attributes = attributes;
            }

            public string Name { get; }
            public bool IsClosing { get; }
            public bool IsSelfClosing { get; }
            public bool HasSpaceBeforeSelfClosingSlash { get; }
            public int EndIndex { get; }
            public List<ParsedAttribute>? Attributes { get; }
        }

        /// <summary>
        /// Usuwa nagłówki bloków kodu (<c>.notes-code-header</c>, <c>.code-block-header</c>) oraz osierocone listy wyboru języka (<c>&lt;select&gt;</c>),
        /// aby nazwy języków i etykiety przycisków nie wyciekały do podglądu tekstowego notatki.
        /// </summary>
        public static string StripCodeBlockHeaders(string? html)
        {
            if (string.IsNullOrEmpty(html)) return string.Empty;

            var result = html;
            for (int guard = 0; guard < 100; guard++)
            {
                var openMatch = CodeHeaderOpenTagRegex().Match(result);
                if (!openMatch.Success) break;

                int start = openMatch.Index;
                int searchFrom = openMatch.Index + openMatch.Length;
                int depth = 1;
                int end = -1;

                var divMatch = AnyDivTagRegex().Match(result, searchFrom);
                while (divMatch.Success)
                {
                    if (divMatch.Groups["close"].Length > 0)
                    {
                        depth--;
                        if (depth == 0)
                        {
                            end = divMatch.Index + divMatch.Length;
                            break;
                        }
                    }
                    else
                    {
                        depth++;
                    }
                    divMatch = divMatch.NextMatch();
                }

                if (end < 0)
                {
                    result = result.Remove(start, openMatch.Length);
                }
                else
                {
                    result = string.Concat(result.AsSpan(0, start), " ", result.AsSpan(end));
                }
            }

            result = SelectTagRegex().Replace(result, " ");
            return result;
        }

        /// <summary>
        /// Usuwa znaczniki HTML z tekstu notatki, opcjonalnie zamieniając tagi <c>&lt;img&gt;</c> na wskazany symbol zastępczy.
        /// </summary>
        public static string StripHtml(string? html, string imagePlaceholder = " ")
        {
            if (string.IsNullOrWhiteSpace(html)) return string.Empty;

            var withoutHeaders = StripCodeBlockHeaders(html);
            var noImg = ImgTagRegex().Replace(withoutHeaders, imagePlaceholder ?? " ");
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

            var stripped = StripCodeBlockHeaders(html);
            stripped = ImgTagRegex().Replace(stripped, imagePlaceholder ?? " ");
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
        /// Usuwa niebezpieczny HTML/JS z treści notatki przy użyciu znakowego automatu stanowego
        /// oraz ścisłej białej listy tagów i atrybutów.
        /// </summary>
        public static string Sanitize(string? html)
        {
            if (string.IsNullOrWhiteSpace(html)) return string.Empty;

            var result = html;
            for (int pass = 0; pass < 5; pass++)
            {
                var before = result;

                for (int blockPass = 0; blockPass < 5; blockPass++)
                {
                    var next = StripCommentsAndDangerousBlocks(result);
                    if (string.Equals(next, result, StringComparison.Ordinal))
                    {
                        break;
                    }
                    result = next;
                }

                result = SanitizeWhitelistedTagsAndAttributes(result);

                if (string.Equals(result, before, StringComparison.Ordinal))
                {
                    break;
                }
            }

            return result;
        }

        private static string StripCommentsAndDangerousBlocks(string html)
        {
            var sb = new StringBuilder(html.Length);
            int i = 0;

            while (i < html.Length)
            {
                if (html[i] != '<')
                {
                    sb.Append(html[i]);
                    i++;
                    continue;
                }

                // Komentarze HTML: <!-- ... -->
                if (StartsWithOrdinal(html, i, "<!--"))
                {
                    int closeComment = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    if (closeComment < 0)
                    {
                        break;
                    }
                    i = closeComment + 3;
                    continue;
                }

                // Sekcje CDATA: <![CDATA[ ... ]]>
                if (StartsWithIgnoreCase(html, i, "<![CDATA["))
                {
                    int closeCdata = html.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                    if (closeCdata < 0)
                    {
                        break;
                    }
                    i = closeCdata + 3;
                    continue;
                }

                // Deklaracje <!DOCTYPE ...> / <!...> oraz instrukcje przetwarzania <?...?>
                if (i + 1 < html.Length && (html[i + 1] == '!' || html[i + 1] == '?'))
                {
                    int declEnd = FindDeclarationEnd(html, i + 2);
                    if (declEnd < 0)
                    {
                        break;
                    }
                    i = declEnd + 1;
                    continue;
                }

                if (TryParseTag(html, i, allowLeadingWhitespaceInDangerousLookup: true, collectAttributes: false, out var tag))
                {
                    if (DropEntirelyStandaloneTags.Contains(tag.Name))
                    {
                        i = tag.EndIndex + 1;
                        continue;
                    }

                    if (DropEntirelyContainerTags.Contains(tag.Name))
                    {
                        if (tag.IsClosing || tag.IsSelfClosing)
                        {
                            i = tag.EndIndex + 1;
                            continue;
                        }

                        int matchingCloseEnd = FindMatchingDangerousCloseTagEnd(html, tag.EndIndex + 1, tag.Name);
                        if (matchingCloseEnd >= 0)
                        {
                            i = matchingCloseEnd + 1;
                        }
                        else
                        {
                            i = tag.EndIndex + 1;
                        }
                        continue;
                    }
                }

                sb.Append(html[i]);
                i++;
            }

            return sb.ToString();
        }

        private static int FindMatchingDangerousCloseTagEnd(string html, int searchFrom, string tagName)
        {
            int depth = 1;
            int pos = searchFrom;

            while (pos < html.Length)
            {
                int nextLt = html.IndexOf('<', pos);
                if (nextLt < 0)
                {
                    return -1;
                }

                if (StartsWithOrdinal(html, nextLt, "<!--"))
                {
                    int closeComment = html.IndexOf("-->", nextLt + 4, StringComparison.Ordinal);
                    if (closeComment < 0) return -1;
                    pos = closeComment + 3;
                    continue;
                }

                if (TryParseTag(html, nextLt, allowLeadingWhitespaceInDangerousLookup: true, collectAttributes: false, out var innerTag) &&
                    innerTag.Name.Equals(tagName, StringComparison.OrdinalIgnoreCase))
                {
                    if (innerTag.IsClosing)
                    {
                        depth--;
                        if (depth == 0)
                        {
                            return innerTag.EndIndex;
                        }
                    }
                    else if (!innerTag.IsSelfClosing)
                    {
                        depth++;
                    }

                    pos = innerTag.EndIndex + 1;
                    continue;
                }

                pos = nextLt + 1;
            }

            return -1;
        }

        private static int FindDeclarationEnd(string html, int startAfterPrefix)
        {
            char quote = '\0';
            for (int p = startAfterPrefix; p < html.Length; p++)
            {
                char c = html[p];
                if (quote != '\0')
                {
                    if (c == quote) quote = '\0';
                }
                else
                {
                    if (c == '"' || c == '\'') quote = c;
                    else if (c == '>') return p;
                }
            }
            return -1;
        }

        private static string SanitizeWhitelistedTagsAndAttributes(string html)
        {
            var sb = new StringBuilder(html.Length);
            int i = 0;

            while (i < html.Length)
            {
                char ch = html[i];
                if (ch != '<')
                {
                    if (ch != '\0')
                    {
                        sb.Append(ch);
                    }
                    i++;
                    continue;
                }

                if (!TryParseTag(html, i, allowLeadingWhitespaceInDangerousLookup: false, collectAttributes: true, out var tag))
                {
                    // Niedomknięty lub uszkodzony znacznik (np. niedomknięty cudzysłów w atrybucie) — zakoduj '<'
                    sb.Append("&lt;");
                    i++;
                    continue;
                }

                i = tag.EndIndex + 1;

                // Jeśli z jakiegokolwiek powodu pozostał tag z czarnej listy, odrzuć go całkowicie
                if (DropEntirelyContainerTags.Contains(tag.Name) || DropEntirelyStandaloneTags.Contains(tag.Name))
                {
                    continue;
                }

                // Tagi spoza białej listy: usuń sam znacznik (odpakuj bezpieczną treść tekstową wewnątrz)
                if (!AllowedTags.Contains(tag.Name))
                {
                    continue;
                }

                if (tag.IsClosing)
                {
                    if (!VoidTags.Contains(tag.Name))
                    {
                        sb.Append("</").Append(tag.Name).Append('>');
                    }
                    continue;
                }

                if (tag.Name.Equals("input", StringComparison.OrdinalIgnoreCase) && !HasCheckboxInputType(tag.Attributes))
                {
                    continue;
                }

                AppendSanitizedOpeningTag(sb, tag);
            }

            return sb.ToString();
        }

        private static bool HasCheckboxInputType(List<ParsedAttribute>? attributes)
        {
            if (attributes == null) return false;

            for (int i = 0; i < attributes.Count; i++)
            {
                var attr = attributes[i];
                if (attr.Name.Equals("type", StringComparison.OrdinalIgnoreCase))
                {
                    return attr.HasValue && attr.Value.Trim().Equals("checkbox", StringComparison.OrdinalIgnoreCase);
                }
            }

            return false;
        }

        private static void AppendSanitizedOpeningTag(StringBuilder sb, ParsedTag tag)
        {
            sb.Append('<').Append(tag.Name);

            var seenAttributes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (tag.Attributes != null)
            {
                for (int i = 0; i < tag.Attributes.Count; i++)
                {
                    var attr = tag.Attributes[i];
                    if (string.IsNullOrEmpty(attr.Name) || !IsAttributeAllowedOnTag(tag.Name, attr.Name))
                    {
                        continue;
                    }

                    // Zgodnie ze specyfikacją HTML5 liczy się tylko pierwsze wystąpienie danego atrybutu
                    if (!seenAttributes.Add(attr.Name))
                    {
                        continue;
                    }

                    var normalizedAttrName = attr.Name.ToLowerInvariant();

                    if (BooleanAttributes.Contains(normalizedAttrName))
                    {
                        if (!attr.HasValue)
                        {
                            sb.Append(' ').Append(normalizedAttrName);
                        }
                        else
                        {
                            sb.Append(' ').Append(normalizedAttrName).Append("=\"");
                            AppendEncodedAttributeValue(sb, attr.Value);
                            sb.Append('"');
                        }
                        continue;
                    }

                    var rawValue = attr.HasValue ? attr.Value : string.Empty;

                    if (normalizedAttrName == "type")
                    {
                        if (tag.Name.Equals("input", StringComparison.OrdinalIgnoreCase))
                        {
                            rawValue = "checkbox";
                        }
                        else if (tag.Name.Equals("button", StringComparison.OrdinalIgnoreCase))
                        {
                            rawValue = "button";
                        }
                    }
                    else if (normalizedAttrName == "data-attachment-id")
                    {
                        var trimmedId = rawValue.Trim();
                        if (!SafeAttachmentIdRegex().IsMatch(trimmedId))
                        {
                            continue;
                        }
                        rawValue = trimmedId;
                    }
                    else if (normalizedAttrName == "src")
                    {
                        if (IsDangerousUri(rawValue) || IsDisallowedImageSrcScheme(rawValue))
                        {
                            continue;
                        }
                    }
                    else if (normalizedAttrName == "href")
                    {
                        if (IsDangerousUri(rawValue) || IsDisallowedAnchorHrefScheme(rawValue))
                        {
                            continue;
                        }
                    }
                    else if (normalizedAttrName is "colspan" or "rowspan" or "width" or "height")
                    {
                        var trimmedNumeric = rawValue.Trim();
                        if (!IsPositiveDigitsOnly(trimmedNumeric))
                        {
                            continue;
                        }
                        rawValue = trimmedNumeric;
                    }

                    sb.Append(' ').Append(normalizedAttrName).Append("=\"");
                    AppendEncodedAttributeValue(sb, rawValue);
                    sb.Append('"');
                }
            }

            if (tag.IsSelfClosing && VoidTags.Contains(tag.Name))
            {
                if (tag.HasSpaceBeforeSelfClosingSlash)
                {
                    sb.Append(" />");
                }
                else
                {
                    sb.Append("/>");
                }
            }
            else
            {
                sb.Append('>');
            }
        }

        private static bool IsAttributeAllowedOnTag(string tagName, string attrName)
        {
            if (attrName.StartsWith("on", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (GlobalAllowedAttributes.Contains(attrName))
            {
                return true;
            }

            if (tagName.Equals("img", StringComparison.OrdinalIgnoreCase))
            {
                return attrName.Equals("src", StringComparison.OrdinalIgnoreCase) ||
                       attrName.Equals("alt", StringComparison.OrdinalIgnoreCase) ||
                       attrName.Equals("data-attachment-id", StringComparison.OrdinalIgnoreCase) ||
                       attrName.Equals("width", StringComparison.OrdinalIgnoreCase) ||
                       attrName.Equals("height", StringComparison.OrdinalIgnoreCase);
            }

            if (tagName.Equals("a", StringComparison.OrdinalIgnoreCase))
            {
                return attrName.Equals("href", StringComparison.OrdinalIgnoreCase) ||
                       attrName.Equals("rel", StringComparison.OrdinalIgnoreCase) ||
                       attrName.Equals("target", StringComparison.OrdinalIgnoreCase);
            }

            if (tagName.Equals("input", StringComparison.OrdinalIgnoreCase))
            {
                return attrName.Equals("type", StringComparison.OrdinalIgnoreCase) ||
                       attrName.Equals("checked", StringComparison.OrdinalIgnoreCase) ||
                       attrName.Equals("disabled", StringComparison.OrdinalIgnoreCase);
            }

            if (tagName.Equals("button", StringComparison.OrdinalIgnoreCase))
            {
                return attrName.Equals("type", StringComparison.OrdinalIgnoreCase) ||
                       attrName.Equals("disabled", StringComparison.OrdinalIgnoreCase);
            }

            if (tagName.Equals("select", StringComparison.OrdinalIgnoreCase))
            {
                return attrName.Equals("disabled", StringComparison.OrdinalIgnoreCase);
            }

            if (tagName.Equals("option", StringComparison.OrdinalIgnoreCase))
            {
                return attrName.Equals("value", StringComparison.OrdinalIgnoreCase) ||
                       attrName.Equals("selected", StringComparison.OrdinalIgnoreCase) ||
                       attrName.Equals("disabled", StringComparison.OrdinalIgnoreCase);
            }

            if (tagName.Equals("th", StringComparison.OrdinalIgnoreCase) ||
                tagName.Equals("td", StringComparison.OrdinalIgnoreCase))
            {
                return attrName.Equals("colspan", StringComparison.OrdinalIgnoreCase) ||
                       attrName.Equals("rowspan", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private static void AppendEncodedAttributeValue(StringBuilder sb, string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '\0':
                        break;
                    case '<':
                        sb.Append("&lt;");
                        break;
                    case '>':
                        sb.Append("&gt;");
                        break;
                    case '"':
                        sb.Append("&quot;");
                        break;
                    default:
                        sb.Append(c);
                        break;
                }
            }
        }

        private static bool IsPositiveDigitsOnly(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 6) return false;
            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] < '0' || value[i] > '9') return false;
            }
            return true;
        }

        /// <summary>
        /// Znakowy automat stanowy parsujący pojedynczy znacznik HTML <c>&lt;...&gt;</c> zgodnie ze stanami atrybutów HTML5.
        /// Znak <c>&gt;</c> wewnątrz cudzysłowów <c>"..."</c> lub <c>'...'</c> nie kończy znacznika, a cudzysłów wewnątrz
        /// nieujętej w cudzysłowy wartości atrybutu (<c>attr=foo"bar</c>) nie otwiera nowego ciągu w cudzysłowie.
        /// </summary>
        private static bool TryParseTag(
            string html,
            int startIndex,
            bool allowLeadingWhitespaceInDangerousLookup,
            bool collectAttributes,
            out ParsedTag parsedTag)
        {
            parsedTag = default;
            int len = html.Length;
            if (startIndex < 0 || startIndex + 2 >= len || html[startIndex] != '<')
            {
                return false;
            }

            int p = startIndex + 1;
            if (allowLeadingWhitespaceInDangerousLookup)
            {
                while (p < len && IsHtmlWhitespace(html[p])) p++;
            }

            bool isClosing = false;
            if (p < len && html[p] == '/')
            {
                isClosing = true;
                p++;
                if (allowLeadingWhitespaceInDangerousLookup)
                {
                    while (p < len && IsHtmlWhitespace(html[p])) p++;
                }
            }

            if (p >= len || !IsAsciiLetter(html[p]))
            {
                return false;
            }

            int nameStart = p;
            while (p < len && IsTagNameChar(html[p]))
            {
                p++;
            }

            if (p >= len)
            {
                return false;
            }

            // Jeśli bezpośrednio w nazwie tagu pojawił się kolejny '<' (np. <scr<script>), przerwij bieżący fragment
            char boundary = html[p];
            if (boundary == '<')
            {
                return false;
            }

            if (boundary != '>' && boundary != '/' && boundary != '"' && boundary != '\'' && !IsHtmlWhitespace(boundary))
            {
                return false;
            }

            string tagName = html.Substring(nameStart, p - nameStart);
            if (allowLeadingWhitespaceInDangerousLookup &&
                p > startIndex + 1 + (isClosing ? 1 : 0) &&
                !IsAsciiLetter(html[startIndex + 1]) &&
                !(html[startIndex + 1] == '/' && startIndex + 2 < len && IsAsciiLetter(html[startIndex + 2])) &&
                !DropEntirelyContainerTags.Contains(tagName) &&
                !DropEntirelyStandaloneTags.Contains(tagName))
            {
                return false;
            }

            List<ParsedAttribute>? attrs = collectAttributes && !isClosing ? new List<ParsedAttribute>() : null;
            bool isSelfClosing = false;
            bool hasSpaceBeforeSlash = false;

            while (p < len)
            {
                while (p < len && IsHtmlWhitespace(html[p]))
                {
                    p++;
                }

                if (p >= len)
                {
                    return false;
                }

                char c = html[p];
                if (c == '>')
                {
                    parsedTag = new ParsedTag(tagName, isClosing, isSelfClosing, hasSpaceBeforeSlash, p, attrs);
                    return true;
                }

                if (c == '/')
                {
                    int slashIndex = p;
                    p++;
                    if (p < len && html[p] == '>')
                    {
                        isSelfClosing = true;
                        hasSpaceBeforeSlash = slashIndex > startIndex && IsHtmlWhitespace(html[slashIndex - 1]);
                        parsedTag = new ParsedTag(tagName, isClosing, isSelfClosing, hasSpaceBeforeSlash, p, attrs);
                        return true;
                    }

                    // Samotny '/' przed atrybutem (np. <img/onerror=alert(1)>) — kontynuuj w stanie BeforeAttributeName
                    continue;
                }

                // Jeśli przed zamknięciem '>' pojawia się nieujęty w cudzysłów '<' rozpoczynający zagnieżdżony tag (np. <div <script>>),
                // przerwij bieżący uszkodzony tag, aby wewnętrzny znacznik został osobno przeskanowany
                if (c == '<')
                {
                    return false;
                }

                // AttributeName state
                int attrNameStart = p;
                if (c == '=')
                {
                    // Zgodnie z HTML5 znak '=' na początku nazwy wchodzi w skład nieprawidłowej nazwy atrybutu
                    p++;
                }

                while (p < len)
                {
                    char ac = html[p];
                    if (IsHtmlWhitespace(ac) || ac == '/' || ac == '=' || ac == '>')
                    {
                        break;
                    }
                    if (ac == '<')
                    {
                        return false;
                    }
                    p++;
                }

                if (p >= len)
                {
                    return false;
                }

                string attrName = html.Substring(attrNameStart, p - attrNameStart);

                // AfterAttributeName: pomiń białe znaki przed opcjonalnym '='
                while (p < len && IsHtmlWhitespace(html[p]))
                {
                    p++;
                }

                if (p >= len)
                {
                    return false;
                }

                if (html[p] != '=')
                {
                    attrs?.Add(new ParsedAttribute(attrName, string.Empty, hasValue: false));
                    continue;
                }

                // BeforeAttributeValue (po '=')
                p++;
                while (p < len && IsHtmlWhitespace(html[p]))
                {
                    p++;
                }

                if (p >= len)
                {
                    return false;
                }

                char vc = html[p];
                if (vc == '"' || vc == '\'')
                {
                    char quoteChar = vc;
                    p++;
                    int valStart = p;
                    int closeQuote = html.IndexOf(quoteChar, p);
                    if (closeQuote < 0)
                    {
                        // Niedomknięty cudzysłów atrybutu — odrzuć cały znacznik jako uszkodzony
                        return false;
                    }

                    string attrVal = html.Substring(valStart, closeQuote - valStart);
                    attrs?.Add(new ParsedAttribute(attrName, attrVal, hasValue: true));
                    p = closeQuote + 1;
                }
                else if (vc == '>')
                {
                    attrs?.Add(new ParsedAttribute(attrName, string.Empty, hasValue: true));
                    parsedTag = new ParsedTag(tagName, isClosing, isSelfClosing, hasSpaceBeforeSlash, p, attrs);
                    return true;
                }
                else
                {
                    // AttributeValue (unquoted): znaki '"' oraz '\'' wewnątrz wartości bez cudzysłowu NIE otwierają trybu cytowanego (HTML5 §13.2.5.40)
                    int valStart = p;
                    while (p < len)
                    {
                        char uc = html[p];
                        if (IsHtmlWhitespace(uc) || uc == '>')
                        {
                            break;
                        }
                        if (uc == '<')
                        {
                            return false;
                        }
                        p++;
                    }

                    if (p >= len)
                    {
                        return false;
                    }

                    string attrVal = html.Substring(valStart, p - valStart);
                    attrs?.Add(new ParsedAttribute(attrName, attrVal, hasValue: true));
                }
            }

            return false;
        }

        private static bool IsHtmlWhitespace(char c) =>
            c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f';

        private static bool IsAsciiLetter(char c) =>
            (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

        private static bool IsTagNameChar(char c) =>
            IsAsciiLetter(c) || (c >= '0' && c <= '9') || c == '-' || c == ':';

        private static bool StartsWithOrdinal(string text, int index, string prefix) =>
            index + prefix.Length <= text.Length &&
            text.AsSpan(index, prefix.Length).Equals(prefix.AsSpan(), StringComparison.Ordinal);

        private static bool StartsWithIgnoreCase(string text, int index, string prefix) =>
            index + prefix.Length <= text.Length &&
            text.AsSpan(index, prefix.Length).Equals(prefix.AsSpan(), StringComparison.OrdinalIgnoreCase);

        private static string NormalizeUriForSchemeCheck(string rawValue)
        {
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
            return ControlAndWhitespaceRegex().Replace(decoded, string.Empty);
        }

        private static bool HasExplicitUriScheme(string normalizedUri, out ReadOnlySpan<char> schemeWithColon)
        {
            schemeWithColon = default;
            for (int i = 0; i < normalizedUri.Length; i++)
            {
                char c = normalizedUri[i];
                if (c == ':')
                {
                    if (i > 0)
                    {
                        schemeWithColon = normalizedUri.AsSpan(0, i + 1);
                        return true;
                    }
                    return false;
                }

                if (c == '/' || c == '?' || c == '#')
                {
                    return false;
                }
            }

            return false;
        }

        private static bool IsSafeRasterDataImageUri(string normalizedUri) =>
            normalizedUri.StartsWith("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase) ||
            normalizedUri.StartsWith("data:image/jpg;base64,", StringComparison.OrdinalIgnoreCase) ||
            normalizedUri.StartsWith("data:image/png;base64,", StringComparison.OrdinalIgnoreCase) ||
            normalizedUri.StartsWith("data:image/webp;base64,", StringComparison.OrdinalIgnoreCase) ||
            normalizedUri.StartsWith("data:image/gif;base64,", StringComparison.OrdinalIgnoreCase);

        private static bool IsDisallowedImageSrcScheme(string rawValue)
        {
            if (string.IsNullOrWhiteSpace(rawValue)) return false;

            var normalized = NormalizeUriForSchemeCheck(rawValue);
            if (!HasExplicitUriScheme(normalized, out var scheme))
            {
                return normalized.StartsWith("//", StringComparison.Ordinal);
            }

            if (scheme.Equals("https:", StringComparison.OrdinalIgnoreCase) ||
                scheme.Equals("http:", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (scheme.Equals("data:", StringComparison.OrdinalIgnoreCase))
            {
                return !IsSafeRasterDataImageUri(normalized);
            }

            return true;
        }

        private static bool IsDisallowedAnchorHrefScheme(string rawValue)
        {
            if (string.IsNullOrWhiteSpace(rawValue)) return false;

            var normalized = NormalizeUriForSchemeCheck(rawValue);
            if (!HasExplicitUriScheme(normalized, out var scheme))
            {
                return normalized.StartsWith("//", StringComparison.Ordinal);
            }

            return !scheme.Equals("https:", StringComparison.OrdinalIgnoreCase) &&
                   !scheme.Equals("http:", StringComparison.OrdinalIgnoreCase) &&
                   !scheme.Equals("mailto:", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsDangerousUri(string? rawValue)
        {
            if (string.IsNullOrWhiteSpace(rawValue)) return false;

            var normalized = NormalizeUriForSchemeCheck(rawValue);
            if (string.IsNullOrEmpty(normalized)) return false;

            if (normalized.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith("data:image/svg+xml", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith("data:application/xhtml+xml", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith("data:text/javascript", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (HasExplicitUriScheme(normalized, out var scheme))
            {
                if (scheme.Equals("https:", StringComparison.OrdinalIgnoreCase) ||
                    scheme.Equals("http:", StringComparison.OrdinalIgnoreCase) ||
                    scheme.Equals("mailto:", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (scheme.Equals("data:", StringComparison.OrdinalIgnoreCase))
                {
                    return !IsSafeRasterDataImageUri(normalized);
                }

                return true;
            }

            return false;
        }
    }
}
