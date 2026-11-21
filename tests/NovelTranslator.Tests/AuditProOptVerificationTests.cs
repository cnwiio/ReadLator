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

public class AuditProOptVerificationTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly NovelDatabase _database;
    private readonly NovelRepository _repository;

    public AuditProOptVerificationTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"test_audit_pro_{Path.GetRandomFileName()}.db");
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
    public async Task ProOpt22_LocalTwoPassPolish_BatchesDraftsBeforePolishToMinimizeModelSwaps()
    {
        var story = new Story { Title = "Two Pass Local Polish" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chLocal = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch Local",
            OriginalText = "First chunk alpha.\n\nSecond chunk beta."
        };
        chLocal.Id = await _repository.InsertChapterAsync(chLocal);

        var localSettings = new AppSettings
        {
            Backend = BackendType.Ollama,
            ModelName = "draft-llm",
            PolishModelName = "polish-llm",
            EnablePolishMode = true,
            MaxChunkWords = 3
        };

        var localClient = new RecordingQueueLlmClient(
            "ร่างหนึ่ง",
            "ร่างสอง",
            "เกลาหนึ่ง",
            "เกลาสอง");
        var localPipeline = new TranslationPipeline(_repository, localClient, localSettings);

        await localPipeline.TranslateChapterAsync(story, chLocal, new Progress<TranslationProgressInfo>());

        Assert.Equal("เกลาหนึ่ง\n\nเกลาสอง", chLocal.TranslatedText);
        Assert.Equal(ChapterStatus.Translated, chLocal.Status);
        Assert.Equal(new string?[] { null, null, "polish-llm", "polish-llm" }, localClient.RecordedModelOverrides);

        // Cloud Custom backend & single-model Polish also use unified Two-Pass Polish (>= 2 chunks)
        // so the user gets a fast full-chapter draft first before deep-thinking polish runs.
        var chCloud = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 2,
            Title = "Ch Cloud",
            OriginalText = "Third chunk gamma.\n\nFourth chunk delta."
        };
        chCloud.Id = await _repository.InsertChapterAsync(chCloud);

        var cloudSettings = new AppSettings
        {
            Backend = BackendType.Custom,
            ModelName = "draft-llm",
            PolishModelName = "polish-llm",
            EnablePolishMode = true,
            MaxChunkWords = 3
        };
        var cloudClient = new RecordingQueueLlmClient(
            "ร่างสาม",
            "ร่างสี่",
            "เกลาสาม",
            "เกลาสี");
        var cloudPipeline = new TranslationPipeline(_repository, cloudClient, cloudSettings);

        await cloudPipeline.TranslateChapterAsync(story, chCloud, new Progress<TranslationProgressInfo>());
        Assert.Equal("เกลาสาม\n\nเกลาสี", chCloud.TranslatedText);
        Assert.Equal(new string?[] { null, null, "polish-llm", "polish-llm" }, cloudClient.RecordedModelOverrides);

        var chSingleModel = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 3,
            Title = "Ch SameModel",
            OriginalText = "Fifth chunk epsilon.\n\nSixth chunk zeta."
        };
        chSingleModel.Id = await _repository.InsertChapterAsync(chSingleModel);

        var sameModelSettings = new AppSettings
        {
            Backend = BackendType.LmStudio,
            ModelName = "google/gemma-4-e4b",
            PolishModelName = "",
            EnablePolishMode = true,
            MaxChunkWords = 3
        };
        var sameModelClient = new RecordingQueueLlmClient(
            "ร่างห้า",
            "ร่างหก",
            "เกลาห้า",
            "เกลาหก");
        var sameModelPipeline = new TranslationPipeline(_repository, sameModelClient, sameModelSettings);

        await sameModelPipeline.TranslateChapterAsync(story, chSingleModel, new Progress<TranslationProgressInfo>());
        Assert.Equal("เกลาห้า\n\nเกลาหก", chSingleModel.TranslatedText);
        Assert.Equal(new string?[] { null, null, null, null }, sameModelClient.RecordedModelOverrides);
    }

    [Fact]
    public async Task ProOpt23_RateLimit429_AppliesJitterAndSharesCooldownAcrossWorkers()
    {
        string baseUrl = "http://proopt23-ratelimit.local/v1";
        var worker1Delays = new List<TimeSpan>();
        var worker2Delays = new List<TimeSpan>();
        int call1 = 0;

        var handler1 = new DelegateHttpHandler(_ =>
        {
            call1++;
            if (call1 == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
                return Task.FromResult(r);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"สำเร็จ\"}}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            });
        });

        var client1 = new LlmClient(
            new AppSettings { BaseUrl = baseUrl, ModelName = "m1" },
            new HttpClient(handler1))
        {
            DelayAsync = (d, _) => { worker1Delays.Add(d); return Task.CompletedTask; }
        };

        // Worker 2 hits same host while cooldown is active (before Worker 1 retries and clears on 200 OK)
        var handler2 = new DelegateHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"งานสอง\"}}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
        }));
        var client2 = new LlmClient(
            new AppSettings { BaseUrl = baseUrl, ModelName = "m1" },
            new HttpClient(handler2))
        {
            DelayAsync = (d, _) => { worker2Delays.Add(d); return Task.CompletedTask; }
        };

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatedHandler1 = new DelegateHttpHandler(async _ =>
        {
            call1++;
            if (call1 == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
                return r;
            }
            await gate.Task;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"สำเร็จ\"}}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        });

        call1 = 0;
        bool worker1InDelay = false;
        var enteredDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client1Held = new LlmClient(
            new AppSettings { BaseUrl = baseUrl, ModelName = "m1" },
            new HttpClient(gatedHandler1))
        {
            DelayAsync = (d, _) =>
            {
                worker1Delays.Add(d);
                worker1InDelay = true;
                enteredDelay.TrySetResult();
                return Task.CompletedTask;
            }
        };

        var task1 = Task.Run(async () =>
        {
            var sb = new StringBuilder();
            await foreach (var c in client1Held.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.3f))
            {
                sb.Append(c);
            }
            return sb.ToString();
        });

        await enteredDelay.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(worker1InDelay);

        var w2 = new StringBuilder();
        await foreach (var c in client2.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.3f))
        {
            w2.Append(c);
        }

        gate.TrySetResult();
        string w1Result = await task1;

        Assert.Equal("สำเร็จ", w1Result);
        Assert.Equal("งานสอง", w2.ToString());
        Assert.Single(worker1Delays);
        Assert.InRange(worker1Delays[0].TotalSeconds, 3.99, 6.01); // 5s +/- 20% jitter
        Assert.Single(worker2Delays);
        Assert.True(worker2Delays[0] > TimeSpan.Zero);
    }

    [Fact]
    public async Task ProOpt24_TestConnectionAsync_FetchesModelsEndpointOnlyOnce()
    {
        int modelsHits = 0;
        var handler = new DelegateHttpHandler(_ =>
        {
            modelsHits++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[{\"id\":\"gemma-3\"},{\"id\":\"qwen-2.5\"}]}", Encoding.UTF8, "application/json")
            });
        });

        using var http = new HttpClient(handler);
        var settingsVm = new SettingsViewModel(new AppSettings
        {
            Backend = BackendType.LmStudio,
            BaseUrl = "http://localhost:1234/v1"
        })
        {
            LlmClientFactory = draft => new LlmClient(draft, http)
        };

        await settingsVm.TestConnectionAsync();

        Assert.Equal(1, modelsHits);
        Assert.Contains("2", settingsVm.ConnectionStatus);
        Assert.Contains("gemma-3", settingsVm.AvailableModels);
        Assert.Contains("qwen-2.5", settingsVm.AvailableModels);
    }

    [Fact]
    public async Task ProOpt25_MultiLangPov127001HintAndPayloadErrorTruncation()
    {
        // 1. Chinese & Japanese 1st / 3rd person POV outside dialogue quotes
        string cnFirst = "我站在悬崖边上，望着我的长剑，心中的怒火令我无法平静。他冷笑道：“你太弱了。”";
        Assert.Contains("บุรุษที่ 1", PromptBuilder.DetectPovHint(cnFirst));

        string jpThird = "彼は静かに剣を抜き、彼女は窓の外を見つめていた。彼の瞳が鋭く光り、彼女は微笑んだ。";
        Assert.Contains("บุรุษที่ 3", PromptBuilder.DetectPovHint(jpThird));

        // 2. Friendly 127.0.0.1 error hints for Ollama and LM Studio
        var refusedHandler = new DelegateHttpHandler(_ => throw new HttpRequestException(
            "Connection refused",
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused)));

        var ollamaClient = new LlmClient(new AppSettings { Backend = BackendType.Ollama, BaseUrl = "http://127.0.0.1:11434/v1" }, new HttpClient(refusedHandler));
        var ollamaEx = await Assert.ThrowsAsync<Exception>(() => ollamaClient.GetModelsAsync());
        Assert.Contains("Ollama", ollamaEx.Message);
        Assert.Contains("127.0.0.1:11434", ollamaEx.Message);

        var lmClient = new LlmClient(new AppSettings { Backend = BackendType.LmStudio, BaseUrl = "http://127.0.0.1:1234/v1" }, new HttpClient(refusedHandler));
        var lmEx = await Assert.ThrowsAsync<Exception>(() => lmClient.GetModelsAsync());
        Assert.Contains("LM Studio", lmEx.Message);
        Assert.Contains("127.0.0.1:1234", lmEx.Message);

        // 3. Large error payload is truncated clearly instead of dumping full prompt body
        var errHandler = new DelegateHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("bad request", Encoding.UTF8, "text/plain")
        }));
        var bigClient = new LlmClient(new AppSettings { BaseUrl = "https://api.example.com/v1", ModelName = "m1" }, new HttpClient(errHandler));
        string bigPrompt = new string('X', 5000);
        var apiEx = await Assert.ThrowsAsync<Exception>(async () =>
        {
            await foreach (var _ in bigClient.StreamChatAsync(new[] { new ChatMessage("user", bigPrompt) }, 0.3f)) { }
        });

        Assert.Contains("... [truncated, total ", apiEx.Message);
        Assert.True(apiEx.Message.Length < 3500, $"Expected truncated error message < 3500 chars, actual {apiEx.Message.Length}");
    }

    [Fact]
    public void ProOpt26_DpapiApiKeyEncryptionAndOllamaKeepAlive()
    {
        // 1. Ollama keep_alive emitted for Ollama backend only
        var ollama = new LlmClient(new AppSettings { Backend = BackendType.Ollama, OllamaKeepAlive = "15m" });
        var ollamaPayload = ollama.BuildRequestPayload("qwen3", new[] { new ChatMessage("user", "hi") }, 0.3f);
        Assert.True(ollamaPayload.ContainsKey("keep_alive"));
        Assert.Equal("15m", ollamaPayload["keep_alive"]);

        var custom = new LlmClient(new AppSettings { Backend = BackendType.Custom, OllamaKeepAlive = "15m" });
        var customPayload = custom.BuildRequestPayload("gpt-4o", new[] { new ChatMessage("user", "hi") }, 0.3f);
        Assert.False(customPayload.ContainsKey("keep_alive"));

        // 2. Windows DPAPI encryption + legacy plaintext migration
        string dir = Path.Combine(Path.GetTempPath(), $"nt_dpapi_{Path.GetRandomFileName()}");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");

        try
        {
            var settings = new AppSettings { ApiKey = "sk-secret-value-98765", OllamaKeepAlive = "20m" };
            settings.Save(path);

            Assert.Equal("sk-secret-value-98765", settings.ApiKey);
            string savedJson = File.ReadAllText(path);
            if (OperatingSystem.IsWindows())
            {
                Assert.Contains("\"dpapi:", savedJson);
                Assert.DoesNotContain("sk-secret-value-98765", savedJson);
            }

            var loaded = AppSettings.Load(path);
            Assert.Equal("sk-secret-value-98765", loaded.ApiKey);
            Assert.Equal("20m", loaded.OllamaKeepAlive);

            // Legacy plaintext settings.json migrates cleanly on load
            File.WriteAllText(path, "{\"ApiKey\":\"sk-legacy-plain-123\"}");
            var legacyLoaded = AppSettings.Load(path);
            Assert.Equal("sk-legacy-plain-123", legacyLoaded.ApiKey);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class DelegateHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _fn;
        public DelegateHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _fn(request);
    }

    private sealed class RecordingQueueLlmClient : ILlmClient
    {
        private readonly Queue<string> _replies;
        public List<string?> RecordedModelOverrides { get; } = new();

        public RecordingQueueLlmClient(params string[] replies) => _replies = new Queue<string>(replies);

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
            await Task.Yield();
            RecordedModelOverrides.Add(modelOverride);
            yield return _replies.Dequeue();
        }

        public Task<List<ModelInfo>> GetModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<ModelInfo>());

        public Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((true, "OK"));
    }
}
