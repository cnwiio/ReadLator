using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using SmartReader;

namespace NovelTranslator.Core.Export;

public enum WebImportRangeMode
{
    ByCount,
    ByRange
}

public sealed record WebMultiImportOptions(
    string Url,
    WebImportRangeMode Mode = WebImportRangeMode.ByCount,
    int Count = 1,
    int StartChapter = 1,
    int EndChapter = 10)
{
    public int EffectiveCount => Mode == WebImportRangeMode.ByRange
        ? Math.Clamp(Math.Abs(EndChapter - StartChapter) + 1, 1, 200)
        : Math.Clamp(Count, 1, 200);
}

public sealed record WebChapterResult(
    string Title,
    string Content,
    string? NextChapterUrl = null,
    string? RawTitle = null,
    string? SourceUrl = null);

public static partial class WebChapterImportService
{
    public const int MaxResponseBytes = 5 * 1024 * 1024;
    private static readonly HttpClient HttpClient = CreateHttpClient();

    [GeneratedRegex(@"<\s*br\s*/?\s*>|</\s*(?:p|div|li|h[1-6])\s*>", RegexOptions.IgnoreCase, 200)]
    private static partial Regex BlockTagNewlineRegex();

    [GeneratedRegex(@"\{(?:n|0)\}", RegexOptions.IgnoreCase, 200)]
    private static partial Regex TemplatePlaceholderRegex();

    [GeneratedRegex(@"\s+", RegexOptions.None, 200)]
    private static partial Regex WhitespaceCollapseRegex();

    [GeneratedRegex(@"\n{3,}", RegexOptions.None, 200)]
    private static partial Regex MultiNewlineRegex();

    [GeneratedRegex(@"<meta\b[^>]*?\bcharset\s*=\s*[""']?\s*([a-zA-Z0-9_\-]+)", RegexOptions.IgnoreCase, 200)]
    private static partial Regex MetaCharsetRegex();

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            UseCookies = false,
            ConnectCallback = ConnectPublicHostAsync
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("th,en-US;q=0.9,en;q=0.8");
        return client;
    }

    private static async ValueTask<Stream> ConnectPublicHostAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var targetUri = new UriBuilder(Uri.UriSchemeHttps, context.DnsEndPoint.Host, context.DnsEndPoint.Port).Uri;
        IPAddress[] addresses = await ValidateHostDnsAsync(targetUri, cancellationToken);

        Exception? lastError = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw lastError ?? new SocketException((int)SocketError.HostNotFound);
    }

    public static Task<WebChapterResult> FetchReadableChapterAsync(string url, CancellationToken cancellationToken = default)
        => FetchReadableChapterAsync(url, HttpClient, cancellationToken);

    internal static async Task<WebChapterResult> FetchReadableChapterAsync(string url, HttpClient httpClient, CancellationToken cancellationToken = default)
    {
        var (finalUrl, html) = await FetchRawHtmlAsync(url, httpClient, cancellationToken);
        return ExtractFromHtml(finalUrl, html);
    }

    public static Task<int> FetchChaptersBatchAsync(
        WebMultiImportOptions options,
        Func<WebChapterResult, int, int, Task> onChapterFetched,
        CancellationToken cancellationToken = default)
        => FetchChaptersBatchAsync(options, onChapterFetched, HttpClient, 250, cancellationToken);

    internal static async Task<int> FetchChaptersBatchAsync(
        WebMultiImportOptions options,
        Func<WebChapterResult, int, int, Task> onChapterFetched,
        HttpClient? customClient = null,
        int delayMs = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(onChapterFetched);

        HttpClient client = customClient ?? HttpClient;
        string rawUrl = options.Url?.Trim() ?? string.Empty;
        int totalTarget = options.EffectiveCount;
        int startChapter = Math.Max(1, Math.Min(options.StartChapter, options.EndChapter));
        int endChapter = Math.Max(1, Math.Max(options.StartChapter, options.EndChapter));
        if (options.Mode == WebImportRangeMode.ByRange)
        {
            totalTarget = Math.Clamp(endChapter - startChapter + 1, 1, 200);
        }

        int imported = 0;

        // กรณี URL เป็นแม่แบบที่มี {n} หรือ {0}
        if (IsTemplateUrl(rawUrl))
        {
            int firstNum = options.Mode == WebImportRangeMode.ByRange ? startChapter : 1;
            for (int i = 0; i < totalTarget; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? targetUrl = TryReplaceUrlChapterNumber(rawUrl, firstNum + i);
                if (string.IsNullOrWhiteSpace(targetUrl)) break;

                if (i > 0 && delayMs > 0)
                {
                    await Task.Delay(delayMs, cancellationToken);
                }

                var chapter = await FetchReadableChapterAsync(targetUrl, client, cancellationToken);
                imported++;
                await onChapterFetched(chapter, imported, totalTarget);
            }
            return imported;
        }

        var (initialUrl, initialHtml) = await FetchRawHtmlAsync(rawUrl, client, cancellationToken);
        if (options.Mode == WebImportRangeMode.ByCount &&
            totalTarget == 1 &&
            TryExtractArticle(initialUrl, initialHtml, out var singleChapter, out _, out _))
        {
            imported = 1;
            await onChapterFetched(singleChapter!, 1, 1);
            return 1;
        }

        bool isTocPage = TryAnalyzePageForBatchImport(initialUrl, initialHtml, options.Mode, out var tocLinks, out var firstArticle);

        if (isTocPage)
        {
            var selected = SelectTocLinksForImport(tocLinks, options.Mode, totalTarget, startChapter, endChapter);
            if (selected.Count == 0)
            {
                throw new InvalidOperationException("ไม่พบตอนที่ตรงกับช่วงที่ระบุในหน้าสารบัญนี้");
            }

            int total = selected.Count;
            for (int i = 0; i < selected.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (i > 0 && delayMs > 0)
                {
                    await Task.Delay(delayMs, cancellationToken);
                }

                var chapter = await FetchReadableChapterAsync(selected[i].Url, client, cancellationToken);
                imported++;
                await onChapterFetched(chapter, imported, total);
            }

            return imported;
        }

        // หน้าเนื้อหาตอนเดียว -> ไล่ตามลิงก์ถัดไปหรือเลขตอนใน URL
        string? startPatternUrl = null;
        bool useRangeUrlPattern = false;
        if (options.Mode == WebImportRangeMode.ByRange)
        {
            int? detectedNum = ExtractUrlChapterNumber(initialUrl);
            if (detectedNum.HasValue && detectedNum.Value != startChapter)
            {
                startPatternUrl = TryReplaceUrlChapterNumber(initialUrl, startChapter);
                useRangeUrlPattern = !string.IsNullOrWhiteSpace(startPatternUrl);
            }
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? currentUrl = useRangeUrlPattern ? startPatternUrl : initialUrl;
        WebChapterResult? currentChapter = useRangeUrlPattern ? null : firstArticle;

        for (int i = 0; i < totalTarget; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (currentChapter == null)
            {
                string reqKey = NormalizeVisitedUrlKey(currentUrl);
                if (string.IsNullOrWhiteSpace(reqKey) || !visited.Add(reqKey))
                {
                    break;
                }

                if (i > 0 && delayMs > 0)
                {
                    await Task.Delay(delayMs, cancellationToken);
                }

                var fetched = await FetchReadableChapterAsync(currentUrl!, client, cancellationToken);
                string finalKey = NormalizeVisitedUrlKey(fetched.SourceUrl ?? currentUrl);
                if (!string.IsNullOrWhiteSpace(finalKey) &&
                    !string.Equals(finalKey, reqKey, StringComparison.OrdinalIgnoreCase) &&
                    !visited.Add(finalKey))
                {
                    break;
                }
                currentChapter = fetched;
            }
            else
            {
                visited.Add(NormalizeVisitedUrlKey(currentUrl));
                visited.Add(NormalizeVisitedUrlKey(currentChapter.SourceUrl));
            }

            imported++;
            await onChapterFetched(currentChapter, imported, totalTarget);

            if (i + 1 >= totalTarget) break;

            string? nextUrl = useRangeUrlPattern
                ? currentChapter.NextChapterUrl ?? TryReplaceUrlChapterNumber(initialUrl, startChapter + i + 1)
                : currentChapter.NextChapterUrl;

            string nextKey = NormalizeVisitedUrlKey(nextUrl);
            if (string.IsNullOrWhiteSpace(nextKey) || visited.Contains(nextKey))
            {
                break;
            }

            currentUrl = nextUrl;
            currentChapter = null;
        }

        if (imported == 0)
        {
            throw new InvalidOperationException(
                "ไม่พบเนื้อหาบทความในหน้าเว็บนี้ (เว็บอาจโหลดเนื้อหาด้วย JavaScript หรือมีระบบป้องกัน) กรุณาคัดลอกข้อความมาวางเอง");
        }

        return imported;
    }

    public static bool TryAnalyzePageForBatchImport(
        string pageUrl,
        string html,
        WebImportRangeMode mode,
        out IReadOnlyList<(string Url, int? ChapterNumber, string Title)> tocLinks,
        out WebChapterResult? firstArticle)
    {
        tocLinks = ExtractChapterLinksFromTocHtml(pageUrl, html);
        bool hasArticle = TryExtractArticle(pageUrl, html, out firstArticle, out int unitCount, out bool isSpecificNovelContainer);

        bool hasUrlChapterNum = ExtractUrlChapterNumber(pageUrl).HasValue;
        bool isTocPage = tocLinks.Count > 0 && (
            !hasArticle ||
            (!isSpecificNovelContainer && !hasUrlChapterNum && (
                (tocLinks.Count >= 5 && unitCount < 160) ||
                (tocLinks.Count >= 10 && unitCount < 350))));

        return isTocPage;
    }

    public static IReadOnlyList<(string Url, int? ChapterNumber, string Title)> SelectTocLinksForImport(
        IReadOnlyList<(string Url, int? ChapterNumber, string Title)> tocLinks,
        WebImportRangeMode mode,
        int count,
        int startChapter,
        int endChapter)
    {
        if (tocLinks.Count == 0) return Array.Empty<(string, int?, string)>();

        if (mode == WebImportRangeMode.ByRange)
        {
            int numberedCount = tocLinks.Count(l => l.ChapterNumber.HasValue);
            var matched = tocLinks
                .Where(l => l.ChapterNumber.HasValue && l.ChapterNumber.Value >= startChapter && l.ChapterNumber.Value <= endChapter)
                .ToList();

            if (matched.Count > 0 && (numberedCount >= 2 || matched.Count >= 2))
            {
                if (matched.Count >= 2 && matched[0].ChapterNumber > matched[^1].ChapterNumber)
                {
                    matched.Reverse();
                }
                return matched.Take(200).ToList();
            }

            int take = Math.Clamp(endChapter - startChapter + 1, 1, 200);
            var ordered = tocLinks.ToList();
            if (ordered.Count >= 2 && ordered[0].ChapterNumber.HasValue && ordered[^1].ChapterNumber.HasValue &&
                ordered[0].ChapterNumber > ordered[^1].ChapterNumber)
            {
                ordered.Reverse();
            }
            return ordered.Skip(Math.Max(0, startChapter - 1)).Take(take).ToList();
        }

        var orderedCount = tocLinks.ToList();
        if (orderedCount.Count >= 2 && orderedCount[0].ChapterNumber.HasValue && orderedCount[^1].ChapterNumber.HasValue &&
            orderedCount[0].ChapterNumber > orderedCount[^1].ChapterNumber)
        {
            orderedCount.Reverse();
        }
        return orderedCount.Take(Math.Clamp(count, 1, 200)).ToList();
    }

    private static bool IsRedirectStatusCode(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static async Task<(string FinalUrl, string Html)> FetchRawHtmlAsync(string url, HttpClient httpClient, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("ลิงก์ไม่ถูกต้อง กรุณาระบุ URL ที่ขึ้นต้นด้วย http:// หรือ https://", nameof(url));
        }

        if (IsBlockedUri(uri))
        {
            throw new ArgumentException("ไม่อนุญาตให้ดึงข้อมูลจากเครือข่ายภายในหรือ localhost", nameof(url));
        }

        const int maxRedirects = 5;
        Uri currentUri = uri;
        HttpResponseMessage? response = null;

        try
        {
            for (int hop = 0; ; hop++)
            {
                response = await httpClient.GetAsync(currentUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (IsRedirectStatusCode(response.StatusCode) && response.Headers.Location != null)
                {
                    if (hop >= maxRedirects)
                    {
                        throw new HttpRequestException($"เว็บไซต์มีการ Redirect เกิน {maxRedirects} ครั้ง", null, response.StatusCode);
                    }

                    Uri location = response.Headers.Location;
                    Uri nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                    response.Dispose();
                    response = null;

                    if (nextUri.Scheme != Uri.UriSchemeHttp && nextUri.Scheme != Uri.UriSchemeHttps)
                    {
                        throw new ArgumentException("ไม่อนุญาตให้ Redirect ไปยังโปรโตคอลที่ไม่ปลอดภัย", nameof(url));
                    }
                    if (IsBlockedUri(nextUri))
                    {
                        throw new ArgumentException("ไม่อนุญาตให้ Redirect ไปยังเครือข่ายภายในหรือ localhost", nameof(url));
                    }

                    currentUri = nextUri;
                    continue;
                }
                break;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"เว็บไซต์ตอบกลับรหัส {(int)response.StatusCode} ({response.ReasonPhrase}) — เว็บอาจมีระบบป้องกันบอท กรุณาคัดลอกข้อความมาวางเอง",
                    null,
                    response.StatusCode);
            }

            Uri finalUri = response.RequestMessage?.RequestUri ?? currentUri;
            if (IsBlockedUri(finalUri))
            {
                throw new ArgumentException("ไม่อนุญาตให้ดึงข้อมูลจากเครือข่ายภายในหรือ localhost", nameof(url));
            }

            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mediaType) &&
                !mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) &&
                !mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException($"URL ไม่ใช่หน้าเว็บ HTML หรือข้อความ ({mediaType})");
            }

            if (response.Content.Headers.ContentLength > MaxResponseBytes)
            {
                throw new NotSupportedException("หน้าเว็บมีขนาดใหญ่เกิน 5 MB");
            }

            string html = await ReadContentWithLimitAsync(response.Content, MaxResponseBytes, cancellationToken);
            return (finalUri.ToString(), html);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("เชื่อมต่อเว็บไซต์นานเกินกำหนด กรุณาลองใหม่หรือคัดลอกข้อความมาวางเอง");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == null)
        {
            throw new HttpRequestException(
                $"ไม่สามารถดึงหน้าเว็บได้ ({ex.Message}) — เว็บอาจบล็อกการเข้าถึงหรือต้องใช้เบราว์เซอร์ กรุณาคัดลอกข้อความมาวางเอง", ex);
        }
        finally
        {
            response?.Dispose();
        }
    }

    public static WebChapterResult ExtractFromHtml(string url, string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            throw new InvalidOperationException("หน้าเว็บไม่มีเนื้อหา HTML");
        }

        if (!TryExtractArticle(url, html, out var result, out _, out _))
        {
            throw new InvalidOperationException(
                "ไม่พบเนื้อหาบทความในหน้าเว็บนี้ (เว็บอาจโหลดเนื้อหาด้วย JavaScript หรือมีระบบป้องกัน) กรุณาคัดลอกข้อความมาวางเอง");
        }

        return result!;
    }

    private static bool TryExtractArticle(
        string url,
        string html,
        out WebChapterResult? result,
        out int unitCount,
        out bool isSpecificNovelContainer)
    {
        result = null;
        unitCount = 0;
        isSpecificNovelContainer = false;

        if (string.IsNullOrWhiteSpace(html)) return false;

        var parser = new HtmlParser();
        using var doc = parser.ParseDocument(html);

        // ดึงชื่อเรื่องและลิงก์ตอนถัดไปจาก DOM เดิมก่อนลบโหนดรบกวน
        string? detectedStoryTitle = TryExtractStoryTitleFromDocument(doc);
        string? nextUrl = ExtractNextChapterUrlFromDocument(url, doc);

        bool domOk = TryExtractFromNovelDom(doc, parser, out string? domRawTitle, out string domContent, out bool domSpecific);

        string normalized;
        string? rawTitle;
        if (domOk && domSpecific)
        {
            normalized = domContent;
            rawTitle = domRawTitle;
            isSpecificNovelContainer = true;
        }
        else
        {
            var reader = new Reader(url, html);
            var article = reader.GetArticle();
            string readerText = article != null && !string.IsNullOrWhiteSpace(article.TextContent)
                ? NormalizeText(article.TextContent)
                : string.Empty;
            bool readerOk = article != null &&
                !string.IsNullOrWhiteSpace(readerText) &&
                (article.IsReadable || readerText.Length >= 80);

            if (domOk && (!readerOk || domContent.Length > readerText.Length * 1.2))
            {
                normalized = domContent;
                rawTitle = !string.IsNullOrWhiteSpace(domRawTitle) ? domRawTitle : article?.Title;
                isSpecificNovelContainer = domSpecific;
            }
            else if (readerOk)
            {
                normalized = readerText;
                rawTitle = article!.Title;
            }
            else
            {
                if (ContainsFontCipherObfuscation(html, checkRawHtmlBody: true))
                {
                    throw CreateFontCipherNotSupportedException();
                }
                return false;
            }
        }

        if (ContainsFontCipherObfuscation(normalized, htmlHint: html))
        {
            throw CreateFontCipherNotSupportedException();
        }

        int spaceWords = normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        unitCount = Math.Max(spaceWords, normalized.Length / 5);

        string title = SmartChapterNaming.ResolveTitle(rawTitle, normalized, 0, detectedStoryTitle, url);
        result = new WebChapterResult(title, normalized, nextUrl, rawTitle, url);
        return true;
    }

    internal static bool ContainsFontCipherObfuscation(string text, string? htmlHint = null, bool checkRawHtmlBody = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        string inspectText = text;
        string? rawHtml = htmlHint ?? (checkRawHtmlBody ? text : null);
        bool mentionsGlyphShield = rawHtml != null &&
            rawHtml.Contains("GlyphShield", StringComparison.OrdinalIgnoreCase);

        if (checkRawHtmlBody)
        {
            if (!mentionsGlyphShield) return false;
            var doc = new HtmlParser().ParseDocument(text);
            foreach (var el in doc.QuerySelectorAll("script, style, noscript").ToList())
            {
                el.Remove();
            }
            inspectText = doc.Body?.TextContent ?? string.Empty;
        }

        int puaCount = 0;
        int visibleCount = 0;
        foreach (var rune in inspectText.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)) continue;
            visibleCount++;
            int cp = rune.Value;
            if ((cp >= 0xE000 && cp <= 0xF8FF) ||
                (cp >= 0xF0000 && cp <= 0xFFFFD) ||
                (cp >= 0x100000 && cp <= 0x10FFFD))
            {
                puaCount++;
            }
        }

        if (mentionsGlyphShield && puaCount >= 3) return true;
        if (puaCount >= 20) return true;
        return puaCount >= 5 && visibleCount > 0 && (double)puaCount / visibleCount >= 0.15;
    }

    private static NotSupportedException CreateFontCipherNotSupportedException()
        => new("เว็บนี้ใช้ระบบเข้ารหัสฟอนต์ป้องกันการคัดลอก (Font Cipher / GlyphShield) ซึ่งทำให้อักษรที่ดึงมาเป็นรหัสเพี้ยนและไม่สามารถถอดรหัสอัตโนมัติได้");

    private static readonly string[] NovelDomSelectors =
    {
        ".reading-content .text-left",
        ".reading-content",
        ".epcontent",
        ".chapter-content",
        "#chapter-content",
        "#chr-content",
        "#chapter-body",
        ".chapter-body",
        ".cha-words",
        ".novel-content",
        ".txtnav",
        ".entry-content .text-left",
        ".entry-content",
        "article"
    };

    private static readonly Regex HiddenStyleRegex = new(
        @"(?:display\s*:\s*none|visibility\s*:\s*hidden|font-size\s*:\s*0(?:px|pt|em|rem|%)?(?:\s*;|\s*$)|opacity\s*:\s*0(?:\s*;|\s*$))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool TryExtractFromNovelDom(string html, out string? rawTitle, out string content)
        => TryExtractFromNovelDom(html, out rawTitle, out content, out _);

    private static bool TryExtractFromNovelDom(string html, out string? rawTitle, out string content, out bool isSpecificNovelContainer)
    {
        rawTitle = null;
        content = string.Empty;
        isSpecificNovelContainer = false;

        if (string.IsNullOrWhiteSpace(html)) return false;

        var parser = new HtmlParser();
        using var doc = parser.ParseDocument(html);
        return TryExtractFromNovelDom(doc, parser, out rawTitle, out content, out isSpecificNovelContainer);
    }

    private static bool TryExtractFromNovelDom(IDocument doc, HtmlParser parser, out string? rawTitle, out string content, out bool isSpecificNovelContainer)
    {
        rawTitle = null;
        content = string.Empty;
        isSpecificNovelContainer = false;

        foreach (var selector in new[] { "#chapter-heading", ".chapter-title", "h1.entry-title", "h1" })
        {
            string? heading = doc.QuerySelector(selector)?.TextContent;
            string cleanHeading = NormalizeWhitespace(heading ?? string.Empty);
            if (cleanHeading.Length is >= 2 and <= 150)
            {
                rawTitle = cleanHeading;
                break;
            }
        }
        rawTitle ??= NormalizeWhitespace(doc.Title ?? string.Empty);

        foreach (var noise in doc.QuerySelectorAll(
            "script, style, noscript, iframe, svg, canvas, nav, header, footer, form, button, .sharedaddy, .jp-relatedposts, .code-block, .ads, .ad-container, .post-rating, .wp-post-navigation, .nav-links, .c-blog-post .entry-header, [hidden]").ToList())
        {
            noise.Remove();
        }

        foreach (var el in doc.QuerySelectorAll("[style]").ToList())
        {
            string? styleAttr = el.GetAttribute("style");
            if (!string.IsNullOrWhiteSpace(styleAttr) && HiddenStyleRegex.IsMatch(styleAttr))
            {
                el.Remove();
            }
        }

        foreach (string selector in NovelDomSelectors)
        {
            var container = doc.QuerySelector(selector);
            if (container == null) continue;

            string blockHtml = BlockTagNewlineRegex().Replace(container.InnerHtml, "\n");
            using var fragDoc = parser.ParseDocument($"<div>{blockHtml}</div>");
            string fullText = NormalizeText(fragDoc.Body?.TextContent ?? string.Empty);

            var paragraphs = container.QuerySelectorAll("p")
                .Select(p => NormalizeWhitespace(p.TextContent))
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();
            string pText = paragraphs.Count > 0 ? string.Join("\n\n", paragraphs) : string.Empty;

            string extracted = pText.Length >= fullText.Length * 0.75 && pText.Length >= 80
                ? pText
                : fullText;

            if (extracted.Length >= 80)
            {
                content = extracted;
                isSpecificNovelContainer = !selector.Equals("article", StringComparison.Ordinal);
                return true;
            }
        }

        return false;
    }

    internal static string? TryExtractStoryTitleFromHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        using var doc = new HtmlParser().ParseDocument(html);
        return TryExtractStoryTitleFromDocument(doc);
    }

    private static string? TryExtractStoryTitleFromDocument(IDocument doc)
    {
        foreach (var selector in new[]
                 {
                     "meta[property='og:novel:book_name']",
                     "meta[name='novel_name']",
                     "meta[name='book_name']"
                 })
        {
            string? content = doc.QuerySelector(selector)?.GetAttribute("content");
            string clean = NormalizeWhitespace(content ?? string.Empty);
            if (clean.Length is >= 2 and <= 120) return clean;
        }

        foreach (var selector in new[]
                 {
                     ".novel-title",
                     ".book-title",
                     ".series-title",
                     ".story-title",
                     ".fic-title"
                 })
        {
            string? text = doc.QuerySelector(selector)?.TextContent;
            string clean = NormalizeWhitespace(text ?? string.Empty);
            if (clean.Length is >= 2 and <= 120) return clean;
        }

        return null;
    }

    private static readonly string[] NextTextExact =
    {
        "next", "next chapter", "next page", "next >", "next »", "next →",
        "ตอนถัดไป", "ตอนต่อไป", "ถัดไป", "บทถัดไป", "บทต่อไป", "ตอนหน้า", "บทหน้า", "หน้าถัดไป", "ต่อไป",
        "next chapter >", "next chapter »",
        "下一章", "下一节", "下一页", "次へ", "次の話", "다음화"
    };

    private static readonly string[] NextSymbolTextExact =
    {
        ">", "»", "→"
    };

    private static readonly string[] NextAttrMarkers =
    {
        "next-chap", "next_chap", "btn-next", "btn_next", "next-btn", "next_btn",
        "chr-next", "next_url", "nextchapter", "chap-next", "chap_next", "chapter-next", "chapter_next",
        "next_page", "next-page", "nav-next", "next-post", "post-next",
        "next-link", "next_link", "nextlink", "next-ep", "next_ep", "next-article"
    };

    public static string? ExtractNextChapterUrl(string currentUrl, string html)
    {
        if (string.IsNullOrWhiteSpace(currentUrl) || string.IsNullOrWhiteSpace(html))
        {
            return TryIncrementUrlChapterNumber(currentUrl);
        }

        using var doc = new HtmlParser().ParseDocument(html);
        return ExtractNextChapterUrlFromDocument(currentUrl, doc);
    }

    private static string? ExtractNextChapterUrlFromDocument(string currentUrl, IDocument doc)
    {
        if (string.IsNullOrWhiteSpace(currentUrl) || !Uri.TryCreate(currentUrl.Trim(), UriKind.Absolute, out var baseUri))
        {
            return null;
        }

        string currentClean = StripFragment(baseUri).ToString();

        foreach (var link in doc.QuerySelectorAll("link[rel]"))
        {
            if (HasRelToken(link.GetAttribute("rel"), "next"))
            {
                string? candidate = ResolveSafeUrl(baseUri, link.GetAttribute("href"), currentClean);
                if (candidate != null) return candidate;
            }
        }

        foreach (var anchor in doc.QuerySelectorAll("a[href]"))
        {
            if (HasRelToken(anchor.GetAttribute("rel"), "next"))
            {
                string? candidate = ResolveSafeUrl(baseUri, anchor.GetAttribute("href"), currentClean);
                if (candidate != null) return candidate;
            }
        }

        string? symbolFallback = null;
        foreach (var anchor in doc.QuerySelectorAll("a[href]"))
        {
            string text = NormalizeWhitespace(anchor.TextContent).ToLowerInvariant();
            string aria = (anchor.GetAttribute("aria-label") ?? string.Empty).Trim().ToLowerInvariant();
            string title = (anchor.GetAttribute("title") ?? string.Empty).Trim().ToLowerInvariant();
            string id = (anchor.GetAttribute("id") ?? string.Empty).Trim().ToLowerInvariant();
            string cls = (anchor.GetAttribute("class") ?? string.Empty).Trim().ToLowerInvariant();
            string parentId = (anchor.ParentElement?.GetAttribute("id") ?? string.Empty).Trim().ToLowerInvariant();
            string parentCls = (anchor.ParentElement?.GetAttribute("class") ?? string.Empty).Trim().ToLowerInvariant();

            if (cls.Contains("disabled") || cls.Contains("prev") || id.Contains("prev") ||
                parentCls.Contains("disabled") || parentCls.Contains("prev") || parentId.Contains("prev"))
            {
                continue;
            }

            if (anchor.Closest("#comments, .comments, .comment-list, .comment-navigation") != null)
            {
                continue;
            }

            bool isTextMatch = (text.Length > 0 && text.Length <= 40 && IsNextLabel(text))
                || (aria.Length > 0 && aria.Length <= 40 && IsNextLabel(aria))
                || (title.Length > 0 && title.Length <= 40 && IsNextLabel(title));

            bool isAttrMatch = IsNextAttrMatch(id, cls) || IsNextAttrMatch(parentId, parentCls);

            if (isTextMatch || isAttrMatch)
            {
                string? candidate = ResolveSafeUrl(baseUri, anchor.GetAttribute("href"), currentClean);
                if (candidate != null) return candidate;
            }

            if (symbolFallback == null &&
                NextSymbolTextExact.Contains(text, StringComparer.Ordinal) &&
                anchor.Closest("header, footer, aside, .sidebar, #sidebar") == null)
            {
                symbolFallback = ResolveSafeUrl(baseUri, anchor.GetAttribute("href"), currentClean);
            }
        }

        string? selectNext = TryExtractNextChapterFromSelect(doc, baseUri, currentClean);
        if (selectNext != null) return selectNext;

        if (symbolFallback != null) return symbolFallback;

        return TryIncrementUrlChapterNumber(currentClean);
    }

    private static bool IsNextAttrMatch(string id, string cls)
        => HasClassToken(cls, "next")
            || NextAttrMarkers.Any(m => id.Contains(m, StringComparison.Ordinal) || cls.Contains(m, StringComparison.Ordinal));

    private static bool HasClassToken(string classAttr, string token)
    {
        if (string.IsNullOrWhiteSpace(classAttr)) return false;
        return classAttr.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Any(c => c.Equals(token, StringComparison.OrdinalIgnoreCase));
    }

    private static string? TryExtractNextChapterFromSelect(AngleSharp.Dom.IDocument doc, Uri baseUri, string currentClean)
    {
        string baseHost = NormalizeHost(baseUri.Host);
        foreach (var select in doc.QuerySelectorAll("select"))
        {
            var options = select.QuerySelectorAll("option").ToList();
            if (options.Count < 2) continue;

            var urls = new string?[options.Count];
            int validUrlCount = 0;
            int selectedIdx = -1;

            for (int i = 0; i < options.Count; i++)
            {
                var opt = options[i];
                string raw = (opt.GetAttribute("data-redirect")
                    ?? opt.GetAttribute("data-url")
                    ?? opt.GetAttribute("value")
                    ?? string.Empty).Trim();

                bool looksLikeChapterOptionUrl = raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || raw.StartsWith('/')
                    || raw.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                    || raw.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)
                    || TextChapterNumRegex.IsMatch(NormalizeWhitespace(opt.TextContent));

                if (looksLikeChapterOptionUrl &&
                    !raw.StartsWith('#') &&
                    !raw.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) &&
                    Uri.TryCreate(baseUri, raw, out var resolved) &&
                    (resolved.Scheme == Uri.UriSchemeHttp || resolved.Scheme == Uri.UriSchemeHttps) &&
                    !IsBlockedUri(resolved) &&
                    string.Equals(NormalizeHost(resolved.Host), baseHost, StringComparison.OrdinalIgnoreCase))
                {
                    string clean = StripFragment(resolved).ToString();
                    urls[i] = clean;
                    validUrlCount++;
                    if (selectedIdx < 0 && (opt.HasAttribute("selected") || string.Equals(clean, currentClean, StringComparison.OrdinalIgnoreCase)))
                    {
                        selectedIdx = i;
                    }
                }
                else if (selectedIdx < 0 && opt.HasAttribute("selected"))
                {
                    selectedIdx = i;
                }
            }

            if (validUrlCount < 2 || selectedIdx < 0) continue;

            int? firstNum = ExtractOptionChapterNumber(options[0], urls[0]);
            int? lastNum = ExtractOptionChapterNumber(options[^1], urls[^1]);
            bool isDescending = firstNum.HasValue && lastNum.HasValue && firstNum.Value > lastNum.Value;
            int nextIdx = isDescending ? selectedIdx - 1 : selectedIdx + 1;

            if (nextIdx >= 0 && nextIdx < options.Count &&
                !string.IsNullOrWhiteSpace(urls[nextIdx]) &&
                !string.Equals(urls[nextIdx], currentClean, StringComparison.OrdinalIgnoreCase))
            {
                return urls[nextIdx];
            }
        }

        return null;
    }

    private static int? ExtractOptionChapterNumber(IElement option, string? optionUrl)
    {
        string text = NormalizeWhitespace(option.TextContent);
        var tm = TextChapterNumRegex.Match(text);
        if (tm.Success && int.TryParse(tm.Groups[1].Value, out int n)) return n;

        var lm = LeadingNumRegex.Match(text);
        if (lm.Success && int.TryParse(lm.Groups[1].Value, out int l)) return l;

        return !string.IsNullOrWhiteSpace(optionUrl) ? ExtractUrlChapterNumber(optionUrl) : null;
    }

    private static bool IsNextLabel(string lowerText)
    {
        if (lowerText.Contains("prev", StringComparison.Ordinal) ||
            lowerText.Contains("ก่อนหน้า", StringComparison.Ordinal) ||
            lowerText.Contains("ย้อนกลับ", StringComparison.Ordinal))
        {
            return false;
        }

        if (NextTextExact.Contains(lowerText, StringComparer.Ordinal))
        {
            return true;
        }

        return lowerText.StartsWith("next chapter", StringComparison.Ordinal)
            || lowerText.StartsWith("next ", StringComparison.Ordinal)
            || lowerText.StartsWith("ตอนถัดไป", StringComparison.Ordinal)
            || lowerText.StartsWith("ตอนต่อไป", StringComparison.Ordinal)
            || lowerText.StartsWith("ตอนหน้า", StringComparison.Ordinal)
            || lowerText.StartsWith("บทถัดไป", StringComparison.Ordinal)
            || lowerText.StartsWith("บทต่อไป", StringComparison.Ordinal)
            || lowerText.Contains("下一章", StringComparison.Ordinal);
    }

    private static bool HasRelToken(string? rel, string token)
    {
        if (string.IsNullOrWhiteSpace(rel)) return false;
        return rel.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Any(t => t.Equals(token, StringComparison.OrdinalIgnoreCase));
    }

    private static string? ResolveSafeUrl(Uri baseUri, string? href, string currentCleanUrl)
    {
        if (string.IsNullOrWhiteSpace(href)) return null;
        string trimmed = href.Trim();
        if (trimmed.StartsWith('#')
            || trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!Uri.TryCreate(baseUri, trimmed, out var resolved)) return null;
        if (resolved.Scheme != Uri.UriSchemeHttp && resolved.Scheme != Uri.UriSchemeHttps) return null;
        if (IsBlockedUri(resolved)) return null;
        if (!string.Equals(NormalizeHost(resolved.Host), NormalizeHost(baseUri.Host), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string clean = StripFragment(resolved).ToString();
        return string.Equals(clean, currentCleanUrl, StringComparison.OrdinalIgnoreCase) ? null : clean;
    }

    private static Uri StripFragment(Uri uri)
    {
        if (string.IsNullOrEmpty(uri.Fragment)) return uri;
        return new UriBuilder(uri) { Fragment = string.Empty }.Uri;
    }

    public static bool IsTemplateUrl(string url)
        => !string.IsNullOrWhiteSpace(url)
            && (url.Contains("{n}", StringComparison.OrdinalIgnoreCase) || url.Contains("{0}", StringComparison.OrdinalIgnoreCase));

    private static readonly Regex UrlNamedChapterRegex = new(
        @"(?i)(chapter|chap|ch|ep|episode|ตอนที่|บทที่|ตอน|บท)([-_=/\s]*)(\d+)",
        RegexOptions.Compiled);

    private static readonly Regex UrlTrailingNumberRegex = new(
        @"/(\d+)(/?(?:\.html?)?(?:\?.*)?)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string SafeUnescape(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch
        {
            return value;
        }
    }

    public static string? TryIncrementUrlChapterNumber(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || IsTemplateUrl(url)) return null;
        int? current = ExtractUrlChapterNumber(url);
        return current.HasValue ? TryReplaceUrlChapterNumber(url, current.Value + 1) : null;
    }

    private static string NormalizeVisitedUrlKey(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            ? StripFragment(uri).ToString()
            : url.Trim();
    }

    public static string? TryReplaceUrlChapterNumber(string? url, int targetChapter)
    {
        if (string.IsNullOrWhiteSpace(url) || targetChapter < 0) return null;

        string trimmed = url.Trim();
        if (IsTemplateUrl(trimmed))
        {
            return TemplatePlaceholderRegex().Replace(trimmed, targetChapter.ToString());
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        string pathAndQuery = SafeUnescape(uri.PathAndQuery);

        var namedMatches = UrlNamedChapterRegex.Matches(pathAndQuery);
        string? newPathAndQuery = null;

        if (namedMatches.Count > 0)
        {
            var last = namedMatches[^1];
            string digits = last.Groups[3].Value;
            string formatted = FormatPreservingPadding(digits, targetChapter);
            newPathAndQuery = string.Concat(
                pathAndQuery.AsSpan(0, last.Groups[3].Index),
                formatted,
                pathAndQuery.AsSpan(last.Groups[3].Index + digits.Length));
        }
        else
        {
            var trailing = UrlTrailingNumberRegex.Match(pathAndQuery);
            if (trailing.Success)
            {
                string digits = trailing.Groups[1].Value;
                string formatted = FormatPreservingPadding(digits, targetChapter);
                newPathAndQuery = string.Concat(
                    pathAndQuery.AsSpan(0, trailing.Groups[1].Index),
                    formatted,
                    pathAndQuery.AsSpan(trailing.Groups[1].Index + digits.Length));
            }
        }

        if (newPathAndQuery == null) return null;
        string origin = uri.GetLeftPart(UriPartial.Authority);
        return Uri.TryCreate(origin + newPathAndQuery, UriKind.Absolute, out var rebuilt)
            ? rebuilt.ToString()
            : origin + newPathAndQuery;
    }

    public static int? ExtractUrlChapterNumber(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        string pq = SafeUnescape(uri.PathAndQuery);

        var named = UrlNamedChapterRegex.Matches(pq);
        if (named.Count > 0 && int.TryParse(named[^1].Groups[3].Value, out int n))
        {
            return n;
        }

        var trailing = UrlTrailingNumberRegex.Match(pq);
        if (trailing.Success && int.TryParse(trailing.Groups[1].Value, out int t))
        {
            return t;
        }

        return null;
    }

    private static string FormatPreservingPadding(string originalDigits, int value)
    {
        if (originalDigits.Length > 1 && originalDigits.StartsWith('0'))
        {
            return value.ToString($"D{originalDigits.Length}");
        }
        return value.ToString();
    }

    private static readonly Regex TextChapterNumRegex = new(
        @"(?i)(?:chapter|chap|ch\.?|ep\.?|episode|ตอนที่|บทที่|第)\s*0*(\d+)",
        RegexOptions.Compiled);

    private static readonly Regex LeadingNumRegex = new(
        @"^0*(\d{1,5})(?:\s*[:\.\-–—\s]|$)",
        RegexOptions.Compiled);

    private static readonly Regex ChapterKeywordRegex = new(
        @"(?i)(?:chapter|chap|ch\.?\s*\d|ep\.?\s*\d|episode|ตอนที่|บทที่|ตอน\s*\d|บท\s*\d|第\s*\d+|/\d+/?(?:\.html?)?$)",
        RegexOptions.Compiled);

    public static IReadOnlyList<(string Url, int? ChapterNumber, string Title)> ExtractChapterLinksFromTocHtml(string pageUrl, string html)
    {
        if (string.IsNullOrWhiteSpace(pageUrl) || string.IsNullOrWhiteSpace(html) ||
            !Uri.TryCreate(pageUrl.Trim(), UriKind.Absolute, out var baseUri))
        {
            return Array.Empty<(string, int?, string)>();
        }

        string cleanPageUrl = StripFragment(baseUri).ToString();
        string baseHost = NormalizeHost(baseUri.Host);
        var doc = new HtmlParser().ParseDocument(html);
        foreach (var chrome in doc.QuerySelectorAll(
            "header, footer, aside, .sidebar, #sidebar, .widget, .related, .related-posts, .recommended, .comments, #comments, .breadcrumb, .breadcrumbs").ToList())
        {
            chrome.Remove();
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<(string Url, int? ChapterNumber, string Title, string[] Segments)>();

        foreach (var anchor in doc.QuerySelectorAll("a[href]"))
        {
            string? resolvedUrl = ResolveSafeUrl(baseUri, anchor.GetAttribute("href"), cleanPageUrl);
            if (resolvedUrl == null) continue;

            if (!Uri.TryCreate(resolvedUrl, UriKind.Absolute, out var resolvedUri)) continue;
            if (!string.Equals(NormalizeHost(resolvedUri.Host), baseHost, StringComparison.OrdinalIgnoreCase)) continue;

            string decodedPq = SafeUnescape(resolvedUri.PathAndQuery);
            string pqLower = decodedPq.ToLowerInvariant();
            if (pqLower.Contains("/page/", StringComparison.Ordinal)
                || pqLower.Contains("?page=", StringComparison.Ordinal)
                || pqLower.Contains("login", StringComparison.Ordinal)
                || pqLower.Contains("register", StringComparison.Ordinal)
                || pqLower.Contains("comment", StringComparison.Ordinal))
            {
                continue;
            }

            string text = NormalizeWhitespace(anchor.TextContent);
            if (text.Length > 180) continue;

            int? chapterNum = null;
            var tm = TextChapterNumRegex.Match(text);
            if (tm.Success && int.TryParse(tm.Groups[1].Value, out int parsedTextNum))
            {
                chapterNum = parsedTextNum;
            }
            else
            {
                var lm = LeadingNumRegex.Match(text);
                if (lm.Success && int.TryParse(lm.Groups[1].Value, out int parsedLeadNum))
                {
                    chapterNum = parsedLeadNum;
                }
                else
                {
                    chapterNum = ExtractUrlChapterNumber(resolvedUrl);
                }
            }

            bool looksLikeChapter = chapterNum.HasValue
                || ChapterKeywordRegex.IsMatch(text)
                || ChapterKeywordRegex.IsMatch(decodedPq);

            if (!looksLikeChapter) continue;
            if (!seen.Add(resolvedUrl)) continue;

            string title = string.IsNullOrWhiteSpace(text)
                ? (chapterNum.HasValue ? $"ตอนที่ {chapterNum.Value}" : resolvedUri.AbsolutePath)
                : text;

            results.Add((resolvedUrl, chapterNum, title, GetDecodedSegments(resolvedUri)));
        }

        string[] prefixSegments = GetDecodedSegments(baseUri);
        if (prefixSegments.Length > 0 && ExtractUrlChapterNumber(pageUrl).HasValue)
        {
            prefixSegments = prefixSegments[..^1];
        }

        if (prefixSegments.Length >= 1)
        {
            var sameStory = results
                .Where(r => HasPathPrefix(r.Segments, prefixSegments))
                .ToList();
            if (sameStory.Count >= 2)
            {
                return sameStory.Select(r => (r.Url, r.ChapterNumber, r.Title)).ToList();
            }
        }

        return results.Select(r => (r.Url, r.ChapterNumber, r.Title)).ToList();
    }

    private static string[] GetDecodedSegments(Uri uri)
        => SafeUnescape(uri.AbsolutePath)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static bool HasPathPrefix(string[] candidate, string[] prefix)
    {
        if (candidate.Length < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
        {
            if (!string.Equals(candidate[i], prefix[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    private static string NormalizeHost(string host)
    {
        string trimmed = host.Trim().TrimEnd('.');
        if (trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) return trimmed[4..];
        if (trimmed.StartsWith("m.", StringComparison.OrdinalIgnoreCase)) return trimmed[2..];
        return trimmed;
    }

    private static string NormalizeWhitespace(string raw)
        => string.IsNullOrWhiteSpace(raw) ? string.Empty : WhitespaceCollapseRegex().Replace(raw, " ").Trim();

    private static string NormalizeText(string raw)
    {
        var lines = raw.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim());

        string joined = string.Join("\n", lines);
        return MultiNewlineRegex().Replace(joined, "\n\n").Trim();
    }

    public static bool IsBlockedIpAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip)
            || IPAddress.Any.Equals(ip)
            || IPAddress.IPv6Any.Equals(ip)
            || ip.IsIPv6LinkLocal
            || ip.IsIPv6SiteLocal
            || ip.IsIPv6Multicast)
        {
            return true;
        }

        byte[] bytes = ip.GetAddressBytes();
        if (bytes.Length == 4)
        {
            // Block 0.0.0.0/8, 10/8, 100.64/10 (CGNAT), 127/8, 169.254/16, 172.16/12, 192.168/16, multicast/reserved (>=224)
            return bytes[0] == 0
                || bytes[0] == 10
                || (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127)
                || bytes[0] == 127
                || (bytes[0] == 169 && bytes[1] == 254)
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                || (bytes[0] == 192 && bytes[1] == 168)
                || bytes[0] >= 224;
        }

        // IPv6 ULA (fc00::/7) and link-local (fe80::/10)
        return bytes.Length == 16 && ((bytes[0] & 0xFE) == 0xFC || (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80));
    }

    public static bool IsBlockedUri(Uri uri)
    {
        string host = uri.DnsSafeHost.Trim().Trim('[', ']').TrimEnd('.');
        if (string.IsNullOrEmpty(host)
            || uri.IsLoopback
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var ip))
        {
            return false;
        }

        return IsBlockedIpAddress(ip);
    }

    internal static async Task<IPAddress[]> ValidateHostDnsAsync(
        Uri uri,
        CancellationToken cancellationToken = default,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null)
    {
        if (IsBlockedUri(uri))
        {
            throw new ArgumentException("ไม่อนุญาตให้ดึงข้อมูลจากเครือข่ายภายในหรือ localhost", nameof(uri));
        }

        string host = uri.DnsSafeHost.Trim().Trim('[', ']').TrimEnd('.');
        if (IPAddress.TryParse(host, out var literalIp))
        {
            if (IsBlockedIpAddress(literalIp))
            {
                throw new ArgumentException("ไม่อนุญาตให้ดึงข้อมูลจากเครือข่ายภายในหรือ localhost", nameof(uri));
            }
            return new[] { literalIp };
        }

        IPAddress[] addresses = dnsResolver != null
            ? await dnsResolver(host, cancellationToken)
            : await Dns.GetHostAddressesAsync(host, cancellationToken);

        if (addresses.Length == 0 || addresses.Any(IsBlockedIpAddress))
        {
            throw new ArgumentException("ไม่อนุญาตให้ดึงข้อมูลจากเครือข่ายภายในหรือ localhost", nameof(uri));
        }

        return addresses;
    }

    private static async Task<string> ReadContentWithLimitAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        int totalRead = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;

            totalRead += read;
            if (totalRead > maxBytes)
            {
                throw new NotSupportedException("หน้าเว็บมีขนาดใหญ่เกิน 5 MB");
            }

            ms.Write(buffer, 0, read);
        }

        return DecodeHtmlBytes(ms.GetBuffer(), (int)ms.Length, content.Headers.ContentType?.CharSet?.Trim('"', ' '));
    }

    internal static string DecodeHtmlBytes(byte[] buffer, int length, string? headerCharset)
    {
        if (length <= 0) return string.Empty;

        if (length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
            return Encoding.UTF8.GetString(buffer, 3, length - 3);
        if (length >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE)
            return Encoding.Unicode.GetString(buffer, 2, length - 2);
        if (length >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(buffer, 2, length - 2);

        string? charset = string.IsNullOrWhiteSpace(headerCharset) ? null : headerCharset.Trim();
        if (charset == null)
        {
            string headAscii = Encoding.Latin1.GetString(buffer, 0, Math.Min(length, 4096));
            var metaMatch = MetaCharsetRegex().Match(headAscii);
            if (metaMatch.Success)
            {
                charset = metaMatch.Groups[1].Value.Trim();
            }
        }

        if (!string.IsNullOrWhiteSpace(charset))
        {
            if (charset.Equals("windows-874", StringComparison.OrdinalIgnoreCase)
                || charset.Equals("cp874", StringComparison.OrdinalIgnoreCase)
                || charset.Equals("tis-620", StringComparison.OrdinalIgnoreCase)
                || charset.Equals("tis620", StringComparison.OrdinalIgnoreCase)
                || charset.Equals("iso-8859-11", StringComparison.OrdinalIgnoreCase))
            {
                return DecodeWindows874(buffer, length);
            }

            if (charset.Equals("windows-1252", StringComparison.OrdinalIgnoreCase)
                || charset.Equals("cp1252", StringComparison.OrdinalIgnoreCase))
            {
                return DecodeWindows1252(buffer, length);
            }

            try
            {
                return Encoding.GetEncoding(charset).GetString(buffer, 0, length);
            }
            catch (ArgumentException)
            {
            }
        }

        return Encoding.UTF8.GetString(buffer, 0, length);
    }

    internal static string DecodeWindows874(byte[] buffer, int length)
    {
        var chars = new char[length];
        for (int i = 0; i < length; i++)
        {
            byte b = buffer[i];
            chars[i] = b switch
            {
                < 0x80 => (char)b,
                0x80 => '\u20AC',
                0x85 => '\u2026',
                0x91 => '\u2018',
                0x92 => '\u2019',
                0x93 => '\u201C',
                0x94 => '\u201D',
                0x95 => '\u2022',
                0x96 => '\u2013',
                0x97 => '\u2014',
                >= 0xA1 and <= 0xDA => (char)(0x0E01 + (b - 0xA1)),
                >= 0xDF and <= 0xFB => (char)(0x0E3F + (b - 0xDF)),
                0xA0 => '\u00A0',
                _ => '\uFFFD'
            };
        }
        return new string(chars);
    }

    private static string DecodeWindows1252(byte[] buffer, int length)
    {
        ReadOnlySpan<char> cp1252Extra =
        [
            '\u20AC', '\uFFFD', '\u201A', '\u0192', '\u201E', '\u2026', '\u2020', '\u2021',
            '\u02C6', '\u2030', '\u0160', '\u2039', '\u0152', '\uFFFD', '\u017D', '\uFFFD',
            '\uFFFD', '\u2018', '\u2019', '\u201C', '\u201D', '\u2022', '\u2013', '\u2014',
            '\u02DC', '\u2122', '\u0161', '\u203A', '\u0153', '\uFFFD', '\u017E', '\u0178'
        ];

        var chars = new char[length];
        for (int i = 0; i < length; i++)
        {
            byte b = buffer[i];
            chars[i] = b switch
            {
                >= 0x80 and <= 0x9F => cp1252Extra[b - 0x80],
                _ => (char)b
            };
        }
        return new string(chars);
    }
}
