using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NovelTranslator.App.ViewModels;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Glossary;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;
using NovelTranslator.Core.Translation;
using Xunit;

namespace NovelTranslator.Tests;

/// <summary>
/// Reusable Before/After verification suite covering Audit Should-Fix #13-#21.
/// Keep assertions unchanged between v7.15 baseline and post-fix verification.
/// </summary>
public class AuditShouldFixVerificationTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly NovelDatabase _database;
    private readonly NovelRepository _repository;

    public AuditShouldFixVerificationTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"test_audit_sf_{Path.GetRandomFileName()}.db");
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
    }

    [Fact]
    public void ShouldFix13_RepetitionLoop_RejectedByOutputValidator()
    {
        string source = "The knight walked down the darkened stone corridor, carefully listening for footsteps echoing behind the iron door.";
        string loopedLine = "อัศวินเดินไปตามทางเดินหินอันมืดมิดอย่างระมัดระวัง";
        string loopedTranslation = string.Join("\n", Enumerable.Repeat(loopedLine, 5));

        var loopedResult = OutputValidator.Validate(source, loopedTranslation);
        Assert.False(loopedResult.IsValid);
        Assert.NotNull(loopedResult.RetryHint);
        Assert.Contains("ซ้ำ", loopedResult.RetryHint);

        // Short emotional exclamations repeated intentionally should still be accepted
        string shortSource = "\"No! No! No! No!\" she cried out into the wind.";
        string shortExclamation = "\"ไม่! ไม่! ไม่! ไม่!\" เธอร้องตะโกนฝ่าสายลมออกไป";
        var validResult = OutputValidator.Validate(shortSource, shortExclamation);
        Assert.True(validResult.IsValid);
    }

    [Fact]
    public async Task ShouldFix14_ValidationRetry_BumpsTemperatureOnSubsequentAttempts()
    {
        var story = new Story { Title = "Temp Bump Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "The storm gathered rapidly over the ancient iron fortress."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var observedTemps = new List<double>();
        int callCount = 0;

        var handler = new DelegateHttpHandler(async req =>
        {
            callCount++;
            string json = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            observedTemps.Add(doc.RootElement.GetProperty("temperature").GetDouble());

            string content = callCount == 1
                ? "The storm gathered rapidly over the ancient iron fortress without translating at all."
                : "พายุโหมกระหน่ำอย่างรวดเร็วเหนือป้อมปราการเหล็กโบราณ";

            string sse = $"data: {JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } })}\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        var settings = new AppSettings
        {
            BaseUrl = "http://localhost:11434/v1",
            ModelName = "test-model",
            Temperature = 0.25f,
            MaxRetryAttempts = 2
        };

        using var httpClient = new HttpClient(handler);
        var pipeline = new TranslationPipeline(_repository, new LlmClient(settings, httpClient), settings);

        await pipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        Assert.Equal(2, callCount);
        Assert.True(observedTemps[1] > observedTemps[0], $"Expected retry temperature > {observedTemps[0]}, actual {observedTemps[1]}");
        Assert.InRange(observedTemps[1], 0.35, 0.81);
    }

    [Fact]
    public void ShouldFix15_Chunker_PreservesSingleNewlinesCountsCjkHandlesUnclosedQuotesAndAbbreviations()
    {
        // 1. Single-\n novel paragraphs preserved when splitting
        string singleNewlineNovel = string.Join("\n",
            "Rain hammered loudly against the wooden shutters of the old wayside inn.",
            "\"Keep your voice down,\" whispered Kael from the shadowed corner table.",
            "Slow deliberate footsteps echoed up the narrow oak staircase outside.",
            "He drew his short iron sword quietly and waited beside the heavy door.",
            "Lightning flashed across the courtyard, revealing three cloaked riders waiting below.",
            "Everyone inside the tavern held their breath as the wooden latch clicked.");
        var newlineChunks = Chunker.SplitIntoChunks(singleNewlineNovel, maxWords: 25);
        Assert.True(newlineChunks.Count >= 2);
        Assert.Contains(newlineChunks, c => c.Contains('\n'));

        // 2. CJK text estimated properly instead of counted as ~1 word
        string cjkNovel =
            "夜色沉沉，林凡独自站在青云峰顶，望着远方翻涌的云海。他握紧手中的长剑，低声说道：“无论前路多么凶险，我绝不会退缩。”" +
            "一阵寒风吹过，山脚下突然亮起数道赤红的灵光。他眼神一凛，身形如电般掠向黑暗深处。师兄早已在石碑旁等候多时，神色凝重地望向南方天际。" +
            "古老的阵法正在缓缓苏醒，整座山脉都在微微震颤，仿佛有什么沉睡千年的存在即将破封而出。";
        Assert.True(Chunker.EstimateWordCount(cjkNovel) >= 50);
        var cjkChunks = Chunker.SplitIntoChunks(cjkNovel, maxWords: 40);
        Assert.True(cjkChunks.Count >= 2);

        // 3. Unclosed quote does not lock all remaining sentences into one giant chunk
        string unclosedQuoteParagraph =
            "\"You must never speak of what lies beneath the eastern tower because the elders sealed that vault centuries ago. " +
            "Many brave knights entered the mist before dawn seeking forgotten relics. " +
            "Not a single scout returned when the crimson bell tolled three times at midnight. " +
            "Even the royal mages refused to open the bronze gates without imperial seals. " +
            "Take this silver compass and guard your thoughts closely until winter ends. " +
            "We march southward before the border patrols realize our camp has vanished.";
        var unclosedChunks = Chunker.SplitIntoChunks(unclosedQuoteParagraph, maxWords: 30);
        Assert.True(unclosedChunks.Count >= 2);

        // 4. Abbreviations do not split mid-sentence ("Mr.", "Dr.", "St.")
        string abbrevText = "Mr. Vance met Dr. Lin near St. James Avenue. They inspected every ancient rune carved upon the marble pillar carefully.";
        var abbrevChunks = Chunker.SplitIntoChunks(abbrevText, maxWords: 12);
        Assert.DoesNotContain(abbrevChunks, c => c.TrimEnd().EndsWith("Mr.", StringComparison.Ordinal));
        Assert.DoesNotContain(abbrevChunks, c => c.TrimEnd().EndsWith("Dr.", StringComparison.Ordinal));
        Assert.DoesNotContain(abbrevChunks, c => c.TrimEnd().EndsWith("St.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ShouldFix16_OutputValidator_RespectsTargetLangDetectsCjkLeftoverAndCaseInsensitiveGlossary()
    {
        // 1. TargetLang = English skips Latin-ratio penalty (1 attempt only)
        var enStory = new Story { Title = "CN to EN", SourceLang = "Chinese", TargetLang = "English" };
        enStory.Id = await _repository.InsertStoryAsync(enStory);
        var enChapter = new Chapter { StoryId = enStory.Id, Ordinal = 1, Title = "Ch 1", OriginalText = "月光如水，剑客踏雪而来。" };
        enChapter.Id = await _repository.InsertChapterAsync(enChapter);

        int enCalls = 0;
        var enPipeline = new TranslationPipeline(_repository, new DelegateLlmClient((_, _, _) =>
        {
            enCalls++;
            return Task.FromResult("Moonlight fell like silver water as the swordsman stepped silently across the snow.");
        }), new AppSettings { MaxRetryAttempts = 2 });

        await enPipeline.TranslateChapterAsync(enStory, enChapter, new Progress<TranslationProgressInfo>());
        Assert.Equal(1, enCalls);

        // 2. TargetLang = Thai rejects CJK leftover and retries
        var thStory = new Story { Title = "CN to TH", SourceLang = "Chinese", TargetLang = "Thai" };
        thStory.Id = await _repository.InsertStoryAsync(thStory);
        var thChapter = new Chapter { StoryId = thStory.Id, Ordinal = 1, Title = "Ch 1", OriginalText = "他说这是一段很长的话需要完整翻译成泰语给读者看。" };
        thChapter.Id = await _repository.InsertChapterAsync(thChapter);

        int thCalls = 0;
        var thPipeline = new TranslationPipeline(_repository, new DelegateLlmClient((_, _, _) =>
        {
            thCalls++;
            return Task.FromResult(thCalls == 1
                ? "เขากล่าวว่า 这是一段完全没有翻译出来的中文长句子内容非常多需要重新翻译"
                : "เขากล่าวว่านี่คือประโยคยาวที่ถูกแปลเป็นภาษาไทยอย่างสมบูรณ์ให้ผู้อ่านได้เข้าใจแล้ว");
        }), new AppSettings { MaxRetryAttempts = 2 });

        await thPipeline.TranslateChapterAsync(thStory, thChapter, new Progress<TranslationProgressInfo>());
        Assert.Equal(2, thCalls);
        Assert.Equal("เขากล่าวว่านี่คือประโยคยาวที่ถูกแปลเป็นภาษาไทยอย่างสมบูรณ์ให้ผู้อ่านได้เข้าใจแล้ว", thChapter.TranslatedText);

        // 3. Glossary TargetTerm exemption works case-insensitively
        var glossary = new List<GlossaryEntry>
        {
            new() { SourceTerm = "Excalibur", TargetTerm = "EXCALIBUR" }
        };
        var caseResult = OutputValidator.Validate(
            "Excalibur shone brightly above Excalibur Peak.",
            "Excalibur และ Excalibur เปล่งประกายแสงสีทองสว่างไสวเหนือยอดเขาในค่ำคืนอันเงียบสงบ",
            glossary,
            stripThinkTags: true,
            maxEnglishRatioPercent: 15);
        Assert.True(caseResult.IsValid);
    }

    [Fact]
    public void ShouldFix17_CleanPreamble_StripsThoughtTagsTrailingNotesAndSingleLineFence()
    {
        Assert.Equal("สวัสดี", OutputValidator.CleanPreamble("<thought>planning step</thought>สวัสดี"));
        Assert.Equal("สวัสดี", OutputValidator.CleanPreamble("<reasoning>step by step</reasoning>สวัสดี"));
        Assert.Equal("สวัสดีโลก", OutputValidator.CleanPreamble("```สวัสดีโลก```"));
        Assert.Equal("สวัสดีโลก", OutputValidator.CleanPreamble("สวัสดีโลก\n\nหมายเหตุ: แปลตามน้ำเสียงต้นฉบับ"));
        Assert.Equal("สวัสดีโลก", OutputValidator.CleanPreamble("สวัสดีโลก\n\n---\nNote: preserved poetic tone."));
    }

    [Fact]
    public async Task ShouldFix18_ContextEchoAndMissingGlossary_HandlesEchoAndWarnsMissingTerm()
    {
        var story = new Story { Title = "Echo & Glossary Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        await _repository.BulkInsertUniqueGlossaryEntriesAsync(new[]
        {
            new GlossaryEntry { StoryId = story.Id, SourceTerm = "Valoria", TargetTerm = "วาโลเรีย", Category = GlossaryCategory.Location }
        });

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText =
                "Arthur rested quietly beside the mountain campfire throughout the cold autumn night.\n\n" +
                "At dawn Valoria awaited them beyond the high northern stone battlements."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        int calls = 0;
        var llm = new DelegateLlmClient((_, _, _) =>
        {
            calls++;
            if (calls == 1)
                return Task.FromResult("อาเธอร์พักผ่อนอย่างเงียบสงบข้างกองไฟบนภูเขาตลอดคืนฤดูใบไม้ร่วงอันหนาวเหน็บ");

            // Deliberately echoes Chunk 1's output AND omits "วาโลเรีย"
            return Task.FromResult(
                "อาเธอร์พักผ่อนอย่างเงียบสงบข้างกองไฟบนภูเขาตลอดคืนฤดูใบไม้ร่วงอันหนาวเหน็บ\n\n" +
                "ยามรุ่งสางนครโบราณรอคอยพวกเขาอยู่เบื้องหลังกำแพงหินสูงตระหง่านทางทิศเหนือ");
        });

        var settings = new AppSettings { MaxChunkWords = 15, ContextParagraphCount = 1, MaxRetryAttempts = 1 };
        var pipeline = new TranslationPipeline(_repository, llm, settings);

        await pipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        // Must only contain Chunk 1 once (context echo stripped without re-burning tokens for glossary miss)
        int echoOccurrences = chapter.TranslatedText.Split("อาเธอร์พักผ่อนอย่างเงียบสงบข้างกองไฟบนภูเขาตลอดคืนฤดูใบไม้ร่วงอันหนาวเหน็บ", StringSplitOptions.None).Length - 1;
        Assert.Equal(1, echoOccurrences);
        Assert.Equal(2, calls);

        var chunks = await _repository.GetChunksByChapterAsync(chapter.Id);
        Assert.Equal(2, chunks.Count);
        Assert.True(chunks[1].HasWarning);
        Assert.Contains("Valoria", chunks[1].WarningMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ShouldFix19_ChunkWarnings_DisplayedInMainViewModelProgressText()
    {
        var story = new Story { Title = "Warning Visibility Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "ตอนที่ 1",
            OriginalText =
                "First paragraph of the misty valley.\n\n" +
                "Second paragraph along the narrow river.\n\n" +
                "Third paragraph beneath the pale moon.\n\n" +
                "Fourth paragraph beside the stone bridge."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var settings = new AppSettings
        {
            MaxChunkWords = 500,
            EnableAutoGlossaryScan = false,
            TranslationAppearance = TranslationAppearanceMode.PerChunk
        };

        var vm = new MainViewModel(settings, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => new DelegateLlmClient((_, _, _) =>
                Task.FromResult("ทั้งสี่ย่อหน้าถูกรวมเป็นย่อหน้าเดียวในหุบเขาแห่งหมอกและแม่น้ำสายแคบใต้แสงจันทร์นวลข้างสะพานหินโบราณ"))
        };

        vm.Stories.Add(story);
        vm.SelectedStory = story;
        for (int i = 0; i < 30 && vm.Chapters.Count == 0; i++) await Task.Delay(25);

        await vm.StartTranslationAsync();

        Assert.Contains("ข้อควรตรวจสอบ", vm.ProgressText);
    }

    [Fact]
    public async Task ShouldFix20_RetranslateParagraph_ValidatesRetriesAndSyncsChapterChunks()
    {
        var story = new Story { Title = "Retranslate Paragraph Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        // Part A: Pipeline RetranslateParagraphAsync validates and retries
        int calls = 0;
        var pipeline = new TranslationPipeline(_repository, new DelegateLlmClient((_, _, _) =>
        {
            calls++;
            return Task.FromResult(calls == 1
                ? "The warrior drew his steel blade and faced the raging thunder storm alone."
                : "นักรบชักดาบเหล็กกล้าออกมาและเผชิญหน้ากับพายุสายฟ้าที่โหมกระหน่ำเพียงลำพัง");
        }), new AppSettings { MaxRetryAttempts = 2 });

        string singleResult = await pipeline.RetranslateParagraphAsync(
            story,
            "The warrior drew his steel blade and faced the raging thunder storm alone.",
            null);

        Assert.Equal(2, calls);
        Assert.Equal("นักรบชักดาบเหล็กกล้าออกมาและเผชิญหน้ากับพายุสายฟ้าที่โหมกระหน่ำเพียงลำพัง", singleResult);

        // Part B: RetranslateParagraphInPlaceAsync syncs updated text into ChapterChunks
        var ch = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "ตอนที่ 1",
            OriginalText = "The warrior drew his blade.\n\nRain poured over the dark valley.",
            TranslatedText = "นักรบชักดาบเก่า\n\nสายฝนโปรยปรายลงเหนือหุบเขามืดมิด",
            Status = ChapterStatus.Translated
        };
        ch.Id = await _repository.InsertChapterAsync(ch);
        await _repository.SaveChunksAsync(ch.Id, new List<string> { ch.OriginalText }, forceReset: true);
        var initialChunks = await _repository.GetChunksByChapterAsync(ch.Id);
        initialChunks[0].TranslatedText = ch.TranslatedText;
        initialChunks[0].IsCompleted = true;
        await _repository.UpdateChunkAsync(initialChunks[0]);

        var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => new DelegateLlmClient((_, _, _) => Task.FromResult("นักรบชักคมดาบใหม่เอี่ยม"))
        };
        vm.Stories.Add(story);
        vm.SelectedStory = story;
        for (int i = 0; i < 120 && vm.SelectedChapter == null; i++) await Task.Delay(25);
        vm.SetParagraphMode(true);

        await vm.RetranslateParagraphInPlaceAsync(vm.Editor.ParagraphPairs[0]);

        var syncedChunks = await _repository.GetChunksByChapterAsync(ch.Id);
        Assert.Contains("นักรบชักคมดาบใหม่เอี่ยม", syncedChunks[0].TranslatedText);
    }

    [Fact]
    public async Task ShouldFix21_GlossaryExtractor_BalancedThaiTruncationAndRobustJsonArray()
    {
        // Part A: Leading "[หมายเหตุ]" bracket before real JSON Array
        string noisyResponse = "[หมายเหตุ] พบชื่อเฉพาะดังนี้ครับ:\n[{\"source\":\"Valoria\",\"target\":\"วาโลเรีย\",\"category\":\"Location\",\"notes\":\"เมืองหลวง\"}]\n[จบรายการ]";
        var parsed = GlossaryExtractor.ParseAndFilterResults(noisyResponse, new HashSet<string>());
        var single = Assert.Single(parsed);
        Assert.Equal("Valoria", single.SourceTerm);

        // Part B: Thai translation without spaces must be proportionally bounded, not sent untruncated
        string englishSource = string.Join(" ", Enumerable.Repeat("word", 40));
        string spacelessThaiTranslation = new string('ก', 1500);
        string? capturedPrompt = null;

        var extractor = new GlossaryExtractor(
            new DelegateLlmClient((msgs, _, _) =>
            {
                capturedPrompt = msgs.Last().Content;
                return Task.FromResult("[]");
            }),
            new AppSettings { GlossaryScanMaxWords = 15 });

        await extractor.ExtractNewTermsAsync(englishSource, spacelessThaiTranslation, Array.Empty<GlossaryEntry>());

        Assert.NotNull(capturedPrompt);
        int transMarker = capturedPrompt!.IndexOf("[คำแปล]", StringComparison.Ordinal);
        Assert.True(transMarker >= 0);
        string sentThai = capturedPrompt.Substring(transMarker + "[คำแปล]".Length).Trim();
        Assert.True(sentThai.Length <= 650, $"Expected proportionally bounded Thai text (<= 650 chars), actual {sentThai.Length}");
    }

    private sealed class DelegateHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _fn;
        public DelegateHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _fn(request);
    }

    private sealed class DelegateLlmClient : ILlmClient
    {
        private readonly Func<List<ChatMessage>, float, CancellationToken, Task<string>> _handler;
        public DelegateLlmClient(Func<List<ChatMessage>, float, CancellationToken, Task<string>> handler) => _handler = handler;

        public IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature,
            CancellationToken cancellationToken = default)
            => StreamChatAsync(messages, temperature, null, cancellationToken);

        public async IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature,
            string? modelOverride,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            string reply = await _handler(new List<ChatMessage>(messages), temperature, cancellationToken);
            yield return reply;
        }

        public Task<List<ModelInfo>> GetModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<ModelInfo>());

        public Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((true, "OK"));
    }
}
