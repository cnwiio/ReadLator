using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;
using NovelTranslator.Core.Translation;
using Xunit;

namespace NovelTranslator.Tests;

public class DesignerLiveBenchmarkTests
{
    public sealed class BenchmarkReportData
    {
        public string Timestamp { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string StatusDetail { get; set; } = string.Empty;
        public string Backend { get; set; } = string.Empty;
        public string RedactedEndpoint { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public bool ModelAutoSelected { get; set; }
        public int AvailableModelsCount { get; set; }
        public int MaxChunkWords { get; set; }
        public int MaxParallelChapters { get; set; }
        public double ColdConnectMs { get; set; }
        public double WarmConnect1Ms { get; set; }
        public double WarmConnect2Ms { get; set; }
        public double WarmConnectAvgMs { get; set; }
        public double KeepAliveSpeedupPercent { get; set; }
        public double AvgTtftMs { get; set; }
        public double AvgWordsPerSec { get; set; }
        public double AvgCharsPerSec { get; set; }
        public List<SampleTranslationResult> Samples { get; set; } = new();
    }

    public sealed class SampleTranslationResult
    {
        public int Index { get; set; }
        public string Title { get; set; } = string.Empty;
        public string SourceLang { get; set; } = string.Empty;
        public string TargetLang { get; set; } = string.Empty;
        public string OriginalText { get; set; } = string.Empty;
        public string TranslatedText { get; set; } = string.Empty;
        public double TtftMs { get; set; }
        public double TotalMs { get; set; }
        public int SourceWords { get; set; }
        public int SourceChars { get; set; }
        public int TranslatedChars { get; set; }
        public double WordsPerSec { get; set; }
        public double CharsPerSec { get; set; }
        public int ChunkCount { get; set; }
        public bool HasWarning { get; set; }
        public string WarningMessage { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
    }

    [Fact]
    [Trait("Category", "LiveBenchmark")]
    public async Task RunDesignerLiveBenchmarkAsync()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("RUN_LIVE_BENCHMARK"), "1", StringComparison.Ordinal))
        {
            return;
        }

        string realSettingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "NovelTranslator",
            "settings.json");
        var loaded = AppSettings.Load(realSettingsPath);
        var settings = loaded.Clone();
        settings.TranslationAppearance = TranslationAppearanceMode.WordByWord;
        settings.EnableAutoGlossaryScan = false;
        settings.EnablePolishMode = false;

        var report = new BenchmarkReportData
        {
            Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Backend = settings.Backend.ToString(),
            RedactedEndpoint = RedactEndpointUrl(settings.BaseUrl),
            Model = settings.ModelName?.Trim() ?? string.Empty,
            MaxChunkWords = settings.MaxChunkWords,
            MaxParallelChapters = settings.MaxParallelChapters
        };

        var llmClient = new LlmClient(settings);

        try
        {
            var models = await TimedGetModelsAsync(llmClient, () => { });
            report.ColdConnectMs = models.ElapsedMs;
            report.AvailableModelsCount = models.Models.Count;

            var warm1 = await TimedGetModelsAsync(llmClient, () => { });
            report.WarmConnect1Ms = warm1.ElapsedMs;

            var warm2 = await TimedGetModelsAsync(llmClient, () => { });
            report.WarmConnect2Ms = warm2.ElapsedMs;
            report.WarmConnectAvgMs = Math.Round((report.WarmConnect1Ms + report.WarmConnect2Ms) / 2.0, 1);

            if (report.ColdConnectMs > 0)
            {
                report.KeepAliveSpeedupPercent = Math.Round((report.ColdConnectMs - report.WarmConnectAvgMs) / report.ColdConnectMs * 100.0, 1);
            }

            if (string.IsNullOrWhiteSpace(settings.ModelName) && models.Models.Count > 0)
            {
                settings.ModelName = models.Models[0].Id;
                report.Model = settings.ModelName;
                report.ModelAutoSelected = true;
            }
        }
        catch (Exception ex)
        {
            report.Status = "OFFLINE";
            report.StatusDetail = ex.GetBaseException().Message;
            WriteReportJson(report);
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.ModelName))
        {
            report.Status = "NO_MODEL";
            report.StatusDetail = "เชื่อมต่อ AI สำเร็จ แต่ไม่พบชื่อโมเดลให้ทดสอบ (กรุณาดึงรายการโมเดลและเลือกโมเดลในหน้าตั้งค่า)";
            WriteReportJson(report);
            return;
        }

        string tempDbPath = Path.Combine(Path.GetTempPath(), $"designer_bench_{Path.GetRandomFileName()}.db");
        try
        {
            var db = new NovelDatabase(tempDbPath);
            db.Initialize();
            var repo = new NovelRepository(db);

            report.Samples.Add(await RunSampleAsync(
                repo, llmClient, settings,
                index: 1,
                title: "นิยายอังกฤษแฟนตาซี + บทสนทนา + Glossary",
                sourceLang: "English",
                targetLang: "Thai",
                chunkWordsOverride: null,
                glossaryTerms: new[]
                {
                    ("Valoria", "วาโลเรีย", GlossaryCategory.Location),
                    ("Vance", "แวนซ์", GlossaryCategory.Person)
                },
                sourceText:
                    "Mr. Vance stepped onto the marble balcony overlooking Valoria as twilight bled across the sky. \"Are you certain Dr. Lin decrypted the ancient seal?\" he asked, resting a gloved hand on the railing.\n\n" +
                    "\"Completely certain,\" Aria replied softly. \"She warned us that once the Crimson Gate opens, no ordinary blade will stop what comes through.\""));

            report.Samples.Add(await RunSampleAsync(
                repo, llmClient, settings,
                index: 2,
                title: "นิยายขึ้นบรรทัดใหม่แบบ \\n เดี่ยว",
                sourceLang: "English",
                targetLang: "Thai",
                chunkWordsOverride: 35,
                glossaryTerms: Array.Empty<(string, string, GlossaryCategory)>(),
                sourceText:
                    "Rain hammered against the wooden shutters of the old inn.\n" +
                    "\"Keep your voice down,\" Kael whispered from the shadows.\n" +
                    "Footsteps echoed up the narrow staircase, slow and deliberate.\n" +
                    "He drew his short sword, waiting for the door latch to click."));

            report.Samples.Add(await RunSampleAsync(
                repo, llmClient, settings,
                index: 3,
                title: "นิยายภาษาจีน (CJK -> ไทย)",
                sourceLang: "Chinese",
                targetLang: "Thai",
                chunkWordsOverride: null,
                glossaryTerms: Array.Empty<(string, string, GlossaryCategory)>(),
                sourceText:
                    "夜色沉沉，林凡独自站在青云峰顶，望着远方翻涌的云海。他握紧手中的长剑，低声说道：“无论前路多么凶险，我绝不会退缩。”\n\n" +
                    "一阵寒风吹过，山脚下突然亮起数道赤红的灵光。他眼神一凛，身形如电般掠向黑暗深处。"));

            var completed = report.Samples.Where(s => string.IsNullOrEmpty(s.Error)).ToList();
            if (completed.Count > 0)
            {
                report.Status = "OK";
                report.StatusDetail = $"แปลตัวอย่างจริงครบ {completed.Count}/{report.Samples.Count} สไตล์";
                report.AvgTtftMs = Math.Round(completed.Average(s => s.TtftMs), 1);
                report.AvgWordsPerSec = Math.Round(completed.Average(s => s.WordsPerSec), 2);
                report.AvgCharsPerSec = Math.Round(completed.Average(s => s.CharsPerSec), 1);
            }
            else
            {
                report.Status = "ERROR";
                report.StatusDetail = report.Samples.FirstOrDefault()?.Error ?? "ไม่สามารถแปลตัวอย่างได้";
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(tempDbPath))
            {
                try { File.Delete(tempDbPath); } catch { }
            }
        }

        WriteReportJson(report);
    }

    private static async Task<(List<ModelInfo> Models, double ElapsedMs)> TimedGetModelsAsync(LlmClient client, Action _)
    {
        var sw = Stopwatch.StartNew();
        var models = await client.GetModelsAsync();
        sw.Stop();
        return (models, Math.Round(sw.Elapsed.TotalMilliseconds, 1));
    }

    private static async Task<SampleTranslationResult> RunSampleAsync(
        NovelRepository repo,
        LlmClient llmClient,
        AppSettings baseSettings,
        int index,
        string title,
        string sourceLang,
        string targetLang,
        int? chunkWordsOverride,
        (string Source, string Target, GlossaryCategory Category)[] glossaryTerms,
        string sourceText)
    {
        var sampleSettings = baseSettings.Clone();
        if (chunkWordsOverride.HasValue)
        {
            sampleSettings.MaxChunkWords = chunkWordsOverride.Value;
        }

        var story = new Story
        {
            Title = $"Benchmark {index}: {title}",
            SourceLang = sourceLang,
            TargetLang = targetLang
        };
        story.Id = await repo.InsertStoryAsync(story);

        if (glossaryTerms.Length > 0)
        {
            await repo.BulkInsertUniqueGlossaryEntriesAsync(glossaryTerms.Select(g => new GlossaryEntry
            {
                StoryId = story.Id,
                SourceTerm = g.Source,
                TargetTerm = g.Target,
                Category = g.Category
            }));
        }

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "ตัวอย่างทดสอบ",
            OriginalText = sourceText
        };
        chapter.Id = await repo.InsertChapterAsync(chapter);

        var result = new SampleTranslationResult
        {
            Index = index,
            Title = title,
            SourceLang = sourceLang,
            TargetLang = targetLang,
            OriginalText = sourceText,
            SourceWords = Chunker.EstimateWordCount(sourceText),
            SourceChars = sourceText.Length
        };

        var sw = Stopwatch.StartNew();
        double? ttftMs = null;
        object gate = new();

        var progress = new Progress<TranslationProgressInfo>(info =>
        {
            lock (gate)
            {
                if (ttftMs == null && (!string.IsNullOrEmpty(info.StreamingDelta) || !string.IsNullOrEmpty(info.FullCurrentChunkText)))
                {
                    ttftMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
                }
            }
        });

        try
        {
            var sampleClient = new LlmClient(sampleSettings);
            var pipeline = new TranslationPipeline(repo, sampleClient, sampleSettings);
            await pipeline.TranslateChapterAsync(story, chapter, progress);
            sw.Stop();

            double totalMs = Math.Max(1.0, Math.Round(sw.Elapsed.TotalMilliseconds, 1));
            double totalSec = totalMs / 1000.0;
            var chunks = await repo.GetChunksByChapterAsync(chapter.Id);

            result.TranslatedText = chapter.TranslatedText ?? string.Empty;
            result.TranslatedChars = result.TranslatedText.Length;
            result.TotalMs = totalMs;
            result.TtftMs = ttftMs ?? totalMs;
            result.WordsPerSec = Math.Round(result.SourceWords / totalSec, 2);
            result.CharsPerSec = Math.Round(result.TranslatedChars / totalSec, 1);
            result.ChunkCount = chunks.Count;
            result.HasWarning = chunks.Any(c => c.HasWarning);
            result.WarningMessage = string.Join(" | ", chunks.Where(c => !string.IsNullOrWhiteSpace(c.WarningMessage)).Select(c => c.WarningMessage));
        }
        catch (Exception ex)
        {
            sw.Stop();
            result.TotalMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
            result.Error = ex.GetBaseException().Message;
        }

        return result;
    }

    private static string RedactEndpointUrl(string? rawBase)
    {
        if (string.IsNullOrWhiteSpace(rawBase)) return "(ว่าง)";
        string trimmed = rawBase.Trim().TrimEnd('/');
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}".TrimEnd('/');
        }
        return trimmed;
    }

    private static void WriteReportJson(BenchmarkReportData report)
    {
        string? outPath = Environment.GetEnvironmentVariable("BENCHMARK_OUT_JSON");
        if (string.IsNullOrWhiteSpace(outPath)) return;
        string? dir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        File.WriteAllText(outPath, json, System.Text.Encoding.UTF8);
    }
}
