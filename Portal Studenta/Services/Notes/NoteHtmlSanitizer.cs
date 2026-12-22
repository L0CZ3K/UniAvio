using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html;
using AngleSharp.Html.Parser;
using Ganss.Xss;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Wspólny sanitizator HTML dla treści notatek oraz eksportu PDF/HTML oparty o <see cref="HtmlSanitizer"/> (Ganss.Xss).
    /// </summary>
    public static class NoteHtmlSanitizer
    {
        private static readonly object SanitizerLock = new();
        private static readonly HtmlParser StripParser = new();
        private static readonly HtmlSanitizer Sanitizer = CreateSanitizer();

        private static readonly Regex SafeImageDataUriRegex = new(
            @"^data:image/(?:jpeg|jpg|png|webp|gif);base64,[A-Za-z0-9+/=\s]+$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SafeAttachmentIdRegex = new(@"^[a-zA-Z0-9_-]{1,80}$", RegexOptions.Compiled);
        private static readonly Regex MultiWhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

        private static readonly HashSet<string> DropSubtreeTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "script", "style", "svg", "math", "template", "iframe", "object",
            "embed", "applet", "form", "noscript", "head", "title", "textarea", "audio", "video", "canvas"
        };

        private static HtmlSanitizer CreateSanitizer()
        {
            var sanitizer = new HtmlSanitizer(new HtmlSanitizerOptions
            {
                AllowedTags = new HashSet<string>(new[]
                {
                    "p", "br", "hr", "h1", "h2", "h3", "h4", "h5", "h6",
                    "b", "strong", "i", "em", "u", "s", "strike", "del", "sub", "sup",
                    "ul", "ol", "li", "blockquote", "div", "span", "mark", "pre", "code",
                    "input", "select", "option", "button", "img", "a",
                    "table", "thead", "tbody", "tfoot", "tr", "th", "td", "caption", "figure", "figcaption"
                }, StringComparer.OrdinalIgnoreCase),
                AllowedAttributes = new HashSet<string>(new[]
                {
                    "class", "title", "aria-label", "contenteditable", "spellcheck",
                    "data-attachment-id", "data-lang", "data-placeholder", "data-eol",
                    "type", "checked", "value", "selected", "disabled",
                    "alt", "src", "href", "rel", "target", "colspan", "rowspan", "width", "height"
                }, StringComparer.OrdinalIgnoreCase),
                AllowedSchemes = new HashSet<string>(new[] { "http", "https", "mailto" }, StringComparer.OrdinalIgnoreCase),
                AllowedCssProperties = new HashSet<string>(),
                AllowedAtRules = new HashSet<AngleSharp.Css.Dom.CssRuleType>()
            })
            {
                KeepChildNodes = true,
                AllowDataAttributes = false,
                OutputFormatter = NoteMarkupFormatter.Default
            };

            sanitizer.RemovingTag += (_, e) =>
            {
                if (e.Tag.NamespaceUri != NamespaceNames.HtmlUri || DropSubtreeTags.Contains(e.Tag.LocalName))
                    e.Tag.InnerHtml = string.Empty;
            };

            sanitizer.FilterUrl += (_, e) =>
            {
                if (!e.OriginalUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;
                bool isSafeRasterImg = e.Tag.LocalName.Equals("img", StringComparison.OrdinalIgnoreCase)
                    && SafeImageDataUriRegex.IsMatch(e.OriginalUrl);
                e.SanitizedUrl = isSafeRasterImg ? e.OriginalUrl : null;
            };

            sanitizer.PostProcessNode += (_, e) =>
            {
                if (e.Node is not AngleSharp.Dom.IElement el) return;
                if (el.LocalName.Equals("input", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(el.GetAttribute("type"), "checkbox", StringComparison.OrdinalIgnoreCase))
                {
                    el.Remove();
                    return;
                }
                if (el.LocalName.Equals("button", StringComparison.OrdinalIgnoreCase))
                    el.SetAttribute("type", "button");

                if (el.GetAttribute("data-attachment-id") is string attId && !SafeAttachmentIdRegex.IsMatch(attId))
                    el.RemoveAttribute("data-attachment-id");
            };

            return sanitizer;
        }

        /// <summary>Usuwa niebezpieczny HTML/JS przy użyciu <see cref="HtmlSanitizer"/> i białej listy edytora.</summary>
        public static string Sanitize(string? html)
        {
            if (string.IsNullOrWhiteSpace(html)) return string.Empty;
            lock (SanitizerLock) return Sanitizer.Sanitize(html);
        }

        /// <summary>Usuwa znaczniki HTML (w tym nagłówki kart kodu), zamieniając <c>&lt;img&gt;</c> na symbol zastępczy.</summary>
        public static string StripHtml(string? html, string imagePlaceholder = " ")
        {
            if (string.IsNullOrWhiteSpace(html)) return string.Empty;
            IDocument doc;
            lock (SanitizerLock) doc = StripParser.ParseDocument(html);
            if (doc.Body == null) return string.Empty;

            foreach (var node in doc.Body.QuerySelectorAll(".notes-code-header, .code-block-header, .code-header-actions, select, script, style").ToArray())
                node.Remove();
            foreach (var img in doc.Body.QuerySelectorAll("img").ToArray())
                img.Replace(doc.CreateTextNode(imagePlaceholder ?? " "));
            foreach (var block in doc.Body.QuerySelectorAll("div, p, br, hr, h1, h2, h3, h4, h5, h6, li, blockquote, pre, tr, td, th").ToArray())
                block.AppendChild(doc.CreateTextNode(" "));

            return MultiWhitespaceRegex.Replace(doc.Body.TextContent, " ").Trim();
        }

        /// <summary>Tworzy krótki podgląd tekstowy z treści HTML notatki.</summary>
        public static string CreatePlainTextSnippet(
            string? html, int maxLength = 80, string emptyHtmlFallback = "", string emptyTextFallback = "", string imagePlaceholder = " ")
        {
            if (string.IsNullOrWhiteSpace(html)) return emptyHtmlFallback;
            var plain = StripHtml(html, imagePlaceholder);
            if (string.IsNullOrWhiteSpace(plain)) return emptyTextFallback;
            return maxLength > 0 && plain.Length > maxLength ? string.Concat(plain.AsSpan(0, maxLength), "…") : plain;
        }

        private sealed class NoteMarkupFormatter : HtmlFormatter
        {
            public static readonly NoteMarkupFormatter Default = new();
            private static readonly HashSet<string> BooleanAttrs = new(StringComparer.OrdinalIgnoreCase) { "checked", "selected", "disabled" };

            public override string OpenTag(AngleSharp.Dom.IElement element, bool selfClosing)
            {
                var tag = base.OpenTag(element, selfClosing);
                return element.LocalName is "img" or "input" or "br" or "hr" && tag.EndsWith('>') ? $"{tag[..^1]} />" : tag;
            }

            protected override string Attribute(IAttr attr) =>
                string.IsNullOrEmpty(attr.Value) && BooleanAttrs.Contains(attr.Name) ? attr.Name : base.Attribute(attr);
        }
    }
}
