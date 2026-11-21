using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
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

public class TtftAndReasoningTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly NovelDatabase _database;
    private readonly NovelRepository _repository;

    public TtftAndReasoningTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"nt_ttft_{Guid.NewGuid():N}.db");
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
    public void BuildRequestPayload_ReasoningEffortModes_SerializeExpectedFieldsPerBackend()
    {
        var msg = new[] { new ChatMessage("user", "Translate") };

        // Default Off on LmStudio -> reasoning_effort="none", no "think"
        var lmOff = new LlmClient(new AppSettings { Backend = BackendType.LmStudio });
        var lmOffPayload = lmOff.BuildRequestPayload("gemma-4", msg, 0.3f);
        Assert.Equal("none", lmOffPayload["reasoning_effort"]);
        Assert.False(lmOffPayload.ContainsKey("think"));

        // Off on Ollama -> reasoning_effort="none" AND think=false
        var ollamaOff = new LlmClient(new AppSettings { Backend = BackendType.Ollama });
        var ollamaOffPayload = ollamaOff.BuildRequestPayload("qwen3", msg, 0.3f);
        Assert.Equal("none", ollamaOffPayload["reasoning_effort"]);
        Assert.Equal(false, ollamaOffPayload["think"]);

        // Auto -> omits both keys
        var autoPayload = lmOff.BuildRequestPayload("gemma-4", msg, 0.3f, ReasoningEffortMode.Auto);
        Assert.False(autoPayload.ContainsKey("reasoning_effort"));
        Assert.False(autoPayload.ContainsKey("think"));

        // Low / Medium overrides
        var lowPayload = ollamaOff.BuildRequestPayload("qwen3", msg, 0.3f, ReasoningEffortMode.Low);
        Assert.Equal("low", lowPayload["reasoning_effort"]);
        Assert.False(lowPayload.ContainsKey("think"));

        var medPayload = ollamaOff.BuildRequestPayload("qwen3", msg, 0.3f, ReasoningEffortMode.Medium);
        Assert.Equal("medium", medPayload["reasoning_effort"]);
        Assert.False(medPayload.ContainsKey("think"));
    }

    [Fact]
    public async Task StreamChatAsync_WhenServerRejectsReasoningEffortWith400_StripsAndRetriesCleanly()
    {
        var capturedBodies = new List<string>();
        int callCount = 0;

        var handler = new DelegateHttpHandler(async request =>
        {
            callCount++;
            string body = request.Content != null ? await request.Content.ReadAsStringAsync() : string.Empty;
            capturedBodies.Add(body);

            if (callCount == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        "{\"error\":{\"message\":\"Extra inputs are not permitted: reasoning_effort, think\"}}",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"สำเร็จ\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        using var http = new HttpClient(handler);
        var settings = new AppSettings
        {
            Backend = BackendType.Ollama,
            BaseUrl = "http://mock-reasoning-400.local/v1",
            ModelName = "test-model",
            ReasoningEffort = ReasoningEffortMode.Off
        };
        var client = new LlmClient(settings, http);

        var sb = new StringBuilder();
        await foreach (var delta in client.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.3f))
        {
            sb.Append(delta);
        }

        Assert.Equal("สำเร็จ", sb.ToString());
        Assert.Equal(2, callCount);

        using var doc1 = JsonDocument.Parse(capturedBodies[0]);
        Assert.True(doc1.RootElement.TryGetProperty("reasoning_effort", out _));
        Assert.True(doc1.RootElement.TryGetProperty("think", out _));

        using var doc2 = JsonDocument.Parse(capturedBodies[1]);
        Assert.False(doc2.RootElement.TryGetProperty("reasoning_effort", out _));
        Assert.False(doc2.RootElement.TryGetProperty("think", out _));
    }

    [Fact]
    public async Task TranslationPipeline_DuringReasoningStream_ReportsThinkingStatusBeforeContent()
    {
        var sseBuilder = new StringBuilder();
        sseBuilder.Append("data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"คิดขั้นที่ 1\"}}]}\n\n");
        sseBuilder.Append("data: {\"choices\":[{\"delta\":{\"reasoning\":\"คิดขั้นที่ 2\"}}]}\n\n");
        sseBuilder.Append("data: {\"choices\":[{\"delta\":{\"content\":\"คำแปลภาษาไทย\"},\"finish_reason\":\"stop\"}]}\n\n");
        sseBuilder.Append("data: [DONE]\n\n");

        var handler = new DelegateHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sseBuilder.ToString(), Encoding.UTF8, "text/event-stream")
        }));

        using var http = new HttpClient(handler);
        var settings = new AppSettings
        {
            Backend = BackendType.LmStudio,
            BaseUrl = "http://mock-thinking-stream.local/v1",
            ModelName = "gemma-4",
            ReasoningEffort = ReasoningEffortMode.Auto,
            MaxChunkWords = 500
        };
        var client = new LlmClient(settings, http);

        int callbackCount = 0;
        client.OnReasoningProgress = count => callbackCount = count;

        var story = new Story { Title = "Thinking Status Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "The hero stepped into the mist."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var pipeline = new TranslationPipeline(_repository, client, settings);
        var statuses = new List<string>();
        var progress = new SyncProgress(info =>
        {
            if (!string.IsNullOrEmpty(info.StatusMessage))
            {
                statuses.Add(info.StatusMessage);
            }
        });

        await pipeline.TranslateChapterAsync(story, chapter, progress);

        Assert.Equal("คำแปลภาษาไทย", chapter.TranslatedText);
        Assert.Equal(2, callbackCount);
        Assert.Contains(statuses, s => s.Contains("AI กำลังคิดวิเคราะห์", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TranslationPipeline_UsesSeparateReasoningEffortForTranslateAndPolishPasses()
    {
        var recordedReasoningEfforts = new List<string?>();
        int callIndex = 0;

        var handler = new DelegateHttpHandler(async request =>
        {
            callIndex++;
            string body = request.Content != null ? await request.Content.ReadAsStringAsync() : string.Empty;
            using var doc = JsonDocument.Parse(body);
            string? effort = doc.RootElement.TryGetProperty("reasoning_effort", out var p)
                ? p.GetString()
                : null;
            recordedReasoningEfforts.Add(effort);

            string reply = callIndex == 1 ? "ร่างคำแปล" : "คำแปลเกลาแล้ว";
            string sse = $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{reply}\"}},\"finish_reason\":\"stop\"}}]}}\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        using var http = new HttpClient(handler);
        var settings = new AppSettings
        {
            Backend = BackendType.LmStudio,
            BaseUrl = "http://mock-split-effort.local/v1",
            ModelName = "gemma-4",
            EnablePolishMode = true,
            ReasoningEffort = ReasoningEffortMode.Off,
            PolishReasoningEffort = ReasoningEffortMode.Medium,
            MaxChunkWords = 500
        };
        var client = new LlmClient(settings, http);
        var pipeline = new TranslationPipeline(_repository, client, settings);

        var story = new Story { Title = "Split Effort Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "One short line."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        await pipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());
        Assert.Equal("คำแปลเกลาแล้ว", chapter.TranslatedText);
        Assert.Equal(new string?[] { "none", "medium" }, recordedReasoningEfforts);

        recordedReasoningEfforts.Clear();
        callIndex = 0;
        string paraResult = await pipeline.RetranslateParagraphAsync(story, "One short line.", null);
        Assert.Equal("คำแปลเกลาแล้ว", paraResult);
        Assert.Equal(new string?[] { "none", "medium" }, recordedReasoningEfforts);
    }

    [Fact]
    public void SettingsViewModel_ReasoningEffortProperties_LoadApplyAndReset()
    {
        var settings = new AppSettings
        {
            ReasoningEffort = ReasoningEffortMode.Low,
            PolishReasoningEffort = ReasoningEffortMode.Medium
        };

        var vm = new SettingsViewModel(settings);
        Assert.Equal((int)ReasoningEffortMode.Low, vm.ReasoningEffortIndex);
        Assert.Equal((int)ReasoningEffortMode.Medium, vm.PolishReasoningEffortIndex);

        vm.ReasoningEffortIndex = (int)ReasoningEffortMode.Auto;
        vm.PolishReasoningEffortIndex = (int)ReasoningEffortMode.Off;
        vm.ApplyToSettings();

        Assert.Equal(ReasoningEffortMode.Auto, settings.ReasoningEffort);
        Assert.Equal(ReasoningEffortMode.Off, settings.PolishReasoningEffort);

        vm.ResetAiParametersCommand.Execute(null);
        Assert.Equal((int)ReasoningEffortMode.Off, vm.ReasoningEffortIndex);
        Assert.Equal((int)ReasoningEffortMode.Auto, vm.PolishReasoningEffortIndex);
    }

    private sealed class SyncProgress : IProgress<TranslationProgressInfo>
    {
        private readonly Action<TranslationProgressInfo> _handler;
        public SyncProgress(Action<TranslationProgressInfo> handler) => _handler = handler;
        public void Report(TranslationProgressInfo value) => _handler(value);
    }

    private sealed class DelegateHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _fn;
        public DelegateHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _fn(request);
    }
}
