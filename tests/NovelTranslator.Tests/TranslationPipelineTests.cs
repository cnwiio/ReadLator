using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;
using NovelTranslator.Core.Translation;
using Xunit;

namespace NovelTranslator.Tests;

public class TranslationPipelineTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly NovelDatabase _database;
    private readonly NovelRepository _repository;

    public TranslationPipelineTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"test_pipeline_{Path.GetRandomFileName()}.db");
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
    public async Task TranslateChapterAsync_MultiChunk_AssemblesAllChunksInOrder()
    {
        var story = new Story { Title = "Multi-Chunk Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "First paragraph here.\n\nSecond paragraph here."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var settings = new AppSettings { MaxChunkWords = 3 };
        var llm = new QueueLlmClient("ย่อหน้าหนึ่ง", "ย่อหน้าสอง");
        var pipeline = new TranslationPipeline(_repository, llm, settings);

        await pipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        Assert.Equal("ย่อหน้าหนึ่ง\n\nย่อหน้าสอง", chapter.TranslatedText);
        Assert.Equal(ChapterStatus.Translated, chapter.Status);
        Assert.Equal(2, llm.CallCount);
    }

    [Fact]
    public async Task TranslateChapterAsync_RetriesWhenValidationFailsOnFirstAttempt()
    {
        var story = new Story { Title = "Retry Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "Hello world."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var settings = new AppSettings { MaxChunkWords = 50 };
        // Attempt 1 returns empty output (fails OutputValidator), Attempt 2 returns Thai
        var llm = new QueueLlmClient("", "สวัสดีชาวโลก");
        var pipeline = new TranslationPipeline(_repository, llm, settings);

        await pipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        Assert.Equal("สวัสดีชาวโลก", chapter.TranslatedText);
        Assert.Equal(2, llm.CallCount);
    }

    [Fact]
    public async Task TranslateChapterAsync_ResumesPartiallyCompletedChapter()
    {
        var story = new Story { Title = "Resume Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "First paragraph here.\n\nSecond paragraph here.",
            TranslatedText = "ย่อหน้าหนึ่ง (แปลไว้แล้ว)"
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var settings = new AppSettings { MaxChunkWords = 3 };
        var splitTexts = Chunker.SplitIntoChunks(chapter.OriginalText, settings.MaxChunkWords);
        await _repository.SaveChunksAsync(chapter.Id, splitTexts);
        var chunks = await _repository.GetChunksByChapterAsync(chapter.Id);
        chunks[0].TranslatedText = "ย่อหน้าหนึ่ง (แปลไว้แล้ว)";
        chunks[0].IsCompleted = true;
        await _repository.UpdateChunkAsync(chunks[0]);

        var llm = new QueueLlmClient("ย่อหน้าสอง (แปลต่อ)");
        var pipeline = new TranslationPipeline(_repository, llm, settings);

        await pipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        Assert.Equal("ย่อหน้าหนึ่ง (แปลไว้แล้ว)\n\nย่อหน้าสอง (แปลต่อ)", chapter.TranslatedText);
        Assert.Equal(1, llm.CallCount);
    }

    [Fact]
    public async Task LlmClient_StreamChatAsync_ThrowsFriendlyErrorWhenModelNameEmpty()
    {
        var client = new LlmClient(new AppSettings { ModelName = "" });
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.StreamChatAsync(new[] { new ChatMessage { Role = "user", Content = "hi" } }, 0.3f))
            {
            }
        });
    }

    [Fact]
    public async Task TranslateChapterAsync_EditingLastChunk_ReplacesInsteadOfDuplicating()
    {
        var story = new Story { Title = "Resplit Reuse Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "First paragraph here.\n\nSecond paragraph here."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var settings = new AppSettings { MaxChunkWords = 3 };
        var firstPipeline = new TranslationPipeline(_repository, new QueueLlmClient("ย่อหน้าหนึ่ง", "ย่อหน้าสองเดิม"), settings);
        await firstPipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());
        Assert.Equal("ย่อหน้าหนึ่ง\n\nย่อหน้าสองเดิม", chapter.TranslatedText);

        // User edits chunk 2 source text and resumes without forceRetranslate
        chapter.OriginalText = "First paragraph here.\n\nSecond paragraph edited.";
        var resumePipeline = new TranslationPipeline(_repository, new QueueLlmClient("ย่อหน้าสองใหม่"), settings);
        await resumePipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        Assert.Equal("ย่อหน้าหนึ่ง\n\nย่อหน้าสองใหม่", chapter.TranslatedText);
        Assert.DoesNotContain("ย่อหน้าสองเดิม", chapter.TranslatedText);
    }

    [Fact]
    public async Task TranslateChapterAsync_WhenPolishModeEnabled_RunsPolishPassAndUsesPolishedText()
    {
        var story = new Story { Title = "Polish Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        await _repository.InsertGlossaryEntryAsync(new GlossaryEntry
        {
            StoryId = story.Id,
            SourceTerm = "Dragon",
            TargetTerm = "มังกร"
        });

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "First Dragon here.\n\nSecond paragraph here."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var settings = new AppSettings
        {
            Backend = BackendType.Custom,
            MaxChunkWords = 3,
            EnablePolishMode = true,
            PolishModelName = "polish-model"
        };

        var llm = new QueueLlmClient(
            "มังกรตัวแรกอยู่ที่นี่",
            "ย่อหน้าสองตรงนี้",
            "มังกรตนแรกปรากฏกาย ณ ที่แห่งนี้",
            "ส่วนที่สองสละสลวยยิ่งขึ้น");
        var pipeline = new TranslationPipeline(_repository, llm, settings);

        await pipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        Assert.Equal("มังกรตนแรกปรากฏกาย ณ ที่แห่งนี้\n\nส่วนที่สองสละสลวยยิ่งขึ้น", chapter.TranslatedText);
        Assert.Equal(ChapterStatus.Translated, chapter.Status);
        Assert.Equal(4, llm.CallCount);
        Assert.Equal(new string?[] { null, null, "polish-model", "polish-model" }, llm.RecordedModelOverrides);
        Assert.Equal(
            new ReasoningEffortMode?[]
            {
                ReasoningEffortMode.Off,
                ReasoningEffortMode.Off,
                ReasoningEffortMode.Auto,
                ReasoningEffortMode.Auto
            },
            llm.RecordedReasoningEfforts);

        // Pass 1 ส่วนที่ 2 ต้องได้รับร่างจากส่วนที่ 1
        string chunk2DraftPrompt = llm.RecordedMessages[1][1].Content;
        Assert.Contains("มังกรตัวแรกอยู่ที่นี่", chunk2DraftPrompt);

        // Pass 2 ของส่วนที่ 1 ต้องมีทั้งต้นฉบับ ร่างคำแปลแรก และ Glossary
        string chunk1PolishPrompt = llm.RecordedMessages[2][1].Content;
        Assert.Contains("First Dragon here.", chunk1PolishPrompt);
        Assert.Contains("มังกรตัวแรกอยู่ที่นี่", chunk1PolishPrompt);
        Assert.Contains("Dragon => มังกร", chunk1PolishPrompt);

        // Pass 2 ของส่วนที่ 2 ต้องได้รับบริบทที่เกลาแล้วจากส่วนที่ 1
        string chunk2PolishPrompt = llm.RecordedMessages[3][1].Content;
        Assert.Contains("มังกรตนแรกปรากฏกาย ณ ที่แห่งนี้", chunk2PolishPrompt);
    }

    [Fact]
    public async Task TranslateChapterAsync_WhenPolishPassFailsValidation_FallsBackToFirstPassTranslation()
    {
        var story = new Story { Title = "Polish Fallback Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "The hero walked into the quiet forest at dawn."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var settings = new AppSettings
        {
            MaxChunkWords = 50,
            EnablePolishMode = true
        };

        // Pass 1 valid, Pass 2 returns empty (fails validation)
        var llm = new QueueLlmClient("ผู้กล้าเดินเข้าสู่ป่าอันเงียบสงบยามรุ่งสาง", "");
        var pipeline = new TranslationPipeline(_repository, llm, settings);

        await pipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        Assert.Equal("ผู้กล้าเดินเข้าสู่ป่าอันเงียบสงบยามรุ่งสาง", chapter.TranslatedText);
        Assert.Equal(2, llm.CallCount);
    }

    [Fact]
    public async Task RetranslateParagraphAsync_WhenPolishModeEnabled_ReturnsPolishedParagraph()
    {
        var story = new Story { Title = "Polish Paragraph Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var settings = new AppSettings
        {
            EnablePolishMode = true,
            PolishModelName = "editor-llm"
        };

        var llm = new QueueLlmClient("เขาเปิดประตูอย่างช้าๆ", "เขาค่อยๆ แง้มบานประตูออก");
        var pipeline = new TranslationPipeline(_repository, llm, settings);

        string result = await pipeline.RetranslateParagraphAsync(story, "He opened the door slowly.", null);

        Assert.Equal("เขาค่อยๆ แง้มบานประตูออก", result);
        Assert.Equal(2, llm.CallCount);
        Assert.Equal(new string?[] { null, "editor-llm" }, llm.RecordedModelOverrides);
    }

    [Fact]
    public void LlmClient_BuildRequestPayload_IncludesOptionalFieldsOnlyWhenAdjusted()
    {
        var defaultClient = new LlmClient(new AppSettings());
        var defaultPayload = defaultClient.BuildRequestPayload("qwen2.5:7b", new[] { new ChatMessage("user", "hi") }, 0.3f);

        Assert.False(defaultPayload.ContainsKey("top_p"));
        Assert.False(defaultPayload.ContainsKey("max_tokens"));
        Assert.False(defaultPayload.ContainsKey("frequency_penalty"));

        var customClient = new LlmClient(new AppSettings
        {
            TopP = 0.85f,
            MaxTokens = 1500,
            FrequencyPenalty = 0.25f
        });
        var customPayload = customClient.BuildRequestPayload("qwen2.5:7b", new[] { new ChatMessage("user", "hi") }, 0.4f);

        Assert.True(customPayload.ContainsKey("top_p"));
        Assert.Equal(1500, customPayload["max_tokens"]);
        Assert.True(customPayload.ContainsKey("frequency_penalty"));
    }

    [Fact]
    public async Task TranslateChapterAsync_RespectsMaxRetryAttemptsAndContextToggles()
    {
        var story = new Story { Title = "Toggle Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var prevChapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "Previous chapter source paragraph.",
            TranslatedText = "ย่อหน้าก่อนหน้าจากตอนที่หนึ่ง",
            Status = ChapterStatus.Translated
        };
        await _repository.InsertChapterAsync(prevChapter);

        var currentChapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 2,
            Title = "Ch 2",
            OriginalText = "First chunk paragraph.\n\nSecond chunk paragraph."
        };
        currentChapter.Id = await _repository.InsertChapterAsync(currentChapter);

        // MaxRetryAttempts = 0 -> tries once even on empty response; Context toggles disabled -> no prev chapter or look-ahead
        var noRetrySettings = new AppSettings
        {
            MaxChunkWords = 3,
            MaxRetryAttempts = 0,
            EnableCrossChapterContext = false,
            EnableLookAheadContext = false,
            PovMode = PovDetectionMode.FirstPerson
        };
        var llm = new QueueLlmClient("", "ส่วนที่สอง");
        var pipeline = new TranslationPipeline(_repository, llm, noRetrySettings);

        await pipeline.TranslateChapterAsync(story, currentChapter, new Progress<TranslationProgressInfo>());

        Assert.Equal(2, llm.CallCount);
        string firstUserMsg = llm.RecordedMessages[0][1].Content;
        Assert.DoesNotContain("ย่อหน้าก่อนหน้าจากตอนที่หนึ่ง", firstUserMsg);
        Assert.DoesNotContain("บริบทย่อหน้าถัดไป", firstUserMsg);
        Assert.Contains("บุรุษที่ 1", firstUserMsg);

        // MaxRetryAttempts = 2 -> up to 3 total attempts on failing validation
        currentChapter.OriginalText = "Single chunk text.";
        currentChapter.TranslatedText = string.Empty;
        await _repository.UpdateChapterAsync(currentChapter);

        var twoRetrySettings = new AppSettings { MaxChunkWords = 50, MaxRetryAttempts = 2 };
        var retryLlm = new QueueLlmClient("", "", "คำแปลรอบที่สาม");
        var retryPipeline = new TranslationPipeline(_repository, retryLlm, twoRetrySettings);

        await retryPipeline.TranslateChapterAsync(story, currentChapter, new Progress<TranslationProgressInfo>(), forceRetranslate: true);

        Assert.Equal(3, retryLlm.CallCount);
        Assert.Equal("คำแปลรอบที่สาม", currentChapter.TranslatedText);
    }

    [Fact]
    public async Task TranslateChapterAsync_UsesCustomPolishSystemPromptIndependently()
    {
        var story = new Story { Title = "Custom Polish Prompt Story", SourceLang = "English", TargetLang = "Thai" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "He stood quietly by the river."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var settings = new AppSettings
        {
            EnablePolishMode = true,
            CustomSystemPrompt = "MAIN_TEMPLATE {SourceLang}->{TargetLang}",
            CustomPolishSystemPrompt = "POLISH_TEMPLATE {SourceLang}->{TargetLang}"
        };
        var llm = new QueueLlmClient("เขายืนเงียบๆ ริมแม่น้ำ", "เขายืนสงบนิ่งอยู่ริมสายน้ำ");
        var pipeline = new TranslationPipeline(_repository, llm, settings);

        await pipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        Assert.Contains("MAIN_TEMPLATE English->Thai", llm.RecordedMessages[0][0].Content);
        Assert.Contains("POLISH_TEMPLATE English->Thai", llm.RecordedMessages[1][0].Content);
    }

    [Fact]
    public void LlmClient_BuildEndpointUrl_TrimsWhitespaceAndRejectsEmptyBaseUrl()
    {
        var clientWithSpaces = new LlmClient(new AppSettings { BaseUrl = "  http://127.0.0.1:1234/v1/  " });
        Assert.Equal("http://127.0.0.1:1234/v1/models", clientWithSpaces.BuildEndpointUrl("/models"));
        Assert.Equal("http://127.0.0.1:1234/v1/chat/completions", clientWithSpaces.BuildEndpointUrl("/chat/completions"));

        var clientNoV1 = new LlmClient(new AppSettings { BaseUrl = " http://127.0.0.1:1234/ " });
        Assert.Equal("http://127.0.0.1:1234/v1/models", clientNoV1.BuildEndpointUrl("/models"));

        var emptyClient = new LlmClient(new AppSettings { BaseUrl = "   " });
        Assert.Throws<InvalidOperationException>(() => emptyClient.BuildEndpointUrl("/models"));
    }

    [Fact]
    public async Task TranslateChapterAsync_PureAppendToEditedChapter_PreservesManualEdits()
    {
        var story = new Story { Title = "Pure Append Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "First paragraph here.\n\nSecond paragraph here."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var settings = new AppSettings { MaxChunkWords = 3 };
        var firstPipeline = new TranslationPipeline(_repository, new QueueLlmClient("ย่อหน้าหนึ่ง", "ย่อหน้าสองเดิม"), settings);
        await firstPipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        // User manually polishes chapter.TranslatedText (chunks table still holds raw LLM output)
        chapter.TranslatedText = "ย่อหน้าหนึ่ง (ขัดเกลา)\n\nย่อหน้าสอง (ขัดเกลา)";
        chapter.Status = ChapterStatus.Edited;
        await _repository.UpdateChapterAsync(chapter);

        // User appends a 3rd paragraph and clicks Translate without forceRetranslate
        chapter.OriginalText = "First paragraph here.\n\nSecond paragraph here.\n\nThird paragraph appended.";
        var appendPipeline = new TranslationPipeline(_repository, new QueueLlmClient("ย่อหน้าสามใหม่"), settings);
        await appendPipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        Assert.Equal("ย่อหน้าหนึ่ง (ขัดเกลา)\n\nย่อหน้าสอง (ขัดเกลา)\n\nย่อหน้าสามใหม่", chapter.TranslatedText);
    }

    [Fact]
    public async Task RetranslateParagraphAsync_IncludesSurroundingSourceContextEvenWithoutTranslation()
    {
        var story = new Story { Title = "Paragraph Context Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var llm = new QueueLlmClient("“ไปกันเถอะ” เธอพูด");
        var pipeline = new TranslationPipeline(_repository, llm, new AppSettings());

        await pipeline.RetranslateParagraphAsync(
            story,
            "\"Let's go,\" she said.",
            surroundingSourceContext: "Elena raised her lantern.");

        string userPrompt = llm.RecordedMessages[0][1].Content;
        Assert.Contains("บริบทย่อหน้าก่อนหน้า", userPrompt);
        Assert.Contains("Elena raised her lantern.", userPrompt);
    }

    [Fact]
    public async Task TranslateChapterAsync_WhenAlreadyCompleted_ReturnsFalseAndPreservesEditedStatus()
    {
        var story = new Story { Title = "Completed Edited Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "Hello world."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var settings = new AppSettings { MaxChunkWords = 50 };
        var firstLlm = new QueueLlmClient("สวัสดีชาวโลก");
        var firstPipeline = new TranslationPipeline(_repository, firstLlm, settings);
        Assert.True(await firstPipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>()));

        chapter.TranslatedText = "สวัสดีชาวโลก (ขัดเกลาแล้ว)";
        chapter.Status = ChapterStatus.Edited;
        await _repository.UpdateChapterAsync(chapter);

        var noopLlm = new QueueLlmClient("ไม่ควรถูกเรียก");
        var noopPipeline = new TranslationPipeline(_repository, noopLlm, settings);
        bool anyTranslated = await noopPipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        Assert.False(anyTranslated);
        Assert.Equal(0, noopLlm.CallCount);
        Assert.Equal(ChapterStatus.Edited, chapter.Status);
        Assert.Equal("สวัสดีชาวโลก (ขัดเกลาแล้ว)", chapter.TranslatedText);
    }

    [Fact]
    public void LlmClient_ReusesSharedHttpClientAcrossInstances()
    {
        var c1 = new LlmClient(new AppSettings { BaseUrl = "http://localhost:11434/v1" });
        var c2 = new LlmClient(new AppSettings { BaseUrl = "https://api.openai.com/v1" });

        Assert.Same(c1.HttpClientInstance, c2.HttpClientInstance);
    }

    [Fact]
    public async Task LlmClient_PrewarmConnectionAsync_SilentlyHandlesEmptyOrInvalidUrl()
    {
        var emptyClient = new LlmClient(new AppSettings { BaseUrl = "" });
        var invalidClient = new LlmClient(new AppSettings { BaseUrl = "not-a-valid-url" });

        await emptyClient.PrewarmConnectionAsync();
        await invalidClient.PrewarmConnectionAsync();
    }

    [Fact]
    public async Task TranslateChapterAsync_OverlappedSave_PersistsCompletedChunkWhenNextChunkCancels()
    {
        var story = new Story { Title = "Cancel Overlap Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "First paragraph here.\n\nSecond paragraph here."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        using var cts = new CancellationTokenSource();
        var settings = new AppSettings { MaxChunkWords = 3 };
        var llm = new CancelOnSecondCallLlmClient("ย่อหน้าหนึ่งเสร็จแล้ว", cts);
        var pipeline = new TranslationPipeline(_repository, llm, settings);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>(), cancellationToken: cts.Token));

        var dbChunks = await _repository.GetChunksByChapterAsync(chapter.Id);
        Assert.True(dbChunks[0].IsCompleted);
        Assert.Equal("ย่อหน้าหนึ่งเสร็จแล้ว", dbChunks[0].TranslatedText);
        Assert.False(dbChunks[1].IsCompleted);

        var dbChapter = await _repository.GetChapterByIdAsync(chapter.Id);
        Assert.Equal("ย่อหน้าหนึ่งเสร็จแล้ว", dbChapter!.TranslatedText);

        var fts = await _repository.SearchFtsAsync(story.Id, "ย่อหน้าหนึ่งเสร็จแล้ว");
        Assert.Contains(fts, r => r.ChapterId == chapter.Id);
    }

    [Fact]
    public async Task LlmClient_StreamChatAsync_RetriesTransient429And503AndDrainsStreamToEof()
    {
        int calls = 0;
        bool reachedEof = false;
        var delays = new List<TimeSpan>();

        var handler = new DelegateHttpHandler(_ =>
        {
            calls++;
            if (calls == 1)
            {
                var r429 = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
                {
                    Content = new System.Net.Http.StringContent("rate limited")
                };
                r429.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
                return Task.FromResult(r429);
            }
            if (calls == 2)
            {
                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
                {
                    Content = new System.Net.Http.StringContent("overloaded")
                });
            }

            string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"สวัสดี\"}}]}\n\ndata: [DONE]\n\n";
            var trackingStream = new EofTrackingStream(System.Text.Encoding.UTF8.GetBytes(sse), () => reachedEof = true);
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StreamContent(trackingStream)
            });
        });

        using var httpClient = new System.Net.Http.HttpClient(handler);
        var client = new LlmClient(new AppSettings { BaseUrl = "http://mock-retry-429-503.local/v1", ModelName = "test-model" }, httpClient)
        {
            DelayAsync = (d, _) => { delays.Add(d); return Task.CompletedTask; }
        };

        var sb = new System.Text.StringBuilder();
        await foreach (var delta in client.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.3f))
        {
            sb.Append(delta);
        }

        Assert.Equal("สวัสดี", sb.ToString());
        Assert.Equal(3, calls);
        Assert.Equal(2, delays.Count);
        Assert.InRange(delays[0].TotalSeconds, 2.39, 3.61);
        Assert.InRange(delays[1].TotalSeconds, 3.19, 4.81);
        Assert.True(reachedEof);
    }

    [Fact]
    public async Task LlmClient_StreamChatAsync_RetriesTransient502And504()
    {
        int calls = 0;
        var delays = new List<TimeSpan>();

        var handler = new DelegateHttpHandler(_ =>
        {
            calls++;
            if (calls == 1)
            {
                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.BadGateway));
            }
            if (calls == 2)
            {
                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.GatewayTimeout));
            }

            string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"ผ่านแล้ว\"}}]}\n\ndata: [DONE]\n\n";
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent(sse, System.Text.Encoding.UTF8, "text/event-stream")
            });
        });

        using var httpClient = new System.Net.Http.HttpClient(handler);
        var client = new LlmClient(new AppSettings { BaseUrl = "http://mock-retry-429-503.local/v1", ModelName = "test-model" }, httpClient)
        {
            DelayAsync = (d, _) => { delays.Add(d); return Task.CompletedTask; }
        };

        var sb = new System.Text.StringBuilder();
        await foreach (var delta in client.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.3f))
        {
            sb.Append(delta);
        }

        Assert.Equal("ผ่านแล้ว", sb.ToString());
        Assert.Equal(3, calls);
        Assert.Equal(2, delays.Count);
        Assert.InRange(delays[0].TotalSeconds, 1.59, 2.41);
        Assert.InRange(delays[1].TotalSeconds, 3.19, 4.81);
    }

    [Fact]
    public async Task LlmClient_StreamChatAsync_ThrowsClearErrorOnInStreamSseError()
    {
        string sse = "data: {\"error\":{\"message\":\"Quota exceeded during stream\"}}\n\n";
        var handler = new DelegateHttpHandler(_ => Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent(sse, System.Text.Encoding.UTF8, "text/event-stream")
        }));

        using var httpClient = new System.Net.Http.HttpClient(handler);
        var client = new LlmClient(new AppSettings { BaseUrl = "http://mock-retry-429-503.local/v1", ModelName = "test-model" }, httpClient);

        var ex = await Assert.ThrowsAsync<Exception>(async () =>
        {
            await foreach (var _ in client.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.3f))
            {
            }
        });

        Assert.Contains("Quota exceeded during stream", ex.Message);
    }

    [Fact]
    public async Task LlmClient_StreamChatAsync_ThrowsClearErrorOnFinishReasonLength()
    {
        string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"ส่วนหนึ่ง\"}}]}\n\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"length\"}]}\n\ndata: [DONE]\n\n";
        var handler = new DelegateHttpHandler(_ => Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent(sse, System.Text.Encoding.UTF8, "text/event-stream")
        }));

        using var httpClient = new System.Net.Http.HttpClient(handler);
        var client = new LlmClient(new AppSettings { BaseUrl = "http://mock-retry-429-503.local/v1", ModelName = "test-model" }, httpClient);

        var received = new List<string>();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var delta in client.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.3f))
            {
                received.Add(delta);
            }
        });

        Assert.Equal(new[] { "ส่วนหนึ่ง" }, received);
        Assert.Contains("finish_reason: length", ex.Message);
    }

    [Fact]
    public async Task LlmClient_StreamChatAsync_ThrowsOnMidStreamIdleTimeout()
    {
        var handler = new DelegateHttpHandler(_ => Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StreamContent(new HangingAfterChunkStream("data: {\"choices\":[{\"delta\":{\"content\":\"เริ่ม\"}}]}\n\n"))
        }));

        using var httpClient = new System.Net.Http.HttpClient(handler);
        var client = new LlmClient(new AppSettings { BaseUrl = "http://mock-retry-429-503.local/v1", ModelName = "test-model" }, httpClient)
        {
            StreamReadTimeoutOverride = TimeSpan.FromMilliseconds(80)
        };

        var received = new List<string>();
        var ex = await Assert.ThrowsAsync<Exception>(async () =>
        {
            await foreach (var delta in client.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.3f))
            {
                received.Add(delta);
            }
        });

        Assert.Equal(new[] { "เริ่ม" }, received);
        Assert.Contains("Stream Timeout", ex.Message);
    }

    [Fact]
    public async Task LlmClient_StreamChatAsync_IgnoresMetadataChunkWithoutDelta()
    {
        string sse = "data: {\"id\":\"123\",\"choices\":[{\"index\":0,\"finish_reason\":null}],\"usage\":{\"total_tokens\":10}}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"โอเค\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
        var handler = new DelegateHttpHandler(_ => Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent(sse, System.Text.Encoding.UTF8, "text/event-stream")
        }));

        using var httpClient = new System.Net.Http.HttpClient(handler);
        var client = new LlmClient(new AppSettings { BaseUrl = "http://mock-retry-429-503.local/v1", ModelName = "test-model" }, httpClient);

        var sb = new System.Text.StringBuilder();
        await foreach (var delta in client.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.3f))
        {
            sb.Append(delta);
        }

        Assert.Equal("โอเค", sb.ToString());
    }

    [Fact]
    public async Task TranslateChapterAsync_WhitespaceOnlyCompletedChunk_RetranslatesInsteadOfSkipping()
    {
        var story = new Story { Title = "Whitespace Chunk Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "First paragraph here."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var settings = new AppSettings { MaxChunkWords = 50 };
        var splitTexts = Chunker.SplitIntoChunks(chapter.OriginalText, settings.MaxChunkWords);
        await _repository.SaveChunksAsync(chapter.Id, splitTexts);
        var chunks = await _repository.GetChunksByChapterAsync(chapter.Id);
        chunks[0].TranslatedText = "   ";
        chunks[0].IsCompleted = true;
        await _repository.UpdateChunkAsync(chunks[0]);

        var llm = new QueueLlmClient("คำแปลจริง");
        var pipeline = new TranslationPipeline(_repository, llm, settings);

        bool translated = await pipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        Assert.True(translated);
        Assert.Equal(1, llm.CallCount);
        Assert.Equal("คำแปลจริง", chapter.TranslatedText);
    }

    private sealed class HangingAfterChunkStream : Stream
    {
        private readonly byte[] _initial;
        private int _offset;

        public HangingAfterChunkStream(string initialText) => _initial = System.Text.Encoding.UTF8.GetBytes(initialText);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < _initial.Length)
            {
                int toCopy = Math.Min(buffer.Length, _initial.Length - _offset);
                _initial.AsMemory(_offset, toCopy).CopyTo(buffer);
                _offset += toCopy;
                return toCopy;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class DelegateHttpHandler : System.Net.Http.HttpMessageHandler
    {
        private readonly Func<System.Net.Http.HttpRequestMessage, Task<System.Net.Http.HttpResponseMessage>> _fn;
        public DelegateHttpHandler(Func<System.Net.Http.HttpRequestMessage, Task<System.Net.Http.HttpResponseMessage>> fn) => _fn = fn;
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            => _fn(request);
    }

    private sealed class EofTrackingStream : MemoryStream
    {
        private readonly Action _onEof;
        public EofTrackingStream(byte[] buffer, Action onEof) : base(buffer) => _onEof = onEof;

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = base.Read(buffer, offset, count);
            if (n == 0) _onEof();
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = await base.ReadAsync(buffer, cancellationToken);
            if (n == 0) _onEof();
            return n;
        }
    }

    private sealed class CancelOnSecondCallLlmClient : ILlmClient
    {
        private readonly string _firstReply;
        private readonly CancellationTokenSource _cts;
        private int _calls;

        public CancelOnSecondCallLlmClient(string firstReply, CancellationTokenSource cts)
        {
            _firstReply = firstReply;
            _cts = cts;
        }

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
            _calls++;
            if (_calls == 1)
            {
                await Task.CompletedTask;
                yield return _firstReply;
                yield break;
            }

            _cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            yield break;
        }

        public Task<List<ModelInfo>> GetModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<ModelInfo>());

        public Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((true, "OK"));
    }

    private sealed class QueueLlmClient : ILlmClient
    {
        private readonly Queue<string> _responses;
        public int CallCount { get; private set; }
        public List<string?> RecordedModelOverrides { get; } = new();
        public List<ReasoningEffortMode?> RecordedReasoningEfforts { get; } = new();
        public List<List<ChatMessage>> RecordedMessages { get; } = new();

        public QueueLlmClient(params string[] responses)
            => _responses = new Queue<string>(responses);

        public IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature,
            CancellationToken cancellationToken = default)
            => StreamChatAsync(messages, temperature, null, null, cancellationToken);

        public IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature,
            string? modelOverride,
            CancellationToken cancellationToken = default)
            => StreamChatAsync(messages, temperature, modelOverride, null, cancellationToken);

        public async IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature,
            string? modelOverride,
            ReasoningEffortMode? reasoningEffortOverride,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            CallCount++;
            RecordedModelOverrides.Add(modelOverride);
            RecordedReasoningEfforts.Add(reasoningEffortOverride);
            RecordedMessages.Add(new List<ChatMessage>(messages));
            await Task.CompletedTask;
            yield return _responses.Count > 0 ? _responses.Dequeue() : string.Empty;
        }

        public Task<List<ModelInfo>> GetModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<ModelInfo>());

        public Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((true, "OK"));
    }
}
