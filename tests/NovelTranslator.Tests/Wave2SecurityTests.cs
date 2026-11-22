using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Export;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;
using Xunit;

namespace NovelTranslator.Tests;

/// <summary>
/// Reusable Before/After verification suite covering Wave 2 Security Hardening (#5, #6, #7, #40, #44, #90).
/// </summary>
[Trait("Category", "Wave2")]
public class Wave2SecurityTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly NovelDatabase _database;
    private readonly NovelRepository _repository;

    public Wave2SecurityTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"test_wave2_{Path.GetRandomFileName()}.db");
        _database = new NovelDatabase(_tempDbPath);
        _database.Initialize();
        _repository = new NovelRepository(_database);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_tempDbPath))
        {
            try { File.Delete(_tempDbPath); } catch { }
        }
        foreach (var extra in new[] { _tempDbPath + "-wal", _tempDbPath + "-shm", _tempDbPath + ".pre-restore.bak" })
        {
            if (File.Exists(extra))
            {
                try { File.Delete(extra); } catch { }
            }
        }
    }

    [Theory]
    [InlineData("http://[::ffff:127.0.0.1]/")]
    [InlineData("http://[::ffff:192.168.1.1]/")]
    [InlineData("http://[::ffff:169.254.169.254]/latest/meta-data")]
    [InlineData("http://localhost./api/tags")]
    [InlineData("http://sub.localhost/test")]
    [InlineData("http://printer.local/")]
    [InlineData("http://[::]/")]
    [InlineData("http://100.64.0.1/")]
    [InlineData("http://100.127.255.254/")]
    [InlineData("http://224.0.0.1/")]
    [InlineData("http://[ff02::1]/")]
    public void Wave2_01_IsBlockedUri_BlocksIpv4MappedIpv6TrailingDotUnspecifiedCgnatAndMulticast(string blockedUrl)
    {
        Assert.True(WebChapterImportService.IsBlockedUri(new Uri(blockedUrl)));
        Assert.False(WebChapterImportService.IsBlockedUri(new Uri("https://example.com/ch1")));
        Assert.False(WebChapterImportService.IsBlockedUri(new Uri("http://93.184.216.34/ch1")));
    }

    [Fact]
    public async Task Wave2_02_FetchRawHtml_BlocksHttpRedirectToLocalhostAndPrivateIp()
    {
        int callsToServer = 0;
        using var handler = new DelegateHandler(req =>
        {
            callsToServer++;
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = callsToServer == 1
                ? new Uri("http://127.0.0.1:8765/internal-secret")
                : new Uri("https://example.com/unexpected-hop");
            return Task.FromResult(redirect);
        });
        using var client = new HttpClient(handler);

        // Redirect pointing to 127.0.0.1 must be rejected BEFORE making a second HTTP call
        await Assert.ThrowsAsync<ArgumentException>(() =>
            WebChapterImportService.FetchReadableChapterAsync("https://novel.example/ch1", client));
        Assert.Equal(1, callsToServer);

        // Multi-hop external -> private redirect must also be stopped at hop 2 before hitting internal target
        int hopCount = 0;
        using var multiHopHandler = new DelegateHandler(req =>
        {
            hopCount++;
            if (hopCount == 1)
            {
                var r1 = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                r1.Headers.Location = new Uri("/step2", UriKind.Relative);
                return Task.FromResult(r1);
            }
            var r2 = new HttpResponseMessage(HttpStatusCode.RedirectKeepVerb);
            r2.Headers.Location = new Uri("http://169.254.169.254/latest/meta-data");
            return Task.FromResult(r2);
        });
        using var multiClient = new HttpClient(multiHopHandler);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            WebChapterImportService.FetchReadableChapterAsync("https://novel.example/start", multiClient));
        Assert.Equal(2, hopCount);

        // Non-HTTP scheme redirect (file://) must also be rejected
        int fileRedirectCalls = 0;
        using var fileRedirectHandler = new DelegateHandler(_ =>
        {
            fileRedirectCalls++;
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("file:///C:/Windows/win.ini");
            return Task.FromResult(r);
        });
        using var fileClient = new HttpClient(fileRedirectHandler);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            WebChapterImportService.FetchReadableChapterAsync("https://novel.example/file-redir", fileClient));
        Assert.Equal(1, fileRedirectCalls);
    }

    [Fact]
    public async Task Wave2_03_ValidateHostDns_BlocksExternalDomainResolvingToPrivateOrLoopbackIp()
    {
        var method = typeof(WebChapterImportService).GetMethod(
            "ValidateHostDnsAsync",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(method);

        async Task InvokeDnsCheckAsync(Uri targetUri, IPAddress[] resolved)
        {
            Func<string, CancellationToken, Task<IPAddress[]>> resolver = (_, _) => Task.FromResult(resolved);
            var task = (Task)method!.Invoke(null, new object?[] { targetUri, CancellationToken.None, resolver })!;
            await task;
        }

        await Assert.ThrowsAsync<ArgumentException>(() =>
            InvokeDnsCheckAsync(new Uri("https://evil.nip.io/secret"), new[] { IPAddress.Loopback }));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            InvokeDnsCheckAsync(new Uri("https://evil.example/meta"), new[] { IPAddress.Parse("169.254.169.254") }));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            InvokeDnsCheckAsync(new Uri("https://mixed-dns.example/test"), new[] { IPAddress.Parse("93.184.216.34"), IPAddress.Parse("::ffff:192.168.1.10") }));

        // Public IP resolves cleanly
        await InvokeDnsCheckAsync(new Uri("https://public.example/ch1"), new[] { IPAddress.Parse("93.184.216.34") });
    }

    [Fact]
    public async Task Wave2_04_WebView2Sandbox_BlocksPopupsIframesDownloadsPermissionsCrossOriginAndHugeIpc()
    {
        var browserWinType = typeof(NovelTranslator.App.App).Assembly.GetType("NovelTranslator.App.Views.BrowserImportWindow");
        var hostType = typeof(NovelTranslator.App.App).Assembly.GetType("NovelTranslator.App.Controls.WebView2Host");
        Assert.NotNull(browserWinType);
        Assert.NotNull(hostType);

        var isAllowedNav = browserWinType!.GetMethod("IsAllowedNavigationUri", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(isAllowedNav);

        Assert.True((bool)isAllowedNav!.Invoke(null, new object?[] { "about:blank" })!);
        Assert.True((bool)isAllowedNav.Invoke(null, new object?[] { "https://example.com/ch1" })!);
        Assert.False((bool)isAllowedNav.Invoke(null, new object?[] { "http://[::ffff:127.0.0.1]/" })!);
        Assert.False((bool)isAllowedNav.Invoke(null, new object?[] { "file:///C:/secret.txt" })!);
        Assert.False((bool)isAllowedNav.Invoke(null, new object?[] { "javascript:alert(1)" })!);

        var isValidMsg = hostType!.GetMethod("IsValidWebMessage", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(isValidMsg);

        Assert.True((bool)isValidMsg!.Invoke(null, new object?[] { "https://novel.example/ch1", "https://novel.example/list", "{\"__ntFetchId\":\"1\",\"html\":\"ok\"}" })!);
        Assert.False((bool)isValidMsg.Invoke(null, new object?[] { "https://evil.example/ad", "https://novel.example/list", "{\"__ntFetchId\":\"1\",\"html\":\"x\"}" })!);
        Assert.False((bool)isValidMsg.Invoke(null, new object?[] { "https://novel.example/ch1", "https://novel.example/list", new string('a', 6 * 1024 * 1024) })!);

        // Verify security hooks exist in BrowserImportWindow.axaml.cs and WebView2Host.cs
        string browserSrc = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "BrowserImportWindow.axaml.cs"));
        Assert.Contains("NewWindowRequested", browserSrc, StringComparison.Ordinal);
        Assert.Contains("FrameNavigationStarting", browserSrc, StringComparison.Ordinal);
        Assert.Contains("DownloadStarting", browserSrc, StringComparison.Ordinal);
        Assert.Contains("PermissionRequested", browserSrc, StringComparison.Ordinal);

        string hostSrc = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Controls", "WebView2Host.cs"));
        Assert.Contains("redirect: 'manual'", hostSrc, StringComparison.Ordinal);
        Assert.Contains("MaxBrowserFetchChars", hostSrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave2_05_LocalWifiServer_RequiresSessionTokenSetsCookieAndSecurityHeaders()
    {
        var story = new Story { Title = "Auth WiFi Story", SourceLang = "English", TargetLang = "Thai" };
        story.Id = await _repository.InsertStoryAsync(story);
        await _repository.InsertChapterAsync(new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "Secret original prose",
            TranslatedText = "เนื้อหาลับเฉพาะวง Wi-Fi",
            Status = ChapterStatus.Translated
        });

        using var server = new LocalWifiServer(_repository, () => story.Id, preferredPort: 0);
        server.Start();

        var tokenProp = typeof(LocalWifiServer).GetProperty("AccessToken", BindingFlags.Instance | BindingFlags.Public);
        var authUrlProp = typeof(LocalWifiServer).GetProperty("AuthenticatedLocalUrl", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(tokenProp);
        Assert.NotNull(authUrlProp);

        string? token = tokenProp!.GetValue(server) as string;
        string? authUrl = authUrlProp!.GetValue(server) as string;
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.False(string.IsNullOrWhiteSpace(authUrl));
        Assert.Contains($"token={token}", server.LanUrl, StringComparison.Ordinal);

        using var cookieHandler = new HttpClientHandler { UseCookies = true, CookieContainer = new CookieContainer() };
        using var http = new HttpClient(cookieHandler);

        // Unauthenticated requests must be rejected with 401 and nosniff header
        using var unauthRoot = await http.GetAsync(server.LocalUrl);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthRoot.StatusCode);
        Assert.True(unauthRoot.Headers.TryGetValues("X-Content-Type-Options", out var nosniff));
        Assert.Contains("nosniff", nosniff);

        using var unauthWrongToken = await http.GetAsync($"{server.LocalUrl}?token=wrongtoken123");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthWrongToken.StatusCode);

        // Authenticated request via ?token=... returns 200 and sets HttpOnly cookie
        using var authResp = await http.GetAsync(authUrl);
        Assert.Equal(HttpStatusCode.OK, authResp.StatusCode);
        Assert.True(authResp.Headers.TryGetValues("Set-Cookie", out var setCookies));
        string cookieHeader = string.Join(";", setCookies);
        Assert.Contains("nt_wifi_token=", cookieHeader, StringComparison.Ordinal);
        Assert.Contains("HttpOnly", cookieHeader, StringComparison.OrdinalIgnoreCase);

        // Follow-up request without ?token= succeeds via session cookie
        string bilingual = await http.GetStringAsync($"{server.LocalUrl}?story={story.Id}&mode=bilingual");
        Assert.Contains("Secret original prose", bilingual);
        Assert.Contains("เนื้อหาลับเฉพาะวง Wi-Fi", bilingual);
    }

    [Fact]
    public async Task Wave2_06_LocalWifiServer_EnforcesHeaderLimitsAndTimeoutAgainstDos()
    {
        var story = new Story { Title = "DoS Hardened Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        await _repository.InsertChapterAsync(new Chapter { StoryId = story.Id, Ordinal = 1, Title = "C1", TranslatedText = "สวัสดี" });

        using var server = new LocalWifiServer(_repository, () => story.Id, preferredPort: 0);

        var timeoutProp = typeof(LocalWifiServer).GetProperty("RequestTimeout", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        var maxConcField = typeof(LocalWifiServer).GetField("MaxConcurrentClients", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(timeoutProp);
        Assert.NotNull(maxConcField);

        timeoutProp!.SetValue(server, TimeSpan.FromMilliseconds(400));
        server.Start();

        var authUrlProp = typeof(LocalWifiServer).GetProperty("AuthenticatedLocalUrl", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(authUrlProp);
        string authUrl = (string)authUrlProp!.GetValue(server)!;

        // 1. Oversized HTTP header (> 8 KB) must return 431 (or close) cleanly without crashing server
        using (var tcpHuge = new TcpClient())
        {
            await tcpHuge.ConnectAsync(IPAddress.Loopback, server.Port);
            await using var ns = tcpHuge.GetStream();
            ns.ReadTimeout = 2000;
            byte[] hugeHeader = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nX-Spam: " + new string('A', 12000) + "\r\n\r\n");
            await ns.WriteAsync(hugeHeader);
            await ns.FlushAsync();

            byte[] buf = new byte[512];
            int n = await ns.ReadAsync(buf);
            string head = Encoding.ASCII.GetString(buf, 0, n);
            Assert.True(n == 0 || head.Contains("431", StringComparison.Ordinal) || head.Contains("400", StringComparison.Ordinal));
        }

        // 2. Stalled partial header connection must time out and not block concurrent valid client
        using var stalled = new TcpClient();
        await stalled.ConnectAsync(IPAddress.Loopback, server.Port);
        var stalledStream = stalled.GetStream();
        await stalledStream.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\n"));
        await stalledStream.FlushAsync();

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        string okHtml = await http.GetStringAsync(authUrl);
        Assert.Contains("DoS Hardened Story", okHtml);

        // Stalled client should be dropped shortly after RequestTimeout (400ms)
        await Task.Delay(700);
        byte[] probe = new byte[16];
        int closedRead = await stalledStream.ReadAsync(probe);
        Assert.Equal(0, closedRead);
    }

    [Fact]
    public void Wave2_07_ProtectApiKey_DoesNotSilentlyFallbackToPlaintextOnDpapiFailureAndZeroesBuffers()
    {
        var dpapiProp = typeof(AppSettings).GetProperty("DpapiRunnerOverride", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(dpapiProp);

        if (OperatingSystem.IsWindows())
        {
            string dir = Path.Combine(Path.GetTempPath(), $"wave2_dpapi_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            string settingsPath = Path.Combine(dir, "settings.json");

            try
            {
                dpapiProp!.SetValue(null, new Func<byte[], bool, byte[]>((_, _) => throw new InvalidOperationException("simulated dpapi failure")));
                var settings = new AppSettings { ApiKey = "sk-super-secret-must-not-leak" };

                // Must fail loudly instead of silently downgrading secret API key to plaintext on disk!
                Assert.ThrowsAny<Exception>(() => settings.Save(settingsPath));
                Assert.False(File.Exists(settingsPath));
            }
            finally
            {
                dpapiProp!.SetValue(null, null);
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
        }

        string appSettingsSrc = File.ReadAllText(FindRepoRelativeFile("src", "NovelTranslator.Core", "Settings", "AppSettings.cs"));
        Assert.Contains("Array.Clear(plainBytes)", appSettingsSrc, StringComparison.Ordinal);
        Assert.Contains("Marshal.Copy(new byte[", appSettingsSrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave2_08_ExtractNextChapterUrl_BlocksCrossDomainHijackingAndNovelDbHandlesSemicolons()
    {
        const string htmlWithAdNext = """
            <!DOCTYPE html>
            <html><body>
                <article><p>Story text line.</p></article>
                <a rel="next" href="https://ads.evil.example/spam-redirect">Next Chapter</a>
                <a class="next-btn" href="https://tracker.other.net/click">Next</a>
            </body></html>
            """;
        string? hijackedNext = WebChapterImportService.ExtractNextChapterUrl("https://novel.example/story/prologue", htmlWithAdNext);
        Assert.Null(hijackedNext);

        string? fallbackNext = WebChapterImportService.ExtractNextChapterUrl("https://novel.example/book/1", htmlWithAdNext);
        Assert.Equal("https://novel.example/book/2", fallbackNext);

        const string htmlSameDomain = """
            <!DOCTYPE html>
            <html><body>
                <a rel="next" href="https://www.novel.example/book/2">Next Chapter</a>
            </body></html>
            """;
        string? validNext = WebChapterImportService.ExtractNextChapterUrl("https://novel.example/book/1", htmlSameDomain);
        Assert.Equal("https://www.novel.example/book/2", validNext);

        // Semicolon in SQLite file paths must not corrupt connection strings
        string semiDir = Path.Combine(Path.GetTempPath(), $"wave2_semi_{Guid.NewGuid():N}");
        Directory.CreateDirectory(semiDir);
        string dbSemiPath = Path.Combine(semiDir, "novel;Mode=ReadOnly;.db");
        string bakSemiPath = Path.Combine(semiDir, "backup;Cache=Shared;.db");
        try
        {
            var semiDb = new NovelDatabase(dbSemiPath);
            semiDb.Initialize();
            var semiRepo = new NovelRepository(semiDb);
            await semiRepo.InsertStoryAsync(new Story { Title = "Semicolon Story" });

            semiDb.BackupTo(bakSemiPath);
            Assert.True(File.Exists(bakSemiPath));

            semiDb.RestoreFrom(bakSemiPath);
            var restored = await semiRepo.GetAllStoriesAsync();
            Assert.Single(restored);
            Assert.Equal("Semicolon Story", restored[0].Title);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(semiDir))
            {
                try { Directory.Delete(semiDir, recursive: true); } catch { }
            }
        }
    }

    private static string FindRepoRelativeFile(params string[] segments)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(new[] { dir.FullName }.Concat(segments).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not locate repo file: " + Path.Combine(segments));
    }

    private sealed class DelegateHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _fn;
        public DelegateHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _fn(request);
    }
}
