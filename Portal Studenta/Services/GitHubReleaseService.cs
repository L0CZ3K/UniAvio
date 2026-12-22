using System.Net;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Portal_Studenta.Services;

public sealed record GitHubReleaseSummary(string TagName, string Name, IReadOnlyList<string> SummaryItems, string HtmlUrl, bool IsPrerelease);

public sealed class GitHubReleaseService : IDisposable
{
    public const string ReleasesApiUrl = "https://api.github.com/repos/L0CZ3K/UniAvio/releases?per_page=1";
    public const string AllowedRepoUrlPrefix = "https://github.com/L0CZ3K/UniAvio/";
    public const string FallbackReleasesUrl = "https://github.com/L0CZ3K/UniAvio/releases";
    public static readonly TimeSpan CacheDuration = TimeSpan.FromHours(6);

    private static readonly Regex HtmlCommentRegex = new("<!--.*?-->", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex HeadingRegex = new(@"^#{1,6}\s*", RegexOptions.Compiled);
    private static readonly Regex BulletRegex = new(@"^\s*(?:[-*+•]|\d+[.)])\s+(?:\[[ xX]\]\s+)?", RegexOptions.Compiled);
    private static readonly Regex RuleRegex = new(@"^\s*(?:[-*_]\s*){3,}$", RegexOptions.Compiled);
    private static readonly Regex LinkRegex = new(@"!?\[([^\]]*)\]\([^)]+\)", RegexOptions.Compiled);
    private static readonly Regex EmphasisRegex = new(@"(?<!\w)[*_]([^*_]+)[*_](?!\w)", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    private sealed record CachedEntry(DateTimeOffset CheckedAtUtc, string? ETag, string? RawJson);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _cachePath;
    private readonly Func<bool> _isOnline;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private CachedEntry? _memoryCache;
    private int _disposed;

    public GitHubReleaseService() : this(null, null, null, null) { }

    public GitHubReleaseService(HttpClient? httpClient, string? cacheFilePath, Func<bool>? isOnline = null, Func<DateTimeOffset>? utcNow = null)
    {
        _ownsHttp = httpClient == null;
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2), SslOptions = { EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 } }) { Timeout = TimeSpan.FromSeconds(7) };
#if !TEST_PROJECT
        _cachePath = cacheFilePath ?? Path.Combine(FileSystem.CacheDirectory, "github_release_cache.json");
        _isOnline = isOnline ?? NetworkStatusHelper.IsInternetAvailable;
#else
        _cachePath = cacheFilePath ?? Path.Combine(Path.GetTempPath(), "github_release_cache.json");
        _isOnline = isOnline ?? (() => true);
#endif
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public static string SanitizeReleaseUrl(string? url)
    {
        var t = url?.Trim();
        return !string.IsNullOrEmpty(t) && t.IndexOfAny(['\r', '\n', ' ', '\t']) < 0
               && t.StartsWith(AllowedRepoUrlPrefix, StringComparison.OrdinalIgnoreCase)
               && Uri.TryCreate(t, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
               && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(uri.UserInfo)
            ? t
            : FallbackReleasesUrl;
    }

    public static IReadOnlyList<string> SummarizeMarkdown(string? markdown, int maxItems = 3, int maxCharsPerItem = 170)
    {
        if (string.IsNullOrWhiteSpace(markdown) || maxItems <= 0) return Array.Empty<string>();
        List<string> bullets = [], prose = [], headings = [];
        bool inCode = false;
        foreach (var raw in HtmlCommentRegex.Replace(markdown.Replace("\r\n", "\n"), "").Split('\n'))
        {
            var t = raw.Trim();
            if (t.StartsWith("```", StringComparison.Ordinal)) { inCode = !inCode; continue; }
            if (inCode || t.Length == 0 || RuleRegex.IsMatch(t)) continue;
            var (list, stripped) = t.StartsWith('#') ? (headings, HeadingRegex.Replace(t, ""))
                : BulletRegex.IsMatch(raw) ? (bullets, BulletRegex.Replace(raw, ""))
                : (t.StartsWith("**Full Changelog**", StringComparison.OrdinalIgnoreCase) || t.StartsWith("Full Changelog:", StringComparison.OrdinalIgnoreCase))
                    ? (null, "") : (prose, t.TrimStart('>').Trim());
            if (list == null) continue;
            var clean = CleanInline(stripped);
            if (clean.Length > 0) list.Add(Truncate(clean, maxCharsPerItem));
        }
        return (bullets.Count > 0 ? bullets : prose.Count > 0 ? prose : headings).Take(maxItems).ToList();
    }

    private static string CleanInline(string s) => WhitespaceRegex.Replace(EmphasisRegex.Replace(
        LinkRegex.Replace(s, "$1").Replace("**", "").Replace("__", "").Replace("~~", "").Replace("`", ""), "$1"), " ").Trim();

    private static string Truncate(string s, int max) => s.Length <= max ? s
        : s[..(s.LastIndexOf(' ', max - 1) is var cut && cut > 80 ? cut : max - 1)].TrimEnd(',', ';', ':', '.', ' ', '-') + "…";

    public static GitHubReleaseSummary? ParseLatestReleaseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object || (el.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True)) continue;
                var tag = el.TryGetProperty("tag_name", out var tp) ? tp.GetString()?.Trim() : null;
                var name = el.TryGetProperty("name", out var np) ? np.GetString()?.Trim() : null;
                if (string.IsNullOrEmpty(tag) && string.IsNullOrEmpty(name)) continue;
                var resolvedTag = !string.IsNullOrEmpty(tag) ? tag : name!;
                return new GitHubReleaseSummary(resolvedTag, !string.IsNullOrEmpty(name) ? name : resolvedTag,
                    SummarizeMarkdown(el.TryGetProperty("body", out var bp) ? bp.GetString() : null),
                    SanitizeReleaseUrl(el.TryGetProperty("html_url", out var hp) ? hp.GetString() : null),
                    el.TryGetProperty("prerelease", out var pp) && pp.ValueKind == JsonValueKind.True);
            }
            return null;
        }
        catch (JsonException) { return null; }
    }

    public GitHubReleaseSummary? TryGetCachedRelease() => ParseLatestReleaseJson(ReadCache()?.RawJson);

    public async Task<GitHubReleaseSummary?> GetLatestReleaseAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return TryGetCachedRelease();
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cached = ReadCache();
            var cachedSummary = ParseLatestReleaseJson(cached?.RawJson);
            var now = _utcNow();
            if ((cached != null && now >= cached.CheckedAtUtc && now - cached.CheckedAtUtc < CacheDuration) || !_isOnline()) return cachedSummary;
            using var req = new HttpRequestMessage(HttpMethod.Get, ReleasesApiUrl);
            req.Headers.UserAgent.ParseAdd("UniAvio");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            if (!string.IsNullOrWhiteSpace(cached?.ETag)) req.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);
            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.NotModified && cached != null) { WriteCache(cached with { CheckedAtUtc = now }); return cachedSummary; }
            if (!res.IsSuccessStatusCode) return cachedSummary;
            var json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = ParseLatestReleaseJson(json);
            WriteCache(parsed != null ? new CachedEntry(now, res.Headers.ETag?.ToString(), json)
                : cachedSummary != null && cached != null ? cached with { CheckedAtUtc = now } : new CachedEntry(now, res.Headers.ETag?.ToString(), "[]"));
            return parsed ?? cachedSummary;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return ParseLatestReleaseJson(ReadCache()?.RawJson); }
        finally { _lock.Release(); }
    }

    private CachedEntry? ReadCache() { if (_memoryCache == null) { try { if (File.Exists(_cachePath)) _memoryCache = JsonSerializer.Deserialize<CachedEntry>(File.ReadAllText(_cachePath)); } catch { } } return _memoryCache; }
    private void WriteCache(CachedEntry e) { _memoryCache = e; try { if (Path.GetDirectoryName(_cachePath) is { Length: > 0 } dir) Directory.CreateDirectory(dir); File.WriteAllText(_cachePath, JsonSerializer.Serialize(e)); } catch { } }
    public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) != 0) return; _lock.Dispose(); if (_ownsHttp) _http.Dispose(); }
}
