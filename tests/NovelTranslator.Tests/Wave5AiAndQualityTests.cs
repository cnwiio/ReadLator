using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Glossary;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;
using NovelTranslator.Core.Translation;
using Xunit;

namespace NovelTranslator.Tests;

/// <summary>
/// Reusable Before/After verification suite covering Wave 5 AI Speed &amp; Translation Quality
/// (#17-#35, #75-#88, #125-#129).
/// Uses reflection for newly added Wave 5 types/overloads so it compiles cleanly on v7.22 Before baseline.
/// </summary>
[Trait("Category", "Wave5")]
public class Wave5AiAndQualityTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly NovelDatabase _database;
    private readonly NovelRepository _repository;

    public Wave5AiAndQualityTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"test_wave5_{Path.GetRandomFileName()}.db");
        _database = new NovelDatabase(_tempDbPath);
        _database.Initialize();
        _repository = new NovelRepository(_database);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var path in new[] { _tempDbPath, _tempDbPath + "-wal", _tempDbPath + "-shm", _tempDbPath + ".pre-restore.bak" })
        {
            if (File.Exists(path))
            {
                try { File.Delete(path); } catch { }
            }
        }
    }

    [Fact]
    public async Task Wave5_01_LlmClient_Handles422CachesCapabilitiesAndSetsIdentityEncoding()
    {
        // #18, #29, #125, #126: HTTP 422 fallback + capability cache per (host, model),
        // Accept-Encoding: identity on streaming POST, SerializeToUtf8Bytes, Query preservation, Auth on Prewarm
        typeof(LlmClient).GetMethod("ClearCapabilityCache", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.Invoke(null, null);

        var capturedRequests = new List<(string Url, string Body, string? AcceptEncoding, string? Auth)>();
        int callCount = 0;

        var handler = new DelegateHttpHandler(async (req, _) =>
        {
            callCount++;
            string url = req.RequestUri?.ToString() ?? string.Empty;
            string body = req.Content != null ? await req.Content.ReadAsStringAsync() : string.Empty;
            string? acceptEnc = req.Headers.AcceptEncoding.ToString();
            string? auth = req.Headers.Authorization?.ToString();
            capturedRequests.Add((url, body, acceptEnc, auth));

            if (req.Method == HttpMethod.Head)
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (callCount == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                {
                    Content = new StringContent("{\"detail\":[{\"msg\":\"Extra inputs are not permitted: reasoning_effort\"}]}", Encoding.UTF8, "application/json")
                };
            }

            return SseOk("สำเร็จ");
        });

        using var http = new HttpClient(handler);
        var settings = new AppSettings
        {
            Backend = BackendType.Custom,
            BaseUrl = "https://wave5-azure.example.com/openai/deployments/gpt4o?api-version=2024-02-01",
            ModelName = "vllm-model-w5",
            ApiKey = "sk-wave5-secret",
            ReasoningEffort = ReasoningEffortMode.Off
        };
        var client = new LlmClient(settings, http);

        // #126: Preserves query string & sends Auth on Prewarm
        string completionsUrl = client.BuildEndpointUrl("/chat/completions");
        Assert.Contains("api-version=2024-02-01", completionsUrl, StringComparison.Ordinal);
        Assert.Contains("/chat/completions", completionsUrl, StringComparison.Ordinal);

        await client.PrewarmConnectionAsync();
        Assert.Equal("Bearer sk-wave5-secret", capturedRequests[0].Auth);
        Assert.Contains("api-version=2024-02-01", capturedRequests[0].Url, StringComparison.Ordinal);
        capturedRequests.Clear();
        callCount = 0;

        // Call 1: 422 strips reasoning_effort and caches capability
        string res1 = await CollectStreamAsync(client.StreamChatAsync(new[] { new ChatMessage("user", "hello") }, 0.3f));
        Assert.Equal("สำเร็จ", res1);
        Assert.Equal(2, capturedRequests.Count);
        Assert.Contains("identity", capturedRequests[0].AcceptEncoding ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        using (var docRetry = JsonDocument.Parse(capturedRequests[1].Body))
        {
            Assert.False(docRetry.RootElement.TryGetProperty("reasoning_effort", out _));
        }

        // Call 2: Same (host, model) skips reasoning_effort on first try (1 HTTP call instead of 2)
        capturedRequests.Clear();
        string res2 = await CollectStreamAsync(client.StreamChatAsync(new[] { new ChatMessage("user", "world") }, 0.3f));
        Assert.Equal("สำเร็จ", res2);
        Assert.Single(capturedRequests);
        using (var docCached = JsonDocument.Parse(capturedRequests[0].Body))
        {
            Assert.False(docCached.RootElement.TryGetProperty("reasoning_effort", out _));
        }

        string llmSrc = File.ReadAllText(FindRepoRelativeFile("src", "NovelTranslator.Core", "Llm", "LlmClient.cs"));
        Assert.Contains("SerializeToUtf8Bytes", llmSrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave5_02_LlmClient_EnforcesBodyTimeoutAndHandlesMaxTokensAndContentFilter()
    {
        // #19, #23, #79: Body timeout on hanging non-stream JSON, max_tokens finish_reason, content_filter finish_reason,
        // single CTS reuse + UTF-8 JSON parsing in LlmClient
        var hangingHandler = new DelegateHttpHandler((_, ct) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new HangingReadStream())
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return Task.FromResult(resp);
        });
        using var hangHttp = new HttpClient(hangingHandler);
        var hangClient = new LlmClient(new AppSettings
        {
            BaseUrl = "http://wave5-hang.local/v1",
            ModelName = "m1"
        }, hangHttp)
        {
            StreamReadTimeoutOverride = TimeSpan.FromMilliseconds(80)
        };

        await Assert.ThrowsAnyAsync<Exception>(() =>
            CollectStreamAsync(hangClient.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.2f)));

        // #79: finish_reason: max_tokens -> IsLengthTruncationException
        var maxTokHandler = new DelegateHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "data: {\"choices\":[{\"delta\":{\"content\":\"ส่วนหนึ่ง\"},\"finish_reason\":\"max_tokens\"}]}\n\ndata: [DONE]\n\n",
                Encoding.UTF8,
                "text/event-stream")
        }));
        using var maxTokHttp = new HttpClient(maxTokHandler);
        var maxTokClient = new LlmClient(new AppSettings { BaseUrl = "http://wave5-maxtok.local/v1", ModelName = "m1" }, maxTokHttp);
        var maxTokEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CollectStreamAsync(maxTokClient.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.2f)));
        Assert.True(LlmClient.IsLengthTruncationException(maxTokEx));

        // #79: finish_reason: content_filter -> surfaces FinishReason = content_filter
        var filterHandler = new DelegateHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "data: {\"choices\":[{\"delta\":{\"content\":\"\"},\"finish_reason\":\"content_filter\"}]}\n\ndata: [DONE]\n\n",
                Encoding.UTF8,
                "text/event-stream")
        }));
        using var filterHttp = new HttpClient(filterHandler);
        var filterClient = new LlmClient(new AppSettings { BaseUrl = "http://wave5-filter.local/v1", ModelName = "m1" }, filterHttp);
        var filterEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CollectStreamAsync(filterClient.StreamChatAsync(new[] { new ChatMessage("user", "hi") }, 0.2f)));
        Assert.Equal("content_filter", filterEx.Data["FinishReason"] as string);

        // #23: StreamChatAsync reuses a single idle CTS (no per-line CreateLinkedTokenSource allocation) + UTF-8 ValueEquals
        string llmSrc = File.ReadAllText(FindRepoRelativeFile("src", "NovelTranslator.Core", "Llm", "LlmClient.cs"));
        Assert.Contains("ValueEquals(\"length\"u8)", llmSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("dataSpan.ToString()", llmSrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave5_03_LlmClient_PreservesParallelRateLimitCooldownAndRetriesHeaderTimeout()
    {
        // #25 & #78: Worker B 200 OK does NOT wipe Worker A 429 cooldown; final-attempt 429 still records cooldown;
        // transient header timeout retries cleanly.
        string baseUrl = $"http://wave5-rl-{Guid.NewGuid():N}.local/v1";

        int workerCalls = 0;
        var all429Handler = new DelegateHttpHandler((_, _) =>
        {
            workerCalls++;
            var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(4));
            return Task.FromResult(r);
        });
        var worker429 = new LlmClient(new AppSettings { BaseUrl = baseUrl, ModelName = "m1" }, new HttpClient(all429Handler))
        {
            DelayAsync = (_, _) => Task.CompletedTask
        };

        await Assert.ThrowsAnyAsync<Exception>(() =>
            CollectStreamAsync(worker429.StreamChatAsync(new[] { new ChatMessage("user", "hit 429") }, 0.2f)));
        Assert.Equal(4, workerCalls); // initial + 3 retries

        // Worker B gets immediate 200 OK without Delay (Wait already happened) — MUST NOT clear host cooldown
        var okHandler = new DelegateHttpHandler((_, _) => Task.FromResult(SseOk("งานบี")));
        var workerB = new LlmClient(new AppSettings { BaseUrl = baseUrl, ModelName = "m1" }, new HttpClient(okHandler))
        {
            DelayAsync = (_, _) => Task.CompletedTask
        };
        Assert.Equal("งานบี", await CollectStreamAsync(workerB.StreamChatAsync(new[] { new ChatMessage("user", "ok") }, 0.2f)));

        // Worker C must STILL observe active cooldown recorded from final 429 even after Worker B got 200 OK
        var workerCDelays = new List<TimeSpan>();
        var workerC = new LlmClient(new AppSettings { BaseUrl = baseUrl, ModelName = "m1" }, new HttpClient(okHandler))
        {
            DelayAsync = (d, _) => { workerCDelays.Add(d); return Task.CompletedTask; }
        };
        Assert.Equal("งานบี", await CollectStreamAsync(workerC.StreamChatAsync(new[] { new ChatMessage("user", "check cooldown") }, 0.2f)));
        Assert.NotEmpty(workerCDelays);
        Assert.True(workerCDelays[0] > TimeSpan.Zero);

        // #78: Transient OperationCanceledException during headers retry
        int timeoutCalls = 0;
        var hdrTimeoutHandler = new DelegateHttpHandler((_, _) =>
        {
            timeoutCalls++;
            if (timeoutCalls == 1)
                throw new OperationCanceledException("simulated header timeout");
            return Task.FromResult(SseOk("กู้คืนสำเร็จ"));
        });
        var timeoutClient = new LlmClient(new AppSettings { BaseUrl = "http://wave5-hdrtimeout.local/v1", ModelName = "m1" }, new HttpClient(hdrTimeoutHandler))
        {
            DelayAsync = (_, _) => Task.CompletedTask
        };
        Assert.Equal("กู้คืนสำเร็จ", await CollectStreamAsync(timeoutClient.StreamChatAsync(new[] { new ChatMessage("user", "retry timeout") }, 0.2f)));
        Assert.Equal(2, timeoutCalls);
    }

    [Fact]
    public async Task Wave5_04_LlmClient_PerCallReasoningCallbackIsolatesParallelWorkers()
    {
        // #26: Per-call Action<int>? onReasoningProgress overload avoids cross-worker callback races
        var sixArg = typeof(ILlmClient).GetMethod(
            "StreamChatAsync",
            new[]
            {
                typeof(IEnumerable<ChatMessage>),
                typeof(float),
                typeof(string),
                typeof(ReasoningEffortMode?),
                typeof(Action<int>),
                typeof(CancellationToken)
            });
        Assert.NotNull(sixArg);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int streamIndex = 0;
        var handler = new DelegateHttpHandler(async (_, _) =>
        {
            int idx = Interlocked.Increment(ref streamIndex);
            if (idx == 1) await gate.Task;
            string sse =
                $"data: {{\"choices\":[{{\"delta\":{{\"reasoning\":\"think_{idx}\"}}}}]}}\n\n" +
                $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"done_{idx}\"}},\"finish_reason\":\"stop\"}}]}}\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        using var http = new HttpClient(handler);
        var sharedClient = new LlmClient(new AppSettings
        {
            BaseUrl = "http://wave5-parallel-reasoning.local/v1",
            ModelName = "m1",
            ReasoningEffort = ReasoningEffortMode.Auto
        }, http);

        int countA = 0, countB = 0;
        Action<int> cbA = c => Interlocked.Add(ref countA, c);
        Action<int> cbB = c => Interlocked.Add(ref countB, c);

        var enumA = (IAsyncEnumerable<string>)sixArg!.Invoke(sharedClient, new object?[] { new[] { new ChatMessage("user", "A") }, 0.3f, null, ReasoningEffortMode.Auto, cbA, CancellationToken.None })!;
        var enumB = (IAsyncEnumerable<string>)sixArg!.Invoke(sharedClient, new object?[] { new[] { new ChatMessage("user", "B") }, 0.3f, null, ReasoningEffortMode.Auto, cbB, CancellationToken.None })!;

        var taskA = CollectStreamAsync(enumA);
        string resB = await CollectStreamAsync(enumB);
        gate.TrySetResult();
        string resA = await taskA;

        Assert.Contains("done_", resA);
        Assert.Contains("done_", resB);
        Assert.Equal(1, countA);
        Assert.Equal(1, countB);
    }

    [Fact]
    public void Wave5_05_Chunker_CountsThaiWordsSplitsCjkQuotesSpeakerTagsAndBlankSpaces()
    {
        // #27: Accurate Thai spaceless word estimate while keeping short multi-line Thai test compatible
        string thaiParagraph = new string('ก', 250);
        Assert.True(Chunker.EstimateWordCount(thaiParagraph) >= 40, $"Expected >= 40 Thai words, got {Chunker.EstimateWordCount(thaiParagraph)}");
        Assert.Equal(3, Chunker.EstimateWordCount("สวัสดี ชาวโลก\nบรรทัดใหม่"));

        // #80: CJK corner brackets 「...」 & ！？ & ASCII speaker tags stay intact + oversized period-less text hard-splits
        string cjkDialogue = "林凡冷笑道：「我不会退缩。就算前面是刀山火海，我也一定要闯过去！」说完他头也不回地大步走入黑暗深处。师兄望着他的背影叹了口气。";
        var cjkChunks = Chunker.SplitIntoChunks(cjkDialogue, maxWords: 15);
        Assert.True(cjkChunks.Count >= 2);
        Assert.DoesNotContain(cjkChunks, c => c.Contains('「') && !c.Contains('」'));

        string compoundPunct = "他怒吼道！？难道连你也背叛了我！？随后他缓缓举起了手中的长剑。";
        var punctChunks = Chunker.SplitIntoChunks(compoundPunct, maxWords: 8);
        Assert.DoesNotContain(punctChunks, c => c.EndsWith('！') && !c.EndsWith("！？"));

        string speakerText = "\"Wait for me...\" he gasped weakly while clutching his injured shoulder. Then he fell onto the wet stone floor.";
        var speakerChunks = Chunker.SplitIntoChunks(speakerText, maxWords: 6);
        Assert.Contains("\"Wait for me...\" he gasped", speakerChunks[0], StringComparison.Ordinal);

        string giantPeriodlessCjk = string.Concat(Enumerable.Repeat("剑光闪烁寒风呼啸山谷回荡着沉重的脚步声，", 12)) + "终";
        var hardSplit = Chunker.SplitIntoChunks(giantPeriodlessCjk, maxWords: 20);
        Assert.True(hardSplit.Count >= 2, "Oversized period-less text must hard-split");

        // #81: Blank lines containing spaces/tabs split paragraphs reliably
        var spaceBlankChunks = Chunker.SplitIntoChunks("First paragraph.\n   \t  \nSecond paragraph.", maxWords: 3);
        Assert.Equal(2, spaceBlankChunks.Count);
    }

    [Fact]
    public void Wave5_06_GlossaryService_FastMatcherPluralsAccentsPunctuationAndRfc4180Csv()
    {
        // #21 & #82: GlossaryMatcher type, plural English, accented Latin, abbreviation dots, dedup, false positive guard
        var matcherType = typeof(GlossaryService).Assembly.GetType("NovelTranslator.Core.Glossary.GlossaryMatcher");
        Assert.NotNull(matcherType);

        var entries = new List<GlossaryEntry>
        {
            new() { SourceTerm = "Goblin", TargetTerm = "ก็อบลิน" },
            new() { SourceTerm = "Éclair", TargetTerm = "เอแคลร์" },
            new() { SourceTerm = "Dr.", TargetTerm = "ดร." },
            new() { SourceTerm = "Cat", TargetTerm = "แมว" },
            new() { SourceTerm = "cat", TargetTerm = "แมวซ้ำ" }
        };

        object matcher = Activator.CreateInstance(matcherType!, entries)!;
        var matchMethod = matcherType!.GetMethod("Match", new[] { typeof(string) })!;
        var matched = (List<GlossaryEntry>)matchMethod.Invoke(matcher, new object[] { "A horde of goblins ambushed Dr. Éclair beside a caterpillar." })!;

        Assert.Contains(matched, e => e.SourceTerm == "Goblin");
        Assert.Contains(matched, e => e.SourceTerm == "Éclair");
        Assert.Contains(matched, e => e.SourceTerm == "Dr.");
        Assert.DoesNotContain(matched, e => e.SourceTerm.Equals("Cat", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(3, matched.Count); // Also verifies deduplication of Cat/cat and no double match

        // #83: RFC 4180 quote handling (`12" Blade`) & empty TargetTerm skipping
        string csvPath = Path.Combine(Path.GetTempPath(), $"wave5_csv_{Guid.NewGuid():N}.csv");
        try
        {
            File.WriteAllText(csvPath,
                "SourceTerm,TargetTerm,Category,Notes\n" +
                "12\" Blade,ดาบ 12 นิ้ว,Term,mid-field quote\n" +
                "EmptyTarget,,Term,should skip\n" +
                "\"Valoria, North\",วาโลเรียเหนือ,Location,quoted comma\n",
                Encoding.UTF8);

            var imported = GlossaryService.ImportFromCsv(csvPath, 1);
            Assert.Equal(2, imported.Count);
            Assert.Equal("12\" Blade", imported[0].SourceTerm);
            Assert.Equal("ดาบ 12 นิ้ว", imported[0].TargetTerm);
            Assert.Equal("Valoria, North", imported[1].SourceTerm);
        }
        finally
        {
            if (File.Exists(csvPath)) File.Delete(csvPath);
        }
    }

    [Fact]
    public async Task Wave5_07_GlossaryExtractor_PreservesNewlinesForcesOffReasoningAndRecoversLenientJson()
    {
        // #33, #34, #35, #128: Preserve newlines + Thai cap in TruncateWords, force ReasoningEffortMode.Off + recover on length,
        // lenient JSON (trailing comma, non-string notes, CJK 。 filter), single-pass BuildExtractionPrompt
        string? capturedPrompt = null;
        ReasoningEffortMode? capturedEffort = null;

        var handler = new DelegateHttpHandler(async (req, _) =>
        {
            string body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("reasoning_effort", out var re))
            {
                capturedEffort = re.GetString() == "none" ? ReasoningEffortMode.Off : ReasoningEffortMode.Auto;
            }
            foreach (var msg in doc.RootElement.GetProperty("messages").EnumerateArray())
            {
                if (msg.GetProperty("role").GetString() == "user")
                    capturedPrompt = msg.GetProperty("content").GetString();
            }

            // Simulate truncation mid-array after 1 complete object (#34)
            string truncatedPayload = "[{\"source\":\"Valoria\",\"target\":\"วาโลเรีย\",\"category\":\"Location\",\"notes\":\"เมือง\"},{\"source\":\"Trunc";
            string escapedContent = JsonEncodedText.Encode(truncatedPayload).ToString();
            string partialSse =
                $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{escapedContent}\"}},\"finish_reason\":\"length\"}}]}}\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(partialSse, Encoding.UTF8, "text/event-stream")
            };
        });

        var settings = new AppSettings
        {
            BaseUrl = "http://wave5-extractor.local/v1",
            ModelName = "m1",
            ReasoningEffort = ReasoningEffortMode.Medium, // Should be overridden to Off for Glossary scan
            GlossaryScanMaxWords = 20
        };
        var client = new LlmClient(settings, new HttpClient(handler));
        var extractor = new GlossaryExtractor(client, settings);

        string multiLineSource = "Line one Arthur.\nLine two Merlin.\nLine three Valoria.";
        string longThai = new string('ข', 500);
        var extracted = await extractor.ExtractNewTermsAsync(multiLineSource, longThai, Array.Empty<GlossaryEntry>());

        Assert.Equal(ReasoningEffortMode.Off, capturedEffort);
        Assert.NotNull(capturedPrompt);
        Assert.Contains("Line one Arthur.\nLine two Merlin.", capturedPrompt!, StringComparison.Ordinal);
        Assert.Single(extracted);
        Assert.Equal("Valoria", extracted[0].SourceTerm);

        // #35: Trailing comma, comment, non-string notes, CJK full sentence filter
        string messyJson = """
            [
                // comment line
                { "source": "Arthur", "target": "อาเธอร์", "category": "Person", "notes": ["hero", "king"], },
                { "source": "这是完整的句子。", "target": "นี่คือประโยคเต็ม", "category": "Term", },
            ]
            """;
        var lenient = GlossaryExtractor.ParseAndFilterResults(messyJson, new HashSet<string>());
        var single = Assert.Single(lenient);
        Assert.Equal("Arthur", single.SourceTerm);

        // #128: Single-pass BuildExtractionPrompt does not corrupt literal {TranslatedText} inside sourceText
        string singlePass = GlossaryExtractor.BuildExtractionPrompt(null, "Literal {TranslatedText} marker", "คำแปลจริง");
        Assert.Contains("Literal {TranslatedText} marker", singlePass, StringComparison.Ordinal);
    }

    [Fact]
    public void Wave5_08_PromptBuilder_KvCacheOrderStrictFullTemplateAndSafePovRegex()
    {
        // #28: POV appears BEFORE Glossary, retryHint appears AFTER chunkText for KV-Cache prefix reuse
        var story = new Story { Title = "KV Story", SourceLang = "English", TargetLang = "English" };
        string firstPersonText = "I walked down the hall. I drew my blade. My heart raced.";
        var glossary = new List<GlossaryEntry> { new() { SourceTerm = "blade", TargetTerm = "คมดาบ" } };

        var messages = PromptBuilder.BuildMessages(
            story,
            firstPersonText,
            glossary,
            retryHint: "Do not leave untranslated words.");

        string sys = messages[0].Content;
        string usr = messages[1].Content;
        // #84: System prompt uses {TargetLang} instead of hardcoded "ภาษาไทย"
        Assert.DoesNotContain("ภาษาไทย", sys, StringComparison.Ordinal);
        Assert.Contains("English", sys, StringComparison.Ordinal);

        int povIdx = usr.IndexOf("### คำแนะนำมุมมองการเล่าเรื่อง", StringComparison.Ordinal);
        int glosIdx = usr.IndexOf("### Glossary", StringComparison.Ordinal);
        int srcIdx = usr.IndexOf("### ข้อความที่ต้องแปล:", StringComparison.Ordinal);
        int retryIdx = usr.IndexOf("### ข้อผิดพลาดจากการแปลรอบก่อน", StringComparison.Ordinal);

        Assert.True(povIdx >= 0 && glosIdx > povIdx, "POV should appear before dynamic Glossary for KV-cache prefix reuse");
        Assert.True(retryIdx > srcIdx + firstPersonText.Length, "retryHint must appear AFTER chunkText to avoid invalidating KV-cache");

        // #84: Long single-line note >= 100 chars without placeholders/newlines is NOT a full prompt template
        string singleLineNote = new string('ข', 130);
        Assert.False(PromptBuilder.IsFullPromptTemplate(singleLineNote));

        // #85: Unclosed quote on line 1 must not swallow narration pronouns on line 2 + I'm contraction support
        string unclosedQuotePov = "\"Unclosed dialogue start\nI'm sure I walked there alone and my cloak shielded me from the rain.";
        Assert.Contains("บุรุษที่ 1", PromptBuilder.DetectPovHint(unclosedQuotePov), StringComparison.Ordinal);
    }

    [Fact]
    public void Wave5_09_OutputValidator_LinearRepetitionLoopMultiLangAndCjkLengthCeiling()
    {
        // #22: Long >80-char repetition loop (4x) detected in O(N) without RepetitionLoopRegex
        string longRepeatedSentence = "The crimson dragon soared silently above the frozen northern peaks while snow fell all around the lonely mountain spire. ";
        var loopResult = OutputValidator.Validate("Source text", string.Concat(Enumerable.Repeat(longRepeatedSentence, 4)));
        Assert.False(loopResult.IsValid);
        Assert.Contains("วนลูป", loopResult.RetryHint ?? string.Empty, StringComparison.Ordinal);

        string validatorSrc = File.ReadAllText(FindRepoRelativeFile("src", "NovelTranslator.Core", "Translation", "OutputValidator.cs"));
        Assert.DoesNotContain("RepetitionLoopRegex", validatorSrc, StringComparison.Ordinal);

        // #30: Recognizes Thai language names ("อังกฤษ", "จีน", "ญี่ปุ่น") and formats dynamic targetLang into retry hint
        var enThaiNameRes = OutputValidator.Validate("你好世界我的朋友很高兴见到你", "Hello my dear friend, I am very glad to finally meet you today.", targetLang: "อังกฤษ");
        Assert.True(enThaiNameRes.IsValid);

        var cjkTargetRes = OutputValidator.Validate("Hello world my good friend.", "你好世界我的好朋友你好世界我的好朋友", targetLang: "จีน");
        Assert.True(cjkTargetRes.IsValid);

        var dynamicHintRes = OutputValidator.Validate("The knight drew his sword quietly.", "The knight stood quietly inside the dark room waiting for orders.", targetLang: "ลาว");
        Assert.False(dynamicHintRes.IsValid);
        Assert.Contains("ลาว", dynamicHintRes.RetryHint ?? string.Empty, StringComparison.Ordinal);

        // #31: Dense CJK -> Thai up to ~5.2x UTF-16 length passes without false length rejection
        string cjkSource = string.Concat(Enumerable.Repeat("剑光", 30)); // 60 chars, 100% CJK
        string thaiTrans = string.Concat(Enumerable.Range(1, 52).Select(i => $"ดาบ{i}")); // non-repeating ~300+ chars (>4.5x, <6.5x)
        Assert.True(OutputValidator.Validate(cjkSource, thaiTrans).IsValid);

        // #86: Short >20 char untranslated English chunk caught, and word-boundary glossary exemption ("in" != "walking")
        var shortUntranslated = OutputValidator.Validate("Short line", "The dark shadow moved silently"); // 26 non-ws chars, 100% ASCII
        Assert.False(shortUntranslated.IsValid);

        var wordBoundaryGlossary = new List<GlossaryEntry> { new() { SourceTerm = "Inn", TargetTerm = "in" } };
        var boundaryRes = OutputValidator.Validate(
            "Inn",
            "walkinginginginginginginginginging",
            wordBoundaryGlossary,
            maxEnglishRatioPercent: 25);
        Assert.False(boundaryRes.IsValid);
    }

    [Fact]
    public void Wave5_10_OutputValidator_SurgicalCleanPreambleAndSafeTrailingNotes()
    {
        // #32: Preserves story text after inline label prefix (`คำแปล: เขาเดินเข้าไปในป่า`)
        Assert.Equal("เขาเดินเข้าไปในป่า", OutputValidator.CleanPreamble("คำแปล: เขาเดินเข้าไปในป่า"));
        Assert.Equal("The wind whispered.", OutputValidator.CleanPreamble("Translation: The wind whispered."));

        // #32: Preserves legitimate single-newline dialogue/text starting with "หมายเหตุ:" inside story,
        // while stripping blank-line / divider-separated trailing notes and explicit TL notes
        string inStorySign = "ป้ายประกาศเขียนไว้ชัดว่า\nหมายเหตุ: ห้ามเข้าป่าหลังเที่ยงคืน";
        Assert.Equal(inStorySign, OutputValidator.CleanPreamble(inStorySign));
        Assert.Equal("บทที่หนึ่งจบลง", OutputValidator.CleanPreamble("บทที่หนึ่งจบลง\n\nหมายเหตุ: แปลเสร็จแล้ว"));
        Assert.Equal("บทที่หนึ่งจบลง", OutputValidator.CleanPreamble("บทที่หนึ่งจบลง\nหมายเหตุผู้แปล: อธิบายเพิ่ม"));

        // #81: Space-filled blank line counted properly as paragraph separator
        var paraCheck = OutputValidator.Validate("Para 1\n   \nPara 2\n   \nPara 3", "ย่อหน้า 1\n   \nย่อหน้า 2\n   \nย่อหน้า 3");
        Assert.False(paraCheck.HasParagraphMismatchWarning);

        // #127: CleanPreamble fast-path check without '<'
        string validatorSrc = File.ReadAllText(FindRepoRelativeFile("src", "NovelTranslator.Core", "Translation", "OutputValidator.cs"));
        Assert.Contains("IndexOf('<')", validatorSrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave5_11_Pipeline_TwoPassPolishAutoSplitAndGapContext()
    {
        // #17 & #75: Pass 2 Polish auto-splits on length truncation + passes chunk[chunkIdx - 1] completed translation as context
        var story = new Story { Title = "Wave5 Polish AutoSplit & Gap", TargetLang = "Thai" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText =
                "Alpha one.\n\nAlpha two.\n\n" +
                "Beta section already done.\n\n" +
                "Gamma chunk needs polish."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        await _repository.SaveChunksAsync(chapter.Id, new List<string>
        {
            "Alpha one.\n\nAlpha two.",
            "Beta section already done.",
            "Gamma chunk needs polish."
        });
        var dbChunks = await _repository.GetChunksByChapterAsync(chapter.Id);
        // Chunk 0 has uncompleted Pass 1 draft
        dbChunks[0].TranslatedText = "ร่างอัลฟ่าหนึ่ง\n\nร่างอัลฟ่าสอง";
        dbChunks[0].IsCompleted = false;
        await _repository.UpdateChunkAsync(dbChunks[0]);
        // Chunk 1 is already Completed (gap)
        dbChunks[1].TranslatedText = "คำแปลเบต้าที่เสร็จแล้ว";
        dbChunks[1].IsCompleted = true;
        await _repository.UpdateChunkAsync(dbChunks[1]);
        // Chunk 2 has uncompleted Pass 1 draft
        dbChunks[2].TranslatedText = "ร่างแกมม่า";
        dbChunks[2].IsCompleted = false;
        await _repository.UpdateChunkAsync(dbChunks[2]);

        int polishCalls = 0;
        string? gammaPolishUserPrompt = null;
        var handler = new DelegateHttpHandler(async (req, _) =>
        {
            polishCalls++;
            string body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            string userContent = doc.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString() ?? "";

            if (polishCalls == 1)
            {
                // Chunk 0 full polish hits length -> triggers auto-split into 2 sub-calls
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"choices\":[{\"delta\":{\"content\":\"ตัด\"},\"finish_reason\":\"length\"}]}\n\ndata: [DONE]\n\n",
                        Encoding.UTF8, "text/event-stream")
                };
            }
            if (polishCalls == 2) return SseOk("อัลฟ่าหนึ่งเกลาแล้ว");
            if (polishCalls == 3) return SseOk("อัลฟ่าสองเกลาแล้ว");

            gammaPolishUserPrompt = userContent;
            return SseOk("แกมม่าเกลาแล้ว");
        });

        var settings = new AppSettings
        {
            BaseUrl = "http://wave5-polish-split.local/v1",
            ModelName = "m1",
            EnablePolishMode = true,
            ContextParagraphCount = 1,
            MaxChunkWords = 6
        };
        var client = new LlmClient(settings, new HttpClient(handler));
        var pipeline = new TranslationPipeline(_repository, client, settings);

        await pipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        Assert.Equal(4, polishCalls);
        Assert.Contains("อัลฟ่าหนึ่งเกลาแล้ว", chapter.TranslatedText, StringComparison.Ordinal);
        Assert.Contains("อัลฟ่าสองเกลาแล้ว", chapter.TranslatedText, StringComparison.Ordinal);
        Assert.NotNull(gammaPolishUserPrompt);
        Assert.Contains("คำแปลเบต้าที่เสร็จแล้ว", gammaPolishUserPrompt!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave5_12_Pipeline_SingleNewlineContextCapAndSmartCjkSplit()
    {
        // #20 & #87: Single-\n chunk context capped <= 1200 chars; spaceless CJK splits cleanly on length without ASCII spaces
        var story = new Story { Title = "Wave5 Context Cap & CJK Split", TargetLang = "Thai" };
        story.Id = await _repository.InsertStoryAsync(story);

        string longSingleNewlineChunk1 = string.Join("\n", Enumerable.Range(1, 30).Select(i => $"Line {i:D2}: " + new string((char)('a' + (i % 26)), 120)));
        string cjkChunk2 = "林凡拔出长剑。寒风吹过山巅。他迈步向前。剑光如雪闪烁。天地骤然寂静。";
        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = longSingleNewlineChunk1 + "\n\n" + cjkChunk2
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);
        await _repository.SaveChunksAsync(chapter.Id, new List<string> { longSingleNewlineChunk1, cjkChunk2 });

        int calls = 0;
        string? secondChunkPrompt = null;
        var splitSentSources = new List<string>();
        var handler = new DelegateHttpHandler(async (req, _) =>
        {
            calls++;
            string body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            string userContent = doc.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString() ?? "";

            if (calls == 1) return SseOk("คำแปลบรรทัดเดี่ยวที่ยาวครบถ้วน" + string.Concat(Enumerable.Range(1, 140).Select(i => $"ท่อน{i}")));
            if (calls == 2)
            {
                secondChunkPrompt = userContent;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"choices\":[{\"delta\":{\"content\":\"ขาด\"},\"finish_reason\":\"length\"}]}\n\ndata: [DONE]\n\n",
                        Encoding.UTF8, "text/event-stream")
                };
            }
            splitSentSources.Add(userContent);
            return calls == 3 ? SseOk("หลินฟานชักกระบี่ท่ามกลางสายลมหนาว") : SseOk("เขาก้าวเดินไปข้างหน้าด้วยประกายดาบดุจหิมะ");
        });

        var settings = new AppSettings
        {
            BaseUrl = "http://wave5-ctx-cap.local/v1",
            ModelName = "m1",
            EnablePolishMode = false,
            ContextParagraphCount = 1,
            MaxChunkWords = 95
        };
        var pipeline = new TranslationPipeline(_repository, new LlmClient(settings, new HttpClient(handler)), settings);
        await pipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>());

        Assert.Equal(4, calls);
        Assert.NotNull(secondChunkPrompt);
        int prevMarker = secondChunkPrompt!.IndexOf("[ต้นฉบับก่อนหน้า]", StringComparison.Ordinal);
        int transMarker = secondChunkPrompt.IndexOf("[คำแปลก่อนหน้า]", StringComparison.Ordinal);
        string sentPrevSource = secondChunkPrompt.Substring(prevMarker, transMarker - prevMarker);
        Assert.True(sentPrevSource.Length <= 1300, $"Expected capped single-newline context <= 1300 chars, got {sentPrevSource.Length}");
        Assert.DoesNotContain("Line 01:", sentPrevSource, StringComparison.Ordinal);
        Assert.Contains("Line 30:", sentPrevSource, StringComparison.Ordinal);

        // #87: Split CJK sub-halves have no spurious ASCII space inserted between CJK sentences
        Assert.Equal(2, splitSentSources.Count);
        Assert.DoesNotContain("。 ", splitSentSources[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave5_13_Pipeline_WordByWordThrottleSuffixPreservationAndAutoSplitVisibility()
    {
        // #24, #27, #129: Pass 2 WordByWord preserves remaining chunk drafts, Thai streaming word count,
        // auto-split second-half keeps first half visible, and no `|| hasNewline` throttle bypass
        var story = new Story { Title = "Wave5 Streaming Visibility", TargetLang = "Thai" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "First chunk source.\n\nSecond chunk source."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);
        await _repository.SaveChunksAsync(chapter.Id, new List<string> { "First chunk source.", "Second chunk source." });
        var dbChunks = await _repository.GetChunksByChapterAsync(chapter.Id);
        dbChunks[0].TranslatedText = "ร่างหนึ่ง";
        dbChunks[1].TranslatedText = "ร่างสองคงอยู่";
        await _repository.UpdateChunkAsync(dbChunks[0]);
        await _repository.UpdateChunkAsync(dbChunks[1]);

        int calls = 0;
        var handler = new DelegateHttpHandler((_, _) =>
        {
            calls++;
            if (calls == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"choices\":[{\"delta\":{\"content\":\"คำแปลภาษาไทยยาวเกินยี่สิบห้าตัวอักษรเพื่อทดสอบการนับคำ\"}}]}\n\n" +
                        "data: {\"choices\":[{\"delta\":{\"content\":\"ต่อเนื่อง\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",
                        Encoding.UTF8, "text/event-stream")
                });
            }
            return Task.FromResult(SseOk("สองเกลาแล้ว"));
        });

        var settings = new AppSettings
        {
            BaseUrl = "http://wave5-wbw.local/v1",
            ModelName = "m1",
            EnablePolishMode = true,
            TranslationAppearance = TranslationAppearanceMode.WordByWord,
            MaxChunkWords = 3
        };
        var pipeline = new TranslationPipeline(_repository, new LlmClient(settings, new HttpClient(handler)), settings);

        var updates = new List<TranslationProgressInfo>();
        await pipeline.TranslateChapterAsync(story, chapter, new SyncProgress(u => updates.Add(u)));

        var streamingPolishUpdates = updates.Where(u => u.StreamedWordCount > 0 && u.CurrentChunkIndex == 1).ToList();
        Assert.NotEmpty(streamingPolishUpdates);
        Assert.True(streamingPolishUpdates[0].StreamedWordCount >= 5, $"Expected Thai streaming word count >= 5, got {streamingPolishUpdates[0].StreamedWordCount}");
        Assert.Contains("ร่างสองคงอยู่", streamingPolishUpdates[0].CombinedTranslatedTextSoFar, StringComparison.Ordinal);

        string pipelineSrc = File.ReadAllText(FindRepoRelativeFile("src", "NovelTranslator.Core", "Translation", "TranslationPipeline.cs"));
        Assert.DoesNotContain("|| hasNewline", pipelineSrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave5_14_Pipeline_BestRetryCandidateParagraphAutoSplitAndSafeFinally()
    {
        // #76, #77, #88: Best fallback candidate across retries, RetranslateParagraph auto-split + skip polish on loop,
        // safe finally preserving primary error, and skipping prev-chapter query when chunk[0] already completed
        var story = new Story { Title = "Wave5 Retry & Finally", TargetLang = "Thai" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chRetry = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "Ch Retry", OriginalText = "Hero walked in forest and spoke carefully." };
        chRetry.Id = await _repository.InsertChapterAsync(chRetry);

        // Attempt 1 returns short valid-looking non-empty Thai (fails only English ratio 100%? Make it short loop-free candidate that fails ratio, Attempt 2 returns empty!)
        int retryCalls = 0;
        var retryHandler = new DelegateHttpHandler((_, _) =>
        {
            retryCalls++;
            string reply = retryCalls == 1
                ? "อัศวิน walked into dark forest and kept speaking words carefully"
                : ""; // Final attempt returns empty!
            return Task.FromResult(SseOk(reply));
        });
        var retrySettings = new AppSettings
        {
            BaseUrl = "http://wave5-bestretry.local/v1",
            ModelName = "m1",
            MaxRetryAttempts = 1,
            MaxEnglishRatioPercent = 10,
            EnablePolishMode = false
        };
        var retryPipeline = new TranslationPipeline(_repository, new LlmClient(retrySettings, new HttpClient(retryHandler)), retrySettings);
        await retryPipeline.TranslateChapterAsync(story, chRetry, new Progress<TranslationProgressInfo>());
        Assert.Contains("อัศวิน", chRetry.TranslatedText, StringComparison.Ordinal);

        // #77: RetranslateParagraphAsync auto-splits on length truncation
        int paraCalls = 0;
        var paraHandler = new DelegateHttpHandler((_, _) =>
        {
            paraCalls++;
            if (paraCalls == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"choices\":[{\"delta\":{\"content\":\"ขาด\"},\"finish_reason\":\"length\"}]}\n\ndata: [DONE]\n\n",
                        Encoding.UTF8, "text/event-stream")
                });
            }
            return Task.FromResult(paraCalls == 2 ? SseOk("ย่อหน้าครึ่งแรก") : SseOk("ย่อหน้าครึ่งหลัง"));
        });
        var paraPipeline = new TranslationPipeline(_repository, new LlmClient(new AppSettings
        {
            BaseUrl = "http://wave5-parasplit.local/v1",
            ModelName = "m1",
            EnablePolishMode = false
        }, new HttpClient(paraHandler)), new AppSettings { EnablePolishMode = false });
        string paraOut = await paraPipeline.RetranslateParagraphAsync(story, "First sentence here.\n\nSecond sentence here.", null);
        Assert.Equal("ย่อหน้าครึ่งแรก\n\nย่อหน้าครึ่งหลัง", paraOut);
        Assert.Equal(3, paraCalls);

        // #88: Structural guard in TranslationPipeline.cs for primary exception preservation & skipping prev chapter when chunk[0] done
        string pipelineSrc = File.ReadAllText(FindRepoRelativeFile("src", "NovelTranslator.Core", "Translation", "TranslationPipeline.cs"));
        Assert.Contains("bodyFaulted", pipelineSrc, StringComparison.Ordinal);
        Assert.Contains("chunks[0].IsCompleted", pipelineSrc, StringComparison.Ordinal);
    }

    private static HttpResponseMessage SseOk(string text)
    {
        string escaped = JsonEncodedText.Encode(text).ToString();
        string sse = $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{escaped}\"}},\"finish_reason\":\"stop\"}}]}}\n\ndata: [DONE]\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };
    }

    private static async Task<string> CollectStreamAsync(IAsyncEnumerable<string> stream)
    {
        var sb = new StringBuilder();
        await foreach (var piece in stream)
        {
            sb.Append(piece);
        }
        return sb.ToString();
    }

    private static string FindRepoRelativeFile(params string[] segments)
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            string candidate = Path.Combine(new[] { dir }.Concat(segments).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = Directory.GetParent(dir)?.FullName ?? dir;
        }
        throw new FileNotFoundException($"Could not locate repo file: {string.Join("/", segments)}");
    }

    private sealed class SyncProgress : IProgress<TranslationProgressInfo>
    {
        private readonly Action<TranslationProgressInfo> _handler;
        public SyncProgress(Action<TranslationProgressInfo> handler) => _handler = handler;
        public void Report(TranslationProgressInfo value) => _handler(value);
    }

    private sealed class DelegateHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _fn;
        public DelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _fn(request, cancellationToken);
    }

    private sealed class HangingStreamContent : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => await Task.Delay(TimeSpan.FromSeconds(30));

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new HangingReadStream());

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class HangingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }
    }
}
