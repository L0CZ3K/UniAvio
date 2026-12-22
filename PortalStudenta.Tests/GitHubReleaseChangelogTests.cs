using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Portal_Studenta.Services;

namespace PortalStudenta.Tests;

public class GitHubReleaseChangelogTests
{
    private const string SamplePreReleaseJson = """
    [
      {
        "tag_name": "v1.0.0-preview.6",
        "name": "UniAvio v1.0.0 Preview 6",
        "prerelease": true,
        "draft": false,
        "html_url": "https://github.com/L0CZ3K/UniAvio/releases/tag/v1.0.0-preview.6",
        "body": "## Co nowego\n\n- **Kolokwium i zadanie** są teraz __niezależne__ w `LessonModification`.\n- Naprawiono [modal przesuwania](https://github.com/L0CZ3K/UniAvio/issues/3) zajęć.\n- Zaktualizowano lokalizację EN w Notatkach.\n- Czwarty punkt nie powinien się pojawić.\n\n**Full Changelog**: https://github.com/L0CZ3K/UniAvio/compare/v1.0.0-preview.5...v1.0.0-preview.6"
      }
    ]
    """;

    [Fact]
    public void ParseLatestReleaseJson_ParsesPreReleaseArray()
    {
        var release = GitHubReleaseService.ParseLatestReleaseJson(SamplePreReleaseJson);

        Assert.NotNull(release);
        Assert.Equal("v1.0.0-preview.6", release.TagName);
        Assert.Equal("UniAvio v1.0.0 Preview 6", release.Name);
        Assert.True(release.IsPrerelease);
        Assert.Equal("https://github.com/L0CZ3K/UniAvio/releases/tag/v1.0.0-preview.6", release.HtmlUrl);
        Assert.Equal(3, release.SummaryItems.Count);
        Assert.Equal("Kolokwium i zadanie są teraz niezależne w LessonModification.", release.SummaryItems[0]);
        Assert.Equal("Naprawiono modal przesuwania zajęć.", release.SummaryItems[1]);
        Assert.Equal("Zaktualizowano lokalizację EN w Notatkach.", release.SummaryItems[2]);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{ invalid json")]
    [InlineData("""[{"draft": true, "tag_name": "v9.9.9", "name": "Draft"}]""")]
    public void ParseLatestReleaseJson_ReturnsNullForEmptyMalformedOrDraftOnly(string json)
    {
        Assert.Null(GitHubReleaseService.ParseLatestReleaseJson(json));
    }

    [Fact]
    public void SummarizeMarkdown_StripsSyntaxAndTruncatesLongItems()
    {
        var longText = string.Join(" ", Enumerable.Repeat("bardzodlugizapiszmiany", 15));
        var markdown = $"""
            <!-- hidden comment -->
            # Główny nagłówek
            ### Podnagłówek

            - **Ważna** poprawka w `PdfExportService` i [dokumentacji](https://example.com/docs)
            * __Drugi__ punkt z `code`
            - {longText}
            - Czwarty punkt
            """;

        var summary = GitHubReleaseService.SummarizeMarkdown(markdown);

        Assert.Equal(3, summary.Count);
        Assert.Equal("Ważna poprawka w PdfExportService i dokumentacji", summary[0]);
        Assert.Equal("Drugi punkt z code", summary[1]);
        Assert.EndsWith("…", summary[2]);
        Assert.True(summary[2].Length <= 171);

        var headingsOnly = GitHubReleaseService.SummarizeMarkdown("# Wersja **beta** [link](https://example.com)");
        Assert.Single(headingsOnly);
        Assert.Equal("Wersja beta link", headingsOnly[0]);
    }

    [Theory]
    [InlineData("https://github.com/L0CZ3K/UniAvio/releases/tag/v1.0.0-preview.6", "https://github.com/L0CZ3K/UniAvio/releases/tag/v1.0.0-preview.6")]
    [InlineData("https://github.com/L0CZ3K/UniAvio/releases", "https://github.com/L0CZ3K/UniAvio/releases")]
    [InlineData("https://evil.example/L0CZ3K/UniAvio/releases", GitHubReleaseService.FallbackReleasesUrl)]
    [InlineData("https://github.com/L0CZ3K/OtherRepo/releases", GitHubReleaseService.FallbackReleasesUrl)]
    [InlineData("http://github.com/L0CZ3K/UniAvio/releases", GitHubReleaseService.FallbackReleasesUrl)]
    [InlineData("javascript:alert(1)", GitHubReleaseService.FallbackReleasesUrl)]
    [InlineData("https://github.com/L0CZ3K/UniAvio/releases\r\nfoo", GitHubReleaseService.FallbackReleasesUrl)]
    [InlineData(null, GitHubReleaseService.FallbackReleasesUrl)]
    [InlineData("", GitHubReleaseService.FallbackReleasesUrl)]
    public void SanitizeReleaseUrl_AllowsOnlyUniAvioHttpsRepoPrefix(string? input, string expected)
    {
        Assert.Equal(expected, GitHubReleaseService.SanitizeReleaseUrl(input));
    }

    [Fact]
    public async Task GetLatestReleaseAsync_UsesCacheETag304AndFallbacksSafely()
    {
        var tempCache = Path.Combine(Path.GetTempPath(), $"uniavio_gh_test_{Guid.NewGuid():N}.json");
        try
        {
            var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
            bool online = true;
            int callCount = 0;
            string? lastIfNoneMatch = null;
            string? lastUserAgent = null;
            bool acceptGithubJson = false;
            Func<HttpResponseMessage> nextResponse = () =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(SamplePreReleaseJson, Encoding.UTF8, "application/json")
                };
                r.Headers.ETag = new EntityTagHeaderValue("\"etag-v6\"");
                return r;
            };

            using var http = new HttpClient(new StubHandler(req =>
            {
                callCount++;
                lastIfNoneMatch = req.Headers.IfNoneMatch.ToString();
                lastUserAgent = req.Headers.UserAgent.ToString();
                acceptGithubJson = req.Headers.Accept.Any(a => a.MediaType == "application/vnd.github+json");
                return nextResponse();
            }));

            using var svc = new GitHubReleaseService(http, tempCache, () => online, () => now);

            // 1. Pierwsze pobranie: wysyła User-Agent + Accept
            var first = await svc.GetLatestReleaseAsync();
            Assert.NotNull(first);
            Assert.Equal("v1.0.0-preview.6", first.TagName);
            Assert.Equal(1, callCount);
            Assert.Equal("UniAvio", lastUserAgent);
            Assert.True(acceptGithubJson);

            // 2. W oknie 6h: brak kolejnego requestu
            now = now.AddHours(2);
            var cached = await svc.GetLatestReleaseAsync();
            Assert.Equal("v1.0.0-preview.6", cached?.TagName);
            Assert.Equal(1, callCount);

            // 3. Po 6h: wysyła If-None-Match i obsługuje 304 Not Modified
            now = now.AddHours(5);
            nextResponse = () => new HttpResponseMessage(HttpStatusCode.NotModified);
            var after304 = await svc.GetLatestReleaseAsync();
            Assert.Equal("v1.0.0-preview.6", after304?.TagName);
            Assert.Equal(2, callCount);
            Assert.Equal("\"etag-v6\"", lastIfNoneMatch);

            // 4. Kolejne 1h po 304: cache nadal świeży
            now = now.AddHours(1);
            await svc.GetLatestReleaseAsync();
            Assert.Equal(2, callCount);

            // 5. Po 6h HTTP 429 oraz puste [] zachowują ostatnie wydanie z cache
            now = now.AddHours(6);
            nextResponse = () => new HttpResponseMessage((HttpStatusCode)429);
            Assert.Equal("v1.0.0-preview.6", (await svc.GetLatestReleaseAsync())?.TagName);

            nextResponse = () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            };
            Assert.Equal("v1.0.0-preview.6", (await svc.GetLatestReleaseAsync())?.TagName);

            // 6. Offline zwraca cache bez błędu
            now = now.AddHours(7);
            online = false;
            var offlineCallsBefore = callCount;
            Assert.Equal("v1.0.0-preview.6", (await svc.GetLatestReleaseAsync())?.TagName);
            Assert.Equal(offlineCallsBefore, callCount);
        }
        finally
        {
            if (File.Exists(tempCache)) File.Delete(tempCache);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
