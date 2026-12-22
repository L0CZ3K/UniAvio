using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
#if !TEST_PROJECT
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;
#endif
using Portal_Studenta.Models;

#if IOS || MACCATALYST
using CoreGraphics;
using Foundation;
using UIKit;
#endif

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Service generating high-quality academic PDF documents from student notes.
    /// Supports embedded whiteboard photo scans, styled syntax code blocks, checklists,
    /// and university course headers.
    /// </summary>
    public static class PdfExportService
    {
        /// <summary>
        /// Generates a PDF file from the given note, saves it to the device cache,
        /// and opens it in the system viewer / share sheet.
        /// </summary>
        /// <param name="note">The note to export.</param>
        /// <param name="noteService">NoteService used for resolving attachment local data URIs.</param>
        /// <returns>Path to the generated PDF file.</returns>
        public static async Task<string?> ExportAndOpenPdfAsync(Note note, NoteService? noteService = null)
        {
            if (note == null) return null;

            try
            {
                var safeTitle = string.IsNullOrWhiteSpace(note.Title) ? "Notatka" : note.Title;
                foreach (var invalidChar in Path.GetInvalidFileNameChars())
                {
                    safeTitle = safeTitle.Replace(invalidChar, '_');
                }
                if (safeTitle.Length > 40) safeTitle = safeTitle.Substring(0, 40);

                var fileName = $"{safeTitle}_{DateTime.Now:yyyyMMdd_HHmmss}.pdf";
#if !TEST_PROJECT
                var exportDir = Path.Combine(FileSystem.CacheDirectory, "UniAvio_Export");
#else
                var exportDir = Path.Combine(Path.GetTempPath(), "UniAvio_Export");
#endif
                if (!Directory.Exists(exportDir)) Directory.CreateDirectory(exportDir);
                CleanupExpiredExportFiles(exportDir);
                var targetPdfPath = Path.Combine(exportDir, fileName);

                var html = await GeneratePrintableHtmlAsync(note, noteService);

#if IOS || MACCATALYST
                var success = await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    return RenderHtmlToPdfOnApple(html, targetPdfPath);
                });

                if (!success || !File.Exists(targetPdfPath))
                {
                    Console.WriteLine("[PdfExportService] Platform render failed, saving HTML fallback.");
                    var fallbackHtmlPath = Path.ChangeExtension(targetPdfPath, ".html");
                    await File.WriteAllTextAsync(fallbackHtmlPath, html, Encoding.UTF8);
                    targetPdfPath = fallbackHtmlPath;
                }
#else
                var htmlPath = Path.ChangeExtension(targetPdfPath, ".html");
                var printableHtml = html.Replace("</body>", $"<script>{AutoPrintScriptBody}</script></body>");
                await File.WriteAllTextAsync(htmlPath, printableHtml, Encoding.UTF8);
                targetPdfPath = htmlPath;
#endif

#if !TEST_PROJECT
                if (File.Exists(targetPdfPath))
                {
                    var isPdf = targetPdfPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
                    var mimeType = isPdf ? "application/pdf" : "text/html";
                    bool opened = false;
                    try
                    {
                        opened = await Launcher.Default.OpenAsync(new OpenFileRequest
                        {
                            Title = Path.GetFileName(targetPdfPath),
                            File = new ReadOnlyFile(targetPdfPath, mimeType)
                        });
                    }
                    catch (Exception launchEx)
                    {
                        Console.WriteLine($"[PdfExportService] Launcher error: {launchEx.Message}");
                    }

#if WINDOWS
                    if (!opened)
                    {
                        try
                        {
                            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = targetPdfPath,
                                UseShellExecute = true
                            });
                            opened = true;
                        }
                        catch (Exception winEx)
                        {
                            Console.WriteLine($"[PdfExportService] Windows shell error: {winEx.Message}");
                        }
                    }
#endif

                    if (!opened)
                    {
                        try
                        {
                            await Share.Default.RequestAsync(new ShareFileRequest
                            {
                                Title = Path.GetFileName(targetPdfPath),
                                File = new ShareFile(targetPdfPath, mimeType)
                            });
                        }
                        catch (Exception shareEx)
                        {
                            Console.WriteLine($"[PdfExportService] Share error: {shareEx.Message}");
                        }
                    }

                    return targetPdfPath;
                }
#else
                return targetPdfPath;
#endif
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[PdfExportService] Export error: {ex.Message}");
            }

            return null;
        }

#if IOS || MACCATALYST
        private static bool RenderHtmlToPdfOnApple(string htmlContent, string targetFilePath)
        {
            try
            {
                // Standardowy format A4: 595.2 x 841.8 punktów typograficznych
                var paperRect = new CGRect(0, 0, 595.2, 841.8);
                // Margines 36 punktów (0.5 cala) z każdej strony
                var printableRect = new CGRect(36, 36, 523.2, 769.8);

                var printFormatter = new UIMarkupTextPrintFormatter(htmlContent);
                var renderer = new ApplePdfPageRenderer(paperRect, printableRect);
                renderer.AddPrintFormatter(printFormatter, 0);

                var pdfData = new NSMutableData();
                UIGraphics.BeginPDFContext(pdfData, paperRect, null);
                renderer.PrepareForDrawingPages(new NSRange(0, renderer.NumberOfPages));

                for (int i = 0; i < renderer.NumberOfPages; i++)
                {
                    UIGraphics.BeginPDFPage();
                    renderer.DrawPage(i, paperRect);
                }

                UIGraphics.EndPDFContext();

                var fileUrl = NSUrl.FromFilename(targetFilePath);
                return pdfData.Save(fileUrl, true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[PdfExportService] RenderHtmlToPdfOnApple error: {ex.Message}");
                return false;
            }
        }

        private class ApplePdfPageRenderer : UIPrintPageRenderer
        {
            private readonly CGRect _paperRect;
            private readonly CGRect _printableRect;

            public ApplePdfPageRenderer(CGRect paperRect, CGRect printableRect)
            {
                _paperRect = paperRect;
                _printableRect = printableRect;
            }

            public override CGRect PaperRect => _paperRect;
            public override CGRect PrintableRect => _printableRect;
        }
#endif

        internal const string AutoPrintScriptBody =
            "window.onload = function() { setTimeout(function() { window.print(); }, 350); };";

        internal static void CleanupExpiredExportFiles(string exportDir, DateTime? utcNow = null)
        {
            if (string.IsNullOrWhiteSpace(exportDir) || !Directory.Exists(exportDir)) return;

            var cutoffUtc = (utcNow ?? DateTime.UtcNow).AddHours(-24);
            try
            {
                foreach (var filePath in Directory.EnumerateFiles(exportDir))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(filePath) < cutoffUtc)
                        {
                            File.Delete(filePath);
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        internal static readonly string AutoPrintScriptSha256Source =
            $"'sha256-{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(AutoPrintScriptBody)))}'";

#if IOS || MACCATALYST
        internal static string DocumentCspContent =>
            "default-src 'none'; img-src data:; style-src 'unsafe-inline';";
#else
        internal static string DocumentCspContent =>
            $"default-src 'none'; img-src data:; style-src 'unsafe-inline'; script-src {AutoPrintScriptSha256Source};";
#endif

        /// <summary>
        /// Strips dangerous tags (script, style, svg, math, template, iframe, object, embed), inline event attributes (on*),
        /// and dangerous pseudo-protocol URIs from note HTML.
        /// </summary>
        private static string SanitizeNoteHtml(string html)
        {
            return NoteHtmlSanitizer.Sanitize(html);
        }

        private static string? ResolveVerifiedAttachmentPath(NoteAttachment att)
        {
            if (NoteService.IsPathInsideAttachmentsDirectory(att.LocalPath) &&
                NoteService.IsAllowedAttachmentExtension(att.LocalPath) &&
                File.Exists(att.LocalPath))
            {
                return att.LocalPath;
            }

            if (NoteService.IsPathInsideAttachmentsDirectory(att.ThumbnailPath) &&
                NoteService.IsAllowedAttachmentExtension(att.ThumbnailPath) &&
                File.Exists(att.ThumbnailPath))
            {
                return att.ThumbnailPath;
            }

            return null;
        }

        private const string SingleNoteStyles = @"
        @page {
            size: A4;
            margin: 18mm 16mm 18mm 16mm;
        }
        body {
            font-family: -apple-system, BlinkMacSystemFont, 'SF Pro Text', 'Segoe UI', Roboto, Helvetica, Arial, sans-serif;
            color: #111827;
            background-color: #ffffff;
            line-height: 1.6;
            margin: 0;
            padding: 0;
            -webkit-print-color-adjust: exact;
            print-color-adjust: exact;
        }
        .header {
            border-bottom: 2px solid #2563eb;
            padding-bottom: 12px;
            margin-bottom: 22px;
        }
        .header-top {
            display: flex;
            justify-content: space-between;
            align-items: baseline;
            margin-bottom: 6px;
        }
        .app-name {
            font-size: 11px;
            font-weight: 700;
            text-transform: uppercase;
            letter-spacing: 0.08em;
            color: #2563eb;
        }
        .doc-date {
            font-size: 12px;
            color: #6b7280;
        }
        .title {
            font-size: 24px;
            font-weight: 800;
            letter-spacing: -0.02em;
            margin: 4px 0 10px 0;
            color: #0f172a;
        }
        .meta-badges {
            display: flex;
            gap: 6px;
            flex-wrap: wrap;
            align-items: center;
        }
        .badge {
            display: inline-block;
            background: #f1f5f9;
            color: #475569;
            font-size: 11px;
            font-weight: 600;
            padding: 2px 8px;
            border-radius: 4px;
            border: 1px solid #e2e8f0;
        }
        .badge-subject {
            background: #eff6ff;
            color: #1d4ed8;
            border-color: #bfdbfe;
        }
        .note-content {
            font-size: 14px;
            color: #1f2937;
        }
        .note-content p {
            margin: 0 0 10px 0;
        }
        .note-content h1 {
            font-size: 20px;
            font-weight: 700;
            margin: 18px 0 8px 0;
            color: #0f172a;
            border-bottom: 1px solid #f1f5f9;
            padding-bottom: 4px;
        }
        .note-content h2 {
            font-size: 16px;
            font-weight: 700;
            margin: 14px 0 6px 0;
            color: #1e293b;
        }
        .note-inline-image {
            max-width: 100%;
            height: auto;
            border-radius: 8px;
            margin: 10px 0;
            border: 1px solid #e2e8f0;
            display: block;
            page-break-inside: avoid;
        }
        .notes-code-card, .code-block-wrapper {
            background: #f6f8fa;
            color: #24292f;
            border: 1px solid #d0d7de;
            border-radius: 8px;
            padding: 12px 16px;
            margin: 14px 0;
            font-family: ui-monospace, Menlo, Monaco, 'Courier New', monospace;
            font-size: 12px;
            line-height: 1.5;
            page-break-inside: avoid;
        }
        .notes-code-card pre, .code-block-wrapper pre {
            margin: 0;
            white-space: pre-wrap;
            word-break: break-word;
        }
        .notes-code-card code, .code-block-wrapper code {
            font-family: inherit;
        }
        .notes-code-header, .code-block-header, .code-header-actions, .code-lang-select {
            display: none !important;
        }
        .tok-kw { color: #0000ff; font-weight: 600; }
        .tok-type { color: #267f99; }
        .tok-str { color: #a31515; }
        .tok-com { color: #008000; font-style: italic; }
        .tok-num { color: #098658; }
        .tok-fn { color: #795e26; }
        .tok-preproc { color: #af00db; }
        .notes-checklist-item {
            display: flex;
            align-items: center;
            gap: 8px;
            margin: 4px 0;
            font-size: 13.5px;
        }
        .notes-checklist-item.checked span {
            text-decoration: line-through;
            color: #94a3b8;
        }
        mark.notes-highlighter {
            background-color: #fef08a;
            padding: 1px 3px;
            border-radius: 2px;
        }
        .footer {
            margin-top: 36px;
            padding-top: 10px;
            border-top: 1px solid #e5e7eb;
            font-size: 10px;
            color: #9ca3af;
            display: flex;
            justify-content: space-between;
        }";

        private const string SubjectCompilationStyles = @"
        @page { size: A4; margin: 18mm 16mm 18mm 16mm; }
        body {
            font-family: -apple-system, BlinkMacSystemFont, 'SF Pro Text', 'Segoe UI', Roboto, Helvetica, Arial, sans-serif;
            color: #111827;
            background-color: #ffffff;
            line-height: 1.6;
            margin: 0;
            padding: 0;
        }
        .cover {
            border-bottom: 3px solid #2563eb;
            padding-bottom: 18px;
            margin-bottom: 24px;
        }
        .cover-kicker {
            font-size: 11px;
            font-weight: 700;
            text-transform: uppercase;
            letter-spacing: 0.1em;
            color: #2563eb;
        }
        .cover-title {
            font-size: 28px;
            font-weight: 800;
            margin: 6px 0 8px 0;
            color: #0f172a;
        }
        .cover-sub {
            font-size: 13px;
            color: #64748b;
        }
        .toc-box {
            background: #f8fafc;
            border: 1px solid #e2e8f0;
            border-radius: 10px;
            padding: 16px 20px;
            margin-bottom: 28px;
        }
        .toc-heading {
            font-size: 13px;
            font-weight: 700;
            text-transform: uppercase;
            letter-spacing: 0.06em;
            color: #334155;
            margin: 0 0 10px 0;
        }
        .toc-row {
            display: flex;
            align-items: baseline;
            gap: 8px;
            padding: 5px 0;
            border-bottom: 1px dashed #e2e8f0;
            font-size: 13px;
        }
        .toc-row:last-child { border-bottom: none; }
        .toc-num { font-weight: 700; color: #2563eb; min-width: 22px; }
        .toc-title { font-weight: 600; color: #0f172a; flex: 1; }
        .toc-meta { font-size: 11px; color: #64748b; }
        .chapter {
            margin-bottom: 32px;
            padding-bottom: 22px;
            border-bottom: 2px solid #f1f5f9;
        }
        .chapter-header {
            background: #eff6ff;
            border-left: 4px solid #2563eb;
            padding: 10px 14px;
            border-radius: 0 8px 8px 0;
            margin-bottom: 14px;
        }
        .chapter-kicker {
            font-size: 11px;
            font-weight: 600;
            color: #1d4ed8;
            margin-bottom: 2px;
        }
        .chapter-title {
            font-size: 19px;
            font-weight: 800;
            margin: 0;
            color: #0f172a;
        }
        .note-content { font-size: 14px; color: #1f2937; }
        .note-inline-image {
            max-width: 100%;
            height: auto;
            border-radius: 8px;
            margin: 10px 0;
            border: 1px solid #e2e8f0;
            display: block;
            page-break-inside: avoid;
        }
        .notes-code-card, .code-block-wrapper {
            background: #f6f8fa;
            color: #24292f;
            border: 1px solid #d0d7de;
            border-radius: 8px;
            padding: 12px 16px;
            margin: 14px 0;
            font-family: ui-monospace, Menlo, Monaco, monospace;
            font-size: 12px;
            page-break-inside: avoid;
        }
        .notes-code-header, .code-block-header, .code-header-actions, .code-lang-select { display: none !important; }
        .tok-kw { color: #0000ff; font-weight: 600; }
        .tok-type { color: #267f99; }
        .tok-str { color: #a31515; }
        .tok-com { color: #008000; font-style: italic; }
        .tok-num { color: #098658; }
        .tok-fn { color: #795e26; }
        .tok-preproc { color: #af00db; }";

        private static async Task<string> EmbedVerifiedAttachmentsAsync(
            string contentHtml,
            System.Collections.Generic.List<NoteAttachment>? attachments,
            NoteService? noteService)
        {
            if (attachments == null || attachments.Count == 0 || noteService == null)
            {
                return contentHtml;
            }

            foreach (var att in attachments)
            {
                if (string.IsNullOrEmpty(att.Id)) continue;
                var path = ResolveVerifiedAttachmentPath(att);
                if (string.IsNullOrEmpty(path)) continue;

                var dataUri = await NoteService.GetAttachmentDataUriAsync(path, att.ContentType);
                if (string.IsNullOrEmpty(dataUri)) continue;

                var escapedId = Regex.Escape(att.Id);
                var pattern = $@"<img([^>]*\bdata-attachment-id=[""']{escapedId}[""'][^>]*)>";
                contentHtml = Regex.Replace(contentHtml, pattern, m =>
                {
                    var tag = m.Value;
                    if (!tag.Contains("src=", StringComparison.OrdinalIgnoreCase))
                    {
                        return tag.Insert(4, $" src=\"{dataUri}\"");
                    }
                    return Regex.Replace(tag, @"src=""[^""]*""", $"src=\"{dataUri}\"");
                }, RegexOptions.IgnoreCase);
            }

            return contentHtml;
        }

        internal static string BuildNoteBadgesHtml(Note note)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(note.Subject))
                sb.Append($"<span class=\"badge badge-subject\">📚 {WebUtility.HtmlEncode(note.Subject)}</span>");
            if (!string.IsNullOrWhiteSpace(note.LessonType))
                sb.Append($"<span class=\"badge\">{WebUtility.HtmlEncode(note.LessonType)}</span>");
            if (!string.IsNullOrWhiteSpace(note.GroupName))
                sb.Append($"<span class=\"badge\">👥 {WebUtility.HtmlEncode(note.GroupName)}</span>");

            sb.Append($"<span class=\"badge\">Autor: {WebUtility.HtmlEncode(note.Author)}</span>");
            return sb.ToString();
        }

        internal static string BuildPrintableNoteDocumentHtml(string titleHtml, string dateStr, string badgesHtml, string contentHtml)
        {
            return $@"<!DOCTYPE html>
<html lang=""pl"">
<head>
    <meta charset=""utf-8"" />
    <meta http-equiv=""Content-Security-Policy"" content=""{DocumentCspContent}"" />
    <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"" />
    <title>{titleHtml}</title>
    <style>{SingleNoteStyles}
    </style>
</head>
<body>
    <div class=""header"">
        <div class=""header-top"">
            <span class=""app-name"">Portal Studenta • UniAvio</span>
            <span class=""doc-date"">{dateStr}</span>
        </div>
        <h1 class=""title"">{titleHtml}</h1>
        <div class=""meta-badges"">
            {badgesHtml}
        </div>
    </div>

    <div class=""note-content"">
        {contentHtml}
    </div>

    <div class=""footer"">
        <span>Wygenerowano z aplikacji Portal Studenta</span>
    </div>
</body>
</html>";
        }

        /// <summary>
        /// Assembles standalone, CSS-styled HTML with embedded photos and academic headers.
        /// </summary>
        public static async Task<string> GeneratePrintableHtmlAsync(Note note, NoteService? noteService = null)
        {
            var sanitizedHtml = SanitizeNoteHtml(note.Content ?? string.Empty);
            var contentHtml = await EmbedVerifiedAttachmentsAsync(sanitizedHtml, note.Attachments, noteService);
            var badgesHtml = BuildNoteBadgesHtml(note);
            var titleHtml = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(note.Title) ? "Notatka akademicka" : note.Title);
            var dateStr = note.UpdatedAt.ToString("dd.MM.yyyy, HH:mm");

            return BuildPrintableNoteDocumentHtml(titleHtml, dateStr, badgesHtml, contentHtml);
        }

        /// <summary>
        /// Compiles multiple notes from a subject or folder into a single academic PDF study script ("Skrypt przed sesją")
        /// with a cover header and Table of Contents.
        /// </summary>
        public static async Task<string?> ExportSubjectNotesToPdfAsync(string subjectTitle, System.Collections.Generic.List<Note> notes, NoteService? noteService = null)
        {
            if (notes == null || notes.Count == 0) return null;

            try
            {
                var safeSubject = string.IsNullOrWhiteSpace(subjectTitle) ? "Skrypt_Akademicki" : subjectTitle;
                foreach (var invalidChar in Path.GetInvalidFileNameChars())
                {
                    safeSubject = safeSubject.Replace(invalidChar, '_');
                }
                if (safeSubject.Length > 36) safeSubject = safeSubject.Substring(0, 36);

                var fileName = $"Skrypt_{safeSubject}_{DateTime.Now:yyyyMMdd_HHmm}.pdf";
#if !TEST_PROJECT
                var exportDir = Path.Combine(FileSystem.CacheDirectory, "UniAvio_Export");
#else
                var exportDir = Path.Combine(Path.GetTempPath(), "UniAvio_Export");
#endif
                if (!Directory.Exists(exportDir)) Directory.CreateDirectory(exportDir);
                CleanupExpiredExportFiles(exportDir);
                var targetPdfPath = Path.Combine(exportDir, fileName);

                var html = await GenerateSubjectCompilationHtmlAsync(subjectTitle, notes, noteService);

#if IOS || MACCATALYST
                var success = await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    return RenderHtmlToPdfOnApple(html, targetPdfPath);
                });

                if (!success || !File.Exists(targetPdfPath))
                {
                    var fallbackHtmlPath = Path.ChangeExtension(targetPdfPath, ".html");
                    await File.WriteAllTextAsync(fallbackHtmlPath, html, Encoding.UTF8);
                    targetPdfPath = fallbackHtmlPath;
                }
#else
                var htmlPath = Path.ChangeExtension(targetPdfPath, ".html");
                var printableHtml = html.Replace("</body>", $"<script>{AutoPrintScriptBody}</script></body>");
                await File.WriteAllTextAsync(htmlPath, printableHtml, Encoding.UTF8);
                targetPdfPath = htmlPath;
#endif

#if !TEST_PROJECT
                if (File.Exists(targetPdfPath))
                {
                    var isPdf = targetPdfPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
                    var mimeType = isPdf ? "application/pdf" : "text/html";
                    bool opened = false;
                    try
                    {
                        opened = await Launcher.Default.OpenAsync(new OpenFileRequest
                        {
                            Title = Path.GetFileName(targetPdfPath),
                            File = new ReadOnlyFile(targetPdfPath, mimeType)
                        });
                    }
                    catch { }

#if WINDOWS
                    if (!opened)
                    {
                        try
                        {
                            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = targetPdfPath,
                                UseShellExecute = true
                            });
                            opened = true;
                        }
                        catch { }
                    }
#endif

                    if (!opened)
                    {
                        try
                        {
                            await Share.Default.RequestAsync(new ShareFileRequest
                            {
                                Title = Path.GetFileName(targetPdfPath),
                                File = new ShareFile(targetPdfPath, mimeType)
                            });
                        }
                        catch { }
                    }
                    return targetPdfPath;
                }
#else
                return targetPdfPath;
#endif
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[PdfExportService] ExportSubjectNotesToPdfAsync error: {ex.Message}");
            }

            return null;
        }

        internal static (string TocRowHtml, string ChapterHtml) BuildSubjectChapterFragments(
            Note note,
            int chapterIndex,
            int totalNotes,
            string contentHtml)
        {
            var noteTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(note.Title) ? $"Notatka #{chapterIndex}" : note.Title);
            var noteType = !string.IsNullOrWhiteSpace(note.LessonType) ? $"[{WebUtility.HtmlEncode(note.LessonType)}] " : "";
            var noteDate = note.UpdatedAt.ToString("dd.MM.yyyy");
            var safeAuthor = WebUtility.HtmlEncode(note.Author);

            var tocRowHtml = $@"
                <div class=""toc-row"">
                    <span class=""toc-num"">{chapterIndex}.</span>
                    <span class=""toc-title"">{noteType}{noteTitle}</span>
                    <span class=""toc-meta"">{safeAuthor} • {noteDate}</span>
                </div>";

            var chapterHtml = $@"
                <div class=""chapter"">
                    <div class=""chapter-header"">
                        <div class=""chapter-kicker"">Rozdział {chapterIndex} z {totalNotes} • {noteDate} • Autor: {safeAuthor}</div>
                        <h2 class=""chapter-title"">{noteType}{noteTitle}</h2>
                    </div>
                    <div class=""note-content"">
                        {contentHtml}
                    </div>
                </div>";

            return (tocRowHtml, chapterHtml);
        }

        internal static string BuildSubjectCompilationDocumentHtml(
            string safeTitle,
            int noteCount,
            string generatedDate,
            string tocHtml,
            string chaptersHtml)
        {
            return $@"<!DOCTYPE html>
<html lang=""pl"">
<head>
    <meta charset=""utf-8"" />
    <meta http-equiv=""Content-Security-Policy"" content=""{DocumentCspContent}"" />
    <title>Skrypt — {safeTitle}</title>
    <style>{SubjectCompilationStyles}
    </style>
</head>
<body>
    <div class=""cover"">
        <div class=""cover-kicker"">Skrypt Przed Sesją • Portal Studenta UniAvio</div>
        <h1 class=""cover-title"">📚 {safeTitle}</h1>
        <div class=""cover-sub"">Zestawienie {noteCount} notatek akademickich • Wygenerowano: {generatedDate}</div>
    </div>
    <div class=""toc-box"">
        <div class=""toc-heading"">Spis treści skryptu</div>
        {tocHtml}
    </div>
    {chaptersHtml}
</body>
</html>";
        }

        public static async Task<string> GenerateSubjectCompilationHtmlAsync(string subjectTitle, System.Collections.Generic.List<Note> notes, NoteService? noteService = null)
        {
            var safeTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(subjectTitle) ? "Skrypt Akademicki" : subjectTitle);
            var generatedDate = DateTime.Now.ToString("dd.MM.yyyy, HH:mm");

            var tocBuilder = new StringBuilder();
            var chaptersBuilder = new StringBuilder();

            for (int i = 0; i < notes.Count; i++)
            {
                var note = notes[i];
                var sanitizedHtml = SanitizeNoteHtml(note.Content ?? string.Empty);
                var contentHtml = await EmbedVerifiedAttachmentsAsync(sanitizedHtml, note.Attachments, noteService);
                var (tocRowHtml, chapterHtml) = BuildSubjectChapterFragments(note, i + 1, notes.Count, contentHtml);

                tocBuilder.Append(tocRowHtml);
                chaptersBuilder.Append(chapterHtml);
            }

            return BuildSubjectCompilationDocumentHtml(safeTitle, notes.Count, generatedDate, tocBuilder.ToString(), chaptersBuilder.ToString());
        }
    }
}
