using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using NovelTranslator.App.ViewModels;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Export;
using NovelTranslator.Core.Glossary;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;
using NovelTranslator.Core.Translation;
using Xunit;

namespace NovelTranslator.Tests;

[Trait("Category", "Wave6")]
public class Wave6ExportWebAndPolishTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly NovelDatabase _database;
    private readonly NovelRepository _repository;

    public Wave6ExportWebAndPolishTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"readlator_w6_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "wave6.db");
        _database = new NovelDatabase(_dbPath);
        _database.Initialize();
        _repository = new NovelRepository(_database);
    }

    public void Dispose()
    {
        try { SqliteConnection.ClearAllPools(); } catch { }
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class DelayedGlossaryLlmClient : ILlmClient
    {
        private readonly TaskCompletionSource<bool> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitUntilStartedAsync() => _started.Task;
        public void Release() => _release.TrySetResult(true);

        public Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((true, "OK"));

        public Task<List<ModelInfo>> GetModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<ModelInfo>());

        public async IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _started.TrySetResult(true);
            await _release.Task.WaitAsync(cancellationToken);
            yield return """[{"source":"Elder Dragon","target":"มังกรบรรพกาล","category":"Creature","notes":"Boss"}]""";
        }
    }

    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            if (File.Exists(Path.Combine(dir, "NovelTranslator.sln")))
                return dir;
            dir = Path.GetFullPath(Path.Combine(dir, ".."));
        }
        throw new DirectoryNotFoundException("Could not locate NovelTranslator.sln");
    }

    private static byte[] EncodeWindows874ForTest(string text)
    {
        var bytes = new List<byte>(text.Length);
        foreach (char ch in text)
        {
            if (ch < 0x80)
            {
                bytes.Add((byte)ch);
            }
            else if (ch >= '\u0E01' && ch <= '\u0E3A')
            {
                bytes.Add((byte)(0xA1 + (ch - '\u0E01')));
            }
            else if (ch >= '\u0E3F' && ch <= '\u0E5B')
            {
                bytes.Add((byte)(0xDF + (ch - '\u0E3F')));
            }
            else
            {
                bytes.Add((byte)'?');
            }
        }
        return bytes.ToArray();
    }

    [Fact]
    public void Wave6_01_MobileHtml_SafeLocalStorage_FragmentOptions_SingleNewlineSplit_AndSafeOfflineDefaults()
    {
        var story = new Story { Id = 1, Title = "Mobile Security Story", TargetLang = "Thai" };
        var chapters = new List<Chapter>
        {
            new()
            {
                Id = 10,
                StoryId = 1,
                Ordinal = 1,
                Title = "ตอนที่ 1",
                OriginalText = "Line 1\nLine 2\nLine 3",
                TranslatedText = "บรรทัดที่ 1\nบรรทัดที่ 2\nบรรทัดที่ 3"
            }
        };

        string html = MobileExportService.BuildMobileHtml(
            story,
            chapters,
            ExportContentMode.TranslatedOnly,
            allStories: null,
            preferredFontFamily: "';alert(1);//");

        // #8: Safe localStorage accessors
        Assert.Contains("function safeGet(", html);
        Assert.Contains("function safeSet(", html);
        Assert.DoesNotContain("localStorage.getItem(", html.Replace("return localStorage.getItem(", string.Empty));

        // #39: DocumentFragment used for select options
        Assert.Contains("createDocumentFragment()", html);

        // #95: Single-newline chapter splits into 3 separate paragraph elements
        Assert.Contains(@"\u003cp class=""trans-p""\u003eบรรทัดที่ 1\u003c/p\u003e", html);
        Assert.Contains(@"\u003cp class=""trans-p""\u003eบรรทัดที่ 2\u003c/p\u003e", html);
        Assert.Contains(@"\u003cp class=""trans-p""\u003eบรรทัดที่ 3\u003c/p\u003e", html);

        // #102: Escaped JS default font key + offline HTML omits Google Fonts links
        Assert.DoesNotContain("';alert(1);//", html);
        Assert.DoesNotContain("fonts.googleapis.com", html);

        // #133: ExportHtmlAsync accepts CancellationToken
        var exportHtmlMethod = typeof(MobileExportService).GetMethod(nameof(MobileExportService.ExportHtmlAsync));
        Assert.NotNull(exportHtmlMethod);
        Assert.Contains(exportHtmlMethod!.GetParameters(), p => p.ParameterType == typeof(CancellationToken));
    }

    [Fact]
    public async Task Wave6_02_MobileEpub_SanitizesXmlControlChars_MapsTargetLang_HandlesEmptyChapters_AndAtomicWrite()
    {
        var story = new Story
        {
            Id = 2,
            Title = "Illegal\u0000Control\u000BChars\u001FStory",
            SourceLang = "Japanese",
            TargetLang = "Japanese"
        };
        var chapters = new List<Chapter>
        {
            new()
            {
                Id = 20,
                StoryId = 2,
                Ordinal = 1,
                Title = "Ch\u0001Title\u0007",
                OriginalText = "Src\u0002Line",
                TranslatedText = "Trans\u000CBody\u001E"
            }
        };

        string epubPath = Path.Combine(_tempDir, "clean.epub");
        await MobileExportService.ExportEpubAsync(epubPath, story, chapters, ExportContentMode.Bilingual);
        Assert.True(File.Exists(epubPath));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        using (var zip = ZipFile.OpenRead(epubPath))
        {
            foreach (string entryName in new[] { "OEBPS/content.opf", "OEBPS/nav.xhtml", "OEBPS/toc.ncx", "OEBPS/chapter_1.xhtml" })
            {
                var entry = zip.GetEntry(entryName);
                Assert.NotNull(entry);
                using var reader = new StreamReader(entry!.Open(), Encoding.UTF8);
                string xml = await reader.ReadToEndAsync();
                var doc = XDocument.Parse(xml); // Must not throw XmlException
                if (entryName == "OEBPS/content.opf")
                {
                    Assert.Contains(">ja<", xml);
                }
            }
        }

        // Empty chapter list must still produce valid EPUB without crashing
        string emptyEpubPath = Path.Combine(_tempDir, "empty.epub");
        await MobileExportService.ExportEpubAsync(emptyEpubPath, story, Array.Empty<Chapter>(), ExportContentMode.TranslatedOnly);
        Assert.True(File.Exists(emptyEpubPath));
        using (var emptyZip = ZipFile.OpenRead(emptyEpubPath))
        {
            Assert.NotNull(emptyZip.GetEntry("OEBPS/chapter_1.xhtml"));
        }

        // #133: ExportEpubAsync accepts CancellationToken
        var exportEpubMethod = typeof(MobileExportService).GetMethod(nameof(MobileExportService.ExportEpubAsync));
        Assert.NotNull(exportEpubMethod);
        Assert.Contains(exportEpubMethod!.GetParameters(), p => p.ParameterType == typeof(CancellationToken));
    }

    [Fact]
    public async Task Wave6_03_LocalWifiServer_LazyChapterApi_GzipCompression_SafeStopCts_AndVirtualAdapterFilter()
    {
        var story = new Story { Title = "Lazy Wi-Fi Story", SourceLang = "English", TargetLang = "Thai" };
        story.Id = await _repository.InsertStoryAsync(story);

        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "ตอนที่ 1", OriginalText = "O1", TranslatedText = "FIRST_CH_INLINE_OK" };
        var ch2 = new Chapter { StoryId = story.Id, Ordinal = 2, Title = "ตอนที่ 2", OriginalText = "O2", TranslatedText = "T2" };
        var ch3 = new Chapter { StoryId = story.Id, Ordinal = 3, Title = "ตอนที่ 3", OriginalText = "O3", TranslatedText = "T3" };
        var ch4 = new Chapter { StoryId = story.Id, Ordinal = 4, Title = "ตอนที่ 4", OriginalText = "O4", TranslatedText = "T4" };
        var ch5 = new Chapter { StoryId = story.Id, Ordinal = 5, Title = "ตอนที่ 5", OriginalText = "O5", TranslatedText = "UNIQUE_CH5_LAZY_BODY" };
        await _repository.InsertChapterAsync(ch1);
        await _repository.InsertChapterAsync(ch2);
        await _repository.InsertChapterAsync(ch3);
        await _repository.InsertChapterAsync(ch4);
        ch5.Id = await _repository.InsertChapterAsync(ch5);

        using var server = new LocalWifiServer(_repository, () => story.Id, preferredPort: 0);
        server.Start();

        using var handler = new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            AutomaticDecompression = DecompressionMethods.None
        };
        using var http = new HttpClient(handler);

        // Authenticate via token
        using var rootReq = new HttpRequestMessage(HttpMethod.Get, server.AuthenticatedLocalUrl);
        rootReq.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        using var rootResp = await http.SendAsync(rootReq);
        Assert.Equal(HttpStatusCode.OK, rootResp.StatusCode);
        Assert.Contains("gzip", rootResp.Content.Headers.ContentEncoding, StringComparer.OrdinalIgnoreCase);

        string rootHtml;
        await using (var rawStream = await rootResp.Content.ReadAsStreamAsync())
        await using (var gzipStream = new GZipStream(rawStream, CompressionMode.Decompress))
        using (var sr = new StreamReader(gzipStream, Encoding.UTF8))
        {
            rootHtml = await sr.ReadToEndAsync();
        }

        Assert.Contains("FIRST_CH_INLINE_OK", rootHtml);
        Assert.DoesNotContain("UNIQUE_CH5_LAZY_BODY", rootHtml);

        // Lazy chapter API
        string ch5Json = await http.GetStringAsync($"{server.LocalUrl}api/chapter/{ch5.Id}?mode=translated");
        Assert.Contains("UNIQUE_CH5_LAZY_BODY", ch5Json);

        // HEAD returns headers + Content-Length but empty body; POST returns 405; malformed URL returns 404
        using var headResp = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, server.LocalUrl));
        Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
        Assert.True((headResp.Content.Headers.ContentLength ?? 0) > 0);
        Assert.Empty(await headResp.Content.ReadAsByteArrayAsync());

        using var postResp = await http.PostAsync(server.LocalUrl, new StringContent("x"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, postResp.StatusCode);

        using var badUrlResp = await http.GetAsync($"{server.LocalUrl}%ZZ");
        Assert.Equal(HttpStatusCode.NotFound, badUrlResp.StatusCode);

        // Stop while inflight / rapid Stop+Dispose must not throw ObjectDisposedException
        var burst = Enumerable.Range(0, 5)
            .Select(_ => Task.Run(async () => { try { await http.GetAsync(server.LocalUrl); } catch { } }))
            .ToArray();
        server.Stop();
        server.Dispose();
        await Task.WhenAll(burst);

        // #134: Virtual adapter filter
        var isVirtualMethod = typeof(LocalWifiServer).GetMethod("IsVirtualAdapter", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(isVirtualMethod);
        Assert.True((bool)isVirtualMethod!.Invoke(null, new object?[] { "Tailscale", "Tailscale Tunnel" })!);
        Assert.True((bool)isVirtualMethod.Invoke(null, new object?[] { "vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter" })!);
        Assert.False((bool)isVirtualMethod.Invoke(null, new object?[] { "Wi-Fi", "Intel(R) Wi-Fi 6E AX211" })!);
    }

    [Fact]
    public void Wave6_04_CustomFontService_CachesDirectoryScan_ValidatesEncodingId_HandlesCollisionsAndLockedDelete()
    {
        string repoRoot = FindRepoRoot();
        string tahomaTtf = Path.Combine(repoRoot, "src", "NovelTranslator.App", "Assets", "Fonts", "tahoma.ttf");
        Assert.True(File.Exists(tahomaTtf));

        string fontsDir = Path.Combine(_tempDir, "fonts");
        Directory.CreateDirectory(fontsDir);

        // Install a font and verify cache field + repeated GetCustomFonts consistency
        var firstInstall = CustomFontService.InstallFontFile(tahomaTtf, fontsDir);
        var list1 = CustomFontService.GetCustomFonts(fontsDir);
        var list2 = CustomFontService.GetCustomFonts(fontsDir);
        Assert.Single(list1);
        Assert.Equal(list1[0].FilePaths[0], list2[0].FilePaths[0]);

        // #45: Directory cache exists
        var cacheField = typeof(CustomFontService).GetField("_directoryCache", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(cacheField);

        // Invalid font file leaves no .tmp artifacts
        string corruptSrc = Path.Combine(_tempDir, "broken.ttf");
        File.WriteAllBytes(corruptSrc, new byte[] { 1, 2, 3, 4, 5 });
        Assert.ThrowsAny<Exception>(() => CustomFontService.InstallFontFile(corruptSrc, fontsDir));
        Assert.Empty(Directory.GetFiles(fontsDir, "*.tmp"));

        // #101: Filename collision with DIFFERENT family name must disambiguate instead of overwriting
        string collidingSrcDir = Path.Combine(_tempDir, "collide_src");
        Directory.CreateDirectory(collidingSrcDir);
        string collidingTtf = Path.Combine(collidingSrcDir, Path.GetFileName(firstInstall.InstalledPath));
        byte[] mutatedTtf = File.ReadAllBytes(tahomaTtf);
        // Replace ASCII "Tahoma" UTF-16BE bytes in name table with "Zahoma" so metadata differs
        byte[] oldUtf16 = Encoding.BigEndianUnicode.GetBytes("Tahoma");
        byte[] newUtf16 = Encoding.BigEndianUnicode.GetBytes("Zahoma");
        for (int i = 0; i <= mutatedTtf.Length - oldUtf16.Length; i++)
        {
            if (mutatedTtf.AsSpan(i, oldUtf16.Length).SequenceEqual(oldUtf16))
            {
                newUtf16.CopyTo(mutatedTtf, i);
            }
        }
        File.WriteAllBytes(collidingTtf, mutatedTtf);

        var secondInstall = CustomFontService.InstallFontFile(collidingTtf, fontsDir);
        Assert.NotEqual(firstInstall.InstalledPath, secondInstall.InstalledPath);
        Assert.Equal(2, CustomFontService.GetCustomFonts(fontsDir).Count);

        // #101: DecodeNameString validates encodingId (Windows encodingId=2 ShiftJIS rejected; 1 UTF-16BE accepted)
        var decodeMethod = typeof(CustomFontService).GetMethod(
            "DecodeNameString",
            BindingFlags.Static | BindingFlags.NonPublic,
            null,
            new[] { typeof(ushort), typeof(ushort), typeof(byte[]) },
            null);
        Assert.NotNull(decodeMethod);
        Assert.Null(decodeMethod!.Invoke(null, new object[] { (ushort)3, (ushort)2, Encoding.BigEndianUnicode.GetBytes("Test") }));
        Assert.Equal("Test", decodeMethod.Invoke(null, new object[] { (ushort)3, (ushort)1, Encoding.BigEndianUnicode.GetBytes("Test") }));
    }

    [Fact]
    public async Task Wave6_05_WebImport_CharsetSniffingMetaAndThai874_AndSinglePassDomExtraction()
    {
        // #42: Windows-874 HTML without charset in HTTP header, only in <meta charset="windows-874">
        string expectedTitle = "บทที่ 1: ปฐมบทแห่งมังกร";
        string expectedPara = "เสียงคำรามของมังกรก้องกังวานไปทั่วหุบเขาในยามค่ำคืนอันเงียบสงัด ท่ามกลางสายลมหนาวที่พัดผ่านยอดผาสูงชันเหนือเมฆหมอกอันกว้างใหญ่ไพศาล";
        string html874 = $"""
            <!DOCTYPE html>
            <html>
            <head><meta charset="windows-874"><title>{expectedTitle}</title></head>
            <body>
              <div class="reading-content">
                <h1>{expectedTitle}</h1>
                <p>{expectedPara}</p>
                <span style="display:none">HIDDEN_NOISE_TEXT</span>
              </div>
            </body>
            </html>
            """;

        using var handler874 = new StubHttpHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(EncodeWindows874ForTest(html874))
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html"); // No charset!
            return resp;
        });
        using var client874 = new HttpClient(handler874);

        var res874 = await WebChapterImportService.FetchReadableChapterAsync("https://novel.example/ch-1", client874);
        Assert.Contains("ปฐมบทแห่งมังกร", res874.Title);
        Assert.Contains("เสียงคำรามของมังกร", res874.Content);
        Assert.DoesNotContain("HIDDEN_NOISE_TEXT", res874.Content);

        // #42: UTF-16LE BOM decoding without charset header
        string htmlUtf16 = """
            <!DOCTYPE html>
            <html><head><title>Chapter 2</title></head>
            <body><div class="reading-content"><p>ย่อหน้าภาษาไทย UTF16 ที่มีข้อความครบถ้วนสมบูรณ์และมีความยาวมากพอสำหรับระบบตรวจสอบเนื้อหานิยายของเครื่องมือดึงบทความอัตโนมัติในโปรแกรม</p></div></body></html>
            """;
        using var handlerUtf16 = new StubHttpHandler(_ =>
        {
            var preamble = Encoding.Unicode.GetPreamble();
            var payload = Encoding.Unicode.GetBytes(htmlUtf16);
            var combined = preamble.Concat(payload).ToArray();
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(combined)
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
            return resp;
        });
        using var clientUtf16 = new HttpClient(handlerUtf16);
        var resUtf16 = await WebChapterImportService.FetchReadableChapterAsync("https://novel.example/ch-2", clientUtf16);
        Assert.Contains("ย่อหน้าภาษาไทย UTF16", resUtf16.Content);

        // #43 / #100: Compiled regex helpers exist on WebChapterImportService
        var regexMethods = typeof(WebChapterImportService)
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(m => m.ReturnType == typeof(Regex) && m.GetParameters().Length == 0)
            .ToList();
        Assert.True(regexMethods.Count >= 4, "Expected compiled [GeneratedRegex] helpers on WebChapterImportService");
    }

    [Fact]
    public async Task Wave6_06_WebImport_ReverseRangeCount_RedirectVisitedLoopGuard_AndNoDoubleWrappedHttpError()
    {
        // #99: Reverse range (10 down to 5) must compute EffectiveCount == 6
        var reverseOpts = new WebMultiImportOptions(
            "https://novel.example/ch-10",
            WebImportRangeMode.ByRange,
            StartChapter: 10,
            EndChapter: 5);
        Assert.Equal(6, reverseOpts.EffectiveCount);

        // #99: HTTP redirect loop back to already-visited SourceUrl must stop cleanly after chapter 1
        using var redirectLoopHandler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("/ch-1", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        <html><head><title>Ch 1</title></head>
                        <body><div class="reading-content"><p>First chapter paragraph text long enough for extraction check across novel DOM parser rules and minimum content length requirement.</p></div>
                        <a rel="next" href="/ch-2">Next</a></body></html>
                        """,
                        Encoding.UTF8,
                        "text/html")
                };
            }
            var redir = new HttpResponseMessage(HttpStatusCode.Found);
            redir.Headers.Location = new Uri("https://novel.example/ch-1");
            return redir;
        });
        using var redirectLoopClient = new HttpClient(redirectLoopHandler);

        var fetched = new List<WebChapterResult>();
        int imported = await WebChapterImportService.FetchChaptersBatchAsync(
            new WebMultiImportOptions("https://novel.example/ch-1", WebImportRangeMode.ByCount, Count: 5),
            (ch, _, _) => { fetched.Add(ch); return Task.CompletedTask; },
            redirectLoopClient,
            delayMs: 0);
        Assert.Equal(1, imported);

        // #98: HTTP 403 must keep StatusCode and not be double-wrapped
        using var forbiddenHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        using var forbiddenClient = new HttpClient(forbiddenHandler);
        var httpEx = await Assert.ThrowsAsync<HttpRequestException>(() =>
            WebChapterImportService.FetchReadableChapterAsync("https://novel.example/locked", forbiddenClient));
        Assert.Equal(HttpStatusCode.Forbidden, httpEx.StatusCode);
        Assert.DoesNotContain("ไม่สามารถดึงหน้าเว็บได้ (", httpEx.Message);
    }

    [Fact]
    public void Wave6_07_AppSettings_AtomicFlushSave_CorruptBackup_NullShortkeysAndBoundsClamping()
    {
        string path = Path.Combine(_tempDir, "settings.json");

        // Corrupt JSON triggers .corrupt.bak + clean default load
        File.WriteAllText(path, "{ broken json ::: ", Encoding.UTF8);
        var fromCorrupt = AppSettings.Load(path);
        Assert.True(File.Exists(path + ".corrupt.bak"));
        Assert.NotNull(fromCorrupt.Shortkeys);

        // Null Shortkeys + out-of-bounds numbers are normalized/clamped
        File.WriteAllText(path, """
            {
              "Shortkeys": null,
              "Temperature": 99.0,
              "MaxChunkWords": -5,
              "MaxParallelChapters": 99,
              "EditorFontSize": 500.0,
              "BrightnessLevel": -2.0,
              "RequestTimeoutSeconds": 1
            }
            """, Encoding.UTF8);

        var clamped = AppSettings.Load(path);
        Assert.NotNull(clamped.Shortkeys);
        Assert.InRange(clamped.Temperature, 0.0, 2.0);
        Assert.InRange(clamped.MaxChunkWords, 100, 10000);
        Assert.InRange(clamped.MaxParallelChapters, 1, 8);
        Assert.InRange(clamped.EditorFontSize, 10.0, 96.0);
        Assert.InRange(clamped.BrightnessLevel, 30.0, 100.0);
        Assert.InRange(clamped.RequestTimeoutSeconds, 10, 1800);

        clamped.Save(path);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public void Wave6_08_SmartChapterNaming_First5LinesScan_RegexTimeoutsAndNoDynamicRegexCacheChurn()
    {
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("Chapter 42: Starlight");
        for (int i = 0; i < 4000; i++)
            sb.AppendLine("This is body filler content line that should never be split or matched.");

        string title = SmartChapterNaming.ResolveTitle("rawfile", sb.ToString(), 42);
        Assert.Equal("ตอนที่ 42: Starlight", title);

        string stripped = SmartChapterNaming.StripStoryTitleFromText("[Re:Zero] (Arc 1) - ตอนที่ 3: Dawn", "[Re:Zero] (Arc 1)");
        Assert.Equal("ตอนที่ 3: Dawn", stripped);

        // #96: All [GeneratedRegex] methods on SmartChapterNaming must configure MatchTimeout
        var regexMethods = typeof(SmartChapterNaming)
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(m => m.ReturnType == typeof(Regex) && m.GetParameters().Length == 0)
            .ToList();
        Assert.NotEmpty(regexMethods);
        foreach (var method in regexMethods)
        {
            var regex = (Regex)method.Invoke(null, null)!;
            Assert.NotEqual(Regex.InfiniteMatchTimeout, regex.MatchTimeout);
        }
    }

    [Fact]
    public async Task Wave6_09_TextExportImport_StreamingAtomicExport_SizeCapAndThaiAnsi874ImportFallback()
    {
        // Nullable fields must export cleanly without NRE or leftover .tmp files
        var story = new Story { Id = 9, Title = null! };
        var chapters = new List<Chapter>
        {
            new() { Ordinal = 1, Title = null!, TranslatedText = null! },
            new() { Ordinal = 2, Title = "ตอนที่ 2", TranslatedText = "เนื้อหาทดสอบ" }
        };
        string outTxt = Path.Combine(_tempDir, "export_story.txt");
        await TextExportImportService.ExportStorySingleFileAsync(outTxt, story, chapters);
        Assert.True(File.Exists(outTxt));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        // #133 / #97: Export methods accept CancellationToken
        var exportMethod = typeof(TextExportImportService).GetMethod(nameof(TextExportImportService.ExportStorySingleFileAsync));
        Assert.NotNull(exportMethod);
        Assert.Contains(exportMethod!.GetParameters(), p => p.ParameterType == typeof(CancellationToken));

        // #97: Legacy Windows-874 Thai .txt without BOM decodes cleanly
        string ansiTxt = Path.Combine(_tempDir, "chapter_874.txt");
        string expectedThai = "ตอนที่ 1: รุ่งอรุณใหม่\r\nท้องฟ้าสีทองส่องสว่างเหนือยอดเขา";
        await File.WriteAllBytesAsync(ansiTxt, EncodeWindows874ForTest(expectedThai));
        var imported = await TextExportImportService.ImportChapterFromFileAsync(ansiTxt, storyId: 9, nextOrdinal: 1);
        Assert.Contains("รุ่งอรุณใหม่", imported.OriginalText);
        Assert.Contains("ท้องฟ้าสีทองส่องสว่าง", imported.OriginalText);
        Assert.DoesNotContain("\uFFFD", imported.OriginalText);

        // #97: Files over 20 MB are rejected cleanly
        string hugeTxt = Path.Combine(_tempDir, "huge.txt");
        using (var fs = new FileStream(hugeTxt, FileMode.Create, FileAccess.Write))
        {
            fs.SetLength(21L * 1024 * 1024);
        }
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            TextExportImportService.ImportChapterFromFileAsync(hugeTxt, storyId: 9, nextOrdinal: 2));
    }

    [Fact]
    public async Task Wave6_10_NovelDatabase_GlossaryUniqueIndexDeduplicatesAndEnforcesCaseInsensitiveUniqueness()
    {
        string legacyDbPath = Path.Combine(_tempDir, "legacy_glossary.db");
        using (var rawConn = new SqliteConnection($"Data Source={legacyDbPath}"))
        {
            rawConn.Open();
            using var cmd = rawConn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE Stories (Id INTEGER PRIMARY KEY AUTOINCREMENT, Title TEXT NOT NULL);
                CREATE TABLE GlossaryEntries (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    StoryId INTEGER NOT NULL,
                    SourceTerm TEXT NOT NULL,
                    TargetTerm TEXT NOT NULL,
                    Category INTEGER NOT NULL DEFAULT 0,
                    Notes TEXT NOT NULL DEFAULT ''
                );
                INSERT INTO Stories (Id, Title) VALUES (1, 'Test');
                INSERT INTO GlossaryEntries (StoryId, SourceTerm, TargetTerm) VALUES (1, 'Dragon', 'มังกร 1');
                INSERT INTO GlossaryEntries (StoryId, SourceTerm, TargetTerm) VALUES (1, '  dragon  ', 'มังกร 2');
                INSERT INTO GlossaryEntries (StoryId, SourceTerm, TargetTerm) VALUES (1, 'DRAGON', 'มังกร 3');
                """;
            cmd.ExecuteNonQuery();
        }

        var db = new NovelDatabase(legacyDbPath);
        db.Initialize();
        var repo = new NovelRepository(db);
        var entries = await repo.GetGlossaryByStoryAsync(1);
        Assert.Single(entries);
        Assert.Equal("Dragon", entries[0].SourceTerm);

        // Verify unique index idx_glossary_unique exists and blocks duplicate inserts
        using var verifyConn = new SqliteConnection($"Data Source={legacyDbPath}");
        verifyConn.Open();
        using var checkIdx = verifyConn.CreateCommand();
        checkIdx.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_glossary_unique';";
        Assert.Equal(1L, Convert.ToInt64(checkIdx.ExecuteScalar()));

        using var dupCmd = verifyConn.CreateCommand();
        dupCmd.CommandText = "INSERT INTO GlossaryEntries (StoryId, SourceTerm, TargetTerm) VALUES (1, 'dRaGoN', 'ซ้ำ');";
        Assert.Throws<SqliteException>(() => dupCmd.ExecuteNonQuery());
    }

    [Fact]
    public async Task Wave6_11_MainViewModel_FakeProgressReuseAndCloseStop_AutoGlossaryStoryGuard_WifiThreadSafeSnapshot_AndParagraphRetranslateCanExecute()
    {
        // #136: ParagraphPairViewModel RetranslateCommand CanExecute reflects IsRetranslating
        var pairVm = new ParagraphPairViewModel
        {
            Index = 1,
            SourceText = "Src",
            TranslatedText = "Trans",
            OnRetranslateRequested = _ => Task.CompletedTask
        };
        Assert.True(pairVm.RetranslateCommand.CanExecute(null));
        pairVm.IsRetranslating = true;
        Assert.False(pairVm.RetranslateCommand.CanExecute(null));
        pairVm.IsRetranslating = false;
        Assert.True(pairVm.RetranslateCommand.CanExecute(null));

        // #46 & #135: Check thread-safe Wi-Fi snapshot field and reusable fake progress fields
        Assert.NotNull(typeof(MainViewModel).GetField("_wifiPreferredStoryId", BindingFlags.Instance | BindingFlags.NonPublic));
        Assert.NotNull(typeof(MainViewModel).GetField("_fakeProgressBase", BindingFlags.Instance | BindingFlags.NonPublic));

        // #137: AutoExtractAndSaveGlossaryAsync does NOT display notification when SelectedStory changed mid-flight
        var storyA = new Story { Id = await _repository.InsertStoryAsync(new Story { Title = "Story A" }), Title = "Story A" };
        var storyB = new Story { Id = await _repository.InsertStoryAsync(new Story { Title = "Story B" }), Title = "Story B" };
        var chA = new Chapter
        {
            StoryId = storyA.Id,
            Ordinal = 1,
            Title = "Ch A",
            OriginalText = "The Elder Dragon roared.",
            TranslatedText = "มังกรบรรพกาลคำรามก้อง"
        };
        chA.Id = await _repository.InsertChapterAsync(chA);

        var delayedLlm = new DelayedGlossaryLlmClient();
        var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true);
        vm.Stories.Add(storyA);
        vm.Stories.Add(storyB);
        vm.SelectedStory = storyA;

        var extractTask = vm.AutoExtractAndSaveGlossaryAsync(storyA, chA, CancellationToken.None, delayedLlm);
        await delayedLlm.WaitUntilStartedAsync();

        // User switches story before background extraction finishes
        vm.SelectedStory = storyB;
        delayedLlm.Release();
        await extractTask;

        Assert.False(vm.HasAutoGlossaryNotification);

        await vm.PrepareForCloseAsync();
    }

    [Fact]
    public void Wave6_12_AppPolish_ScrollBarVisible_SkipLightThemeRedundantApply_SplashUiThreadGuard_DebugLogAndCleanXaml()
    {
        string repoRoot = FindRepoRoot();

        // #138: App.axaml no longer forces ScrollBar Opacity=0 while preserving AllowAutoHide
        string appAxaml = File.ReadAllText(Path.Combine(repoRoot, "src", "NovelTranslator.App", "App.axaml"));
        Assert.Contains("AllowAutoHide", appAxaml);
        Assert.DoesNotContain("Selector=\"ScrollBar\"", appAxaml);

        // #139: App.axaml.cs skips redundant ApplyTheme on Light startup; SplashWindow guards UI thread
        string appCs = File.ReadAllText(Path.Combine(repoRoot, "src", "NovelTranslator.App", "App.axaml.cs"));
        Assert.Contains("\"Light\"", appCs);
        string splashCs = File.ReadAllText(Path.Combine(repoRoot, "src", "NovelTranslator.App", "Views", "SplashWindow.axaml.cs"));
        Assert.Contains("Dispatcher.UIThread.CheckAccess()", splashCs);

        // #140: #if DEBUG around .LogToTrace(), no redundant Grid.RowSpan="2", blocked URL notification in BrowserImportWindow
        string programCs = File.ReadAllText(Path.Combine(repoRoot, "src", "NovelTranslator.App", "Program.cs"));
        Assert.Contains("#if DEBUG", programCs);

        string mainAxaml = File.ReadAllText(Path.Combine(repoRoot, "src", "NovelTranslator.App", "Views", "MainWindow.axaml"));
        Assert.DoesNotContain("DragGhostCanvas\" Grid.RowSpan=\"2\"", mainAxaml);

        string browserCs = File.ReadAllText(Path.Combine(repoRoot, "src", "NovelTranslator.App", "Views", "BrowserImportWindow.axaml.cs"));
        Assert.Contains("IsAllowedNavigationUri", browserCs);
        Assert.Contains("ไม่อนุญาต", browserCs);
    }
}
