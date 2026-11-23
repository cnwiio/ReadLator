using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NovelTranslator.App.ViewModels;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Export;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;
using NovelTranslator.Core.Translation;
using Xunit;

namespace NovelTranslator.Tests;

public class NewFeaturesTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly NovelDatabase _database;
    private readonly NovelRepository _repository;

    public NewFeaturesTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"test_new_{Path.GetRandomFileName()}.db");
        _database = new NovelDatabase(_tempDbPath);
        _database.Initialize();
        _repository = new NovelRepository(_database);
    }

    public void Dispose()
    {
        if (File.Exists(_tempDbPath))
        {
            try { File.Delete(_tempDbPath); } catch { }
        }
    }

    private static async Task WaitForChaptersLoadedAsync(MainViewModel vm, int expectedCount, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while ((vm.Chapters.Count < expectedCount || vm.SelectedChapter == null) && sw.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(15);
        }
        Assert.True(vm.Chapters.Count >= expectedCount, $"Timed out waiting for {expectedCount} chapters to load (got {vm.Chapters.Count}).");
    }

    [Theory]
    [InlineData("ch_001", "Chapter 12: The Awakening\nOnce upon a time...", 1, "ตอนที่ 12: The Awakening")]
    [InlineData("My Novel - Chapter 4: Rain | RoyalRoad", "Rain fell softly on the roof.", 1, "ตอนที่ 4: Rain")]
    [InlineData("003_The_Trial", "The hall was silent.", 3, "ตอนที่ 3: The Trial")]
    [InlineData("005", "Silent night.", 5, "ตอนที่ 5")]
    [InlineData("raw_dump", "第15章 剑气", 1, "ตอนที่ 15: 剑气")]
    public void SmartChapterNaming_ResolvesCleanThaiNormalizedTitles(string rawName, string content, int ordinal, string expected)
    {
        string actual = SmartChapterNaming.ResolveTitle(rawName, content, ordinal);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("Shadow Slave Chapter 15: The Dark Castle", "Darkness spread across the ruins.", 1, null, "ตอนที่ 15: The Dark Castle")]
    [InlineData("Shadow Slave - Chapter 12 - The Awakening - NovelBin", "Body text.", 1, null, "ตอนที่ 12: The Awakening")]
    [InlineData("Shadow Slave - The Awakening", "Body text.", 7, "Shadow Slave", "ตอนที่ 7: The Awakening")]
    [InlineData("Shadow Slave | WebNovel", "Body text.", 3, "Shadow Slave", "ตอนที่ 3")]
    [InlineData("The Trial", "Body text.", 4, "Shadow Slave", "ตอนที่ 4: The Trial")]
    [InlineData("ตอนที่ 8: Shadow Slave", "Body text.", 8, "Shadow Slave", "ตอนที่ 8")]
    public void SmartChapterNaming_StripsStoryTitleAndForcesChapterPrefix(string rawName, string content, int ordinal, string? storyTitle, string expected)
    {
        string actual = SmartChapterNaming.ResolveTitle(rawName, content, ordinal, storyTitle);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task UndoDeleteChapter_RestoresChapterAndChunksAtOriginalOrdinal()
    {
        var story = new Story { Title = "Undo Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "ตอนที่ 1", OriginalText = "One", TranslatedText = "หนึ่ง", Status = ChapterStatus.Translated };
        var ch2 = new Chapter { StoryId = story.Id, Ordinal = 2, Title = "ตอนที่ 2", OriginalText = "Two", TranslatedText = "สอง", Status = ChapterStatus.Translated };
        var ch3 = new Chapter { StoryId = story.Id, Ordinal = 3, Title = "ตอนที่ 3", OriginalText = "Three", TranslatedText = "สาม", Status = ChapterStatus.Translated };
        ch1.Id = await _repository.InsertChapterAsync(ch1);
        ch2.Id = await _repository.InsertChapterAsync(ch2);
        ch3.Id = await _repository.InsertChapterAsync(ch3);

        await _repository.SaveChunksAsync(ch2.Id, new List<string> { "Two" });
        var chunks = await _repository.GetChunksByChapterAsync(ch2.Id);
        chunks[0].TranslatedText = "สอง";
        chunks[0].IsCompleted = true;
        await _repository.UpdateChunkAsync(chunks[0]);

        var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true);
        vm.SelectedStory = story;
        await WaitForChaptersLoadedAsync(vm, 3);
        vm.SelectedChapter = vm.Chapters[1];
        vm.RequestConfirmDialog = _ => Task.FromResult(true);

        await vm.DeleteChapterAsync();

        Assert.True(vm.CanUndoDeleteChapter);
        Assert.Equal(2, vm.Chapters.Count);
        Assert.DoesNotContain(vm.Chapters, c => c.Title == "ตอนที่ 2");

        await vm.UndoDeleteChapterAsync();

        Assert.False(vm.CanUndoDeleteChapter);
        Assert.Equal(3, vm.Chapters.Count);
        Assert.Equal("ตอนที่ 2", vm.Chapters[1].Title);
        Assert.Equal(2, vm.Chapters[1].Ordinal);

        var restoredChunks = await _repository.GetChunksByChapterAsync(vm.Chapters[1].Id);
        Assert.Single(restoredChunks);
        Assert.True(restoredChunks[0].IsCompleted);
        Assert.Equal("สอง", restoredChunks[0].TranslatedText);
    }

    private sealed class FakeStreamingLlmClient : ILlmClient
    {
        private readonly string[] _tokens;
        public FakeStreamingLlmClient(params string[] tokens) => _tokens = tokens;

        public Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((true, "OK"));

        public Task<List<ModelInfo>> GetModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<ModelInfo>());

        public async IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature = 0.3f,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var token in _tokens)
            {
                await Task.Yield();
                yield return token;
            }
        }
    }

    [Theory]
    [InlineData(TranslationAppearanceMode.PerChunk, false)]
    [InlineData(TranslationAppearanceMode.WordByWord, true)]
    public async Task TranslationPipeline_RespectsTranslationAppearanceMode(TranslationAppearanceMode mode, bool expectStreamingTextUpdates)
    {
        var story = new Story { Title = "Appearance Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var chapter = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "ตอนที่ 1", OriginalText = "Hello world." };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var settings = new AppSettings { TranslationAppearance = mode };
        var fakeLlm = new FakeStreamingLlmClient("สวัสดี", " ", "ชาวโลก", " ", "ทั้งหลาย", "!");
        var pipeline = new TranslationPipeline(_repository, fakeLlm, settings);

        var updates = new List<TranslationProgressInfo>();
        var syncProgress = new SynchronousProgress<TranslationProgressInfo>(info => updates.Add(info));

        await pipeline.TranslateChapterAsync(story, chapter, syncProgress, forceRetranslate: true);

        bool hadIntermediateCombinedText = updates.Any(u => u.StreamedWordCount > 0 && !string.IsNullOrEmpty(u.CombinedTranslatedTextSoFar));
        Assert.Equal(expectStreamingTextUpdates, hadIntermediateCombinedText);
        Assert.Equal("สวัสดี ชาวโลก ทั้งหลาย!", chapter.TranslatedText);
    }

    [Fact]
    public async Task ImportWebChapterAsync_ReplacesStarterPlaceholderInChapter1()
    {
        var story = new Story { Title = "New Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var ch1 = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "ตอนที่ 1",
            OriginalText = "Paste your English story here...\n\nThen click the 'แปล' button!"
        };
        ch1.Id = await _repository.InsertChapterAsync(ch1);

        var vm = new NovelTranslator.App.ViewModels.MainViewModel(new AppSettings(), _database, deferInitialLoad: true);
        vm.Stories.Add(story);
        vm.SelectedStory = story;
        for (int i = 0; i < 20 && vm.Chapters.Count == 0; i++)
        {
            await Task.Delay(25);
        }
        Assert.Single(vm.Chapters);
        vm.SelectedChapter = vm.Chapters[0];

        await vm.ImportWebChapterAsync(new NovelTranslator.Core.Export.WebChapterResult("Chapter One", "Imported web content."));

        Assert.Single(vm.Chapters);
        Assert.Equal("ตอนที่ 1", vm.SelectedChapter.Title);
        Assert.Equal("Imported web content.", vm.OriginalText);
    }

    [Fact]
    public async Task ImportWebChapterAsync_StripsStoryTitleFromHtmlAndStoryContext()
    {
        const string html = """
            <!DOCTYPE html>
            <html>
            <head>
                <title>Shadow Slave - The Awakening - NovelBin</title>
                <meta property="og:novel:book_name" content="Shadow Slave" />
            </head>
            <body>
                <article>
                    <p>Sunny stared at the dark clouds rolling across the Forgotten Shore while keeping his lantern dimmed behind the broken stone pillar.</p>
                    <p>Somewhere below the cliff, the tide hissed against ancient bones and rusted iron chains left behind by forgotten expeditions.</p>
                    <p>He tightened his grip on the dagger and waited silently until the patrol passed beneath the archway without noticing him.</p>
                </article>
            </body>
            </html>
            """;

        var extracted = WebChapterImportService.ExtractFromHtml("https://example.com/shadow-slave/chapter-12", html);
        Assert.Equal("ตอนที่ 12: The Awakening", extracted.Title);

        var story = new Story { Title = "Shadow Slave" };
        story.Id = await _repository.InsertStoryAsync(story);
        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "ตอนที่ 1", OriginalText = "Existing chapter" };
        ch1.Id = await _repository.InsertChapterAsync(ch1);

        var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true);
        vm.Stories.Add(story);
        vm.SelectedStory = story;
        for (int i = 0; i < 20 && vm.Chapters.Count == 0; i++)
        {
            await Task.Delay(25);
        }

        await vm.ImportWebChapterAsync(new WebChapterResult("Shadow Slave - Second Trial", "Second chapter text."));
        Assert.Equal(2, vm.Chapters.Count);
        Assert.Equal("ตอนที่ 2: Second Trial", vm.Chapters[1].Title);
    }

    [Fact]
    public async Task MobileExportService_ExportsValidHtmlAndEpubInBothModes()
    {
        var story = new Story { Id = 10, Title = "Mobile Export Story", SourceLang = "English", TargetLang = "Thai" };
        var chapters = new List<Chapter>
        {
            new()
            {
                StoryId = 10,
                Ordinal = 1,
                Title = "ตอนที่ 1: Dawn",
                OriginalText = "First English line.\n\nSecond English line.",
                TranslatedText = "บรรทัดไทยแรก\n\nบรรทัดไทยที่สอง"
            }
        };

        string tempDir = Path.Combine(Path.GetTempPath(), $"nt_mob_{Path.GetRandomFileName()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string htmlTransPath = Path.Combine(tempDir, "trans.html");
            string htmlBiPath = Path.Combine(tempDir, "bi.html");
            await MobileExportService.ExportHtmlAsync(htmlTransPath, story, chapters, ExportContentMode.TranslatedOnly);
            await MobileExportService.ExportHtmlAsync(htmlBiPath, story, chapters, ExportContentMode.Bilingual);

            string htmlTrans = await File.ReadAllTextAsync(htmlTransPath);
            Assert.Contains("Mobile Export Story", htmlTrans);
            Assert.Contains("บรรทัดไทยแรก", htmlTrans);
            Assert.DoesNotContain("First English line.", htmlTrans);

            string htmlBi = await File.ReadAllTextAsync(htmlBiPath);
            Assert.Contains("First English line.", htmlBi);
            Assert.Contains("บรรทัดไทยแรก", htmlBi);
            Assert.Contains("toggleOriginal()", htmlBi);

            string epubPath = Path.Combine(tempDir, "book.epub");
            await MobileExportService.ExportEpubAsync(epubPath, story, chapters, ExportContentMode.Bilingual);
            Assert.True(File.Exists(epubPath));

            using var zip = System.IO.Compression.ZipFile.OpenRead(epubPath);
            Assert.Equal("mimetype", zip.Entries[0].FullName);
            using (var reader = new StreamReader(zip.Entries[0].Open()))
            {
                Assert.Equal("application/epub+zip", await reader.ReadToEndAsync());
            }
            Assert.NotNull(zip.GetEntry("META-INF/container.xml"));
            Assert.NotNull(zip.GetEntry("OEBPS/content.opf"));
            Assert.NotNull(zip.GetEntry("OEBPS/nav.xhtml"));
            Assert.NotNull(zip.GetEntry("OEBPS/toc.ncx"));

            var chEntry = zip.GetEntry("OEBPS/chapter_1.xhtml");
            Assert.NotNull(chEntry);
            using var chReader = new StreamReader(chEntry!.Open());
            string chXml = await chReader.ReadToEndAsync();
            Assert.Contains("First English line.", chXml);
            Assert.Contains("บรรทัดไทยแรก", chXml);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LocalWifiServer_ServesTranslatedAndBilingualHtml()
    {
        var story = new Story { Title = "Wi-Fi Story", SourceLang = "English", TargetLang = "Thai" };
        story.Id = await _repository.InsertStoryAsync(story);
        await _repository.InsertChapterAsync(new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "ตอนที่ 1",
            OriginalText = "Original Wi-Fi text.",
            TranslatedText = "เนื้อหาสำหรับอ่านบนมือถือ",
            Status = ChapterStatus.Translated
        });

        using var server = new LocalWifiServer(_repository, () => story.Id, preferredPort: 0);
        server.Start();
        Assert.True(server.IsRunning);
        Assert.True(server.Port > 0);

        using var handler = new System.Net.Http.HttpClientHandler { UseCookies = true, CookieContainer = new System.Net.CookieContainer() };
        using var http = new System.Net.Http.HttpClient(handler);
        string translatedBody = await http.GetStringAsync(server.AuthenticatedLocalUrl);
        Assert.Contains("Wi-Fi Story", translatedBody);
        Assert.Contains("เนื้อหาสำหรับอ่านบนมือถือ", translatedBody);
        Assert.DoesNotContain("Original Wi-Fi text.", translatedBody);

        string bilingualBody = await http.GetStringAsync($"{server.LocalUrl}?story={story.Id}&mode=bilingual");
        Assert.Contains("Original Wi-Fi text.", bilingualBody);
        Assert.Contains("เนื้อหาสำหรับอ่านบนมือถือ", bilingualBody);

        using var unknownResp = await http.GetAsync($"{server.LocalUrl}apple-touch-icon.png");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, unknownResp.StatusCode);

        server.Stop();
        Assert.False(server.IsRunning);
    }

    [Fact]
    public async Task StartTranslationAsync_MultipleSelectedChapters_TranslatesSequentiallyAndSkipsCompleted()
    {
        var story = new Story { Title = "Batch Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "ตอนที่ 1", OriginalText = "Hello world one.", TranslatedText = "คำแปลเดิมตอนหนึ่ง", Status = ChapterStatus.Translated };
        var ch2 = new Chapter { StoryId = story.Id, Ordinal = 2, Title = "ตอนที่ 2", OriginalText = "Hello world two.", Status = ChapterStatus.NotTranslated };
        var ch3 = new Chapter { StoryId = story.Id, Ordinal = 3, Title = "ตอนที่ 3", OriginalText = "Hello world three.", Status = ChapterStatus.NotTranslated };
        var ch4 = new Chapter { StoryId = story.Id, Ordinal = 4, Title = "ตอนที่ 4", OriginalText = "Unselected chapter.", Status = ChapterStatus.NotTranslated };
        ch1.Id = await _repository.InsertChapterAsync(ch1);
        ch2.Id = await _repository.InsertChapterAsync(ch2);
        ch3.Id = await _repository.InsertChapterAsync(ch3);
        ch4.Id = await _repository.InsertChapterAsync(ch4);

        await _repository.SaveChunksAsync(ch1.Id, new List<string> { "Hello world one." });
        var c1Chunks = await _repository.GetChunksByChapterAsync(ch1.Id);
        c1Chunks[0].TranslatedText = "คำแปลเดิมตอนหนึ่ง";
        c1Chunks[0].IsCompleted = true;
        await _repository.UpdateChunkAsync(c1Chunks[0]);

        var fakeLlm = new GatedQueueLlmClient(
            _ => Task.FromResult("คำแปลตอนสอง"),
            _ => Task.FromResult("คำแปลตอนสาม"));

        var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = false }, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => fakeLlm
        };
        vm.SelectedStory = story;
        await WaitForChaptersLoadedAsync(vm, 4);

        vm.Chapters[0].IsSelected = true;
        vm.Chapters[1].IsSelected = true;
        vm.Chapters[2].IsSelected = true;
        vm.NotifyChapterSelectionChanged();

        Assert.Equal(3, vm.SelectedChaptersCount);
        Assert.Equal("แปลที่เลือก (3 ตอน)", vm.TranslateButtonText);
        Assert.Equal("แปลซ้ำที่เลือก (3 ตอน)", vm.RetranslateMenuText);

        bool confirmCalled = false;
        vm.RequestConfirmDialog = _ => { confirmCalled = true; return Task.FromResult(true); };

        await vm.StartTranslationAsync();

        Assert.False(confirmCalled);
        Assert.Equal(2, fakeLlm.CallCount);
        Assert.Equal("คำแปลเดิมตอนหนึ่ง", vm.Chapters[0].TranslatedText);
        Assert.Equal("คำแปลตอนสอง", vm.Chapters[1].TranslatedText);
        Assert.Equal("คำแปลตอนสาม", vm.Chapters[2].TranslatedText);
        Assert.Equal(string.Empty, vm.Chapters[3].TranslatedText);
        Assert.Equal(ChapterStatus.Translated, vm.Chapters[1].Status);
        Assert.Equal(ChapterStatus.Translated, vm.Chapters[2].Status);
        Assert.Equal(ChapterStatus.NotTranslated, vm.Chapters[3].Status);
    }

    [Fact]
    public async Task RetranslateAllAsync_MultipleSelectedChapters_ConfirmsAndForceRetranslatesAll()
    {
        var story = new Story { Title = "Batch Retranslate Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "ตอนที่ 1", OriginalText = "First alpha.", TranslatedText = "เก่าหนึ่ง", Status = ChapterStatus.Translated };
        var ch2 = new Chapter { StoryId = story.Id, Ordinal = 2, Title = "ตอนที่ 2", OriginalText = "Second beta.", TranslatedText = "เก่าสอง", Status = ChapterStatus.Translated };
        ch1.Id = await _repository.InsertChapterAsync(ch1);
        ch2.Id = await _repository.InsertChapterAsync(ch2);

        var fakeLlm = new GatedQueueLlmClient(
            _ => Task.FromResult("ใหม่หนึ่ง"),
            _ => Task.FromResult("ใหม่สอง"));

        var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = false }, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => fakeLlm
        };
        vm.SelectedStory = story;
        await WaitForChaptersLoadedAsync(vm, 2);

        vm.Chapters[0].IsSelected = true;
        vm.Chapters[1].IsSelected = true;
        vm.NotifyChapterSelectionChanged();

        // ปฏิเสธการยืนยัน -> ต้องไม่แปลซ้ำและคงคำแปลเดิม
        bool confirmPrompted = false;
        vm.RequestConfirmDialog = _ => { confirmPrompted = true; return Task.FromResult(false); };
        await vm.RetranslateAllAsync();
        Assert.True(confirmPrompted);
        Assert.Equal(0, fakeLlm.CallCount);
        Assert.Equal("เก่าหนึ่ง", vm.Chapters[0].TranslatedText);

        // ยืนยันแปลซ้ำ -> ล้างคำแปลเดิมและแปลใหม่ทุกตอนที่เลือก
        vm.RequestConfirmDialog = _ => Task.FromResult(true);
        await vm.RetranslateAllAsync();
        Assert.Equal(2, fakeLlm.CallCount);
        Assert.Equal("ใหม่หนึ่ง", vm.Chapters[0].TranslatedText);
        Assert.Equal("ใหม่สอง", vm.Chapters[1].TranslatedText);
    }

    [Fact]
    public async Task ReadingMode_ChapterNavigationWorksWhileTranslatingWithoutHijackingSelection()
    {
        var story = new Story { Title = "Reading Nav Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "ตอนที่ 1", OriginalText = "One", TranslatedText = "คำแปลหนึ่ง", Status = ChapterStatus.Translated };
        var ch2 = new Chapter { StoryId = story.Id, Ordinal = 2, Title = "ตอนที่ 2", OriginalText = "Two", Status = ChapterStatus.NotTranslated };
        var ch3 = new Chapter { StoryId = story.Id, Ordinal = 3, Title = "ตอนที่ 3", OriginalText = "Three", Status = ChapterStatus.NotTranslated };
        ch1.Id = await _repository.InsertChapterAsync(ch1);
        ch2.Id = await _repository.InsertChapterAsync(ch2);
        ch3.Id = await _repository.InsertChapterAsync(ch3);

        var ch2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCh2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeLlm = new GatedQueueLlmClient(
            async _ =>
            {
                ch2Entered.TrySetResult();
                await releaseCh2.Task;
                return "คำแปลสอง";
            },
            _ => Task.FromResult("คำแปลสาม"));

        var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = false }, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => fakeLlm
        };
        vm.SelectedStory = story;
        await WaitForChaptersLoadedAsync(vm, 3);

        vm.SelectedChapter = vm.Chapters[0];
        vm.ToggleFocusMode();
        Assert.True(vm.IsFocusMode);

        vm.Chapters[1].IsSelected = true;
        vm.Chapters[2].IsSelected = true;
        vm.NotifyChapterSelectionChanged();

        var batchTask = vm.StartTranslationAsync();
        await ch2Entered.Task;
        Assert.True(vm.IsTranslating);
        Assert.Equal(vm.Chapters[0].Id, vm.SelectedChapter!.Id);

        // ในโหมดอ่านขณะกำลังแปล ต้องสลับตอนอ่านได้ตามปกติ
        vm.NextChapter();
        Assert.Equal(vm.Chapters[1].Id, vm.SelectedChapter!.Id);
        vm.PreviousChapter();
        Assert.Equal(vm.Chapters[0].Id, vm.SelectedChapter!.Id);

        releaseCh2.TrySetResult();
        await batchTask;

        // คิวแปลจบแล้ว ต้องไม่ดึงตอนที่กำลังอ่านหนีจากตอนที่ 1
        Assert.Equal(vm.Chapters[0].Id, vm.SelectedChapter!.Id);
        Assert.Equal("คำแปลสอง", vm.Chapters[1].TranslatedText);
        Assert.Equal("คำแปลสาม", vm.Chapters[2].TranslatedText);

        var dbChapters = await _repository.GetChaptersByStoryAsync(story.Id);
        Assert.Equal(ChapterStatus.Translated, dbChapters[1].Status);
        Assert.Equal(ChapterStatus.Translated, dbChapters[2].Status);
    }

    [Fact]
    public async Task ImportFromUrlAsync_AllowedWhileTranslating_DoesNotResetIsTranslatingOrHijackSelectedChapter()
    {
        var story = new Story { Title = "Concurrent Import Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "ตอนที่ 1", OriginalText = "One", Status = ChapterStatus.NotTranslated };
        var ch2 = new Chapter { StoryId = story.Id, Ordinal = 2, Title = "ตอนที่ 2", OriginalText = "Two", Status = ChapterStatus.NotTranslated };
        ch1.Id = await _repository.InsertChapterAsync(ch1);
        ch2.Id = await _repository.InsertChapterAsync(ch2);

        var ch2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCh2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeLlm = new GatedQueueLlmClient(async _ =>
        {
            ch2Entered.TrySetResult();
            await releaseCh2.Task;
            return "คำแปลสอง";
        });

        bool dialogOpened = false;
        string? shownError = null;
        var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = false }, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => fakeLlm,
            RequestWebImportDialog = () =>
            {
                dialogOpened = true;
                return Task.FromResult<WebMultiImportOptions?>(
                    new WebMultiImportOptions("http://localhost/blocked", WebImportRangeMode.ByCount, 1));
            },
            RequestShowErrorDialog = msg => shownError = msg
        };

        vm.Stories.Add(story);
        vm.SelectedStory = story;
        await WaitForChaptersLoadedAsync(vm, 2);

        vm.SelectedChapter = vm.Chapters[0];
        vm.Chapters[1].IsSelected = true;
        vm.NotifyChapterSelectionChanged();

        var batchTask = vm.StartTranslationAsync();
        await ch2Entered.Task;
        Assert.True(vm.IsTranslating);

        await vm.ImportFromUrlAsync();
        Assert.True(dialogOpened);
        Assert.False(string.IsNullOrWhiteSpace(shownError));
        Assert.True(vm.IsTranslating);
        Assert.False(vm.IsImportingFromWeb);

        long selectedIdBeforeImport = vm.SelectedChapter!.Id;
        await vm.ImportWebChapterAsync(new WebChapterResult("ตอนที่ 3: ใหม่", "เนื้อหาใหม่"), story);
        Assert.Equal(3, vm.Chapters.Count);
        Assert.Equal(selectedIdBeforeImport, vm.SelectedChapter!.Id);
        Assert.NotEqual(vm.Chapters[2].Id, vm.SelectedChapter!.Id);
        Assert.True(vm.IsTranslating);

        releaseCh2.TrySetResult();
        await batchTask;

        Assert.False(vm.IsTranslating);
        var dbChapters = await _repository.GetChaptersByStoryAsync(story.Id);
        Assert.Equal(3, dbChapters.Count);
        Assert.Equal("คำแปลสอง", dbChapters[1].TranslatedText);
    }

    [Fact]
    public void MobileExportService_BuildMobileHtml_IncludesFontSwitcher_LargeFontRange_CtrlScroll_AndEmbeddedCustomFont()
    {
        string fontsAssetDir = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "NovelTranslator.App", "Assets", "Fonts"));
        string tahomaTtf = Path.Combine(fontsAssetDir, "tahoma.ttf");
        Assert.True(File.Exists(tahomaTtf));

        string tempFontsDir = Path.Combine(Path.GetTempPath(), $"nt_expfonts_{Path.GetRandomFileName()}");
        try
        {
            CustomFontService.InstallFontFile(tahomaTtf, tempFontsDir);

            var story = new Story { Id = 42, Title = "Export Font Test" };
            var chapters = new[]
            {
                new Chapter
                {
                    StoryId = 42,
                    Ordinal = 1,
                    Title = "ตอนที่ 1",
                    OriginalText = "Hello",
                    TranslatedText = "สวัสดีโลกนิยาย",
                    Status = ChapterStatus.Translated
                }
            };

            string html = MobileExportService.BuildMobileHtml(
                story,
                chapters,
                ExportContentMode.TranslatedOnly,
                allStories: null,
                preferredFontFamily: "Tahoma",
                customFonts: null,
                customFontsDirectory: tempFontsDir);

            Assert.Contains("id=\"fontSelect\"", html);
            Assert.Contains("Sarabun", html);
            Assert.Contains("Noto Serif Thai", html);
            Assert.Contains("Prompt", html);
            Assert.Contains("data:font/ttf;base64,", html);
            Assert.Contains("const MAX_SIZE = 64;", html);
            Assert.Contains("const MIN_SIZE = 12;", html);
            Assert.Contains("e.ctrlKey", html);
            Assert.Contains("DEFAULT_FONT_KEY = 'custom_0'", html);
            Assert.Contains("id=\"prevTopBtn\"", html);
            Assert.Contains("id=\"nextTopBtn\"", html);
            Assert.Contains("id=\"readerTopbar\"", html);
            Assert.Contains("id=\"topbarPeek\"", html);
            Assert.Contains("showTopbar()", html);
            Assert.Contains("hideTopbar()", html);
            Assert.Contains("upAccum >= 48", html);
            Assert.Contains("--topbar-h", html);
            Assert.Contains("syncNavButtons", html);
        }
        finally
        {
            if (Directory.Exists(tempFontsDir)) Directory.Delete(tempFontsDir, recursive: true);
        }
    }

    [Fact]
    public async Task LocalWifiServer_ServesUploadedCustomFont_AndRejectsInvalidFontPath()
    {
        string fontsAssetDir = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "NovelTranslator.App", "Assets", "Fonts"));
        string tahomaTtf = Path.Combine(fontsAssetDir, "tahoma.ttf");
        Assert.True(File.Exists(tahomaTtf));

        string tempFontsDir = Path.Combine(Path.GetTempPath(), $"nt_wififonts_{Path.GetRandomFileName()}");
        try
        {
            CustomFontService.InstallFontFile(tahomaTtf, tempFontsDir);

            var story = new Story { Title = "Wi-Fi Font Story", SourceLang = "English", TargetLang = "Thai" };
            story.Id = await _repository.InsertStoryAsync(story);
            await _repository.InsertChapterAsync(new Chapter
            {
                StoryId = story.Id,
                Ordinal = 1,
                Title = "ตอนที่ 1",
                OriginalText = "Source",
                TranslatedText = "เนื้อหา",
                Status = ChapterStatus.Translated
            });

            using var server = new LocalWifiServer(
                _repository,
                () => story.Id,
                preferredPort: 0,
                getPreferredFontFamily: () => "Tahoma",
                customFontsDirectory: tempFontsDir);
            server.Start();

            using var handler = new System.Net.Http.HttpClientHandler { UseCookies = true, CookieContainer = new System.Net.CookieContainer() };
            using var http = new System.Net.Http.HttpClient(handler);
            string html = await http.GetStringAsync(server.AuthenticatedLocalUrl);
            Assert.Contains("id=\"fontSelect\"", html);
            Assert.Contains("src: url('/fonts/0')", html);

            using var fontResp = await http.GetAsync($"{server.LocalUrl}fonts/0");
            Assert.Equal(System.Net.HttpStatusCode.OK, fontResp.StatusCode);
            Assert.Equal("font/ttf", fontResp.Content.Headers.ContentType?.MediaType);
            byte[] downloaded = await fontResp.Content.ReadAsByteArrayAsync();
            Assert.True(downloaded.Length > 1000);

            using var missingResp = await http.GetAsync($"{server.LocalUrl}fonts/99");
            Assert.Equal(System.Net.HttpStatusCode.NotFound, missingResp.StatusCode);

            using var nonNumericResp = await http.GetAsync($"{server.LocalUrl}fonts/abc");
            Assert.Equal(System.Net.HttpStatusCode.NotFound, nonNumericResp.StatusCode);

            using var traversalResp = await http.GetAsync($"{server.LocalUrl}fonts/..%2F..");
            Assert.Equal(System.Net.HttpStatusCode.NotFound, traversalResp.StatusCode);

            server.Stop();
        }
        finally
        {
            if (Directory.Exists(tempFontsDir)) Directory.Delete(tempFontsDir, recursive: true);
        }
    }

    [Fact]
    public async Task MainViewModel_FontSizeRangeUpTo96_AndAddSelectedToGlossaryCommand()
    {
        var story = new Story { Title = "Hotkey Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var vm = new MainViewModel(new AppSettings { EditorFontSize = 94, EnableAutoGlossaryScan = false }, _database, deferInitialLoad: true);
        vm.Stories.Add(story);
        vm.SelectedStory = story;

        vm.IncreaseFontSize();
        Assert.Equal(96, vm.EditorFontSize);
        vm.IncreaseFontSize();
        Assert.Equal(96, vm.EditorFontSize);
        Assert.Equal(Math.Round(96 * 1.6), vm.EditorLineHeight);
        Assert.Equal(Math.Round(96 * 1.75), vm.ReadingLineHeight);

        vm.EditorFontSize = 14;
        vm.DecreaseFontSize();
        Assert.Equal(12, vm.EditorFontSize);
        vm.DecreaseFontSize();
        Assert.Equal(12, vm.EditorFontSize);

        bool customHandlerCalled = false;
        vm.RequestAddSelectedOrOpenGlossary = () =>
        {
            customHandlerCalled = true;
            return Task.CompletedTask;
        };
        await vm.AddSelectedToGlossaryAsync();
        Assert.True(customHandlerCalled);

        bool openGlossaryFallbackCalled = false;
        vm.RequestAddSelectedOrOpenGlossary = null;
        vm.RequestOpenGlossary = _ =>
        {
            openGlossaryFallbackCalled = true;
            return Task.CompletedTask;
        };
        await vm.AddSelectedToGlossaryAsync();
        Assert.True(openGlossaryFallbackCalled);
    }

    [Fact]
    public async Task StartTranslationAsync_SingleChapter_RunsAutoGlossaryInBackgroundWithoutBlockingUi()
    {
        var story = new Story { Title = "Bg Glossary Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "ตอนที่ 1", OriginalText = "Arthur entered Valoria.", Status = ChapterStatus.NotTranslated };
        ch1.Id = await _repository.InsertChapterAsync(ch1);

        var glossaryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGlossary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeLlm = new GatedQueueLlmClient(
            _ => Task.FromResult("อาเธอร์เข้าสู่วาโลเรีย"),
            async _ =>
            {
                glossaryEntered.TrySetResult();
                await releaseGlossary.Task;
                return "[{\"source\":\"Valoria\",\"target\":\"วาโลเรีย\",\"category\":\"Location\",\"notes\":\"เมือง\"}]";
            });

        var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = true }, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => fakeLlm
        };
        vm.SelectedStory = story;
        await WaitForChaptersLoadedAsync(vm, 1);

        // Single-chapter translate should complete and unlock UI while glossary call is still gated
        await vm.StartTranslationAsync();
        Assert.False(vm.IsTranslating);
        Assert.Equal("อาเธอร์เข้าสู่วาโลเรีย", vm.TranslatedText);

        await glossaryEntered.Task;
        Assert.False(vm.IsTranslating);

        releaseGlossary.TrySetResult();
        Assert.NotNull(vm.LastBackgroundGlossaryTask);
        await vm.LastBackgroundGlossaryTask!;

        var glossary = await _repository.GetGlossaryByStoryAsync(story.Id);
        Assert.Contains(glossary, g => g.SourceTerm == "Valoria" && g.TargetTerm == "วาโลเรีย");
        Assert.True(vm.HasAutoGlossaryNotification);
    }

    [Fact]
    public async Task StartTranslationAsync_BatchChapters_RunsAutoGlossarySequentiallySoNextChapterGetsNewTerms()
    {
        var story = new Story { Title = "Batch Glossary Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "ตอนที่ 1", OriginalText = "Arthur reached Valoria.", Status = ChapterStatus.NotTranslated };
        var ch2 = new Chapter { StoryId = story.Id, Ordinal = 2, Title = "ตอนที่ 2", OriginalText = "Valoria stood silent.", Status = ChapterStatus.NotTranslated };
        ch1.Id = await _repository.InsertChapterAsync(ch1);
        ch2.Id = await _repository.InsertChapterAsync(ch2);

        var recordedPrompts = new List<string>();
        var fakeLlm = new GatedQueueLlmClient(
            (msgs, _) => { recordedPrompts.Add(string.Join("\n", msgs.Select(m => m.Content))); return Task.FromResult("อาเธอร์มาถึงวาโลเรีย"); },
            (msgs, _) => { recordedPrompts.Add(string.Join("\n", msgs.Select(m => m.Content))); return Task.FromResult("[{\"source\":\"Valoria\",\"target\":\"วาโลเรีย\",\"category\":\"Location\",\"notes\":\"เมือง\"}]"); },
            (msgs, _) => { recordedPrompts.Add(string.Join("\n", msgs.Select(m => m.Content))); return Task.FromResult("วาโลเรียเงียบสงัด"); },
            (msgs, _) => { recordedPrompts.Add(string.Join("\n", msgs.Select(m => m.Content))); return Task.FromResult("[]"); });

        var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = true }, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => fakeLlm
        };
        vm.SelectedStory = story;
        await WaitForChaptersLoadedAsync(vm, 2);

        vm.Chapters[0].IsSelected = true;
        vm.Chapters[1].IsSelected = true;
        vm.NotifyChapterSelectionChanged();

        await vm.StartTranslationAsync();

        Assert.Equal(4, fakeLlm.CallCount);
        Assert.Contains("Valoria => วาโลเรีย", recordedPrompts[2]);
    }

    [Fact]
    public async Task StartTranslationAsync_ParallelChapters_RunsConcurrentlyPreservesSelectionStreamsWordByWordAndRunsGlossary()
    {
        var story = new Story { Title = "Parallel Chapters Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "ตอนที่ 1", OriginalText = "Chapter one content.", Status = ChapterStatus.NotTranslated };
        var ch2 = new Chapter { StoryId = story.Id, Ordinal = 2, Title = "ตอนที่ 2", OriginalText = "Chapter two content.", Status = ChapterStatus.NotTranslated };
        var ch3 = new Chapter { StoryId = story.Id, Ordinal = 3, Title = "ตอนที่ 3", OriginalText = "Chapter three content.", Status = ChapterStatus.NotTranslated };
        ch1.Id = await _repository.InsertChapterAsync(ch1);
        ch2.Id = await _repository.InsertChapterAsync(ch2);
        ch3.Id = await _repository.InsertChapterAsync(ch3);

        var ch1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ch2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDeltaObservedOnVm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedTranslatedStreamUpdates = new List<string>();
        int active = 0;
        int maxActive = 0;

        var fakeLlm = new DelegateStreamLlmClient(StreamReplyAsync);

        async IAsyncEnumerable<string> StreamReplyAsync(
            List<ChatMessage> messages,
            [EnumeratorCancellation] CancellationToken ct)
        {
            string fullPrompt = string.Join("\n", messages.Select(m => m.Content));
            if (fullPrompt.Contains("พจนานุกรมชื่อเฉพาะ") || fullPrompt.Contains("JSON Array"))
            {
                if (fullPrompt.Contains("Chapter one content."))
                {
                    yield return "[{\"source\":\"Valoria\",\"target\":\"วาโลเรีย\",\"category\":\"Location\",\"notes\":\"เมือง\"}]";
                }
                else
                {
                    yield return "[]";
                }
                yield break;
            }

            string targetSection = ExtractTargetSection(messages[^1].Content);
            int cur = Interlocked.Increment(ref active);
            while (true)
            {
                int prev = Volatile.Read(ref maxActive);
                if (cur <= prev || Interlocked.CompareExchange(ref maxActive, cur, prev) == prev) break;
            }
            try
            {
                if (targetSection.Contains("Chapter one content."))
                {
                    ch1Entered.TrySetResult();
                    await ch2Entered.Task;
                    await releaseAll.Task;
                    yield return "คำแปลตอนหนึ่ง\n";
                    await firstDeltaObservedOnVm.Task;
                    yield return "ต่อท้ายทันที";
                }
                else if (targetSection.Contains("Chapter two content."))
                {
                    ch2Entered.TrySetResult();
                    await releaseAll.Task;
                    yield return "คำแปลตอนสอง";
                }
                else
                {
                    await releaseAll.Task;
                    yield return "คำแปลตอนสาม";
                }
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }

        var settings = new AppSettings
        {
            MaxParallelChapters = 3,
            TranslationAppearance = TranslationAppearanceMode.WordByWord,
            EnableAutoGlossaryScan = true
        };

        var vm = new MainViewModel(settings, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => fakeLlm
        };
        vm.SelectedStory = story;
        for (int i = 0; i < 20 && vm.Chapters.Count < 3; i++) await Task.Delay(25);

        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.TranslatedText) && !string.IsNullOrEmpty(vm.TranslatedText))
            {
                lock (observedTranslatedStreamUpdates) observedTranslatedStreamUpdates.Add(vm.TranslatedText);
                if (vm.TranslatedText == "คำแปลตอนหนึ่ง")
                {
                    firstDeltaObservedOnVm.TrySetResult();
                }
            }
        };

        vm.Chapters[0].IsSelected = true;
        vm.Chapters[1].IsSelected = true;
        vm.Chapters[2].IsSelected = true;
        vm.NotifyChapterSelectionChanged();

        var translateTask = vm.StartTranslationAsync();
        await ch1Entered.Task;
        await ch2Entered.Task;

        // While Ch 1 and Ch 2 are both active concurrently, SelectedChapter stays anchored on Ch 1
        Assert.True(maxActive >= 2);
        Assert.Equal(vm.Chapters[0].Id, vm.SelectedChapter!.Id);

        releaseAll.TrySetResult();
        await translateTask;

        Assert.False(vm.IsTranslating);
        Assert.Equal(vm.Chapters[0].Id, vm.SelectedChapter!.Id);
        Assert.Equal("คำแปลตอนหนึ่ง\nต่อท้ายทันที", vm.Chapters[0].TranslatedText);
        Assert.Equal("คำแปลตอนสอง", vm.Chapters[1].TranslatedText);
        Assert.Equal("คำแปลตอนสาม", vm.Chapters[2].TranslatedText);
        Assert.All(vm.Chapters, c => Assert.Equal(ChapterStatus.Translated, c.Status));

        // WordByWord emitted partial streaming text before final assembly for Ch 1
        Assert.Contains(observedTranslatedStreamUpdates, t => t == "คำแปลตอนหนึ่ง");

        var glossary = await _repository.GetGlossaryByStoryAsync(story.Id);
        Assert.Contains(glossary, g => g.SourceTerm == "Valoria" && g.TargetTerm == "วาโลเรีย");
    }

    [Fact]
    public async Task StartTranslationAsync_ParallelChapters_FailFastCancelsSiblingsAndPersistsCompletedChapter()
    {
        var story = new Story { Title = "Parallel FailFast Chapters Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "ตอนที่ 1", OriginalText = "First safe chapter.", Status = ChapterStatus.NotTranslated };
        var ch2 = new Chapter { StoryId = story.Id, Ordinal = 2, Title = "ตอนที่ 2", OriginalText = "Second failing chapter.", Status = ChapterStatus.NotTranslated };
        var ch3 = new Chapter { StoryId = story.Id, Ordinal = 3, Title = "ตอนที่ 3", OriginalText = "Third queued chapter.", Status = ChapterStatus.NotTranslated };
        ch1.Id = await _repository.InsertChapterAsync(ch1);
        ch2.Id = await _repository.InsertChapterAsync(ch2);
        ch3.Id = await _repository.InsertChapterAsync(ch3);

        var ch1Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeLlm = new DelegateStreamLlmClient(StreamReplyAsync);

        async IAsyncEnumerable<string> StreamReplyAsync(
            List<ChatMessage> messages,
            [EnumeratorCancellation] CancellationToken ct)
        {
            string targetSection = ExtractTargetSection(messages[^1].Content);
            if (targetSection.Contains("First safe chapter."))
            {
                await Task.CompletedTask;
                yield return "ตอนหนึ่งรอดแล้ว";
                yield break;
            }
            if (targetSection.Contains("Second failing chapter."))
            {
                await ch1Done.Task;
                throw new InvalidOperationException("API Fatal Boom");
            }
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            yield return "ไม่ควรสำเร็จ";
        }

        var settings = new AppSettings { MaxParallelChapters = 2, EnableAutoGlossaryScan = false };
        var vm = new MainViewModel(settings, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => fakeLlm
        };
        vm.SelectedStory = story;
        for (int i = 0; i < 20 && vm.Chapters.Count < 3; i++) await Task.Delay(25);

        vm.Chapters[0].PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Chapter.Status) && vm.Chapters[0].Status == ChapterStatus.Translated)
            {
                ch1Done.TrySetResult();
            }
        };

        vm.Chapters[0].IsSelected = true;
        vm.Chapters[1].IsSelected = true;
        vm.Chapters[2].IsSelected = true;
        vm.NotifyChapterSelectionChanged();

        await vm.StartTranslationAsync();

        Assert.False(vm.IsTranslating);
        Assert.True(vm.HasError);
        Assert.Contains("API Fatal Boom", vm.LastErrorDetails);

        var dbChapters = await _repository.GetChaptersByStoryAsync(story.Id);
        Assert.Equal(ChapterStatus.Translated, dbChapters[0].Status);
        Assert.Equal("ตอนหนึ่งรอดแล้ว", dbChapters[0].TranslatedText);
        Assert.Equal(ChapterStatus.NotTranslated, dbChapters[2].Status);
    }

    private static string ExtractTargetSection(string userPrompt)
    {
        const string marker = "### ข้อความที่ต้องแปล:";
        int idx = userPrompt.LastIndexOf(marker, StringComparison.Ordinal);
        return idx >= 0 ? userPrompt.Substring(idx) : userPrompt;
    }

    private sealed class DelegateStreamLlmClient : ILlmClient
    {
        private readonly Func<List<ChatMessage>, CancellationToken, IAsyncEnumerable<string>> _handler;
        public DelegateStreamLlmClient(Func<List<ChatMessage>, CancellationToken, IAsyncEnumerable<string>> handler) => _handler = handler;

        public Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((true, "OK"));

        public Task<List<ModelInfo>> GetModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<ModelInfo>());

        public IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature = 0.3f,
            CancellationToken cancellationToken = default)
            => _handler(new List<ChatMessage>(messages), cancellationToken);
    }

    private sealed class GatedQueueLlmClient : ILlmClient
    {
        private readonly Queue<Func<IEnumerable<ChatMessage>, CancellationToken, Task<string>>> _handlers;
        public int CallCount { get; private set; }

        public GatedQueueLlmClient(params Func<CancellationToken, Task<string>>[] handlers)
        {
            _handlers = new Queue<Func<IEnumerable<ChatMessage>, CancellationToken, Task<string>>>(
                handlers.Select(h => (Func<IEnumerable<ChatMessage>, CancellationToken, Task<string>>)((_, ct) => h(ct))));
        }

        public GatedQueueLlmClient(params Func<IEnumerable<ChatMessage>, CancellationToken, Task<string>>[] handlers)
        {
            _handlers = new Queue<Func<IEnumerable<ChatMessage>, CancellationToken, Task<string>>>(handlers);
        }

        public Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((true, "OK"));

        public Task<List<ModelInfo>> GetModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<ModelInfo>());

        public async IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature = 0.3f,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            CallCount++;
            string reply = _handlers.Count > 0
                ? await _handlers.Dequeue()(messages, cancellationToken)
                : string.Empty;
            yield return reply;
        }
    }

    private sealed class SynchronousProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;
        public SynchronousProgress(Action<T> handler) => _handler = handler;
        public void Report(T value) => _handler(value);
    }
}
