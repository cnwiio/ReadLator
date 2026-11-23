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
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;
using NovelTranslator.Core.Translation;
using Xunit;

namespace NovelTranslator.Tests;

/// <summary>
/// Reusable Before/After verification suite covering Audit Must-Fix #1-#12.
/// Keep assertions unchanged between v7.14 baseline and post-fix verification.
/// </summary>
public class AuditMustFixVerificationTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly NovelDatabase _database;
    private readonly NovelRepository _repository;

    public AuditMustFixVerificationTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"test_audit_mf_{Path.GetRandomFileName()}.db");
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
    public async Task MustFix01_StuckTranslatingChapter_RecoversStatusWhenStoryLoaded()
    {
        var story = new Story { Title = "Recovery Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var partialChapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "ตอนที่ 1",
            OriginalText = "Paragraph one.",
            TranslatedText = "แปลค้างไว้บางส่วน",
            Status = ChapterStatus.Translating
        };
        var emptyChapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 2,
            Title = "ตอนที่ 2",
            OriginalText = "Paragraph two.",
            TranslatedText = "",
            Status = ChapterStatus.Translating
        };
        partialChapter.Id = await _repository.InsertChapterAsync(partialChapter);
        emptyChapter.Id = await _repository.InsertChapterAsync(emptyChapter);

        var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true);
        vm.Stories.Add(story);
        vm.SelectedStory = story;
        for (int i = 0; i < 30 && vm.Chapters.Count < 2; i++) await Task.Delay(25);
        await Task.Delay(100);

        Assert.Equal(ChapterStatus.Edited, vm.Chapters[0].Status);
        Assert.Equal(ChapterStatus.NotTranslated, vm.Chapters[1].Status);

        var dbChapters = await _repository.GetChaptersByStoryAsync(story.Id);
        Assert.Equal(ChapterStatus.Edited, dbChapters[0].Status);
        Assert.Equal(ChapterStatus.NotTranslated, dbChapters[1].Status);
    }

    [Fact]
    public async Task MustFix02_DestructiveActionsAndStorySwitch_BlockedWhileTranslating()
    {
        var story1 = new Story { Title = "Story One" };
        var story2 = new Story { Title = "Story Two" };
        story1.Id = await _repository.InsertStoryAsync(story1);
        story2.Id = await _repository.InsertStoryAsync(story2);

        var ch1 = new Chapter
        {
            StoryId = story1.Id,
            Ordinal = 1,
            Title = "ตอนที่ 1",
            OriginalText = "Hello world.",
            Status = ChapterStatus.NotTranslated
        };
        ch1.Id = await _repository.InsertChapterAsync(ch1);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeLlm = new DelegateLlmClient(async (_, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return "สวัสดีชาวโลก";
        });

        var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = false }, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => fakeLlm,
            RequestConfirmDialog = _ => Task.FromResult(true),
            RequestOpenFilesDialog = _ => Task.FromResult<string[]?>(new[] { "nonexistent-backup.db" })
        };
        vm.Stories.Add(story1);
        vm.Stories.Add(story2);
        vm.SelectedStory = story1;
        for (int i = 0; i < 120 && vm.SelectedChapter == null; i++) await Task.Delay(25);

        var translateTask = vm.StartTranslationAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.IsTranslating);

        await vm.DeleteChapterAsync();
        await vm.DeleteStoryAsync();
        vm.SelectedStory = story2;

        Assert.Same(story1, vm.SelectedStory);
        Assert.Single(vm.Chapters);
        Assert.NotNull(await _repository.GetStoryByIdAsync(story1.Id));
        Assert.NotNull(await _repository.GetChapterByIdAsync(ch1.Id));

        release.TrySetResult();
        await translateTask;
    }

    [Fact]
    public async Task MustFix03_SaveCurrentChapterWhileTranslating_DoesNotOverwriteActiveTranslation()
    {
        var story = new Story { Title = "Save Guard Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var ch1 = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "ตอนที่ 1",
            OriginalText = "First chunk alpha.\n\nSecond chunk beta.",
            Status = ChapterStatus.NotTranslated
        };
        ch1.Id = await _repository.InsertChapterAsync(ch1);

        var chunk2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChunk2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int call = 0;

        var fakeLlm = new DelegateLlmClient(async (_, _, _) =>
        {
            call++;
            if (call == 1) return "ชิ้นหนึ่งสำเร็จ";
            chunk2Entered.TrySetResult();
            await releaseChunk2.Task;
            return "ชิ้นสองสำเร็จ";
        });

        var settings = new AppSettings
        {
            MaxChunkWords = 3,
            TranslationAppearance = TranslationAppearanceMode.PerChunk,
            EnableAutoGlossaryScan = false
        };
        var vm = new MainViewModel(settings, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => fakeLlm
        };
        vm.Stories.Add(story);
        vm.SelectedStory = story;
        for (int i = 0; i < 120 && (vm.SelectedChapter == null || string.IsNullOrEmpty(vm.OriginalText)); i++) await Task.Delay(25);

        var translateTask = vm.StartTranslationAsync();
        await chunk2Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 80; i++)
        {
            var checkChunk1 = await _repository.GetChapterByIdAsync(ch1.Id);
            if (checkChunk1?.TranslatedText == "ชิ้นหนึ่งสำเร็จ") break;
            await Task.Delay(25);
        }

        // Simulate stale UI editor content followed by Ctrl+S while chapter is actively translating
        vm.TranslatedText = "ข้อความค้างเก่าในหน้าจอ";
        await vm.SaveCurrentChapterAsync();

        var midDbChapter = await _repository.GetChapterByIdAsync(ch1.Id);
        Assert.Equal("ชิ้นหนึ่งสำเร็จ", midDbChapter!.TranslatedText);

        releaseChunk2.TrySetResult();
        await translateTask;
    }

    [Fact]
    public async Task MustFix04_ParallelChaptersAutoGlossary_DeduplicatesConcurrentSameTerms()
    {
        var story = new Story { Title = "Parallel Glossary Dedup Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "ตอนที่ 1", OriginalText = "Arthur went to Valoria.", Status = ChapterStatus.NotTranslated };
        var ch2 = new Chapter { StoryId = story.Id, Ordinal = 2, Title = "ตอนที่ 2", OriginalText = "Valoria welcomed Arthur.", Status = ChapterStatus.NotTranslated };
        ch1.Id = await _repository.InsertChapterAsync(ch1);
        ch2.Id = await _repository.InsertChapterAsync(ch2);

        int glossaryEnteredCount = 0;
        var bothGlossaryFetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var fakeLlm = new DelegateLlmClient(async (messages, _, _) =>
        {
            string prompt = string.Join("\n", messages.Select(m => m.Content));
            if (prompt.Contains("JSON Array"))
            {
                if (Interlocked.Increment(ref glossaryEnteredCount) >= 2)
                {
                    bothGlossaryFetched.TrySetResult();
                }
                await bothGlossaryFetched.Task.WaitAsync(TimeSpan.FromSeconds(5));
                return "[{\"source\":\"Valoria\",\"target\":\"วาโลเรีย\",\"category\":\"Location\",\"notes\":\"เมือง\"}]";
            }
            string userMsg = messages.Last().Content;
            int markerIdx = userMsg.LastIndexOf("### ข้อความที่ต้องแปล:", StringComparison.Ordinal);
            string target = markerIdx >= 0 ? userMsg.Substring(markerIdx) : userMsg;
            return target.Contains("Arthur went") ? "อาเธอร์ไปวาโลเรีย" : "วาโลเรียต้อนรับอาเธอร์";
        });

        var settings = new AppSettings { MaxParallelChapters = 2, EnableAutoGlossaryScan = true };
        var vm = new MainViewModel(settings, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => fakeLlm
        };
        vm.Stories.Add(story);
        vm.SelectedStory = story;
        for (int i = 0; i < 120 && (vm.SelectedChapter == null || vm.FilteredChapters.Count < 2); i++) await Task.Delay(25);

        vm.Chapters[0].IsSelected = true;
        vm.Chapters[1].IsSelected = true;
        vm.NotifyChapterSelectionChanged();

        await vm.StartTranslationAsync();

        var entries = await _repository.GetGlossaryByStoryAsync(story.Id);
        Assert.Single(entries, e => e.SourceTerm.Equals("Valoria", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task MustFix05_ManualScanAndStopTranslation_CancelBackgroundAutoGlossary()
    {
        var story = new Story { Title = "Background Glossary Cancel Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "ตอนที่ 1", OriginalText = "Elena entered Solaris.", Status = ChapterStatus.NotTranslated };
        ch1.Id = await _repository.InsertChapterAsync(ch1);

        var bgGlossaryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken bgGlossaryToken = default;
        int glossaryCall = 0;

        var fakeLlm = new DelegateLlmClient(async (messages, _, ct) =>
        {
            string prompt = string.Join("\n", messages.Select(m => m.Content));
            if (prompt.Contains("JSON Array"))
            {
                int gCall = Interlocked.Increment(ref glossaryCall);
                if (gCall == 1)
                {
                    bgGlossaryToken = ct;
                    bgGlossaryEntered.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
                return "[]";
            }
            return "เอเลน่าเข้าสู่โซลาริส";
        });

        var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = true }, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => fakeLlm
        };
        vm.Stories.Add(story);
        vm.SelectedStory = story;
        for (int i = 0; i < 120 && vm.SelectedChapter == null; i++) await Task.Delay(25);

        await vm.StartTranslationAsync();
        await bgGlossaryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        vm.StopTranslation();
        Assert.True(bgGlossaryToken.IsCancellationRequested);

        if (vm.LastBackgroundGlossaryTask != null)
        {
            try { await vm.LastBackgroundGlossaryTask; } catch { }
        }

        // Now repeat and verify manual ScanNewTermsAsync cancels any running background glossary scan
        glossaryCall = 0;
        bgGlossaryToken = default;
        var bgEntered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manualRan = false;
        var fakeLlm2 = new DelegateLlmClient(async (messages, _, ct) =>
        {
            string prompt = string.Join("\n", messages.Select(m => m.Content));
            if (prompt.Contains("JSON Array"))
            {
                int gCall = Interlocked.Increment(ref glossaryCall);
                if (gCall == 1)
                {
                    bgGlossaryToken = ct;
                    bgEntered2.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    return "[]";
                }
                manualRan = true;
                return "[]";
            }
            return "เอเลน่าเข้าสู่โซลาริส";
        });

        vm.LlmClientFactory = _ => fakeLlm2;
        await vm.RetranslateAllAsync();
        await bgEntered2.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await vm.ScanNewTermsAsync();
        Assert.True(bgGlossaryToken.IsCancellationRequested);
        Assert.True(manualRan);
    }

    [Fact]
    public async Task MustFix06_ReloadSettingsMidTranslation_DoesNotMutateInFlightRunSettings()
    {
        var story = new Story { Title = "Snapshot Settings Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var ch1 = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "ตอนที่ 1",
            OriginalText = "First chunk alpha.\n\nSecond chunk beta.",
            Status = ChapterStatus.NotTranslated
        };
        ch1.Id = await _repository.InsertChapterAsync(ch1);

        var chunk1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChunk1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedTemperatures = new List<float>();
        var observedClientModels = new List<string>();

        var settings = new AppSettings
        {
            ModelName = "initial-model",
            Temperature = 0.25f,
            MaxChunkWords = 3,
            EnableAutoGlossaryScan = false
        };

        var vm = new MainViewModel(settings, _database, deferInitialLoad: true);
        vm.LlmClientFactory = runSettings => new DelegateLlmClient(async (_, temp, _) =>
        {
            lock (observedTemperatures)
            {
                observedTemperatures.Add(temp);
                observedClientModels.Add(runSettings.ModelName);
            }
            if (observedTemperatures.Count == 1)
            {
                chunk1Entered.TrySetResult();
                await releaseChunk1.Task;
                return "ชิ้นหนึ่ง";
            }
            return "ชิ้นสอง";
        });

        vm.Stories.Add(story);
        vm.SelectedStory = story;
        for (int i = 0; i < 120 && vm.SelectedChapter == null; i++) await Task.Delay(25);

        var translateTask = vm.StartTranslationAsync();
        await chunk1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Mutate MainViewModel's settings mid-translation (simulating Settings save + ReloadSettings)
        vm.Settings.ModelName = "mutated-model";
        vm.Settings.Temperature = 0.95f;
        releaseChunk1.TrySetResult();
        await translateTask;

        Assert.Equal(2, observedTemperatures.Count);
        Assert.All(observedTemperatures, t => Assert.Equal(0.25f, t));
        Assert.All(observedClientModels, m => Assert.Equal("initial-model", m));
    }

    [Fact]
    public async Task MustFix07_MidStreamZeroTokenDrop_RetriesTransientNetworkError()
    {
        int calls = 0;
        var delays = new List<TimeSpan>();

        var handler = new DelegateHttpHandler(_ =>
        {
            calls++;
            if (calls == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new FailingStream(new IOException("Connection reset by peer")))
                });
            }

            string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"กู้คืนสำเร็จ\"}}]}\n\ndata: [DONE]\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            });
        });

        using var httpClient = new HttpClient(handler);
        var client = new LlmClient(new AppSettings { BaseUrl = "http://localhost:11434/v1", ModelName = "test-model" }, httpClient)
        {
            DelayAsync = (d, _) => { delays.Add(d); return Task.CompletedTask; }
        };

        var sb = new StringBuilder();
        await foreach (var delta in client.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.3f))
        {
            sb.Append(delta);
        }

        Assert.Equal("กู้คืนสำเร็จ", sb.ToString());
        Assert.Equal(2, calls);
        Assert.Single(delays);
    }

    [Fact]
    public async Task MustFix08_FinishReasonLength_AutoSplitsChunkAndCompletesChapter()
    {
        var story = new Story { Title = "Auto Split Length Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "First half sentence.\n\nSecond half sentence."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var handler = new DelegateHttpHandler(async req =>
        {
            string body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var msgs = doc.RootElement.GetProperty("messages");
            string userContent = msgs[msgs.GetArrayLength() - 1].GetProperty("content").GetString() ?? string.Empty;
            const string marker = "### ข้อความที่ต้องแปล:";
            int idx = userContent.LastIndexOf(marker, StringComparison.Ordinal);
            string targetText = idx >= 0 ? userContent.Substring(idx + marker.Length) : userContent;

            string sse;
            if (targetText.Contains("First half sentence.") && targetText.Contains("Second half sentence."))
            {
                sse = "data: {\"choices\":[{\"delta\":{\"content\":\"ส่วนแรกครึ่งเดียว\"}}]}\n\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"length\"}]}\n\ndata: [DONE]\n\n";
            }
            else if (targetText.Contains("First half sentence."))
            {
                sse = "data: {\"choices\":[{\"delta\":{\"content\":\"ประโยคครึ่งแรก\"}}]}\n\ndata: [DONE]\n\n";
            }
            else
            {
                sse = "data: {\"choices\":[{\"delta\":{\"content\":\"ประโยคครึ่งหลัง\"}}]}\n\ndata: [DONE]\n\n";
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        var settings = new AppSettings { BaseUrl = "http://localhost:11434/v1", ModelName = "test-model", MaxChunkWords = 100 };
        using var httpClient = new HttpClient(handler);
        var llmClient = new LlmClient(settings, httpClient);
        var pipeline = new TranslationPipeline(_repository, llmClient, settings);

        bool result = await pipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        Assert.True(result);
        Assert.Equal(ChapterStatus.Translated, chapter.Status);
        Assert.Equal("ประโยคครึ่งแรก\n\nประโยคครึ่งหลัง", chapter.TranslatedText);
    }

    [Fact]
    public async Task MustFix09_NonStreamingJsonResponse_ParsesMessageContent()
    {
        string jsonBody = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"คำแปลแบบไม่สตรีม\"},\"finish_reason\":\"stop\"}]}";
        var handler = new DelegateHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        }));

        using var httpClient = new HttpClient(handler);
        var client = new LlmClient(new AppSettings { BaseUrl = "http://localhost:11434/v1", ModelName = "test-model" }, httpClient);

        var sb = new StringBuilder();
        await foreach (var delta in client.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.3f))
        {
            sb.Append(delta);
        }

        Assert.Equal("คำแปลแบบไม่สตรีม", sb.ToString());
    }

    [Fact]
    public async Task MustFix10_ReasoningModelCompat_HandlesReasoningContentAnd400Fallback()
    {
        // Part A: SSE emits delta.reasoning_content followed by delta.content
        string reasoningSse =
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"Thinking step 1... \"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"reasoning\":\"Thinking step 2... \"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"คำตอบสุดท้าย\"}}]}\n\n" +
            "data: [DONE]\n\n";

        var reasoningHandler = new DelegateHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(reasoningSse, Encoding.UTF8, "text/event-stream")
        }));

        using var httpClientA = new HttpClient(reasoningHandler);
        var clientA = new LlmClient(new AppSettings { BaseUrl = "http://localhost:11434/v1", ModelName = "deepseek-r1" }, httpClientA);

        var sbA = new StringBuilder();
        await foreach (var delta in clientA.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.3f))
        {
            sbA.Append(delta);
        }
        Assert.Equal("คำตอบสุดท้าย", sbA.ToString());

        // Part B: 400 rejecting max_tokens and temperature -> auto-retries with max_completion_tokens and no temperature
        var capturedBodies = new List<string>();
        var compatHandler = new DelegateHttpHandler(async req =>
        {
            string body = await req.Content!.ReadAsStringAsync();
            capturedBodies.Add(body);

            if (capturedBodies.Count == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead.\"}}", Encoding.UTF8, "application/json")
                };
            }
            if (capturedBodies.Count == 2)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"Unsupported value: 'temperature' does not support 0.3 with this model. Only the default (1) value is supported.\"}}", Encoding.UTF8, "application/json")
                };
            }

            string okSse = "data: {\"choices\":[{\"delta\":{\"content\":\"สำเร็จ\"}}]}\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(okSse, Encoding.UTF8, "text/event-stream")
            };
        });

        using var httpClientB = new HttpClient(compatHandler);
        var clientB = new LlmClient(new AppSettings { BaseUrl = "https://api.openai.com/v1", ModelName = "o3-mini", MaxTokens = 2000 }, httpClientB);

        var sbB = new StringBuilder();
        await foreach (var delta in clientB.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.3f))
        {
            sbB.Append(delta);
        }

        Assert.Equal("สำเร็จ", sbB.ToString());
        Assert.Equal(3, capturedBodies.Count);
        Assert.Contains("\"max_completion_tokens\":2000", capturedBodies[2]);
        Assert.DoesNotContain("\"max_tokens\"", capturedBodies[2]);
        Assert.DoesNotContain("\"temperature\"", capturedBodies[2]);
    }

    [Fact]
    public void MustFix11_BuildEndpointUrl_SupportsVersionedPathsAndPastedFullEndpoints()
    {
        var gemini = new LlmClient(new AppSettings { BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai" });
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/openai/chat/completions", gemini.BuildEndpointUrl("/chat/completions"));
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/openai/models", gemini.BuildEndpointUrl("/models"));

        var zhipu = new LlmClient(new AppSettings { BaseUrl = "https://open.bigmodel.cn/api/paas/v4" });
        Assert.Equal("https://open.bigmodel.cn/api/paas/v4/chat/completions", zhipu.BuildEndpointUrl("/chat/completions"));

        var pasted = new LlmClient(new AppSettings { BaseUrl = "https://api.example.com/v1/chat/completions" });
        Assert.Equal("https://api.example.com/v1/chat/completions", pasted.BuildEndpointUrl("/chat/completions"));
        Assert.Equal("https://api.example.com/v1/models", pasted.BuildEndpointUrl("/models"));

        var ollama = new LlmClient(new AppSettings { BaseUrl = "http://localhost:11434" });
        Assert.Equal("http://localhost:11434/v1/chat/completions", ollama.BuildEndpointUrl("/chat/completions"));
    }

    [Fact]
    public async Task MustFix12_SearchReplace_SyncsChapterChunksSoResplitDoesNotRevert()
    {
        var story = new Story { Title = "Search Replace Sync Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "First chunk alpha.\n\nSecond chunk beta."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var settings = new AppSettings { MaxChunkWords = 3 };
        var pipeline1 = new TranslationPipeline(_repository, new DelegateLlmClient((_, _, _) =>
            Task.FromResult("อาเธอร์มาถึง")), settings);
        await pipeline1.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        var srVm = new SearchReplaceViewModel(_repository, story, chapter)
        {
            ScopeIndex = 1,
            SearchText = "อาเธอร์",
            ReplaceText = "อาร์เธอร์"
        };
        await srVm.ApplyReplaceAsync();

        // Reload chapter and edit chunk 2 source text, then resume translation (triggers SaveChunksAsync resplit)
        var reloaded = (await _repository.GetChapterByIdAsync(chapter.Id))!;
        Assert.Contains("อาร์เธอร์มาถึง", reloaded.TranslatedText);

        reloaded.OriginalText = "First chunk alpha.\n\nSecond chunk edited.";
        var pipeline2 = new TranslationPipeline(_repository, new DelegateLlmClient((_, _, _) =>
            Task.FromResult("ส่วนสองใหม่")), settings);
        await pipeline2.TranslateChapterAsync(story, reloaded, new Progress<TranslationProgressInfo>());

        Assert.Equal("อาร์เธอร์มาถึง\n\nส่วนสองใหม่", reloaded.TranslatedText);
        Assert.DoesNotContain("อาเธอร์มาถึง", reloaded.TranslatedText);
    }

    private sealed class DelegateHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _fn;
        public DelegateHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _fn(request);
    }

    private sealed class FailingStream : Stream
    {
        private readonly Exception _ex;
        public FailingStream(Exception ex) => _ex = ex;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw _ex;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw _ex;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
